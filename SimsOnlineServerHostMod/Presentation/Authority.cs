using System;
using SimsOnlineServerHost;

namespace SimsOnline.Presentation
{
    // The module's calls into the shell's client authority boundary (internal documentation, piece 6): the shell's
    // CopyAuthority decides what each copy walk does (one plan, then its named fallback), FollowTrace keeps the follower
    // trace card 55 reads. Walks does every native thing.
    //
    // Each call goes through Shell, a separate class, inside a try here, as Recovery and Reconcile do: Mono resolves a
    // whole method when it first runs it, so in a module reloaded into an older shell without these members only Shell's
    // one-line methods fail. The first MissingMethodException (or TypeLoadException) turns the authority off for this
    // module (Available false): the arm reads off, Choose answers Unavailable and the walk runner keeps today's order on
    // its own; the trace and the report are absent.
    internal static class Authority
    {
        // Choose's answer when the shell has no authority: the caller keeps today's order itself.
        internal const int Unavailable = -1;

        private static bool sMissing;
        private static long sErrors;
        private static string sLastError = "-";

        internal static bool Available
        {
            get { return !sMissing; }
        }

        internal static long Errors
        {
            get { return sErrors; }
        }

        internal static string LastError
        {
            get { return sLastError; }
        }

        private static void Failed(string what, Exception ex)
        {
            if (ex is MissingMethodException || ex is TypeLoadException || ex is MissingFieldException)
            {
                sMissing = true; // an older shell: no authority for this module
            }

            sErrors++;
            sLastError = what + ":" + ex.GetType().Name;
        }

        // walk.own-search 0 on this client (false in an older shell).
        internal static bool Arm()
        {
            if (sMissing)
            {
                return false;
            }

            try { return Shell.Arm(); }
            catch (Exception ex) { Failed("arm", ex); return false; }
        }

        // A new copy walk: its first plan (a PresentationApi.AuthorityPlan* value), or Unavailable.
        internal static int Choose(ulong sim, ulong handle, bool turnOnly, bool mirror, bool hasWaypoints, bool waypointsOnGoal,
            bool hasTypedPaths, bool slotTarget, string noPathWhy)
        {
            if (sMissing)
            {
                return Unavailable;
            }

            try { return Shell.Choose(sim, handle, turnOnly, mirror, hasWaypoints, waypointsOnGoal, hasTypedPaths, slotTarget, noPathWhy); }
            catch (Exception ex) { Failed("choose", ex); return Unavailable; }
        }

        // The current plan was refused: the next plan or the fallback; Unavailable when the shell cannot say.
        internal static int Refused(ulong sim, string why)
        {
            if (sMissing)
            {
                return Unavailable;
            }

            try { return Shell.Refused(sim, why); }
            catch (Exception ex) { Failed("refused", ex); return Unavailable; }
        }

