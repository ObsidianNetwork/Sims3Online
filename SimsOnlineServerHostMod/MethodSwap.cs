using System;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Sims3.Gameplay.Actors;
using Sims3.Gameplay.Autonomy;
using Sims3.Gameplay.Interactions;
using Sims3.Gameplay.Objects.Vehicles;

namespace SimsOnlineServerHost
{
    // Startup method swap (Session L spike, 2026-10-22; the sims3-modernization mods/ts3fixes mechanism, see
    // docs/engine/sims3-modernization-crossref.md "Method replacement without a fork build"). At startup, before the
    // world loads, a game method's MonoMethod header (40 bytes at MethodHandle.Value; the name word at +0x18 stays) is
    // replaced by a mod method's, and a stub method of the mod receives the game method's header, so the original stays
    // callable through the stub. The interpreter caches a method's transformed code by its MonoMethod, and resolves a
    // callee's RuntimeMethod when the caller is transformed (+0x14 of the MonoMethod), so the swap takes only on a
    // method that no transformed caller has resolved yet: a loaded world is too late, OnStartupApp is early enough.
    // The stub form must never run on a method whose +0x14 is nonzero: the stub would inherit that RuntimeMethod,
    // whose method is the target, whose header is then the replacement's, and the replacement would call itself.
    //
    // The spike's target is the fork's PresenterHook.StreamOwnsIdle(Sim): the server's game calls it for every Sim's
    // standing posture (SkipIdleCallbacks, SkipIdleRequest) and, with presenter mode off there, it answers false. The
    // replacement counts the calls and answers through the stub, so the server's behaviour is unchanged and the count
    // shows the swap took. The switch is the package tunable kMethodSwap (Initializer.cs): make-mod writes it True into
    // the package's Current_Tuning when SIMSONLINE_METHOD_SWAP=1 is set on the build (`SIMSONLINE_METHOD_SWAP=1 python
    // scripts/quick_loop.py run --mod --boot`), and the game's tuning loader sets the field before any mod code runs.
    // A boot sends the mod no bridge command before LOAD_SAVE and TS3's runtime has no environment reads, so a runtime
    // tune cannot reach it in time; the tunable swap.stream-owns-idle is read too, for a boot path that one day relays a
    // tune first. Status in SACS_RECORDER status: methodSwap=off|on|skipped:<why>|error:<type>,methodSwapHits=N.
    //
    // The second swap is the player-scope gate on the game's send-home: Sim.MakeSimGoHomeInCarOrBoat's full
    // overload, where every MakeSimGoHome of a Sim with a home lot ends (141 call sites: situations, lot rules, socials,
    // careers). On the server a claimed Sim is not the selected one, so the game treats it as an NPC: placed on a
    // community lot it got GoHome at High priority (ForcePushPriority, non-selectable) within a second, over and over
    // (scratch/GoHomeWhyProbe.cs, run 20261022-031048). The replacement refuses, for a Sim whose household holds a Sim in
    // SET_SIM_SCOPE's claimed set (ServerHostMain.IsScopeHousehold; the household, as the fork's H1 makes the
    // whole household selectable, so a housemate such as Pablo is held like Jennifer), a push below UserDirected (ForcePushPriority's NonCriticalNPCBehavior for a
    // selectable Sim) or at High (its default for a non-selectable one: High ranks above UserDirected, so the first gate,
    // below UserDirected only, let the unselected player's GoHome through, GoHomeGateProbe 2026-10-22). Privacy and the
    // critical levels above it still pass; every other Sim, the server's own NPCs and townies included, goes through the
    // original. On a client the rule is the presenter's instead (Main, 2026-10-22): a puppet's interactions come from the
    // server, so the client's own game never sends one home, whoever it is (the fork's PresenterHook.IsPuppet: presenter
    // on and not the player's own Sim; it answers false on the server, where presenter mode is off).
    // Status: goHomeSwap=off|on|skipped:<why>,goHomeCalls=N,goHomeRefused=N,goHomePuppets=N,goHomeLast=<FirstName>/<id>/<level>.
    //
    // The third swap is Sim.LoopIdle, with its own switch: the package tunable kLoopIdleSwap
    // (True unless SIMSONLINE_LOOPIDLE_SWAP=0 on the build) or the tunable swap.loop-idle. The game's routing code calls LoopIdle
    // when a route has to wait or make room at a portal (PortalComponent's lane wait and
    // PushSimsAtPortalDestRouteInterruptCallback, RoutingComponent.PushSims with waitForPushes, the steering
    // adaptor's push at the destination), and LoopIdle throws "Attempt to call LoopIdle from another thread" on any
    // task but the Sim's own. A client's copy walks on the presentation module's task (Walks: DoRoute with
    // ExecutionFromNonSimTaskIsSafe), so contention at a staircase or a door ended the copy's walk and it stood until
    // the walk-end snap (ride m3, both clients: 1.5 s into the porch climb, a 5.41 m snap). On a client, a call from
    // another task for a Sim with no sync target now returns without idling (the stream carries the server Sim's idle);
    // the server, the Sim's own task and a Sim in a synchronised pair go through the original. It is the first swap of
    // an instance method: the stub and the replacement are instance methods of LoopIdleShape with LoopIdle's own
    // shape (this, no parameters, void), so every caller's argument count stays right, and `this` is the Sim.
    // Status: loopIdleSwap=off|on|skipped:<why>|error:<type>,loopIdleCalls=N,loopIdleSkips=N,loopIdleLast=<sim id>.
    //
    // The fourth swap is Sim.SwitchToOutfitWithSpin(ClothesChangeReason) (2026-11-16), with its own switch: the package
    // tunable kOutfitReasonSwap (True unless SIMSONLINE_OUTFIT_SWAP=0 on the build) or the tunable swap.outfit-reason. It is the
    // game's entry for an outfit change it decides itself, by a reason: the weather, the room, going off the lot, work.
    // The route adaptor asks it before every route (SimScriptAdaptor: GoingOffLot, GoingOutside, LeavingRoom). A copy
    // walks its own plan and starts a route again at each of the server's legs, so a client's game asked at moments
    // the server's game did not, and decided by its own weather. Ride 050220 on boot claude-tick1, both clients: as
    // the copy left the porch stairs for its run to the car the client's game changed its outfit with the spin
    // (0.5 s, 18:02:27.5); the server's Sim did not change until 18:02:51. The copy's run began 0.9 s after the
    // server's, it walked 0.67 times the server's speed for 3 s and boarded 490 ms late (the scorer: pace, two
    // teleports, a slide of 6.89 m). A copy's outfit is the server's: the Ou line carries the category and index
    // (ServerHostMain.ReplayOutfit) and the spin streams as animation. On a client the call now returns without
    // changing anything unless outfit.own-change is 1; the server goes through the original. The other overloads
    // (a category, an outfit key, a helper: interactions and the replay) are untouched.
    // Status: outfitSwap=off|on|skipped:<why>|error:<type>,outfitCalls=N,outfitSkips=N,outfitLast=<sim id>/<reason>.
    internal static class MethodSwap
    {
        internal const string TunableName = "swap.stream-owns-idle";
        private const int kHeader = 40;
        private const int kName = 0x18;
        private const int kCompiled = 0x14;

