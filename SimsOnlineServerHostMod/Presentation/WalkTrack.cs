// C#2 ONLY. Engine-free; source-linked into DedicatedServer.Tests (Linked\WalkTrack.cs).
// NO var, NO LINQ, NO lambdas, NO auto-properties, NO engine types.
using System;

namespace SimsOnline.Presentation
{
    // walk.track (Round 1 travel experiment, 2026-11-16; internal documentation
    // section 4). The copy of a walking Sim takes its place from the server's own trajectory, not from its own route
    // follower, for as long as its own route runs: each simulator update the copy is put where the server's Sim was
    // walk.track-delay-ms ago on the stream's timeline (the Pz positions as the playout applied them), never further
    // from where it was put the update before than walk.track-max-step, and it faces the way it moves, turning at most
    // walk.track-turn-dps. The copy's route keeps running (sim.IsRouting stays true, so the scorer still reads a walk),
    // its steering and its own stop decide nothing about where the copy is. A copy that is not routing, is carried (a car
    // seat, a slot) or is in a stair climb is left alone: the tracker never moves a copy that has no route.
    //
    // Why (the decode of the recent valid failures): the copy's own route decides where it is at the boundaries of the
    // server's walk. 190512: the server's walk was stopped by an obstacle 1257.76; the copy's route walked on 0.41 m to
    // its stair slot and was put back with no route (slide and teleport). 155347: the server re-routed round an obstacle
    // 94 ms into a walk; the copy's own plan went the other way (snap turn, 0.60 m step, 0.48x pace). The follower
    // (walk.follow) cannot close that: it gives at most 1/8 of the copy's own stride, and nothing while a stop runs.
    //
    // The stream's cadence (review of b3e12add): the server publishes a Sim's place (Pz, PublishPositions) at most once
    // per observe cycle, every 250 ms (PushObserveInterval, and the recorder dump's 250 ms), not once a tick. The delay
    // must stay above that interval plus the batch jitter, or the delayed time runs past the newest point for part of
    // every cycle and the copy stands still there (100 ms: 150 ms of every 250 ms still, motion_watch stutter 5 times a
    // second). And in each cycle PublishRoutes runs before PublishPositions, so a new walk's Rs replays before that
    // batch's Pz: the newest point at the walk's start can still be from before a placement (the taxi's get-out puts the
    // copy 6.87 m from its car seat). The buffer therefore never joins points across a jump, and a new walk keeps the
    // points it continues (a mid-walk re-route) and drops the ones it does not (a get-out).
    //
    // This file is the decision only: the buffer of the server's points, one update's move and turn, and when the walk's
    // end is reached. Walks.cs applies it.
    internal enum WalkTrackAction
    {
        Off = 0,      // walk.track is 0: nothing is read, nothing moves (the build behaves as without the experiment)
        Skip = 1,     // the copy is not routing, is carried or climbs stairs: left to the game and the walk's end
        NoData = 2,   // no server point for this Sim, or a place that is not a number
        Hold = 3,     // the copy is where the server's Sim was (within DeadZone): not moved
        Move = 4,     // put the copy at (X, Z)
        GiveUp = 5    // further than walk.track-max-gap from the server's Sim: this walk is left as it is today
    }

    // What WalkTrackBuffer.Add did with a point (Walks.cs counts them).
    internal enum WalkTrackAdd
    {
        Added = 0,
        Replaced = 1,   // at or before the newest point's time (two lines in one replay batch): the newest is replaced
        Dropped = 2,    // not a number
        Jumped = 3,     // further from the newest than a walk goes (a get-out, a portal, a teleport): older points cleared
        Stood = 4,      // after a gap with no point (the server sends none while its Sim stands): a stand point put first
        Restamped = 5   // the only point (a walk's seed) was moments ago: moved back in time to the walk's pace
    }

    // What WalkTrackBuffer.StartWalk did at a new walk.
    internal enum WalkTrackStart
    {
        Seeded = 0,     // nothing buffered: the copy's place now is the first point
        Kept = 1,       // the buffered points run on from where the copy is (a re-route mid-walk): kept, no freeze
        Pruned = 2,     // the buffered points are away from the copy (from before a get-out or a placement): dropped
        Reseeded = 3    // the buffered points are old (the Sim stood): dropped, the copy's place now is the first point
    }

    internal struct WalkTrackStep
    {
        public WalkTrackAction Action;
        public float X;      // where to put the copy (Move), or the target (Hold)
        public float Z;
        public float Step;   // metres the copy moves this update from where it was put last (Move)
        public float Error;  // metres between the copy and the target before the move
    }