        internal static void Took(ulong sim)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.Took(sim); }
            catch (Exception ex) { Failed("took", ex); }
        }

        // True when the walk goes on rails for the rest of it (the arm, once per walk).
        internal static bool FastFail(ulong sim, string exit)
        {
            if (sMissing)
            {
                return false;
            }

            try { return Shell.FastFail(sim, exit); }
            catch (Exception ex) { Failed("fastFail", ex); return false; }
        }

        internal static bool OnRails(ulong sim)
        {
            if (sMissing)
            {
                return false;
            }

            try { return Shell.OnRails(sim); }
            catch (Exception ex) { Failed("onRails", ex); return false; }
        }

        // The walk with handle ended (its Rx): true when it was a rails walk (the caller places the copy at the Rx end).
        internal static bool Ended(ulong sim, ulong handle, float endOffM)
        {
            if (sMissing)
            {
                return false;
            }

            try { return Shell.Ended(sim, handle, endOffM); }
            catch (Exception ex) { Failed("ended", ex); return false; }
        }

        // A rails placement's hold: null to place, else the attachment hold's why. An older shell: the module's own rule
        // (nothing attached, fenced or with runs out) has already been checked by the caller, so null.
        internal static string RailsHold(bool fence, bool fault, bool runs, bool parented)
        {
            if (sMissing)
            {
                return fence || fault || runs || parented ? "attachment" : null;
            }

            try { return Shell.RailsHold(fence, fault, runs, parented); }
            catch (Exception ex) { Failed("railsHold", ex); return fence || fault || runs || parented ? "attachment" : null; }
        }

        internal static void Reaction(ulong sim)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.Reaction(sim); }
            catch (Exception ex) { Failed("reaction", ex); }
        }

        // ";authority=..." for the walk report, or "" when the shell has none.
        internal static string Report()
        {
            if (sMissing)
            {
                return "";
            }

            try
            {
                string report = Shell.Report();
                return string.IsNullOrEmpty(report) ? "" : ";" + report;
            }
            catch (Exception ex)
            {
                Failed("report", ex);
                return "";
            }
        }

        // The follower trace (memory only): a copy walk began, fell back after it began, and one step of it.
        internal static void TraceWalk(ulong sim, ulong handle, string pathField, bool typedField, string fallback)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.TraceWalk(sim, handle, pathField, typedField, fallback); }
            catch (Exception ex) { Failed("traceWalk", ex); }
        }

        internal static void TraceFallback(ulong sim, string fallback)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.TraceFallback(sim, fallback); }
            catch (Exception ex) { Failed("traceFallback", ex); }
        }

        internal static void TraceStep(ulong sim, long tick, float x, float z, int leg, float serverX, float serverZ)
        {
            if (sMissing)
            {
                return;
            }

            try { Shell.TraceStep(sim, tick, x, z, leg, serverX, serverZ); }
            catch (Exception ex) { Failed("traceStep", ex); }
        }

        // The server's place at presentation time T for serverId's Sim (the trace's server position); false when none.
        internal static bool ServerAt(ulong serverId, out float x, out float z)
        {
            x = 0f;
            z = 0f;
            if (sMissing || serverId == 0uL)
            {
                return false;
            }

            try { return Shell.ServerAt(serverId, out x, out z); }
            catch (Exception ex) { Failed("serverAt", ex); return false; }
        }

        // The stair or portal leg's age the probe passes as CopyView.PortalLegMs: the newer of the leg's start and the
        // climb's start (the native stair action's start: the entry step comes there), each -1 when unknown; -1 when
        // neither is known or both are ahead. CopyReconcile.PortalLegAge's rule, kept here because that class is internal
        // to the shell and PresentationApi has no forwarder for it (DedicatedServer.Tests checks the shell's copy).
        internal static long PortalLegAge(long legStartMs, long climbStartMs, long nowMs)
        {
            long start = -1L;
            if (legStartMs >= 0L && legStartMs <= nowMs)
            {
                start = legStartMs;
            }

            if (climbStartMs >= 0L && climbStartMs <= nowMs && climbStartMs > start)
            {
                start = climbStartMs;
            }

            return start < 0L ? -1L : nowMs - start;
        }

        private static class Shell
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool Arm() { return PresentationApi.AuthorityArm(); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static int Choose(ulong sim, ulong handle, bool turnOnly, bool mirror, bool hasWaypoints, bool waypointsOnGoal,
                bool hasTypedPaths, bool slotTarget, string noPathWhy)
            {
                return PresentationApi.AuthorityChoose(sim, handle, turnOnly, mirror, hasWaypoints, waypointsOnGoal, hasTypedPaths, slotTarget,
                    noPathWhy);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static int Refused(ulong sim, string why) { return PresentationApi.AuthorityRefused(sim, why); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Took(ulong sim) { PresentationApi.AuthorityTook(sim); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool FastFail(ulong sim, string exit) { return PresentationApi.AuthorityFastFail(sim, exit); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool OnRails(ulong sim) { return PresentationApi.AuthorityOnRails(sim); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool Ended(ulong sim, ulong handle, float endOffM) { return PresentationApi.AuthorityEnded(sim, handle, endOffM); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string RailsHold(bool fence, bool fault, bool runs, bool parented)
            {
                return PresentationApi.AuthorityRailsHold(fence, fault, runs, parented);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void Reaction(ulong sim) { PresentationApi.AuthorityReaction(sim); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static string Report() { return PresentationApi.AuthorityReport(); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void TraceWalk(ulong sim, ulong handle, string pathField, bool typedField, string fallback)
            {
                PresentationApi.TraceWalk(sim, handle, pathField, typedField, fallback);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void TraceFallback(ulong sim, string fallback) { PresentationApi.TraceFallback(sim, fallback); }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static void TraceStep(ulong sim, long tick, float x, float z, int leg, float serverX, float serverZ)
            {
                PresentationApi.TraceStep(sim, tick, x, z, leg, serverX, serverZ);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            internal static bool ServerAt(ulong serverId, out float x, out float z)
            {
                float fx;
                float fz;
                return PresentationApi.ReconcileTarget(serverId, out x, out z, out fx, out fz);
            }
        }
    }
}
