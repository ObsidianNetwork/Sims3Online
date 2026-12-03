using System;
using System.Collections.Generic;
using System.IO;
using SimsOnlineServerHost;

namespace SimsOnline.DedicatedServer.Tests;

internal static partial class Program
{
    private static double HeadingDeg(float fx, float fz)
    {
        return Math.Atan2(fx, fz) * (180.0 / Math.PI);
    }

    private static double AngleDeltaDeg(double a, double b)
    {
        double d = (a - b + 180.0) % 360.0;
        if (d < 0.0)
        {
            d += 360.0;
        }
        return Math.Abs(d - 180.0);
    }

    [Test("Wave7c.VehicleYawStepClampingAcrossLargeTurns")]
    private static void Wave7cVehicleYawStepClampingAcrossLargeTurns()
    {
        // 90 deg and 102 deg corner/spawn turns at 33 ms ticks must clamp <= 28 deg per tick
        // and converge smoothly in ~100-132 ms without ever exceeding 45 deg in < 100 ms.
        foreach (double turnDeg in new[] { 90.0, 102.0, -102.0 })
        {
            float fx = 0f;
            float fz = 1f;
            double rad = turnDeg * Math.PI / 180.0;
            float targetFx = (float)Math.Sin(rad);
            float targetFz = (float)Math.Cos(rad);

            bool reached = false;
            int ticks = 0;
            while (!reached && ticks < 10)
            {
                float nextFx, nextFz;
                reached = PlayoutClock.StepVehiclePlanarYaw(fx, fz, targetFx, targetFz, 33.0, out nextFx, out nextFz);
                double stepDeg = AngleDeltaDeg(HeadingDeg(nextFx, nextFz), HeadingDeg(fx, fz));
                Assert(stepDeg <= 28.05, $"33 ms yaw step ({stepDeg:F2} deg) must be <= 28 deg for {turnDeg} deg turn.");
                double len = Math.Sqrt((double)nextFx * nextFx + (double)nextFz * nextFz);
                Assert(Math.Abs(len - 1.0) < 1e-4, "Clamped vehicle forward vector must stay unit length.");
                fx = nextFx;
                fz = nextFz;
                ticks++;
            }

            Assert(reached && ticks == 4, $"Turn of {turnDeg} deg should converge in 4 ticks (~132 ms), got {ticks} (reached={reached}).");
            double finalErr = AngleDeltaDeg(HeadingDeg(fx, fz), HeadingDeg(targetFx, targetFz));
            Assert(finalErr < 0.1, $"Final yaw error {finalErr:F3} deg should converge to target.");
        }

        // dt scaling: 16.5 ms scales to 14 deg; 66 ms / 99 ms cap safely below 45 deg snap-turn gate.
        float fx16, fz16;
        Assert(!PlayoutClock.StepVehiclePlanarYaw(0f, 1f, 1f, 0f, 16.5, out fx16, out fz16), "16.5 ms cannot finish 90 deg turn in one step.");
        double step16 = AngleDeltaDeg(HeadingDeg(fx16, fz16), 0.0);
        Assert(Math.Abs(step16 - 14.0) < 0.2, $"16.5 ms step should scale to ~14 deg, got {step16:F2}.");

        float fx99, fz99;
        Assert(!PlayoutClock.StepVehiclePlanarYaw(0f, 1f, 1f, 0f, 99.0, out fx99, out fz99), "99 ms step caps < 45 deg.");
        double step99 = AngleDeltaDeg(HeadingDeg(fx99, fz99), 0.0);
        Assert(step99 <= 42.1 && step99 < 45.0, $"Single sub-100 ms update step ({step99:F2} deg) must stay < 45 deg snap-turn threshold.");

        // Zero dt holds current orientation without snapping.
        float fx0, fz0;
        Assert(!PlayoutClock.StepVehiclePlanarYaw(0f, 1f, 1f, 0f, 0.0, out fx0, out fz0), "Zero dt holds heading.");
        Assert(AngleDeltaDeg(HeadingDeg(fx0, fz0), 0.0) < 0.01, "Zero dt must not rotate.");
    }

