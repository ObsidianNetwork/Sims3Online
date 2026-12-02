using System;
using System.Collections.Generic;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

/// <summary>
/// CopyAuthority, the copy walk decision (internal documentation, piece 6, part 2 and part 3, with the user's
/// answers of 2026-11-19): today's order with the arm off, one plan and a named fallback with it on, rails for a walk,
/// the attachment hold, and the authority= report. Spec tests 4 to 8.
/// </summary>
internal static partial class Program
{
    private const ulong CaSim = 9101uL;

    private static CopyWalk CaWalk(ulong handle, bool waypoints, bool typed, bool slot)
    {
        CopyWalk walk = new CopyWalk();
        walk.Handle = handle;
        walk.HasWaypoints = waypoints;
        walk.HasTypedPaths = typed;
        walk.SlotTarget = slot;
        return walk;
    }

    // Every plan the walk tries when each is refused, in order, ending with the fallback.
    private static List<CopyPlan> CaAll(CopyAuthority authority, CopyWalk walk)
    {
        List<CopyPlan> plans = new List<CopyPlan>();
        CopyPlan plan = authority.Choose(CaSim, walk);
        plans.Add(plan);
        for (int i = 0; i < 12 && plan != CopyPlan.None && plan != CopyPlan.Rails && plan != CopyPlan.Place; i++)
        {
            plan = authority.Refused(CaSim, "refused " + i);
            plans.Add(plan);
        }

        return plans;
    }

    private static string CaOrder(List<CopyPlan> plans)
    {
        return string.Join(",", plans);
    }

    [Test("CopyAuthority.ArmOffKeepsTodaysOrder")]
    private static void CopyAuthorityArmOffKeepsTodaysOrder()
    {
        CopyAuthority a = new CopyAuthority();
        CopyWalk turn = CaWalk(1uL, true, true, true);
        turn.TurnOnly = true;
        Assert(CaOrder(CaAll(a, turn)) == "Turn,None", "a turn only");

        a.LayLevel = 0;
        Assert(CaOrder(CaAll(a, CaWalk(2uL, true, false, false))) == "Corner,Own,None", "lay-path 0: the corner plan, then own");
        Assert(CaOrder(CaAll(a, CaWalk(3uL, false, false, false))) == "Own,None", "no path: own");
        Assert(CaOrder(CaAll(a, CaWalk(4uL, true, false, true))) == "Slot,Corner,Own,None", "to a slot: slot first");

        a.LayLevel = 1;
        Assert(CaOrder(CaAll(a, CaWalk(5uL, true, false, false))) == "Lay,Corner,Own,None", "level 1 lays a plain walk");
        Assert(CaOrder(CaAll(a, CaWalk(6uL, true, false, true))) == "Slot,Corner,Own,None", "level 1 does not lay to a slot");
        a.LayLevel = 2;
        Assert(CaOrder(CaAll(a, CaWalk(7uL, true, false, true))) == "Lay,Slot,Corner,Own,None", "level 2 lays to a slot too");
        Assert(CaOrder(CaAll(a, CaWalk(8uL, false, true, false))) == "Own,None", "typed paths need level 3");
        a.LayLevel = 3;
        Assert(CaOrder(CaAll(a, CaWalk(9uL, false, true, false))) == "Typed,Own,None", "level 3 lays typed paths");
        Assert(CaOrder(CaAll(a, CaWalk(10uL, false, true, true))) == "Slot,Own,None", "never typed to a slot");

        CopyWalk offGoal = CaWalk(11uL, true, false, false);
        offGoal.WaypointsOnGoal = false;
        Assert(CaOrder(CaAll(a, offGoal)) == "Own,None", "waypoints off the goal are dropped");
        Assert(!a.OnRails(CaSim), "the arm off never rails");

        CopyPlan first = a.Choose(CaSim, CaWalk(12uL, false, false, false));
        Assert(first == CopyPlan.Own && a.Refused(CaSim, "FailedBecauseNoPathToDestination") == CopyPlan.None, "own refused: stands");
        Assert(a.FallbackOf(CaSim) == "own-plan-failed:FailedBecauseNoPathToDestination", a.FallbackOf(CaSim) ?? "null");
        Assert(!a.FastFail(CaSim, "UserCanceled"), "a fast fail waits for the walk end with the arm off");
        Assert(a.Report(0L, 0L, 0L, 0L, null).Contains("+verdict:unset/", StringComparison.Ordinal), "no bound written yet");
    }

