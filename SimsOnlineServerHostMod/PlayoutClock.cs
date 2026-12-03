// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types.
using System;

namespace SimsOnlineServerHost
{
    // Piece 7, part 2 (internal documentation): the transform playout's decisions, out of TransformPlayout.cs so
    // they have unit tests. TransformPlayout calls them (lane C).
    //
    // Before piece 7 a pose that arrived after a client frame stall (the playout's last update over 250 ms ago), with
    // 48 poses waiting, or more than playout.idle-ms after the track's last pose restarted the track: the object was
    // placed at its newest pose at once and then stood a whole hold. On rig-360 (230836) that was a 6 to 13 m car-leg
    // step on both clients after a 333 ms frame. The stamped playout's catch-up (at most playout.catchup-rate times
    // real time, a jump only past CatchUpMostMs) can play through such a gap instead.
    //
    // Rules (unit tests in DedicatedServer.Tests/PlayoutClockTests.cs):
    //   - stallResume off, or the stamps off: every decision is the one TransformPlayout.Take made before piece 7.
    //   - stallResume on with the stamps: a frame stall up to resumeMs is played through (StallCaught); an arrival gap
    //     past idleMs but within resumeMs continues from the last pose (Resumed); past resumeMs either restarts as
    //     before. MaxQueue waiting poses restart in both modes (a backlog of 1.5 s or more at 33 ms).
    //   - A dry track (no pose waiting) is kept while a resume may still come (KeepDry), so its next pose finds it.
    //   - Shown is the stamped playout's shown time exactly as TransformPlayout.Update computed it.
    internal static class PlayoutClock
    {
        internal const long FrameStallMs = 250;   // the playout's last update longer ago than this: a client frame stall
        internal const int MaxQueue = 48;         // this many poses waiting: the playout is not keeping up
        internal const long CatchUpMostMs = 1500; // further behind than this the shown time jumps
        internal const double DtClampMs = 100.0;  // an update advances at most this much real time

        // Decide's answers. The Restart* ones finish the track at its newest pose and start it over (today's rule).
        internal const int Queue = 0;             // queue the pose as any other
        internal const int RestartFirst = 1;      // no track yet (the first pose of a move)
        internal const int RestartFrameStall = 2; // a client frame stall (counted stalled)
        internal const int RestartBacklog = 3;    // MaxQueue poses wait (counted stalled)
        internal const int RestartIdle = 4;       // the input stopped for longer than allowed
        internal const int StallCaught = 5;       // a frame stall the catch-up plays through: queue it (stallCaught)
        internal const int Resumed = 6;           // starved input that continues from the last pose: queue it

        // What to do with a pose that arrives at nowMs. known: the object has a track; queued: its poses waiting;
        // lastUpdateMs: the playout's last update; lastArrivalMs: the track's last pose; stamped: LineClock.Stamped;
        // stallResume: playout.stall-resume; resumeMs: playout.resume-ms.
        internal static int Decide(bool known, int queued, long nowMs, long lastUpdateMs, long lastArrivalMs, double idleMs,
            bool stamped, bool stallResume, double resumeMs)
        {
            if (!known)
            {
                return RestartFirst;
            }

            bool frameStall = queued > 0 && nowMs - lastUpdateMs > FrameStallMs;
            bool backlog = queued >= MaxQueue;
            bool idle = nowMs - lastArrivalMs > idleMs;
            if (!stamped || !stallResume)
            {
                // Before piece 7 (TransformPlayout.Take): stalled = queued and (a frame stall or a backlog), then idle.
                if (queued > 0 && (frameStall || backlog))
                {
                    return frameStall ? RestartFrameStall : RestartBacklog;
                }

                return idle ? RestartIdle : Queue;
            }

            if (backlog)
            {
                return RestartBacklog;
            }

            if (idle)
            {
                return nowMs - lastArrivalMs <= resumeMs ? Resumed : RestartIdle;
            }

            if (frameStall)
            {
                return nowMs - lastUpdateMs <= resumeMs ? StallCaught : RestartFrameStall;
            }

            return Queue;
        }

        internal static bool Restarts(int decision)
        {
            return decision >= RestartFirst && decision <= RestartIdle;
        }

