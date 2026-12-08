"""Offline tests for public Triage, Preflight, Failing-Only Scenarios, and Run Comparison."""

from __future__ import annotations

import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest import mock

PACKAGE_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT_ANCHOR = PACKAGE_DIR.parents[1]
if str(REPO_ROOT_ANCHOR) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT_ANCHOR))

from tools.command_center.collectors import CollectorConfig, Collectors  # noqa: E402


class _TriageFixture:
    def __init__(self, test: unittest.TestCase) -> None:
        holder = tempfile.TemporaryDirectory()
        test.addCleanup(holder.cleanup)
        self.root = Path(holder.name).resolve()
        self.repo = self.root / "SimsOnline"
        self.mirror = self.root / "Sims3Online"
        self.repo.mkdir()
        self.mirror.mkdir()

        (self.repo / "scenarios").mkdir()
        (self.repo / "scenarios" / "late-join-bed.json").write_text(
            json.dumps({"name": "late-join-bed", "summary": "Bed wake sync", "expect": "known-failing: issue-bed"}),
            encoding="utf-8",
        )
        (self.repo / "scenarios" / "phone-standing.json").write_text(
            json.dumps({"name": "phone-standing", "summary": "Phone browse", "expect": "pass"}),
            encoding="utf-8",
        )

        run_dir = self.repo / ".omo" / "run"
        scen_run = run_dir / "scenarios" / "20261206-140000"
        scen_run.mkdir(parents=True)
        (run_dir / "motion" / "211734").mkdir(parents=True)
        (scen_run / "records.json").write_text(
            json.dumps(
                [
                    {"name": "late-join-bed", "failures": ["motion: 1 event"], "expect": "pass", "motion": ".omo/run/motion/211734"},
                    {"name": "fridge-snack", "failures": [], "expect": "known-failing: fridge-sync", "motion": ".omo/run/motion/211350"},
                    {"name": "phone-standing", "failures": [], "expect": "pass"},
                ]
            ),
            encoding="utf-8",
        )
        (run_dir / "motion" / "211734" / "events.txt").write_text(
            "12:00:01 Pablo kStop_Hard stalled by RouteSlotCoordinator\n"
            "12:00:02 Pablo mirror Pz snap 0.69 m by CopyReconcile\n"
            "12:00:03 Jennifer loopIdle from another task by MethodSwap\n",
            encoding="utf-8",
        )

        # Older baseline run vs newer candidate run for compare_runs
        scen_prev = run_dir / "scenarios" / "20261206-120000"
        scen_prev.mkdir(parents=True)
        (run_dir / "motion" / "211000").mkdir(parents=True)
        (scen_prev / "records.json").write_text(
            json.dumps(
                [
                    {"name": "late-join-bed", "failures": ["motion: 2 events"], "expect": "pass", "motion": ".omo/run/motion/211000"},
                    {"name": "phone-standing", "failures": ["stalled"], "expect": "pass"},
                ]
            ),
            encoding="utf-8",
        )
        (run_dir / "motion" / "211000" / "events.txt").write_text(
            "11:00:01 Pablo kStop_Hard stalled by RouteSlotCoordinator\n"
            "11:00:02 Pablo frame 2400 ms: hang\n"
            "11:00:03 Jennifer kStop_Hard stalled by RouteSlotCoordinator\n",
            encoding="utf-8",
        )

        (self.repo / "SimsOnlineServerHostMod").mkdir()
        (self.repo / "SimsOnlineServerHostMod" / "BuildStamp.cs").write_text(
            'public const string BuildStamp = "abc123@2026-12-06";\n', encoding="utf-8"
        )
        (self.repo / "SimsOnlineServerHostMod" / "NoForkAuthorityHook.cs").write_text("// hook\n", encoding="utf-8")
        (self.repo / "fork" / "SimsOnlineHooks").mkdir(parents=True)
        (run_dir / "server-state.json").write_text(json.dumps({"mod_build": "abc123@2026-12-06"}), encoding="utf-8")
        (run_dir / "client-state.json").write_text(json.dumps({"mod_build": "stale999@2026-12-05"}), encoding="utf-8")

    def collectors(self, *, free_gb: float = 50.0) -> Collectors:
        free_bytes = int(free_gb * (1 << 30))
        return Collectors(
            CollectorConfig(
                repo_root=self.repo,
                mirror_root=self.mirror,
                probe_live=False,
                cache_ttl_s=0.0,
            ),
            git_runner=lambda _r, _a: (0, "", ""),
            disk_usage=lambda _p: (100 * (1 << 30), 50 * (1 << 30), free_bytes),
            diagnostic_runner=lambda _r, _n: {"ok": False, "skipped": True},
            gh_runner=lambda _r, _a: {"ok": False, "skipped": True},
        )


class TriageAndComparisonTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env_patch = mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"})
        self.env_patch.start()
        self.addCleanup(self.env_patch.stop)
        self.fx = _TriageFixture(self)

    def test_triage_clustering_preflight_and_failing_only_scenarios(self) -> None:
        cc = self.fx.collectors(free_gb=50.0)
        scens = cc.scenarios(failing_only=True)
        self.assertEqual(scens["filtered"], 1)
        self.assertIn("late-join-bed", scens["failing_only_wave_command"])

        triage = cc.triage()
        self.assertEqual(triage["run_id"], "20261206-140000")
        self.assertGreater(triage["lines_scanned"], 0)
        self.assertEqual(triage["cluster_count"], 3)
        self.assertEqual(triage["failing_scenarios"], ["late-join-bed"])
        self.assertEqual(triage["fixed_candidates"], ["fridge-snack"])
        self.assertFalse(triage["preflight"]["ready"])
        self.assertIn("build_stamp_mismatch", triage["preflight"]["blocked_reasons"])

        cc_low = self.fx.collectors(free_gb=6.5)
        low_triage = cc_low.triage()
        self.assertIn("disk_below_10gb", low_triage["preflight"]["blocked_reasons"])

    def test_compare_runs_computes_cluster_and_frame_stall_deltas(self) -> None:
        cc = self.fx.collectors()
        cmp_res = cc._phase2_suite().compare_runs(run_a="20261206-120000", run_b="20261206-140000")
        self.assertEqual(cmp_res["fixed_scenarios"], ["phone-standing"])
        self.assertEqual(cmp_res["newly_failing"], [])
        self.assertEqual(cmp_res["frame_stalls"]["count_a"], 1)
        self.assertEqual(cmp_res["frame_stalls"]["count_b"], 0)
        self.assertEqual(cmp_res["frame_stalls"]["delta"], -1)
        self.assertEqual(cmp_res["frame_stalls"]["max_ms_a"], 2400.0)


if __name__ == "__main__":
    unittest.main(verbosity=1)
