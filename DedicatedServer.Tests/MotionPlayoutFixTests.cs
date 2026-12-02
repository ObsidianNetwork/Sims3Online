using System;
using SimsOnline.Presentation;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    [Test("MotionPlayoutFix.WalkEndSnapSkipsSmallSlotAndPostureTransitions")]
    private static void MotionPlayoutFixWalkEndSnapSkipsSmallSlotAndPostureTransitions()
    {
        // Exact two-chairs smoke jump signature: 0.20 m walk-end snap into a chair routing slot.
        Assert(WalkTrack.ShouldSkipWalkEndSnap(0.20f, 0.10f, 0.25f, 1.0f, true, false, false, false, true, true),
            "Sub-deadband (0.20 m <= 0.25 m) slot walk-end snap must be skipped.");
        Assert(!WalkTrack.ShouldSkipWalkEndSnap(0.20f, 0.10f, 0.25f, 1.0f, false, false, false, false, true, true),
            "Standing non-slot walk outside snap distance (0.10 m) still snaps.");
        Assert(!WalkTrack.ShouldSkipWalkEndSnap(0.30f, 0.10f, 0.25f, 1.0f, true, false, false, false, true, true),
            "Large drift (> 0.25 m deadband) on a standing slot walk still snaps.");

        // Chair/posture transition guards must suppress walk-end snaps even beyond 0.25 m.
        Assert(WalkTrack.ShouldSkipWalkEndSnap(0.50f, 0.10f, 0.25f, 1.0f, false, true, false, false, true, true),
            "On-object offset within postureSnapDistance skips walk-end snap.");
        Assert(WalkTrack.ShouldSkipWalkEndSnap(0.50f, 0.10f, 0.25f, 1.0f, false, false, true, false, true, true),
            "Active postureClip skips walk-end snap.");
        Assert(WalkTrack.ShouldSkipWalkEndSnap(0.50f, 0.10f, 0.25f, 1.0f, false, false, false, true, false, true),
            "Non-standing server recently postured skips walk-end snap.");
        Assert(WalkTrack.ShouldSkipWalkEndSnap(0.50f, 0.10f, 0.25f, 1.0f, false, false, false, false, true, false),
            "Non-standing copy within postureSnapDistance skips walk-end snap.");
        Assert(WalkTrack.ShouldSkipWalkEndSnap(float.NaN, 0.10f, 0.25f, 1.0f, false, false, false, false, true, true),
            "Non-finite distance skips walk-end snap.");
    }

    [Test("MotionPlayoutFix.ReconcileAndSettleSkipPostureAndDeadbandMoves")]
    private static void MotionPlayoutFixReconcileAndSettleSkipPostureAndDeadbandMoves()
    {
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.20f, 0.25f, 1.0f, false, false, false, true, true),
            "ReconcilePlace skips sub-deadband (0.20 m <= 0.25 m) non-walk jumps.");
        Assert(!WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, false, true, true),
            "ReconcilePlace allows standing drift past deadband.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, true, false, false, true, true),
            "ReconcilePlace skips when copy is on an object within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, true, false, true, true),
            "ReconcilePlace skips while a posture clip is active.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, true, false, true),
            "ReconcilePlace skips when server recently entered a non-standing posture.");
        Assert(WalkTrack.ShouldSkipReconcilePlace(0.40f, 0.25f, 1.0f, false, false, false, true, false),
            "ReconcilePlace skips while copy is non-standing within postureSnapDistance.");

        Assert(!WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, false, false, true, true),
            "SettlePlace allows finite standing settle outside chair/posture guards.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, true, false, false, true, true),
            "SettlePlace skips when copy is on an object within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, true, false, true, true),
            "SettlePlace skips during an active posture clip.");
        Assert(WalkTrack.ShouldSkipSettlePlace(0.40f, 1.0f, false, false, false, true, false),
            "SettlePlace skips while copy is still seated/non-standing within postureSnapDistance.");
        Assert(WalkTrack.ShouldSkipSettlePlace(float.PositiveInfinity, 1.0f, false, false, false, true, true),
            "SettlePlace skips non-finite offsets.");
    }

    [Test("MotionPlayoutFix.CopyReconcileSuppressesPositionAndFacingDuringSitStandClips")]
    private static void MotionPlayoutFixCopyReconcileSuppressesPositionAndFacingDuringSitStandClips()
    {
        // Active PostureClip (even without OnObject set yet) suppresses both position and facing counting.
        Rc clip = new Rc();
        clip.C.X = 1.0;
        RcFacing(clip.C, 90.0);
        clip.C.PostureClip = true;
        clip.Obs();
        clip.Run(6000L);
        Assert(clip.R.CountedOf("position") == 0L && clip.R.CountedOf("facing") == 0L,
            "PostureClip suppresses position and facing mismatches while sit/stand clip plays.");

        // Seated copy (even if OnObject is momentarily false) suppresses both position and facing counting.
        Rc seated = new Rc();
        seated.C.X = 1.0;
        RcFacing(seated.C, 90.0);
        seated.C.Seated = true;
        seated.Obs();
        seated.Run(6000L);
        Assert(seated.R.CountedOf("position") == 0L && seated.R.CountedOf("facing") == 0L,
            "Seated suppresses position and facing mismatches.");

        // Once clip and seated clear, standing drift resumes normal reconcile counting.
        seated.C.Seated = false;
        seated.Run(2400L);
        Assert(seated.R.CountedOf("position") == 0L && seated.R.CountedOf("facing") == 0L,
            "Reconcile window starts fresh when seated clears.");
        seated.Run(200L);
        Assert(seated.R.CountedOf("position") == 1L && seated.R.CountedOf("facing") == 1L,
            "Position and facing mismatches count normally once clip/seated clears.");
    }

    [Test("MotionPlayoutFix.WorldPointAndPlayoutPositionGuardsRejectOutOfWorldAndNonFinite")]
    private static void MotionPlayoutFixWorldPointAndPlayoutPositionGuardsRejectOutOfWorldAndNonFinite()
    {
        Assert(WalkTrack.IsValidWorldPoint(100f, 0.5f, 120f), "Normal in-world coordinates are valid.");
        Assert(!WalkTrack.IsValidWorldPoint(-20000f, -20000f, -20000f),
            "TS3 out-of-world sentinel (-20000) is rejected by WalkTrack.");
        Assert(!WalkTrack.IsValidWorldPoint(10f, 0f, WalkTrack.OutOfWorldCoordFloor),
            "Boundary OutOfWorldCoordFloor coordinate is rejected.");
        Assert(!WalkTrack.IsValidWorldPoint(float.NaN, 0f, 10f), "NaN coordinate is rejected.");
        Assert(!WalkTrack.IsValidWorldPoint(10f, float.PositiveInfinity, 10f), "Infinity coordinate is rejected.");

        Assert(PlayoutClock.IsValidTransformPos(128f, 1.5f, 256f), "PlayoutClock accepts normal world coordinates.");
        Assert(!PlayoutClock.IsValidTransformPos(-20000f, 0f, 10f), "PlayoutClock rejects TS3 -20000 sentinel.");
        Assert(!PlayoutClock.IsValidTransformPos(10f, 0f, float.NaN), "PlayoutClock rejects NaN.");
        Assert(!PlayoutClock.IsValidTransformPos(float.NegativeInfinity, 0f, 10f), "PlayoutClock rejects Infinity.");
    }

    [Test("MotionPlayoutFix.LeadWaitIsStrictlyBoundedAgainstClockSkewAndRunawayLoops")]
    private static void MotionPlayoutFixLeadWaitIsStrictlyBoundedAgainstClockSkewAndRunawayLoops()
    {
        Assert(WalkTrack.ShouldContinueLeadWait(50L, 120L, 50L, 1),
            "Wait continues within lead window, time cap, and loop cap.");
        Assert(!WalkTrack.ShouldContinueLeadWait(-10L, 120L, 0L, 0),
            "Negative clock skew exits lead wait immediately.");
        Assert(!WalkTrack.ShouldContinueLeadWait(120L, 120L, 120L, 2),
            "Elapsed >= startLeadMs exits lead wait.");
        Assert(!WalkTrack.ShouldContinueLeadWait(500L, 60000L, WalkTrack.MaxStartLeadMs, 10),
            "Elapsed waitedMs >= MaxStartLeadMs bounds huge start-lead tunables.");
        Assert(!WalkTrack.ShouldContinueLeadWait(50L, 120L, 50L, WalkTrack.MaxStartLeadLoops),
            "Reaching MaxStartLeadLoops exits lead wait unconditionally.");
    }
}