        // Today's `stalled` counter: a restart for a frame stall or a backlog.
        internal static bool CountsStalled(int decision)
        {
            return decision == RestartFrameStall || decision == RestartBacklog;
        }

        // Update's rule for a track with no poses waiting: keep it (true) or drop it (its next pose starts over). Before
        // piece 7 a dry track went once idleMs passed; with the resume on it stays until resumeMs.
        internal static bool KeepDry(long nowMs, long lastArrivalMs, double idleMs, bool stamped, bool stallResume, double resumeMs)
        {
            double limit = stamped && stallResume && resumeMs > idleMs ? resumeMs : idleMs;
            return nowMs - lastArrivalMs <= limit;
        }

        // An update's real time step: since the last update, clamped to [0, DtClampMs].
        internal static double Dt(long nowMs, long lastUpdateMs)
        {
            return Math.Max(0.0, Math.Min(nowMs - lastUpdateMs, DtClampMs));
        }

        // Shown's how.
        internal const int OnTarget = 0;
        internal const int Limited = 1;   // behind: advanced at the catch-up rate (sLimited)
        internal const int LimitJump = 2; // more than CatchUpMostMs behind: jumped to the target (sLimitJumps)

        // The stamped playout's shown time for this update: now minus the hold, or, when behind, at most rate times dt
        // past where it was. shownMs 0: not started. Whole milliseconds in integers (a double keeps single precision in
        // this game; TransformPlayout.Update's note).
        internal static long Shown(long shownMs, long fromMs, long nowMs, double holdMs, double dtMs, double rate, out int how)
        {
            how = OnTarget;
            long target = nowMs - (long)holdMs;
            long shown = target;
            if (rate >= 1.0 && shownMs != 0L)
            {
                long from = shownMs < fromMs ? fromMs : shownMs;
                long most = from + (long)(dtMs * rate) + 1L;
                if (target - from > CatchUpMostMs)
                {
                    how = LimitJump;
                }
                else if (most < target)
                {
                    shown = most;
                    how = Limited;
                }
            }

            return shown;
        }

        internal const double VehicleCatchUpRate = 1.5;
        internal const double VehicleCatchUpBufferExtraMs = 100.0;
        internal const double VehicleMaxYawDegPer33Ms = 28.0;
        internal const double VehicleYawTickMs = 33.0;
        internal const double VehicleMaxYawStepCapDeg = 42.0;
        internal const double VehicleDryCoastMaxMs = 120.0;
        internal const double VehicleMaxSpeedMps = 60.0;

        internal const float OutOfWorldCoordFloor = -10000f;

        // True when a transform position is finite and inside the playable world (not the -20000 lot-transition/hidden sentinel).
        internal static bool IsValidTransformPos(float x, float y, float z)
        {
            return !float.IsNaN(x) && !float.IsInfinity(x)
                && !float.IsNaN(y) && !float.IsInfinity(y)
                && !float.IsNaN(z) && !float.IsInfinity(z)
                && x > OutOfWorldCoordFloor && y > OutOfWorldCoordFloor && z > OutOfWorldCoordFloor;
        }

        // Only engage vehicle catch-up when queued buffer depth exceeds holdMs + 100 ms so vehicle tracks never drain to dry mid-route.
        internal static double VehicleShownRate(double bufferDepthMs, double holdMs, double catchUpRate)
        {
            if (catchUpRate < 1.0)
            {
                return catchUpRate;
            }

            return bufferDepthMs > holdMs + VehicleCatchUpBufferExtraMs
                ? (catchUpRate < VehicleCatchUpRate ? catchUpRate : VehicleCatchUpRate)
                : 1.0;
        }

        internal static long VehicleShown(
            long shownMs,
            long fromMs,
            long nowMs,
            double holdMs,
            double dtMs,
            double catchUpRate,
            double bufferDepthMs,
            int queueCount,
            out int how)
        {
            double effectiveRate = VehicleShownRate(bufferDepthMs, holdMs, catchUpRate);
            long shown = Shown(shownMs, fromMs, nowMs, holdMs, dtMs, effectiveRate, out how);
            if (how == LimitJump && queueCount > 0 && shownMs != 0L)
            {
                long target = nowMs - (long)holdMs;
                long from = shownMs < fromMs ? fromMs : shownMs;
                long stepped = from + (long)(dtMs * effectiveRate) + 1L;
                if (stepped < target)
                {
                    shown = stepped;
                    how = Limited;
                }
            }

            return shown;
        }

