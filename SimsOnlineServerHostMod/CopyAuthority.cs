// C#2 ONLY. This file is compiled two ways and must stay valid under BOTH:
//   1. The Sims 3 script mod, by csc.exe 2.0 (top-level *.cs glob over this directory: keep it in the mod ROOT).
//   2. The .NET 8 test project (DedicatedServer.Tests), source-linked via <Compile Include="..">.
// Therefore: NO var, NO LINQ, NO lambdas, NO C#3+ syntax, NO engine types, NO System.IO.
using System;
using System.Collections.Generic;
using System.Globalization;

namespace SimsOnlineServerHost
{
    // What a copy walk does next (internal documentation, piece 6, part 2). Turn: a turn in place to the server's
    // facing. Lay: the server's waypoints laid as one custom path. Typed: the typed paths laid path by path. Slot: a slot
    // plan to the server's destination object (a search). Corner: a plan to the first waypoint, the rest appended (a
    // search). Own: the copy's own plan to the goal (a search). Straight: a laid straight line to the mirror's target.
    // Rails: no native walk; each Pz places the copy until the walk's Rx. Place: one placement at the mirror's target.
    // None: nothing (the copy stands).
    public enum CopyPlan
    {
        None = 0,
        Turn = 1,
        Lay = 2,
        Typed = 3,
        Slot = 4,
        Corner = 5,
        Own = 6,
        Straight = 7,
        Rails = 8,
        Place = 9
    }

    // The facts of one copy walk at its start, from the walk's Rs and what this client has.
    public sealed class CopyWalk
    {
        public ulong Handle;          // the server's walk handle (Rs field 16); a newer one replaces a rails walk
        public bool TurnOnly;         // the mirror's facing correction: a turn in place
        public bool Mirror;           // the mirror's correction walk (StartMirrorWalk, 0.5-6 m)
        public bool HasWaypoints;     // field 9 was sent
        public bool WaypointsOnGoal = true; // the waypoints end within the goal tolerance
        public bool HasTypedPaths;    // field 17 was sent
        public bool SlotTarget;       // the destination is an object's slot, found here, not a Sim
        public string NoPathWhy;      // the server's reason no path was sent, when known; null: none known
    }

    // Bounds written before the arm runs (user answer 3, 2026-11-19): following the server's route becomes the default
    // only if the fallbacks stay inside these. FallbackPct below 0 is unset: the report's verdict is then "unset".
    public sealed class CopyAuthorityLimits
    {
        public int FallbackPct = -1;   // the share of the arm's walks (percent, rounded up) that may end on a fallback
        public int SearchesOverSlots;  // copy searches allowed beyond one per slot walk (user answer 2)
    }

    // Client side: the authority boundary's decision, one record per copy walk, and the authority= report. Pure: the
    // caller tries each plan this returns, says whether it took (Took) or was refused (Refused, which gives the next),
    // and does every native thing itself. It never wakes, cancels or completes a native task: a rails walk starts none.
    //
    // Today's order (the arm off, walk.own-search 1): turn; lay (walk.lay-path 1+, not to an object's slot below level
    // 2); typed (level 3, not to a slot); slot; corner; own; a refused own plan leaves the copy standing
    // (own-plan-failed:<result>). The arm (walk.own-search 0, user answers 1 and 2): one plan per walk, then its named
    // fallback: waypoints are laid (lay-refused), typed paths laid (typed:<why>), a slot walk keeps the slot plan as the
    // one counted search (slot:<why>), a mirror walk is laid straight (mirror-place, then one placement), no path is
    // rails at once (no-path:<server why>); every fallback but the mirror's and a turn's is rails for that walk. A walk
    // that fails within a tick goes on rails once (fast-fail:<exit>).
    //
    // The counters are kept per arm setting, so arm-off and arm-on rides on one boot report apart. As an ISessionOwned
    // its Drop forgets every walk; the totals stay, so the report never moves backwards.
    // Unit tests: DedicatedServer.Tests/CopyAuthorityTests.cs.
    public sealed class CopyAuthority : ISessionOwned
    {
        private sealed class WalkState
        {
            internal ulong Handle;
            internal CopyPlan[] Steps;
            internal int At;
            internal CopyPlan Plan;
            internal bool ArmOn;
            internal CopyWalk Walk;
            internal bool Rails;
            internal bool FastFailed;
            internal string Fallback;
        }

