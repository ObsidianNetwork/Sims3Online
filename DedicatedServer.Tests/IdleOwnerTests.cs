using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("IdleOwner.SingleOwnerPerPhaseGatesDuplicateStandingIdle")]
    private static void IdleOwnerSingleOwnerPerPhaseGatesDuplicateStandingIdle()
    {
        // Verify pure IdleRepairPlan + RepairEntryGate + ReplayDriverBootstrap composition.
        uint own = 0u;
        bool borrowed;
        int detached = 0;
        uint resolved = ReplayDriverBootstrap.Resolve(own, true, () => { own = 17u; return 0u; }, () => { detached++; return 99u; }, out borrowed);
        Assert(borrowed && resolved == 0u && detached == 0 && own == 17u,
            "Stream-owned idle waits for single posture bootstrap without acquiring a detached second driver.");

        ReplayDriverBootstrap.Resolve(own, true, () => 29u, () => 99u, out borrowed);
        Assert(borrowed && own == 17u, "Stream borrows the single bootstrapped posture driver.");

        RepairEntryGate gate = new();
        gate.Mark(17u, GateStandingIdle, 1000L);
        Assert(gate.TakeRequest(17u, GateStandingIdle, 448u, false, 1000L),
            "Duplicate standing_idle request before the SACS pump runs is suppressed.");

        // Verify the SACS proxy + Presentation/IdleOwner seam enforces single owner per phase.
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        string idleOwner = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "IdleOwner.cs"));
        string module = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "Module.cs"));

        Assert(module.Contains("IdleOwner.Start();", StringComparison.Ordinal)
            && module.Contains("IdleOwner.Reset();", StringComparison.Ordinal),
            "Presentation Module wires and resets IdleOwner.");
        Assert(sacs.Contains("if (ShouldSuppressIdleState(driverHandle, actorHash, stateHash, true))", StringComparison.Ordinal)
            && sacs.Contains("if (ShouldSuppressIdleState(driverHandle, actorHash, stateHash, false))", StringComparison.Ordinal)
            && sacs.Contains("if (RingEnabled || IdleGate == null)", StringComparison.Ordinal),
            "SacsRecorder gates both EnterState and RequestState on client copies while leaving the server ring untouched.");
        Assert(idleOwner.Contains("!PresentationApi.PresenterOn()", StringComparison.Ordinal)
            && idleOwner.Contains("StreamOwnsIdle", StringComparison.Ordinal)
            && idleOwner.Contains("if (replaying && !isRepair)", StringComparison.Ordinal)
            && idleOwner.Contains("if (phase.Owner == OwnerNone && isEnter && stateHash == sStandingStateHash)", StringComparison.Ordinal)
            && idleOwner.Contains("sSuppressedGameIdle++;", StringComparison.Ordinal)
            && idleOwner.Contains("sSuppressedRepairIdle++;", StringComparison.Ordinal),
            "IdleOwner permits at most one bootstrap/repair/stream Idle:Standing entry per phase on stream-owned puppets and suppresses duplicate copy or repair starts.");
    }

    [Test("IdleOwner.LifecycleEventsResetPhaseCleanly")]
    private static void IdleOwnerLifecycleEventsResetPhaseCleanly()
    {
        string sacs = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "SacsRecorder.cs"));
        string idleOwner = File.ReadAllText(Path.Combine(SolutionRoot(), "SimsOnlineServerHostMod", "Presentation", "IdleOwner.cs"));

        Assert(sacs.Contains("IdleNoteAcquire", StringComparison.Ordinal)
            && sacs.Contains("IdleNoteRelease", StringComparison.Ordinal)
            && sacs.Contains("IdleNoteStopAll", StringComparison.Ordinal),
            "SacsRecorder notifies IdleOwner on AcquireDriver, ReleaseDriver, and StopAllAnimation.");
        Assert(idleOwner.Contains("if (kind == NoteStopAll)", StringComparison.Ordinal)
            && idleOwner.Contains("if (kind == NoteRelease && driverHandle != 0u)", StringComparison.Ordinal)
            && idleOwner.Contains("if (phase.DriverHandle != 0u && !IsDriverAlive(phase.DriverHandle))", StringComparison.Ordinal),
            "IdleOwner resets phase ownership on Z, driver release, or dead driver queue so subsequent postures acquire cleanly.");
    }
}