    [Test("CopyAuthority.ArmOnGivesOnePlanAndANamedFallback")]
    private static void CopyAuthorityArmOnGivesOnePlanAndANamedFallback()
    {
        CopyAuthority a = new CopyAuthority();
        a.Arm = true;
        a.LayLevel = 0; // the arm lays at any level

        Assert(CaOrder(CaAll(a, CaWalk(1uL, true, true, false))) == "Lay,Rails", "waypoints: laid, then rails");
        Assert(a.FallbackOf(CaSim) == "lay-refused", a.FallbackOf(CaSim) ?? "null");
        Assert(CaOrder(CaAll(a, CaWalk(2uL, false, true, false))) == "Typed,Rails", "typed: laid typed, then rails");
        Assert(a.FallbackOf(CaSim) == "typed:refused", "the typed refusal is named: " + a.FallbackOf(CaSim));
        a.Choose(CaSim, CaWalk(3uL, false, true, false));
        a.Refused(CaSim, "door missing 1");
        Assert(a.FallbackOf(CaSim) == "typed:door-missing", "numbers are dropped from the kind: " + a.FallbackOf(CaSim));
        a.Choose(CaSim, CaWalk(4uL, false, true, false));
        a.Refused(CaSim, "start off 1.23");
        Assert(a.FallbackOf(CaSim) == "typed:start-off", a.FallbackOf(CaSim) ?? "null");

        // User answer 2: a slot walk keeps the client's slot plan as the one counted search.
        Assert(CaOrder(CaAll(a, CaWalk(5uL, true, true, true))) == "Slot,Rails", "a slot walk: the slot plan, then rails");
        Assert(a.FallbackOf(CaSim) == "slot:refused", a.FallbackOf(CaSim) ?? "null");

        CopyWalk none = CaWalk(6uL, false, false, false);
        none.NoPathWhy = "legs:many";
        Assert(a.Choose(CaSim, none) == CopyPlan.Rails && a.OnRails(CaSim), "no path: rails at once");
        Assert(a.FallbackOf(CaSim) == "no-path:legs-many", a.FallbackOf(CaSim) ?? "null");
        CopyWalk offGoal = CaWalk(7uL, true, false, false);
        offGoal.WaypointsOnGoal = false;
        Assert(a.Choose(CaSim, offGoal) == CopyPlan.Rails && a.FallbackOf(CaSim) == "no-path:off-goal", "off the goal: no path");

        CopyWalk mirror = CaWalk(8uL, true, false, false);
        mirror.Mirror = true;
        Assert(CaOrder(CaAll(a, mirror)) == "Straight,Place", "a mirror walk: laid straight, then one placement");
        Assert(a.FallbackOf(CaSim) == "mirror-place" && !a.OnRails(CaSim), "mirror-place is not rails");

        CopyWalk turn = CaWalk(9uL, false, false, false);
        turn.TurnOnly = true;
        Assert(CaOrder(CaAll(a, turn)) == "Turn,None", "a turn in place, never rails");

        // No case of the arm gives a search but the slot plan.
        CopyWalk[] all =
        {
            CaWalk(20uL, true, false, false), CaWalk(21uL, false, true, false), CaWalk(22uL, true, true, false),
            CaWalk(23uL, false, false, false), CaWalk(24uL, true, true, true), CaWalk(25uL, false, false, true), mirror, turn,
        };
        foreach (CopyWalk walk in all)
        {
            foreach (CopyPlan plan in CaAll(a, walk))
            {
                Assert(plan != CopyPlan.Own && plan != CopyPlan.Corner && (plan != CopyPlan.Slot || walk.SlotTarget),
                    "the arm never searches but a slot plan: " + plan);
            }
        }

        // A plan that takes is counted, with no fallback.
        a.Choose(CaSim, CaWalk(30uL, true, false, false));
        a.Took(CaSim);
        Assert(a.Current(CaSim) == CopyPlan.Lay && a.FallbackOf(CaSim) == null && !a.OnRails(CaSim), "laid");
        a.Choose(CaSim, CaWalk(31uL, false, true, false));
        a.Took(CaSim);
        string report = a.Report(0L, 0L, 0L, 0L, "-");
        Assert(report.Contains("/laid:1+typed:1+straight:0/", StringComparison.Ordinal), report);
        Assert(report.Contains("lay-refused:", StringComparison.Ordinal) && report.Contains("no-path:legs-many:1", StringComparison.Ordinal)
            && report.Contains("mirror-place:", StringComparison.Ordinal), "every fallback is named: " + report);
    }