        private sealed class Counts
        {
            internal long Walks;
            internal long Laid;
            internal long Typed;
            internal long Straight;
            internal long Slot;
            internal long SlotTries;
            internal long Corner;
            internal long Own;
            internal long Turn;
            internal long Rails;
            internal long FallbackWalks;
            internal long Replaced;
            internal long Reactions;
            internal long Searches;       // census searches on this setting's earlier spans
            internal readonly Dictionary<string, long> Fallbacks = new Dictionary<string, long>();
            internal string Worst = "-";
            internal double WorstM = -1.0;
        }

        private static readonly CopyPlan[] NoSteps = new CopyPlan[0];

        private readonly Dictionary<ulong, WalkState> mWalks = new Dictionary<ulong, WalkState>();
        private readonly Counts[] mCounts = new Counts[] { new Counts(), new Counts() };
        private CopyAuthorityLimits mLimits = new CopyAuthorityLimits();
        private CopyWatched mWatched;
        private CopyNote mNote;
        private bool mArm;
        private int mLayLevel;
        private int mGeneration;
        private long mSpanStart;      // the census search count when the current setting's span began
        private long mLastSearches;   // the census search count the last Report saw

        // The arm (walk.own-search 0): true takes the server's route or rails; false keeps today's order. Setting it
        // without the census count starts the new span at the count the last Report saw; SetArm is exact.
        public bool Arm
        {
            get { return mArm; }
            set { SetArm(value, mLastSearches); }
        }

        // Sets the arm; searchesNow is PlanCensus's copy-walk search count now, so each setting's searches report apart.
        public void SetArm(bool arm, long searchesNow)
        {
            if (arm == mArm)
            {
                return;
            }

            Of(mArm).Searches += Math.Max(0L, searchesNow - mSpanStart);
            mSpanStart = searchesNow;
            mLastSearches = searchesNow;
            mArm = arm;
        }

        // walk.lay-path, read by today's order (the arm lays at every level).
        public int LayLevel
        {
            get { return mLayLevel; }
            set { mLayLevel = value; }
        }

        public CopyAuthorityLimits Limits
        {
            get { return mLimits; }
            set { mLimits = value ?? new CopyAuthorityLimits(); }
        }

        internal int Generation
        {
            get { return mGeneration; }
        }

        // The motion watch's notes ("authority <kind> ..."). Null: none.
        internal void Watch(CopyWatched watched, CopyNote note)
        {
            mWatched = watched;
            mNote = note;
        }

        // ---- The decision ------------------------------------------------------------------------------------------

        // A new walk on copy sim: its first plan. A newer handle replaces the copy's walk (a rails walk too). A walk with
        // no plan to try gives its fallback at once (the arm's no-path: Rails).
        public CopyPlan Choose(ulong sim, CopyWalk walk)
        {
            if (walk == null)
            {
                return CopyPlan.None;
            }

            Counts counts = Of(mArm);
            WalkState old;
            if (mWalks.TryGetValue(sim, out old) && old.Rails && old.Handle != walk.Handle)
            {
                counts.Replaced++;
                Say(sim, "authority rails replaced by a newer walk");
            }

            WalkState state = new WalkState();
            state.Handle = walk.Handle;
            state.Walk = walk;
            state.ArmOn = mArm;
            state.Steps = mArm ? ArmSteps(walk) : TodaySteps(walk, mLayLevel);
            mWalks[sim] = state;
            counts.Walks++;
            for (int i = 0; i < state.Steps.Length; i++)
            {
                if (state.Steps[i] == CopyPlan.Slot && mArm)
                {
                    counts.SlotTries++;
                }
            }

            if (state.Steps.Length == 0)
            {
                return Fall(sim, state, null);
            }

            state.Plan = state.Steps[0];
            return state.Plan;
        }

        // The current plan was refused (why: the refusal, as the walk code names it): the next plan, or the fallback.
        public CopyPlan Refused(ulong sim, string why)
        {
            WalkState state;
            if (!mWalks.TryGetValue(sim, out state) || state.Fallback != null || state.At >= state.Steps.Length)
            {
                return CopyPlan.None;
            }

            state.At++;
            if (state.At < state.Steps.Length)
            {
                state.Plan = state.Steps[state.At];
                return state.Plan;
            }

            return Fall(sim, state, why);
        }