        internal static double VehicleYawMaxStepDegrees(double dtMs)
        {
            if (dtMs <= 0.0 || double.IsNaN(dtMs) || double.IsInfinity(dtMs))
            {
                return 0.0;
            }

            double scaled = VehicleMaxYawDegPer33Ms * (dtMs / VehicleYawTickMs);
            return scaled > VehicleMaxYawStepCapDeg ? VehicleMaxYawStepCapDeg : scaled;
        }

        // Clamps vehicle planar (XZ) yaw step to <= 28 deg per 33 ms tick (scaled with dtMs, capped < 45 deg per step).
        internal static bool StepVehiclePlanarYaw(
            float curFx, float curFz,
            float targetFx, float targetFz,
            double dtMs,
            out float outFx, out float outFz)
        {
            double maxStepDeg = VehicleYawMaxStepDegrees(dtMs);
            if (maxStepDeg <= 0.0)
            {
                if (VehicleTravel.NormalizeHeading(curFx, curFz, out outFx, out outFz))
                {
                    return false;
                }

                outFx = targetFx;
                outFz = targetFz;
                return true;
            }

            return SettlePolicy.StepPlanarFacing(curFx, curFz, targetFx, targetFz, maxStepDeg, out outFx, out outFz);
        }

        internal static bool ComputeVehicleVelocity(
            float prevX, float prevZ, long prevMs,
            float nextX, float nextZ, long nextMs,
            out float velX, out float velZ)
        {
            velX = 0f;
            velZ = 0f;
            if (!IsValidTransformPos(prevX, 0f, prevZ) || !IsValidTransformPos(nextX, 0f, nextZ))
            {
                return false;
            }

            long spanMs = nextMs - prevMs;
            if (spanMs < 5L || spanMs > 500L)
            {
                return false;
            }

            double dtSec = spanMs / 1000.0;
            double vx = (nextX - prevX) / dtSec;
            double vz = (nextZ - prevZ) / dtSec;
            double speed = Math.Sqrt(vx * vx + vz * vz);
            if (double.IsNaN(speed) || double.IsInfinity(speed) || speed < 0.1 || speed > VehicleMaxSpeedMps)
            {
                return false;
            }

            velX = (float)vx;
            velZ = (float)vz;
            return true;
        }

        // Advances planar position during a brief dry tick (<= 120 ms) along a linearly decaying velocity vector.
        internal static bool StepVehicleDryCoast(
            float curX, float curZ,
            float velX, float velZ,
            double elapsedDryMs,
            double dtMs,
            out float nextX, out float nextZ)
        {
            nextX = curX;
            nextZ = curZ;
            if (dtMs <= 0.0 || double.IsNaN(dtMs) || double.IsInfinity(dtMs)
                || elapsedDryMs < 0.0 || elapsedDryMs >= VehicleDryCoastMaxMs)
            {
                return false;
            }

            double speedSq = (double)velX * velX + (double)velZ * velZ;
            if (double.IsNaN(speedSq) || double.IsInfinity(speedSq) || speedSq < 0.01)
            {
                return false;
            }

            double endMs = elapsedDryMs + dtMs;
            if (endMs > VehicleDryCoastMaxMs)
            {
                endMs = VehicleDryCoastMaxMs;
            }

            double stepMs = endMs - elapsedDryMs;
            if (stepMs <= 0.0)
            {
                return false;
            }

            double midMs = 0.5 * (elapsedDryMs + endMs);
            double damp = 1.0 - midMs / VehicleDryCoastMaxMs;
            if (damp <= 0.0)
            {
                return false;
            }

            double stepSec = (stepMs / 1000.0) * damp;
            double nx = curX + velX * stepSec;
            double nz = curZ + velZ * stepSec;
            if (!IsValidTransformPos((float)nx, 0f, (float)nz))
            {
                return false;
            }

            nextX = (float)nx;
            nextZ = (float)nz;
            return true;
        }
    }
}