    // The server's points of one Sim, (ms on this client's clock, x, z), oldest first, at most Capacity.
    internal sealed class WalkTrackBuffer
    {
        public const int Capacity = 128;
        private readonly long[] mMs = new long[Capacity];
        private readonly float[] mX = new float[Capacity];
        private readonly float[] mZ = new float[Capacity];
        // The recorded facing with each point (Rm's fx, fz); NaN when the point carries none (Pz, a seed, a stand point).
        private readonly float[] mFx = new float[Capacity];
        private readonly float[] mFz = new float[Capacity];
        private int mStart;
        private int mCount;

        public int Count { get { return mCount; } }

        public long NewestMs { get { return mCount == 0 ? 0L : mMs[Index(mCount - 1)]; } }

        public float NewestX { get { return mCount == 0 ? 0f : mX[Index(mCount - 1)]; } }

        public float NewestZ { get { return mCount == 0 ? 0f : mZ[Index(mCount - 1)]; } }

        private int Index(int i)
        {
            return (mStart + i) % Capacity;
        }

        // A point at or before the newest one's time replaces the newest (two lines in one replay batch); a point that is
        // not a number is dropped. A point further from the newest than a walk goes in the time between them (over
        // WalkTrack.JumpMetres and over WalkTrack.JumpSpeed) clears the older points first, so a target never lies on the
        // line across a get-out or a portal. A point after a gap over WalkTrack.StaleMs (the server sends none while its
        // Sim stands) gets a stand point before it, at the newest place, so the walk starts from there at the walk's pace
        // and not on a slow line from the start of the stand. A walk's seed (the only point) a moment before is moved
        // back in time the same way.
        public WalkTrackAdd Add(long ms, float x, float z)
        {
            return Add(ms, x, z, float.NaN, float.NaN);
        }

        // The same with the record's facing at the point (NaN, NaN: none).
        public WalkTrackAdd Add(long ms, float x, float z, float fx, float fz)
        {
            if (float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z))
            {
                return WalkTrackAdd.Dropped;
            }

            WalkTrackAdd result = WalkTrackAdd.Added;
            if (mCount > 0)
            {
                int last = Index(mCount - 1);
                float dx = x - mX[last];
                float dz = z - mZ[last];
                float d = (float)Math.Sqrt(dx * dx + dz * dz);
                long dt = ms - mMs[last];
                if (d > WalkTrack.JumpMetres && (dt <= 0L || d / (dt / 1000f) > WalkTrack.JumpSpeed))
                {
                    Clear();
                    Append(ms, x, z, fx, fz);
                    return WalkTrackAdd.Jumped;
                }

                if (mCount == 1 && dt < WalkTrack.SeedRestampMs && d > WalkTrack.DeadZone)
                {
                    // The walk's seed (the copy's place at Rs) and the same batch's Pz: the server's Sim already walked
                    // d since its walk began, so the seed is put that walk's time earlier and the line is walked at pace.
                    mMs[last] = ms - WalkTrack.LeadMs(d);
                    Append(ms, x, z, fx, fz);
                    return WalkTrackAdd.Restamped;
                }

                if (dt <= 0L)
                {
                    mX[last] = x;
                    mZ[last] = z;
                    mFx[last] = fx;
                    mFz[last] = fz;
                    return WalkTrackAdd.Replaced;
                }

                if (dt > WalkTrack.StaleMs)
                {
                    if (d > WalkTrack.JumpMetres)
                    {
                        Clear(); // stood, then somewhere else: nothing to walk between
                        Append(ms, x, z, fx, fz);
                        return WalkTrackAdd.Jumped;
                    }

                    if (d > WalkTrack.DeadZone)
                    {
                        Append(ms - WalkTrack.LeadMs(d), mX[last], mZ[last], mFx[last], mFz[last]);
                        result = WalkTrackAdd.Stood;
                    }
                }
            }

            Append(ms, x, z, fx, fz);
            return result;
        }

        private void Append(long ms, float x, float z)
        {
            Append(ms, x, z, float.NaN, float.NaN);
        }

        private void Append(long ms, float x, float z, float fx, float fz)
        {
            if (mCount == Capacity)
            {
                mStart = (mStart + 1) % Capacity;
                mCount--;
            }

            int at = Index(mCount);
            mMs[at] = ms;
            mX[at] = x;
            mZ[at] = z;
            mFx[at] = fx;
            mFz[at] = fz;
            mCount++;
        }

