"""Offline unit and end-to-end tests for scripts/demo_headless_walk.py."""

from __future__ import annotations

import subprocess
import sys
import unittest
from pathlib import Path

try:
    from .demo_headless_walk import (
        REPO_ROOT,
        main,
        parse_admin_metrics,
        parse_sim_animation,
        parse_vp_rt,
    )
except ImportError:
    from demo_headless_walk import (
        REPO_ROOT,
        main,
        parse_admin_metrics,
        parse_sim_animation,
        parse_vp_rt,
    )


class DemoHeadlessWalkTests(unittest.TestCase):
    def test_help_exits_zero(self) -> None:
        result = subprocess.run(
            [sys.executable, str(Path(__file__).resolve().with_name("demo_headless_walk.py")), "--help"],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("--offline-self-test", result.stdout)

    def test_parse_sim_animation_and_nine_field_vp_rt(self) -> None:
        rt = "0|Rt|5|1001|2|0123456789abcdef|2000"
        vp = "0|Vp|rt|5|1001|0|2147483648|410|0|100"
        encoded = f"[{rt.encode('utf-8').hex()},{vp.encode('utf-8').hex()}]"
        lines = parse_sim_animation([encoded])
        self.assertEqual(lines, [rt, vp])
        parsed = parse_vp_rt(lines[1])
        self.assertEqual(
            parsed,
            {
                "corr": 5,
                "actor": 1001,
                "leg_index": 0,
                "path_type": "2147483648",
                "x_cm": 410,
                "y_cm": 0,
                "z_cm": 100,
            },
        )
        with self.assertRaises(ValueError):
            parse_vp_rt("0|Vp|rt|5|1001|0|0|100|0")

    def test_parse_admin_metrics(self) -> None:
        report = "totals|joins_completed=2|tick_drops_during_join=0|outbound_drops=0|navigate_requests=2|plans_served=2"
        metrics = parse_admin_metrics(report)
        self.assertEqual(metrics["tick_drops_during_join"], "0")
        self.assertEqual(metrics["plans_served"], "2")

    def test_offline_self_test_end_to_end(self) -> None:
        self.assertEqual(main(["--offline-self-test"]), 0)


if __name__ == "__main__":
    unittest.main()