    [Test("CopyAuthority.AFastFailRailsOnceAndRailsEndsAtRx")]
    private static void CopyAuthorityAFastFailRailsOnceAndRailsEndsAtRx()
    {
        CopyAuthority a = new CopyAuthority();
        a.Arm = true;
        List<string> notes = new List<string>();
        a.Watch(null, delegate(ulong sim, string what) { notes.Add(what); });

        a.Choose(CaSim, CaWalk(100uL, true, false, false));
        a.Took(CaSim);
        Assert(a.FastFail(CaSim, "UserCanceled"), "the car-exit class: rails at once");
        Assert(a.OnRails(CaSim) && a.Current(CaSim) == CopyPlan.Rails && a.FallbackOf(CaSim) == "fast-fail:UserCanceled", "on rails");
        Assert(!a.FastFail(CaSim, "UserCanceled"), "once per walk");
        Assert(notes.Contains("authority fast-fail:UserCanceled rails for the rest of the walk"), string.Join(" | ", notes));

        Assert(!a.Ended(CaSim, 99uL, 0.4) && a.OnRails(CaSim), "an Rx for an older walk ends nothing");
        Assert(a.Ended(CaSim, 100uL, 12.09) && !a.OnRails(CaSim), "a rails walk ends at its Rx: the caller places it there");
        Assert(!a.Ended(CaSim, 100uL, 0.0), "ended once");

        a.Choose(CaSim, CaWalk(101uL, false, false, false));
        Assert(a.OnRails(CaSim), "no path: rails");
        a.Choose(CaSim, CaWalk(102uL, true, false, false));
        Assert(!a.OnRails(CaSim) && a.Current(CaSim) == CopyPlan.Lay, "a newer Rs replaces a rails walk");
        Assert(notes.Contains("authority rails replaced by a newer walk"), "the replace is noted");
        a.Took(CaSim);
        Assert(!a.Ended(CaSim, 102uL, 0.05), "a laid walk is not placed at its Rx");

        string report = a.Report(0L, 0L, 0L, 0L, null);
        Assert(report.Contains("/rails:2/replaced:1/", StringComparison.Ordinal), report);
        Assert(report.EndsWith("/worst:" + CaSim + "@fast-fail:UserCanceled:12.09", StringComparison.Ordinal), report);
    }

    [Test("CopyAuthority.RailsIsHeldWhileAttachedFencedOrWithRuns")]
    private static void CopyAuthorityRailsIsHeldWhileAttachedFencedOrWithRuns()
    {
        Assert(CopyAuthority.RailsHold(false, false, false, false) == null, "a free copy is placed");
        Assert(CopyAuthority.RailsHold(true, false, false, false) == ApplyWhy.Attachment, "a pending fence");
        Assert(CopyAuthority.RailsHold(false, true, false, false) == ApplyWhy.AttachmentFault, "a fault mark");
        Assert(CopyAuthority.RailsHold(false, false, true, false) == ApplyWhy.AttachmentRun, "a live attachment run");
        Assert(CopyAuthority.RailsHold(false, false, false, true) == ApplyWhy.Parented, "attached to a parent");
        Assert(CopyAuthority.RailsHold(true, true, true, true) == ApplyWhy.Attachment, "the fence first, as the Pz hold");
    }