    [Test("Wave7c.AntiDryVehicleCatchUpAndBriefDryCoasting")]
    private static void Wave7cAntiDryVehicleCatchUpAndBriefDryCoasting()
    {
        const double holdMs = 200.0;
        const double catchUpRate = 2.0;

        Assert(Math.Abs(PlayoutClock.VehicleCatchUpRate - 1.5) < 1e-9,
            "VehicleCatchUpRate must be lowered to 1.5.");
        Assert(Math.Abs(PlayoutClock.VehicleShownRate(200.0, holdMs, catchUpRate) - 1.0) < 1e-9,
            "At normal hold depth (200 ms), vehicle playout runs at 1.0x without catch-up.");
        Assert(Math.Abs(PlayoutClock.VehicleShownRate(300.0, holdMs, catchUpRate) - 1.0) < 1e-9,
            "At exact HoldMs + 100 ms boundary (300 ms), catch-up stays off.");
        Assert(Math.Abs(PlayoutClock.VehicleShownRate(301.0, holdMs, catchUpRate) - 1.5) < 1e-9,
            "Above HoldMs + 100 ms (> 300 ms), vehicle catch-up engages at 1.5x.");
        Assert(Math.Abs(PlayoutClock.VehicleShownRate(500.0, holdMs, 0.0) - 0.0) < 1e-9,
            "Disabled catchup-rate (< 1.0) stays respected.");

        // Shallow buffer (250 ms <= 300 ms) behind target advances at 1.0x real time instead of draining to dry.
        int how;
        long shownShallow = PlayoutClock.VehicleShown(9650L, 9600L, 10000L, holdMs, 33.0, catchUpRate, 250.0, 4, out how);
        Assert(how == PlayoutClock.Limited && shownShallow == 9650L + 33L + 1L,
            $"Shallow vehicle buffer must advance at 1.0x (got {shownShallow}, how={how}).");

        // Deep buffer (450 ms > 300 ms) engages 1.5x catch-up.
        long shownDeep = PlayoutClock.VehicleShown(9450L, 9400L, 10000L, holdMs, 33.0, catchUpRate, 450.0, 10, out how);
        Assert(how == PlayoutClock.Limited && shownDeep == 9450L + (long)(33.0 * 1.5) + 1L,
            $"Deep vehicle buffer must engage 1.5x catch-up (got {shownDeep}, how={how}).");

        // Even past CatchUpMostMs (LimitJump), VehicleShown steps smoothly instead of jumping across queued poses.
        long shownJumpGuard = PlayoutClock.VehicleShown(8000L, 8000L, 10000L, holdMs, 33.0, catchUpRate, 500.0, 5, out how);
        Assert(how == PlayoutClock.Limited && shownJumpGuard == 8000L + (long)(33.0 * 1.5) + 1L,
            $"Vehicle LimitJump must step smoothly at 1.5x instead of snapping (got {shownJumpGuard}, how={how}).");

        // Brief dry coasting: compute velocity from recent poses (15 m/s along +X) and coast <= 120 ms with clean decay.
        float vx, vz;
        Assert(PlayoutClock.ComputeVehicleVelocity(100f, 200f, 1000L, 100.495f, 200f, 1033L, out vx, out vz),
            "ComputeVehicleVelocity extracts 15 m/s planar velocity.");
        Assert(Math.Abs(vx - 15.0f) < 0.05f && Math.Abs(vz) < 0.01f, $"Expected vx~15 m/s, got ({vx}, {vz}).");

        float x = 100.495f;
        float z = 200f;
        double elapsed = 0.0;
        List<double> steps = new List<double>();
        for (int i = 0; i < 6; i++)
        {
            float nx, nz;
            if (PlayoutClock.StepVehicleDryCoast(x, z, vx, vz, elapsed, 33.0, out nx, out nz))
            {
                steps.Add(nx - x);
                x = nx;
                z = nz;
                elapsed = Math.Min(PlayoutClock.VehicleDryCoastMaxMs, elapsed + 33.0);
            }
        }

        Assert(steps.Count == 4, $"33 ms ticks over 120 ms window should coast for 4 ticks (0..33..66..99..120), got {steps.Count}.");
        Assert(steps[0] > steps[1] && steps[1] > steps[2] && steps[2] > steps[3] && steps[3] > 0.0,
            "Coasting displacement must decay monotonically each dry tick.");
        double totalCoast = x - 100.495f;
        Assert(totalCoast > 0.7 && totalCoast < 1.0, $"Total 120 ms damped coast at 15 m/s should be ~0.90 m, got {totalCoast:F3} m.");

        float afterX, afterZ;
        Assert(!PlayoutClock.StepVehicleDryCoast(x, z, vx, vz, 120.0, 33.0, out afterX, out afterZ),
            "Coasting stops unconditionally once 120 ms dry limit is reached.");
    }

