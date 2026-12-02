using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static string LifecycleSpawn() => PublicProtocolCodec.EncodeEvent(
        new ServerEvent.SimSpawned(7uL, 70uL, new Vector3Dto(1f, 2f, 3f)));

    private static string LifecycleDescription() => PublicProtocolCodec.EncodeEvent(
        new ServerEvent.SimDescriptionData(70uL, new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }));

    private static string LifecycleAnimation(string label) => PublicProtocolCodec.EncodeEvent(
        new ServerEvent.SimAnimation(new[] { label }));

    [Test("ClientLifecycle.NativeSpawnReenablesOnlyFailedAutonomyLookup")]
    private static void ClientLifecycleNativeSpawnReenablesOnlyFailedAutonomyLookup()
    {
        foreach (bool missingDescription in new[] { false, true })
        {
            FakeMirrorHost host = new();
            MirrorEngine engine = new(host);
            engine.RequestSimDescription = _ => Task.CompletedTask;
            host.ThrowOnCall = _ => new InvalidOperationException("Sim not found");
            DispatchResult failed = engine.DispatchAsync(new ServerEvent.SimAutonomyChanged(7uL, true), CancellationToken.None)
                .GetAwaiter().GetResult();
            Assert(failed.Failed == 1, "The original missing-instance apply must actually fail.");
            host.ThrowOnCall = null;
            SimulationSnapshot snapshot = new(1L, "W", "S", GameSpeed.Normal,
                new[] { AliasSim(7uL, 70uL) }, Array.Empty<ObjectSnapshot>());
            void Snapshot() => engine.DispatchAsync(new ServerEvent.SnapshotDelta(snapshot), CancellationToken.None).GetAwaiter().GetResult();
            Snapshot();
            Assert(host.AutonomyCalls.Count == 0, "A missing-instance marker avoids repeated failed lookup on each snapshot.");
            if (missingDescription) host.MissingDescriptions.Add(70uL);
            ServerEvent.SimSpawned spawn = new(7uL, 70uL, new Vector3Dto(1f, 2f, 3f));
            engine.DispatchAsync(spawn, CancellationToken.None).GetAwaiter().GetResult();
            if (missingDescription)
            {
                Snapshot();
                Assert(host.AutonomyCalls.Count == 0, "A missing description is not successful native creation.");
                engine.DispatchAsync(new ServerEvent.SimDescriptionData(70uL, new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 }),
                    CancellationToken.None).GetAwaiter().GetResult();
            }
            Snapshot();
            Assert(host.AutonomyCalls.Count == 1 && host.AutonomyCalls[0] == (7uL, true),
                "A confirmed spawn, including the post-import retry, restores ordinary first-sight suppression.");
            engine.DispatchAsync(spawn, CancellationToken.None).GetAwaiter().GetResult();
            Snapshot();
            Assert(host.AutonomyCalls.Count == 1, "An idempotent repeated spawn preserves successful suppression dedupe.");
        }
    }

    [Test("ClientLifecycle.JoinAndCoordinatorAwaitCreationBeforeAnimation")]
    private static void ClientLifecycleJoinAndCoordinatorAwaitCreationBeforeAnimation() =>
        RunClientLifecycleJoinAndCoordinatorAsync().GetAwaiter().GetResult();

    private static async Task RunClientLifecycleJoinAndCoordinatorAsync()
    {
        using ClientLifecycleDispatch barrier = new(new object(), line => line);
        ReceiveQueue queue = new();
        MirrorCoordinator coordinator = new(new CoordinatorConfig(1, 8, TimeSpan.FromSeconds(60)));
        List<string> applied = new(), ring = new();
        TaskCompletionSource importing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource releaseImport = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource despawned = new(TaskCreationOptions.RunContinuationsAsynchronously);

        string Observe(string line, bool pending)
        {
            if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimAnimation animation && !pending)
            {
                ring.AddRange(animation.Lines);
                return PublicProtocolCodec.EncodeEvent(new ServerEvent.SimAnimation(Array.Empty<string>()));
            }
            return line;
        }
        void Receive(string line) => Assert(barrier.Enqueue(line, () => null, Observe, queue.TryWrite, _ => { }), "Receive queue is open.");
        Task<bool> Dispatch(MirrorEngine? engine, string line, bool json, CancellationToken token, Func<ClientCommand, Task> send) =>
            barrier.DispatchAsync(line, async () =>
            {
                switch (PublicProtocolCodec.DecodeEvent(line))
                {
                    case ServerEvent.SimDescriptionData:
                        importing.TrySetResult();
                        await releaseImport.Task;
                        applied.Add("import");
                        break;
                    case ServerEvent.SimSpawned:
                        applied.Add("spawn");
                        break;
                    case ServerEvent.SimAnimation animation:
                        applied.AddRange(animation.Lines);
                        break;
                    case ServerEvent.SimDespawned:
                        applied.Add("despawn");
                        break;
                }
                return false;
            });

        // The join drain and coordinator use the same awaited wrapper in production.
        Receive(LifecycleDescription());
        string first = await coordinator.ReadLineAsync(queue.Reader, false, CancellationToken.None)
            ?? throw new InvalidOperationException("Missing join line.");
        Task<bool> join = Dispatch(null, first, false, CancellationToken.None, _ => Task.CompletedTask);
        await importing.Task.WaitAsync(CoordinatorTestWait);
        Receive(LifecycleSpawn());
        Receive(LifecycleAnimation("after-spawn"));
        Receive(PublicProtocolCodec.EncodeEvent(new ServerEvent.SimDespawned(7uL, 70uL)));
        Assert(barrier.Pending == 3 && ring.Count == 0 && applied.Count == 0,
            "Socket receipt must not route history while native import is awaiting its reply.");
        releaseImport.SetResult();
        await join.WaitAsync(CoordinatorTestWait);

        Task run = coordinator.RunAsync(queue.Reader, null, false, CancellationToken.None, _ => Task.CompletedTask, Dispatch,
            afterLine: (line, _) =>
            {
                if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimDespawned) despawned.TrySetResult();
                return Task.FromResult(false);
            });
        await despawned.Task.WaitAsync(CoordinatorTestWait);
        Assert(barrier.Pending == 0 && applied.SequenceEqual(new[] { "import", "spawn", "after-spawn", "despawn" }),
            "A later despawn must not overtake animation buffered behind spawn: " + string.Join(",", applied));
        Receive(LifecycleAnimation("ring-resumes"));
        queue.TryComplete();
        await run.WaitAsync(CoordinatorTestWait);
        Assert(ring.SequenceEqual(new[] { "ring-resumes" }), "The receive-time fast path resumes after control dispatch finishes.");
    }

    [Test("ClientLifecycle.HeldPrefixPrecedesControlAndLaterAnimation")]
    private static void ClientLifecycleHeldPrefixPrecedesControlAndLaterAnimation()
    {
        using ClientLifecycleDispatch barrier = new(new object(), line => line);
        List<string> queued = new();
        string? held = LifecycleAnimation("earlier-held");
        string spawn = LifecycleSpawn();
        string later = LifecycleAnimation("later");
        string despawn = PublicProtocolCodec.EncodeEvent(new ServerEvent.SimDespawned(7uL, 70uL));
        string? Take() { string? result = held; held = null; return result; }
        string Observe(string line, bool pending)
        {
            Assert(pending, "Both controls must fence intervening animation.");
            return line;
        }
        bool Write(string line) { queued.Add(line); return true; }
        foreach (string line in new[] { spawn, later, despawn })
            Assert(barrier.Enqueue(line, Take, Observe, Write, _ => { }), "Queue remains open.");
        Assert(queued.Count == 4 && PublicProtocolCodec.DecodeEvent(queued[0]) is ServerEvent.SimAnimation prefix
            && prefix.Lines.Single() == "earlier-held" && ReferenceEquals(queued[1], spawn)
            && ReferenceEquals(queued[2], later) && ReferenceEquals(queued[3], despawn),
            "Held prefix is queued before the control, not flushed after a later despawn.");
    }

    [Test("ClientLifecycle.EarlyJoinAnimationStillFencesLaterRingTraffic")]
    private static void ClientLifecycleEarlyJoinAnimationStillFencesLaterRingTraffic()
    {
        HashSet<string> bridge = new(ReferenceEqualityComparer.Instance);
        using ClientLifecycleDispatch barrier = new(new object(), line => { bridge.Add(line); return line; });
        List<string> queued = new(), ring = new();
        string spawn = LifecycleSpawn(), early = LifecycleAnimation("early-A"), later = LifecycleAnimation("later-B");
        string Observe(string line, bool pending)
        {
            if (PublicProtocolCodec.DecodeEvent(line) is ServerEvent.SimAnimation animation && !pending && bridge.Count == 0)
                ring.AddRange(animation.Lines);
            return line;
        }
        bool Write(string line) { queued.Add(line); return true; }
        void Abandon(string line) => bridge.Remove(line);

        barrier.Enqueue(spawn, () => null, Observe, Write, Abandon, routeAtReceipt: false);
        barrier.Enqueue(early, () => null, Observe, Write, Abandon, routeAtReceipt: false);
        barrier.DispatchAsync(spawn, () => Task.FromResult(false)).GetAwaiter().GetResult();
        Assert(barrier.Pending == 0 && bridge.Contains(early), "Early animation stays bridge-in-flight after spawn finishes.");
        barrier.Enqueue(later, () => null, Observe, Write, Abandon);
        Assert(ring.Count == 0 && queued.SequenceEqual(new[] { spawn, early, later }),
            "A post-join receive cannot overtake the join drain's queued raw animation.");
        try
        {
            barrier.DispatchAsync<bool>(early, () => Task.FromException<bool>(new IOException("join apply failed")))
                .GetAwaiter().GetResult();
        }
        catch (IOException) { }
        finally { bridge.Remove(early); } // the join drain's FinishBridgeLine finally
        Assert(bridge.Count == 0, "Failed join animation completion releases bridge tracking too.");
    }

    [Test("ClientLifecycle.EnqueueRefusalRollsBackControlAndPrefix")]
    private static void ClientLifecycleEnqueueRefusalRollsBackControlAndPrefix()
    {
        using ClientLifecycleDispatch barrier = new(new object(), line => line);
        List<string> abandoned = new();
        string prefix = LifecycleAnimation("prefix"), spawn = LifecycleSpawn();
        bool observed = false;
        Assert(!barrier.Enqueue(spawn, () => prefix, (line, _) => { observed = true; return line; }, _ => false, abandoned.Add),
            "A refused prefix prevents the following control from being admitted.");
        Assert(!observed && barrier.Pending == 0 && abandoned.SequenceEqual(new[] { prefix }),
            "Refused prefix bridge registration must be released without leaking a control lease.");
        abandoned.Clear();
        Assert(!barrier.Enqueue(spawn, () => null, (line, _) => line, _ => false, abandoned.Add), "Control enqueue is refused.");
        Assert(barrier.Pending == 0 && abandoned.SequenceEqual(new[] { spawn }), "Refused control cannot leave the ring fenced.");
    }

    [Test("ClientLifecycle.FailureCancellationAndOldConnectionCannotLeakLeases")]
    private static void ClientLifecycleFailureCancellationAndOldConnectionCannotLeakLeases() =>
        RunClientLifecycleFailureCancellationAsync().GetAwaiter().GetResult();

    private static async Task RunClientLifecycleFailureCancellationAsync()
    {
        using ClientLifecycleDispatch old = new(new object(), line => line);
        string spawn = LifecycleSpawn();
        bool Enqueue(string line) => old.Enqueue(line, () => null, (value, _) => value, _ => true, _ => { });
        Enqueue(spawn);
        try
        {
            await old.DispatchAsync<bool>(spawn, () => Task.FromException<bool>(new IOException("native rejected")));
            throw new InvalidOperationException("Dispatch failure was swallowed.");
        }
        catch (IOException) { }
        Assert(old.Pending == 0, "A failed native apply remains an error but releases the ordering lease in finally.");
        Enqueue(spawn);
        using CancellationTokenSource cancel = new();
        cancel.Cancel();
        bool cancelled = false;
        try { await old.DispatchAsync(spawn, () => Task.FromCanceled<bool>(cancel.Token)); }
        catch (OperationCanceledException) { cancelled = true; }
        Assert(cancelled, "DispatchAsync surfaces OperationCanceledException for a canceled token.");
        Assert(old.Pending == 0, "Cancellation releases the exact pending control.");

        Enqueue(spawn);
        TaskCompletionSource<bool> delayed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> finishing = old.DispatchAsync(spawn, () => delayed.Task);
        old.Dispose();
        using ClientLifecycleDispatch next = new(new object(), line => line);
        next.Enqueue(spawn, () => null, (line, _) => line, _ => true, _ => { });
        delayed.SetResult(false);
        await finishing.WaitAsync(CoordinatorTestWait);
        bool called = false;
        Assert(!old.Enqueue(LifecycleAnimation("late"), () => { called = true; return null; },
            (line, _) => { called = true; return line; }, _ => { called = true; return true; }, _ => { called = true; }),
            "A stopped connection refuses ingress.");
        Assert(!called && old.Pending == 0 && next.Pending == 1,
            "Shutdown cannot flush/ring-route late lines or release the next connection's lease.");
    }

    [Test("ClientLifecycle.OnlyNoncoalescedControlsAreTrackedByIdentity")]
    private static void ClientLifecycleOnlyNoncoalescedControlsAreTrackedByIdentity()
    {
        using ClientLifecycleDispatch barrier = new(new object(), line => line);
        string spawn = LifecycleSpawn(), equal = new(spawn.ToCharArray());
        foreach (string line in new[] { spawn, equal })
            barrier.Enqueue(line, () => null, (value, _) => value, _ => true, _ => { });
        barrier.DispatchAsync(spawn, () => Task.FromResult(false)).GetAwaiter().GetResult();
        Assert(barrier.Pending == 1, "Equal JSON text from a distinct receipt keeps its own lease.");
        barrier.DispatchAsync(equal, () => Task.FromResult(false)).GetAwaiter().GetResult();
        foreach (string line in new[] { MakeSnapshotDeltaLine(1, 7uL, 1f), LifecycleAnimation("ordinary"), "malformed sim_spawned" })
            barrier.Enqueue(line, () => throw new InvalidOperationException("Non-control prefix read."),
                (value, pending) => { Assert(!pending, "Coalesced/ordinary lines must not leave lifecycle leases."); return value; },
                _ => true, _ => { });
        Assert(barrier.Pending == 0, "Snapshot coalescing cannot leak a counted raw line.");
    }
}