        public void Clear()
        {
            mStart = 0;
            mCount = 0;
        }

        // A new walk of the server's (Rs), the copy at (x, z) now. Rs replays before the same batch's Pz, so the newest
        // point can be from before a placement the copy already got (the taxi's get-out, 6.87 m from the car seat): when
        // neither the delayed target nor the newest point is within WalkTrack.ContinuityMetres of the copy, the points go
        // and the copy's place is the first point (the batch's Pz then replaces or follows it). Points that run on from
        // the copy (a re-route mid-walk, 155347) are kept, so the delayed target does not stall. Old points (a stand) go
        // too: the walk starts from where the copy stands.
        public WalkTrackStart StartWalk(long nowMs, float delayMs, float x, float z)
        {
            if (float.IsNaN(x) || float.IsNaN(z) || float.IsInfinity(x) || float.IsInfinity(z))
            {
                Clear();
                return WalkTrackStart.Pruned;
            }

            if (mCount == 0)
            {
                Append(nowMs, x, z);
                return WalkTrackStart.Seeded;
            }

            long delay = WalkTrack.DelayOf(delayMs);
            float tx;
            float tz;
            At(nowMs - delay, out tx, out tz);
            float near = Math.Min(WalkTrack.Distance(x, z, tx, tz), WalkTrack.Distance(x, z, NewestX, NewestZ));
            if (near > WalkTrack.ContinuityMetres)
            {
                Clear();
                Append(nowMs, x, z);
                return WalkTrackStart.Pruned;
            }

            if (nowMs - NewestMs > WalkTrack.StaleMs)
            {
                Clear();
                Append(nowMs, x, z);
                return WalkTrackStart.Reseeded;
            }

            return WalkTrackStart.Kept;
        }

        // A new walk keeps only the newest point (kept for callers and tests from b3e12add).
        public void KeepNewest()
        {
            if (mCount <= 1)
            {
                return;
            }

            int last = Index(mCount - 1);
            long ms = mMs[last];
            float x = mX[last];
            float z = mZ[last];
            float fx = mFx[last];
            float fz = mFz[last];
            Clear();
            Append(ms, x, z, fx, fz);
        }

        // The server's Sim at ms: between two points, on the straight line between them by time; before the oldest,
        // the oldest; after the newest, the newest (the server sends no point while its Sim stands).
        public bool At(long ms, out float x, out float z)
        {
            x = 0f;
            z = 0f;
            if (mCount == 0)
            {
                return false;
            }

            int first = Index(0);
            if (ms <= mMs[first])
            {
                x = mX[first];
                z = mZ[first];
                return true;
            }

            int newest = Index(mCount - 1);
            if (ms >= mMs[newest])
            {
                x = mX[newest];
                z = mZ[newest];
                return true;
            }

            for (int i = mCount - 1; i > 0; i--)
            {
                int b = Index(i);
                int a = Index(i - 1);
                if (mMs[a] <= ms && ms <= mMs[b])
                {
                    long span = mMs[b] - mMs[a];
                    float t = span <= 0L ? 1f : (float)(ms - mMs[a]) / (float)span;
                    x = mX[a] + (mX[b] - mX[a]) * t;
                    z = mZ[a] + (mZ[b] - mZ[a]) * t;
                    return true;
                }
            }

            x = mX[newest];
            z = mZ[newest];
            return true;
        }