        public static long Hits;
        private static string sStatus = "off";

        public static long GoHomeCalls;
        public static long GoHomeRefused;
        public static long GoHomePuppets;
        private delegate bool IdTest(ulong id);
        private static IdTest sIsPuppet;
        private static bool sPuppetResolved;
        public static string GoHomeLast = "-"; // the last call's Sim and level (which Sims a client's own game sends home)
        private static string sGoHomeStatus = "off";

        internal const string LoopIdleTunableName = "swap.loop-idle";
        public static long LoopIdleCalls;
        public static long LoopIdleSkips;
        public static ulong LoopIdleLast; // the last Sim whose LoopIdle from another task was skipped
        private static string sLoopIdleStatus = "off";

        internal const string OutfitTunableName = "swap.outfit-reason";
        public static long OutfitCalls;
        public static long OutfitSkips;
        public static string OutfitLast = "-"; // the last copy whose own outfit change was skipped, and the reason
        private static string sOutfitStatus = "off";

        // Sim.LoopIdle's shape: an instance method, no parameters, void. After Install `this` is a Sim in both.
        public sealed class LoopIdleShape
        {
            // Receives LoopIdle's header; its own body never runs after Install.
            public void Stub()
            {
                LoopIdleLast = 0;
            }

            // Runs under LoopIdle's MonoMethod.
            public void Hook()
            {
                object self = this;
                Sim sim = self as Sim;
                LoopIdleCalls++;
                if (ShouldSkipLoopIdle(sim))
                {
                    LoopIdleSkips++;
                    LoopIdleLast = sim.ObjectId.Value;
                    try
                    {
                        MotionWatch.Note(LoopIdleLast, "LoopIdle from another task skipped (a route's wait or push at a portal)");
                    }
                    catch (Exception)
                    {
                        // Diagnostic MotionWatch logging must never abort the animation swap hook.
                        SwallowedErrors.Note();
                    }

                    return;
                }

                Stub();
            }
        }