        // The current plan took: the copy walks it.
        public void Took(ulong sim)
        {
            WalkState state;
            if (!mWalks.TryGetValue(sim, out state))
            {
                return;
            }

            Counts counts = Of(state.ArmOn);
            switch (state.Plan)
            {
                case CopyPlan.Lay:
                    counts.Laid++;
                    break;
                case CopyPlan.Typed:
                    counts.Typed++;
                    break;
                case CopyPlan.Straight:
                    counts.Straight++;
                    break;
                case CopyPlan.Slot:
                    counts.Slot++;
                    break;
                case CopyPlan.Corner:
                    counts.Corner++;
                    break;
                case CopyPlan.Own:
                    counts.Own++;
                    break;
                case CopyPlan.Turn:
                    counts.Turn++;
                    break;
            }
        }

        // The plan the copy's current walk is on; None when it has none.
        public CopyPlan Current(ulong sim)
        {
            WalkState state;
            return mWalks.TryGetValue(sim, out state) ? state.Plan : CopyPlan.None;
        }

        // The current walk's fallback kind (null: none).
        public string FallbackOf(ulong sim)
        {
            WalkState state;
            return mWalks.TryGetValue(sim, out state) ? state.Fallback : null;
        }

        // The copy's walk failed within one tick (exit: its exit reason): true when it goes on rails for the rest of the
        // walk (the arm, once per walk), false when it waits for the walk end as today.
        public bool FastFail(ulong sim, string exit)
        {
            WalkState state;
            if (!mWalks.TryGetValue(sim, out state) || !state.ArmOn || state.FastFailed || state.Rails)
            {
                return false;
            }

            state.FastFailed = true;
            Counts counts = Of(state.ArmOn);
            string kind = "fast-fail:" + Why(exit);
            if (state.Fallback == null)
            {
                counts.FallbackWalks++;
            }

            state.Fallback = kind;
            Bump(counts.Fallbacks, kind);
            ToRails(sim, state, counts);
            Say(sim, "authority " + kind + " rails for the rest of the walk");
            return true;
        }

        // Whether each Pz places the copy now (its walk is on rails).
        public bool OnRails(ulong sim)
        {
            WalkState state;
            return mWalks.TryGetValue(sim, out state) && state.Rails;
        }

        // The walk with handle ended (its Rx); endOffM is how far the copy was from the Rx end. True when it was a rails
        // walk: the caller places the copy at the Rx end. An Rx for an older handle ends nothing.
        public bool Ended(ulong sim, ulong handle, double endOffM)
        {
            WalkState state;
            if (!mWalks.TryGetValue(sim, out state) || state.Handle != handle)
            {
                return false;
            }

            mWalks.Remove(sim);
            Counts counts = Of(state.ArmOn);
            if (state.Fallback != null && endOffM > counts.WorstM)
            {
                counts.WorstM = endOffM;
                counts.Worst = sim.ToString(CultureInfo.InvariantCulture) + "@" + state.Fallback + ":" + F2(endOffM);
            }

            return state.Rails;
        }

        // A rails placement's hold: null to place, else the attachment hold's why (a Pz deferred as today). Rails never
        // places a copy that is attached, fenced or has runs out (piece 5's hold owns it).
        public static string RailsHold(bool fence, bool fault, bool runs, bool parented)
        {
            return AttachmentHold.Decide(fence, fault, runs, parented, 0uL, null, false, 0uL, null);
        }

        // The copy reacted to an obstacle on its own (the route interrupt): counted, not prevented.
        public void NoteReaction(ulong sim)
        {
            WalkState state;
            bool armOn = mWalks.TryGetValue(sim, out state) ? state.ArmOn : mArm;
            Of(armOn).Reactions++;
            Say(sim, "authority own-reaction");
        }

        // ---- Plans ---------------------------------------------------------------------------------------------------

        // Today's RunClientRoutes order (Walks.cs), case by case.
        internal static CopyPlan[] TodaySteps(CopyWalk walk, int layLevel)
        {
            if (walk.TurnOnly)
            {
                return new CopyPlan[] { CopyPlan.Turn };
            }

            List<CopyPlan> steps = new List<CopyPlan>();
            bool waypoints = walk.HasWaypoints && walk.WaypointsOnGoal;
            if (layLevel > 0 && waypoints && (layLevel >= 2 || !walk.SlotTarget))
            {
                steps.Add(CopyPlan.Lay);
            }

            if (layLevel >= 3 && walk.HasTypedPaths && !walk.SlotTarget)
            {
                steps.Add(CopyPlan.Typed);
            }

            if (walk.SlotTarget)
            {
                steps.Add(CopyPlan.Slot);
            }

            if (waypoints)
            {
                steps.Add(CopyPlan.Corner);
            }

            steps.Add(CopyPlan.Own);
            return steps.ToArray();
        }