        // The server's Sim's facing at ms: the record's facing of the newest point at or before ms that carries one
        // (points come a simulator update apart, so no blend). False when no such point is buffered.
        public bool FacingAt(long ms, out float fx, out float fz)
        {
            fx = 0f;
            fz = 0f;
            for (int i = mCount - 1; i >= 0; i--)
            {
                int at = Index(i);
                if (mMs[at] <= ms && !float.IsNaN(mFx[at]) && !float.IsNaN(mFz[at]))
                {
                    fx = mFx[at];
                    fz = mFz[at];
                    return true;
                }
            }

            return false;
        }
    }

    internal static class WalkTrack
    {
        // Closer than this the copy is where the server's Sim was: not moved (a stand, rounding).
        public const float DeadZone = 0.005f;
        // A tick's move never reaches the scorer's teleport floor (scripts/motion_watch.py: over 0.25 m and 6 m/s).
        public const float StepCeiling = 0.24f;
        public const float DefaultMaxStep = 0.18f;
        public const float DefaultMaxGap = 3f;
        // The server's Pz cadence (PublishPositions once per 250 ms observe cycle) plus batch jitter and a tick: under
        // 250 + 2 x 30 + 33 the copy stands still at the newest point for part of every cycle (stutter).
        public const float PublishIntervalMs = 250f;
        public const float DefaultDelayMs = 350f;
        // A turn of at most this many degrees a second: 30 degrees in 100 ms, under the scorer's snap turn (45 in one
        // update under 100 ms) with a 1.5x margin.
        public const float DefaultTurnDps = 300f;
        public const float TurnDtCapMs = 100f;
        // A move this short gives no direction to face (rounding, a stand).
        public const float TurnFloor = 0.01f;
        // Buffer continuity: no walk or run covers JumpMetres at over JumpSpeed (6 m/s, the scorer's teleport speed).
        public const float JumpMetres = 1.5f;
        public const float JumpSpeed = 6f;
        // No point for this long: the server's Sim stood (the server sends no point while its Sim stands).
        public const long StaleMs = 750L;
        // A walk's seed this recent when the first point comes is moved back to the walk's pace.
        public const long SeedRestampMs = 100L;
        public const float NominalSpeed = 1.8f; // Walk: about 6 cm a tick
        // A new walk keeps the buffered points if the copy is this close to the delayed target or the newest point.
        public const float ContinuityMetres = 1f;
        // The walk's end (the server's Re): drained when the delayed time is past the newest point and the copy is this
        // close to it; the tracker then stops the copy's route. Not drained within walk.track-delay-ms + this: stopped
        // anyway (the walk's end places what is left).
        public const float EndTolerance = 0.02f;
        public const float DefaultDrainGraceMs = 1000f;
        public const float OutOfWorldCoordFloor = -10000f;
        public const long MaxStartLeadMs = 5000L;
        public const int MaxStartLeadLoops = 300;
        public const int MaxPendingRoutePasses = 32;

        public static bool IsFiniteNumber(float value)
        {
            return !float.IsNaN(value) && !float.IsInfinity(value);
        }

        public static bool IsValidWorldPoint(float x, float y, float z)
        {
            return IsFiniteNumber(x) && IsFiniteNumber(y) && IsFiniteNumber(z)
                && x > OutOfWorldCoordFloor && y > OutOfWorldCoordFloor && z > OutOfWorldCoordFloor;
        }

        // True when a walk-end snap would disturb a chair/object posture transition or emit a sub-deadband slot jump.
        public static bool ShouldSkipWalkEndSnap(float off, float snapDistance, float deadband, float postureSnapDistance,
            bool hasDestSlot, bool onObject, bool postureClip, bool recentlyPostured, bool serverStanding, bool copyStanding)
        {
            if (!IsFiniteNumber(off) || off <= snapDistance)
            {
                return true;
            }

            if (onObject && off <= postureSnapDistance)
            {
                return true;
            }

            if (postureClip || (!serverStanding && recentlyPostured))
            {
                return true;
            }

            if (!copyStanding && off <= postureSnapDistance)
            {
                return true;
            }

            return hasDestSlot && off <= deadband;
        }

        // True when a non-walk reconcile placement would emit a sub-deadband jump or snap mid-posture/chair clip.
        public static bool ShouldSkipReconcilePlace(float off, float deadband, float postureSnapDistance,
            bool onObject, bool postureClip, bool recentlyPostured, bool serverStanding, bool copyStanding)
        {
            if (!IsFiniteNumber(off) || off <= deadband)
            {
                return true;
            }

            if (onObject && off <= postureSnapDistance)
            {
                return true;
            }

            if (postureClip || (!serverStanding && recentlyPostured))
            {
                return true;
            }

            return !copyStanding && off <= postureSnapDistance;
        }

        // True when SettleMirror should not snap root position (e.g. copy still seated/postured within postureSnapDistance).
        public static bool ShouldSkipSettlePlace(float off, float postureSnapDistance,
            bool onObject, bool postureClip, bool recentlyPostured, bool serverStanding, bool copyStanding)
        {
            if (!IsFiniteNumber(off))
            {
                return true;
            }

            if (onObject && off <= postureSnapDistance)
            {
                return true;
            }

            if (postureClip || (!serverStanding && recentlyPostured))
            {
                return true;
            }

            return !copyStanding && off <= postureSnapDistance;
        }

        // Bounds the start-lead sleep loop on the simulator thread so clock skew or huge tunables cannot spin unboundedly.
        public static bool ShouldContinueLeadWait(long elapsedSinceReceivedMs, long startLeadMs, long waitedMs, int loops)
        {
            if (startLeadMs <= 0L || loops >= MaxStartLeadLoops)
            {
                return false;
            }

            long cap = startLeadMs > MaxStartLeadMs ? MaxStartLeadMs : startLeadMs;
            if (waitedMs < 0L || waitedMs >= cap)
            {
                return false;
            }

            return elapsedSinceReceivedMs >= 0L && elapsedSinceReceivedMs < cap;
        }

        public static bool On(double tunable)
        {
            return tunable >= 1.0;
        }

        // walk.track 2: tracking, and the copy's root motion off while the tracker plays a recorded walk (the walk window,
        // SimLink's RootMotion; dev-docs walking-copy-root-motion-switch-2026-12-05). The copy then faces the record.
        public static bool SwitchOn(double tunable)
        {
            return tunable >= 2.0;
        }

        public static long DelayOf(float delayMs)
        {
            return float.IsNaN(delayMs) || float.IsInfinity(delayMs) || delayMs < 0f ? 0L : (long)delayMs;
        }

        public static float Distance(float ax, float az, float bx, float bz)
        {
            float dx = ax - bx;
            float dz = az - bz;
            return (float)Math.Sqrt(dx * dx + dz * dz);
        }

        // How long before a point its stand point (or a moved seed) is: the time to walk there at NominalSpeed, at least
        // a tick, at most one publish interval.
        public static long LeadMs(float metres)
        {
            float ms = metres / NominalSpeed * 1000f;
            if (ms < 33f) ms = 33f;
            if (ms > PublishIntervalMs) ms = PublishIntervalMs;
            return (long)ms;
        }

        // The update's move. prevX/prevZ: where the tracker put the copy last update (hasPrev false at a walk's first
        // update: the copy's place now counts). The move is bounded around that place, so the game's own step this
        // update and the tracker's together stay under maxStep (clamped to StepCeiling). The give-up gap is measured from
        // that place too, so the game's own route moving the copy between two updates never ends the tracking.
        public static WalkTrackStep Decide(double tunable, bool routing, bool carried, bool climbing, WalkTrackBuffer buffer,
            long nowMs, float delayMs, float copyX, float copyZ, bool hasPrev, float prevX, float prevZ, float maxStep, float maxGap)
        {
            WalkTrackStep result = new WalkTrackStep();
            result.Action = WalkTrackAction.Off;
            if (!On(tunable))
            {
                return result;
            }

            if (!routing || carried || climbing)
            {
                result.Action = WalkTrackAction.Skip;
                return result;
            }

            float tx;
            float tz;
            if (buffer == null || float.IsNaN(copyX) || float.IsNaN(copyZ)
                || float.IsInfinity(copyX) || float.IsInfinity(copyZ)
                || !buffer.At(nowMs - DelayOf(delayMs), out tx, out tz))
            {
                result.Action = WalkTrackAction.NoData;
                return result;
            }

            bool usePrev = hasPrev && !float.IsNaN(prevX) && !float.IsNaN(prevZ)
                && !float.IsInfinity(prevX) && !float.IsInfinity(prevZ);
            float fromX = usePrev ? prevX : copyX;
            float fromZ = usePrev ? prevZ : copyZ;
            float error = Distance(tx, tz, copyX, copyZ);
            result.X = tx;
            result.Z = tz;
            result.Error = error;
            float gap = float.IsNaN(maxGap) || float.IsInfinity(maxGap) || maxGap <= 0f ? DefaultMaxGap : maxGap;
            if (Math.Min(error, Distance(tx, tz, fromX, fromZ)) > gap)
            {
                result.Action = WalkTrackAction.GiveUp;
                return result;
            }

            if (error < DeadZone)
            {
                result.Action = WalkTrackAction.Hold;
                return result;
            }

            float limit = float.IsNaN(maxStep) || float.IsInfinity(maxStep) || maxStep <= 0f ? DefaultMaxStep : Math.Min(maxStep, StepCeiling);
            float wx = tx - fromX;
            float wz = tz - fromZ;
            float want = (float)Math.Sqrt(wx * wx + wz * wz);
            float px = tx;
            float pz = tz;
            if (want > limit)
            {
                px = fromX + wx * (limit / want);
                pz = fromZ + wz * (limit / want);
            }

            result.Action = WalkTrackAction.Move;
            result.X = px;
            result.Z = pz;
            result.Step = Distance(px, pz, fromX, fromZ);
            return result;
        }

        // The facing after a move of (moveX, moveZ) from facing (fx, fz), dtMs after the last turn: toward the move, at
        // most turnDps degrees a second (dtMs capped at TurnDtCapMs, so one update never turns more than turnDps / 10). A
        // move under TurnFloor, or a facing that is not a unit direction on the ground, keeps (fx, fz) and returns false.
        // Headings as the scorer reads them: atan2(fx, fz).
        public static bool Turn(float fx, float fz, float moveX, float moveZ, float dtMs, float turnDps, out float outX, out float outZ)
        {
            outX = fx;
            outZ = fz;
            float move = (float)Math.Sqrt(moveX * moveX + moveZ * moveZ);
            float len = (float)Math.Sqrt(fx * fx + fz * fz);
            if (!IsFiniteNumber(move) || move < TurnFloor || !IsFiniteNumber(len) || len < 0.1f)
            {
                return false;
            }

            double from = Math.Atan2(fx, fz);
            double want = Math.Atan2(moveX, moveZ);
            double diff = want - from;
            while (diff > Math.PI) diff -= 2.0 * Math.PI;
            while (diff < -Math.PI) diff += 2.0 * Math.PI;
            float rate = float.IsNaN(turnDps) || turnDps <= 0f ? DefaultTurnDps : turnDps;
            float dt = float.IsNaN(dtMs) || dtMs < 0f ? 0f : Math.Min(dtMs, TurnDtCapMs);
            double most = rate * (dt / 1000.0) * Math.PI / 180.0;
            if (diff > most) diff = most;
            if (diff < -most) diff = -most;
            if (Math.Abs(diff) < 1e-6)
            {
                return false;
            }

            double heading = from + diff;
            outX = (float)Math.Sin(heading);
            outZ = (float)Math.Cos(heading);
            return true;
        }

        // The degrees between two facings (0..180).
        public static float TurnDegrees(float ax, float az, float bx, float bz)
        {
            if (!IsFiniteNumber(ax) || !IsFiniteNumber(az) || !IsFiniteNumber(bx) || !IsFiniteNumber(bz))
            {
                return 0f;
            }

            double d = Math.Atan2(bx, bz) - Math.Atan2(ax, az);
            while (d > Math.PI) d -= 2.0 * Math.PI;
            while (d < -Math.PI) d += 2.0 * Math.PI;
            return (float)(Math.Abs(d) * 180.0 / Math.PI);
        }

        // After the server's walk ended (Re): the copy has reached the end of the server's trajectory. The delayed time is
        // past the newest point (no more of the walk to play) and the copy is within EndTolerance of it.
        public static bool Drained(WalkTrackBuffer buffer, long nowMs, float delayMs, float copyX, float copyZ)
        {
            if (buffer == null || buffer.Count == 0)
            {
                return true; // nothing to play: the walk's end places the copy
            }

            return nowMs - DelayOf(delayMs) >= buffer.NewestMs && Distance(copyX, copyZ, buffer.NewestX, buffer.NewestZ) <= EndTolerance;
        }

        // The server's route follower ended the walk at (endX, endZ) at endMs on this client's timeline (Re, the IWorld
        // seam): the copy's walk ends when the delayed time has come to that moment and the tracker has put the copy on
        // that point. Both are the record's: no distance tolerance beyond DeadZone and no wait.
        public static bool AtRecordedEnd(long nowMs, float delayMs, long endMs, float copyX, float copyZ, float endX, float endZ)
        {
            if (float.IsNaN(copyX) || float.IsNaN(copyZ) || float.IsNaN(endX) || float.IsNaN(endZ))
            {
                return false;
            }

            return nowMs - DelayOf(delayMs) >= endMs && Distance(copyX, copyZ, endX, endZ) <= DeadZone;
        }

        // A facing the record carries: a direction on the ground (the recorder sends 0,0 when it could not read one).
        public static bool IsGroundDirection(float fx, float fz)
        {
            if (!IsFiniteNumber(fx) || !IsFiniteNumber(fz))
            {
                return false;
            }

            float length = (float)Math.Sqrt(fx * fx + fz * fz);
            return length > 0.5f && length < 1.5f;
        }

        // The drain's bound: the server's walk ended endedMs ago and the copy has not reached its end within the delay
        // and graceMs: its route is stopped anyway (a route never hangs on the tracker).
        public static bool DrainOverdue(long sinceEndMs, float delayMs, float graceMs)
        {
            float grace = float.IsNaN(graceMs) || graceMs < 0f ? DefaultDrainGraceMs : graceMs;
            return sinceEndMs > DelayOf(delayMs) + (long)grace;
        }
    }
}
