using SimsOnline.DedicatedServer.Mirroring;
using SimsOnline.DedicatedServer.Protocol;
using SimsOnline.DedicatedServer.Authority;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private const ulong ParkWalkCentralParkLotId = 9038443088839058560uL;
    private const ulong ParkWalkStartLotId = 1000uL;
    private const ulong ParkWalkWorldLotId = ulong.MaxValue;

    [Test("ParkLotTransition.WorldLotTransitNeverSticksScopeOrMode")]
    private static void ParkLotTransitionWorldLotTransitNeverSticksScopeOrMode()
    {
        InMemoryAuthoritativeHost host = new();
        AuthoritativeSession session = new(host);
        session.ConfigureInterestScopedMirroring(true);
        session.ConfigureClientNativeModes(true);

        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 1, "p1"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.JoinSession(Guid.NewGuid(), 2, "p2"), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 1, 101uL), CancellationToken.None).GetAwaiter().GetResult();
        session.HandleCommandAsync(new ClientCommand.ClaimSim(Guid.NewGuid(), 2, 102uL), CancellationToken.None).GetAwaiter().GetResult();

        // 1) Both Sims start on Langeraks (ParkWalkStartLotId).
        SimulationSnapshot startSnap = new(
            Tick: 10L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(10f, 0f, 10f), null, 1, null, ParkWalkStartLotId),
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(12f, 0f, 12f), null, 1, null, ParkWalkStartLotId),
            },
            Objects: Array.Empty<ObjectSnapshot>());
        session.UpdateInterestLotIndex(startSnap);
        Assert(session.DetectLotLocalAuthorityModeRawForPlayer(1) == LotLocalAuthorityMode.ProxMirror,
            "Co-located claimed Sims on a real lot start in prox_mirror.");

        // 2) Both Sims travel onto the uncontained World Lot (18446744073709551615).
        SimulationSnapshot transitSnap = new(
            Tick: 20L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(500f, 0f, 500f), null, 1, null, ParkWalkWorldLotId),
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(502f, 0f, 502f), null, 1, null, ParkWalkWorldLotId),
                new SimSnapshot(900uL, "RoadTownie", 2uL, new Vector3Dto(400f, 0f, 400f), null, 1, null, ParkWalkWorldLotId),
            },
            Objects: new[]
            {
                new ObjectSnapshot(5001uL, "StreetLamp", new Vector3Dto(400f, 0f, 400f), ParkWalkWorldLotId),
                new ObjectSnapshot(5002uL, "ParkBench", new Vector3Dto(900f, 0f, 900f), ParkWalkCentralParkLotId),
            });
        session.UpdateInterestLotIndex(transitSnap);
        session.SyncSimulationScopeAsync(DateTimeOffset.UtcNow, CancellationToken.None).GetAwaiter().GetResult();

        Assert(session.DetectLotLocalAuthorityModeRawForPlayer(1) == LotLocalAuthorityMode.FullPuppetFallback,
            "WorldLot (ulong.MaxValue) must never enter lot-local ProxMirror/SoloNative while Sims travel between lots.");
        Assert(session.PublishedSimulationScope != null && !session.PublishedSimulationScope.LotIds.Contains(ParkWalkWorldLotId),
            "WorldLot (ulong.MaxValue) must not be emitted in SET_SIM_SCOPE lots.");

        // Claimed Sims remain in scoped snapshots while traveling across WorldLot.
        SimulationSnapshot scopedTransit = session.ApplyMirrorScopeForPlayer(1, transitSnap);
        Assert(scopedTransit.Sims.Any(s => s.ObjectId == 101uL && s.LotId == ParkWalkWorldLotId)
            && scopedTransit.Sims.Any(s => s.ObjectId == 102uL && s.LotId == ParkWalkWorldLotId),
            "Mirror scope keeps claimed Sims during WorldLot transit without stripping player 1's Sim.");

        // 3) Jennifer arrives at Central Park (9038443088839058560) while a later sparse delta only reports Iliana in transit + Park objects.
        SimulationSnapshot arrivalSnap = new(
            Tick: 30L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(101uL, "Jennifer", 1uL, new Vector3Dto(900f, 0f, 900f), null, 1, null, ParkWalkCentralParkLotId),
            },
            Objects: Array.Empty<ObjectSnapshot>());
        session.UpdateInterestLotIndex(arrivalSnap);

        SimulationSnapshot sparseDelta = new(
            Tick: 31L,
            WorldName: "SunsetValley",
            SaveName: "langeraks",
            Speed: GameSpeed.Normal,
            Sims: new[]
            {
                new SimSnapshot(102uL, "Iliana", 1uL, new Vector3Dto(700f, 0f, 700f), null, 1, null, ParkWalkWorldLotId),
            },
            Objects: new[]
            {
                new ObjectSnapshot(5001uL, "StreetLamp", new Vector3Dto(400f, 0f, 400f), ParkWalkWorldLotId),
                new ObjectSnapshot(5002uL, "ParkBench", new Vector3Dto(900f, 0f, 900f), ParkWalkCentralParkLotId),
            });

        SimulationSnapshot scopedArrival = session.ApplyInterestScopeForPlayer(1, sparseDelta);
        Assert(scopedArrival.Objects.Any(o => o.ObjectId == 5002uL)
            && !scopedArrival.Objects.Any(o => o.ObjectId == 5001uL),
            "Sparse delta keeps Central Park objects from _interestLotIndexSnapshot while excluding WorldLot objects.");
    }

    [Test("ParkLotTransition.StandingPostureDetachesVisibleVehicleParent")]
    private static void ParkLotTransitionStandingPostureDetachesVisibleVehicleParent()
    {
        // On arrival at Central Park, a client copy still parented to a visible in-world vehicle after
        // StandingPosture arrives must be detached (WalkRunning == 0, not WalkHoldsPlace which parented sets).
        Assert(VehicleTravel.IsStrandedParent(
            hasParent: true,
            parentValid: true,
            parentOutOfWorld: false,
            simOutOfWorld: false,
            parentHidden: false,
            parentIsVehicle: true,
            serverStandingOrReleased: true,
            parentMatchesReleasedVehicle: false),
            "A standing Sim still attached to a visible in-world vehicle is detached as a stranded parent.");

        string hostMain = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        Assert(hostMain.Contains("PresentationModules.WalkRunning", StringComparison.Ordinal)
            && hostMain.Contains("DetachStrandedSimParent(simId, sim, posture == \"StandingPosture\" && noActiveWalk);", StringComparison.Ordinal)
            && hostMain.Contains("DetachFromSlotForSim(simId, true);", StringComparison.Ordinal),
            "ReplayStreamPosture gates DetachStrandedSimParent on WalkRunning (not WalkHoldsPlace) and re-adds detached Sims to the scene.");
    }
}