        // Sim.SwitchToOutfitWithSpin(ClothesChangeReason)'s shape: an instance method, one parameter, void. After
        // Install `this` is a Sim in both.
        public sealed class OutfitReasonShape
        {
            // Receives the game method's header; its own body never runs after Install.
            public void Stub(Sim.ClothesChangeReason reason)
            {
                OutfitLast = "-";
            }

            // Runs under the game method's MonoMethod.
            public void Hook(Sim.ClothesChangeReason reason)
            {
                object self = this;
                Sim sim = self as Sim;
                OutfitCalls++;
                if (sim != null && !ServerHostMain.IsServerRole && Tunables.Get("outfit.own-change", 0.0) < 1.0)
                {
                    OutfitSkips++;
                    try
                    {
                        OutfitLast = sim.ObjectId.Value.ToString(CultureInfo.InvariantCulture) + "/" + reason.ToString();
                        MotionWatch.Note(sim.ObjectId.Value, "outfit change of the client's own game skipped (" + reason.ToString() + "): the server's outfit line decides");
                    }
                    catch (Exception)
                    {
                        // Diagnostic MotionWatch logging must never abort the outfit swap hook.
                        SwallowedErrors.Note();
                    }

                    return;
                }

                Stub(reason);
            }
        }

        // Receives StreamOwnsIdle's header; its own body never runs after Install.
        public static bool StreamOwnsIdleStub(Sim sim)
        {
            return sim == null && sim != null;
        }

        // Runs under StreamOwnsIdle's MonoMethod: the count, then the original's answer.
        public static bool StreamOwnsIdleHook(Sim sim)
        {
            Hits++;
            return StreamOwnsIdleStub(sim);
        }

        // Receives MakeSimGoHomeInCarOrBoat's header; its own body never runs after Install.
        public static bool GoHomeStub(Sim sim, IOwnableVehicle ownableVehicle, bool pushAsContinuation, InteractionPriority priority,
            Sim.WalkStyle walkStyle, Callback startedCallback, Callback completedCallback, Callback failedCallback)
        {
            return sim == null && sim != null;
        }

        // Runs under MakeSimGoHomeInCarOrBoat's MonoMethod: a claimed Sim goes home only when its player says so.
        public static bool GoHomeHook(Sim sim, IOwnableVehicle ownableVehicle, bool pushAsContinuation, InteractionPriority priority,
            Sim.WalkStyle walkStyle, Callback startedCallback, Callback completedCallback, Callback failedCallback)
        {
            GoHomeCalls++;
            GoHomeLast = (sim != null ? sim.FirstName + "/" + sim.ObjectId.Value.ToString(CultureInfo.InvariantCulture) : "null") + "/" + priority.Level;
            if (sim != null && IsPuppet(sim.ObjectId.Value))
            {
                GoHomePuppets++;
                return false;
            }

            InteractionPriorityLevel level = priority.Level;
            bool engineSendHome = level < InteractionPriorityLevel.UserDirected || level == InteractionPriorityLevel.High;
            if (sim != null && engineSendHome && ServerHostMain.IsScopeHousehold(sim))
            {
                GoHomeRefused++;
                return false;
            }

            return GoHomeStub(sim, ownableVehicle, pushAsContinuation, priority, walkStyle, startedCallback, completedCallback, failedCallback);
        }

