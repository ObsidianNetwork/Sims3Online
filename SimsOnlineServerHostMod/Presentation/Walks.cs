using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Sims3.Gameplay;
using Sims3.Gameplay.Abstracts;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Core;
using Sims3.Gameplay.ObjectComponents;
using Sims3.Gameplay.Routing;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.SimIFace.Enums;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // Walks and places on a client (moved from the shell, ServerHostMain, so they reload with
    // scripts/presentation_reload.py): the route stream (Rt / Rs: a walk on the server's path; Rte / Rx: where it ended;
    // Ru: its walk style) walks this client's copy, and the position stream (Pz) corrects the copy's place and facing
    // once it and the server's Sim are at rest. The shell keeps the stream lines held behind a walk (it asks State) and
    // the posture stream (Po); Tick runs on every replay batch.
    internal static class Walks
    {
        private const float PositionStep = 0.05f;
        private const float ForwardStepCos = 0.99f;

        private static float FacingCos(Vector3 a, Vector3 b)
        {
            float la = (float)Math.Sqrt(a.x * a.x + a.z * a.z);
            float lb = (float)Math.Sqrt(b.x * b.x + b.z * b.z);
            if (la < 0.0001f || lb < 0.0001f)
            {
                return 1f;
            }

            return (a.x * b.x + a.z * b.z) / (la * lb);
        }

        // PresentationModules.OnWalkState: a client walk runs (its lines wait); it holds the copy's place (until
        // ClientRouteMaxHold); the copy moves on it now (not stopping).
        internal static int State(ulong localSim)
        {
            if (Vehicles.HoldsPosition(localSim))
            {
                return 0; // Vehicle ownership never holds animation/posture lines behind a walk.
            }

            ClientRoute entry;
            bool known = sClientRoutes.TryGetValue(localSim, out entry);
            bool active = Attachments.HoldingAnimations(localSim);
            if (!active && (!known || !entry.Running))
            {
                return RootPlacementAllowed(localSim, new ObjectGuid(localSim).ObjectFromId<Sim>())
                    ? 0 : PresentationModules.WalkHoldsPlace;
            }

            int state = PresentationModules.WalkRunning;
            if (active || (known && DateTime.UtcNow - entry.StartedUtc <= ClientRouteMaxHold))
            {
                state |= PresentationModules.WalkHoldsPlace;
            }

            if (known && entry.Current != null && !entry.StopRequested)
            {
                state |= PresentationModules.WalkMoving;
            }

            return state;
        }

        // PresentationModules.OnHoldFence: the attachment fence's id while it alone holds the copy's lines (no client walk
        // runs), else null. The shell's CopyRecovery clocks such a copy (Stuck after walk.recovery-hold-ms, report-only).
        internal static string HoldFence(ulong localSim)
        {
            if (Tunables.Get(FenceDiag.ClockTunable, 0f) <= 0f)
            {
                return null; // the switch is off (the shell checks it too; this covers a shell from before the switch)
            }

            ClientRoute entry;
            if (sClientRoutes.TryGetValue(localSim, out entry) && entry.Running)
            {
                return null;
            }

            return Attachments.HoldFence(localSim);
        }

        private static bool IsWalking(ulong localSim)
        {
            ClientRoute entry;
            return Attachments.Order.HasRuns(localSim) || (sClientRoutes.TryGetValue(localSim, out entry) && entry.Running);
        }

        internal static bool HasPendingAttachment(ulong localSim)
        {
            return Attachments.Order.HasRuns(localSim) || Attachments.Order.Pending(localSim) != null;
        }

        private static void PromoteLotAndSimLod(Sim sim, Vector3 targetPos)
        {
            if (sim == null || sim.HasBeenDestroyed)
            {
                return;
            }

            try
            {
                ulong currentLotId = sim.LotCurrent != null ? sim.LotCurrent.LotId : 0uL;
                ulong targetLotId = 0uL;
                if (WalkTrack.IsValidWorldPoint(targetPos.x, targetPos.y, targetPos.z))
                {
                    LotLocation targetLoc = LotLocation.Invalid;
                    targetLotId = World.GetLotLocation(targetPos, ref targetLoc);
                }

                bool lowLod = sim.Autonomy != null && !sim.Autonomy.GetCachedHighLODValue;
                if (!VehicleTravel.ShouldPromoteLotDetail(currentLotId, targetLotId, lowLod))
                {
                    return;
                }

                if (VehicleTravel.IsRealLotId(currentLotId))
                {
                    World.LotSetDetailPriority(currentLotId, LotDetailPriority.PlayerSim);
                }

                if (VehicleTravel.IsRealLotId(targetLotId))
                {
                    World.LotSetDetailPriority(targetLotId, LotDetailPriority.PlayerSim);
                }

                Vector3 actualPos = sim.Position;
                if (WalkTrack.IsValidWorldPoint(actualPos.x, actualPos.y, actualPos.z))
                {
                    LotLocation actualLoc = LotLocation.Invalid;
                    ulong actualLotId = World.GetLotLocation(actualPos, ref actualLoc);
                    if (VehicleTravel.ShouldReassignSimLot(currentLotId, actualLotId))
                    {
                        Lot actualLot = VehicleTravel.IsRealLotId(actualLotId)
                            ? LotManager.GetLot(actualLotId)
                            : LotManager.GetWorldLot();
                        if (actualLot != null && sim.LotCurrent != actualLot)
                        {
                            sim.InternalOnSetLotCurrent(actualLot);
                        }
                    }
                }

                if (lowLod)
                {
                    sim.Autonomy.SetIsHighAutonomyLOD(true);
                    sim.OnAutonomyLODChanged(true);
                }
            }
            catch (Exception)
            {
                // Best-effort lot detail and LOD promotion for streamed Sims crossing lots.
            }
        }

        private static void SetSimPositionAndPromoteLod(Sim sim, Vector3 target)
        {
            PromoteLotAndSimLod(sim, target);
            sim.SetPosition(target);
            PromoteLotAndSimLod(sim, target);
        }

        private static long sAttachedPlacementsLeft;
        private static long sRetiredSkipped; // a rebuilt copy's old instance left out of the mirror (piece 5 part 2)
        private static long sAttachedRoutesLeft;
        // A diagnosis switch, not a way to play (sync architecture review 2026-11-15, stage 1, "copies on rails"; never
        // run until 2026-11-16). With walk.rails above 0 a route start (Rs) does not start a walk of the copy's own:
        // from then to the walk's end (Rx) every position line of that Sim (Pz) places the copy where the server's Sim
        // was, so the client's game plans nothing and routes nothing for it. The copy slides (no walk clips play) and
        // the motion watch flags that by design, so a ride with it on is never a strict pass. What it answers: with no
        // client walk at all, do wedges, stuck slots, jumps and freezes remain? Off by default.
        private static bool Rails { get { return Tunables.Get("walk.rails", 0f) > 0f; } }
        private static readonly Dictionary<ulong, bool> sOnRails = new Dictionary<ulong, bool>();
        private static long sRailsWalks;   // route starts taken on rails
        private static long sRailsPlaced;  // position lines that placed a copy on rails
        private static long sRailsEnds;    // walks on rails that ended (Rx)
        private static long sRailsLines;   // halt and style lines of a walk on rails (nothing to do)
        private static float sRailsMaxStep; // the largest move one placement made (m)
        // Piece 6: walks the authority put on rails for that walk (no path, a refused lay; a fast fail apart), their Rx
        // placements, and the mirror walks placed when their straight line was refused. Also kept in sOnRails, so the
        // position lines place the copy as walk.rails does, for that walk only.
        private static long sAuthorityRails;
        private static long sAuthorityFastRails;
        private static long sAuthorityRailsEndPlaces;
        private static long sAuthorityMirrorPlaces;
        private static long sAuthorityStraight;
        private static long sReconcileEndWaits;
        private static long sAttachmentStopFailures;
        private static long sNativeReturnsWaited;

        // A real transform parent owns the child's world motion. Absolute correction would
        // rewrite its local offset while leaving it attached (native-slot-attach.md).
        private static bool RootPlacementAllowed(ulong id, Sim sim)
        {
            if (sim == null || Attachments.Order.IsFenced(id))
            {
                return false;
            }

            try
            {
                return !Slots.GetParentId(sim.ObjectId).IsValid;
            }
            catch (Exception)
            {
                sAttachmentStopFailures++;
                return false;
            }
        }

        internal static void StopAttachmentRuns(ulong id)
        {
            RouteAttachmentOrder.Run[] runs = Attachments.Order.Runs(id);
            if (runs.Length > 0 && FenceDiag.Watching(id))
            {
                Note(id, "walk cancel call: attachment runs " + runs.Length.ToString(CultureInfo.InvariantCulture) + ", recovery " + FenceDiag.State(id)
                    + ", by " + FenceDiag.Callers(4));
            }

            for (int i = 0; i < runs.Length; i++)
            {
                RouteAttachmentOrder.Run run = runs[i];
                run.Cancelled = true;
                Route route = run.NativeWork as Route;
                if (route == null || run.StopSent)
                {
                    continue;
                }

                try
                {
                    ClientRoute entry;
                    bool current = sClientRoutes.TryGetValue(id, out entry) && object.ReferenceEquals(entry.Current, route);
                    string why = "a slot line for this Sim waits for the walk's end" + HeldSlotLine(id);
                    if (current && HoldStopForClimb(id, entry, StopMode.kStop_Hard, why))
                    {
                        entry.StopHeldForAttachment = true;
                        continue;
                    }

                    if (run.ExitMask != -1) route.ExitReasonsInterrupt = run.ExitMask;
                    run.StopSent = true;
                    if (current)
                    {
                        entry.StopRequested = true;
                        entry.StopRequestedUtc = DateTime.UtcNow;
                        Note(id, "walk stop: " + why);
                    }

                    route.Stop(StopMode.kStop_Hard);
                    sRoutesStopped++;
                }
                catch (Exception)
                {
                    sAttachmentStopFailures++;
                }
            }
        }

        internal static void Tick()
        {
            PresentationApi.Stage("walks:expire");
            ExpireClientRoutes();
            PresentationApi.Stage("walks:recover");
            RecoverCopies();
            PresentationApi.Stage("walks:facing");
            StepPendingFacings();
            PresentationApi.Stage("walks:mirror");
            SettleMirror();
            PresentationApi.Stage("walks:reconcile");
            ReconcileCopies();
            PresentationApi.Stage("walks:done");
        }

        // A reload or a new session: walks that run stop, and the mirror forgets its targets.
        internal static void Reset()
        {
            Attachments.Reset();
            // Their runners still return normally and release what the walk held (a module swap that keeps the
            // presentation: the copy's waiting lines play; after a presentation reset the shell has dropped them).
            foreach (KeyValuePair<ulong, ClientRoute> pair in sClientRoutes)
            {
                ClientRoute entry = pair.Value;
                CloseWindow(pair.Key, entry, "reset");
                entry.Generation++;
                if (entry.Running && entry.Current != null)
                {
                    StopClientRoute(pair.Key, entry, "a reset");
                }

                UnrequestServerStyle(new ObjectGuid(pair.Key).ObjectFromId<Sim>(), entry);
            }

            ulong[] owners = Attachments.Order.Owners();
            for (int i = 0; i < owners.Length; i++) StopAttachmentRuns(owners[i]);

            sClientRoutes.Clear();
            sMirrorTargets.Clear();
            sPendingFacingTurns.Clear();
            sJoinSettledUtc.Clear();
            sVehiclePendingRoutes.Clear();
            sVehicleDismounts.Clear();
            sOnRails.Clear();
            sFollowGeneration++;
            Reconcile.Reset();
            sObstacleNoted.Clear();
            // The ignore-obstacles flag this module set: given back on each copy still here (the next route of a new
            // session sets it again), so no old session's id stays in the map.
            foreach (ulong ignoring in sIgnoringObstacles.Keys)
            {
                try
                {
                    Sim copy = new ObjectGuid(ignoring).ObjectFromId<Sim>();
                    if (copy != null && !copy.HasBeenDestroyed && copy.SimRoutingComponent != null)
                    {
                        copy.SimRoutingComponent.ShouldIgnoreAllObstacles = false;
                    }
                }
                catch (Exception)
                {
                    // The copy is gone or would not read: nothing to give back.
                }
            }

            sIgnoringObstacles.Clear();
            sFollowIds.Clear();
            sTrackIds.Clear();
            sPaceHooks.Clear();
            sTrackBuffers.Clear();
            sRouteMotionSeen = false;
            sRouteMotionOnArrival = false;
            sRouteMotionPauses = 0;
            sTrackGeneration++;
        }

        // The recovery's counts and its faulted list, written once and together inside routes= (",recovery=...,faulted=...",
        // which presentation_status reads as one), or nothing when the shell has no recovery.
        private static string RecoveryReport()
        {
            string report = Recovery.Report();
            return string.IsNullOrEmpty(report) ? "" : "," + report;
        }

        internal static string Report()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return "positions=applied:" + sStreamPositionApplies.ToString(c) + ",deadband:" + sStreamPositionDeadband.ToString(c)
                + ",postured:" + sStreamPositionPostured.ToString(c) + ",postureSnaps:" + sStreamPositionPostureSnaps.ToString(c)
                + ",lastPostureSnap:" + sLastPostureSnap + ",facings:" + sStreamFacings.ToString(c) + ",facingsSettled:" + sFacingsSettled.ToString(c)
                + ",mirrorWaits:" + sMirrorWaits.ToString(c) + ",mirrorWalks:" + sMirrorWalks.ToString(c) + ",mirrorTurns:" + sMirrorTurns.ToString(c) + ",routeTurns:" + sRouteTurns.ToString(c) + ",routeTurnsHeld:" + sRouteTurnsHeld.ToString(c) + ",routeTurnsAligned:" + sRouteTurnsAligned.ToString(c) + ",mirrorAnimHolds:" + sMirrorAnimHolds.ToString(c) + ",mirrorPlaced:" + sMirrorPlaced.ToString(c) + ",laterApplied:" + LaterApplied.Report()
                + ";join=settles:" + sJoinSettles.ToString(c) + ",inPlace:" + sJoinInPlace.ToString(c) + ",standing:" + sJoinStanding.ToString(c) + ",seatsLeft:" + sJoinSeatsLeft.ToString(c) + ",waits:" + sJoinWaits.ToString(c) + ",last:" + sLastJoinSettle
                + ";routes=received:" + sRoutesReceived.ToString(c) + ",started:" + sRoutesStarted.ToString(c) + ",planFailed:" + sRoutesPlanFailed.ToString(c)
                + ",fromPath:" + sRoutesFromPath.ToString(c) + ",laid:" + sRoutesLaid.ToString(c) + ",layFailed:" + sRoutesLayFailed.ToString(c)
                + ",laidTyped:" + sRoutesLaidTyped.ToString(c) + ",typedRefused:" + sRoutesTypedRefused.ToString(c) + ",typedLeads:" + sRoutesTypedLeads.ToString(c) + ",typedWhy:" + sLastTypedRefusal.Replace(' ', '_')
                + ",pathOffGoal:" + sRoutesPathOffGoal.ToString(c) + ",chained:" + sRoutesChained.ToString(c) + ",legs:" + sRoutesLegs.ToString(c)
                + ",lagAvgMs:" + (sRouteLagCount == 0 ? 0 : sRouteLagMsSum / sRouteLagCount).ToString(c) + ",lagMaxMs:" + sRouteLagMsMax.ToString(c)
                + ",lagMaxAt:" + sRouteLagMaxAt
                + ",pathFails:" + (sRouteFailDetails.Length == 0 ? "-" : sRouteFailDetails.Replace(',', '/'))
                + ",done:" + sRoutesDone.ToString(c) + ",failed:" + sRoutesFailed.ToString(c) + ",exceptions:" + sRoutesExceptions.ToString(c)
                + ",held:" + sRoutesHeldApplies.ToString(c) + ",snaps:" + sRoutesSnaps.ToString(c) + ",snapsDeferred:" + sSnapsDeferred.ToString(c) + ",snapsDropped:" + sSnapsDropped.ToString(c) + ",snapsPostureSkipped:" + sWalkEndPostureSkips.ToString(c) + ",reconcileGuarded:" + sReconcilePlaceGuarded.ToString(c) + ",lastSnap:" + sLastSnap + ",toSlot:" + sRoutesFacings.ToString(c) + ",slotOffGoal:" + sRoutesSlotOffGoal.ToString(c) + ",stopped:" + sRoutesStopped.ToString(c)
                + ",overruns:" + sRoutesOverrun.ToString(c) + ",halts:" + sRoutesHalts.ToString(c) + "/" + sRoutesHaltsReceived.ToString(c)
                + ",haltsTimed:" + sRoutesHaltsTimed.ToString(c) + ",haltsHeld:" + sRoutesHaltsHeld.ToString(c) + ",phaseSplits:" + sRoutesPhaseSplits.ToString(c)
                + ",haltLate:" + (sRoutesHaltsTimed == 0 ? "-" : sHaltLateMin.ToString(c) + "/" + sHaltLateMax.ToString(c)) + (HaltClockTicks ? "t" : "ms")
                + ",lead:" + StartLeadMs.ToString(c) + "ms/" + sRoutesLeadWaits.ToString(c) + ",pendingCaps:" + sRoutesPendingCaps.ToString(c) + ",wedged:" + sRoutesWedged.ToString(c) + ",stuck:" + sWalkStuck.ToString(c) + ",streamLeft:" + sStreamLeft.ToString(c) + "/" + sStreamLeftStops.ToString(c) + ",lateReturns:" + sRoutesLateReturns.ToString(c) + ",cancelledUnstarted:" + sRoutesCancelledUnstarted.ToString(c)
                + RecoveryReport()
                + ",stairLegs:" + sStairLegs.ToString(c) + ",stairStalls:" + sStairStalls.ToString(c) + ",stairRecoveries:" + sStairRecoveries.ToString(c)
                + ",stairStopsHeld:" + sStairStopsHeld.ToString(c) + ",stairStopsSent:" + sStairStopsSent.ToString(c)
                + ",stairStopTimeouts:" + sStairStopsTimedOut.ToString(c) + ",stairStopErrors:" + sStairStopErrors.ToString(c)
                + ",stairLinesHeld:" + ClimbLines.HeldTotal.ToString(c) + ",stairLinesReleased:" + sStairLinesReleased.ToString(c)
                + ",stairPosesDropped:" + ClimbLines.PosesDropped.ToString(c) + "/late:" + ClimbLines.LatePosesDropped.ToString(c)
                + ",walkLines:" + ClimbLines.WalkLinesReport() + ",copyLag:" + CopyLag.Report() + ",walkErr:" + WalkErrorReport() + ",follow:" + FollowReport() + ",track:" + TrackReport()
                + ",stylesApplied:" + sRouteStylesApplied.ToString(c) + ",legStyles:" + sRouteLegStyles.ToString(c) + ",styleRequests:" + sRouteStyleRequests.ToString(c) + ",legArms:" + sRouteLegArms.ToString(c) + ",puppetRoutes:" + sPuppetRoutesConfigured.ToString(c) + ",puppetIgnores:" + sPuppetRouteIgnores.ToString(c)
                + ",lastError:" + sRoutesLastError
                + ";rails=on:" + (Rails ? "1" : "0") + ",walks:" + sRailsWalks.ToString(c) + ",placed:" + sRailsPlaced.ToString(c) + ",ends:" + sRailsEnds.ToString(c)
                + ",lines:" + sRailsLines.ToString(c) + ",now:" + sOnRails.Count.ToString(c) + ",maxStep:" + sRailsMaxStep.ToString("F2", c)
                + ",walkRails:" + sAuthorityRails.ToString(c) + ",fastFailRails:" + sAuthorityFastRails.ToString(c)
                + ",railsEndPlaced:" + sAuthorityRailsEndPlaces.ToString(c) + ",straight:" + sAuthorityStraight.ToString(c)
                + ",mirrorPlaced:" + sAuthorityMirrorPlaces.ToString(c) + ",endWaits:" + sReconcileEndWaits.ToString(c)
                + ",authorityErrors:" + Authority.Errors.ToString(c) + "/" + Authority.LastError.Replace(';', ',').Replace('|', '/').Replace('=', '-')
                + ";attachmentMotion=placementsLeft:" + sAttachedPlacementsLeft.ToString(c) + ",routesLeft:" + sAttachedRoutesLeft.ToString(c)
                + ",held:fence:" + sHeldByFence.ToString(c) + "/fault:" + sHeldByFault.ToString(c) + "/run:" + sHeldByRun.ToString(c)
                + "/parented:" + sHeldByParent.ToString(c) + ",appliedByParent:" + sAppliedByParent.ToString(c)
                + ",parentAbsent:" + sRejectedParentAbsent.ToString(c) + ",retiredSkipped:" + sRetiredSkipped.ToString(c)
                + ",stopFailures:" + sAttachmentStopFailures.ToString(c) + ",nativeReturnsWaited:" + sNativeReturnsWaited.ToString(c)
                + ",recoveryStops:" + sRecoveryStops.ToString(c) + "/left:" + sRecoveryStopsLeft.ToString(c)
                + ",faultsCleared:" + sRecoveryFaultsCleared.ToString(c) + ",recoveryErrors:" + Recovery.Errors.ToString(c) + "/" + Recovery.LastError
                // This game's sim clock against the wall clock (two reads give its rate: below real time, walks and clips
                // run slow and a walking Sim moves only on frames that got a tick).
                + ";clock=ticks:" + SimClock.CurrentTicks.ToString(c) + ",utcMs:" + (DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond).ToString(c)
                + ",fastWalkFails:" + sFastWalkFails.ToString(c) + ",obstacleInterrupts:" + sObstacleInterrupts.ToString(c)
                + Reconcile.Report()
                + Authority.Report();
        }

        // Client side of Pz: the copy of a streamed Sim goes to the server's position when it is more than
        // StreamPositionDeadband away (smaller corrections are jitter), once both are at rest (SettleMirror). Each line
        // also tells the shell (MarkStreamPositioned) to keep its slower snapshot position mirror off this Sim.
        private static float StreamPositionDeadband { get { return Tunables.Get("mirror.deadband", 0.25f); } }
        private static long sStreamPositionApplies;
        private static long sStreamPositionDeadband;
        private static long sStreamPositionPostured;
        private static long sStreamPositionPostureSnaps;
        private static long sStreamFacings;
        private static string sLastPostureSnap = "none";
        // In a posture on an object (a chair, a bed, a stool) the copy's place comes from the replayed enter animation
        // and the seat settle, not from the Sim's own position: snapping it there after the enter clip moved copies out
        // of bed (Pablo, 2026-10-14). Only a copy this far away (it never took the posture) still goes there.
        // STOPGAP(boundary-recording): posture-snap a distance stands in for "the copy never took the posture"; place it from the posture's slot instead.
        private static float PostureSnapDistance { get { return Tunables.Get("mirror.posture-snap", 1.5f); } }
        private static float FacingApplyCos { get { return Tunables.Get("mirror.facing-cos", 0.985f); } }

        private static long UtcMs()
        {
            return DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
        }

        private static void MarkJoinSettled(ulong localSim, MirrorTarget pending, DateTime joined)
        {
            pending.JoinSettledUtc = joined;
            sJoinSettledUtc[localSim] = joined;
        }

        private const double MaxFacingStepDegrees = 25.0;

        private sealed class PendingFacingTurn
        {
            public Vector3 Target;
            public long LastStepTick;
        }

        private static readonly Dictionary<ulong, PendingFacingTurn> sPendingFacingTurns = new Dictionary<ulong, PendingFacingTurn>();

        private static void ApplyFacing(Sim sim, Vector3 forward)
        {
            ulong id = sim.ObjectId.Value;
            long currentTick = Simulator.TicksElapsed();
            PendingFacingTurn pendingTurn;
            if (sPendingFacingTurns.TryGetValue(id, out pendingTurn) && pendingTurn.LastStepTick == currentTick)
            {
                pendingTurn.Target = forward;
                return;
            }

            Vector3 current = sim.ForwardVector;
            float stepFx;
            float stepFz;
            bool reached = SettlePolicy.StepPlanarFacing(
                current.x, current.z, forward.x, forward.z, MaxFacingStepDegrees, out stepFx, out stepFz);
            Vector3 applied = reached ? forward : new Vector3(stepFx, 0f, stepFz);
            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.LocalContext = "facing settle";
                sim.SetForward(applied);
                sStreamFacings++;
                sFacingsSettled++;
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            if (reached)
            {
                sPendingFacingTurns.Remove(id);
                return;
            }

            if (pendingTurn == null)
            {
                pendingTurn = new PendingFacingTurn();
                sPendingFacingTurns[id] = pendingTurn;
            }

            pendingTurn.Target = forward;
            pendingTurn.LastStepTick = currentTick;
        }

        private static void StepPendingFacings()
        {
            if (sPendingFacingTurns.Count == 0)
            {
                return;
            }

            long currentTick = Simulator.TicksElapsed();
            List<ulong> ids = new List<ulong>(sPendingFacingTurns.Keys);
            for (int i = 0; i < ids.Count; i++)
            {
                ulong id = ids[i];
                PendingFacingTurn turn;
                if (!sPendingFacingTurns.TryGetValue(id, out turn) || turn.LastStepTick == currentTick)
                {
                    continue;
                }

                try
                {
                    Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                    if (sim == null || sim.HasBeenDestroyed || Reconcile.RebuildRetired(id)
                        || Vehicles.HoldsPosition(id) || IsWalking(id) || sim.IsRouting
                        || PresentationApi.ServerSimOnObject(id) || !RootPlacementAllowed(id, sim)
                        || Attachments.Order.HasRuns(id) || sOnRails.ContainsKey(id))
                    {
                        sPendingFacingTurns.Remove(id);
                        continue;
                    }

                    MirrorTarget pending;
                    sMirrorTargets.TryGetValue(id, out pending);
                    Vector3 target = (pending != null && pending.HasForward) ? pending.Forward : turn.Target;
                    if (FacingCos(sim.ForwardVector, target) >= FacingApplyCos)
                    {
                        sPendingFacingTurns.Remove(id);
                        if (pending != null)
                        {
                            ReportSettled(sim, pending);
                        }
                        continue;
                    }

                    Vector3 cur = sim.ForwardVector;
                    float stepFx;
                    float stepFz;
                    bool reached = SettlePolicy.StepPlanarFacing(
                        cur.x, cur.z, target.x, target.z, MaxFacingStepDegrees, out stepFx, out stepFz);
                    Vector3 applied = reached ? target : new Vector3(stepFx, 0f, stepFz);
                    string context = PresentationApi.LocalContext;
                    try
                    {
                        PresentationApi.LocalContext = "facing settle";
                        sim.SetForward(applied);
                        sStreamFacings++;
                        sFacingsSettled++;
                    }
                    finally
                    {
                        PresentationApi.LocalContext = context;
                    }

                    if (pending != null)
                    {
                        pending.CopyPosition = sim.Position;
                        pending.CopyForward = sim.ForwardVector;
                        pending.CopyMovedUtc = DateTime.UtcNow;
                    }

                    if (reached)
                    {
                        sPendingFacingTurns.Remove(id);
                        if (pending != null)
                        {
                            ReportSettled(sim, pending);
                        }
                    }
                    else
                    {
                        turn.Target = target;
                        turn.LastStepTick = currentTick;
                    }
                }
                catch (Exception)
                {
                    sPendingFacingTurns.Remove(id);
                }
            }
        }

        private static void ApplyPlacementAndFacing(ulong localSim, Sim sim, MirrorTarget pending, bool move, bool turn)
        {
            Vehicles.EscapeStrandedForSim(sim.ObjectId,
                PresentationApi.ServerSimStanding(localSim) || !PresentationApi.ServerSimOnObject(localSim));
            string context = PresentationApi.LocalContext;
            try
            {
                if (move)
                {
                    PresentationApi.RepairOrphanedSocializingPosture(sim);
                    PresentationApi.LocalContext = "mirror Pz";
                    float off = (sim.Position - pending.Position).Length();
                    Reconcile.NotePlaced(localSim, off, "mirror Pz");
                    SetSimPositionAndPromoteLod(sim, pending.Position);
                    sStreamPositionApplies++;
                }

                if (turn)
                {
                    ApplyFacing(sim, pending.Forward);
                }
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            pending.CopyPosition = sim.Position;
            pending.CopyForward = sim.ForwardVector;
            pending.CopyMovedUtc = DateTime.UtcNow;
        }

        private static bool TryApplyVehicleDismount(ulong localSim, Sim sim, MirrorTarget pending,
            bool onObject, bool serverStanding, long nowMs)
        {
            if (!sVehicleDismounts.ShouldApplyNow(localSim, false, IsWalking(localSim), sim.IsRouting,
                onObject, serverStanding, nowMs))
            {
                return false;
            }

            Vector3 curPos = sim.Position;
            Vector3 curFwd = sim.ForwardVector;
            bool move = pending.HasPosition && VehicleTravel.NeedsPositionCorrection(
                curPos.x, curPos.y, curPos.z, pending.Position.x, pending.Position.y, pending.Position.z,
                StreamPositionDeadband);
            bool turn = pending.HasForward && VehicleTravel.NeedsFacingCorrection(
                curFwd.x, curFwd.z, pending.Forward.x, pending.Forward.z, FacingApplyCos);
            if (move || turn)
            {
                bool standingCopy = sim.Posture == null || sim.Posture == sim.Standing;
                float off = pending.HasPosition ? (curPos - pending.Position).Length() : 0f;
                if (standingCopy && move && off >= MirrorWalkMin && off <= MirrorWalkMax
                    && StartMirrorWalk(localSim, sim, pending.Position, false, Vector3.Zero))
                {
                    pending.CopyMovedUtc = DateTime.UtcNow;
                }
                else
                {
                    ApplyPlacementAndFacing(localSim, sim, pending, move, turn);
                }

                sVehicleDismounts.MarkApplied(localSim, nowMs);
            }

            return true;
        }

        internal static void ForgetMirror(ulong localSim)
        {
            sMirrorTargets.Remove(localSim);
            sPendingFacingTurns.Remove(localSim);
        }

        private static bool RouteTurnsOn { get { return Tunables.Get("mirror.route-turn", 1.0) > 0.5; } }
        private static long sRouteTurns;
        private static long sRouteTurnsHeld;
        private static long sRouteTurnsAligned;

        // Rn|sim|fx|fz|startMs|route: the server's Sim turned in place (RouteRecorder.SendTurn). The standing copy turns
        // now, with the mirror's own turn (the game's turn to face), instead of after mirror.settle at rest; the mirror
        // also skips a Sim just out of a social, so the visit greeting's turn never reached the copies (ride 207,
        // 2026-11-17). A copy walking, on an object or running stream clips keeps the facing as the mirror's target.
        // What the line did (piece 3, lane C; WalkAnswers.Turn): Applied when the copy already faces the server's way,
        // Deferred turn while its own turn runs, mirror-settle when held for the mirror, attachment when fenced. The
        // mirror reports a deferred turn once the copy faces that way at rest (SettleMirror, ReportSettled).
        internal static ApplyAnswer ApplyRouteTurn(string[] f)
        {
            return WalkAnswers.Turn(RouteTurnPath(f));
        }

        private static TurnPath RouteTurnPath(string[] f)
        {
            if (f.Length < 5)
            {
                return TurnPath.Malformed;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ulong serverId = ulong.Parse(f[2], c);
            ObjectGuid simId = PresentationApi.ReplayObject(serverId);
            if (!simId.IsValid)
            {
                return TurnPath.Unbound;
            }

            if (Attachments.Order.IsFenced(simId.Value))
            {
                return Attachments.HoldFollowing(simId.Value, f) ? TurnPath.Fenced : TurnPath.FenceRefused;
            }

            Sim sim = simId.ObjectFromId<Sim>();
            if (sim == null)
            {
                return TurnPath.NotASim;
            }

            Vector3 forward = new Vector3(float.Parse(f[3], c), 0f, float.Parse(f[4], c));
            if (forward.x * forward.x + forward.z * forward.z < 0.01f)
            {
                return TurnPath.Malformed;
            }

            MirrorTarget pending;
            if (!sMirrorTargets.TryGetValue(simId.Value, out pending))
            {
                pending = new MirrorTarget();
                DateTime settled;
                if (sJoinSettledUtc.TryGetValue(simId.Value, out settled))
                {
                    pending.JoinSettledUtc = settled;
                    pending.JoinSeenUtc = settled;
                }
                sMirrorTargets[simId.Value] = pending;
            }

            pending.Forward = forward;
            pending.HasForward = true;
            pending.ServerMovedUtc = DateTime.UtcNow;
            pending.ServerId = serverId;
            pending.TurnOwed.Note(StampOf(f));
            if (FacingCos(sim.ForwardVector, forward) >= FacingApplyCos)
            {
                sRouteTurnsAligned++;
                return TurnPath.Aligned;
            }

            if (!RouteTurnsOn || !MirrorTurns || sOnRails.ContainsKey(simId.Value) || IsWalking(simId.Value) || sim.IsRouting
                || sim.Parent != null || !StartMirrorWalk(simId.Value, sim, sim.Position, true, forward))
            {
                sRouteTurnsHeld++;
                return TurnPath.Held;
            }

            sRouteTurns++;
            Note(simId.Value, "server's turn in place");
            return TurnPath.Started;
        }

        private static long sHeldByFence;
        private static long sHeldByFault;
        private static long sHeldByRun;
        private static long sHeldByParent;
        private static long sAppliedByParent;
        private static long sRejectedParentAbsent;

        // Piece 5 part 3: a Pz whose copy an attachment holds names its cause (the shell's AttachmentHold.Decide, in its
        // order: a pending fence, attachment; a fault mark, attachment-fault; a live run, attachment-run; a slot parent
        // with none of them, parented). A fault mark and a run belong to piece 2, a fence to piece 4's fence rule, a
        // parent to the hold rule (ReconcileRungParentSettle). A parented copy whose parent and slot are the server's at T
        // is Applied by parent (user decision 11-18: its place is its parent's, the parent's own channel). A server
        // parent this client can never have (StreamedSet: absent) is Rejected parent-absent, which the ledger retires.
        // A shell without Decide (piece 4) gets piece 4's one answer, Deferred attachment.
        private static ApplyAnswer AttachmentHoldAnswer(ulong id, ulong serverId, Sim sim)
        {
            ulong copyParent = 0uL;
            string copySlot = null;
            try
            {
                ObjectGuid parent = Slots.GetParentId(sim.ObjectId);
                if (parent.IsValid)
                {
                    copyParent = parent.Value;
                    bool bone = false;
                    copySlot = ((uint)Slots.GetParentSlot(sim.ObjectId, ref bone)).ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (Exception)
            {
                sAttachmentStopFailures++;
            }

            bool fault = Attachments.Order.IsFaulted(id);
            bool fence = Attachments.Order.Pending(id) != null;
            bool runs = Attachments.Order.HasRuns(id);
            bool parented = copyParent != 0uL || (!fence && !fault && !runs && !RootPlacementAllowed(id, sim));
            ulong parentServer = 0uL;
            ulong parentLocal = 0uL;
            string serverSlot = null;
            int state = PresentationApi.ParentUnknown;
            if (parented && !fence && !fault && !runs)
            {
                state = Reconcile.ServerParent(serverId, out parentServer, out parentLocal, out serverSlot);
            }

            bool serverKnown = state == PresentationApi.ParentNone || state == PresentationApi.ParentBound;
            // The copy's parent mapped back to a server id: the server's parent when it is this client's copy of it.
            ulong copyParentServer = copyParent != 0uL && state == PresentationApi.ParentBound && parentLocal == copyParent ? parentServer : 0uL;
            string why = Reconcile.HoldWhy(fence, fault, runs, parented, copyParentServer, copySlot, serverKnown, parentServer, serverSlot);
            if (why == null)
            {
                why = ApplyWhy.Attachment; // a piece 4 shell, or nothing it can name: piece 4's answer
            }

            if (why == ApplyWhy.Parent)
            {
                sAppliedByParent++;
                return ApplyAnswer.AppliedBy(ApplyWhy.Parent);
            }

            if (why == ApplyWhy.Parented && state == PresentationApi.ParentAbsent)
            {
                sRejectedParentAbsent++;
                return ApplyAnswer.Rejected(ApplyWhy.ParentAbsent);
            }

            if (why == ApplyWhy.Parented) sHeldByParent++;
            else if (why == ApplyWhy.AttachmentFault) sHeldByFault++;
            else if (why == ApplyWhy.AttachmentRun) sHeldByRun++;
            else sHeldByFence++;
            sAttachedPlacementsLeft++;
            return ApplyAnswer.Deferred(why);
        }

        // The server's parent of serverId's Sim at T is one this client can never have (StreamedSet: absent).
        private static bool ServerParentAbsent(ulong serverId)
        {
            ulong parentServer;
            ulong parentLocal;
            string slot;
            return Reconcile.ServerParent(serverId, out parentServer, out parentLocal, out slot) == PresentationApi.ParentAbsent;
        }

        // A line's stamp: the server's seq in field 0 (0 for the late-join history, which owes the ledger nothing).
        private static long StampOf(string[] f)
        {
            long stamp;
            return f.Length > 0 && long.TryParse(f[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out stamp) ? stamp : 0L;
        }

        // Pz|sim|x|y|z[|fx|fy|fz]: the server's Sim's place. What the line did (sync-rework piece 3): Applied only when the
        // copy now stands where the line says (placed, snapped, or already within the deadband or the posture's
        // tolerance); Deferred when a walk, an attachment, a posture or the mirror's settle owns the place for now.
        internal static ApplyAnswer ApplyStreamPosition(string[] f)
        {
            if (f.Length < 6)
            {
                return ApplyAnswer.Rejected(ApplyWhy.Malformed);
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ulong serverId = ulong.Parse(f[2], c);
            ObjectGuid simId = PresentationApi.ReplayObject(serverId);
            if (!simId.IsValid)
            {
                return ApplyAnswer.Rejected(ApplyWhy.Unbound);
            }

            Sim sim = simId.ObjectFromId<Sim>();
            if (sim == null)
            {
                return ApplyAnswer.Rejected(ApplyWhy.NotASim);
            }

            Vehicles.ReleaseIfStale(simId.Value);
            if (Vehicles.HoldsPosition(simId.Value))
            {
                sMirrorTargets.Remove(simId.Value);
                sVehicleDismounts.OnVehicleHold(simId.Value);
                return ApplyAnswer.Applied();
            }

            PresentationApi.MarkStreamPositioned(simId.Value);
            Vector3 target = new Vector3(float.Parse(f[3], c), float.Parse(f[4], c), float.Parse(f[5], c));
            if (!WalkTrack.IsFiniteNumber(target.x) || !WalkTrack.IsFiniteNumber(target.y) || !WalkTrack.IsFiniteNumber(target.z))
            {
                return ApplyAnswer.Rejected(ApplyWhy.Malformed);
            }

            if (VehicleTravel.IsOutOfWorldPosition(target.x, target.y, target.z))
            {
                return ApplyAnswer.Applied(); // Out-of-world sentinel during lot/car transition: never move pending or copy there.
            }

            Vehicles.EscapeStrandedForSim(simId,
                PresentationApi.ServerSimStanding(simId.Value) || !PresentationApi.ServerSimOnObject(simId.Value));
            PromoteLotAndSimLod(sim, target);
            // How far this copy is from the server's Sim at this point of the timeline, for every copy (CopyLag).
            Vector3 off = sim.Position - target;
            off.y = 0f;
            ClientRoute walk = null;
            int copyState = sim.Parent != null ? 2 : (sClientRoutes.TryGetValue(simId.Value, out walk) && walk.Running ? 1 : 0);
            CopyLag.Note(simId.Value, off.Length(), copyState);
            if (copyState == 1)
            {
                PlanFollow(walk, off, sim.Position);
                NotePace(simId.Value, sim, walk);
                NoteStuck(simId.Value, sim, walk, target);
            }
            // The server's Sim's newest place and facing, always (also mid-walk: a target left from before a walk would pull
            // the copy back to where the walk began). SettleMirror applies them once both are at rest.
            MirrorTarget pending;
            if (!sMirrorTargets.TryGetValue(simId.Value, out pending))
            {
                pending = new MirrorTarget();
                DateTime settled;
                if (sJoinSettledUtc.TryGetValue(simId.Value, out settled))
                {
                    pending.JoinSettledUtc = settled;
                    pending.JoinSeenUtc = settled;
                }
                sMirrorTargets[simId.Value] = pending;
            }

            long sampleMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (copyState == 1 && f.Length > 8)
            {
                NoteWalkError(sim.Position, target, float.Parse(f[6], c), float.Parse(f[8], c), pending, sampleMs);
            }

            pending.SampleMs = sampleMs;
            // Once the server records its walks where the native follower reports them (Rm, ReplayRouteMotion), the
            // tracker takes its points from there only: one source, with facing, at the follower's own rate.
            if (TrackOn && !sRouteMotionSeen)
            {
                TrackRecord(simId.Value, sampleMs, target);
            }

            if (!pending.HasPosition || (pending.Position - target).Length() >= PositionStep)
            {
                pending.ServerMovedUtc = DateTime.UtcNow;
            }

            pending.Position = target;
            pending.HasPosition = true;
            // The mirror owes the ledger this line's stamp until the copy stands at this target at rest (lane B).
            pending.ServerId = serverId;
            pending.PositionOwed.Note(StampOf(f));
            if (f.Length > 8)
            {
                Vector3 forward = new Vector3(float.Parse(f[6], c), 0f, float.Parse(f[8], c));
                if (forward.x * forward.x + forward.z * forward.z > 0.01f)
                {
                    if (!pending.HasForward || FacingCos(pending.Forward, forward) < ForwardStepCos)
                    {
                        pending.ServerMovedUtc = DateTime.UtcNow;
                    }

                    pending.Forward = forward;
                    pending.HasForward = true;
                }
            }

            if (!RootPlacementAllowed(simId.Value, sim) || Attachments.Order.HasRuns(simId.Value))
            {
                return AttachmentHoldAnswer(simId.Value, serverId, sim);
            }

            if (sOnRails.ContainsKey(simId.Value))
            {
                if (!Rails && !Authority.OnRails(simId.Value))
                {
                    // Switched off mid-walk, or the authority's walk on rails is over: the mirror takes the copy from here.
                    sOnRails.Remove(simId.Value);
                }
                else
                {
                    float railStep = (sim.Position - target).Length();
                    if (railStep > sRailsMaxStep)
                    {
                        sRailsMaxStep = railStep;
                    }

                    string railContext = PresentationApi.LocalContext;
                    try
                    {
                        PresentationApi.LocalContext = "rails";
                        Reconcile.NotePlaced(simId.Value, railStep, "rails");
                        SetSimPositionAndPromoteLod(sim, target);
                        if (pending.HasForward)
                        {
                            sim.SetForward(pending.Forward);
                        }
                    }
                    finally
                    {
                        PresentationApi.LocalContext = railContext;
                    }
                    sRailsPlaced++;
                    return ApplyAnswer.Applied();
                }
            }

            // A client route (route stream) walks this Sim to the server's goal; its end puts the copy where the server's
            // walk ended (ReleaseRouteHold).
            if (IsRouteHeldCore(simId.Value, target))
            {
                return ApplyAnswer.Deferred(ApplyWhy.ClientWalk);
            }

            if (TryApplyVehicleDismount(simId.Value, sim, pending,
                PresentationApi.ServerSimOnObject(simId.Value), PresentationApi.ServerSimStanding(simId.Value), UtcMs()))
            {
                return ApplyAnswer.Applied();
            }

            float distance = (sim.Position - target).Length();
            if (PresentationApi.ServerSimOnObject(simId.Value))
            {
                if (distance <= PostureSnapDistance)
                {
                    sStreamPositionPostured++;
                    return ApplyAnswer.Applied(); // within the posture's tolerance of the server's place
                }

                if (PresentationApi.ServerSimRecentlyPostured(simId.Value))
                {
                    sStreamPositionPostured++;
                    return ApplyAnswer.Deferred(ApplyWhy.Posture);
                }

                string postureContext = PresentationApi.LocalContext;
                try
                {
                    PresentationApi.LocalContext = "mirror posture snap";
                    Reconcile.NotePlaced(simId.Value, (sim.Position - target).Length(), "mirror posture snap");
                    SetSimPositionAndPromoteLod(sim, target);
                    // The facing too: a late joiner's history replays the get-in clip from the pose the join already placed
                    // (sleep-bed, client 2, 2026-10-21: one 2.43 m snap, the copy's root left facing the other way; the body in
                    // bed looked right, the root shows when the Sim gets up).
                    if (pending.HasForward)
                    {
                        sim.SetForward(pending.Forward);
                    }
                }
                finally
                {
                    PresentationApi.LocalContext = postureContext;
                }
                sStreamPositionPostureSnaps++;
                sLastPostureSnap = (sim.FullName ?? "?").Replace(' ', '_') + ":" + distance.ToString("F2", c) + "m";
                return ApplyAnswer.Applied();
            }

            if (!PresentationApi.ServerSimStanding(simId.Value) && PresentationApi.ServerSimRecentlyPostured(simId.Value))
            {
                sStreamPositionPostured++;
                return ApplyAnswer.Deferred(ApplyWhy.Posture);
            }

            if (distance <= StreamPositionDeadband)
            {
                sStreamPositionDeadband++;
                return ApplyAnswer.Applied(); // the copy is already where the line says
            }

            // Kept as the mirror's target: SettleMirror places the copy once it and the server's Sim are at rest.
            return ApplyAnswer.Deferred(ApplyWhy.MirrorSettle);
        }

        // The position mirror's corrections (place: standing; facing: standing, or in a posture without an object, a
        // conversation; seated and lying copies sit and face the way their seat settle and animation put them) wait
        // until a difference lasts MirrorSettle with the copy and the server's Sim both at rest: the server's Sim sent
        // no new place or facing, the copy is not walking and nothing else moved or turned it (its own animation's root
        // motion). The copy's animations move it as the server's moved the Sim; corrected straight away, sitting down
        // after a walk pulled the copy 0.27 m and turned it 101 degrees mid-clip (motion watch, sit-dining, 2026-10-14),
        // and a social's turn snapped round and back every second.
        // What kind of error a walking copy has (sync architecture review 2026-11-15, stage 0b): each position sample of a
        // Sim whose copy is in a walk of its own, split along the server's direction of travel (above 0: the copy is
        // behind) and across it (the copy is on another line), and the along part as time at the server's speed between
        // its last two samples. A copy that only started late is behind by a steady time and nothing across.
        private static long sErrN, sErrBehind, sErrAhead, sErrTimed;
        private static double sErrAlong, sErrAcross, sErrLagMs, sErrEpoch;

        private static void NoteWalkError(Vector3 copy, Vector3 server, float fx, float fz, MirrorTarget last, long nowMs)
        {
            double epoch = Tunables.Get("telemetry.epoch", 0.0);
            if (epoch != sErrEpoch)
            {
                sErrEpoch = epoch;
                sErrN = 0; sErrBehind = 0; sErrAhead = 0; sErrTimed = 0;
                sErrAlong = 0.0; sErrAcross = 0.0; sErrLagMs = 0.0;
            }

            float len = (float)Math.Sqrt(fx * fx + fz * fz);
            if (len < 0.1f)
            {
                return;
            }

            fx /= len;
            fz /= len;
            float dx = server.x - copy.x, dz = server.z - copy.z;
            float along = dx * fx + dz * fz;
            float across = Math.Abs(dx * fz - dz * fx);
            if (float.IsNaN(along) || float.IsNaN(across) || Math.Abs(along) > 100f || across > 100f)
            {
                return; // one of the two is at the hidden spot: not a walking error
            }

            sErrN++;
            sErrAlong += along;
            sErrAcross += across;
            if (along > 0.3f) sErrBehind++;
            else if (along < -0.3f) sErrAhead++;
            if (last != null && last.HasPosition && last.SampleMs > 0)
            {
                long dt = nowMs - last.SampleMs;
                float mx = server.x - last.Position.x, mz = server.z - last.Position.z;
                float moved = (float)Math.Sqrt(mx * mx + mz * mz);
                if (dt >= 50 && dt <= 2000 && moved > 0.1f)
                {
                    double speed = moved / (dt / 1000.0);
                    if (speed > 0.5 && speed < 8.0)
                    {
                        sErrLagMs += along / speed * 1000.0;
                        sErrTimed++;
                    }
                }
            }
        }

        // The corrected follower (sync architecture review 2026-11-15, spike B). A copy walks the server's path with the
        // game's own route follower, which sets the pace from the copy's animation: nothing ties it to where the
        // server's Sim is, so a copy runs ahead or falls behind by a few tenths of a metre to several metres (stage 0:
        // along the path 0.24 to 0.29 m mean, 31% of samples more than 0.3 m ahead; unwatched copies 2 to 4 m). The
        // game has no walk speed for a Sim to set. Its follower does move a Sim from wherever the Sim is, though
        // (NudgeProbe, boot claude-stage0d: 30 moves of 2 cm across and of 3 cm along were kept, the copy stayed
        // routing, steered back and ended at the goal). So with walk.follow 1, at each position sample of a walking
        // copy the distance to the server's Sim is taken, walk.follow-gain of it is planned as a move, and a task
        // gives that move in small parts each simulator tick over walk.follow-span-ms. A part is never more than
        // walk.follow-share of what the follower itself moved the copy that tick, nor walk.follow-max-step: the pace
        // changes, the copy never slides while it stands and never walks backwards. Nothing is given in a portal leg
        // (a door, stairs), while a stop is asked for or held, in a turn, when the copy is carried, or when the two are
        // further apart than walk.follow-max-gap (something else is wrong; the walk's end deals with it).
        // On by default since 2026-11-16, with a part of at most 1/128 m a tick and the last stretch at 8 m: the
        // setting of the 16 passes of 16 valid two-lots-travel-stability rides on two boots (series g and h).
        // walk.follow 0 turns the follower off.
        private static bool FollowOn { get { return Tunables.Get("walk.follow", 1.0) >= 1.0; } }
        private static float FollowGain { get { return Tunables.Get("walk.follow-gain", 0.6f); } }
        private static float FollowSpanMs { get { return Tunables.Get("walk.follow-span-ms", 250f); } }
        private static float FollowShare { get { return Tunables.Get("walk.follow-share", 0.125f); } }
        private static float FollowMaxStep { get { return Tunables.Get("walk.follow-max-step", 0.0078125f); } }
        private static float FollowMaxError { get { return Tunables.Get("walk.follow-max-gap", 3f); } }
        private static float FollowDeadband { get { return Tunables.Get("walk.follow-deadband", 0.05f); } }
        // The walk's last stretch (metres before the goal; 0 = off). The game's route follower ends a walk by its own
        // count of the ground covered: what the follower gave along the walk is not in that count. A copy held back
        // by 0.10 m in all began its stop one step early, stood 0.10 to 0.15 m short of the goal and crept there over
        // a second (rides 201355, 011939 both clients, 012756-c2: the scorer's 0.06x pace and jitter by the car). So
        // inside this stretch the follower stops following the server's Sim and gives back what it took, forward or
        // back, within the same share of the copy's stride: the copy ends where its own route ends.
        // Measured on boot claude-pay2 (the walk's end notes the sums): 0.32 and 0.33 m taken in the last leg, the
        // copies 0.25 m short (ride 015024); with the stretch at 4 m, 0.11 and 0.27 m taken and given back, the
        // copies 0.02 and 0.08 m from the goal and no creep (rides 015502, 020401). The count restarts with each
        // leg: a door or stairs leg puts the copy on its slots anew.
        // 8 m by default since 2026-11-16 (the setting of series g and h).
        private static float FollowEndZone { get { return Tunables.Get("walk.follow-end-zone", 8f); } }
        private static long sFollowPaybacks;
        private static bool sFollowTask;
        private static int sFollowGeneration;
        private static long sFollowPlans, sFollowSteps, sFollowSkips, sFollowErrors;
        private static double sFollowMetres, sFollowEpoch;
        private static readonly List<ulong> sFollowIds = new List<ulong>();

        // What sets a walking copy's pace, for the record (walk.pace-notes, 1 by default; a note only on a change, at
        // most PaceNotesMax a walk). The pace is the game's own: the leg's walk style (FollowRouteAction.mWalkStyle,
        // taken from the Sim's request when the leg starts), its steering's (SimSteeringAdaptor.WalkStyle, which a
        // walk-style change mid-leg rewrites through ForceUpdateWalkStyle) and what the native follower moves the
        // copy by (Route.IsObjectRouting's velocity). In sleep-bed (2026-11-16, motion 062513) client 1's copy went
        // from 6.15 to 4.35 cm a tick mid-leg, after one tick without a move, with no note or event at that moment;
        // the server's Sim and client 2's copy kept 6.15. These notes name which of the three changed, and every
        // route event the native follower sent the copy's leg (RoutingComponent.OnRoutingEvent).
        private static bool PaceNotesOn { get { return Tunables.Get("walk.pace-notes", 1.0) >= 1.0; } }
        private const int PaceNotesMax = 60;
        private static long sPaceErrors;
        private static readonly Dictionary<ulong, PaceHook> sPaceHooks = new Dictionary<ulong, PaceHook>();

        // One listener a copy, on its routing component's event; it takes itself off at the first event that comes
        // when the copy has no running walk (or the notes are off).
        private sealed class PaceHook
        {
            private readonly ulong mSim;
            private readonly RoutingComponent mRouting;
            private readonly RoutingComponent.RouteEventCallback mCallback;

            public PaceHook(ulong sim, RoutingComponent routing)
            {
                mSim = sim;
                mRouting = routing;
                mCallback = new RoutingComponent.RouteEventCallback(OnEvent);
                routing.OnRoutingEvent += mCallback;
            }

            private void OnEvent(RouteEvent re)
            {
                try
                {
                    ClientRoute walk;
                    if (!PaceNotesOn || !sClientRoutes.TryGetValue(mSim, out walk) || !walk.Running)
                    {
                        mRouting.OnRoutingEvent -= mCallback;
                        sPaceHooks.Remove(mSim);
                        return;
                    }

                    if (re == null)
                    {
                        return;
                    }

                    if ((int)re.EventType == 4)
                    {
                        walk.PaceTravelEvents++; // travelling: counted, not noted
                        return;
                    }

                    if (walk.PaceNotes >= PaceNotesMax)
                    {
                        return;
                    }

                    walk.PaceNotes++;
                    CultureInfo c = CultureInfo.InvariantCulture;
                    Note(mSim, "walk event: " + re.EventType.ToString() + " (" + ((int)re.EventType).ToString(c) + ") data " + re.Data.ToString(c) + "/" + re.Data2.ToString(c)
                        + " left " + re.DistanceRemaining.ToString("F2", c) + " m, travelling events " + walk.PaceTravelEvents.ToString(c));
                }
                catch (Exception)
                {
                    sPaceErrors++;
                }
            }
        }

        private static void NotePace(ulong id, Sim sim, ClientRoute walk)
        {
            if (walk == null || !PaceNotesOn)
            {
                return;
            }

            try
            {
                if (!sPaceHooks.ContainsKey(id) && sim.RoutingComponent != null)
                {
                    sPaceHooks[id] = new PaceHook(id, sim.RoutingComponent);
                }

                if (walk.PaceNotes >= PaceNotesMax)
                {
                    return;
                }

                FollowRouteAction leg = FollowedLeg(sim);
                SimSteeringAdaptor steering = leg == null ? null : leg.SteeringAdaptor as SimSteeringAdaptor;
                SimRoutingComponent rc = sim.SimRoutingComponent;
                Vector3 at = new Vector3(0f, 0f, 0f);
                Vector3 velocity = new Vector3(0f, 0f, 0f);
                bool routing = Route.IsObjectRouting(sim.ObjectId, ref at, ref velocity);
                velocity.y = 0f;
                float speed = routing ? velocity.Length() : 0f;
                if (float.IsNaN(speed))
                {
                    speed = -1f;
                }

                string sig = (leg == null ? "no leg" : leg.GetType().Name + " " + leg.mWalkStyle.ToString())
                    + ", steering " + (steering == null ? "-" : steering.WalkStyle.ToString())
                    + ", sim " + (rc == null ? "-" : rc.CurrentWalkStyle.ToString());
                bool newLeg = !object.ReferenceEquals(leg, walk.PaceLeg);
                float larger = Math.Max(Math.Abs(speed), Math.Abs(walk.PaceSpeed));
                bool newSpeed = larger > 0.0001f && Math.Abs(speed - walk.PaceSpeed) > 0.2f * larger;
                if (!newLeg && !newSpeed && sig == walk.PaceSig)
                {
                    return;
                }

                walk.PaceLeg = leg;
                walk.PaceSig = sig;
                walk.PaceSpeed = speed;
                walk.PaceNotes++;
                Note(id, "walk pace: " + sig + (newLeg ? ", new leg" : "") + ", native velocity " + speed.ToString("F3", CultureInfo.InvariantCulture));
            }
            catch (Exception)
            {
                sPaceErrors++;
            }
        }

        // A copy whose walk runs but does not move while the server's Sim does (walk.stuck-notes, 1 by default): ride
        // rig-223 (2026-11-17, motion 152646) had the copy stand 2 m short of the taxi for 2 s on a walk of its own
        // after the server's obstacle stops, with no pace note (the native follower kept reporting a speed) and no
        // event. The note names the leg, the native route's speed, how far the server's Sim is, and what stands within
        // StuckRadius of the copy (the objects that can block a client's own route), so the cause is read, not guessed.
        // At most StuckNotesMax a walk; stuck in the walk report.
        private static bool StuckNotesOn { get { return Tunables.Get("walk.stuck-notes", 1.0) >= 1.0; } }
        private const int StuckNotesMax = 4;
        private const long StuckMs = 500L;
        private const float StuckMoved = 0.05f;
        private const float StuckServerMoved = 0.3f;
        private const float StuckRadius = 2f;
        private const int StuckObjectsShown = 6;
        private static long sWalkStuck;

        private static void NoteStuck(ulong id, Sim sim, ClientRoute walk, Vector3 target)
        {
            if (walk == null || !StuckNotesOn)
            {
                return;
            }

            try
            {
                long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                Vector3 here = sim.Position;
                if (!walk.StuckArmed || Level(here - walk.StuckAt) > StuckMoved)
                {
                    walk.StuckArmed = true;
                    walk.StuckAt = here;
                    walk.StuckTarget = target;
                    walk.StuckSinceMs = now;
                    return;
                }

                if (now - walk.StuckSinceMs < StuckMs || Level(target - walk.StuckTarget) < StuckServerMoved)
                {
                    return;
                }

                sWalkStuck++;
                long stoodMs = now - walk.StuckSinceMs;
                walk.StuckSinceMs = now;
                walk.StuckTarget = target;
                if (walk.StuckNotes >= StuckNotesMax)
                {
                    return;
                }

                walk.StuckNotes++;
                CultureInfo c = CultureInfo.InvariantCulture;
                FollowRouteAction leg = FollowedLeg(sim);
                Vector3 at = new Vector3(0f, 0f, 0f);
                Vector3 velocity = new Vector3(0f, 0f, 0f);
                bool routing = Route.IsObjectRouting(sim.ObjectId, ref at, ref velocity);
                velocity.y = 0f;
                Note(id, "walk stuck " + stoodMs.ToString(c) + " ms at " + here.x.ToString("F2", c) + "," + here.z.ToString("F2", c)
                    + " while the server's Sim moved; leg " + (leg == null ? "none" : leg.GetType().Name)
                    + ", native " + (routing ? "routing at " + velocity.Length().ToString("F2", c) + " m/s" : "not routing")
                    + ", the server's Sim " + Level(target - here).ToString("F2", c) + " m away; near: " + NearObjects(sim, here));
            }
            catch (Exception)
            {
                sPaceErrors++;
            }
        }

        private static float Level(Vector3 v)
        {
            v.y = 0f;
            return v.Length();
        }

        // The objects within StuckRadius of a spot, nearest first: Type#id@distance (a Sim also says whether it routes).
        private static string NearObjects(Sim self, Vector3 spot)
        {
            GameObject[] near = Sims3.Gameplay.Queries.GetObjects<GameObject>(spot, StuckRadius);
            if (near == null || near.Length == 0)
            {
                return "nothing";
            }

            List<GameObject> found = new List<GameObject>();
            List<float> distances = new List<float>();
            for (int i = 0; i < near.Length; i++)
            {
                GameObject o = near[i];
                if (o == null || object.ReferenceEquals(o, self))
                {
                    continue;
                }

                float distance = Level(o.Position - spot);
                int at = 0;
                while (at < distances.Count && distances[at] <= distance)
                {
                    at++;
                }

                found.Insert(at, o);
                distances.Insert(at, distance);
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            string text = "";
            for (int i = 0; i < found.Count && i < StuckObjectsShown; i++)
            {
                GameObject o = found[i];
                Sim other = o as Sim;
                string extra = "";
                if (other != null)
                {
                    Vector3 oat = new Vector3(0f, 0f, 0f);
                    Vector3 ov = new Vector3(0f, 0f, 0f);
                    extra = Route.IsObjectRouting(other.ObjectId, ref oat, ref ov) ? "(routing)" : "(still)";
                }

                text += (text.Length > 0 ? " " : "") + o.GetType().Name + extra + "#" + o.ObjectId.Value.ToString(c) + "@" + distances[i].ToString("F2", c);
            }

            if (found.Count > StuckObjectsShown)
            {
                text += " +" + (found.Count - StuckObjectsShown).ToString(c) + " more";
            }

            return text.Length == 0 ? "nothing" : text;
        }

        // off: the copy's place minus the server's Sim's, level, at a position sample of a copy in a walk of its own.
        private static void PlanFollow(ClientRoute walk, Vector3 off, Vector3 here)
        {
            if (walk == null)
            {
                return;
            }

            // walk.track 1: the tracker alone moves a walking copy (one mover; the follower would pull the other way).
            if (!FollowOn || TrackOn)
            {
                walk.FollowUntilMs = 0L;
                return;
            }

            float zone = FollowEndZone;
            bool paying = false;
            if (zone > 0f && !walk.TurnOnly)
            {
                Vector3 toGoal = walk.Goal - here;
                toGoal.y = 0f;
                float left = toGoal.Length();
                if (!float.IsNaN(left) && left <= zone)
                {
                    float debt = walk.FollowLegBack - walk.FollowLegForward; // the copy is this far behind its leg's own count
                    if (left < 0.05f || Math.Abs(debt) < 0.01f)
                    {
                        walk.FollowUntilMs = 0L;
                        return;
                    }

                    off = toGoal * (0f - debt / left / FollowGain); // planned below as gain times this, towards the goal
                    paying = true;
                    sFollowPaybacks++;
                }
            }

            float distance = off.Length();
            if (float.IsNaN(distance) || (!paying && distance < FollowDeadband) || distance > FollowMaxError)
            {
                walk.FollowUntilMs = 0L;
                return;
            }

            double epoch = Tunables.Get("telemetry.epoch", 0.0);
            if (epoch != sFollowEpoch)
            {
                sFollowEpoch = epoch;
                sFollowPlans = 0; sFollowSteps = 0; sFollowSkips = 0; sFollowMetres = 0.0;
            }

            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            if (walk.FollowUntilMs == 0L)
            {
                walk.FollowHasPlace = false; // no stride is measured across a gap
            }

            walk.FollowLeft = off * (0f - FollowGain);
            walk.FollowFromMs = now;
            walk.FollowUntilMs = now + (long)FollowSpanMs;
            sFollowPlans++;
            if (!sFollowTask)
            {
                sFollowTask = true;
                try
                {
                    if (!Simulator.AddObject(new OneShotFunctionTask(new Function(FollowLoop))).IsValid)
                    {
                        sFollowTask = false;
                    }
                }
                catch (Exception)
                {
                    sFollowTask = false;
                    sFollowErrors++;
                }
            }
        }

        // One task for every walking copy; it ends after about 20 s with nothing to give, and on a reset.
        private static void FollowLoop()
        {
            int generation = sFollowGeneration;
            int idle = 0;
            try
            {
                while (generation == sFollowGeneration && idle < 600)
                {
                    Simulator.Sleep(0);
                    if (!FollowOn || sClientRoutes.Count == 0)
                    {
                        idle++;
                        continue;
                    }

                    sFollowIds.Clear();
                    foreach (KeyValuePair<ulong, ClientRoute> pair in sClientRoutes)
                    {
                        if (pair.Value.Running && pair.Value.FollowUntilMs != 0L)
                        {
                            sFollowIds.Add(pair.Key);
                        }
                    }

                    if (sFollowIds.Count == 0)
                    {
                        idle++;
                        continue;
                    }

                    idle = 0;
                    long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                    for (int i = 0; i < sFollowIds.Count; i++)
                    {
                        FollowStep(sFollowIds[i], now);
                    }
                }
            }
            catch (Exception)
            {
                sFollowErrors++;
            }
            finally
            {
                sFollowTask = false;
            }
        }

        private static void FollowStep(ulong id, long now)
        {
            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(id, out entry) || !entry.Running)
            {
                return;
            }

            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                if (sim != null && !sim.HasBeenDestroyed && !entry.TurnOnly)
                {
                    TraceStepOf(id, entry, sim.Position, now, false); // the follower trace, portal legs too (the leg receipt)
                }

                if (sim == null || sim.HasBeenDestroyed || !sim.IsRouting || sim.Parent != null || entry.TurnOnly || entry.StopRequested
                    || entry.HaltPending || entry.StopHeld || entry.StairObject != null || FollowedLeg(sim) is PortalAction)
                {
                    entry.FollowUntilMs = 0L;
                    sFollowSkips++;
                    return;
                }

                Vector3 here = sim.Position;
                if (!entry.FollowHasPlace)
                {
                    entry.FollowHasPlace = true;
                    entry.FollowPlace = here;
                    entry.FollowFromMs = now;
                    return;
                }

                Vector3 strode = here - entry.FollowPlace;
                strode.y = 0f;
                float stride = strode.Length();
                long dt = now - entry.FollowFromMs;
                long span = entry.FollowUntilMs - entry.FollowFromMs;
                entry.FollowFromMs = now;
                entry.FollowPlace = here;
                Vector3 want = entry.FollowLeft;
                want.y = 0f;
                float wantLength = want.Length();
                bool over = now >= entry.FollowUntilMs;
                if (wantLength < 0.002f)
                {
                    entry.FollowUntilMs = 0L;
                    return;
                }

                float step = wantLength * (span <= 0L || dt >= span ? 1f : (float)dt / (float)span);
                float cap = Math.Min(FollowMaxStep, stride * FollowShare);
                if (step > cap)
                {
                    step = cap;
                }

                if (dt > 0L && step >= 0.001f)
                {
                    Vector3 move = want * (step / wantLength);
                    Vector3 put = new Vector3(here.x + move.x, here.y, here.z + move.z);
                    sim.SetPosition(put);
                    entry.FollowPlace = put;
                    entry.FollowLeft = want - move;
                    if (stride > 0.0001f)
                    {
                        float along = (move.x * strode.x + move.z * strode.z) / stride;
                        float across = (move.x * strode.z - move.z * strode.x) / stride;
                        if (along >= 0f) { entry.FollowForward += along; entry.FollowLegForward += along; }
                        else { entry.FollowBack -= along; entry.FollowLegBack -= along; }
                        entry.FollowAcross += Math.Abs(across);
                        entry.FollowParts++;
                    }

                    sFollowSteps++;
                    sFollowMetres += step;
                }

                if (over)
                {
                    entry.FollowUntilMs = 0L; // what was not given is dropped: the next sample plans from what is true then
                }
            }
            catch (Exception)
            {
                entry.FollowUntilMs = 0L;
                sFollowErrors++;
            }
        }

        private static string FollowReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            return (FollowOn ? "on" : "off") + " plans " + sFollowPlans.ToString(c) + " steps " + sFollowSteps.ToString(c) + " moved " + sFollowMetres.ToString("F2", c)
                + " m skipped " + sFollowSkips.ToString(c) + " paybacks " + sFollowPaybacks.ToString(c) + " errors " + sFollowErrors.ToString(c) + (sFollowTask ? " task" : "");
        }

        // walk.track (WalkTrack.cs; Round 1 travel experiment, internal documentation
        // section 4). 0 by default: nothing below runs, the follower (walk.follow) works as before. 1: each simulator update
        // a copy in a walk of the server's that is routing, not carried and not in a stair climb is put where the server's
        // Sim was walk.track-delay-ms ago by the Pz positions as the playout applied them, at most walk.track-max-step from
        // where it was put the update before, facing the way it moves (at most walk.track-turn-dps); further than
        // walk.track-max-gap the walk is left as today. The copy's own route still runs (the routing flag stays true); its
        // stop and its steering no longer decide where it is. After the server's walk ended (Re) the copy plays the rest of
        // the buffered trajectory with its route still running, and the tracker stops the route when the copy reaches the
        // trajectory's end (or walk.track-delay-ms + walk.track-drain-grace-ms after Re); a halt (Rh) is left to that.
        //
        // The delay (350 ms) is above the server's Pz interval: PublishPositions runs once per 250 ms observe cycle
        // (ServerHostMain PushPages / the recorder dump), so a delay under 250 ms plus the batch jitter runs past the newest
        // point for part of every cycle and the copy stands still there (the review of b3e12add: 100 ms gave stutter five
        // times a second in motion_watch). The cost: the copy is 350 ms behind the playout, and the walk's end 350 ms later.
        private static bool TrackOn { get { return WalkTrack.On(Tunables.Get("walk.track", 0.0)); } }
        // Once the record of the walk (Rm) is taken on arrival (TakeRouteMotion), its points are on the stream's timeline,
        // and the copy shows them the shared line delay later, like every other line: one hold, not the line delay and
        // then walk.track-delay-ms on top (live 2026-12-04: the copy ran 400-450 ms behind the server's 200 ms hold).
        private static float TrackDelayMs
        {
            get { return sRouteMotionOnArrival ? (float)ShellLineDelay.Ms() : Tunables.Get("walk.track-delay-ms", WalkTrack.DefaultDelayMs); }
        }
        private static float TrackMaxStep { get { return Tunables.Get("walk.track-max-step", WalkTrack.DefaultMaxStep); } }
        private static float TrackMaxGap { get { return Tunables.Get("walk.track-max-gap", WalkTrack.DefaultMaxGap); } }
        private static float TrackTurnDps { get { return Tunables.Get("walk.track-turn-dps", WalkTrack.DefaultTurnDps); } }
        private static float TrackDrainGraceMs { get { return Tunables.Get("walk.track-drain-grace-ms", WalkTrack.DefaultDrainGraceMs); } }
        private static readonly Dictionary<ulong, WalkTrackBuffer> sTrackBuffers = new Dictionary<ulong, WalkTrackBuffer>();
        private static readonly List<ulong> sTrackIds = new List<ulong>();
        private static bool sTrackTask;
        private static int sTrackGeneration;
        private static int sTrackIdle;
        private static double sTrackEpoch;
        // Per telemetry.epoch: points kept, updates looked at, moves, holds, skips (not routing, carried, climbing), no
        // data, give-ups, the largest update step and error, the mean error over moves; walks ended (the walk's end with
        // the copy's distance from the server's end: the largest, and how many were still over walk.end-snap and
        // snapped); route ends while the tracker held the copy (the copy's route returned, error then: the largest).
        // Buffer: points that jumped (older points cleared), stand points put first, seeds moved back; new walks seeded,
        // kept (contiguous re-route), pruned (from before a placement), reseeded (after a stand). Drain: routes the
        // tracker stopped at the trajectory's end, and by the timeout; halts left to the drain. Turns: the largest turn
        // in one update. Native drift: between two of the tracker's updates, how far the copy's own route moved it from
        // where the tracker put it (updates with over 1 cm, the mean and the largest) and turned it (the largest, updates
        // over 2 degrees). Non-zero drift says the route stepped the copy between the tracker and the next update's
        // sample, so the scorer sees the route's step, not the tracker's.
        private static long sTrackPoints, sTrackTicks, sTrackMoves, sTrackHolds, sTrackSkips, sTrackClimbSkips, sTrackNoData, sTrackGiveUps, sTrackErrors;
        private static long sTrackEnds, sTrackEndSnaps, sTrackRouteEnds;
        private static long sTrackJumps, sTrackStands, sTrackRestamps, sTrackSeeded, sTrackKept, sTrackPruned, sTrackReseeded;
        private static long sTrackDrains, sTrackDrainTimeouts, sTrackHaltsLeft, sTrackTurns, sTrackRecordedEnds;
        private static long sTrackDriftN, sTrackDriftTicks, sTrackTurnDriftTicks;
        private static double sTrackErrSum, sTrackDriftSum;
        private static float sTrackStepMax, sTrackErrMax, sTrackEndOffMax, sTrackRouteEndErrMax, sTrackTurnMax, sTrackDriftMax, sTrackTurnDriftMax;

        private static void TrackEpoch()
        {
            double epoch = Tunables.Get("telemetry.epoch", 0.0);
            if (epoch == sTrackEpoch)
            {
                return;
            }

            sTrackEpoch = epoch;
            sTrackPoints = 0; sTrackTicks = 0; sTrackMoves = 0; sTrackHolds = 0; sTrackSkips = 0; sTrackClimbSkips = 0; sTrackNoData = 0;
            sTrackGiveUps = 0; sTrackEnds = 0; sTrackEndSnaps = 0; sTrackRouteEnds = 0;
            sTrackJumps = 0; sTrackStands = 0; sTrackRestamps = 0; sTrackSeeded = 0; sTrackKept = 0; sTrackPruned = 0; sTrackReseeded = 0;
            sTrackDrains = 0; sTrackDrainTimeouts = 0; sTrackHaltsLeft = 0; sTrackTurns = 0; sTrackRecordedEnds = 0;
            sTrackDriftN = 0; sTrackDriftTicks = 0; sTrackTurnDriftTicks = 0; sTrackDriftSum = 0.0;
            sTrackErrSum = 0.0; sTrackStepMax = 0f; sTrackErrMax = 0f; sTrackEndOffMax = 0f; sTrackRouteEndErrMax = 0f;
            sTrackTurnMax = 0f; sTrackDriftMax = 0f; sTrackTurnDriftMax = 0f;
        }

        // Rm|<sim>|<x>|<y>|<z>|<fx>|<fz>: the server's Sim where its native route follower put it, every
        // RouteMotionRecorder.IntervalSeconds of a walk (the IWorld seam, ). Applied by the line delay at the
        // server's own spacing (LineClock), so the time it is applied is the point's time on this client's timeline.
        // The facing it carries is not applied mid-walk: set every update, the walk clip's root motion carried the copy
        // along it against its own route (live 2026-12-04, motion 233314-c2: movement reversed 14 to 20 times a second,
        // path error p95 0.29 / 0.59 m; without it 233511-c2: none, p95 0.070 / 0.051 m). The copy faces the way the
        // tracker moves it, as before.
        private static bool sRouteMotionSeen;
        private static bool sRouteMotionOnArrival;
        private static long sRouteMotionLines, sRouteMotionOnArrivalLines, sRouteMotionPauses;
        private const uint RouteEventStopped = 3u; // the native follower's route event type (RouteMotionRecorder)

        // Rm as it arrives, before the line delay (the shell's RegisterArrival), with its time on the stream's timeline.
        // The tracker needs the points ahead of the time it shows, as the playout buffer needs poses. False leaves the
        // line to the delay and ReplayRouteMotion (walk.track 0, an unknown Sim).
        internal static bool TakeRouteMotion(string[] f, long atMs)
        {
            if (f.Length < 8 || !TrackOn)
            {
                return false;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (!simId.IsValid)
            {
                return false;
            }

            sRouteMotionSeen = true;
            sRouteMotionOnArrival = true;
            sRouteMotionLines++;
            sRouteMotionOnArrivalLines++;
            TrackRecord(simId.Value, atMs, new Vector3(float.Parse(f[3], c), float.Parse(f[4], c), float.Parse(f[5], c)),
                RecordFacing(f, 6, c), RecordFacing(f, 7, c));
            return true;
        }

        // The shell's member, in a method of its own: Mono resolves a whole method when it first runs it, and only a shell
        // with RegisterArrival ever calls TakeRouteMotion, so an older shell never reaches it.
        private static class ShellLineDelay
        {
            [MethodImpl(MethodImplOptions.NoInlining)]
            internal static double Ms()
            {
                return PresentationApi.LineDelayMs;
            }
        }

        internal static bool ReplayRouteMotion(string[] f)
        {
            if (f.Length < 8)
            {
                return false;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (!simId.IsValid)
            {
                return false;
            }

            sRouteMotionSeen = true;
            sRouteMotionLines++;
            if (TrackOn)
            {
                long ms = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                Vector3 place = new Vector3(float.Parse(f[3], c), float.Parse(f[4], c), float.Parse(f[5], c));
                TrackRecord(simId.Value, ms, place, RecordFacing(f, 6, c), RecordFacing(f, 7, c));
            }

            return true;
        }

        // Re|<sim>|<type>|<x>|<y>|<z>|<fx>|<fz>: the server's native route follower ended this Sim's walk here (route
        // event 3 Stopped, 5 AtDestination or 6 Failed; RouteMotionRecorder, the IWorld seam, ). Like Rm it is
        // applied by the line delay at the server's own spacing, so now is its moment on this client's timeline. The point
        // is the last one of the trajectory the tracker plays, and the copy's route is ended on it at that moment
        // (TrackRecordedEnd), facing as the server's Sim did. Nothing is estimated: no halt offset, no drain tolerance
        // and no end snap for a walk that ends this way.
        internal static bool ReplayRouteMotionEnd(string[] f)
        {
            return RouteMotionEnd(f, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond, false);
        }

        // Re as it arrives (the shell's RegisterArrival), on the same timeline as Rm taken on arrival (TakeRouteMotion):
        // played after the line delay, its moment would be one delay behind the trajectory it ends. False leaves it to
        // the delay and ReplayRouteMotionEnd.
        internal static bool TakeRouteMotionEnd(string[] f, long atMs)
        {
            return TrackOn && RouteMotionEnd(f, atMs, true);
        }

        // Sl|<sim>: the server's stream stopped carrying this Sim (it left every player's targets; the shell's
        // RingStreamLeaves). No later line of it comes, its walk's end (Re, Rh) included, so the walk this copy is making
        // ends here, where it stands, as a stop of the server's does; a walk not yet begun is not begun. Played by the line
        // delay after the Sim's last lines. When the Sim comes back, its fresh-target history places it.
        private static long sStreamLeft;
        private static long sStreamLeftStops;

        internal static bool ReplayStreamLeft(string[] f)
        {
            ulong wire;
            if (f.Length < 3 || !ulong.TryParse(f[2], NumberStyles.None, CultureInfo.InvariantCulture, out wire))
            {
                return false;
            }

            sStreamLeft++;
            ObjectGuid simId = PresentationApi.ReplayObject(wire);
            ClientRoute entry;
            if (!simId.IsValid || !sClientRoutes.TryGetValue(simId.Value, out entry))
            {
                return true; // no copy here, or it is not walking
            }

            entry.Pending = false;
            entry.ServerEnded = true;
            CloseWindow(simId.Value, entry, "left the stream");
            if (entry.Running && entry.Current != null && !entry.StopRequested)
            {
                StopClientRoute(simId.Value, entry, "left the stream");
                sStreamLeftStops++;
            }

            return true;
        }

        private static bool RouteMotionEnd(string[] f, long ms, bool onArrival)
        {
            if (f.Length < 9)
            {
                return false;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (!simId.IsValid)
            {
                return false;
            }

            sRouteMotionSeen = true;
            sRouteMotionLines++;
            if (onArrival)
            {
                sRouteMotionOnArrival = true;
                sRouteMotionOnArrivalLines++;
            }

            if (!TrackOn)
            {
                return true;
            }

            Vector3 place = new Vector3(float.Parse(f[4], c), float.Parse(f[5], c), float.Parse(f[6], c));
            if (!WalkTrack.IsValidWorldPoint(place.x, place.y, place.z))
            {
                return false;
            }

            TrackRecord(simId.Value, ms, place, RecordFacing(f, 7, c), RecordFacing(f, 8, c));
            // Stopped (3) is a point of the trajectory, not its end: the follower also reports it for a pause that
            // resumes with no new route start. Live 2026-12-05 (014929-c2): both Sims got Stopped where they passed
            // each other and walked on; a copy ended there stood still until a 0.64 m slide. AtDestination and Failed
            // end the walk; a walk that really ends on Stopped (an interruption) drains as before.
            uint type = uint.Parse(f[3], c);
            if (type == RouteEventStopped)
            {
                sRouteMotionPauses++;
                return true;
            }

            ClientRoute entry;
            if (sClientRoutes.TryGetValue(simId.Value, out entry) && entry.Running && TrackActive(entry))
            {
                entry.TrackEnd = true;
                entry.TrackEndApplied = false;
                entry.TrackEndMs = ms;
                entry.TrackEndType = type;
                entry.TrackEndX = place.x;
                entry.TrackEndZ = place.z;
                entry.TrackEndFx = float.Parse(f[7], c);
                entry.TrackEndFz = float.Parse(f[8], c);
            }

            return true;
        }

        // The tracker has just put the copy at (x, z). When that is the server's recorded end at its moment, the copy's
        // route ends here and the copy faces as the server's Sim did. True when this update ended the walk.
        private static bool TrackRecordedEnd(ulong id, ClientRoute entry, Sim sim, long now, float delay, float x, float z)
        {
            if (!entry.TrackEnd || entry.TrackEndApplied || entry.StopRequested || entry.StopHeld || entry.Current == null)
            {
                return false;
            }

            if (!WalkTrack.AtRecordedEnd(now, delay, entry.TrackEndMs, x, z, entry.TrackEndX, entry.TrackEndZ))
            {
                return false;
            }

            entry.TrackEndApplied = true;
            entry.TrackDrainStopped = true; // nothing is left for the drain to decide
            sTrackRecordedEnds++;
            if (WalkTrack.IsGroundDirection(entry.TrackEndFx, entry.TrackEndFz))
            {
                string context = PresentationApi.LocalContext;
                try
                {
                    PresentationApi.LocalContext = "walk track";
                    sim.SetForward(new Vector3(entry.TrackEndFx, 0f, entry.TrackEndFz));
                }
                finally
                {
                    PresentationApi.LocalContext = context;
                }

                entry.TrackPrevFx = entry.TrackEndFx;
                entry.TrackPrevFz = entry.TrackEndFz;
                entry.TrackHasFacing = true;
                entry.TrackTurnMs = now;
            }

            Note(id, "walk track: the copy is at the server's recorded end (route event "
                + entry.TrackEndType.ToString(CultureInfo.InvariantCulture) + "): the copy's route stops");
            StopClientRoute(id, entry, "the server's recorded end");
            return true;
        }

        private static void TrackRecord(ulong id, long ms, Vector3 place)
        {
            TrackRecord(id, ms, place, float.NaN, float.NaN);
        }

        // A record field as a facing component: NaN when absent or not a number (the point then carries no facing).
        private static float RecordFacing(string[] f, int at, CultureInfo c)
        {
            float v;
            return f.Length > at && float.TryParse(f[at], NumberStyles.Float, c, out v) && WalkTrack.IsFiniteNumber(v) ? v : float.NaN;
        }

        private static void TrackRecord(ulong id, long ms, Vector3 place, float fx, float fz)
        {
            if (!WalkTrack.IsValidWorldPoint(place.x, place.y, place.z))
            {
                return;
            }

            WalkTrackBuffer buffer;
            if (!sTrackBuffers.TryGetValue(id, out buffer))
            {
                buffer = new WalkTrackBuffer();
                sTrackBuffers[id] = buffer;
            }

            WalkTrackAdd added = buffer.Add(ms, place.x, place.z, fx, fz);
            TrackEpoch();
            sTrackPoints++;
            if (added == WalkTrackAdd.Jumped) sTrackJumps++;
            else if (added == WalkTrackAdd.Stood) sTrackStands++;
            else if (added == WalkTrackAdd.Restamped) sTrackRestamps++;
            EnsureTrackTask();
        }

        // A new walk of the server's (ReplayRoute). Rs replays before the same batch's Pz (PublishRoutes runs before
        // PublishPositions in each observe cycle), so the buffer is judged against where the copy is now: points that run on
        // from it (a re-route mid-walk) stay and the tracking goes on without a pause; points away from it (the car seat
        // before the taxi's get-out placed the copy) go, and the copy's place is the first point (WalkTrackBuffer.StartWalk).
        private static void TrackNewWalk(ulong id, ClientRoute entry)
        {
            bool wasTracking = entry.TrackEligible && !entry.TrackGaveUp && entry.Running;
            entry.TrackEligible = true;
            entry.TrackGaveUp = false;
            entry.TrackWasRouting = false;
            entry.TrackLastError = 0f;
            entry.TrackDrainStopped = false;
            entry.TrackHaltLeft = false;
            entry.TrackEnd = false;
            entry.TrackEndApplied = false;
            if (!TrackOn)
            {
                entry.TrackHasPrev = false;
                return;
            }

            Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
            if (sim == null)
            {
                entry.TrackHasPrev = false;
                return;
            }

            WalkTrackBuffer buffer;
            if (!sTrackBuffers.TryGetValue(id, out buffer))
            {
                buffer = new WalkTrackBuffer();
                sTrackBuffers[id] = buffer;
            }

            Vector3 here = sim.Position;
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            WalkTrackStart start = buffer.StartWalk(now, TrackDelayMs, here.x, here.z);
            TrackEpoch();
            switch (start)
            {
                case WalkTrackStart.Seeded: sTrackSeeded++; break;
                case WalkTrackStart.Kept: sTrackKept++; break;
                case WalkTrackStart.Pruned: sTrackPruned++; break;
                default: sTrackReseeded++; break;
            }

            // A kept walk goes on from where the tracker put the copy (no new first update); any other starts from here.
            entry.TrackHasPrev = start == WalkTrackStart.Kept && wasTracking && entry.TrackHasPrev;
            if (!entry.TrackHasPrev)
            {
                entry.TrackHasFacing = false;
            }

            if (start == WalkTrackStart.Pruned)
            {
                Note(id, "walk track: the buffered points were away from the copy (a placement): dropped, the walk starts from "
                    + here.x.ToString("F2", CultureInfo.InvariantCulture) + "," + here.z.ToString("F2", CultureInfo.InvariantCulture));
            }

            EnsureTrackTask();
        }

        // ---- walk.track 2: the walk window (dev-docs walking-copy-root-motion-switch-2026-12-05, step 1) -------------------
        //
        // The copy's root motion is off exactly while the tracker plays a recorded walk of the server's: from the first
        // update it places the copy until the record is played out. The server samples its Sim's root every update from
        // Rs to Rx (RouteMotionRecorder.Sample), so the record carries the steps, the pauses (no lines) and the final
        // turn after the follower's end; the copy faces the record. The window stays open after the copy's own route
        // returned and closes when the server's walk has ended (Rx) and the delayed time is past the newest point, or
        // when the record runs dry past the drain bound. Every other end of the tracking switches it on as well: the copy
        // carried (a slot), climbing (stairs), given up, gone, its walk ended by the stream (Sl), a reset or reload, the
        // vehicle hand-over. Off with no record would be a frozen copy (11.4 m end snap, PR 284), so nothing switches a
        // copy off outside a window.
        private static bool TrackSwitch { get { return WalkTrack.SwitchOn(Tunables.Get("walk.track", 0.0)); } }

        private static long sWindowOpens;
        private static long sWindowCloses;
        private static long sWindowFaced;
        private static long sWindowPlaced;
        private static long sWindowRefused;
        private static int sWindowLastAnswer;
        private static string sWindowLastClose = "-";

        private static void OpenWindow(ulong id, ClientRoute entry)
        {
            if (entry.TrackWindow)
            {
                return;
            }

            int answer = SwitchRootMotion(id, true);
            if (answer != 0)
            {
                sWindowRefused++;
                sWindowLastAnswer = answer;
                return;
            }

            entry.TrackWindow = true;
            sWindowOpens++;
        }

        private static void CloseWindow(ulong id, ClientRoute entry, string why)
        {
            if (entry == null || !entry.TrackWindow)
            {
                return;
            }

            entry.TrackWindow = false;
            int answer = SwitchRootMotion(id, false);
            if (answer != 1000)
            {
                sWindowRefused++;
                sWindowLastAnswer = answer;
            }

            sWindowCloses++;
            sWindowLastClose = why;
        }

        private static int SwitchRootMotion(ulong id, bool off)
        {
            try
            {
                return SwitchRootMotionShell(id, off);
            }
            catch (Exception)
            {
                return -101; // a shell without PresentationApi.RootMotion
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int SwitchRootMotionShell(ulong id, bool off)
        {
            return PresentationApi.RootMotion(id, off);
        }

        // The copy faces the record at the delayed time (an open window only).
        private static void FaceRecord(ClientRoute entry, Sim sim, WalkTrackBuffer buffer, long now, float delay)
        {
            float fx;
            float fz;
            if (!entry.TrackWindow || buffer == null || !buffer.FacingAt(now - WalkTrack.DelayOf(delay), out fx, out fz)
                || !WalkTrack.IsGroundDirection(fx, fz))
            {
                return;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.LocalContext = "walk track";
                sim.SetForward(new Vector3(fx, 0f, fz));
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            entry.TrackPrevFx = fx;
            entry.TrackPrevFz = fz;
            entry.TrackHasFacing = true;
            sWindowFaced++;
        }

        // An open window with the copy's own route not walking (returned, or stopped at the recorded end): the record
        // alone places and faces the copy until it is played out.
        private static void WindowStep(ulong id, ClientRoute entry, Sim sim, WalkTrackBuffer buffer, long now, float delay)
        {
            long at = now - WalkTrack.DelayOf(delay);
            float x;
            float z;
            if (buffer == null || !buffer.At(at, out x, out z))
            {
                CloseWindow(id, entry, "no record");
                return;
            }

            Vector3 here = sim.Position;
            if (WalkTrack.Distance(here.x, here.z, x, z) >= WalkTrack.DeadZone && WalkTrack.IsValidWorldPoint(x, here.y, z))
            {
                string context = PresentationApi.LocalContext;
                try
                {
                    PresentationApi.LocalContext = "walk track";
                    sim.SetPosition(new Vector3(x, here.y, z));
                }
                finally
                {
                    PresentationApi.LocalContext = context;
                }

                sWindowPlaced++;
            }

            FaceRecord(entry, sim, buffer, now, delay);
            long past = at - buffer.NewestMs;
            if (past >= 0L && (entry.ServerEnded || WalkTrack.DrainOverdue(past, delay, TrackDrainGraceMs)))
            {
                CloseWindow(id, entry, entry.ServerEnded ? "played out" : "record dry");
            }
        }

        // The tracker follows this copy's walk now (a halt is left to the tracker's drain).
        private static bool TrackActive(ClientRoute entry)
        {
            return TrackOn && entry.TrackEligible && !entry.TrackGaveUp && !entry.TurnOnly;
        }

        private static void TrackNoteEnd(float off, bool snapped)
        {
            TrackEpoch();
            sTrackEnds++;
            if (snapped) sTrackEndSnaps++;
            if (off > sTrackEndOffMax) sTrackEndOffMax = off;
        }

        private static void EnsureTrackTask()
        {
            if (sTrackTask)
            {
                return;
            }

            sTrackTask = true;
            sTrackIdle = 0;
            try
            {
                if (!Simulator.AddObject(new TrackTask(sTrackGeneration)).IsValid)
                {
                    sTrackTask = false;
                }
            }
            catch (Exception)
            {
                sTrackTask = false;
                sTrackErrors++;
            }
        }

        // One task for every tracked copy, run on every simulator update like the motion watch's own sampler
        // (MotionWatch.WatchTask): a Sims3.SimIFace.Task whose Simulate the simulator calls once an update, not a script
        // coroutine (OneShotFunctionTask) woken by Simulator.Sleep(0), which runs on the same list but through a script
        // thread switch. Neither orders it against the copy's own DoRoute (the Sim's interaction thread): the drift
        // counters (TrackReport) measure that live. It ends after about 600 updates with no walk, and on a reset.
        private sealed class TrackTask : Sims3.SimIFace.Task
        {
            private readonly int mGeneration;

            internal TrackTask(int generation)
            {
                mGeneration = generation;
            }

            public override void Simulate()
            {
                bool keep = false;
                try
                {
                    keep = TrackUpdate(mGeneration);
                }
                catch (Exception)
                {
                    sTrackErrors++;
                }

                if (!keep)
                {
                    sTrackTask = false;
                    Simulator.DestroyObject(ObjectId);
                }
            }
        }

        private static bool TrackUpdate(int generation)
        {
            if (generation != sTrackGeneration || sTrackIdle >= 600)
            {
                return false;
            }

            if (!TrackOn || sClientRoutes.Count == 0)
            {
                sTrackIdle++;
                return true;
            }

            sTrackIds.Clear();
            foreach (KeyValuePair<ulong, ClientRoute> pair in sClientRoutes)
            {
                if ((pair.Value.Running && pair.Value.TrackEligible && !pair.Value.TrackGaveUp && !pair.Value.TurnOnly)
                    || pair.Value.TrackWindow)
                {
                    sTrackIds.Add(pair.Key);
                }
            }

            if (sTrackIds.Count == 0)
            {
                sTrackIdle++;
                return true;
            }

            sTrackIdle = 0;
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            for (int i = 0; i < sTrackIds.Count; i++)
            {
                TrackStep(sTrackIds[i], now);
            }

            return true;
        }

        private static void TrackStep(ulong id, long now)
        {
            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(id, out entry) || (!entry.Running && !entry.TrackWindow))
            {
                return;
            }

            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                if (sim == null || sim.HasBeenDestroyed)
                {
                    CloseWindow(id, entry, "copy gone");
                    return;
                }

                TrackEpoch();
                Vector3 here = sim.Position;
                Vector3 facing = sim.ForwardVector;
                bool routing = sim.IsRouting;
                bool carried = sim.Parent != null || !sim.InWorld || !WalkTrack.IsValidWorldPoint(here.x, here.y, here.z)
                    || !RootPlacementAllowed(id, sim);
                bool climbing = entry.ClimbLinesOn || entry.StopHeld || entry.StairObject != null
                    || (FollowedLeg(sim) is PortalAction);
                WalkTrackBuffer buffer;
                sTrackBuffers.TryGetValue(id, out buffer);
                float delay = TrackDelayMs;
                if (entry.TrackWindow && (carried || climbing))
                {
                    CloseWindow(id, entry, carried ? "carried" : "climbing"); // a slot or the stairs place it now
                }
                else if (entry.TrackWindow && (!routing || !entry.Running))
                {
                    WindowStep(id, entry, sim, buffer, now, delay);
                    return;
                }

                // Native drift: what moved or turned the copy since the tracker placed it (its own route, between two
                // updates). Measured before the tracker places it again.
                if (entry.TrackHasPrev && routing)
                {
                    float drift = WalkTrack.Distance(here.x, here.z, entry.TrackPrevX, entry.TrackPrevZ);
                    sTrackDriftN++;
                    sTrackDriftSum += drift;
                    if (drift > 0.01f) sTrackDriftTicks++;
                    if (drift > sTrackDriftMax) sTrackDriftMax = drift;
                    if (entry.TrackHasFacing)
                    {
                        float turned = WalkTrack.TurnDegrees(entry.TrackPrevFx, entry.TrackPrevFz, facing.x, facing.z);
                        if (turned > 2f) sTrackTurnDriftTicks++;
                        if (turned > sTrackTurnDriftMax) sTrackTurnDriftMax = turned;
                    }
                }

                WalkTrackStep step = WalkTrack.Decide(1.0, routing, carried, climbing, buffer, now, delay, here.x, here.z,
                    entry.TrackHasPrev, entry.TrackPrevX, entry.TrackPrevZ, TrackMaxStep, TrackMaxGap);
                sTrackTicks++;
                if (!routing && entry.TrackWasRouting)
                {
                    sTrackRouteEnds++; // the copy's own route returned while this walk was tracked
                    if (entry.TrackLastError > sTrackRouteEndErrMax) sTrackRouteEndErrMax = entry.TrackLastError;
                }

                entry.TrackWasRouting = routing;
                switch (step.Action)
                {
                    case WalkTrackAction.Skip:
                        if (climbing) sTrackClimbSkips++;
                        else sTrackSkips++;
                        entry.TrackHasPrev = false; // the game moved the copy: the next update counts from where it is
                        entry.TrackHasFacing = false;
                        return;
                    case WalkTrackAction.NoData:
                        sTrackNoData++;
                        entry.TrackHasPrev = false;
                        entry.TrackHasFacing = false;
                        return;
                    case WalkTrackAction.GiveUp:
                        CloseWindow(id, entry, "gave up");
                        sTrackGiveUps++;
                        entry.TrackGaveUp = true;
                        entry.TrackHasPrev = false;
                        entry.TrackHasFacing = false;
                        Note(id, "walk track gave up: the copy " + step.Error.ToString("F2", CultureInfo.InvariantCulture)
                            + " m from where the server's Sim was; this walk is left to the copy's route and the walk's end");
                        return;
                    case WalkTrackAction.Hold:
                        sTrackHolds++;
                        entry.TrackLastError = step.Error;
                        entry.TrackHasPrev = true;
                        entry.TrackPrevX = here.x;
                        entry.TrackPrevZ = here.z;
                        // Not moved, not turned: the facing the copy shows now is where the next turn starts (a snap back
                        // to an older facing would be the tracker's own snap turn).
                        entry.TrackPrevFx = facing.x;
                        entry.TrackPrevFz = facing.z;
                        entry.TrackHasFacing = true;
                        entry.TrackTurnMs = now;
                        FaceRecord(entry, sim, buffer, now, delay); // a turn in place is all record
                        if (TrackRecordedEnd(id, entry, sim, now, delay, here.x, here.z))
                        {
                            return;
                        }

                        TrackDrain(id, entry, buffer, now, delay, here.x, here.z);
                        return;
                    case WalkTrackAction.Move:
                        break;
                    default:
                        return;
                }

                if (!WalkTrack.IsValidWorldPoint(step.X, here.y, step.Z))
                {
                    entry.TrackHasPrev = false;
                    entry.TrackHasFacing = false;
                    return;
                }

                float fromX = entry.TrackHasPrev ? entry.TrackPrevX : here.x;
                float fromZ = entry.TrackHasPrev ? entry.TrackPrevZ : here.z;
                float dtMs = entry.TrackHasFacing ? (float)(now - entry.TrackTurnMs) : 33f;
                // The turn goes on from the facing the tracker gave last update, not from what the copy's own route turned
                // it to since (its own plan can face the other way, 155347): the facing a sample reads moves at the
                // bounded rate whatever the route does between two updates (the turn drift counts what it did).
                float baseX = entry.TrackHasFacing ? entry.TrackPrevFx : facing.x;
                float baseZ = entry.TrackHasFacing ? entry.TrackPrevFz : facing.z;
                float fx = baseX;
                float fz = baseZ;
                if (TrackSwitch)
                {
                    OpenWindow(id, entry);
                }

                float rfx = 0f;
                float rfz = 0f;
                bool recorded = entry.TrackWindow && buffer != null && buffer.FacingAt(now - WalkTrack.DelayOf(delay), out rfx, out rfz)
                    && WalkTrack.IsGroundDirection(rfx, rfz);
                if (!recorded)
                {
                    rfx = 0f;
                    rfz = 0f;
                }

                bool turn = recorded ? true
                    : WalkTrack.Turn(baseX, baseZ, step.X - fromX, step.Z - fromZ, dtMs, TrackTurnDps, out fx, out fz);
                if (recorded)
                {
                    fx = rfx;
                    fz = rfz;
                    sWindowFaced++;
                }
                string context = PresentationApi.LocalContext;
                try
                {
                    PresentationApi.LocalContext = "walk track";
                    sim.SetPosition(new Vector3(step.X, here.y, step.Z));
                    if (!turn)
                    {
                        fx = baseX;
                        fz = baseZ;
                    }

                    if (entry.TrackHasFacing || turn)
                    {
                        // Also with no turn: the route's own turn since the last update is put back to the tracker's facing.
                        sim.SetForward(new Vector3(fx, 0f, fz));
                    }

                    if (turn)
                    {
                        float turned = WalkTrack.TurnDegrees(baseX, baseZ, fx, fz);
                        sTrackTurns++;
                        if (turned > sTrackTurnMax) sTrackTurnMax = turned;
                    }
                }
                finally
                {
                    PresentationApi.LocalContext = context;
                }
                entry.TrackHasPrev = true;
                entry.TrackPrevX = step.X;
                entry.TrackPrevZ = step.Z;
                entry.TrackPrevFx = fx;
                entry.TrackPrevFz = fz;
                entry.TrackHasFacing = true;
                entry.TrackTurnMs = now;
                entry.TrackLastError = step.Error;
                sTrackMoves++;
                sTrackErrSum += step.Error;
                if (step.Step > sTrackStepMax) sTrackStepMax = step.Step;
                if (step.Error > sTrackErrMax) sTrackErrMax = step.Error;
                if (TrackRecordedEnd(id, entry, sim, now, delay, step.X, step.Z))
                {
                    return;
                }

                TrackDrain(id, entry, buffer, now, delay, step.X, step.Z);
            }
            catch (Exception)
            {
                entry.TrackHasPrev = false;
                entry.TrackHasFacing = false;
                sTrackErrors++;
            }
        }

        // The walk's end with the tracker on. The server's walk ended (Re) while the copy, walk.track-delay-ms behind, still
        // has buffered trajectory to play: its route keeps running (the scorer reads a walk, the tracker places it) until
        // the copy reaches the trajectory's end, then the tracker stops the route there, so the route's return and the
        // walk's end (ReleaseRouteHold) find the copy at the server's end, not 0.6 m short of it (a snap, a teleport, or a
        // slide with no route) nor past it on the copy's own plan (190512: 0.41 m on to its stair slot). Bounded: a copy
        // not there within walk.track-delay-ms + walk.track-drain-grace-ms of Re is stopped anyway (the walk's end places
        // what is left), and WalkOverrun and the hold cap still apply.
        private static void TrackDrain(ulong id, ClientRoute entry, WalkTrackBuffer buffer, long now, float delay, float x, float z)
        {
            if (!entry.ServerEnded || entry.TrackDrainStopped || entry.StopRequested || entry.StopHeld || entry.Current == null)
            {
                return;
            }

            long since = (DateTime.UtcNow - entry.ServerEndedUtc).Ticks / TimeSpan.TicksPerMillisecond;
            // A walk with a recorded end (Re) ends on it (TrackRecordedEnd); only the bound below still applies to it.
            bool drained = !entry.TrackEnd && WalkTrack.Drained(buffer, now, delay, x, z);
            if (!drained && !WalkTrack.DrainOverdue(since, delay, TrackDrainGraceMs))
            {
                return;
            }

            entry.TrackDrainStopped = true;
            if (drained) sTrackDrains++;
            else sTrackDrainTimeouts++;
            float off = WalkTrack.Distance(x, z, entry.ServerEnd.x, entry.ServerEnd.z);
            Note(id, "walk track: " + (drained ? "the copy reached the end of the server's trajectory" : "the drain timed out")
                + " " + since.ToString(CultureInfo.InvariantCulture) + " ms after the server's walk ended, "
                + off.ToString("F2", CultureInfo.InvariantCulture) + " m from its end: the copy's route stops");
            StopClientRoute(id, entry, drained ? "the tracker's drain" : "the tracker's drain timeout");
        }

        private static string TrackReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            if (!TrackOn && sTrackTicks == 0)
            {
                return "off";
            }

            return (TrackOn ? "on" : "off") + " delayMs " + TrackDelayMs.ToString("F0", c) + " points " + sTrackPoints.ToString(c) + " ticks " + sTrackTicks.ToString(c) + " moves " + sTrackMoves.ToString(c)
                + " holds " + sTrackHolds.ToString(c) + " skips " + sTrackSkips.ToString(c) + " climbSkips " + sTrackClimbSkips.ToString(c)
                + " noData " + sTrackNoData.ToString(c) + " giveUps " + sTrackGiveUps.ToString(c)
                + " stepMaxCm " + (sTrackStepMax * 100f).ToString("F1", c) + " errMaxCm " + (sTrackErrMax * 100f).ToString("F1", c)
                + " errMeanCm " + (sTrackMoves == 0 ? 0.0 : sTrackErrSum / sTrackMoves * 100.0).ToString("F1", c)
                + " jumps " + sTrackJumps.ToString(c) + " stands " + sTrackStands.ToString(c) + " restamps " + sTrackRestamps.ToString(c)
                + " walks seeded " + sTrackSeeded.ToString(c) + " kept " + sTrackKept.ToString(c) + " pruned " + sTrackPruned.ToString(c) + " reseeded " + sTrackReseeded.ToString(c)
                + " turns " + sTrackTurns.ToString(c) + " turnMaxDeg " + sTrackTurnMax.ToString("F1", c)
                + " routeMotion " + sRouteMotionLines.ToString(c) + " onArrival " + sRouteMotionOnArrivalLines.ToString(c) + " pauses " + sRouteMotionPauses.ToString(c)
                + " windows " + (TrackSwitch ? "on" : "off") + " opens " + sWindowOpens.ToString(c) + " closes " + sWindowCloses.ToString(c)
                + " faced " + sWindowFaced.ToString(c) + " placed " + sWindowPlaced.ToString(c) + " refused " + sWindowRefused.ToString(c)
                + " lastAnswer " + sWindowLastAnswer.ToString(c) + " lastClose " + sWindowLastClose.Replace(' ', '-')
                + " drift n " + sTrackDriftN.ToString(c) + " over1cm " + sTrackDriftTicks.ToString(c)
                + " meanCm " + (sTrackDriftN == 0 ? 0.0 : sTrackDriftSum / sTrackDriftN * 100.0).ToString("F1", c)
                + " maxCm " + (sTrackDriftMax * 100f).ToString("F1", c)
                + " turnDrift over2deg " + sTrackTurnDriftTicks.ToString(c) + " maxDeg " + sTrackTurnDriftMax.ToString("F1", c)
                + " recordedEnds " + sTrackRecordedEnds.ToString(c) + " drains " + sTrackDrains.ToString(c) + " drainTimeouts " + sTrackDrainTimeouts.ToString(c) + " haltsLeft " + sTrackHaltsLeft.ToString(c)
                + " ends " + sTrackEnds.ToString(c) + " endSnaps " + sTrackEndSnaps.ToString(c) + " endOffMaxCm " + (sTrackEndOffMax * 100f).ToString("F1", c)
                + " routeEnds " + sTrackRouteEnds.ToString(c) + " routeEndErrMaxCm " + (sTrackRouteEndErrMax * 100f).ToString("F1", c)
                + " errors " + sTrackErrors.ToString(c) + (sTrackTask ? " task" : "");
        }

        private static string WalkErrorReport()
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            if (sErrN == 0)
            {
                return "none";
            }

            return sErrN.ToString(c) + " samples / along mean " + (sErrAlong / sErrN).ToString("F2", c) + " m / across mean " + (sErrAcross / sErrN).ToString("F2", c)
                + " m / behind " + (100.0 * sErrBehind / sErrN).ToString("F0", c) + "% ahead " + (100.0 * sErrAhead / sErrN).ToString("F0", c)
                + "% / as time mean " + (sErrTimed == 0 ? "-" : (sErrLagMs / sErrTimed).ToString("F0", c)) + " ms over " + sErrTimed.ToString(c);
        }

        private sealed class MirrorTarget
        {
            public bool HasPosition;
            public Vector3 Position;
            public bool HasForward;
            public Vector3 Forward;
            public DateTime ServerMovedUtc = DateTime.MinValue;
            public long SampleMs; // when the last position sample of this Sim was applied
            // The copy's place and facing when it was last seen moving, and when.
            public Vector3 CopyPosition;
            public Vector3 CopyForward;
            public DateTime CopyMovedUtc = DateTime.MinValue;
            // The mirror is waiting for the stream's interaction clip on the copy to end (mirror.anim-hold).
            public bool AnimHeld;
            // The late-join reset (PresentationApi.JoinResetUtc) the join settle has dealt with; an older one than the
            // shell's newest means the copy's join history has not been settled yet.
            public DateTime JoinSettledUtc = DateTime.MinValue;
            // The newest join reset this target has seen, and the simulator's ticks then. The join settle waits until
            // the game has run mirror.join-ticks since, so the history's clips have played: a joiner's game can sit
            // paused or not yet running while wall time passes (late-join-seated on client 2, 2026-10-21: its simulator
            // ticks stayed 0 for 19 s after the server resumed, the settle found the copy in place, and the replayed
            // sit-down then turned it 150 degrees once the game ran).
            public DateTime JoinSeenUtc = DateTime.MinValue;
            public long JoinSeenTicks;
            // Piece 3, lane B: the server id the lines name, and the stamps of the Pz and Rn lines whose place and facing
            // this target holds, owed to the shell's ledger until the copy is there at rest (ReportSettled).
            public ulong ServerId;
            public OwedStamp PositionOwed;
            public OwedStamp TurnOwed;
        }

        private static readonly Dictionary<ulong, MirrorTarget> sMirrorTargets = new Dictionary<ulong, MirrorTarget>();
        private static readonly Dictionary<ulong, DateTime> sJoinSettledUtc = new Dictionary<ulong, DateTime>();
        private static readonly VehicleDismountTracker sVehicleDismounts = new VehicleDismountTracker();
        private static TimeSpan MirrorSettle { get { return Tunables.Seconds("mirror.settle", 1.5); } }
        private static float MirrorCopyStill { get { return Tunables.Get("mirror.copy-still", 0.05f); } }
        private static long sFacingsSettled;
        private static long sMirrorWaits;
        private static long sMirrorWalks;
        private static long sMirrorTurns;
        // How long after the stream last moved one of the copy's interaction machines the mirror leaves the copy to its clip.
        private static TimeSpan MirrorAnimHold { get { return Tunables.Seconds("mirror.anim-hold", 3.0); } }
        private static long sMirrorAnimHolds;
        private static long sMirrorPlaced; // server placements the mirror's target followed (ServerPlaced)
        // A standing copy this far from the server's Sim walks there; nearer it is placed, farther it jumps.
        private static float MirrorWalkMin { get { return Tunables.Get("mirror.walk-min", 0.5f); } }
        private static float MirrorWalkMax { get { return Tunables.Get("mirror.walk-max", 6f); } }
        // A mirror walk may take distance / speed plus slack before WalkOverrun stops it.
        private static double MirrorWalkSpeed { get { return Tunables.Get("mirror.walk-speed", 1.0); } }
        private static double MirrorWalkSlack { get { return Tunables.Get("mirror.walk-slack", 2.0); } }
        private static bool MirrorTurns { get { return Tunables.Get("mirror.turn", 1.0) > 0.5; } }
        // Simulator ticks (about 30 a second at normal speed) the game must run after a join reset before the join settle.
        private static long MirrorJoinTicks { get { return (long)Tunables.Get("mirror.join-ticks", 150f); } }


        // The shell applied a server placement to this copy (PresentationModules.Placed, after an Ob line: SetPosition,
        // SetForward, SetTransform, SetRotation). The mirror's target is the server's newest place and facing, and until
        // 2026-11-15 only a Pz line set it. The server sends no Pz for a Sim it places while the Sim is out of the
        // walking stream (a taxi's passenger put down at the far end, a Sim sent into a rabbit hole), so the target
        // stayed where the Sim last walked and SettleMirror took the copy back there 1.5 s after every placement: three
        // townies who left by taxi from the kerb in front of the house stood there on both clients for the rest of the
        // session, and Pablo's copy walked round them on its way to its own taxi (two-lots-travel-stability runs e1 to
        // e3: 0.5 m off the server's path, stopped short, then crept to the goal). Re-sending the server's own
        // SetPosition by hand moved the copy; a minute later it stood at the kerb again.
        // The target becomes where the copy stands after the placement, read from the copy: the line needs no second
        // parse, and a placement the shell left to a running walk changes nothing here.
        internal static bool ServerPlaced(string[] f)
        {
            if (f == null || f.Length < 4)
            {
                return false;
            }

            int colon = f[3].IndexOf(':');
            string call = colon < 0 ? f[3] : f[3].Substring(0, colon);
            bool places = call == "SetPosition" || call == "SetTransform";
            bool faces = call == "SetForward" || call == "SetTransform" || call == "SetRotation";
            if (!places && !faces)
            {
                return false;
            }

            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], CultureInfo.InvariantCulture));
            MirrorTarget pending;
            if (!simId.IsValid || !sMirrorTargets.TryGetValue(simId.Value, out pending) || IsWalking(simId.Value))
            {
                return false; // not a Sim the mirror follows, or its walk places it
            }

            Sim sim = simId.ObjectFromId<Sim>();
            if (sim == null)
            {
                return false;
            }

            DateTime now = DateTime.UtcNow;
            Vector3 position = sim.Position;
            Vector3 forward = sim.ForwardVector;
            if (places)
            {
                pending.Position = position;
                pending.HasPosition = true;
            }

            if (faces && forward.x * forward.x + forward.z * forward.z > 0.01f)
            {
                pending.Forward = new Vector3(forward.x, 0f, forward.z);
                pending.HasForward = true;
            }

            pending.ServerMovedUtc = now;
            pending.CopyPosition = position;
            pending.CopyForward = forward;
            pending.CopyMovedUtc = now;
            sMirrorPlaced++;
            return true;
        }

        // Every replay batch.
        // STOPGAP(boundary-recording): mirror-settle drift correction (1.5 s at rest, 0.25 m; clip guesses anim-hold 3 s, join-ticks 150); the transform and walk boundaries should leave it nothing to correct.
        internal static void SettleMirror()
        {
            if (sMirrorTargets.Count == 0)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            long nowMs = now.Ticks / TimeSpan.TicksPerMillisecond;
            List<ulong> gone = null;
            foreach (KeyValuePair<ulong, MirrorTarget> pair in sMirrorTargets)
            {
                if (Vehicles.HoldsPosition(pair.Key))
                {
                    (gone = gone ?? new List<ulong>()).Add(pair.Key);
                    sVehicleDismounts.OnVehicleHold(pair.Key);
                    continue;
                }

                MirrorTarget pending = pair.Value;
                try
                {
                    Sim sim = new ObjectGuid(pair.Key).ObjectFromId<Sim>();
                    if (sim == null || sim.HasBeenDestroyed)
                    {
                        (gone = gone ?? new List<ulong>()).Add(pair.Key);
                        continue;
                    }

                    // A rebuilt copy's old instance (piece 5 part 2) is no server id's copy: it is hidden in place and never
                    // moved, so its mirror target goes (the probe skips it too: ReconcileCopies).
                    if (Reconcile.RebuildRetired(pair.Key))
                    {
                        sRetiredSkipped++;
                        (gone = gone ?? new List<ulong>()).Add(pair.Key);
                        continue;
                    }

                    if (!RootPlacementAllowed(pair.Key, sim))
                    {
                        sAttachedPlacementsLeft++;
                        continue;
                    }

                    bool onObject = PresentationApi.ServerSimOnObject(pair.Key);
                    bool serverStanding = PresentationApi.ServerSimStanding(pair.Key);
                    Vehicles.EscapeStrandedForSim(sim.ObjectId, serverStanding || !onObject);

                    if (TryApplyVehicleDismount(pair.Key, sim, pending, onObject, serverStanding, nowMs))
                    {
                        continue;
                    }

                    if (sPendingFacingTurns.ContainsKey(pair.Key))
                    {
                        continue;
                    }

                    DateTime joined = PresentationApi.JoinResetUtc(pair.Key);
                    long ticks = Simulator.TicksElapsed();
                    if (joined > pending.JoinSeenUtc)
                    {
                        pending.JoinSeenUtc = joined;
                        pending.JoinSeenTicks = ticks;
                    }

                    Vector3 position = sim.Position;
                    Vector3 forward = sim.ForwardVector;
                    if (IsWalking(pair.Key) || sim.IsRouting || (position - pending.CopyPosition).Length() > MirrorCopyStill
                        || FacingCos(forward, pending.CopyForward) < ForwardStepCos)
                    {
                        pending.CopyPosition = position;
                        pending.CopyForward = forward;
                        pending.CopyMovedUtc = now;
                        continue;
                    }

                    // At rest: a deferred line whose place or facing the copy already holds has landed (lane B).
                    ReportSettled(sim, pending);
                    bool placeOff = pending.HasPosition && (position - pending.Position).Length() > StreamPositionDeadband;
                    bool facingOff = pending.HasForward && FacingCos(forward, pending.Forward) < FacingApplyCos;
                    bool joinDue = joined > pending.JoinSettledUtc;
                    bool joinPlayed = ticks - pending.JoinSeenTicks >= MirrorJoinTicks;
                    bool onSeat = onObject && PresentationApi.ServerSimOnSeat(pair.Key);
                    bool joinReady = JoinSettlePlan.ShouldSettle(joinDue, joinPlayed, onObject && !onSeat,
                        placeOff || facingOff, now - pending.CopyMovedUtc, now - pending.ServerMovedUtc,
                        now - PresentationApi.StreamAnimatedUtc(pair.Key), MirrorSettle, MirrorAnimHold);
                    if (!placeOff && !facingOff)
                    {
                        // The join history played out with the copy in place: nothing for the join settle to do.
                        if (joinReady)
                        {
                            MarkJoinSettled(pair.Key, pending, joined);
                            sJoinInPlace++;
                        }

                        continue;
                    }

                    if (now - pending.CopyMovedUtc < MirrorSettle || now - pending.ServerMovedUtc < MirrorSettle)
                    {
                        sMirrorWaits++;
                        continue;
                    }

                    // While the stream plays an interaction machine on the copy, the clip places the Sim, and a mirror turn or
                    // walk is a route that cuts the clip short. In sleep-bed (2026-10-20 saved runs) every run with a mirror
                    // turn 1.13 s after the replayed BedSleep E failed (9 of 9; no passing run had one): the copy reached
                    // BedSleep:Sleep 6.5 s before the server's Sim and was left 0.87 m off the bed, and the server's posture
                    // line (SleepingPosture) came only at the clip's end, 7.9 s after the E. The settle time starts again
                    // when the hold ends, so the mirror acts only once the copy has stood still after the clip.
                    TimeSpan animHold = MirrorAnimHold;
                    if (animHold > TimeSpan.Zero && now - PresentationApi.StreamAnimatedUtc(pair.Key) < animHold)
                    {
                        if (!pending.AnimHeld)
                        {
                            pending.AnimHeld = true;
                            Note(pair.Key, "mirror held: the stream is animating the copy");
                        }

                        sMirrorAnimHolds++;
                        pending.CopyMovedUtc = now;
                        continue;
                    }

                    pending.AnimHeld = false;
                    // Non-seat object postures have no fork seat settle. A long history clip can move them
                    // after the first join settle, so reconcile again once both copies and the stream rest.
                    if (joinDue || (onObject && !onSeat))
                    {
                        if (!joinReady)
                        {
                            sJoinWaits++; // the game has not yet run the history's clips (mirror.join-ticks)
                            continue;
                        }

                        if (SettlePolicy.ShouldDeferSeatedJoinSettle(onSeat, PresentationApi.ServerSimRecentlyPostured(pair.Key)))
                        {
                            sJoinWaits++;
                            continue;
                        }

                        MarkJoinSettled(pair.Key, pending, joined);
                        if (onObject)
                        {
                            if (!JoinSettleSeats && onSeat)
                            {
                                sJoinSeatsLeft++; // the fork's seat settle owns a seated copy (mirror.join-seats)
                                continue;
                            }

                            bool copySeated = sim.Posture != null && sim.Posture != sim.Standing && sim.Posture.Container != null;
                            float joinOff = pending.HasPosition ? (position - pending.Position).Length() : 0f;
                            if (SettlePolicy.ShouldSkipSeatedJoinSettle(onSeat, copySeated, joinOff, PostureSnapDistance))
                            {
                                sJoinSeatsLeft++;
                                continue;
                            }

                            JoinSettle(pair.Key, sim, pending, placeOff, facingOff);
                            pending.CopyPosition = sim.Position;
                            pending.CopyForward = sim.ForwardVector;
                            pending.CopyMovedUtc = now;
                            ReportSettled(sim, pending);
                            continue;
                        }

                        sJoinStanding++; // not on an object: the standing mirror below places it, as for any copy
                    }

                    if (onObject || (!PresentationApi.ServerSimStanding(pair.Key) && PresentationApi.ServerSimRecentlyPostured(pair.Key)))
                    {
                        continue;
                    }

                    // A standing copy walks or turns to the server's Sim like the game's own Sims do, instead of jumping:
                    // after the shower's exit clip the copy stood 0.78 m from the server's Sim and the mirror teleported it
                    // (motion watch, 2026-10-14). Nearer than mirror.walk-min (a step) it is still placed.
                    bool standingCopy = sim.Posture == null || sim.Posture == sim.Standing;
                    float off = pending.HasPosition ? (position - pending.Position).Length() : 0f;
                    if (standingCopy && placeOff && off >= MirrorWalkMin && off <= MirrorWalkMax
                        && StartMirrorWalk(pair.Key, sim, pending.Position, false, Vector3.Zero))
                    {
                        pending.CopyMovedUtc = now;
                        continue;
                    }

                    if (standingCopy && facingOff && !placeOff && MirrorTurns && StartMirrorWalk(pair.Key, sim, position, true, pending.Forward))
                    {
                        pending.CopyMovedUtc = now;
                        continue;
                    }

                    bool move = placeOff && !WalkTrack.ShouldSkipSettlePlace(off, PostureSnapDistance, onObject, false,
                        PresentationApi.ServerSimRecentlyPostured(pair.Key), serverStanding, standingCopy);
                    if (move || facingOff)
                    {
                        ApplyPlacementAndFacing(pair.Key, sim, pending, move, facingOff);
                        ReportSettled(sim, pending);
                    }
                }
                catch (Exception)
                {
                    // The copy is gone or would not move: the next tick tries again.
                }
            }

            if (gone != null)
            {
                for (int i = 0; i < gone.Count; i++)
                {
                    sMirrorTargets.Remove(gone[i]);
                }
            }
        }

        // Piece 3, lane B: the copy is at rest, and where it stands and faces is checked against the mirror's target. A Pz
        // or Rn line the drain counted Deferred (a client walk, a posture, the mirror's settle, a turn) whose target the
        // copy now holds has landed: its stamp goes to the shell's ledger (PresentationApi.AppliedLater, through
        // LaterApplied, a no-op on an older shell), once per line. The place within mirror.deadband, the facing within
        // mirror.facing-cos, the same tolerances the handlers count as Applied. A newer line's target replaces the owed
        // stamp (latest-wins), and a facing a later Pz set closes the Rn stamp too: the copy faces the server's newest way.
        private static void ReportSettled(Sim sim, MirrorTarget pending)
        {
            if (pending.PositionOwed.Owed && pending.HasPosition && (sim.Position - pending.Position).Length() <= StreamPositionDeadband)
            {
                LaterApplied.Report("Pz", pending.ServerId, ref pending.PositionOwed);
            }

            if (pending.TurnOwed.Owed && pending.HasForward && FacingCos(sim.ForwardVector, pending.Forward) >= FacingApplyCos)
            {
                LaterApplied.Report("Rn", pending.ServerId, ref pending.TurnOwed);
            }
        }

        // a late joiner's history replays each driver's calls on the copy the join's transform already put where
        // the server's Sim is, and root motion is incremental from where a clip starts (docs/engine/native-animation-
        // update.md), so the entry clips move the copy's root again: a2o_bed_getIn_made_x left it 2.43 m off and turned
        // round on a cold join, 0.94 m and 1.31 m off on warm rejoins (2026-10-21), and the copy then got up from the
        // middle of the bed and walked; the sit-down did the same on a seat. The game itself never replays an entry when it
        // restores a Sim: Sim.OnLoad keeps the saved transform and starts the posture's pose (StartDefaultPose). So once
        // the history has played out (the copy and the server's Sim both at rest, the stream not animating the copy), the
        // copy takes the server's place and facing at any distance: the posture snap (mirror.posture-snap) left
        // errors under 1.5 m, and the seat settle (fork) covers seats only. Non-seat object postures settle again
        // if a long history clip moves them after that first correction.
        private static long sJoinSettles;
        private static long sJoinSeatsLeft;
        private static long sJoinWaits;
        // A copy on a seat with a containment slot also has the fork's seat settle: PresenterHook.SettleSeat puts it on
        // the slot 3 s after the sit and again on each 10 s posture repeat while it is more than 0.1 m or about 10 degrees
        // off. The server's own root can sit off that slot (0.22 m after sit_template:Sit), so a join settle onto the
        // server's place and the fork's onto the slot would move the copy twice. 0 leaves seated copies to the fork.
        private static bool JoinSettleSeats { get { return Tunables.Get("mirror.join-seats", 1.0) > 0.5; } }
        private static long sJoinInPlace;
        private static long sJoinStanding;
        private static string sLastJoinSettle = "none";

        private static void JoinSettle(ulong localSim, Sim sim, MirrorTarget pending, bool placeOff, bool facingOff)
        {
            if (!RootPlacementAllowed(localSim, sim) || Attachments.Order.HasRuns(localSim))
            {
                sAttachedPlacementsLeft++;
                return;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            float off = pending.HasPosition ? (sim.Position - pending.Position).Length() : 0f;
            bool onSeat = PresentationApi.ServerSimOnSeat(localSim);
            bool copySeated = sim.Posture != null && sim.Posture != sim.Standing && sim.Posture.Container != null;
            if (SettlePolicy.ShouldSkipSeatedJoinSettle(onSeat, copySeated, off, PostureSnapDistance))
            {
                sJoinSeatsLeft++;
                return;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.LocalContext = "join settle";
                if (placeOff)
                {
                    SetSimPositionAndPromoteLod(sim, pending.Position);
                }

                if (facingOff)
                {
                    if (!PresentationApi.ServerSimOnObject(localSim))
                    {
                        ApplyFacing(sim, pending.Forward);
                    }
                    else
                    {
                        sim.SetForward(pending.Forward);
                    }
                }
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            sJoinSettles++;
            sLastJoinSettle = (sim.FullName ?? "?").Replace(' ', '_') + ":" + off.ToString("F2", c) + "m" + (facingOff ? "/turned" : "");
            Note(localSim, "join settle " + off.ToString("F2", c) + " m" + (facingOff ? ", turned" : ""));
        }

        // Rebuilds the server's walk through doors on route (see sRoutesLaidTyped); null when laid, else why not.
        private static string LayTypedPaths(Sim sim, Route route, string field, Vector3 goal)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            string[] paths = field.Split(';');
            Vector3 last = sim.Position;
            uint at = 0u;
            bool vehicleCut = false;
            for (int i = 0; i < paths.Length; i++)
            {
                string[] part = paths[i].Split('/');
                // Piece 6 (route.stream-legs 1): a vehicle leg comes as a marker with no points. The copy never drives:
                // its walk is laid up to the vehicle, and the car leg is the attachment's and the playout's.
                if (part.Length == 4 && part[2] == "-" && part[3] == "-")
                {
                    if (i == 0)
                    {
                        return "vehicle first";
                    }

                    vehicleCut = true;
                    break;
                }

                uint typeValue;
                ulong objectValue;
                if (part.Length != 4 || !uint.TryParse(part[0], NumberStyles.Integer, c, out typeValue)
                    || !ulong.TryParse(part[1], NumberStyles.HexNumber, c, out objectValue))
                {
                    return "parse";
                }

                Vector3[] portalStart = ParseWaypoints(part[2]);
                Vector3[] points = ParseWaypoints(part[3]);
                if (portalStart == null || portalStart.Length != 1 || points == null || points.Length < 2)
                {
                    return "points";
                }

                PathType type = (PathType)typeValue;
                if (i == 0)
                {
                    float off = (points[0] - sim.Position).Length();
                    if (off > 1f)
                    {
                        return "start off " + off.ToString("F2", c);
                    }

                    if (type == PathType.SimPath)
                    {
                        points[0] = sim.Position;
                    }
                    else if (off > 0.05f)
                    {
                        // The copy trails the server's Sim a little: walk it to the door's start first.
                        Route lead = sim.CreateRoute();
                        lead.ExecutionFromNonSimTaskIsSafe = true;
                        if (!lead.InsertCustomPathAtIndex(0u, new Vector3[] { sim.Position, points[0] }, false, true, PathType.SimPath))
                        {
                            return "insert lead";
                        }

                        route.InsertRouteSubPathsAtIndex(at, lead);
                        at++;
                        sRoutesTypedLeads++;
                    }
                }

                Route sub = sim.CreateRoute();
                sub.ExecutionFromNonSimTaskIsSafe = true;
                if (!sub.InsertCustomPathAtIndex(0u, points, false, true, type))
                {
                    return "insert " + i.ToString(c);
                }

                if (type != PathType.SimPath)
                {
                    ObjectGuid door = PresentationApi.ReplayObject(objectValue);
                    if (Sims3.Gameplay.Abstracts.GameObject.GetObject(door) == null)
                    {
                        return "door missing " + i.ToString(c);
                    }

                    PathData data = sub.GetPathData(0u);
                    data.PathType = type;
                    data.ObjectId = door;
                    data.PortalStartPos = portalStart[0];
                    sub.SetPathData(ref data);
                }

                route.InsertRouteSubPathsAtIndex(at, sub);
                at++;
                last = points[points.Length - 1];
            }

            if (!vehicleCut && (last - goal).Length() > PathGoalTolerance)
            {
                return "off goal";
            }

            if (route.GetNumPaths() != at)
            {
                return "paths " + route.GetNumPaths().ToString(c);
            }

            route.ClearDestinationList();
            Sims3.SimIFace.RouteDestinations.PointDestination end = new Sims3.SimIFace.RouteDestinations.PointDestination();
            end.mPoint = vehicleCut ? last : goal;
            route.AddDestination(end);
            return null;
        }

        private static Vector3[] ParseWaypoints(string field)
        {
            if (field == null || field.Length == 0 || field == "-")
            {
                return null;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            string[] points = field.Split(',');
            Vector3[] result = new Vector3[points.Length];
            for (int i = 0; i < points.Length; i++)
            {
                string[] xyz = points[i].Split(':');
                float x;
                float y;
                float z;
                if (xyz.Length != 3 || !float.TryParse(xyz[0], NumberStyles.Float, c, out x)
                    || !float.TryParse(xyz[1], NumberStyles.Float, c, out y) || !float.TryParse(xyz[2], NumberStyles.Float, c, out z))
                {
                    return null;
                }

                result[i] = new Vector3(x, y, z);
            }

            return result;
        }

        // route stream, client: walk this client's copy of a streamed Sim to the goal of the route
        // the server's Sim just started (Rt), along this client's own native route. One simulator task per
        // Sim runs its routes; a goal that arrives while one runs replaces whatever was queued.
        // ExecutionFromNonSimTaskIsSafe lets DoRoute run off the Sim's own task (RoutingComponent:479), and
        // PlanToPointFromPoint plans from where the copy stands (no start-side validation). While a route
        // runs the position mirrors leave the Sim alone (State: WalkHoldsPlace) and the shell holds the Sim's animation
        // lines (HoldForRoute). The copy walks the server's path in the server's walk style (Rs, RouteRecorder) and finishes
        // the walk; when it ends, the copy snaps to where the server's Sim stopped (if more than ClientRouteSnapDistance
        // away) and the waiting lines play. ExpireClientRoutes stops a copy that walks longer than the server's own walk
        // took (WalkOverrun), and any after ClientRouteMaxHold (a lost end line). Any failure falls back to the mirror.
        private sealed class ClientRoute
        {
            public Vector3 Goal;
            public Vector3[] Waypoints;
            public string TypedPaths;  // the server's paths with doors (Rs field 17), null or "-" when none
            public bool FromPath;
            public bool Pending;
            public bool Running;
            public DateTime StartedUtc;
            public Route Current;
            // A mirror correction (StartMirrorWalk): a turn in place to Facing instead of a walk to Goal.
            public bool TurnOnly;
            public Vector3 Facing;
            public bool StopRequested;
            public DateTime StopRequestedUtc;
            // The route's exit-reason mask before this client cleared it, restored for a stop (-1 = unknown).
            public int ExitMask = -1;
            // Bumped when the watchdog gives up on a wedged route: the runner's late return then releases nothing.
            public int Generation;
            public bool WaitedForNativeReturn;
            public bool ServerEnded;
            public DateTime ServerEndedUtc;
            public Vector3 ServerEnd;
            public bool HasServerEndForward;
            public Vector3 ServerEndForward;
            public string ServerEndBy = "";  // Rx's by: stop, inactive, arrived
            public long SnapDueMs;           // the walk-end snap waits until then (walk.stop-snap-defer-ms); 0 = none waits
            public ulong DestObject;   // the server's route destination object and slot (Rs), 0 when it routed to a point
            public uint DestSlot;
            // The server's walk: when it started and ended (ms, the machine clock the dev stack shares; 0 = unknown).
            public long ServerStartMs;
            public long ServerEndMs;
            // The server's Stop call on this walk (Rh) while not yet replayed on the copy: its mode, and how far the
            // server's Sim had walked; and where the copy's route (or the server's newest leg) began.
            public bool HaltPending;
            public StopMode HaltMode;
            public float HaltMoved;
            public Vector3 StartPosition;
            // How far into its walk the server's Sim was at that call (WalkHaltTiming: ms or SimClock ticks by walk.halt-clock;
            // -1 = unknown, or a later leg: the distance rule), and when the copy's own walk began (its DoRoute; 0 = not
            // yet). ReceivedMs: when this walk's Rs reached this client (walk.start-lead-ms counts from it); LeadMs: how
            // long the copy's start waited for it; Legs: the server's legs after the first that this walk took on.
            public long HaltOffset = -1L;
            public long CopyStartMs;
            public long CopyStartTicks;
            public long ReceivedMs;
            public long LeadMs;
            public int Legs;
            // Stair watch: the stair leg last seen and its stairs, whether its climb was noted, where the copy
            // stood on it and since when, and whether its stall was noted.
            public object StairLeg;
            public Sims3.Gameplay.Core.Stairs StairObject;
            public bool StairClimbNoted;
            public Vector3 StairPlace;
            public DateTime StairStillUtc;
            public bool StairStallNoted;
            public bool StairRecovered;
            public bool ClimbLinesOn; // a ClimbLines record is open for this copy's climb
            // Piece 6, the portal-step timing: when (ms) the stair leg began on the copy and when its climb began (the
            // native stair action's start, where the entry step comes), -1 when none. Not StairStillUtc: it moves on
            // every step of the copy. The probe passes their age (Authority.PortalLegAge).
            public long StairLegStartMs = -1L;
            public long StairClimbStartMs = -1L;
            // Piece 6, the authority boundary (Authority, the shell's CopyAuthority): the server's walk handle (Rs field
            // 16; 0 for the mirror's own walk), field 9 as received (the follower trace's hash), whether this is the
            // mirror's correction walk, the plan RoutePath already chose (-1: the runner chooses), today's order when the
            // shell has no authority (LocalSteps, LocalAt), and when the follower trace last took a step.
            public ulong Handle;
            public string WaypointField;
            public bool Mirror;
            public int FirstPlan = -1;
            public int[] LocalSteps;
            public int LocalAt;
            public long TraceAtMs;
            // A stop asked for while the copy's task sleeps in the game's stair wait is held until the climb ends
            //: whether one is held, whether a held slot line asked for it, its mode and since when.
            public bool StopHeld;
            public bool StopHeldForAttachment;
            public StopMode StopHeldMode;
            public DateTime StopHeldUtc;
            // The server's walk style for this walk (Rs / Ru); applied to the client's route once it moves.
            public bool HasSpec;
            public RouteAnimationSpec Spec;
            public bool SpecApplied;
            public object StyledLeg; // the route action (a leg of the walk) the style went onto last
            public int RequestedStyle = -1; // the Sim.WalkStyle this walk requested on the copy (-1: none)
            // The server's walk style leg by leg (its Rs for each leg, in order), and the copy's leg now (-1: none yet).
            public readonly List<uint> LegStyles = new List<uint>();
            public int CopyLeg = -1;
            public readonly Dictionary<string, bool> SourceRoutes = new Dictionary<string, bool>();
            // The follower's correction (walk.follow): what is left of the move towards the server's Sim planned at
            // the last position sample, until when it is spread, when the last part was given, and where the copy was
            // put then (the game's own stride since is measured from it).
            public Vector3 FollowLeft;
            public long FollowUntilMs;
            public long FollowFromMs;
            public bool FollowHasPlace;
            public Vector3 FollowPlace;
            // What the follower gave this walk, along the copy's own stride (forward, back) and across it: metres.
            public float FollowForward;
            public float FollowBack;
            public float FollowAcross;
            public int FollowParts;
            // The same along the copy's stride since its leg now began (a portal leg puts the copy on its slots anew).
            public float FollowLegForward;
            public float FollowLegBack;
            // What set this copy's pace at the last pace note (NotePace).
            public object PaceLeg;
            public string PaceSig;
            public float PaceSpeed;
            public int PaceNotes;
            public int PaceTravelEvents;
            // The stuck watch (NoteStuck): where the copy was and where the server's Sim was when the copy last moved.
            public bool StuckArmed;
            public Vector3 StuckAt;
            public Vector3 StuckTarget;
            public long StuckSinceMs;
            public int StuckNotes;
            // walk.track (WalkTrack): where the tracker put the copy last tick, whether it gave up on this walk, whether
            // the copy was routing at its last tick and how far it was from the server's Sim then.
            public bool TrackEligible; // a walk of the server's (ReplayRoute), not a mirror correction
            public bool TrackHasPrev;
            public float TrackPrevX;
            public float TrackPrevZ;
            public bool TrackGaveUp;
            public bool TrackWasRouting;
            public float TrackLastError;
            // The facing the tracker gave the copy last update and when (the turn's rate bound), and whether the tracker
            // already stopped this walk's route at the end of the server's trajectory (TrackDrain).
            public bool TrackHasFacing;
            public float TrackPrevFx;
            public float TrackPrevFz;
            public long TrackTurnMs;
            public bool TrackDrainStopped;
            public bool TrackHaltLeft; // this walk's halt (Rh) was left to the drain (counted once)
            // Where and when the server's route follower ended this walk (Re), on this client's timeline, and whether
            // the tracker has ended the copy's route there.
            public bool TrackEnd;
            public bool TrackEndApplied;
            // walk.track 2: the walk window is open (the copy's root motion is off; the tracker places and faces it from
            // the record until the record is played out, its own route's return included).
            public bool TrackWindow;
            public long TrackEndMs;
            public uint TrackEndType;
            public float TrackEndX;
            public float TrackEndZ;
            public float TrackEndFx;
            public float TrackEndFz;
        }

        private sealed class ClientRouteRunner
        {
            private readonly ulong mSim;
            private readonly RouteAttachmentOrder.Run mRun;
            // The simulator task this runner runs in (the registry id RouteTaskCensus reads), set once it is registered;
            // and whether the runner has returned (a return before that is never reported as a start).
            private ulong mTaskId;
            private bool mReturned;

            public ClientRouteRunner(ulong sim, RouteAttachmentOrder.Run run)
            {
                mSim = sim;
                mRun = run;
            }

            // The task was registered: the copy's recovery record gets this run.
            public void Registered(ulong taskId)
            {
                mTaskId = taskId;
                if (!mReturned)
                {
                    Recovery.WalkStarted(mSim, taskId);
                }
            }

            public void Run()
            {
                try
                {
                    RunClientRoutes(mSim, mRun);
                }
                finally
                {
                    // This finally runs inside the native task's own body: the task has left its route call, the native
                    // confirmation piece 2 waits for. The shell releases the held lines when no other run is out
                    // (collapsed when this return confirms a walk that was asked to stop).
                    mReturned = true;
                    bool last = Attachments.Order.Finish(mRun);
                    if (!Recovery.RunnerReturned(mSim, mTaskId, last) && last)
                    {
                        PresentationApi.ReleaseHeldLines(mSim);
                    }
                }
            }
        }

        private static bool ScheduleClientRoute(ulong id, ClientRoute entry)
        {
            return ScheduleClientRoutePath(id, entry) == RouteStartPath.Started;
        }

        // Started, StartRefused (the attachment order began no run) or StartFaulted (the task did not register).
        private static RouteStartPath ScheduleClientRoutePath(ulong id, ClientRoute entry)
        {
            RouteAttachmentOrder.Run run = Attachments.Order.Begin(id, entry.Generation);
            if (run == null)
            {
                entry.Running = false;
                entry.Pending = false;
                return RouteStartPath.StartRefused;
            }

            try
            {
                ClientRouteRunner runner = new ClientRouteRunner(id, run);
                ObjectGuid task = Simulator.AddObject(new OneShotFunctionTask(new Function(runner.Run)));
                if (!task.IsValid)
                {
                    throw new InvalidOperationException("route task registration failed");
                }

                // The registry keys a task by its ObjectId, which AddObject returns: the same id the census reads.
                runner.Registered(task.Value);
                return RouteStartPath.Started;
            }
            catch (Exception)
            {
                entry.Running = false;
                entry.Pending = false;
                Attachments.Order.Fault(id);
                if (Attachments.Order.Finish(run)) PresentationApi.ReleaseHeldLines(id);
                sRoutesExceptions++;
                sRoutesLastError = "route task registration failed";
                return RouteStartPath.StartFaulted;
            }
        }

        private static readonly Dictionary<ulong, ClientRoute> sClientRoutes = new Dictionary<ulong, ClientRoute>();
        private static readonly Dictionary<ulong, string[]> sVehiclePendingRoutes = new Dictionary<ulong, string[]>();

        internal static void TakeVehicleOwnership(ulong localSim)
        {
            sMirrorTargets.Remove(localSim);
            sOnRails.Remove(localSim);
            sVehicleDismounts.OnVehicleHold(localSim);
            ClientRoute entry;
            if (sClientRoutes.TryGetValue(localSim, out entry))
            {
                entry.Pending = false;
                entry.ServerEnded = false;
                if (entry.Current != null)
                {
                    StopClientRoute(localSim, entry, "vehicle ownership");
                }
                entry.Generation++; // A late DoRoute return may neither snap nor release another owner's state.
                entry.Running = false;
                CloseWindow(localSim, entry, "vehicle");
                sClientRoutes.Remove(localSim);
            }
            StopAttachmentRuns(localSim);
            PresentationApi.ReleaseHeldLines(localSim);
        }

        internal static void ReleaseVehicleOwnership(ulong localSim)
        {
            sVehicleDismounts.OnVehicleRelease(localSim, UtcMs());
            Vehicles.EscapeStrandedForSim(new ObjectGuid(localSim),
                PresentationApi.ServerSimStanding(localSim) || !PresentationApi.ServerSimOnObject(localSim));
            string[] pending;
            if (sVehiclePendingRoutes.TryGetValue(localSim, out pending))
            {
                sVehiclePendingRoutes.Remove(localSim);
                ApplyRoute(pending);
            }
        }
        private static readonly TimeSpan ClientRouteMaxHold = TimeSpan.FromSeconds(20);
        // STOPGAP(boundary-recording): walk-end-snap a copy that ended its walk elsewhere jumps to the server's end; it should end there itself.
        private static float ClientRouteSnapDistance { get { return Tunables.Get("walk.end-snap", 0.1f); } }
        // The snap after a server walk that was stopped waits this long (ms; 0 = at once, as before). The game stops a
        // walk at an obstacle and walks on in the same breath (ObstacleEncounteredRouteInterruptAction: the route's end
        // line by stop and the next route's start carry the same time). The copy hears of the stop one stream delay
        // later and has walked on; the end line then put it back where the server's Sim stood, in one frame, and the
        // walk that followed began 35 ms later (ride 035346 on boot claude-series1, both clients: an Emergency stop
        // 1.50 m into a running leg, the copy 0.63 m from the server's place, of that 0.45 m across the path, placed
        // back in 36 ms; the scorer's teleport). With the wait, a walk that follows starts from where the copy
        // stopped and the snap is dropped; the follower closes what is left while the copy walks. With no walk in
        // that time the copy is placed as before. Only for an end by stop no further than StopSnapDeferMost away.
        // 150 ms by default since 2026-11-16 (the setting of series g and h; no ride of those series had such a stop,
        // so the wait itself is not yet shown in a ride).
        private static double StopSnapDeferMs { get { return Tunables.Get("walk.stop-snap-defer-ms", 150.0); } }
        private const float StopSnapDeferMost = 1.5f;
        private static long sSnapsDeferred, sSnapsDropped, sWalkEndPostureSkips, sReconcilePlaceGuarded;
        private static long sRoutesStopped, sRoutesPendingCaps;

        private static long sRoutesReceived;
        private static long sRoutesStarted;
        private static long sRoutesPlanFailed;
        private static long sRoutesFromPath;
        // Stage 1 of the sync research (2026-11-16, internal documentation): a copy walk lays
        // the server's path down as one SimPath (the G1b pattern RouteRecorder.TryRustPlan uses: InsertCustomPathAtIndex,
        // replans off, the result set to Succeeded) instead of asking this client's route planner for a search. The plan
        // census (PlanCensus) counted the copy walks' searches; with this on they should be none for walks with a path.
        // 0 off, 1 every walk with a path except a walk to an object's slot, 2 slot walks too. Off by default until the A/B.
        private static int LayPath { get { return (int)Tunables.Get("walk.lay-path", 0f); } }
        private static long sRoutesLaid;      // copy walks laid on the server's path, no search
        // Not for a walk to an object's slot: that keeps the slot plan, which ends facing the slot's way (sleep-bed
        // 2026-11-16: laid typed, the bed walk arrived on the point but the get-in clip snapped 129 degrees and 1.6 m;
        // planned to the slot it passed).
        // Level 3 (2026-11-16): a walk through doors is rebuilt from the server's typed paths (Rs field 17,
        // ServerHostMain.RoutePathsForStream): each path a one-path route of the server's type, a door's given its
        // object and start point (SetPathData), spliced in order (InsertRouteSubPathsAtIndex), as the engine's own
        // PortalRouteThroughAction does. Any mismatch keeps the walk as before and counts why (sLastTypedRefusal).
        private static long sRoutesLaidTyped;
        private static long sRoutesTypedRefused;
        private static long sRoutesTypedLeads; // door-first walks given a walking leg to the door (copy up to 1 m off)
        private static string sLastTypedRefusal = "-";
        private static long sRoutesLayFailed; // the engine refused the points: the walk was planned as before
        private static long sRoutesPathOffGoal;
        // STOPGAP(boundary-recording): walk-plan-tolerance the server's path is used only if it ends near the goal; replay the server's final path instead.
        private static float PathGoalTolerance { get { return Tunables.Get("walk.path-goal", 0.5f); } }
        private static long sRoutesChained;
        private static long sRoutesLegs; // starts that were the next leg of the walk the copy was on (kept walking)
        // STOPGAP(boundary-recording): walk-leg-match a door leg is recognised by its goal; RouteRecorder should name the walk each leg belongs to.
        private static float SameWalkGoalTolerance { get { return Tunables.Get("walk.same-goal", 0.15f); } }
        private static string sRouteFailDetails = string.Empty;
        private static long sRouteLagMsSum;
        private static long sRouteLagCount;
        private static long sRouteLagMsMax;
        // When (UTC) and on which Sim the worst lag and the last end snap came, so a spike outside every motion watch can
        // be matched to the scenario step or join that made it (a 6.8 s lag and a snap in the two-* suite, 2026-10-21).
        private static string sRouteLagMaxAt = "-";
        private static string sLastSnap = "-";
        private static long sRoutesDone;
        private static long sRoutesFailed;
        private static long sRoutesExceptions;
        private static long sRoutesHeldApplies;
        private static long sRoutesSnaps;
        private static long sRoutesFacings; // walks planned to the server's destination slot
        private static long sRoutesSlotOffGoal; // slot plans that ended away from the server's goal (server's path used)
        // STOPGAP(boundary-recording): walk-plan-tolerance a slot plan is used only if it ends on the server's goal; replay the server's final path instead.
        private static float SlotGoalTolerance { get { return Tunables.Get("walk.slot-goal", 0.15f); } }
        private static string sRoutesLastError = "-";
        private static string sRoutesLastStack = "-";

        // 0|Vp|rt|corr|actor|index|unsigned_path_type|x_cm|y_cm|z_cm.
        internal static bool ReplayNavEpoch(string[] f)
        {
            return ClientBoundaryRoute.Receipts.NavEpoch(f);
        }

        internal static bool ReplayRoutePoint(string[] f)
        {
            return ClientBoundaryRoute.Receipts.Point(ClientBoundaryRoute.Receipts.CurrentEpoch, f);
        }

        // seq|Rt|sim|x|y|z|tag|destSlot|destObj (Rs the same). What the line did (piece 3, lane C; WalkAnswers.RouteStart):
        // Applied when the copy's walk task is registered, the walk it is on takes the line as its next leg, or the copy
        // is on rails; Deferred client-walk while the copy finishes or stops its current walk first, attachment when
        // fenced or an attachment owns the copy's root. Walk lines are obligations, so they move no watermark.
        internal static ApplyAnswer ApplyRoute(string[] f)
        {
            return WalkAnswers.RouteStart(RoutePath(f));
        }

        private static RouteStartPath RoutePath(string[] f)
        {
            if (!ClientBoundaryRoute.IsNativeRoute(f))
            {
                return ClientBoundaryRoute.Receipts.Header(ClientBoundaryRoute.Receipts.CurrentEpoch, f) ? RouteStartPath.Receipt : RouteStartPath.ReceiptRefused;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (!simId.IsValid)
            {
                return RouteStartPath.Unbound;
            }

            if (simId.ObjectFromId<Sim>() == null)
            {
                return RouteStartPath.NotASim;
            }

            if (Vehicles.HoldsPosition(simId.Value))
            {
                sVehiclePendingRoutes[simId.Value] = f;
                return RouteStartPath.VehicleHeld;
            }

            if (Attachments.Order.IsFenced(simId.Value))
            {
                return Attachments.HoldFollowing(simId.Value, f) ? RouteStartPath.Fenced : RouteStartPath.FenceRefused;
            }

            if (!RootPlacementAllowed(simId.Value, simId.ObjectFromId<Sim>()))
            {
                sAttachedRoutesLeft++;
                return RouteStartPath.AttachmentOwnsRoot;
            }

            ClientRoute entry;
            if (Rails && !(sClientRoutes.TryGetValue(simId.Value, out entry) && entry.Running))
            {
                // On rails: no route, no plan. A walk that was already running when the switch came on finishes as it is.
                sOnRails[simId.Value] = true;
                sRailsWalks++;
                return RouteStartPath.Rails;
            }

            if (!sClientRoutes.TryGetValue(simId.Value, out entry))
            {
                if (Attachments.Order.HasRuns(simId.Value))
                    return Attachments.HoldFollowing(simId.Value, f) ? RouteStartPath.Fenced : RouteStartPath.FenceRefused;
                entry = new ClientRoute();
                sClientRoutes[simId.Value] = entry;
            }

            // The next leg of the walk the copy is on: the server's Sim walks through a door as one walk in sub-paths
            // (FollowRouteAction.PerformRoute pushes a FollowSubPathRouteAction for each path after the portal), each its
            // own Route.Start with the whole walk's goal and no waypoints. Restarting the copy's walk for each leg cost
            // 0.7 s a time to stop: the copy overran the server's walk and snapped 1.5-2.3 m (shower, sleep-bed,
            // 2026-10-17, once the fork's door fix let the server's Sim through). It keeps walking its own plan there.
            // Not a copy whose walk is being stopped: the server's Sim stopped too and walks again (two-chairs 2026-10-21:
            // an Emergency stop, a new route to the same chair 0.8 s later; taken as the next leg, the stopped copy never
            // walked again and was snapped 1.33 m into the chair). That one starts the new walk when the stop ends.
            Vector3 goal = new Vector3(float.Parse(f[3], c), float.Parse(f[4], c), float.Parse(f[5], c));
            uint destSlot = f.Length > 8 ? uint.Parse(f[7], c) : 0u;
            ulong destObject = f.Length > 8 ? PresentationApi.ReplayObject(ulong.Parse(f[8], c)).Value : 0uL;
            string sourceRoute = RouteStreamIdentity.StartHandle(f);
            if (entry.Running && entry.Current != null && !entry.TurnOnly && !entry.StopRequested && destSlot == entry.DestSlot && destObject == entry.DestObject
                && (goal - entry.Goal).Length() <= SameWalkGoalTolerance)
            {
                entry.ServerEnded = false;
                entry.HaltPending = false;
                entry.Legs++;
                if (sourceRoute.Length > 0) entry.SourceRoutes[sourceRoute] = true;
                Sim legSim = simId.ObjectFromId<Sim>();
                if (legSim != null)
                {
                    entry.StartPosition = legSim.Position; // a stop on this leg counts from here (Rh's moved)
                }

                sRoutesReceived++;
                sRoutesLegs++;
                string legStyle = "";
                if (f.Length > 14)
                {
                    uint hash = uint.Parse(f[11], c);
                    entry.LegStyles.Add(hash);
                    try
                    {
                        legStyle = " in " + SimWalkStyleRules.GetWalkStyleForLocomotionState(hash).ToString();
                    }
                    catch (Exception)
                    {
                        legStyle = " in style " + f[11];
                    }

                    // The copy is on this leg already (it got ahead of the server): restyle the leg under way.
                    if (entry.CopyLeg >= entry.LegStyles.Count - 1)
                    {
                        entry.SpecApplied = false;
                    }
                }

                Note(simId.Value, "walk goes on: the server's next leg (" + (entry.LegStyles.Count - 1).ToString(c) + ") to the same goal" + legStyle);
                ArmLegStyle(simId.Value, simId.ObjectFromId<Sim>(), entry);
                return RouteStartPath.NextLeg;
            }

            // A new walk replaces a walk on rails for this walk (piece 6): the new one is decided afresh below.
            sOnRails.Remove(simId.Value);
            entry.Goal = goal;
            entry.SourceRoutes.Clear();
            if (sourceRoute.Length > 0) entry.SourceRoutes[sourceRoute] = true;
            entry.TurnOnly = false;
            entry.Mirror = false;
            entry.FirstPlan = -1;
            entry.LocalSteps = null;
            ulong handle;
            entry.Handle = f.Length > 16 && ulong.TryParse(f[16], NumberStyles.Integer, c, out handle) ? handle : 0uL;
            entry.WaypointField = f.Length > 9 ? f[9] : null;
            Vector3[] waypoints = f.Length > 9 ? ParseWaypoints(f[9]) : null;
            entry.HasSpec = f.Length > 14;
            entry.SpecApplied = false;
            if (entry.HasSpec)
            {
                entry.Spec = new RouteAnimationSpec();
                entry.Spec.mStyleNameHash = uint.Parse(f[11], c);
                entry.Spec.mAge = uint.Parse(f[12], c);
                entry.Spec.mGender = uint.Parse(f[13], c);
                entry.Spec.mSpecies = uint.Parse(f[14], c);
            }

            entry.LegStyles.Clear();
            entry.CopyLeg = -1;
            TrackNewWalk(simId.Value, entry);
            entry.FollowForward = 0f;
            entry.FollowBack = 0f;
            entry.FollowAcross = 0f;
            entry.FollowParts = 0;
            entry.FollowLegForward = 0f;
            entry.FollowLegBack = 0f;
            entry.StyledLeg = null;
            if (entry.HasSpec)
            {
                entry.LegStyles.Add(entry.Spec.mStyleNameHash);
            }

            entry.Waypoints = waypoints;
            entry.TypedPaths = f.Length > 17 ? f[17] : null;
            entry.DestSlot = destSlot;
            entry.DestObject = destObject;
            entry.Pending = true;
            if (entry.SnapDueMs != 0L)
            {
                entry.SnapDueMs = 0L;
                sSnapsDropped++;
                Note(simId.Value, "walk end snap dropped: the server's Sim walks on, the copy starts this walk from where it stopped");
            }

            entry.ServerEnded = false;
            entry.HasServerEndForward = false;
            entry.ServerEndForward = Vector3.Zero;
            entry.HaltPending = false;
            entry.HaltOffset = -1L;
            entry.Legs = 0;
            entry.ReceivedMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            sRoutesReceived++;
            long serverStartMs;
            entry.ServerStartMs = 0L;
            entry.ServerEndMs = 0L;
            if (f.Length > 10 && long.TryParse(f[10], NumberStyles.Integer, c, out serverStartMs))
            {
                entry.ServerStartMs = serverStartMs;
                // Server and clients share a machine clock in the dev stack: how late the route reached this client.
                long lag = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond - serverStartMs;
                sRouteLagMsSum += lag;
                sRouteLagCount++;
                if (lag > sRouteLagMsMax)
                {
                    sRouteLagMsMax = lag;
                    sRouteLagMaxAt = DateTime.UtcNow.ToString("HH:mm:ss", c) + "/" + simId.Value.ToString(c);
                }
            }

            // A copy on the server's path that is still walking finishes it, then walks the next route (the server's Sim
            // usually starts the next one where the last ended, often a short step into an object's slot); stopping
            // it there left it standing mid-way (cold-test-082). Otherwise the newest goal replaces the route.
            if (entry.Running && entry.Current != null && !(entry.FromPath && waypoints != null))
            {
                Note(simId.Value, "walk stop: a new walk replaces it");
                StopClientRoute(simId.Value, entry, "a new walk replaces this one");
            }
            else if (entry.Running && entry.Current != null)
            {
                sRoutesChained++;
            }
            if (!entry.Running)
            {
                // Piece 6: the walk's plan is chosen here, so a walk the copy cannot lay at all (no path sent, the arm)
                // goes on rails without a walk task: it is never a piece 2 record. Otherwise the runner tries the plan.
                Sim walker = simId.ObjectFromId<Sim>();
                entry.FirstPlan = ChooseWalkPlan(simId.Value, entry, walker);
                if (entry.FirstPlan == PresentationApi.AuthorityPlanRails)
                {
                    entry.FirstPlan = -1;
                    entry.Pending = false;
                    StartRailsWalk(simId.Value, entry, "no-path");
                    return RouteStartPath.Rails;
                }

                entry.Running = true;
                entry.StopRequested = false;
                entry.StartedUtc = DateTime.UtcNow;
                return ScheduleClientRoutePath(simId.Value, entry);
            }

            return RouteStartPath.AfterCurrent; // the runner walks it once the current walk returns
        }

        // ---- Piece 6: the authority boundary (internal documentation, "the client authority boundary") ----------
        // The client is a display: a copy walk is the server's decision. The shell's CopyAuthority (through Authority)
        // gives one plan per walk and, when the plan is refused, the next plan or the named fallback; the runner tries
        // each and does every native thing. With walk.own-search 1 (the default) the order is today's: turn, lay
        // (walk.lay-path), typed (level 3), slot, corner, own. With walk.own-search 0 (the arm): the waypoints laid, the
        // typed paths laid (doors and stairs: a stair is a PortalPath carrying the stairs object, laid with SetPathData as
        // for a door, internal documentation), a slot walk's slot plan (the one counted search, user
        // answer 2), the mirror's walk laid straight; a walk the copy cannot lay goes on rails for that walk and is flagged
        // (user answer 1). A rails walk starts no native walk: each Pz places the copy (ApplyStreamPosition) until its Rx.
        // In a shell without the authority the runner keeps today's order itself (LocalSteps).

        // A laid route (the server's points, a typed rebuild, a straight line): replans off, so a push mid-walk does not
        // turn the copy to a plan of its own, and the plan result Succeeded, as DoRoute needs.
        private static void LaidPlanSucceeded(Route route)
        {
            route.ReplanAllowed = false;
            RoutePlanResult laidPlan = route.PlanResult;
            laidPlan.mType = RoutePlanResultType.Succeeded;
            route.PlanResult = laidPlan;
        }

        // The walk's facts as CopyAuthority reads them, and its first plan.
        private static int ChooseWalkPlan(ulong id, ClientRoute entry, Sim sim)
        {
            bool hasWaypoints = !entry.TurnOnly && entry.Waypoints != null && entry.Waypoints.Length > 0;
            bool onGoal = !hasWaypoints || (entry.Waypoints[entry.Waypoints.Length - 1] - entry.Goal).Length() <= PathGoalTolerance;
            bool typed = !entry.TurnOnly && entry.TypedPaths != null && entry.TypedPaths.Length > 0 && entry.TypedPaths != "-";
            bool slot = !entry.TurnOnly && SlotTarget(entry) != null;
            int plan = Authority.Choose(id, entry.Handle, entry.TurnOnly, entry.Mirror, hasWaypoints, onGoal, typed, slot, null);
            if (plan != Authority.Unavailable)
            {
                entry.LocalSteps = null;
                return plan;
            }

            // An older shell: today's order, kept here (CopyAuthority.TodaySteps' rule).
            List<int> steps = new List<int>();
            if (entry.TurnOnly)
            {
                steps.Add(PresentationApi.AuthorityPlanTurn);
            }
            else
            {
                int lay = LayPath;
                bool waypoints = hasWaypoints && onGoal;
                if (lay > 0 && waypoints && (lay >= 2 || !slot)) steps.Add(PresentationApi.AuthorityPlanLay);
                if (lay >= 3 && typed && !slot) steps.Add(PresentationApi.AuthorityPlanTyped);
                if (slot) steps.Add(PresentationApi.AuthorityPlanSlot);
                if (waypoints) steps.Add(PresentationApi.AuthorityPlanCorner);
                steps.Add(PresentationApi.AuthorityPlanOwn);
            }

            entry.LocalSteps = steps.ToArray();
            entry.LocalAt = 0;
            return entry.LocalSteps[0];
        }

        // The current plan was refused (why): the next plan, or the fallback (Rails, Place or None).
        private static int NextWalkPlan(ulong id, ClientRoute entry, string why)
        {
            if (entry.LocalSteps == null)
            {
                int plan = Authority.Refused(id, why);
                return plan == Authority.Unavailable ? PresentationApi.AuthorityPlanNone : plan;
            }

            entry.LocalAt++;
            return entry.LocalAt < entry.LocalSteps.Length ? entry.LocalSteps[entry.LocalAt] : PresentationApi.AuthorityPlanNone;
        }

        // The server's destination object when it is an object's slot this client has (not a Sim's: a social partner
        // moves), else null.
        private static Sims3.Gameplay.Abstracts.GameObject SlotTarget(ClientRoute entry)
        {
            if (entry.DestObject == 0uL || entry.DestSlot == 0u)
            {
                return null;
            }

            Sims3.Gameplay.Abstracts.GameObject dest = Sims3.Gameplay.Abstracts.GameObject.GetObject<Sims3.Gameplay.Abstracts.GameObject>(new ObjectGuid(entry.DestObject));
            return dest == null || dest is Sim ? null : dest;
        }

        private static string PlanName(int plan)
        {
            if (plan == PresentationApi.AuthorityPlanTurn) return "turn";
            if (plan == PresentationApi.AuthorityPlanLay) return "laid";
            if (plan == PresentationApi.AuthorityPlanTyped) return "typed";
            if (plan == PresentationApi.AuthorityPlanSlot) return "slot";
            if (plan == PresentationApi.AuthorityPlanCorner) return "corner";
            if (plan == PresentationApi.AuthorityPlanOwn) return "own";
            if (plan == PresentationApi.AuthorityPlanStraight) return "straight";
            if (plan == PresentationApi.AuthorityPlanRails) return "rails";
            if (plan == PresentationApi.AuthorityPlanPlace) return "place";
            return "none";
        }

        // The fallback's kind as CopyAuthority names it, for the follower trace and the note (the shell counts its own).
        private static string FallbackKind(int refusedPlan, string why)
        {
            string w = why == null ? "none" : why.Replace(' ', '-');
            if (refusedPlan == PresentationApi.AuthorityPlanLay) return "lay-refused";
            if (refusedPlan == PresentationApi.AuthorityPlanTyped) return "typed:" + w;
            if (refusedPlan == PresentationApi.AuthorityPlanSlot) return "slot:" + w;
            if (refusedPlan == PresentationApi.AuthorityPlanStraight) return "mirror-place";
            return "no-path";
        }

        // This walk goes on rails: no native walk, each Pz places the copy until the walk's Rx (Authority.Ended). The
        // copy slides, so a ride with a rails walk is never a strict pass (the scorer flags it).
        private static void StartRailsWalk(ulong id, ClientRoute entry, string fallback)
        {
            sOnRails[id] = true;
            sRailsWalks++;
            sAuthorityRails++;
            bool typed = entry.TypedPaths != null && entry.TypedPaths != "-" && (entry.Waypoints == null || entry.Waypoints.Length == 0);
            Authority.TraceWalk(id, entry.Handle, typed ? entry.TypedPaths : entry.WaypointField, typed, fallback);
            Note(id, "authority " + fallback + ": walk on rails to " + entry.Goal.x.ToString("F2", CultureInfo.InvariantCulture) + ","
                + entry.Goal.z.ToString("F2", CultureInfo.InvariantCulture) + " (no native walk; each Pz places the copy until the walk's end)");
        }

        // The mirror's walk could not be laid (mirror-place): one placement at its target, as the mirror would.
        private static bool MirrorPlace(ulong id, Sim sim, ClientRoute entry)
        {
            if (!RootPlacementAllowed(id, sim) || Attachments.Order.HasRuns(id))
            {
                return false;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                float off = (sim.Position - entry.Goal).Length();
                PresentationApi.LocalContext = "mirror place";
                Reconcile.NotePlaced(id, off, "mirror place");
                SetSimPositionAndPromoteLod(sim, entry.Goal);
                MirrorTarget pending;
                if (sMirrorTargets.TryGetValue(id, out pending) && pending.HasForward)
                {
                    sim.SetForward(pending.Forward);
                }

                sAuthorityMirrorPlaces++;
                Note(id, "authority mirror-place " + off.ToString("F2", CultureInfo.InvariantCulture) + " m: the straight walk was refused");
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            return true;
        }

        // A rails walk's Rx: the copy at the server's walk end (its last Pz put it near), unless an attachment holds it.
        private static void PlaceRailsEnd(ulong id, Vector3 end)
        {
            Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
            if (sim == null || sim.HasBeenDestroyed)
            {
                return;
            }

            bool parented = !RootPlacementAllowed(id, sim);
            string hold = Authority.RailsHold(Attachments.Order.Pending(id) != null, Attachments.Order.IsFaulted(id), Attachments.Order.HasRuns(id),
                parented);
            float off = (sim.Position - end).Length();
            if (hold != null || parented || off <= ClientRouteSnapDistance)
            {
                return;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.LocalContext = "rails";
                Reconcile.NotePlaced(id, off, "rails");
                SetSimPositionAndPromoteLod(sim, end);
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            sAuthorityRailsEndPlaces++;
        }

        // A step of the follower trace (card 55's E3/E4): the copy's place, its leg, and the server's place at T. At most
        // one every TraceStepMs per copy; nothing is written anywhere but the shell's memory.
        private const long TraceStepMs = 100L;

        private static void TraceStepOf(ulong id, ClientRoute entry, Vector3 here, long nowMs, bool force)
        {
            if (!Authority.Available || (!force && nowMs - entry.TraceAtMs < TraceStepMs))
            {
                return;
            }

            entry.TraceAtMs = nowMs;
            MirrorTarget pending;
            float sx = 0f;
            float sz = 0f;
            if (sMirrorTargets.TryGetValue(id, out pending) && !Authority.ServerAt(pending.ServerId, out sx, out sz) && pending.HasPosition)
            {
                sx = pending.Position.x;
                sz = pending.Position.z;
            }

            Authority.TraceStep(id, SimClock.CurrentTicks, here.x, here.z, entry.CopyLeg, sx, sz);
        }

        // While the copy's server walk has not ended (no Rx yet, or its end snap waits), the position rung waits: the end
        // places the copy (meas-p5-1: the rung placed 0.27 m off and the walk end snap put it back 0.9 s later).
        private static bool ServerWalkEndPending(ulong id)
        {
            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(id, out entry) || entry.TurnOnly || entry.Mirror || entry.ReceivedMs == 0L)
            {
                return false;
            }

            if (DateTime.UtcNow - entry.StartedUtc > ClientRouteMaxHold)
            {
                return false; // a lost end line: the rung may place
            }

            return !entry.ServerEnded || entry.SnapDueMs != 0L;
        }

        // Where the position rung places: the server's walk end (Rx) when the copy's last walk was the server's and the
        // server's Sim has not moved since it ended, else the newest Pz.
        private static bool WalkEndTarget(ulong id, MirrorTarget pending, out Vector3 end)
        {
            ClientRoute entry;
            end = pending.Position;
            if (!sClientRoutes.TryGetValue(id, out entry) || entry.TurnOnly || entry.Mirror || entry.Running || !entry.ServerEnded
                || entry.ReceivedMs == 0L || pending.ServerMovedUtc > entry.ServerEndedUtc)
            {
                return false;
            }

            end = entry.ServerEnd;
            return true;
        }

        // The mirror's correction done by the copy itself on the walk runner (its lines wait meanwhile, as for a server
        // walk): a walk to goal, or (turnOnly) a turn in place to facing. Its own end: the walk's end snap lands on goal
        // exactly, and WalkOverrun allows distance / mirror.walk-speed + mirror.walk-slack. A server walk replaces it.
        private static bool StartMirrorWalk(ulong id, Sim sim, Vector3 goal, bool turnOnly, Vector3 facing)
        {
            if (!RootPlacementAllowed(id, sim) || Attachments.Order.HasRuns(id) || sOnRails.ContainsKey(id))
            {
                return false; // a walk on rails: its position lines place the copy until its end
            }

            sPendingFacingTurns.Remove(id);

            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(id, out entry))
            {
                entry = new ClientRoute();
                sClientRoutes[id] = entry;
            }

            if (entry.Running)
            {
                return false;
            }

            DateTime now = DateTime.UtcNow;
            long nowMs = now.Ticks / TimeSpan.TicksPerMillisecond;
            float distance = (sim.Position - goal).Length();
            entry.Goal = goal;
            entry.Waypoints = null;
            entry.HasSpec = false;
            entry.SpecApplied = false;
            entry.TurnOnly = turnOnly;
            entry.TrackEligible = false; // a mirror walk is the copy's own correction, not a server walk to track
            entry.Facing = facing;
            // Piece 6: the mirror's own walk (no server handle); the arm lays it straight (mirror-place when refused).
            entry.Mirror = !turnOnly;
            entry.Handle = 0uL;
            entry.WaypointField = null;
            entry.FirstPlan = -1;
            entry.LocalSteps = null;
            entry.ServerEnded = true;
            entry.ServerEndedUtc = now;
            entry.ServerEnd = goal;
            entry.HasServerEndForward = false;
            entry.ServerEndForward = Vector3.Zero;
            entry.SourceRoutes.Clear();
            entry.ServerEndBy = "";
            entry.SnapDueMs = 0L; // the copy's own walk to the server's place takes over
            entry.ServerStartMs = nowMs;
            entry.ServerEndMs = nowMs + (long)(1000.0 * (MirrorWalkSlack + distance / Math.Max(0.1, MirrorWalkSpeed)));
            entry.ReceivedMs = 0L; // the copy's own correction: no lead, and no server stop to replay
            entry.HaltOffset = -1L;
            entry.Legs = 0;
            entry.Pending = true;
            entry.Running = true;
            entry.StopRequested = false;
            entry.StartedUtc = now;
            if (!ScheduleClientRoute(id, entry))
            {
                return false;
            }
            if (turnOnly)
            {
                sMirrorTurns++;
            }
            else
            {
                sMirrorWalks++;
            }

            Note(id, turnOnly ? "mirror turn to the server's facing" : "mirror walk " + distance.ToString("F2", CultureInfo.InvariantCulture) + " m to the server's Sim");
            return true;
        }

        private static void RunClientRoutes(ulong id, RouteAttachmentOrder.Run run)
        {
            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(id, out entry) || entry.Generation != run.Generation)
            {
                return;
            }

            // A run cancelled between scheduling and this first call (an attachment line deferred it) must still pass
            // through the finally below: it is what clears Running. Returning early here left the record marked running
            // with no walk and no task, so Walks.State held every later line for the copy (rides 301-304, 2026-11-18).
            if (run.Cancelled)
            {
                sRoutesCancelledUnstarted++;
            }

            int generation = run.Generation;
            int pendingPass = 0;
            try
            {
                while (entry.Pending && !run.Cancelled && !Attachments.Order.IsFenced(id) && entry.Generation == generation)
                {
                    if (pendingPass >= WalkTrack.MaxPendingRoutePasses)
                    {
                        sRoutesPendingCaps++;
                        Note(id, "walk runner capped after " + pendingPass.ToString(CultureInfo.InvariantCulture) + " pending passes");
                        break;
                    }

                    pendingPass++;
                    entry.Pending = false;
                    entry.StartedUtc = DateTime.UtcNow;
                    entry.CopyStartMs = 0L;
                    entry.LeadMs = 0L;
                    Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                    if (sim == null || sim.HasBeenDestroyed)
                    {
                        break;
                    }

                    if (!RootPlacementAllowed(id, sim))
                    {
                        sAttachedRoutesLeft++;
                        break;
                    }

                    try
                    {
                        // A puppet the server has stood up walks; its Po may still be on the way.
                        if (sim.Posture != null && sim.Posture != sim.Standing && PresentationApi.PresenterOn())
                        {
                            PresentationApi.StandPuppet(id);
                        }

                        PromoteLotAndSimLod(sim, entry.Goal);
                        PresentationApi.RepairOwnMachines(sim.ObjectId);
                        Route route = NewCopyRoute(sim);
                        bool planned = false;
                        string tried = "";
                        Vector3[] waypoints = entry.TurnOnly ? null : entry.Waypoints;
                        // A path that does not end at the goal is not the walk the server's Sim makes: fridge-snack
                        // (2026-10-14) sent the Sim's own start twice for a walk to the fridge's slot 2.55 m away, and the
                        // copy arrived without moving, then snapped there when the server's walk ended. Plan to the goal.
                        if (waypoints != null && waypoints.Length > 0 && (waypoints[waypoints.Length - 1] - entry.Goal).Length() > PathGoalTolerance)
                        {
                            waypoints = null;
                            sRoutesPathOffGoal++;
                        }

                        // A walk to an object's slot is planned to that slot, as the server's was: the engine then ends it
                        // facing the way the slot does, turning as part of the walk. What plays next starts from there, and
                        // root motion is incremental from where a clip starts (native-animation-update.md): on the server's
                        // waypoints the copy side-stepped 0.57 m to a dining chair without turning, entered "Sitting 45"
                        // 45 degrees off and sat 0.5 m off the seat; a SetForward on arrival snapped it mid-clip.
                        // Not a Sim's slot: a social's partner moves (and this client's copy of it stands where the stream
                        // put it), so its slot is no fixed place; those walks keep the server's path (social-chat: a walk to
                        // the partner's slot overran and snapped 0.95 m). The puppet's route options go on before planning:
                        // planned around the other Sim's copy, a walk to the loveseat overran and snapped 0.55 m.
                        // Piece 6: the plan comes from the authority (ChooseWalkPlan; RoutePath may have chosen it), one
                        // at a time; a refused plan gives the next, or the fallback.
                        Sims3.Gameplay.Abstracts.GameObject dest = entry.TurnOnly ? null : SlotTarget(entry);
                        int plan = entry.FirstPlan >= 0 ? entry.FirstPlan : ChooseWalkPlan(id, entry, sim);
                        entry.FirstPlan = -1;
                        int refusedPlan = PresentationApi.AuthorityPlanNone;
                        string why = null;
                        bool toSlot = false;
                        bool laidWalk = false;
                        bool typedWalk = false;
                        for (int attempt = 0; attempt < 8 && !planned; attempt++)
                        {
                            why = null;
                            if (plan == PresentationApi.AuthorityPlanTurn)
                            {
                                // The mirror's facing correction: a turn in place, animated like the game's own. Planned on a
                                // copy route (marked the mod's before the plan: Sim.CreateRouteTurnToFace plans inside the
                                // call, so the plan seam took the turn for the game's own and the client game-plan gate
                                // refused it, about once a second on each client on boot claude-v18k). The engine's
                                // CreateRouteTurnToFace is CreateRoute then PlanRouteTurnToFace.
                                route = sim.RoutingComponent.PlanRouteTurnToFace(route, sim.Position + entry.Facing);
                                planned = true;
                            }
                            else if (plan == PresentationApi.AuthorityPlanLay)
                            {
                                // Stage 1 of the sync research: the server's path laid as one SimPath, no search.
                                if (waypoints != null && waypoints.Length > 0)
                                {
                                    bool skipFirst = (waypoints[0] - sim.Position).Length() < 0.05f;
                                    Vector3[] laid = new Vector3[waypoints.Length + (skipFirst ? 0 : 1)];
                                    laid[0] = sim.Position;
                                    for (int w = skipFirst ? 1 : 0, at = 1; w < waypoints.Length; w++, at++)
                                    {
                                        laid[at] = waypoints[w];
                                    }

                                    if (laid.Length >= 2 && route.InsertCustomPathAtIndex(0u, laid, false, true, PathType.SimPath))
                                    {
                                        LaidPlanSucceeded(route);
                                        planned = true;
                                        laidWalk = true;
                                        sRoutesLaid++;
                                    }
                                }

                                if (!planned)
                                {
                                    sRoutesLayFailed++;
                                    why = "lay refused";
                                }
                            }
                            else if (plan == PresentationApi.AuthorityPlanTyped)
                            {
                                // Doors and stairs: each path a sub-path of the server's type and object (SetPathData).
                                string refusal = entry.TypedPaths == null ? "parse" : LayTypedPaths(sim, route, entry.TypedPaths, entry.Goal);
                                if (refusal == null)
                                {
                                    LaidPlanSucceeded(route);
                                    planned = true;
                                    laidWalk = true;
                                    typedWalk = true;
                                    sRoutesLaidTyped++;
                                }
                                else
                                {
                                    sRoutesTypedRefused++;
                                    sLastTypedRefusal = refusal;
                                    why = refusal;
                                }
                            }
                            else if (plan == PresentationApi.AuthorityPlanSlot && dest == null)
                            {
                                why = "slot gone"; // the destination object left this client since the walk was chosen
                            }
                            else if (plan == PresentationApi.AuthorityPlanSlot)
                            {
                                // Only the server's walk: a slot plan that ends elsewhere than the server's goal (a shower's
                                // stall reached through its door, a bed side) ended 0.3-0.5 m short and snapped round on
                                // arrival; those keep the server's path.
                                RoutePlanResult slotPlan = route.PlanToSlotFromPoint(sim.Position, dest, (Slot)entry.DestSlot);
                                bool slotOnGoal = slotPlan.Succeeded() && (slotPlan.mDestination - entry.Goal).Length() <= SlotGoalTolerance;
                                if (slotPlan.Succeeded() && !slotOnGoal)
                                {
                                    sRoutesSlotOffGoal++;
                                }

                                if (slotOnGoal)
                                {
                                    planned = true;
                                    toSlot = true;
                                    sRoutesFacings++;
                                }
                                else
                                {
                                    why = slotPlan.Succeeded() ? "slot off goal" : slotPlan.mType.ToString();
                                }
                            }
                            else if (plan == PresentationApi.AuthorityPlanCorner && (waypoints == null || waypoints.Length == 0))
                            {
                                why = "path none";
                            }
                            else if (plan == PresentationApi.AuthorityPlanCorner)
                            {
                                // The server's path: plan to its first corner, then its straight segments to the goal.
                                RoutePlanResult cornerPlan = route.PlanToPointFromPoint(sim.Position, waypoints[0]);
                                if (cornerPlan.Succeeded())
                                {
                                    for (int w = 1; w < waypoints.Length; w++)
                                    {
                                        route.Append(waypoints[w]);
                                    }

                                    // The planned destination is the first waypoint; a mid-walk replan (a push, another Sim in
                                    // the way) would turn the copy back to it. Make the goal the destination, keeping the path.
                                    route.ClearDestinationList();
                                    Sims3.SimIFace.RouteDestinations.PointDestination goal = new Sims3.SimIFace.RouteDestinations.PointDestination();
                                    goal.mPoint = entry.Goal;
                                    route.AddDestination(goal);
                                    planned = true;
                                    sRoutesFromPath++;
                                }
                                else
                                {
                                    why = "path " + cornerPlan.mType.ToString();
                                }
                            }
                            else if (plan == PresentationApi.AuthorityPlanOwn)
                            {
                                RoutePlanResult ownPlan = route.PlanToPointFromPoint(sim.Position, entry.Goal);
                                if (ownPlan.Succeeded())
                                {
                                    planned = true;
                                }
                                else
                                {
                                    why = ownPlan.mType.ToString();
                                }
                            }
                            else if (plan == PresentationApi.AuthorityPlanStraight)
                            {
                                // The mirror's correction walk laid as a straight line from the copy to its target.
                                if ((entry.Goal - sim.Position).Length() >= 0.05f
                                    && route.InsertCustomPathAtIndex(0u, new Vector3[] { sim.Position, entry.Goal }, false, true, PathType.SimPath))
                                {
                                    LaidPlanSucceeded(route);
                                    planned = true;
                                    laidWalk = true;
                                    sAuthorityStraight++;
                                }
                                else
                                {
                                    why = "straight refused";
                                }
                            }
                            else
                            {
                                break; // Rails, Place, None: no walk to try
                            }

                            if (planned)
                            {
                                break;
                            }

                            if (plan != PresentationApi.AuthorityPlanOwn)
                            {
                                string piece = plan == PresentationApi.AuthorityPlanTyped ? "typed " + why : plan == PresentationApi.AuthorityPlanSlot ? "slot " + why : why;
                                tried += (tried.Length > 0 ? ", " : "") + piece;
                            }

                            refusedPlan = plan;
                            route = NewCopyRoute(sim);
                            plan = NextWalkPlan(id, entry, why);
                        }

                        if (planned && entry.LocalSteps == null)
                        {
                            Authority.Took(id);
                        }

                        entry.FromPath = planned && !entry.TurnOnly && plan != PresentationApi.AuthorityPlanOwn;
                        if (!planned)
                        {
                            long failedMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                            if (plan == PresentationApi.AuthorityPlanRails && !entry.ServerEnded)
                            {
                                // The arm: a walk the copy cannot lay goes on rails for that walk, flagged (user answer 1).
                                StartRailsWalk(id, entry, FallbackKind(refusedPlan, why));
                                continue;
                            }

                            if (plan == PresentationApi.AuthorityPlanPlace && MirrorPlace(id, sim, entry))
                            {
                                Reconcile.WalkEnded(id, true, 0L, failedMs);
                                continue;
                            }

                            // Before 2026-10-20 this gave up without a note: the copy stood still and snapped when the
                            // server's walk ended, with nothing in the motion watch to say why (see NewCopyRoute).
                            sRoutesPlanFailed++;
                            Note(id, "walk plan failed to " + entry.Goal.x.ToString("F2", CultureInfo.InvariantCulture) + "," + entry.Goal.z.ToString("F2", CultureInfo.InvariantCulture)
                                + ": own " + (why ?? "none") + (tried.Length > 0 ? " (" + tried + ")" : ""));
                            Reconcile.WalkEnded(id, false, 0L, failedMs);
                            continue;
                        }

                        // The follower trace (card 55's E3/E4): this walk's handle, the laid path field as received, its
                        // legs (a typed field) and the plan. Positions are added as the copy walks (TraceStepOf).
                        if (!entry.TurnOnly)
                        {
                            Authority.TraceWalk(id, entry.Handle, typedWalk ? entry.TypedPaths : entry.WaypointField, typedWalk,
                                tried.Length > 0 ? "after:" + tried.Replace(' ', '-').Replace(',', '+') : null);
                        }

                        entry.StairLegStartMs = -1L;
                        entry.StairClimbStartMs = -1L;
                        entry.TraceAtMs = 0L;

                        // The server drives this walk: exit reasons this client sets on its copy (its queue mirror, input
                        // capture) must not abort it. On client 3 half the walks on the server's path ended 1-3 m short
                        // with a successful plan (cold-test-084).
                        entry.ExitMask = route.ExitReasonsInterrupt;
                        route.ExitReasonsInterrupt = 0;

                        // walk.start-lead-ms: a server walk starts that long after its Rs reached this client, so the
                        // copy is behind the server's Sim when an Rh comes and can stop at the same point (WalkHaltTiming).
                        // A newer walk for this Sim (Pending) is planned instead; a given-up runner leaves.
                        if (!entry.TurnOnly && entry.ReceivedMs > 0L && StartLeadMs > 0L)
                        {
                            long waitedFrom = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                            int leadLoops = 0;
                            while (!run.Cancelled && !entry.Pending && entry.Generation == generation && !sim.HasBeenDestroyed && sim.InWorld)
                            {
                                long nowLeadMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                                long left = WalkHaltTiming.LeadLeft(nowLeadMs - entry.ReceivedMs, StartLeadMs);
                                if (left <= 0L || !WalkTrack.ShouldContinueLeadWait(nowLeadMs - entry.ReceivedMs, StartLeadMs, nowLeadMs - waitedFrom, leadLoops))
                                {
                                    break;
                                }

                                leadLoops++;
                                Simulator.Sleep(0);
                            }

                            entry.LeadMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond - waitedFrom;
                            if (entry.Pending || entry.Generation != generation)
                            {
                                continue;
                            }

                            sRoutesLeadWaits++;
                        }

                        if (run.Cancelled || Attachments.Order.IsFenced(id) || entry.Generation != generation || !RootPlacementAllowed(id, sim))
                        {
                            break;
                        }

                        sRoutesStarted++;
                        entry.Current = route;
                        entry.StopRequested = false;
                        entry.StopHeld = false;
                        entry.StopHeldForAttachment = false;
                        run.NativeWork = route;
                        run.ExitMask = entry.ExitMask;
                        entry.StartPosition = sim.Position;
                        Note(id, "walk start from " + sim.Position.x.ToString("F2", CultureInfo.InvariantCulture) + "," + sim.Position.z.ToString("F2", CultureInfo.InvariantCulture)
                            + " to " + entry.Goal.x.ToString("F2", CultureInfo.InvariantCulture) + "," + entry.Goal.z.ToString("F2", CultureInfo.InvariantCulture)
                            + (toSlot ? " to the server's slot" : laidWalk ? " laid on the server's path (" + (waypoints == null ? 0 : waypoints.Length).ToString(CultureInfo.InvariantCulture) + " waypoints)" : plan != PresentationApi.AuthorityPlanOwn ? " on the server's path (" + (waypoints == null ? 0 : waypoints.Length).ToString(CultureInfo.InvariantCulture) + " waypoints)" : " own plan" + (tried.Length > 0 ? " (" + tried + ")" : waypoints == null ? " (no server path)" : " (server path empty)"))
                            + " (authority " + PlanName(plan) + ")"
                            + (entry.RequestedStyle >= 0 || !entry.HasSpec ? "" : " in " + (ServerStyleName(entry))));
                        RequestServerStyle(sim, entry);
                        bool done;
                        string exitBefore = "-";
                        long routeCallsBefore = -1L;
                        long routeFailuresBefore = -1L;
                        long simTicksBefore = -1L;
                        try
                        {
                            entry.CopyStartMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
                            entry.CopyStartTicks = SimClock.CurrentTicks;
                            if (entry.HaltPending)
                            {
                                if (entry.HaltOffset >= 0L)
                                {
                                    sRoutesHaltsHeld++;
                                }

                                WatchHalt(id, entry); // an Rh that came before the copy began its walk
                            }

                            if (run.Cancelled || Attachments.Order.IsFenced(id) || entry.Generation != generation || !RootPlacementAllowed(id, sim))
                            {
                                break;
                            }

                            if (FenceDiag.Watching(id))
                            {
                                Note(id, "walk route call: running " + (entry.Running ? "1" : "0") + ", pending " + (entry.Pending ? "1" : "0")
                                    + ", stopRequested " + (entry.StopRequested ? "1" : "0") + ", stopHeld " + (entry.StopHeld ? "1" : "0")
                                    + ", cancelled " + (run.Cancelled ? "1" : "0") + ", fenced " + (Attachments.Order.IsFenced(id) ? "1" : "0")
                                    + ", recovery " + FenceDiag.State(id));
                            }

                            exitBefore = sim.ExitReason.ToString().Replace(", ", "+");
                            routeCallsBefore = RouteCalls();
                            routeFailuresBefore = RouteFailures();
                            simTicksBefore = Simulator.TicksElapsed();
                            done = sim.DoRoute(route);
                        }
                        finally
                        {
                            run.NativeWork = null;
                            UnrequestServerStyle(sim, entry);
                        }

                        Note(id, "walk end " + (done ? "arrived" : "failed " + sim.ExitReason.ToString().Replace(", ", "+") + FailedWhy(sim) + RouteWhy(sim, route, exitBefore, routeCallsBefore)) + (entry.StopRequested ? " (stopped)" : "")
                            + " at " + sim.Position.x.ToString("F2", CultureInfo.InvariantCulture) + "," + sim.Position.z.ToString("F2", CultureInfo.InvariantCulture)
                            + (entry.FollowParts == 0 ? "" : "; the follower gave " + entry.FollowForward.ToString("F2", CultureInfo.InvariantCulture) + " m forward, "
                                + entry.FollowBack.ToString("F2", CultureInfo.InvariantCulture) + " m back, " + entry.FollowAcross.ToString("F2", CultureInfo.InvariantCulture)
                                + " m across in " + entry.FollowParts.ToString(CultureInfo.InvariantCulture) + " parts, in its last leg "
                                + entry.FollowLegForward.ToString("F2", CultureInfo.InvariantCulture) + " forward and " + entry.FollowLegBack.ToString("F2", CultureInfo.InvariantCulture) + " back"));
                        long walkedMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond - entry.CopyStartMs;
                        if (!done && !entry.StopRequested && simTicksBefore >= 0L && Simulator.TicksElapsed() - simTicksBefore <= 1L)
                        {
                            NoteFastWalkFail(id, sim, route, routeFailuresBefore, walkedMs);
                            // The arm: the car-exit class goes on rails for the rest of this walk at once, not a stand
                            // until the walk end snap (fast-fail:<exit>). Not the mirror's own walk (no Rx ends it: the
                            // reconciler's retry and placement own it) and not a walk the server already ended.
                            string exit = sim.ExitReason.ToString().Replace(", ", "+");
                            if (!entry.Mirror && !entry.TurnOnly && !entry.ServerEnded && Authority.FastFail(id, exit))
                            {
                                sOnRails[id] = true;
                                sRailsWalks++;
                                sAuthorityFastRails++;
                                Authority.TraceFallback(id, "fast-fail:" + exit);
                                Note(id, "authority fast-fail:" + exit + ": the rest of the walk on rails");
                            }
                        }

                        if (!entry.TurnOnly)
                        {
                            TraceStepOf(id, entry, sim.Position, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond, true);
                        }

                        Reconcile.WalkEnded(id, done, walkedMs, DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond);
                        entry.Current = null;
                        entry.StopHeld = false; // the walk ended by itself before the held stop went on
                        entry.StopHeldForAttachment = false;
                        if (done)
                        {
                            sRoutesDone++;
                        }
                        else
                        {
                            sRoutesFailed++;
                            if (entry.FromPath && !entry.StopRequested)
                            {
                                // Why a walk on the server's path failed: the plan result type and how far from the goal.
                                sRouteFailDetails = sim.FirstName + ":" + route.PlanResult.mType.ToString() + ":" + sim.ExitReason.ToString().Replace(", ", "+") + "@" + (sim.Position - entry.Goal).Length().ToString("F1", CultureInfo.InvariantCulture)
                                    + (sRouteFailDetails.Length > 0 ? " " + sRouteFailDetails : string.Empty);
                                if (sRouteFailDetails.Length > 200)
                                {
                                    sRouteFailDetails = sRouteFailDetails.Substring(0, 200);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        sRoutesExceptions++;
                        // The tail names the machine (actor, state); the stack names the caller (read by probe).
                        string message = (ex.Message ?? "").Replace('|', '/').Replace(';', ',');
                        sRoutesLastError = ex.GetType().Name + ":" + (message.Length > 120 ? message.Substring(message.Length - 120) : message);
                        string stack = ex.StackTrace ?? "";
                        sRoutesLastStack = stack.Length > 1500 ? stack.Substring(0, 1500) : stack;
                        Note(id, "walk exception " + sRoutesLastError);
                    }
                }
            }
            finally
            {
                if (entry.Generation == generation)
                {
                    entry.Running = false;
                    entry.Pending = false;
                    entry.StopRequested = false;
                    entry.StopHeld = false;
                    entry.StopHeldForAttachment = false;
                    entry.Current = null;
                    CloseClimbLines(id, entry, false);
                    ReleaseRouteHold(id, entry);
                }
                else
                {
                    sRoutesLateReturns++; // the watchdog already gave this route up
                }
            }
        }

        // seq|Rte|sim|x|y|z: the server's Sim stopped routing, there.
        // Ru|sim|style|age|gender|species|route: the server's Sim changed walk style mid-walk.
        internal static bool ReplayRouteStyle(string[] f)
        {
            if (f.Length < 7)
            {
                return false;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (simId.IsValid && Attachments.Order.IsFenced(simId.Value))
            {
                return Attachments.HoldFollowing(simId.Value, f);
            }

            if (simId.IsValid && sOnRails.ContainsKey(simId.Value))
            {
                sRailsLines++; // a walk style for a walk on rails: no clips play
                return true;
            }

            ClientRoute entry;
            if (!simId.IsValid || !sClientRoutes.TryGetValue(simId.Value, out entry))
            {
                return false;
            }

            entry.Spec = new RouteAnimationSpec();
            entry.Spec.mStyleNameHash = uint.Parse(f[3], c);
            entry.Spec.mAge = uint.Parse(f[4], c);
            entry.Spec.mGender = uint.Parse(f[5], c);
            entry.Spec.mSpecies = uint.Parse(f[6], c);
            entry.HasSpec = true;
            entry.SpecApplied = false;
            // The server's leg under way changed style: the copy's same leg takes it (ApplyRouteStyle), and so does the
            // request for its next leg.
            if (entry.LegStyles.Count == 0)
            {
                entry.LegStyles.Add(entry.Spec.mStyleNameHash);
            }
            else
            {
                entry.LegStyles[entry.LegStyles.Count - 1] = entry.Spec.mStyleNameHash;
            }

            return true;
        }

        // A walking copy walks in the server's walk style (Rs / Ru). Each leg of a walk (a FollowSubPathRouteAction
        // after a door's portal) picks its style when it starts (FollowRouteAction.PerformRoute:
        // SimWalkStyleRules.GetAdjustedWalkStyleForRoute), and with no walk-style request on the Sim that is the
        // copy's own choice (AutoSelect): a user-directed server Sim walks fast on a long route, while its copy, whose
        // queue head is not user-directed, walked (shower, sleep-bed, 2026-10-17: 1.2-1.8 m/s against 1.7-2.5, arriving
        // 1.7-3.1 s late). So the runner requests the server's first-leg style on the copy before the walk, each later
        // leg's request is armed while the leg before it runs (ArmLegStyle, from the server's Rs for that leg), and a
        // style the server changes mid-walk (Ru) goes onto the leg under way.
        private static long sRouteStylesApplied;
        private static long sRouteLegStyles;
        private static long sRouteStyleRequests;
        private static FieldInfo sRouteActionsField;

        // The leg the copy walks now: its first route action (RoutingComponent.mRouteActions is protected). A leg's
        // action shares the walk's Route object (GetRouteActionForSubPath(mRoute, n, mRoute)), so the leg is the action.
        private static FollowRouteAction FollowedLeg(Sim sim)
        {
            if (sRouteActionsField == null)
            {
                sRouteActionsField = typeof(RoutingComponent).GetField("mRouteActions", BindingFlags.NonPublic | BindingFlags.Instance);
            }

            RoutingComponent routing = sim == null ? null : sim.RoutingComponent;
            List<RouteAction> actions = sRouteActionsField == null || routing == null ? null : sRouteActionsField.GetValue(routing) as List<RouteAction>;
            return actions != null && actions.Count > 0 ? actions[0] as FollowRouteAction : null;
        }

        // The server's walk style for this walk, from its locomotion state hash (false: none, or a state the game's
        // table does not name).
        private static bool ServerStyle(ClientRoute entry, out Sim.WalkStyle style)
        {
            style = Sim.WalkStyle.Walk;
            if (!entry.HasSpec || entry.TurnOnly)
            {
                return false;
            }

            try
            {
                style = SimWalkStyleRules.GetWalkStyleForLocomotionState(entry.Spec.mStyleNameHash);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // A copy walk that failed: what the game holds the Sim by. A Sim with a routing parent (a vehicle) has every
        // DoRoute handed to that parent (RoutingComponent.DoRoute); the car's own get-out clears it, and a client sees
        // the server's get-out only as a position and a detach. Rides rig-172..178 (2026-11-17): Pablo's three stairs
        // walks after the taxi failed within 3 ms on both clients, every ride after a client boot.
        private static FieldInfo sRouteCallsField;
        private static FieldInfo sPreviousActionField;
        private static FieldInfo sRouteFailuresField;
        private static bool sRouteFieldsLooked;

        // A walk that ended within one simulator tick of its start, not stopped by us (client 2's car-exit walks,
        // 2026-11-18: the engine's first route action ended the walk in the same tick). One note, motion-watch visible:
        // the route's sub-paths and the first one's path type (which route action the engine picks for it: a portal, a
        // stroller, a vehicle or a plain follow), whether the engine logged a route failure during the call (a failure
        // explanation was set), the Sim's script-side in-world flag and the ms walked. The native scene membership has
        // no script query; the replayed car detach now re-adds a Sim to the scene (ServerHostMain.ReplayProp U).
        private static long sFastWalkFails;

        private static void NoteFastWalkFail(ulong id, Sim sim, Route route, long failuresBefore, long walkedMs)
        {
            sFastWalkFails++;
            try
            {
                CultureInfo c = CultureInfo.InvariantCulture;
                uint paths = route.GetNumPaths();
                string first = paths == 0u ? "none" : route.GetPathData(0u).PathType.ToString();
                long failuresAfter = RouteFailures();
                Note(id, "walk died in its first route action: " + walkedMs.ToString(c) + " ms, plan " + route.PlanResult.mType.ToString()
                    + ", paths " + paths.ToString(c) + ", first path " + first
                    + ", engine route failures " + (failuresBefore < 0L || failuresAfter < 0L ? "?" : "+" + (failuresAfter - failuresBefore).ToString(c))
                    + ", in world " + (sim.InWorld ? "1" : "0")
                    + ", stroller " + (sim.SimRoutingComponent != null && sim.SimRoutingComponent.UsingStroller ? "1" : "0")
                    + ", reconcile walk " + (Reconcile.Walking(id) ? "1" : "0")
                    + FastFailStairs(sim, route, paths));
            }
            catch (Exception e)
            {
                Note(id, "walk died in its first route action: why " + e.GetType().Name);
            }
        }

        // p7b (2026-11-19): from ride 379 on, client 2's car-exit walk, whose first path is a stairs PortalPath, died in
        // 1-2 ms on every ride and never on client 1. The ride before it (378) climbed with no stairs climb note. A lane
        // lock left by that climb (PortalComponent.mLockedLaneIndices) would refuse every later climb: name the
        // stairs' lane holders here, so the next occurrence says whether it is one.
        private static string FastFailStairs(Sim sim, Route route, uint paths)
        {
            try
            {
                if (paths == 0u)
                {
                    return "";
                }

                PathData data = route.GetPathData(0u);
                Sims3.Gameplay.Core.Stairs stairs = data.ObjectId.IsValid ? data.ObjectId.ObjectFromId<Sims3.Gameplay.Core.Stairs>() : null;
                return stairs == null ? "" : ", stairs " + StairsState(sim, stairs);
            }
            catch (Exception e)
            {
                return ", stairs why " + e.GetType().Name;
            }
        }

        // The engine's RoutingComponent.LogFailure count (a private static): it moves when DoRoute ends a walk with a
        // failure explanation.
        private static long RouteFailures()
        {
            try
            {
                LookRouteFields();
                return sRouteFailuresField == null ? -1L : (long)(ulong)sRouteFailuresField.GetValue(null);
            }
            catch (Exception)
            {
                return -1L;
            }
        }

        // The engine's RoutingComponent.DoRoute call count (a private static): unchanged over a failed walk means the
        // route never reached it.
        private static long RouteCalls()
        {
            try
            {
                LookRouteFields();
                return sRouteCallsField == null ? -1L : (long)(ulong)sRouteCallsField.GetValue(null);
            }
            catch (Exception)
            {
                return -1L;
            }
        }

        private static void LookRouteFields()
        {
            if (sRouteFieldsLooked)
            {
                return;
            }

            sRouteFieldsLooked = true;
            sRouteCallsField = typeof(RoutingComponent).GetField("mnNumDoRouteCalls", BindingFlags.Static | BindingFlags.NonPublic);
            sRouteFailuresField = typeof(RoutingComponent).GetField("mnNumDoRouteFailures", BindingFlags.Static | BindingFlags.NonPublic);
            sPreviousActionField = typeof(RoutingComponent).GetField("mPreviousRouteAction", BindingFlags.Instance | BindingFlags.NonPublic);
        }

        // Why a copy's walk failed, past the Sim's own state: its exit reason before the route, the plan result after
        // it, how many engine DoRoute calls ran during it, and the engine's last route action with its failure
        // explanation (rides 195-199, 2026-11-17: walks after the taxi ended UserCanceled within 3 ms).
        private static string RouteWhy(Sim sim, Route route, string exitBefore, long callsBefore)
        {
            try
            {
                long callsAfter = RouteCalls();
                string why = "; exit before " + exitBefore + ", plan " + route.PlanResult.mType.ToString()
                    + ", engine routes " + (callsBefore < 0L || callsAfter < 0L ? "?" : (callsAfter - callsBefore).ToString(CultureInfo.InvariantCulture));
                RoutingComponent routing = sim.RoutingComponent;
                object action = sPreviousActionField == null || routing == null ? null : sPreviousActionField.GetValue(routing);
                RouteAction routeAction = action as RouteAction;
                return why + ", last action " + (action == null ? "none" : action.GetType().Name
                    + (routeAction == null ? "" : " " + routeAction.FailureExplanations.ToString().Replace(", ", "+")));
            }
            catch (Exception e)
            {
                return "; route why: " + e.GetType().Name;
            }
        }

        private static string FailedWhy(Sim sim)
        {
            try
            {
                RoutingComponent routing = sim.RoutingComponent;
                object parent = routing != null ? routing.RoutingParent : null;
                return "; routing parent " + (parent == null ? "none" : parent.GetType().Name)
                    + ", parent " + (sim.Parent == null ? "none" : sim.Parent.GetType().Name)
                    + ", posture " + (sim.Posture == null ? "none" : sim.Posture.GetType().Name)
                    + ", queue " + (sim.InteractionQueue == null ? "-" : sim.InteractionQueue.Count.ToString(CultureInfo.InvariantCulture));
            }
            catch (Exception e)
            {
                return "; why: " + e.GetType().Name;
            }
        }

        private static string ServerStyleName(ClientRoute entry)
        {
            Sim.WalkStyle style;
            return ServerStyle(entry, out style) ? style.ToString() : "style " + entry.Spec.mStyleNameHash.ToString(CultureInfo.InvariantCulture);
        }

        private static void RequestServerStyle(Sim sim, ClientRoute entry)
        {
            Sim.WalkStyle style;
            // walk.style-request 0 (live tunable): the copy walks in the style its own game picks.
            if (sim == null || entry.RequestedStyle >= 0 || Tunables.Get("walk.style-request", 1.0) < 0.5 || !ServerStyle(entry, out style))
            {
                return;
            }

            try
            {
                if (sim.RequestWalkStyle(style))
                {
                    entry.RequestedStyle = (int)style;
                    sRouteStyleRequests++;
                }
            }
            catch (Exception)
            {
                // The copy keeps the walk style its own game picks.
            }
        }

        private static void UnrequestServerStyle(Sim sim, ClientRoute entry)
        {
            if (entry.RequestedStyle < 0)
            {
                return;
            }

            Sim.WalkStyle style = (Sim.WalkStyle)entry.RequestedStyle;
            entry.RequestedStyle = -1;
            try
            {
                if (sim != null && !sim.HasBeenDestroyed)
                {
                    sim.UnrequestWalkStyle(style);
                }
            }
            catch (Exception)
            {
                // Nothing to undo when the copy is gone; the request is forgotten either way.
            }
        }

        private static void ApplyRouteStyle(ulong id, ClientRoute entry)
        {
            if (!entry.HasSpec || entry.Current == null)
            {
                return;
            }

            FollowRouteAction leg = null;
            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                leg = FollowedLeg(sim);
                Route route = leg != null && leg.RouteToBeFollowed != null ? leg.RouteToBeFollowed : entry.Current;
                object key = leg != null ? (object)leg : route;
                bool newLeg = leg != null && !object.ReferenceEquals(key, entry.StyledLeg);
                if (entry.SpecApplied && !newLeg)
                {
                    return;
                }

                if (!route.IsActive)
                {
                    return;
                }

                bool next = entry.SpecApplied;
                if (newLeg)
                {
                    entry.CopyLeg++;
                    entry.FollowLegForward = 0f;
                    entry.FollowLegBack = 0f;
                }

                entry.SpecApplied = true;
                entry.StyledLeg = key;
                // This leg's style: the server's for the same leg, or the last it sent when the copy is ahead of it.
                int n = Math.Min(Math.Max(entry.CopyLeg, 0), entry.LegStyles.Count - 1);
                if (n >= 0)
                {
                    entry.Spec.mStyleNameHash = entry.LegStyles[n];
                }

                Sim.WalkStyle style;
                bool named = ServerStyle(entry, out style);
                if (named && leg != null && leg.mWalkStyle == style)
                {
                    // the leg started in the server's style (the request armed for it); what its steering runs, for the record
                    Note(id, "walk leg " + entry.CopyLeg.ToString(CultureInfo.InvariantCulture) + " " + leg.GetType().Name + " in " + style.ToString()
                        + " (steering " + (sim.SimRoutingComponent == null ? "-" : sim.SimRoutingComponent.CurrentWalkStyle.ToString()) + ")");
                }
                else
                {
                    route.UpdateRouteAnimationSpec(new ObjectGuid(id), entry.Spec);
                    sRouteStylesApplied++;
                    if (next)
                    {
                        sRouteLegStyles++;
                    }

                    Note(id, "walk style: the server's " + (named ? style.ToString() : entry.Spec.mStyleNameHash.ToString(CultureInfo.InvariantCulture))
                        + " on leg " + entry.CopyLeg.ToString(CultureInfo.InvariantCulture) + " (own " + (leg == null ? "-" : leg.mWalkStyle.ToString() + " " + leg.GetType().Name) + ")");
                }

                ArmLegStyle(id, sim, entry);
            }
            catch (Exception)
            {
                entry.SpecApplied = true;
                entry.StyledLeg = leg;
            }
        }

        // A leg picks its walk style when it starts, from the Sim's request (SimRoutingComponent.UpdateWalkStyle only
        // records it), so the request for the copy's next leg goes in while the leg before it runs: the server's style
        // for that leg, or the last one it sent while the copy is ahead of it. Sleep-bed (2026-10-17): the server walks
        // the hallway in FastWalk and the bedroom after the door in Walk; one request for the whole walk kept the copy
        // in FastWalk after the door (2.0-2.5 m/s against 1.8).
        private static long sRouteLegArms;

        private static void ArmLegStyle(ulong id, Sim sim, ClientRoute entry)
        {
            if (sim == null || entry.RequestedStyle < 0 || entry.LegStyles.Count == 0)
            {
                return; // no request on this walk (walk.style-request 0, or the server's style unknown)
            }

            int n = Math.Min(entry.CopyLeg + 1, entry.LegStyles.Count - 1);
            try
            {
                Sim.WalkStyle style = SimWalkStyleRules.GetWalkStyleForLocomotionState(entry.LegStyles[n]);
                if ((int)style == entry.RequestedStyle)
                {
                    return;
                }

                UnrequestServerStyle(sim, entry);
                if (sim.RequestWalkStyle(style))
                {
                    entry.RequestedStyle = (int)style;
                    sRouteStyleRequests++;
                    sRouteLegArms++;
                    Note(id, "walk style: the server's " + style.ToString() + " armed for leg " + n.ToString(CultureInfo.InvariantCulture));
                }
            }
            catch (Exception)
            {
                // The copy keeps the style it walks in.
            }
        }

        // A puppet walks the path the server already solved: it does not stop to wait for other Sims (the engine's
        // stand-and-wait), and its own footprint blocks no one. Its copy waited by chairs and in doorways while the
        // server's Sim had long arrived (2026-10-14). It steers round other Sims as the server's Sim does (below).
        private static long sPuppetRoutesConfigured;
        private static long sPuppetRouteIgnores;

        // The avoidance range stays the game's (scale 1), as on the server's Sim. At exactly 0 the native steering moved the
        // copy on every second tick only (0 cm, then 14 cm; the server's Sim 9 cm every tick) at 0.8 of the server's
        // speed: the micro stutter on walks (2026-10-17, .omo/run/act/TickBurstProbe.cs; motion 163547). At 0.01 it moved
        // every tick, but walked the bedroom at 4.8 cm a frame against the server's 6.1 (motion 165355); at 1 the copy
        // matched the server on every leg and sleep-bed passed (motion 165609).
        // Live tunables: walk.puppet-route 0 turns all three settings and the route options off. Applied on every walk,
        // so a change reaches the next one.
        private static bool PuppetRouteOn { get { return Tunables.Get("walk.puppet-route", 1.0) > 0.5; } }
        private static float PuppetAvoidanceScale { get { return Tunables.Get("walk.puppet-avoid-scale", 1f); } }
        private static bool PuppetObstructionsOff { get { return Tunables.Get("walk.puppet-obstruct-off", 1.0) > 0.5; } }
        private static bool PuppetFootprintOff { get { return Tunables.Get("walk.puppet-footprint-off", 1.0) > 0.5; } }
        // The client's game does not push a copy out of another Sim's way: the push ends the copy's leg, walks it
        // 0.6-2.5 m aside and stands it for a moment (SimRoutingComponent.MidRouteBePushed), while the server's Sim
        // walked on. Pablo's copy was pushed on the walk to the taxi on both clients and walked the next 2 s at half
        // the server's speed (two-lots-travel-stability 2026-11-15, motion 052137 and 052137-c2). DisallowBeingPushed
        // is the engine's own switch (its elevators and boats set it); both of its push paths ask it through
        // CanBePushed. A push the server's Sim took reaches the copy as that Sim's own walk.
        // Live tunable walk.puppet-push-off (1: a copy is not pushed); off with walk.puppet-route 0.
        private static bool PuppetPushOff { get { return Tunables.Get("walk.puppet-push-off", 1.0) > 0.5; } }

        // The engine's per-Sim obstacle switch (SimRoutingComponent.ShouldIgnoreAllObstacles, its elevators, the ocean
        // and the hover train set it). Both obstacle paths ask it: the leg's steering never queues
        // ObstacleEncounteredRouteInterruptAction, and a queued one's StandAndWait cycle exits. The per-leg
        // AvoidanceEnabled hook (KeepCopyFromWaitingAtItsGoal) runs a batch late on a new leg: rig-348 (2026-11-18,
        // motion 221945-c2) stood client 2's copy 6 s in StandAndWait on the first leg after the stairs while the server's
        // Sim walked on. Per Sim, so it covers every leg; the engine's reset clears it and the next route sets it again.
        // Live tunable walk.puppet-ignore-obstacles (1: on); off with walk.puppet-route 0. Off clears only what it set.
        private static bool PuppetIgnoreObstacles { get { return Tunables.Get("walk.puppet-ignore-obstacles", 1.0) > 0.5; } }
        private static readonly Dictionary<ulong, bool> sIgnoringObstacles = new Dictionary<ulong, bool>();
        private static long sObstacleInterrupts;

        // Every route the copy plans, with the puppet's route options set before it is planned: they are planner inputs
        // (who blocks the path, the penalty for Sims at the destination), so set after the plan, as they were for walks on
        // the server's path and the copy's own plans until 2026-10-20, they changed nothing. In social-chat the walks to
        // a social jig's slots reached the client (Rs) but never started: neither copy walked, and each snapped 0.3-1.9 m
        // when the server's walk ended (2026-10-20 runs). With the options set first, the copies walk on the server's path
        // and social-chat passed 8 of 8 (arms 20261021-003353). RunClientRoutes notes a plan that still fails.
        private static Route NewCopyRoute(Sim sim)
        {
            Route route = sim.CreateRoute();
            route.ExecutionFromNonSimTaskIsSafe = true;
            if (PresentationApi.PresenterOn())
            {
                ConfigurePuppetRoute(sim, route);
            }

            return route;
        }

        private static void ConfigurePuppetRoute(Sim sim, Route route)
        {
            // A vehicle follower can restore its own travel options in the engine's pre-plan callback. It is not a
            // walking copy route; its recorded object transform and slot records own that movement instead.
            if (route.Follower == null || !object.ReferenceEquals(route.Follower.Target, sim))
            {
                throw new InvalidOperationException("presentation route follower is not the mapped Sim");
            }

            // CreateRoute inherits the Sim's gameplay travel options. A copy only plans the walking segment it
            // presents; transport is created, attached and moved by the server's boundary records. Leaving car
            // planning enabled let a copy create its own taxi before the recorded taxi arrived.
            // These authority restrictions also apply when the optional puppet avoidance settings are off.
            // Keep them outside the catch: a failed restriction must abort this route, not execute a gameplay plan.
            route.SetOption(Route.RouteOption.EnablePlanningAsCar, false);
            route.SetOption(Route.RouteOption.DisablePlanningAsPedestrian, false);
            route.SetOption(Route.RouteOption.BeginAsCar, false);
            route.SetOption(Route.RouteOption.EndAsCar, false);
            route.SetOption(Route.RouteOption.EnableSubwayPlanning, false);
            route.SetOption(Route.RouteOption.PlanUsingStroller, false);
            route.SetOption(Route.RouteOption.ReplanUsingStroller, false);
            route.SetOption(Route.RouteOption.BeginAsStroller, false);
            route.SetOption(Route.RouteOption.EndAsStroller, false);
            route.SetOption(Route.RouteOption.EnableUFOPlanning, false);
            route.SetOption2(Route.RouteOption2.EnablePlanningAsBoat, false);
            route.SetOption2(Route.RouteOption2.DisablePlanningOnLand, false);
            route.SetOption2(Route.RouteOption2.BeginAsBoat, false);
            route.SetOption2(Route.RouteOption2.EndAsBoat, false);
            route.SetOption2(Route.RouteOption2.EnableHoverTrainPlanning, false);
            try
            {
                ObjectGuid id = sim.ObjectId;
                bool on = PuppetRouteOn;
                Route.SetShouldHandleObstructionsEncountered(id, !(on && PuppetObstructionsOff));
                Route.SetAvoidanceFieldRangeScale(id, on ? PuppetAvoidanceScale : 1f);
                if (sim.SimRoutingComponent != null)
                {
                    sim.SimRoutingComponent.DisallowBeingPushed = on && PuppetPushOff;
                    ulong simId = sim.ObjectId.Value;
                    if (on && PuppetIgnoreObstacles)
                    {
                        sim.SimRoutingComponent.ShouldIgnoreAllObstacles = true;
                        sIgnoringObstacles[simId] = true;
                    }
                    else if (sIgnoringObstacles.Remove(simId))
                    {
                        sim.SimRoutingComponent.ShouldIgnoreAllObstacles = false;
                    }
                    if (on && PuppetFootprintOff)
                    {
                        sim.SimRoutingComponent.DisableDynamicFootprint();
                    }
                    else
                    {
                        sim.SimRoutingComponent.EnableDynamicFootprint();
                    }
                }

                if (!on)
                {
                    return;
                }

                // The other Sims on the lot are copies the stream places; the server's Sim already went round the real
                // ones, so the copy's route ignores them (walk.puppet-ignore-sims 0 turns it off). Not shown to matter
                // yet: social-chat passed with and without it, phone-seated failed once each way (2026-10-17); whether
                // the native steering's avoidance honours the list, or only the planner, is open.
                if (Tunables.Get("walk.puppet-ignore-sims", 1.0) > 0.5 && sim.LotCurrent != null)
                {
                    foreach (Sim other in Sims3.Gameplay.Queries.GetObjects<Sim>())
                    {
                        if (other != sim && other.LotCurrent == sim.LotCurrent)
                        {
                            route.AddObjectToIgnoreForRoute(other.ObjectId);
                            sPuppetRouteIgnores++;
                        }
                    }
                }

                route.SetOption(Route.RouteOption.BlockedByDynamicFootprints, false);
                route.SetOption(Route.RouteOption.BlockedByPeople, false);
                route.SetOption(Route.RouteOption.PushSimsAtDestination, false);
                route.SetOption(Route.RouteOption.AddPenaltyForSimsAtDestination, false);
                route.SetOption(Route.RouteOption.MakeDynamicObjectAdjustments, false);
                sPuppetRoutesConfigured++;
            }
            catch (Exception)
            {
                // The copy routes with the game's own options.
            }
        }

        // seq|Rte|sim|x|y|z|... and seq|Rx|sim|x|y|z|...|by|stopMode|accepted|stopMs. What the line did (piece 3, lane C;
        // WalkAnswers.RouteEnd): Applied when the copy's walk had ended and it now stands at the server's end (or the walk
        // was on rails); Deferred client-walk while the copy still walks (its end or the overrun stop places it),
        // stop-snap while a stopped walk's snap waits, attachment when fenced or an attachment owns the root; Rejected
        // no-walk for a copy with no walk of its own. Walk lines are obligations, so they move no watermark.
        internal static ApplyAnswer ApplyRouteEnd(string[] f)
        {
            return WalkAnswers.RouteEnd(RouteEndLinePath(f));
        }

        private static RouteEndPath RouteEndLinePath(string[] f)
        {
            if (f.Length < 3)
            {
                return RouteEndPath.Malformed;
            }

            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], CultureInfo.InvariantCulture));
            if (simId.IsValid && Vehicles.HoldsPosition(simId.Value))
            {
                string[] pending;
                if (sVehiclePendingRoutes.TryGetValue(simId.Value, out pending)
                    && RouteStreamIdentity.EndMatches(pending, f))
                {
                    sVehiclePendingRoutes.Remove(simId.Value); // This leg finished before the handoff back.
                }
                return RouteEndPath.VehicleHeld;
            }
            if (simId.IsValid && Attachments.Order.IsFenced(simId.Value))
            {
                return Attachments.HoldFollowing(simId.Value, f) ? RouteEndPath.Fenced : RouteEndPath.FenceRefused;
            }

            ClientRoute entry;
            // Piece 6: the authority hears every walk end (Rx field 6 is the walk's handle); a walk it had on rails ends
            // at the server's walk end, placed there (its last Pz put the copy near).
            ulong endHandle;
            if (simId.IsValid && f.Length > 6 && ulong.TryParse(f[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out endHandle))
            {
                CultureInfo ec = CultureInfo.InvariantCulture;
                Vector3 end = f.Length > 5 ? new Vector3(float.Parse(f[3], ec), float.Parse(f[4], ec), float.Parse(f[5], ec)) : Vector3.Zero;
                Sim ender = simId.ObjectFromId<Sim>();
                float endOff = ender != null && f.Length > 5 ? (ender.Position - end).Length() : 0f;
                if (Authority.Ended(simId.Value, endHandle, endOff))
                {
                    sOnRails.Remove(simId.Value);
                    sRailsEnds++;
                    if (sClientRoutes.TryGetValue(simId.Value, out entry))
                    {
                        entry.ServerEnded = true;
                        entry.ServerEnd = end;
                        entry.ServerEndedUtc = DateTime.UtcNow;
                    }

                    if (f.Length > 5)
                    {
                        PlaceRailsEnd(simId.Value, end);
                    }

                    Note(simId.Value, "authority rails walk ended at " + end.x.ToString("F2", ec) + "," + end.z.ToString("F2", ec)
                        + " (" + endOff.ToString("F2", ec) + " m from the copy)");
                    return RouteEndPath.RailsEnded;
                }
            }

            if (simId.IsValid && sOnRails.ContainsKey(simId.Value))
            {
                // A walk on rails ends where the server's ended: its last position line already put the copy there, and
                // the mirror settles what is left once both are at rest.
                sOnRails.Remove(simId.Value);
                sRailsEnds++;
                return RouteEndPath.RailsEnded;
            }

            if (!simId.IsValid)
            {
                return RouteEndPath.Unbound;
            }

            if (!sClientRoutes.TryGetValue(simId.Value, out entry))
            {
                return RouteEndPath.NoWalk;
            }
            if (f.Length > 6 && entry.SourceRoutes.Count > 0 && !entry.SourceRoutes.ContainsKey(f[6]))
            {
                return RouteEndPath.VehicleHeld; // An older route's end cannot end a new post-vehicle leg.
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            entry.ServerEnd = f.Length > 5 ? new Vector3(float.Parse(f[3], c), float.Parse(f[4], c), float.Parse(f[5], c)) : entry.Goal;
            entry.HasServerEndForward = false;
            if (f[1] == "Rx" && f.Length > 9)
            {
                float fx;
                float fz;
                if (float.TryParse(f[8], NumberStyles.Float, c, out fx)
                    && float.TryParse(f[9], NumberStyles.Float, c, out fz)
                    && !float.IsNaN(fx) && !float.IsInfinity(fx)
                    && !float.IsNaN(fz) && !float.IsInfinity(fz)
                    && fx * fx + fz * fz > 0.01f)
                {
                    entry.ServerEndForward = new Vector3(fx, 0f, fz);
                    entry.HasServerEndForward = true;
                }
            }
            entry.ServerEnded = true;
            entry.ServerEndedUtc = DateTime.UtcNow;
            // A copy still walking walk.recovery-server-end-ms after this is asked to stop (piece 2, RecoverCopies).
            Recovery.ServerWalkEnded(simId.Value);
            long serverEndMs;
            entry.ServerEndMs = f.Length > 7 && long.TryParse(f[7], NumberStyles.Integer, c, out serverEndMs) ? serverEndMs : 0L;
            // What ended the server's walk (Rx's by: stop, inactive, arrived) and how long the line took to get here (one
            // wall clock on a dev host): a late "arrived" is the server's end check, a late arrival is the stream
            // (two-chairs 2026-10-21: the end reached both clients 2.7 s after the server's Sim sat, the sit-down cut short).
            string by = f.Length > 10 ? f[10] : "-";
            entry.ServerEndBy = by;
            // The server's Stop call on this walk, if any (Rx's stopMode|accepted|stopMs): the mode, whether the route took
            // it, and how long before the end it came. A stopped Sim walks on to rest, and the end line is sent there.
            string stop = "";
            int stopMode;
            long stopMs;
            if (f.Length > 13 && int.TryParse(f[11], NumberStyles.Integer, c, out stopMode) && stopMode >= 0
                && long.TryParse(f[13], NumberStyles.Integer, c, out stopMs) && stopMs > 0L)
            {
                stop = ", stop " + ((StopMode)stopMode).ToString().Replace("kStop_", "") + (f[12] == "1" ? "" : " refused")
                    + (entry.ServerEndMs > 0L ? " " + (entry.ServerEndMs - stopMs).ToString(c) + " ms before" : "");
            }

            long late = entry.ServerEndMs > 0L ? DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond - entry.ServerEndMs : -1L;
            Note(simId.Value, "server walk ended at " + entry.ServerEnd.x.ToString("F2", c) + "," + entry.ServerEnd.z.ToString("F2", c)
                + " (by " + by + stop + ", " + (late >= 0L ? late.ToString(c) + " ms ago" : "sent ? ms ago") + ")"
                + (entry.Running ? " (client still walking)" : ""));
            if (!entry.Running)
            {
                return ReleaseRouteHold(simId.Value, entry, false); // this client's route already ended: snap now
            }

            // A walking copy finishes the walk; ExpireClientRoutes stops one that takes longer than the server's own walk
            // did (WalkOverrun). Stopping the copy when the server's walk was stopped (38b0fde) was wrong: the end line
            // then came at the Stop call, while the server's Sim walked on to rest (two-hud 2026-10-21: 0.22 m twice,
            // 0.53 m to the goal), so the copy was pulled back to where that Sim never stayed.
            return RouteEndPath.StillWalking;
        }

        // How long a copy may walk past the server's own walk time before it stops, snaps to where the server's Sim
        // stopped and plays what it held: a quarter of that walk, at least WalkOverrunMin. A copy walks the server's path
        // in the server's walk style, so it takes about as long; one that doesn't is off the path (cold-test-055: a goal
        // this client planned differently) and the server's Sim is already on to its next action.
        // STOPGAP(boundary-recording): walk-overrun cuts a copy's late walk short and snaps it (the open 2.7-2.9 m snaps); the copy should keep the server's pace.
        private static TimeSpan WalkOverrunMin { get { return Tunables.Seconds("walk.overrun.min", 0.75); } }
        private static double WalkOverrunShare { get { return Tunables.Get("walk.overrun.share", 0.25); } }
        private static long sRoutesOverrun;

        private static bool WalkOverrun(ClientRoute entry, DateTime now)
        {
            if (!entry.ServerEnded)
            {
                return false;
            }

            if (entry.ServerStartMs <= 0L || entry.ServerEndMs <= entry.ServerStartMs)
            {
                return now - entry.ServerEndedUtc > WalkOverrunMin; // an older server: no walk times
            }

            TimeSpan walk = TimeSpan.FromMilliseconds(entry.ServerEndMs - entry.ServerStartMs);
            TimeSpan allowed = walk + TimeSpan.FromMilliseconds(Math.Max(WalkOverrunMin.TotalMilliseconds, walk.TotalMilliseconds * WalkOverrunShare));
            return now - entry.StartedUtc > allowed + TimeSpan.FromMilliseconds(entry.LeadMs); // the lead is not the walk's
        }

        // A copy follows a walk the server's Sim already made. Its own steering asking whether its destination is
        // obstructed made it stand and wait (StandAndWaitController from DestinationObstructedRouteInterruptAction) by
        // the taxi the server's Sim walked straight up to: the copy arrived 2.4 s after the server's walk had ended
        // (two-lots-travel-stability 2026-11-15, motion 050926, both clients). The engine asks per leg, through the
        // leg's steering, and turns the question off itself for its portal legs (PortalRouteThroughAction,
        // PortalAnimateThroughAction); a leg's steering is new with the leg, so this runs every replay batch.
        // Live tunable walk.puppet-dest-wait-off (1: the copy does not ask); off with walk.puppet-route 0.
        private static bool PuppetDestinationWaitOff { get { return PuppetRouteOn && Tunables.Get("walk.puppet-dest-wait-off", 1.0) > 0.5; } }

        // The same leg's steering also reacts to an obstacle met on the way: it put
        // ObstacleEncounteredRouteInterruptAction on the copy's route, and the copy walked at 0.38 times the server's
        // speed for 2 s after the taxi ride (two-lots-travel-stability 2026-11-15, motion 074237, playout hold 120 ms),
        // on a path the server's Sim had walked without stopping. That branch (SimSteeringAdaptor.AvoidanceEnabled)
        // also pushes other Sims out of the copy's way. The server's walk already went around what was there.
        // Live tunable walk.puppet-avoid-off (1: the copy does not avoid); off with walk.puppet-route 0.
        private static bool PuppetAvoidanceOff { get { return PuppetRouteOn && Tunables.Get("walk.puppet-avoid-off", 1.0) > 0.5; } }

        private static void KeepCopyFromWaitingAtItsGoal(ulong id)
        {
            bool goal = PuppetDestinationWaitOff;
            bool avoid = PuppetAvoidanceOff;
            if (!goal && !avoid)
            {
                return;
            }

            try
            {
                FollowRouteAction leg = FollowedLeg(new ObjectGuid(id).ObjectFromId<Sim>());
                SimSteeringAdaptor steering = leg == null ? null : leg.SteeringAdaptor as SimSteeringAdaptor;
                if (steering == null)
                {
                    return;
                }

                if (goal && steering.DestinationObstructedEnabled)
                {
                    steering.DestinationObstructedEnabled = false;
                }

                if (avoid && steering.AvoidanceEnabled)
                {
                    steering.AvoidanceEnabled = false;
                }
            }
            catch (Exception)
            {
                // The copy keeps the engine's own check for this leg.
            }
        }

        // An obstacle reaction still on a copy's route (walk.puppet-ignore-obstacles off, or a path the switch misses):
        // one note per interrupt action, naming what the engine saw in the way (the interrupted route's
        // FindObstaclesForSim: id, type, distance, at most 6) and whether the switch was set. Read only.
        private static readonly Dictionary<ulong, object> sObstacleNoted = new Dictionary<ulong, object>();
        private static FieldInfo sInterruptedPathField;
        private static Type sInterruptedPathType;

        private static void NoteObstacleInterrupt(ulong id)
        {
            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                RoutingComponent routing = sim == null ? null : sim.RoutingComponent;
                if (sRouteActionsField == null)
                {
                    sRouteActionsField = typeof(RoutingComponent).GetField("mRouteActions", BindingFlags.NonPublic | BindingFlags.Instance);
                }

                List<RouteAction> actions = sRouteActionsField == null || routing == null ? null : sRouteActionsField.GetValue(routing) as List<RouteAction>;
                RouteAction first = actions != null && actions.Count > 0 ? actions[0] : null;
                if (first == null || first.GetType().Name != "ObstacleEncounteredRouteInterruptAction")
                {
                    return;
                }

                object noted;
                if (sObstacleNoted.TryGetValue(id, out noted) && object.ReferenceEquals(noted, first))
                {
                    return;
                }

                sObstacleNoted[id] = first;
                sObstacleInterrupts++;
                Authority.Reaction(id); // the copy's own obstacle reaction (own-reaction): counted, not prevented
                CultureInfo c = CultureInfo.InvariantCulture;
                if (sInterruptedPathType != first.GetType())
                {
                    sInterruptedPathType = first.GetType();
                    sInterruptedPathField = sInterruptedPathType.GetField("mInterruptedPath", BindingFlags.NonPublic | BindingFlags.Instance);
                }

                Route path = sInterruptedPathField == null ? null : sInterruptedPathField.GetValue(first) as Route;
                ObjectGuid[] obstacles = path == null ? null : path.FindObstaclesForSim(sim.Proxy);
                string list = obstacles == null ? "?" : obstacles.Length == 0 ? "none" : "";
                for (int i = 0; obstacles != null && i < obstacles.Length && i < 6; i++)
                {
                    GameObject obj = obstacles[i].ObjectFromId<GameObject>();
                    list += (i > 0 ? " " : "") + obstacles[i].Value.ToString(c) + ":" + (obj == null ? "gone" : obj.GetType().Name
                        + "@" + (obj.Position - sim.Position).Length().ToString("F2", c) + "m");
                }

                SimRoutingComponent simRouting = sim.SimRoutingComponent;
                Note(id, "obstacle interrupt on the copy's route: obstacles " + list
                    + (obstacles != null && obstacles.Length > 6 ? " +" + (obstacles.Length - 6).ToString(c) : "")
                    + ", ignore-all " + (simRouting != null && simRouting.ShouldIgnoreAllObstacles ? "1" : "0"));
            }
            catch (Exception e)
            {
                Note(id, "obstacle interrupt on the copy's route: why " + e.GetType().Name);
            }
        }

        // Every replay batch: stop client routes that outlived the server's (or the hold cap).
        internal static void ExpireClientRoutes()
        {
            if (sClientRoutes.Count == 0)
            {
                return;
            }

            ulong lateSim;
            long lateMs;
            while (ClimbLines.TakeLateDrop(out lateSim, out lateMs))
            {
                Note(lateSim, "stairs climb ended " + lateMs.ToString(CultureInfo.InvariantCulture) + " ms ago: the server's end-of-stairs pose arrived after it and was dropped");
            }

            DateTime now = DateTime.UtcNow;
            foreach (KeyValuePair<ulong, ClientRoute> pair in sClientRoutes)
            {
                ClientRoute entry = pair.Value;
                if (entry.SnapDueMs != 0L && now.Ticks / TimeSpan.TicksPerMillisecond >= entry.SnapDueMs)
                {
                    if (entry.Running || entry.Pending)
                    {
                        entry.SnapDueMs = 0L; // a walk began: its start dealt with the snap
                    }
                    else
                    {
                        ReleaseRouteHold(pair.Key, entry, true);
                    }
                }

                if (entry.Running)
                {
                    WatchStairs(pair.Key, entry, now);
                    if (entry.StopHeld)
                    {
                        SendHeldStop(pair.Key, entry, now);
                    }
                }

                if (entry.Running)
                {
                    NoteObstacleInterrupt(pair.Key);
                }

                if (entry.Running && !entry.StopRequested)
                {
                    KeepCopyFromWaitingAtItsGoal(pair.Key);
                    ApplyRouteStyle(pair.Key, entry);
                }

                if (entry.Running && entry.StopRequested && entry.Current != null
                    && now - entry.StopRequestedUtc > (entry.ServerEnded ? ClientRouteServerEndedWedgeGrace : ClientRouteWedgeGrace))
                {
                    GiveUpClientRoute(pair.Key, entry);
                    continue;
                }

                if (!entry.Running || entry.Current == null || entry.StopRequested || entry.StopHeld)
                {
                    continue;
                }

                if (entry.HaltPending)
                {
                    ApplyHalt(pair.Key, entry);
                    if (entry.StopRequested)
                    {
                        continue;
                    }
                }

                if (WalkOverrun(entry, now))
                {
                    Note(pair.Key, "walk stop: longer than the server's walk (overrun)");
                    StopClientRoute(pair.Key, entry, "the overrun stop");
                    sRoutesOverrun++;
                    continue;
                }

                // Safety net for a lost end line: no walk in a lot takes this long.
                if (now - entry.StartedUtc > ClientRouteMaxHold)
                {
                    Note(pair.Key, "walk stop: older than the hold cap");
                    StopClientRoute(pair.Key, entry, "the hold cap's stop");
                }
            }
        }

        // Rh|sim|x|y|z|route|stopMs|mode|moved: the game stopped the server's walk (a Route.Stop it took). A stopped Sim
        // walks on before it rests, and how far depends on where in its walk the stop came: two-hud 2026-10-21, a Soft
        // stop before the first step played the start clip and stopped 0.22 m on (three runs), one after it walked on to
        // the goal (three runs), so a copy that only learnt of the stop at rest had either walked past or been pulled back.
        // The copy gets the same stop at the same point of its own walk (ApplyHalt). With the server's offset into the walk
        // (Rh's sinceMs / sinceTicks, WalkHaltTiming; the user, 2026-10-21) that point is the same time into the copy's
        // own walk; a copy that is behind holds the stop until then (WatchHalt, checked every frame), one that is past it
        // stops at once and is counted late. Without an offset (an older server, or a later leg: the copy walks every leg
        // as one plan, so it has no leg start to count from) the distance rule stays: at once when the server's Sim had
        // not stepped yet, else once the copy has walked as far. The end line (Rx, at rest) places what is left.
        internal static bool ReplayRouteHalt(string[] f)
        {
            if (f.Length < 10)
            {
                return false;
            }

            CultureInfo c = CultureInfo.InvariantCulture;
            ObjectGuid simId = PresentationApi.ReplayObject(ulong.Parse(f[2], c));
            if (simId.IsValid && Attachments.Order.IsFenced(simId.Value))
            {
                return Attachments.HoldFollowing(simId.Value, f);
            }

            if (simId.IsValid && sOnRails.ContainsKey(simId.Value))
            {
                sRailsLines++; // a stop of a walk on rails: the position lines stop with the server's Sim
                return true;
            }

            ClientRoute entry;
            int mode;
            float moved;
            if (!simId.IsValid || !sClientRoutes.TryGetValue(simId.Value, out entry) || !entry.Running
                || !int.TryParse(f[8], NumberStyles.Integer, c, out mode) || !float.TryParse(f[9], NumberStyles.Float, c, out moved))
            {
                return false;
            }

            entry.HaltPending = true;
            entry.HaltMode = (StopMode)mode;
            entry.HaltMoved = moved;
            entry.HaltOffset = entry.Legs == 0 ? WalkHaltTiming.Offset(f, HaltClockTicks) : -1L;
            string timing = "";
            if (entry.HaltOffset >= 0L)
            {
                long late = WalkHaltTiming.Late(CopyElapsed(entry), entry.HaltOffset);
                if (sRoutesHaltsTimed == 0 || late < sHaltLateMin)
                {
                    sHaltLateMin = late;
                }

                if (sRoutesHaltsTimed == 0 || late > sHaltLateMax)
                {
                    sHaltLateMax = late;
                }

                sRoutesHaltsTimed++;
                timing = ", " + entry.HaltOffset.ToString(c) + (HaltClockTicks ? " ticks" : " ms") + " into its walk, the copy "
                    + (late > 0L ? late.ToString(c) + " past it" : (-late).ToString(c) + " behind");
            }

            Note(simId.Value, "server walk stopped " + entry.HaltMode.ToString().Replace("kStop_", "") + " after "
                + moved.ToString("F2", c) + " m" + (moved < HaltBeforeStep ? " (before its first step)" : "") + timing
                + (f.Length > 11 ? ", GetDistanceRemaining " + f[10] + " m, after the stop " + f[11] + " m" : ""));
            ApplyHalt(simId.Value, entry);
            if (entry.HaltPending && entry.HaltOffset >= 0L && entry.CopyStartMs > 0L)
            {
                sRoutesHaltsHeld++;
                WatchHalt(simId.Value, entry); // before DoRoute, the runner starts the watch
            }

            sRoutesHaltsReceived++;
            return true;
        }

        // Under this the server's Sim had not stepped yet when its walk was stopped (a walk tick moves 1.7-6 cm).
        private const float HaltBeforeStep = 0.01f; // WalkHaltTiming.BeforeStep
        private static long sRoutesHaltsReceived;
        private static long sRoutesHalts;
        // The offset rule (WalkHaltTiming): stops that came with one, held until the copy's walk reached it, applied on the
        // other side of the first step from the server's (phaseSplits), and how late Rh came against the copy's walk
        // (min/max, in the halt clock's unit; above 0 the copy was past the server's point).
        private static long sRoutesHaltsTimed;
        private static long sRoutesHaltsHeld;
        private static long sRoutesPhaseSplits;
        private static long sHaltLateMin;
        private static long sHaltLateMax;
        private static long sRoutesLeadWaits;
        // 0 = off. The lead every server walk's start waits on this client, so a stop comes while the copy is still behind.
        private static long StartLeadMs { get { return (long)Tunables.Get("walk.start-lead-ms", 0f); } }
        // 0 = ms (the machine clock), 1 = SimClock ticks: which of Rh's offsets the copy keeps.
        private static bool HaltClockTicks { get { return Tunables.Get("walk.halt-clock", 0f) > 0f; } }
        // A held stop's watch gives up after this many frames (about 20 s): the walk's own end or the watchdog take over.
        private const int HaltWatchFrames = 600;

        // How far the copy is into its own walk in the halt clock's unit, or -1 before its DoRoute.
        private static long CopyElapsed(ClientRoute entry)
        {
            if (entry.CopyStartMs <= 0L)
            {
                return -1L;
            }

            return HaltClockTicks ? SimClock.CurrentTicks - entry.CopyStartTicks
                : DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond - entry.CopyStartMs;
        }

        private sealed class HaltWatch
        {
            private readonly ulong mSim;
            private readonly int mGeneration;

            public HaltWatch(ulong sim, int generation)
            {
                mSim = sim;
                mGeneration = generation;
            }

            // Every frame until the copy reaches the server's point: the replay batches (ExpireClientRoutes) come about
            // every 50 ms, and a Soft stop's two outcomes are tens of ms apart (two-hud: 530 ms into the walk on the server
            // and 564 ms on one copy rested, 600 ms on the other copy walked on to the goal).
            public void Run()
            {
                for (int frame = 0; frame < HaltWatchFrames; frame++)
                {
                    ClientRoute entry;
                    if (!sClientRoutes.TryGetValue(mSim, out entry) || entry.Generation != mGeneration || !entry.HaltPending
                        || !entry.Running || entry.StopRequested)
                    {
                        return;
                    }

                    ApplyHalt(mSim, entry);
                    if (!entry.HaltPending)
                    {
                        return;
                    }

                    Simulator.Sleep(0);
                }
            }
        }

        private static void WatchHalt(ulong id, ClientRoute entry)
        {
            Simulator.AddObject(new OneShotFunctionTask(new Function(new HaltWatch(id, entry.Generation).Run)));
        }

        private static void ApplyHalt(ulong id, ClientRoute entry)
        {
            if (!entry.HaltPending || !entry.Running || entry.StopRequested || entry.StopHeld || entry.Current == null)
            {
                return;
            }

            // walk.track: the tracker places the copy walk.track-delay-ms behind the server's Sim, so the server's halt
            // point comes that much later on the copy; the tracker stops the route where the server's trajectory ends
            // (TrackDrain). A halt applied now would end the copy's route short of that point (a snap or a slide).
            if (TrackActive(entry))
            {
                if (!entry.TrackHaltLeft)
                {
                    entry.TrackHaltLeft = true;
                    TrackEpoch();
                    sTrackHaltsLeft++;
                }

                return;
            }

            Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
            if (sim == null)
            {
                return;
            }

            float moved = (sim.Position - entry.StartPosition).Length();
            if (entry.HaltOffset >= 0L)
            {
                if (!WalkHaltTiming.Due(CopyElapsed(entry), entry.HaltOffset))
                {
                    return; // the copy is not yet as far into its walk as the server's Sim was at the call
                }
            }
            else if (entry.HaltMoved >= HaltBeforeStep && moved < entry.HaltMoved)
            {
                return; // the server's Sim had walked this far: so does the copy first
            }

            if (WalkHaltTiming.PhaseSplit(entry.HaltMoved, moved))
            {
                sRoutesPhaseSplits++; // the server's Sim stopped before its first step, the copy after its own
            }

            entry.HaltPending = false;
            Route route = entry.Current;
            float before = -1f;
            float after = -1f;
            try
            {
                before = route.GetDistanceRemaining();
            }
            catch (Exception)
            {
                // An unreadable distance stays -1 in the walk-stop note below.
            }

            StopClientRoute(id, entry, entry.HaltMode, "the server's stop");
            if (entry.StopHeld)
            {
                return; // SendHeldStop notes it when it goes on
            }

            try
            {
                after = route.GetDistanceRemaining();
            }
            catch (Exception)
            {
                // An unreadable distance stays -1 in the walk-stop note below.
            }

            Note(id, "walk stop: the server's walk was stopped (" + entry.HaltMode.ToString().Replace("kStop_", "") + ", the copy "
                + moved.ToString("F2", CultureInfo.InvariantCulture) + " m on, GetDistanceRemaining " + before.ToString("F3", CultureInfo.InvariantCulture)
                + " m, after the stop " + after.ToString("F3", CultureInfo.InvariantCulture) + " m)");
            sRoutesHalts++;
        }

        private static void StopClientRoute(ulong id, ClientRoute entry, string why)
        {
            StopClientRoute(id, entry, StopMode.kStop_Hard, why);
        }

        // on stairs the game's route action sleeps in Stairs.StairsPortalComponent.OnPortalStart until the
        // native traversal reports back (OnStairsCompleted), with its own interrupts masked. A copy that is left in that
        // wait never returns from DoRoute, and everything waiting for the walk's end waits for good (a held slot line
        // with its fence, the copy's next walk). Miraj's copy was found so with a car attach held behind it (boot
        // claude-series-l). So every stop of a copy's walk comes through here, and one that finds the copy in the stair
        // wait is held until the climb ends by itself (1.4 s in the staged check), then sent: the game does not take
        // a stop in that wait either. Nothing is woken and no completion is reported for the game.
        // What this does not do: it is not the wedge's cause. Staged on boot claude-stairstop1, a hard stop 0.3 s into
        // the climb was ignored and the walk returned at its goal; and Kaylynn's copy stalled in a climb with no stop
        // asked for. Off by default (user, 2026-11-15): walk.stair-stop-hold 1 turns the hold on; at 0 the stop goes at once.
        private static long sStairStopsHeld;
        private static long sStairLinesReleased; // animation lines held for a climb's end and applied then (ClimbLines)
        private static long sStairStopsSent;
        private static long sStairStopsTimedOut;
        private static long sStairStopErrors;

        private static Sims3.Gameplay.Core.Stairs StairsInWait(Sim sim, ClientRoute entry)
        {
            PortalAction leg = FollowedLeg(sim) as PortalAction;
            Sims3.Gameplay.Core.Stairs stairs = leg == null ? null : leg.PortalObject as Sims3.Gameplay.Core.Stairs;
            if (stairs != null && InStairWait(sim, stairs))
            {
                return stairs;
            }

            stairs = entry.StairObject;
            return stairs != null && InStairWait(sim, stairs) ? stairs : null;
        }

        private static bool HoldStopForClimb(ulong id, ClientRoute entry, StopMode mode, string why)
        {
            try
            {
                if (Tunables.Get("walk.stair-stop-hold", 0.0) < 1.0)
                {
                    return false;
                }

                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                Sims3.Gameplay.Core.Stairs stairs = sim == null ? null : StairsInWait(sim, entry);
                if (stairs == null)
                {
                    return false;
                }

                if (!entry.StopHeld)
                {
                    entry.StopHeld = true;
                    entry.StopHeldForAttachment = false;
                    entry.StopHeldMode = mode;
                    entry.StopHeldUtc = DateTime.UtcNow;
                    sStairStopsHeld++;
                    Note(id, "walk stop held: " + why + ", and the copy is in a stair climb; the stop waits for the climb's end: " + StairsState(sim, stairs));
                }

                return true;
            }
            catch (Exception)
            {
                return false; // an unreadable stair state: the stop goes at once, as before
            }
        }

        // Every replay batch while a stop is held: once the copy has left the stair wait (or timed out), the stop goes on.
        private static void SendHeldStop(ulong id, ClientRoute entry, DateTime now)
        {
            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                bool expired = sim == null || sim.HasBeenDestroyed || (now - entry.StopHeldUtc) > ClientRouteMaxHold;
                if (!expired && StairsInWait(sim, entry) != null)
                {
                    return; // still in the climb; the stall note says when a climb does not end
                }

                if (expired)
                {
                    sStairStopsTimedOut++;
                }

                bool attachment = entry.StopHeldForAttachment;
                StopMode mode = entry.StopHeldMode;
                entry.StopHeld = false;
                entry.StopHeldForAttachment = false;
                sStairStopsSent++;
                Note(id, "walk stop: the stop held for the stair climb goes on now, " + (now - entry.StopHeldUtc).TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) + " s later" + (expired ? " (timed out)" : ""));
                if (attachment)
                {
                    StopAttachmentRuns(id);
                }
                else if (entry.Current != null)
                {
                    StopClientRoute(id, entry, mode, expired ? "the held stop timeout" : "the held stop");
                }
            }
            catch (Exception ex)
            {
                // Release StopHeld on error so a failed stair check never wedges ExpireClientRoutes permanently.
                entry.StopHeld = false;
                entry.StopHeldForAttachment = false;
                sStairStopErrors++;
                sRoutesLastError = "stairStop:" + ex.GetType().Name;
            }
        }

        private static string HeldSlotLine(ulong id)
        {
            RouteAttachmentOrder.Fence fence = Attachments.Order.Pending(id);
            if (fence == null || fence.FirstLine == null)
            {
                return "";
            }

            string line = fence.FirstLine.Replace('|', '/');
            return " (" + (line.Length > 90 ? line.Substring(0, 90) : line) + ")";
        }

        private static void StopClientRoute(ulong id, ClientRoute entry, StopMode mode, string why)
        {
            if (FenceDiag.Watching(id))
            {
                Note(id, "walk stop call: " + mode.ToString() + " (" + why + "), running " + (entry.Running ? "1" : "0") + ", stopRequested "
                    + (entry.StopRequested ? "1" : "0") + ", stopHeld " + (entry.StopHeld ? "1" : "0") + ", recovery " + FenceDiag.State(id)
                    + ", by " + FenceDiag.Callers(4));
            }

            if (HoldStopForClimb(id, entry, mode, why))
            {
                return;
            }

            try
            {
                entry.StopRequested = true;
                entry.StopRequestedUtc = DateTime.UtcNow;
                // With the mask cleared (ExitReasonsInterrupt = 0) a hard stop did not end DoRoute: on Client2Box a
                // route stayed running 218 s after its stop with 538 stream lines held behind it (cold-test-088).
                if (entry.ExitMask != -1)
                {
                    entry.Current.ExitReasonsInterrupt = entry.ExitMask;
                }

                entry.Current.Stop(mode);
                sRoutesStopped++;
            }
            catch (Exception)
            {
                // StopRequested is already set; a route that cannot be stopped is left to end.
            }
        }

        // on stairs the copy's walk task sleeps in the game's own wait (Stairs.StairsPortalComponent.OnPortalStart)
        // until the native traversal reports back, and no route stop ends that wait. In two-lots-travel a copy stopped one
        // or two steps up the porch and never walked again (3 of 8 exit walks, 2026-11-15); each time it had swerved at
        // the foot of the stairs and stood 0.3 m beside its lane's slot first. These notes say, when a copy takes a stair
        // leg and again when its climb begins, which lane it holds, which other copies hold a lane and who stands by the
        // lane's slots; and when the copy has stood still on that leg for walk.stair-stall seconds.
        //
        // Recovery (user, 2026-11-15: built, off by default): with walk.stair-recover set to a number of seconds, a copy
        // that has stood still in its climb for that long has its wait ended through the game's own completion call
        // (HandleStairsCompleted, not successful), the call the native traversal makes when it fails. The walk then ends
        // as failed and the copy takes the server's next walk. It reports a native traversal as ended, so it is for
        // hands-on play: a ride in which it fires is noted and is never a strict PASS. At 0 (the default) the walk is
        // left as it is.
        // The walk note recorder: the motion watch keeps a note only for a Sim it is watching, and the copies that stop
        // on stairs first are ones nobody watches (an NPC's copy as a client joins, 2026-11-15). The last NoteRingSize
        // walk notes of every copy are kept here, newest last, and read with RecentNotes (a probe, by reflection).
        private const int NoteRingSize = 800;
        private static readonly long[] sNoteTicks = new long[NoteRingSize];
        private static readonly ulong[] sNoteSims = new ulong[NoteRingSize];
        private static readonly string[] sNoteTexts = new string[NoteRingSize];
        private static int sNoteNext;
        private static long sNoteCount;

        private static void Note(ulong id, string what)
        {
            int i = sNoteNext;
            sNoteTicks[i] = DateTime.UtcNow.Ticks;
            sNoteSims[i] = id;
            sNoteTexts[i] = what;
            sNoteNext = (i + 1) % NoteRingSize;
            sNoteCount++;
            PresentationApi.Note(id, what);
        }

        // The kept notes whose text or Sim name holds `contains` (empty: all), oldest first, at most `max` (the newest).
        public static string RecentNotes(string contains, int max)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            List<string> lines = new List<string>();
            int kept = sNoteCount < NoteRingSize ? (int)sNoteCount : NoteRingSize;
            for (int k = 0; k < kept; k++)
            {
                int i = ((sNoteNext - kept + k) % NoteRingSize + NoteRingSize) % NoteRingSize;
                Sim sim = new ObjectGuid(sNoteSims[i]).ObjectFromId<Sim>();
                string name = sim == null ? sNoteSims[i].ToString(c) : sim.FirstName;
                string text = sNoteTexts[i] ?? "";
                if (!string.IsNullOrEmpty(contains) && text.IndexOf(contains) < 0 && name.IndexOf(contains) < 0)
                {
                    continue;
                }

                lines.Add(new DateTime(sNoteTicks[i]).ToString("HH:mm:ss.fff", c) + " " + name + ": " + text);
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            sb.Append("notes kept ").Append(kept.ToString(c)).Append(" of ").Append(sNoteCount.ToString(c)).Append(", matching ").Append(lines.Count.ToString(c));
            for (int k = Math.Max(0, lines.Count - max); k < lines.Count; k++)
            {
                sb.Append((char)10).Append(lines[k]);
            }

            return sb.ToString();
        }

        private static long sStairLegs;
        private static long sStairStalls;
        private static long sStairRecoveries;
        private static TimeSpan StairRecover { get { return Tunables.Seconds("walk.stair-recover", 0.0); } }
        private static FieldInfo sLockedLanesField;
        private static FieldInfo sStairWaitsField;
        private static TimeSpan StairStall { get { return Tunables.Seconds("walk.stair-stall", 3.0); } }

        private static void WatchStairs(ulong id, ClientRoute entry, DateTime now)
        {
            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                if (sim == null)
                {
                    return;
                }

                PortalAction leg = FollowedLeg(sim) as PortalAction;
                Sims3.Gameplay.Core.Stairs stairs = leg == null ? null : leg.PortalObject as Sims3.Gameplay.Core.Stairs;
                bool waiting = false;
                if (stairs == null)
                {
                    // A reset empties the copy's route actions and leaves its task in the stairs' wait: keep watching.
                    waiting = entry.StairObject != null && InStairWait(sim, entry.StairObject);
                    if (!waiting)
                    {
                        CloseClimbLines(id, entry, false);
                        entry.StairLeg = null;
                        entry.StairObject = null;
                        entry.StairLegStartMs = -1L;
                        entry.StairClimbStartMs = -1L;
                        return;
                    }

                    stairs = entry.StairObject;
                }
                else
                {
                    waiting = InStairWait(sim, stairs);
                }

                if (entry.ClimbLinesOn && !waiting)
                {
                    CloseClimbLines(id, entry, false); // the climb ended; the leg may stay first for a moment
                }

                CultureInfo c = CultureInfo.InvariantCulture;
                Vector3 place = sim.Position;
                if (leg != null && !object.ReferenceEquals(entry.StairLeg, leg))
                {
                    entry.StairLeg = leg;
                    entry.StairObject = stairs;
                    entry.StairClimbNoted = false;
                    entry.StairPlace = place;
                    entry.StairStillUtc = now;
                    entry.StairStallNoted = false;
                    entry.StairRecovered = false;
                    entry.StairLegStartMs = now.Ticks / TimeSpan.TicksPerMillisecond;
                    entry.StairClimbStartMs = -1L;
                    sStairLegs++;
                    Note(id, "stairs leg at " + place.x.ToString("F2", c) + "," + place.z.ToString("F2", c) + ": " + StairsState(sim, stairs));
                }

                if (!entry.StairClimbNoted && waiting)
                {
                    entry.StairClimbNoted = true;
                    entry.StairClimbStartMs = now.Ticks / TimeSpan.TicksPerMillisecond;
                    CloseClimbLines(id, entry, false);
                    ClimbLines.Begin(id);
                    entry.ClimbLinesOn = true;
                    Note(id, "stairs climb begins at " + place.x.ToString("F2", c) + "," + place.z.ToString("F2", c) + ": " + StairsState(sim, stairs));
                }

                if ((place - entry.StairPlace).Length() > 0.02f)
                {
                    entry.StairPlace = place;
                    entry.StairStillUtc = now;
                    return;
                }

                if (!entry.StairStallNoted && now - entry.StairStillUtc > StairStall)
                {
                    entry.StairStallNoted = true;
                    sStairStalls++;
                    Note(id, "stairs stall: still for " + (now - entry.StairStillUtc).TotalSeconds.ToString("F1", c) + " s at "
                        + place.x.ToString("F2", c) + "," + place.z.ToString("F2", c) + " height " + place.y.ToString("F2", c)
                        + (waiting ? " in the climb" : " before the climb") + (leg == null ? ", route actions gone" : "")
                        + "; the walk is " + (now - entry.StartedUtc).TotalSeconds.ToString("F1", c) + " s old, server legs " + entry.Legs.ToString(c)
                        + ", copy leg " + entry.CopyLeg.ToString(c) + (entry.StopRequested ? ", stop requested" : "") + (entry.ServerEnded ? ", the server's walk ended" : "")
                        + ": " + StairsState(sim, stairs));
                    CloseClimbLines(id, entry, true);
                }

                TimeSpan recover = StairRecover;
                Sims3.Gameplay.Core.Stairs.StairsPortalComponent climbs = stairs.PortalComponent as Sims3.Gameplay.Core.Stairs.StairsPortalComponent;
                if (waiting && !entry.StairRecovered && climbs != null && recover > TimeSpan.Zero && now - entry.StairStillUtc > recover)
                {
                    entry.StairRecovered = true;
                    sStairRecoveries++;
                    Note(id, "stairs recovery: the climb stood still for " + (now - entry.StairStillUtc).TotalSeconds.ToString("F1", c)
                        + " s and was ended through the game's stair completion (walk.stair-recover); this is not a strict run");
                    climbs.HandleStairsCompleted(sim.ObjectId, false);
                }
            }
            catch (Exception)
            {
                // A note that cannot be written changes nothing about the walk.
            }
        }

        // What the replay loop applied while this copy climbed (ClimbLines): for a climb that ended, one note when a
        // line named the Sim in it and one when animation lines were held for its end; for a climb that stalled, each
        // line that named the Sim and the other lines by kind.
        private static void CloseClimbLines(ulong id, ClientRoute entry, bool stalled)
        {
            if (!entry.ClimbLinesOn)
            {
                return;
            }

            string others;
            int held;
            CultureInfo c = CultureInfo.InvariantCulture;
            if (stalled)
            {
                // The record stays open: lines held for the climb's end stay held while the copy is in the wait.
                string[] soFar = ClimbLines.Peek(id, out others, out held);
                Note(id, "stairs stall: " + soFar.Length.ToString(c) + " stream lines named this Sim in the climb, " + held.ToString(c)
                    + " animation lines held for its end; other lines: " + (others.Length == 0 ? "none" : others));
                for (int i = 0; i < soFar.Length && i < 16; i++)
                {
                    Note(id, "line in the climb: " + soFar[i]);
                }

                return;
            }

            entry.ClimbLinesOn = false;
            string[] lines = ClimbLines.End(id, out others, out held);
            if (held > 0)
            {
                sStairLinesReleased += held;
                Note(id, "stairs climb ended: " + held.ToString(c) + " animation lines held for the climb's end go on now (" + ClimbLines.LastRelease + ")");
            }

            if (lines.Length == 0)
            {
                return;
            }

            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            for (int i = 0; i < lines.Length && i < 10; i++)
            {
                string[] parts = lines[i].Split(' ');
                string[] fields = parts.Length > 1 ? parts[1].Split('/') : new string[0];
                sb.Append(' ').Append(fields.Length > 1 ? fields[1] : "?").Append(parts[0]);
            }

            Note(id, "stairs climb ended: " + lines.Length.ToString(c) + " stream lines named this Sim in it:" + sb.ToString());
        }

        // The game's stairs keep one waiting entry per Sim whose native traversal has not reported back. The game's
        // runtime throws on a cast of this dictionary's keys, so they are matched by their text.
        private static bool InStairWait(Sim sim, Sims3.Gameplay.Core.Stairs stairs)
        {
            if (sStairWaitsField == null)
            {
                sStairWaitsField = typeof(Sims3.Gameplay.Core.Stairs.StairsPortalComponent).GetField("mSleepingTasks", BindingFlags.NonPublic | BindingFlags.Instance);
            }

            System.Collections.IDictionary waits = sStairWaitsField == null ? null : sStairWaitsField.GetValue(stairs.PortalComponent) as System.Collections.IDictionary;
            if (waits == null || waits.Count == 0)
            {
                return false;
            }

            string mine = sim.ObjectId.ToString();
            foreach (System.Collections.DictionaryEntry pair in waits)
            {
                if (pair.Key != null && pair.Key.ToString() == mine)
                {
                    return true;
                }
            }

            return false;
        }

        private static string StairsState(Sim sim, Sims3.Gameplay.Core.Stairs stairs)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            PortalComponent comp = stairs.PortalComponent;
            PortalComponent.LaneInfo lane;
            Vector3 from = Vector3.Zero;
            Vector3 to = Vector3.Zero;
            bool has = comp.GetLaneInfo(sim, out lane) && lane.mLaneSlots != null && lane.mLaneSlots.Length == 2;
            if (has)
            {
                from = stairs.GetPositionOfSlot(lane.mLaneSlots[0]);
                to = stairs.GetPositionOfSlot(lane.mLaneSlots[1]);
                sb.Append("lane ").Append(lane.mLaneIndex.ToString(c)).Append(to.y > from.y ? " up, " : " down, ")
                  .Append((sim.Position - from).Length().ToString("F2", c)).Append(" m from its entry slot");
            }
            else
            {
                sb.Append("no lane held");
            }

            if (sLockedLanesField == null)
            {
                sLockedLanesField = typeof(PortalComponent).GetField("mLockedLaneIndices", BindingFlags.NonPublic | BindingFlags.Instance);
            }

            System.Collections.IDictionary locked = sLockedLanesField == null ? null : sLockedLanesField.GetValue(comp) as System.Collections.IDictionary;
            sb.Append("; other lane holders:");
            int others = 0;
            if (locked != null)
            {
                foreach (System.Collections.DictionaryEntry pair in locked)
                {
                    Sim who = pair.Key as Sim;
                    PortalComponent.LaneInfo theirs;
                    if (who == null || object.ReferenceEquals(who, sim) || others >= 4 || !comp.GetLaneInfo(who, out theirs))
                    {
                        continue;
                    }

                    others++;
                    bool sameLane = has && theirs.mLaneIndex == lane.mLaneIndex;
                    bool sameWay = sameLane && theirs.mLaneSlots != null && theirs.mLaneSlots.Length > 0 && theirs.mLaneSlots[0] == lane.mLaneSlots[0];
                    sb.Append(" ").Append(who.FirstName).Append(" lane ").Append(theirs.mLaneIndex.ToString(c))
                      .Append(sameLane ? (sameWay ? " (this lane, same way)" : " (this lane, against)") : "")
                      .Append(InStairWait(who, stairs) ? " climbing" : " not climbing")
                      .Append(" ").Append((who.Position - stairs.Position).Length().ToString("F1", c)).Append(" m off");
                }
            }

            if (others == 0)
            {
                sb.Append(" none");
            }

            if (has)
            {
                sb.Append("; by the entry slot:").Append(SimsBy(sim, from)).Append("; by the exit slot:").Append(SimsBy(sim, to));
            }

            return sb.ToString();
        }

        private static string SimsBy(Sim self, Vector3 spot)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            Sim[] near = Sims3.Gameplay.Queries.GetObjects<Sim>(spot, 1.5f);
            System.Text.StringBuilder sb = new System.Text.StringBuilder();
            int shown = 0;
            for (int i = 0; near != null && i < near.Length && shown < 4; i++)
            {
                if (near[i] == null || object.ReferenceEquals(near[i], self))
                {
                    continue;
                }

                shown++;
                sb.Append(" ").Append(near[i].FirstName).Append(" ").Append((near[i].Position - spot).Length().ToString("F2", c)).Append(" m");
            }

            return shown == 0 ? " nobody" : sb.ToString();
        }

        // The grace identifies a stopped route that has not returned. Its native task keeps
        // ownership until its real return; only an entry without a registered task can retire.
        // STOPGAP(boundary-recording): walk-wedge-grace diagnoses a hard stop that did not end DoRoute; find why the native task remains running.
        private static readonly TimeSpan ClientRouteWedgeGrace = TimeSpan.FromSeconds(8);
        // The server's Sim is already doing its next thing: a stop that has not ended the walk (a stand-and-wait runs on)
        // is given up sooner.
        private static readonly TimeSpan ClientRouteServerEndedWedgeGrace = TimeSpan.FromSeconds(3);
        private static long sRoutesWedged;
        private static long sRoutesLateReturns;
        private static long sRoutesCancelledUnstarted;

        private static void GiveUpClientRoute(ulong id, ClientRoute entry)
        {
            // A timeout is not a native completion. In particular an attachment must never
            // escape into a still running DoRoute, including an older runner generation.
            if (Attachments.Order.HasRuns(id))
            {
                if (!entry.WaitedForNativeReturn)
                {
                    entry.WaitedForNativeReturn = true;
                    sNativeReturnsWaited++;
                }

                return;
            }

            entry.Generation++;
            entry.Running = false;
            entry.Pending = false;
            entry.StopRequested = false;
            entry.Current = null;
            sRoutesWedged++;
            ReleaseRouteHold(id, entry);
            PresentationApi.ReleaseHeldLines(id);
        }

        // Bounded native-task recovery (internal documentation, piece 2). Once per update, every copy the shell's
        // CopyRecovery has a record for (O(records)): a walk held too long, or still walking after the server's walk
        // ended, is asked to stop once, through StopClientRoute (so a stop in the game's stair wait is held as for any
        // stop; nothing is woken, cancelled by force, destroyed or completed). A copy whose runner confirmed that stop,
        // or whose attachment fault is owed one, is rebaselined from what the stream already delivered.
        private static long sRecoveryStops;        // stops the recovery sent
        private static long sRecoveryStopsLeft;    // asked while the copy had no stoppable walk (already stopping, or none)
        private static long sRecoveryFaultsCleared;

        // ---- Per-copy reconciliation (piece 4): the walks:reconcile stage ------------------------------------------------
        //
        // After SettleMirror, so a copy the mirror is about to fix is compared after the fix. Each tick it reads every
        // player Sim the mirror follows and at most reconcile.budget other copies, round robin, and hands each read to the
        // shell's reconciler (Reconcile.Observe). Each read is a plain property; RouteTaskCensus never runs here. The step
        // the reconciler asks for is run at once (RunReconcileStep) and its outcome reported, except a rung 1 mirror walk,
        // whose outcome comes from the walk runner (Reconcile.WalkEnded).
        private static int sReconcileCursor;

        private static void ReconcileCopies()
        {
            int budget = Reconcile.Budget();
            if (budget < 0)
            {
                return;
            }

            long nowMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            ulong[] retries = Reconcile.RetriesDue();
            for (int i = 0; i < retries.Length; i++)
            {
                RetryReconcileWalk(retries[i], nowMs);
            }

            if (sMirrorTargets.Count == 0)
            {
                return;
            }

            long tick = Simulator.TicksElapsed();
            List<ulong> copies = new List<ulong>(sMirrorTargets.Keys);
            int count = copies.Count;
            int start = sReconcileCursor % count;
            int others = 0;
            for (int k = 0; k < count; k++)
            {
                ulong id = copies[(start + k) % count];
                MirrorTarget pending = sMirrorTargets[id];
                if (pending.ServerId == 0uL || Reconcile.RebuildRetired(id))
                {
                    continue; // no server id yet, or a rebuilt copy's old instance (piece 5 part 2): never probed
                }

                try
                {
                    Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                    bool player = sim != null && sim.IsSelectable;
                    if (!player)
                    {
                        if (others >= budget)
                        {
                            continue;
                        }

                        others++;
                    }

                    ProbeCopy(id, pending, sim, tick, nowMs);
                }
                catch (Exception)
                {
                    // The copy is gone or would not read: the next tick reads it again.
                }
            }

            sReconcileCursor = (start + Math.Max(1, others)) % count;
        }

        private static void ProbeCopy(ulong id, MirrorTarget pending, Sim sim, long tick, long nowMs)
        {
            bool exists = sim != null && !sim.HasBeenDestroyed;
            Vector3 position = exists ? sim.Position : Vector3.Zero;
            Vector3 forward = exists ? sim.ForwardVector : Vector3.Zero;
            string posture = exists && sim.Posture != null ? sim.Posture.GetType().Name : null;
            ulong parentLocal = 0uL;
            string slot = null;
            int outfit = -1;
            bool routing = false;
            if (exists)
            {
                ObjectGuid parent = Slots.GetParentId(sim.ObjectId);
                if (parent.IsValid)
                {
                    parentLocal = parent.Value;
                    bool bone = false;
                    slot = ((uint)Slots.GetParentSlot(sim.ObjectId, ref bone)).ToString(CultureInfo.InvariantCulture);
                }

                if (sim.SimDescription != null)
                {
                    outfit = Reconcile.OutfitKey((uint)sim.CurrentOutfitCategory, sim.CurrentOutfitIndex);
                }

                routing = sim.IsRouting;
            }

            ClientRoute entry;
            bool clientWalk = sClientRoutes.TryGetValue(id, out entry) && entry.Running;
            bool onObject = PresentationApi.ServerSimOnObject(id);
            bool seated = onObject && PresentationApi.ServerSimOnSeat(id);
            bool postureClip = DateTime.UtcNow - PresentationApi.StreamAnimatedUtc(id) < MirrorAnimHold;
            string context;
            float placed = Reconcile.TakePlaced(id, out context);
            int code = Reconcile.Observe(id, pending.ServerId, tick, exists, position.x, position.z, forward.x, forward.z, posture,
                parentLocal, slot, clientWalk, routing, seated, onObject, postureClip, Attachments.Order.HasRuns(id), Attachments.HoldFence(id),
                placed, context, clientWalk ? Authority.PortalLegAge(entry.StairLegStartMs, entry.StairClimbStartMs, nowMs) : -1L, outfit);
            if (code != 0 && exists)
            {
                RunReconcileStep(id, pending, sim, code, nowMs);
            }
        }

        // Runs one step the reconciler asked for and reports it (Reconcile.Repaired), except a rung 1 mirror walk, whose
        // outcome the walk runner reports. Rules kept: nothing here wakes, cancels or completes a native task; a copy with
        // a live run gets only rung 3 (the reconciler decides that), which asks piece 2's one stop.
        private static void RunReconcileStep(ulong id, MirrorTarget pending, Sim sim, int code, long nowMs)
        {
            int rung = code & 15;
            int field = (code >> 4) & 15;
            bool place = (code & PresentationApi.ReconcilePlace) != 0;
            ulong serverId = pending.ServerId;
            bool done = false;
            if (rung == PresentationApi.ReconcileRungReapply)
            {
                if (field == PresentationApi.ReconcileFieldRoute || field == PresentationApi.ReconcileFieldRouteBehind
                    || field == PresentationApi.ReconcileFieldPosition)
                {
                    // Piece 4's follow-up (meas-p5-1, fixed in piece 6 lane C): the position rung waits while the copy's
                    // server walk end is pending (the end places the copy; placing now against the newest Pz put it 0.27 m
                    // off and the walk end snap put it back 0.9 s later: double-place), and then places against the walk's
                    // Rx end, not the Pz, unless the server's Sim moved since.
                    bool positionRung = field == PresentationApi.ReconcileFieldPosition;
                    Vector3 target = pending.Position;
                    if (positionRung && pending.HasPosition)
                    {
                        if (ServerWalkEndPending(id))
                        {
                            sReconcileEndWaits++;
                            Note(id, "reconcile position waits: the server's walk end is pending");
                            return; // not reported: the step counts as run, and the walk end settles the copy
                        }

                        WalkEndTarget(id, pending, out target);
                    }

                    float targetOff = (sim.Position - target).Length();
                    if (!pending.HasPosition)
                    {
                        done = false;
                    }
                    else if (field == PresentationApi.ReconcileFieldRoute && !Reconcile.ServerWalking(serverId))
                    {
                        done = false; // the copy walks and the server's Sim stands: piece 2's end grace owns that case
                    }
                    else if (place || targetOff < MirrorWalkMin || (positionRung && targetOff > MirrorWalkMax))
                    {
                        done = ReconcilePlace(id, sim, pending, target, "reconcile place");
                    }
                    else if (StartMirrorWalk(id, sim, target, false, Vector3.Zero))
                    {
                        // "Server walks, copy stands" (user decision 11-18): the copy walks to the server's place at T; the
                        // walk runner reports a failure (Reconcile.WalkEnded) and the next step is a placement.
                        Reconcile.WalkStarted(id, serverId, nowMs);
                        Note(id, "reconcile walk to the server's Sim (" + (field == PresentationApi.ReconcileFieldPosition ? "position" : "route") + ")");
                        return;
                    }
                    else
                    {
                        done = false;
                    }
                }
                else if (field == PresentationApi.ReconcileFieldFacing)
                {
                    done = pending.HasForward && ReconcileFace(id, sim, pending);
                }
                else if (field == PresentationApi.ReconcileFieldParent)
                {
                    string line = Reconcile.SlotLine(serverId);
                    done = line != null && Attachments.Replay(line.Split('|'));
                }
                else
                {
                    done = Reconcile.RunShell(id, serverId); // posture, outfit: the newest line again, in the shell
                }
            }
            else if (rung == PresentationApi.ReconcileRungResync)
            {
                // The shell rebuilds the copy's drivers and posture; the copy is placed at the server's place at T here.
                done = Reconcile.RunShell(id, serverId);
                if (done && pending.HasPosition && !sim.IsRouting)
                {
                    ReconcilePlace(id, sim, pending, "reconcile resync");
                }
            }
            else if (rung == PresentationApi.ReconcileRungRebaseline)
            {
                done = Reconcile.RunShell(id, serverId); // piece 2's stop (CopyRecovery.ReconcileStop)
            }
            else if (rung == PresentationApi.ReconcileRungFenceRelease || rung == PresentationApi.ReconcileRungFenceApply)
            {
                string outcome;
                if (rung == PresentationApi.ReconcileRungFenceRelease && ServerParentAbsent(serverId))
                {
                    // Piece 5 part 1: the fence waits for a parent this client never gets; its slot lines go as skip 7964.
                    outcome = Attachments.ReleaseAbsentParent(id);
                    Note(id, "reconcile fence release (server parent absent): " + outcome);
                }
                else
                {
                    string line = rung == PresentationApi.ReconcileRungFenceApply ? Reconcile.SlotLine(serverId) : null;
                    outcome = Attachments.SettleFence(id, line == null ? null : line.Split('|'), rung == PresentationApi.ReconcileRungFenceApply);
                    Note(id, "reconcile fence " + (rung == PresentationApi.ReconcileRungFenceApply ? "apply" : "release") + ": " + outcome);
                }

                done = outcome == "released" || outcome == "applied";
            }
            else if (rung == PresentationApi.ReconcileRungParentSettle)
            {
                // Piece 5's hold rule: a parented copy with no fence, its parent or slot not the server's past the limit;
                // only the server's newest slot line goes through the slot path, and nothing held is dropped.
                string line = Reconcile.SlotLine(serverId);
                string outcome = line == null ? "no-line" : Attachments.SettleParent(id, line.Split('|'));
                done = outcome == "applied";
                Note(id, "reconcile parent settle: " + outcome);
            }

            Reconcile.Repaired(serverId, done);
        }

        // A failed reconcile walk walked once more (Reconcile.WalkEnded); a retry that cannot start is reported failed.
        private static void RetryReconcileWalk(ulong id, long nowMs)
        {
            ulong serverId = Reconcile.TakeRetry(id);
            MirrorTarget pending;
            Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
            if (serverId == 0uL || sim == null || !sMirrorTargets.TryGetValue(id, out pending) || !pending.HasPosition
                || !StartMirrorWalk(id, sim, pending.Position, false, Vector3.Zero))
            {
                Reconcile.RetryFailed(id);
                return;
            }

            Note(id, "reconcile walk again: the first ended in its first route action");
        }

        // The reconciler's placement: the copy at the server's place and facing at T, through the same calls the mirror
        // uses (its own context, so the motion watch names it).
        private static bool ReconcilePlace(ulong id, Sim sim, MirrorTarget pending, string label)
        {
            return ReconcilePlace(id, sim, pending, pending.Position, label);
        }

        // The same at target (the position rung's: the server's walk end when that is where its Sim stands).
        private static bool ReconcilePlace(ulong id, Sim sim, MirrorTarget pending, Vector3 target, string label)
        {
            if (sim == null || sim.HasBeenDestroyed || !WalkTrack.IsValidWorldPoint(target.x, target.y, target.z)
                || !RootPlacementAllowed(id, sim) || IsWalking(id) || Attachments.Order.HasRuns(id) || sOnRails.ContainsKey(id))
            {
                return false;
            }

            float off = (sim.Position - target).Length();
            bool onObject = PresentationApi.ServerSimOnObject(id);
            bool postureClip = DateTime.UtcNow - PresentationApi.StreamAnimatedUtc(id) < MirrorAnimHold;
            bool recentlyPostured = PresentationApi.ServerSimRecentlyPostured(id);
            bool serverStanding = PresentationApi.ServerSimStanding(id);
            bool copyStanding = sim.Posture == null || sim.Posture == sim.Standing;
            if (WalkTrack.ShouldSkipReconcilePlace(off, StreamPositionDeadband, PostureSnapDistance,
                onObject, postureClip, recentlyPostured, serverStanding, copyStanding))
            {
                sReconcilePlaceGuarded++;
                return false;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.RepairOrphanedSocializingPosture(sim);
                PresentationApi.LocalContext = label;
                Reconcile.NotePlaced(id, off, label);
                SetSimPositionAndPromoteLod(sim, target);
                if (pending.HasForward)
                {
                    sim.SetForward(pending.Forward);
                }

                Reconcile.NoteReconcilePlacement();
                Note(id, label + " " + off.ToString("F2", CultureInfo.InvariantCulture) + " m");
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            pending.CopyPosition = sim.Position;
            pending.CopyForward = sim.ForwardVector;
            pending.CopyMovedUtc = DateTime.UtcNow;
            return true;
        }

        private static bool ReconcileFace(ulong id, Sim sim, MirrorTarget pending)
        {
            if (!RootPlacementAllowed(id, sim) || IsWalking(id) || Attachments.Order.HasRuns(id))
            {
                return false;
            }

            string context = PresentationApi.LocalContext;
            try
            {
                PresentationApi.LocalContext = "reconcile facing";
                sim.SetForward(pending.Forward);
            }
            finally
            {
                PresentationApi.LocalContext = context;
            }

            pending.CopyForward = sim.ForwardVector;
            pending.CopyMovedUtc = DateTime.UtcNow;
            return true;
        }

        private static void RecoverCopies()
        {
            ulong[] sims = Recovery.Sims();
            if (sims == null)
            {
                return;
            }

            for (int i = 0; i < sims.Length; i++)
            {
                ulong id = sims[i];
                if (Reconcile.RebuildRetired(id))
                {
                    continue; // a rebuilt copy's old instance: its task is left alone (the shell retires its record too)
                }

                int action = Recovery.Update(id);
                if (action == PresentationApi.RecoveryStop)
                {
                    RecoveryStop(id);
                }
                else if (action == PresentationApi.RecoveryRebaseline)
                {
                    Rebaseline(id);
                }
            }
        }

        private static void RecoveryStop(ulong id)
        {
            ClientRoute entry;
            if (FenceDiag.Watching(id))
            {
                bool known = sClientRoutes.TryGetValue(id, out entry);
                Note(id, "recovery stop asked: route " + (!known ? "none" : "running " + (entry.Running ? "1" : "0") + ", current " + (entry.Current != null ? "1" : "0")
                    + ", stopRequested " + (entry.StopRequested ? "1" : "0") + ", stopHeld " + (entry.StopHeld ? "1" : "0"))
                    + ", recovery " + FenceDiag.State(id) + ", by " + FenceDiag.Callers(4));
            }

            if (!sClientRoutes.TryGetValue(id, out entry) || !entry.Running || entry.Current == null || entry.StopRequested || entry.StopHeld)
            {
                sRecoveryStopsLeft++; // a stop already asked (overrun, hold cap, a held climb stop) or no walk to stop
                return;
            }

            Note(id, "walk stop: the recovery's (held past walk.recovery-hold-ms, or walking past the server's end)");
            StopClientRoute(id, entry, "the recovery's stop");
            sRecoveryStops++;
        }

        // The rebaseline: (a) the copy's held lines, collapsed, released in their kept order through the shell's one release
        // path (ReplayDriverRecovery rebuilds a driver whose handle expired); (b) the copy placed where the server's walk
        // ended by the walk end's own placement (ReleaseRouteHold, at once), or, with no ended server walk, left to the
        // position mirror, which places it at the latest Pz once it rests; its posture comes from the Po lines released
        // in (a); (c) the rebaseline counted, and the attachment fault cleared when the recovery says it may be.
        private static void Rebaseline(ulong id)
        {
            if (FenceDiag.Watching(id))
            {
                ClientRoute seen;
                bool known = sClientRoutes.TryGetValue(id, out seen);
                Note(id, "recovery rebaseline: route " + (!known ? "none" : "running " + (seen.Running ? "1" : "0") + ", pending " + (seen.Pending ? "1" : "0"))
                    + ", recovery " + FenceDiag.State(id) + ", by " + FenceDiag.Callers(4));
            }

            Recovery.Release(id);
            ClientRoute entry;
            if (sClientRoutes.TryGetValue(id, out entry) && !entry.Running && !entry.Pending)
            {
                ReleaseRouteHold(id, entry, true);
            }

            if (Recovery.Rebaselined(id) && Attachments.Order.ClearFault(id))
            {
                sRecoveryFaultsCleared++;
                Note(id, "route attachment fault cleared: every run returned and the copy was rebaselined");
            }
        }

        private static void ReleaseRouteHold(ulong id, ClientRoute entry)
        {
            ReleaseRouteHold(id, entry, false);
        }

        // due: the wait of a stopped walk's snap is over (ExpireClientRoutes). Returns what it did, for an end line's result.
        private static RouteEndPath ReleaseRouteHold(ulong id, ClientRoute entry, bool due)
        {
            // Where the server's Sim stopped (Rte): the lines held behind the walk play next and do from there what the
            // server's Sim did (sit down, lie down). A place the server sent after its walk ended put the copy in the seat
            // before its sit-down played it there again (and the facing settle passed the copy's own mid-walk place in as
            // the newest). While the server still walks nothing snaps (cold-test-059): its end line does.
            if (!entry.ServerEnded)
            {
                return RouteEndPath.StillWalking;
            }

            Vector3 target = entry.ServerEnd;

            try
            {
                Sim sim = new ObjectGuid(id).ObjectFromId<Sim>();
                if (sim == null || sim.HasBeenDestroyed)
                {
                    return RouteEndPath.PlaceFailed;
                }

                if (!RootPlacementAllowed(id, sim))
                {
                    sAttachedPlacementsLeft++;
                    return RouteEndPath.AttachmentOwnsRoot;
                }

                float off = (sim.Position - target).Length();
                if (TrackOn && entry.TrackEligible)
                {
                    TrackNoteEnd(off, off > ClientRouteSnapDistance);
                }

                // A walk the tracker ended on the server's recorded end (Re) is where the server's Sim stopped: no snap.
                if (off > ClientRouteSnapDistance && !entry.TrackEndApplied)
                {
                    bool hasDestSlot = !entry.Mirror && !entry.TurnOnly && entry.DestSlot != 0u && entry.DestObject != 0uL;
                    bool onObject = PresentationApi.ServerSimOnObject(id);
                    bool postureClip = DateTime.UtcNow - PresentationApi.StreamAnimatedUtc(id) < MirrorAnimHold;
                    bool recentlyPostured = PresentationApi.ServerSimRecentlyPostured(id);
                    bool serverStanding = PresentationApi.ServerSimStanding(id);
                    bool copyStanding = sim.Posture == null || sim.Posture == sim.Standing;
                    if (!WalkTrack.IsValidWorldPoint(target.x, target.y, target.z)
                        || WalkTrack.ShouldSkipWalkEndSnap(off, ClientRouteSnapDistance, StreamPositionDeadband, PostureSnapDistance,
                            hasDestSlot, onObject, postureClip, recentlyPostured, serverStanding, copyStanding))
                    {
                        entry.SnapDueMs = 0L;
                        sWalkEndPostureSkips++;
                    }
                    else
                    {
                        double defer = StopSnapDeferMs;
                        if (!due && defer > 0.0 && entry.ServerEndBy == "stop" && off <= StopSnapDeferMost)
                        {
                            if (entry.SnapDueMs == 0L)
                            {
                                entry.SnapDueMs = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond + (long)defer;
                                sSnapsDeferred++;
                                Note(id, "walk end snap waits " + ((long)defer).ToString(CultureInfo.InvariantCulture) + " ms: the server's walk was stopped "
                                    + off.ToString("F2", CultureInfo.InvariantCulture) + " m from the copy; a walk that follows starts from here");
                            }

                            return RouteEndPath.SnapWaits;
                        }

                        entry.SnapDueMs = 0L;
                        string snapContext = PresentationApi.LocalContext;
                        try
                        {
                            PresentationApi.LocalContext = "walk end snap";
                            Reconcile.NotePlaced(id, off, "walk end snap");
                            SetSimPositionAndPromoteLod(sim, target);
                        }
                        finally
                        {
                            PresentationApi.LocalContext = snapContext;
                        }

                        sRoutesSnaps++;
                        CultureInfo ic = CultureInfo.InvariantCulture;
                        sLastSnap = DateTime.UtcNow.ToString("HH:mm:ss", ic) + "/" + id.ToString(ic) + "/" + off.ToString("0.00", ic) + "m";
                    }
                }

                MirrorTarget pending;
                sMirrorTargets.TryGetValue(id, out pending);
                Vector3 turnForward = (pending != null && pending.HasForward) ? pending.Forward : entry.Facing;
                if (VehicleTravel.ShouldApplyTurnOnlyFallback(
                    entry.TurnOnly, Vehicles.HoldsPosition(id), PresentationApi.ServerSimOnObject(id),
                    sim.ForwardVector.x, sim.ForwardVector.z, turnForward.x, turnForward.z, FacingApplyCos))
                {
                    ApplyFacing(sim, turnForward);
                    if (pending != null)
                    {
                        pending.CopyPosition = sim.Position;
                        pending.CopyForward = sim.ForwardVector;
                        pending.CopyMovedUtc = DateTime.UtcNow;
                    }

                    return RouteEndPath.Placed;
                }

                long nowMs = UtcMs();
                if (sVehicleDismounts.ShouldApplyNow(id, Vehicles.HoldsPosition(id), false, false,
                    PresentationApi.ServerSimOnObject(id), PresentationApi.ServerSimStanding(id), nowMs))
                {
                    Vector3 desiredForward = Vector3.Zero;
                    bool hasForward = false;
                    if (pending != null && pending.HasForward)
                    {
                        desiredForward = pending.Forward;
                        hasForward = true;
                    }
                    else if (entry.HasServerEndForward)
                    {
                        desiredForward = entry.ServerEndForward;
                        hasForward = true;
                    }

                    if (hasForward && VehicleTravel.NeedsFacingCorrection(
                        sim.ForwardVector.x, sim.ForwardVector.z, desiredForward.x, desiredForward.z, FacingApplyCos))
                    {
                        ApplyFacing(sim, desiredForward);
                    }

                    if (pending != null)
                    {
                        pending.CopyPosition = sim.Position;
                        pending.CopyForward = sim.ForwardVector;
                        pending.CopyMovedUtc = DateTime.UtcNow;
                    }

                    sVehicleDismounts.MarkApplied(id, nowMs);
                }

                return RouteEndPath.Placed;
            }
            catch (Exception)
            {
                // The copy is gone or cannot be placed: it stays where it stopped.
                return RouteEndPath.PlaceFailed;
            }
        }

        private static bool IsRouteHeldCore(ulong simObjectId, Vector3 target)
        {
            ClientRoute entry;
            if (!sClientRoutes.TryGetValue(simObjectId, out entry))
            {
                return false;
            }

            // Held while the copy walks, also after the server's walk ended: the copy finishes (or WalkOverrun stops
            // it) and its end places it. Moved mid-walk, the copy jumped 2.7 m while still walking (motion watch).
            if (!entry.Running || DateTime.UtcNow - entry.StartedUtc > ClientRouteMaxHold)
            {
                return false; // applies now (no client route runs here)
            }

            sRoutesHeldApplies++;
            return true;
        }
    }
}