        // The arm: one plan per walk, no search but a slot walk's slot plan.
        internal static CopyPlan[] ArmSteps(CopyWalk walk)
        {
            if (walk.TurnOnly)
            {
                return new CopyPlan[] { CopyPlan.Turn };
            }

            if (walk.Mirror)
            {
                return new CopyPlan[] { CopyPlan.Straight };
            }

            if (walk.SlotTarget)
            {
                return new CopyPlan[] { CopyPlan.Slot };
            }

            if (walk.HasWaypoints && walk.WaypointsOnGoal)
            {
                return new CopyPlan[] { CopyPlan.Lay };
            }

            if (walk.HasTypedPaths)
            {
                return new CopyPlan[] { CopyPlan.Typed };
            }

            return NoSteps;
        }

        // Every step refused (why: the last refusal; null when there was no step): the fallback, named and counted.
        private CopyPlan Fall(ulong sim, WalkState state, string why)
        {
            Counts counts = Of(state.ArmOn);
            CopyPlan last = state.Steps.Length > 0 ? state.Steps[state.Steps.Length - 1] : CopyPlan.None;
            string kind;
            CopyPlan next;
            if (!state.ArmOn)
            {
                kind = last == CopyPlan.Turn ? "turn:" + Why(why) : "own-plan-failed:" + Why(why);
                next = CopyPlan.None;
            }
            else
            {
                switch (last)
                {
                    case CopyPlan.Turn:
                        kind = "turn:" + Why(why);
                        next = CopyPlan.None;
                        break;
                    case CopyPlan.Straight:
                        kind = "mirror-place";
                        next = CopyPlan.Place;
                        break;
                    case CopyPlan.Lay:
                        kind = "lay-refused";
                        next = CopyPlan.Rails;
                        break;
                    case CopyPlan.Typed:
                        kind = "typed:" + Why(why);
                        next = CopyPlan.Rails;
                        break;
                    case CopyPlan.Slot:
                        kind = "slot:" + Why(why);
                        next = CopyPlan.Rails;
                        break;
                    default:
                        string server = state.Walk.HasWaypoints && !state.Walk.WaypointsOnGoal ? "off-goal" : Why(state.Walk.NoPathWhy);
                        kind = "no-path:" + server;
                        next = CopyPlan.Rails;
                        break;
                }
            }

            state.Fallback = kind;
            state.Plan = next;
            counts.FallbackWalks++;
            Bump(counts.Fallbacks, kind);
            if (next == CopyPlan.Rails)
            {
                ToRails(sim, state, counts);
            }

            Say(sim, "authority " + kind + (next == CopyPlan.Rails ? " rails for this walk" : next == CopyPlan.Place ? " placed" : " stands"));
            return next;
        }

        private static void ToRails(ulong sim, WalkState state, Counts counts)
        {
            if (!state.Rails)
            {
                state.Rails = true;
                state.Plan = CopyPlan.Rails;
                counts.Rails++;
            }
        }

        // ---- Report --------------------------------------------------------------------------------------------------