        // Pure decision helper for LoopIdle guard: only a presenter-owned copy called off the Sim's task skips.
        internal static bool ShouldSkipLoopIdleDecision(
            bool hasSim,
            bool isServerRole,
            bool hasSyncTarget,
            bool isSimTask,
            bool hasPuppetHook,
            bool isPuppet,
            bool isActiveActor)
        {
            if (!hasSim || isServerRole || hasSyncTarget || isSimTask)
            {
                return false;
            }

            return hasPuppetHook ? isPuppet : !isActiveActor;
        }

        private static bool ShouldSkipLoopIdle(Sim sim)
        {
            if (sim == null || ServerHostMain.IsServerRole || sim.SynchronizationTarget != null
                || Sims3.SimIFace.Simulator.CurrentTask == sim.ObjectId)
            {
                return false;
            }

            EnsurePuppetResolved();
            bool hasPuppetHook = sIsPuppet != null;
            bool isPuppet = hasPuppetHook && IsPuppet(sim.ObjectId.Value);
            bool isActiveActor = !hasPuppetHook && object.ReferenceEquals(sim, Sim.ActiveActor);
            return ShouldSkipLoopIdleDecision(true, false, false, false, hasPuppetHook, isPuppet, isActiveActor);
        }

        private static void EnsurePuppetResolved()
        {
            if (sPuppetResolved)
            {
                return;
            }

            sPuppetResolved = true;
            try
            {
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name != "Sims3GameplaySystems")
                    {
                        continue;
                    }

                    Type hook = asm.GetType("SimsOnline.Hooks.PresenterHook", false);
                    MethodInfo m = hook == null ? null : hook.GetMethod("IsPuppet", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(ulong) }, null);
                    if (m != null)
                    {
                        sIsPuppet = (IdTest)Delegate.CreateDelegate(typeof(IdTest), m);
                    }
                }
            }
            catch (Exception)
            {
                // Stock or incompatible gameplay assembly: fall back to non-puppet mode without breaking MethodSwap.
                SwallowedErrors.Note();
                sIsPuppet = null;
            }
        }

        // PresenterHook.IsPuppet, resolved on the first call (the fork's type; no fork: never a puppet).
        internal static bool IsPuppet(ulong simId)
        {
            EnsurePuppetResolved();
            try
            {
                return sIsPuppet != null && sIsPuppet(simId);
            }
            catch (Exception)
            {
                // PresenterHook reflection probe must fail closed (treat as non-puppet).
                SwallowedErrors.Note();
                return false;
            }
        }

        internal static string Describe()
        {
            return "methodSwap=" + sStatus + ",methodSwapHits=" + Hits.ToString(CultureInfo.InvariantCulture)
                + ",goHomeSwap=" + sGoHomeStatus + ",goHomeCalls=" + GoHomeCalls.ToString(CultureInfo.InvariantCulture)
                + ",goHomeRefused=" + GoHomeRefused.ToString(CultureInfo.InvariantCulture) + ",goHomePuppets=" + GoHomePuppets.ToString(CultureInfo.InvariantCulture) + ",goHomeLast=" + GoHomeLast
                + ",loopIdleSwap=" + sLoopIdleStatus + ",loopIdleCalls=" + LoopIdleCalls.ToString(CultureInfo.InvariantCulture)
                + ",loopIdleSkips=" + LoopIdleSkips.ToString(CultureInfo.InvariantCulture) + ",loopIdleLast=" + LoopIdleLast.ToString(CultureInfo.InvariantCulture)
                + ",outfitSwap=" + sOutfitStatus + ",outfitCalls=" + OutfitCalls.ToString(CultureInfo.InvariantCulture)
                + ",outfitSkips=" + OutfitSkips.ToString(CultureInfo.InvariantCulture) + ",outfitLast=" + OutfitLast;
        }

        private static bool Wanted()
        {
            return Initializer.MethodSwapWanted || Tunables.Get(TunableName, 0.0) >= 1.0;
        }

        private static int RuntimeMethodWord(MethodBase m)
        {
            return Marshal.ReadInt32(m.MethodHandle.Value, kCompiled);
        }

        // Their SwapMethod: the replacement's header over the original's, bytes 0..0x17 and 0x1c..0x27.
        private static void Swap(MethodBase original, MethodBase replacement)
        {
            IntPtr o = original.MethodHandle.Value;
            byte[] repl = new byte[kHeader];
            Marshal.Copy(replacement.MethodHandle.Value, repl, 0, kHeader);
            Marshal.Copy(repl, 0, o, kName);
            Marshal.Copy(repl, kName + 4, new IntPtr(o.ToInt32() + kName + 4), kHeader - kName - 4);
        }

        // OnStartupApp, after the startup commands and before the bridge pump: the swap, when wanted and safe.
        internal static void Install()
        {
            if (Initializer.LoopIdleSwapWanted || Tunables.Get(LoopIdleTunableName, 0.0) >= 1.0)
            {
                sLoopIdleStatus = InstallLoopIdle();
            }

            if (Initializer.OutfitReasonSwapWanted || Tunables.Get(OutfitTunableName, 0.0) >= 1.0)
            {
                sOutfitStatus = InstallOutfitReason();
            }

            try
            {
                if (!Wanted())
                {
                    sStatus = "off";
                    return;
                }

                sGoHomeStatus = InstallGoHome();
                Type hook = null;
                foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (asm.GetName().Name == "Sims3GameplaySystems")
                    {
                        hook = asm.GetType("SimsOnline.Hooks.PresenterHook", false);
                    }
                }

                if (hook == null)
                {
                    sStatus = "skipped:no-fork";
                    return;
                }

                MethodInfo target = hook.GetMethod("StreamOwnsIdle", BindingFlags.Public | BindingFlags.Static);
                MethodInfo stub = typeof(MethodSwap).GetMethod("StreamOwnsIdleStub", BindingFlags.Public | BindingFlags.Static);
                MethodInfo repl = typeof(MethodSwap).GetMethod("StreamOwnsIdleHook", BindingFlags.Public | BindingFlags.Static);
                if (target == null || stub == null || repl == null)
                {
                    sStatus = "skipped:no-method";
                    return;
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    sStatus = "skipped:resolved-already";
                    return;
                }

                Swap(stub, target);
                Swap(target, repl);
                sStatus = "on";
            }
            catch (Exception ex)
            {
                sStatus = "error:" + ex.GetType().Name;
            }
        }

        // The stock game's own instance method, so no fork is needed; the status for Describe.
        private static string InstallLoopIdle()
        {
            try
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                MethodInfo target = typeof(Sim).GetMethod("LoopIdle", flags, null, Type.EmptyTypes, null);
                MethodInfo stub = typeof(LoopIdleShape).GetMethod("Stub", flags, null, Type.EmptyTypes, null);
                MethodInfo repl = typeof(LoopIdleShape).GetMethod("Hook", flags, null, Type.EmptyTypes, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (target.IsVirtual || target.IsStatic)
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        private static string InstallOutfitReason()
        {
            try
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
                Type[] shape = new Type[] { typeof(Sim.ClothesChangeReason) };
                MethodInfo target = typeof(Sim).GetMethod("SwitchToOutfitWithSpin", flags, null, shape, null);
                MethodInfo stub = typeof(OutfitReasonShape).GetMethod("Stub", flags, null, shape, null);
                MethodInfo repl = typeof(OutfitReasonShape).GetMethod("Hook", flags, null, shape, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (target.IsVirtual || target.IsStatic || target.ReturnType != typeof(void))
                {
                    return "skipped:shape";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }

        // The stock game's own method, so no fork is needed; the status for Describe.
        private static string InstallGoHome()
        {
            try
            {
                Type[] args = new Type[]
                {
                    typeof(Sim), typeof(IOwnableVehicle), typeof(bool), typeof(InteractionPriority), typeof(Sim.WalkStyle),
                    typeof(Callback), typeof(Callback), typeof(Callback),
                };
                BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                MethodInfo target = typeof(Sim).GetMethod("MakeSimGoHomeInCarOrBoat", flags, null, args, null);
                MethodInfo stub = typeof(MethodSwap).GetMethod("GoHomeStub", flags, null, args, null);
                MethodInfo repl = typeof(MethodSwap).GetMethod("GoHomeHook", flags, null, args, null);
                if (target == null || stub == null || repl == null)
                {
                    return "skipped:no-method";
                }

                if (RuntimeMethodWord(target) != 0 || RuntimeMethodWord(stub) != 0)
                {
                    return "skipped:resolved-already";
                }

                Swap(stub, target);
                Swap(target, repl);
                return "on";
            }
            catch (Exception ex)
            {
                return "error:" + ex.GetType().Name;
            }
        }
    }
}