    [Test("Wave7c.BoundaryStateRememberHandAndSweepDead")]
    private static void Wave7cBoundaryStateRememberHandAndSweepDead()
    {
        BoundaryStateStore store = new BoundaryStateStore(8);
        store.RememberKey("En|0|clock", "En|0|clock|12", false, id => true);
        store.RememberKey("Hd|10001", "Hd|10001|555|0|0|0", true, id => id == 10001uL);
        store.RememberKey("T|777|1", "T|777|1|0", false, id => id == 10001uL);
        store.RememberKey("Hd|20002", "Hd|20002|888|0|0|0", true, id => id == 10001uL);

        // Update Hd|10001 in place: count stays 4, order preserved, value updated.
        store.RememberKey("Hd|10001", "Hd|10001|0|0|0|0", true, id => id == 10001uL);
        Assert(store.Count == 4, $"In-place Hd update must not duplicate entry (count={store.Count}).");
        string hdLine;
        Assert(store.TryGetLine("Hd|10001", out hdLine) && hdLine == "Hd|10001|0|0|0|0",
            "In-place Hd update must retain latest empty-hand state.");

        List<string> ordered = store.OrderedLines();
        Assert(ordered[0] == "En|0|clock|12" && ordered[1] == "Hd|10001|0|0|0|0"
            && ordered[2] == "T|777|1|0" && ordered[3] == "Hd|20002|888|0|0|0",
            "In-place update must preserve entry order.");

        // Note Repeat entries for dead objects so SweepDead cleans mLastLine too.
        Assert(!store.Repeat("Hd|20002|0|0|0|0", true), "First Repeat records last line.");
        Assert(store.Repeat("Hd|20002|0|0|0|0", true), "Immediate repeat is detected before sweep.");

        // SweepDead removes dead 777 and 20002 while keeping global En|0|clock and live Hd|10001.
        int swept = store.SweepDead(id => id == 10001uL);
        Assert(swept == 2 && store.Count == 2, $"Expected 2 dead entries swept (777, 20002), got {swept}, remaining {store.Count}.");
        Assert(store.TryGetLine("Hd|10001", out _), "Live Sim hand state Hd|10001 survives SweepDead.");
        Assert(store.TryGetLine("En|0|clock", out _), "Global En|0|clock survives SweepDead.");
        Assert(!store.TryGetLine("Hd|20002", out _), "Dead Sim hand state Hd|20002 is swept cleanly.");
        Assert(!store.Repeat("Hd|20002|0|0|0|0", true), "SweepDead clears mLastLine for swept Hd|20002.");

        // Source-contract checks for ServerHostMain, TransformPlayout, and BoundaryState.
        string root = SolutionRoot();
        string serverHost = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "ServerHostMain.cs"));
        string playout = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "TransformPlayout.cs"));
        string boundary = File.ReadAllText(Path.Combine(root, "SimsOnlineServerHostMod", "BoundaryState.cs"));

        Assert(serverHost.Contains("++sHandResendCounter >= 3;", StringComparison.Ordinal),
            "sHandResendCounter interval must be lowered from 10 to 3 ticks.");
        Assert(serverHost.Contains("BoundaryState.Remember(key, line, true);", StringComparison.Ordinal),
            "PublishHands must remember latest Hd line in BoundaryState.");
        Assert(playout.Contains("PlayoutClock.VehicleCatchUpRate", StringComparison.Ordinal)
            && playout.Contains("PlayoutClock.VehicleShown(", StringComparison.Ordinal)
            && playout.Contains("PlayoutClock.StepVehicleDryCoast(", StringComparison.Ordinal)
            && playout.Contains("ClampVehicleYawMatrix(", StringComparison.Ordinal),
            "TransformPlayout must wire vehicle anti-dry rate, yaw limiting, and brief-dry coasting.");
        Assert(boundary.Contains("if (kind == \"Hd\")", StringComparison.Ordinal)
            && boundary.Contains("SacsRecorder.DescribeSnapshotObject(heldId, lines, announcedObjects);", StringComparison.Ordinal),
            "BoundaryState.Lines must announce non-zero held props for Hd snapshot lines.");
    }
}