    [Test("CopyAuthority.TheReportNestsAndNeverMovesBackwards")]
    private static void CopyAuthorityTheReportNestsAndNeverMovesBackwards()
    {
        CopyAuthority a = new CopyAuthority();
        a.Limits.FallbackPct = 20;
        a.SetArm(true, 5L); // the census had counted 5 copy searches before the arm
        for (ulong h = 1uL; h <= 9uL; h++)
        {
            a.Choose(CaSim + h, CaWalk(h, true, false, false));
            a.Took(CaSim + h);
        }

        a.Choose(CaSim, CaWalk(10uL, false, true, true)); // a slot walk: one search allowed
        a.Refused(CaSim, "FailedBecauseNoPathToDestination");
        string report = a.Report(6L, 2L, 3L, 4L, "walk-end:2+mirror-pz:1");
        Assert(report.IndexOfAny(new[] { ';', '|', ',', '=' }) < 0, "no separator inside: " + report);
        string[] keys =
        {
            "arm", "walks", "laid", "planned", "rails", "replaced", "fallback", "searches", "replans", "ownReactions", "tails",
            "portalSteps", "snaps", "bound", "worst",
        };
        string[] parts = report.Split('/');
        Assert(parts.Length == keys.Length, "one token per key: " + report);
        for (int i = 0; i < keys.Length; i++)
        {
            Assert(parts[i].StartsWith(keys[i] + ":", StringComparison.Ordinal), "token " + i + " is " + keys[i] + ": " + parts[i]);
        }

        Assert(report.StartsWith("arm:1/walks:10/laid:9+typed:0+straight:0/", StringComparison.Ordinal), report);
        Assert(report.Contains("/fallback:slot:FailedBecauseNoPathToDestination:1/searches:1/replans:2/", StringComparison.Ordinal), report);
        Assert(report.Contains("/tails:3/portalSteps:4/snaps:walk-end:2+mirror-pz:1/", StringComparison.Ordinal), report);
        Assert(report.Contains("/bound:fallbacks:1+walks:10+pct:10+limit:20+searches:1+allowed:1+verdict:in/", StringComparison.Ordinal), report);

        Assert(a.Report(8L, 2L, 3L, 4L, null).Contains("+searches:3+allowed:1+verdict:out/", StringComparison.Ordinal),
            "a search beyond one per slot walk is out of bound");

        // A session reset forgets the walks, never the totals.
        a.Choose(CaSim, CaWalk(11uL, false, false, false));
        Assert(a.OnRails(CaSim), "on rails before the reset");
        Assert(a.Drop(2) >= 1 && !a.OnRails(CaSim), "the reset forgets the rails walk");
        string after = a.Report(8L, 2L, 3L, 4L, null);
        Assert(after.StartsWith("arm:1/walks:11/laid:9+", StringComparison.Ordinal), "the totals stay: " + after);

        // Each arm setting keeps its own counts: arm-off rides report apart, and the arm's come back intact.
        a.SetArm(false, 8L);
        a.Choose(CaSim, CaWalk(12uL, false, false, false));
        a.Took(CaSim);
        string off = a.Report(10L, 2L, 3L, 4L, null);
        Assert(off.StartsWith("arm:0/walks:1/", StringComparison.Ordinal) && off.Contains("+own:1+", StringComparison.Ordinal)
            && off.Contains("/searches:7/", StringComparison.Ordinal) && off.Contains("+verdict:off/", StringComparison.Ordinal), off);
        a.SetArm(true, 10L);
        string back = a.Report(10L, 2L, 3L, 4L, null);
        Assert(back.StartsWith("arm:1/walks:11/", StringComparison.Ordinal) && back.Contains("/searches:3/", StringComparison.Ordinal), back);
    }
}