        // The walk report's authority= body (no ';', '|', ',' or '='), for the current arm setting:
        // arm:0|1/walks:n/laid:n+typed:n+straight:n/planned:slot:n+corner:n+own:n+turn:n/rails:n/replaced:n/
        // fallback:<kind>:n+.../searches:n/replans:n/ownReactions:n/tails:n/portalSteps:n/snaps:<context>:n+.../
        // bound:fallbacks:n+walks:n+pct:n+limit:n+searches:n+allowed:n+verdict:in|out|unset|off/worst:<sim>@<kind>:<m>
        // searches is PlanCensus's copy-walk plan entries other than replans (totalSearches the census count as given;
        // searches the current setting's share); replans, tails, portalSteps and snaps (CopyReconcile.SnapTally) are the
        // sources' totals as given. The bound (user answer 3): at most limit percent of the arm's walks on a fallback,
        // and no more searches than one per slot walk plus SearchesOverSlots; "unset" until the limit is written, "off"
        // with the arm off. A list entry is name:n, n its last ':' token; an empty list is "-".
        public string Report(long totalSearches, long replans, long tails, long portalSteps, string snaps)
        {
            mLastSearches = totalSearches;
            CultureInfo c = CultureInfo.InvariantCulture;
            Counts counts = Of(mArm);
            long searches = counts.Searches + Math.Max(0L, totalSearches - mSpanStart);
            long pct = counts.Walks == 0L ? 0L : (counts.FallbackWalks * 100L + counts.Walks - 1L) / counts.Walks;
            long allowed = counts.SlotTries + mLimits.SearchesOverSlots;
            string verdict;
            if (mLimits.FallbackPct < 0)
            {
                verdict = "unset";
            }
            else if (!mArm)
            {
                verdict = "off";
            }
            else
            {
                verdict = pct <= mLimits.FallbackPct && searches <= allowed ? "in" : "out";
            }

            return "arm:" + (mArm ? "1" : "0") + "/walks:" + counts.Walks.ToString(c) + "/laid:" + counts.Laid.ToString(c)
                + "+typed:" + counts.Typed.ToString(c) + "+straight:" + counts.Straight.ToString(c) + "/planned:slot:"
                + counts.Slot.ToString(c) + "+corner:" + counts.Corner.ToString(c) + "+own:" + counts.Own.ToString(c) + "+turn:"
                + counts.Turn.ToString(c) + "/rails:" + counts.Rails.ToString(c) + "/replaced:" + counts.Replaced.ToString(c)
                + "/fallback:" + Tally(counts.Fallbacks) + "/searches:" + searches.ToString(c) + "/replans:" + replans.ToString(c)
                + "/ownReactions:" + counts.Reactions.ToString(c) + "/tails:" + tails.ToString(c) + "/portalSteps:"
                + portalSteps.ToString(c) + "/snaps:" + Field(snaps) + "/bound:fallbacks:" + counts.FallbackWalks.ToString(c)
                + "+walks:" + counts.Walks.ToString(c) + "+pct:" + pct.ToString(c) + "+limit:" + mLimits.FallbackPct.ToString(c)
                + "+searches:" + searches.ToString(c) + "+allowed:" + allowed.ToString(c) + "+verdict:" + verdict
                + "/worst:" + counts.Worst;
        }

        public string Name
        {
            get { return "copyAuthority"; }
        }

        // ISessionOwned: forgets every walk (a rails walk too: the new session's Rs starts its own); the totals stay.
        public int Drop(int newGeneration)
        {
            int walks = mWalks.Count;
            mWalks.Clear();
            mGeneration = newGeneration;
            return walks;
        }

        // ---- Helpers -------------------------------------------------------------------------------------------------

        private Counts Of(bool arm)
        {
            return mCounts[arm ? 1 : 0];
        }

        // A refusal as a tally key: the words that do not start with a digit, '-'-joined, no separator inside; "none".
        internal static string Why(string why)
        {
            if (why == null)
            {
                return "none";
            }

            string[] words = why.Split(' ', '\t', ',', ';', '|', '=', ':', '/', '+', '(', ')', '@');
            string text = string.Empty;
            for (int i = 0; i < words.Length; i++)
            {
                string word = words[i];
                if (word.Length == 0 || (word[0] >= '0' && word[0] <= '9') || word[0] == '-' || word[0] == '.')
                {
                    continue;
                }

                text += (text.Length > 0 ? "-" : string.Empty) + word;
            }

            if (text.Length > 48)
            {
                text = text.Substring(0, 48);
            }

            return text.Length == 0 ? "none" : text;
        }

        private static string Field(string value)
        {
            if (value == null || value.Length == 0)
            {
                return "-";
            }

            char[] chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char ch = chars[i];
                if (ch == ';' || ch == '|' || ch == ',' || ch == '=' || ch == '/' || ch == ' ')
                {
                    chars[i] = '_';
                }
            }

            return new string(chars);
        }

        private static string Tally(Dictionary<string, long> counts)
        {
            List<string> keys = new List<string>(counts.Keys);
            keys.Sort(StringComparer.Ordinal);
            string text = string.Empty;
            for (int i = 0; i < keys.Count; i++)
            {
                text += (text.Length > 0 ? "+" : string.Empty) + keys[i] + ":" + counts[keys[i]].ToString(CultureInfo.InvariantCulture);
            }

            return text.Length == 0 ? "-" : text;
        }

        private static void Bump(Dictionary<string, long> counts, string key)
        {
            long n;
            counts.TryGetValue(key, out n);
            counts[key] = n + 1L;
        }

        private void Say(ulong sim, string what)
        {
            if (mNote != null && (mWatched == null || mWatched(sim)))
            {
                mNote(sim, what);
            }
        }

        private static string F2(double value)
        {
            return value.ToString("0.00", CultureInfo.InvariantCulture);
        }
    }
}
