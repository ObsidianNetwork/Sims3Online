using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SimsOnline.Client;
using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("Wave7.VehiclePoseParsingAndHeadingNormalization")]
    private static void Wave7VehiclePoseParsingAndHeadingNormalization()
    {
        ulong vehicleId;
        long tick;
        float x, y, z, fx, fz;

        Assert(VehicleTravel.TryParseVehiclePose(
            "42|Vp|9001|12345|100.5|42.25|200.75|0.6|-0.8".Split('|'),
            out vehicleId, out tick, out x, out y, out z, out fx, out fz),
            "Valid Vp line parses all coordinates and heading.");
        Assert(vehicleId == 9001uL && tick == 12345L
            && Math.Abs(x - 100.5f) < 1e-4f && Math.Abs(y - 42.25f) < 1e-4f && Math.Abs(z - 200.75f) < 1e-4f
            && Math.Abs(fx - 0.6f) < 1e-4f && Math.Abs(fz + 0.8f) < 1e-4f,
            "Parsed Vp fields match exact input values.");

        Assert(!VehicleTravel.TryParseVehiclePose(
            "42|Vp|rt|9001|1|100|42|200|0|1".Split('|'),
            out vehicleId, out tick, out x, out y, out z, out fx, out fz),
            "Route-point Vp|rt lines must never be parsed as vehicle poses.");

        Assert(!VehicleTravel.TryParseVehiclePose(
            "42|Vp|0|12345|100|42|200|0|1".Split('|'),
            out vehicleId, out tick, out x, out y, out z, out fx, out fz),
            "Zero vehicle object id is rejected.");

        Assert(!VehicleTravel.TryParseVehiclePose(
            "42|Vp|9001|12345|NaN|42|200|0|1".Split('|'),
            out vehicleId, out tick, out x, out y, out z, out fx, out fz),
            "Non-finite Vp coordinates are rejected.");

        float nfx, nfz;
        Assert(VehicleTravel.NormalizeHeading(3f, 4f, out nfx, out nfz)
            && Math.Abs(nfx - 0.6f) < 1e-4f && Math.Abs(nfz - 0.8f) < 1e-4f,
            "NormalizeHeading normalizes non-unit forward vectors.");
        Assert(!VehicleTravel.NormalizeHeading(0f, 0f, out nfx, out nfz),
            "Zero heading returns false so caller preserves prior orientation.");
    }

    [Test("Wave7.VehicleSameTickReleaseAndDetachReattachGuards")]
    private static void Wave7VehicleSameTickReleaseAndDetachReattachGuards()
    {
        VehicleTravel travel = new VehicleTravel();
        Assert(travel.Apply("1|Vh|10|500|0|ride|100".Split('|')) && travel.Holds(10uL),
            "Initial ride attaches hold.");
        Assert(travel.Apply("2|Vh|10|500|0|release|100".Split('|')) && !travel.Holds(10uL),
            "Same-tick release clears ride hold.");
        Assert(!travel.Apply("3|Vh|10|500|0|ride|100".Split('|')) && !travel.Holds(10uL),
            "Stale or replayed ride on the same tick as release cannot re-open the hold.");
        Assert(travel.Apply("4|Vh|10|501|0|ride|101".Split('|')) && travel.Holds(10uL),
            "Newer tick ride opens a fresh hold cleanly.");

        Assert(VehicleTravel.ShouldSkipReattachAfterDetach(true, 100L, 100L),
            "After U| detaches a copy from its vehicle, Tick must not re-attach on the same ride tick.");
        Assert(!VehicleTravel.ShouldSkipReattachAfterDetach(true, 100L, 101L),
            "A newer ride tick is allowed to attach.");
        Assert(!VehicleTravel.ShouldSkipReattachAfterDetach(false, 0L, 100L),
            "A copy never externally detached can attach normally.");
    }

    [Test("Wave7.LineDelayQueueBacklogCoalescingPreservesBarriers")]
    private static void Wave7LineDelayQueueBacklogCoalescingPreservesBarriers()
    {
        string[] lines = new string[]
        {
            "1|Ck|1000|100",
            "2|Vp|500|100|10|45|10|0|1",
            "3|Pz|10|10|45|10|0|0|1",
            "4|Ck|1033|101",
            "5|Vp|500|101|15|45|10|0|1",
            "6|Pz|10|15|45|10|0|0|1",
            "7|Ck|1066|102",
            "8|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~15~45~10~1",
            "9|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~20~45~10~1",
            "10|U|10|500",
            "11|Vh|10|500|0|release|102",
            "12|Pz|10|21|45|11|0|0|1",
            "13|Po|10|StandingPosture|0|0|0|0|0|-|Standing|1|0|0|1",
            "14|Pz|10|22|45|11|0|0|1",
            "15|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "16|Vp|rt|10|1|22|45|11|0|1",
            "17|P|99|111|222",
            "18|Ck|1100|103",
            "19|Ck|1133|104"
        };

        string[] coalesced = LineDelayQueue.CoalesceBacklogLines(lines);
        List<string> kept = new List<string>(coalesced);

        // Superseded pre-barrier poses and adjacent Ck lines are dropped.
        Assert(!kept.Contains("2|Vp|500|100|10|45|10|0|1"), "Older pre-barrier Vp pose is superseded.");
        Assert(!kept.Contains("3|Pz|10|10|45|10|0|0|1"), "Older pre-barrier Pz pose is superseded.");
        Assert(!kept.Contains("8|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~15~45~10~1"),
            "Older in-world Ob SetTransform:m is superseded.");
        Assert(!kept.Contains("1|Ck|1000|100"), "Adjacent superseded Ck is collapsed.");
        Assert(!kept.Contains("18|Ck|1100|103"), "Earlier trailing Ck is collapsed into latest Ck.");

        // Latest pre-barrier poses, barriers, SACS lines, out-of-world teleports, and route points are all kept in order.
        string[] expected = new string[]
        {
            "4|Ck|1033|101",
            "5|Vp|500|101|15|45|10|0|1",
            "6|Pz|10|15|45|10|0|0|1",
            "7|Ck|1066|102",
            "9|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~20~45~10~1",
            "10|U|10|500",
            "11|Vh|10|500|0|release|102",
            "12|Pz|10|21|45|11|0|0|1",
            "13|Po|10|StandingPosture|0|0|0|0|0|-|Standing|1|0|0|1",
            "14|Pz|10|22|45|11|0|0|1",
            "15|Ob|500|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "16|Vp|rt|10|1|22|45|11|0|1",
            "17|P|99|111|222",
            "19|Ck|1133|104"
        };

        Assert(coalesced.Length == expected.Length,
            $"Expected {expected.Length} coalesced lines, got {coalesced.Length}: {string.Join(" ; ", coalesced)}");
        for (int i = 0; i < expected.Length; i++)
        {
            Assert(coalesced[i] == expected[i], $"Mismatch at index {i}: expected '{expected[i]}', got '{coalesced[i]}'.");
        }
    }

    [Test("Wave7.StreamLineCoalescerBacklogPreservesBarriers")]
    private static void Wave7StreamLineCoalescerBacklogPreservesBarriers()
    {
        List<string> raw = new List<string>();
        for (int i = 0; i < 40; i++)
        {
            raw.Add($"{i * 3 + 1}|Ck|{1000 + i * 33}|{100 + i}");
            raw.Add($"{i * 3 + 2}|Vp|700|{100 + i}|{100 + i}|45|200|0|1");
            raw.Add($"{i * 3 + 3}|Pz|20|{100 + i}|45|200|0|0|1");
        }
        raw.Add("500|U|20|700");
        raw.Add("501|Vh|20|700|0|release|140");
        raw.Add("502|Pz|20|141|45|201|0|0|1");
        raw.Add("503|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1");

        IReadOnlyList<string> coalesced = StreamLineCoalescer.CoalesceBacklog(raw);
        Assert(coalesced.Count == 7, $"Expected 7 surviving lines from 124-line drive burst, got {coalesced.Count}.");
        Assert(coalesced[1] == "119|Vp|700|139|139|45|200|0|1", "Latest Vp before U| kept.");
        Assert(coalesced[2] == "120|Pz|20|139|45|200|0|0|1", "Latest Pz before U| kept.");
        Assert(coalesced[3] == "500|U|20|700", "Detach U| kept in order.");
        Assert(coalesced[4] == "501|Vh|20|700|0|release|140", "Vehicle release Vh| kept in order.");
        Assert(coalesced[5] == "502|Pz|20|141|45|201|0|0|1", "Post-dismount Pz kept in order.");
        Assert(coalesced[6] == "503|Ob|700|SetTransform:m|1~0~0~0~0~1~0~0~0~0~1~0~-20000~-20000~-20000~1",
            "Out-of-world teleport preserved.");
    }

    [Test("Wave7.MirrorCoordinatorBacklogDrainAndEmptyAnimationCoalescing")]
    private static void Wave7MirrorCoordinatorBacklogDrainAndEmptyAnimationCoalescing()
    {
        MirrorEngine engine = new MirrorEngine(new LoggingMirrorHost(TextWriter.Null, false));
        engine.DispatchAsync(
            new ServerEvent.SessionJoined(1, "p1", null, new[] { ServerCapability.PresentationStream }),
            CancellationToken.None).GetAwaiter().GetResult();
        Assert(!engine.InteractionReplayEnabled, "PresentationStream capability turns interaction replay off.");

        List<string> dispatchedTypes = new List<string>();
        List<long> deltaTicks = new List<long>();
        int afterLineCount = 0;

        Task<bool> FakeDispatch(MirrorEngine? eng, string line, bool json, CancellationToken ct, Func<ClientCommand, Task> send)
        {
            ServerEvent decoded = PublicProtocolCodec.DecodeEvent(line);
            dispatchedTypes.Add(decoded.GetType().Name);
            if (decoded is ServerEvent.SnapshotDelta sd)
            {
                deltaTicks.Add(sd.Snapshot.Tick);
            }

            return Task.FromResult(false);
        }

        Channel<string> channel = Channel.CreateUnbounded<string>();
        string emptyAnim = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(Array.Empty<string>()));

        // Simulate 300 deltas interleaved with 300 empty ring-routed SimAnimations + WorldTimeChanged,
        // interrupted by one critical SimSpawned lifecycle event, followed by 100 more deltas.
        for (int i = 1; i <= 300; i++)
        {
            channel.Writer.TryWrite(MakeSnapshotDeltaLine(i, 42uL, i));
            channel.Writer.TryWrite(emptyAnim);
            if (i % 10 == 0)
            {
                channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(
                    new ServerEvent.WorldTimeChanged(new WorldTime(1, i / 60, i % 60))));
            }
        }

        channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(
            new ServerEvent.SimSpawned(99uL, 199uL, new Vector3Dto(10f, 45f, 10f))));

        for (int i = 301; i <= 400; i++)
        {
            channel.Writer.TryWrite(MakeSnapshotDeltaLine(i, 42uL, i));
            channel.Writer.TryWrite(emptyAnim);
        }

        channel.Writer.Complete();

        MirrorCoordinator coordinator = new MirrorCoordinator(new CoordinatorConfig(
            SelfPlayerId: 1,
            MaxFoldPerCycle: 8,
            ResyncCooldown: TimeSpan.FromSeconds(60),
            BacklogMaxFoldPerCycle: 1024));

        coordinator.RunAsync(
            channel.Reader,
            engine,
            false,
            CancellationToken.None,
            _ => Task.CompletedTask,
            FakeDispatch,
            (_, count) =>
            {
                afterLineCount = count;
                return Task.FromResult(false);
            }).GetAwaiter().GetResult();

        Assert(afterLineCount == 831, $"Expected afterLine to account for all 831 raw events, got {afterLineCount}.");
        Assert(deltaTicks.Count == 2 && deltaTicks[0] == 300 && deltaTicks[1] == 400,
            $"Expected 2 coalesced SnapshotDelta dispatches (ticks 300 and 400 across SimSpawned fence), got [{string.Join(",", deltaTicks)}].");
        Assert(!dispatchedTypes.Contains("SimAnimation"),
            "Empty ring-routed SimAnimations should not emit redundant dispatches when interaction replay is already off.");
        Assert(dispatchedTypes.Contains("SimSpawned") && dispatchedTypes.Contains("WorldTimeChanged"),
            "Critical lifecycle and latest WorldTimeChanged events must still dispatch.");
    }

    [Test("Wave7.SourceContractsForVehiclePlayoutAndQueueBacklog")]
    private static void Wave7SourceContractsForVehiclePlayoutAndQueueBacklog()
    {
        string root = SolutionRoot();
        string transformPlayout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        string vehicles = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "Presentation", "Vehicles.cs"));
        string lineDelay = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "LineDelay.cs"));
        string clientProgram = File.ReadAllText(Path.Combine(root, "SimsOnline.Client", "Program.cs"));

        Assert(transformPlayout.Contains("VehiclePlayoutBridge", StringComparison.Ordinal)
            && transformPlayout.Contains("TryParseVehiclePose", StringComparison.Ordinal)
            && transformPlayout.Contains("Tunables.Get(\"playout.stall-resume\", 1.0)", StringComparison.Ordinal),
            "TransformPlayout unifies Vp vehicle poses, defaults stall-resume to 1.0, and exposes VehiclePlayoutBridge.");

        Assert(vehicles.Contains("PlayoutOwnsVehicle", StringComparison.Ordinal)
            && vehicles.Contains("PlayoutBarrier", StringComparison.Ordinal)
            && vehicles.Contains("ShouldSkipReattachAfterDetach", StringComparison.Ordinal),
            "Vehicles delegates Vp smoothing to TransformPlayout, enforces dismount barriers, and prevents re-attach after U|.");

        Assert(lineDelay.Contains("kind == \"Vp\"", StringComparison.Ordinal)
            && lineDelay.Contains("CoalesceBacklogLines", StringComparison.Ordinal),
            "LineDelay offers Vp poses on arrival and coalesces stale due backlog batches.");

        Assert(clientProgram.Contains("BacklogMaxFoldPerCycle", StringComparison.Ordinal)
            && clientProgram.Contains("StreamLineCoalescer.CoalesceBacklog", StringComparison.Ordinal),
            "SimsOnline.Client expands fold limit during backlog and coalesces ring hold bursts safely.");
    }

    [Test("Wave7.MirrorCoordinatorMultiAnimationCoalescesPoseBacklog")]
    private static void Wave7MirrorCoordinatorMultiAnimationCoalescesPoseBacklog()
    {
        List<ServerEvent.SimAnimation> sentAnims = new List<ServerEvent.SimAnimation>();
        Task<bool> FakeDispatch(MirrorEngine? eng, string line, bool json, CancellationToken ct, Func<ClientCommand, Task> send)
        {
            if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimAnimation anim)
            {
                sentAnims.Add(anim);
            }
            return Task.FromResult(false);
        }

        Channel<string> channel = Channel.CreateUnbounded<string>();
        for (int i = 0; i < 40; i++)
        {
            channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(new[]
            {
                $"{i * 2 + 1}|Ck|{1000 + i * 33}|{100 + i}",
                $"{i * 2 + 2}|Vp|700|{100 + i}|{100 + i}|45|200|0|1"
            })));
        }
        channel.Writer.TryWrite(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(new[]
        {
            "200|U|20|700",
            "201|Vh|20|700|0|release|140",
            "202|Pz|20|141|45|201|0|0|1"
        })));
        channel.Writer.Complete();

        MirrorCoordinator coordinator = new MirrorCoordinator(new CoordinatorConfig(
            SelfPlayerId: 1,
            MaxFoldPerCycle: 8,
            ResyncCooldown: TimeSpan.FromSeconds(60),
            BacklogMaxFoldPerCycle: 128));

        coordinator.RunAsync(channel.Reader, null, false, CancellationToken.None, _ => Task.CompletedTask, FakeDispatch)
            .GetAwaiter().GetResult();

        Assert(sentAnims.Count == 1, $"41 SimAnimation backlog events should merge into 1 dispatch, got {sentAnims.Count}.");
        Assert(sentAnims[0].Lines.Count == 5, $"Expected 5 coalesced lines (Ck, latest Vp, U, Vh, Pz), got {sentAnims[0].Lines.Count}.");
        Assert(sentAnims[0].Lines[1] == "80|Vp|700|139|139|45|200|0|1", "Latest Vp before dismount is retained.");
        Assert(sentAnims[0].Lines[2] == "200|U|20|700" && sentAnims[0].Lines[3] == "201|Vh|20|700|0|release|140",
            "Detach and vehicle release barriers are retained in order.");
    }
}
