"""Verify active-worktree selection using an isolated Git inventory and real run receipts."""
import json
import os
import sys
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest import mock

from tools.command_center import collectors


class ActiveRunTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.main = self.root / "SimsOnline"
        self.active = self.root / "testing checkout"
        self.other = self.root / "another checkout"
        self.listed = {self.main: "", self.active: "", self.other: ""}
        self.now = datetime.now(timezone.utc).replace(microsecond=0)
        self.since = self.now - timedelta(minutes=5)
        for checkout, run_id in zip(self.listed, ["main-run", "active-run", "other-run"]):
            self.write_run(checkout, run_id)
        (self.main / ".git").mkdir()
        for checkout in (self.active, self.other):
            (checkout / ".git").write_text("gitdir: fixture\n", encoding="utf-8")
        env = mock.patch.dict(os.environ, {"SIMCC_PROBE": "on"})
        env.start()
        self.addCleanup(env.stop)
        identity = mock.patch.object(collectors, "reader_process_matches",
                                     side_effect=lambda pid, created: (pid, created) == (321, 99991))
        self.matches = identity.start()
        self.addCleanup(identity.stop)

    @staticmethod
    def run_dir(checkout):
        return checkout / ".omo" / "run"

    def write_run(self, checkout, run_id):
        folder = self.run_dir(checkout) / "scenarios" / run_id
        folder.mkdir(parents=True)
        (folder / "records.json").write_text('[{"failures":[]}]', encoding="utf-8")

    def claim(self, declared=None, *, since=None, ended=False, checkout=None):
        header = f"race lab {(since or self.since).isoformat()} two-client test"
        lines = [header]
        if declared is not None:
            lines.append(f"worktree {declared}")
        if ended:
            lines.append(f"ended {self.now.isoformat()}")
        (self.run_dir(checkout or self.main) / "stack-claim.txt").write_text("\n".join(lines), encoding="utf-8")

    def reader(self, checkout, **overrides):
        run = self.run_dir(checkout)
        receipt = dict(by="boot", claim="race lab", rows=str(run / "gc-watch.jsonl"),
                       started=(self.since + timedelta(seconds=10)).timestamp(), pid=321, created=99991)
        receipt.update(overrides)
        (run / "gc-watch.reader.json").write_text(json.dumps(receipt), encoding="utf-8")

    def git(self, repo, args):
        self.assertIn(repo, self.listed)
        self.assertEqual(args, ["worktree", "list", "--porcelain"])
        listing = "\n\n".join(f"worktree {path}\nHEAD abcdef\nbranch refs/heads/example{detail}"
                              for path, detail in self.listed.items())
        return 0, listing, ""

    def dashboard(self, root=None, **options):
        config = collectors.CollectorConfig(repo_root=root or self.main, cache_ttl_s=0,
                                            follow_claim=True, **options)
        return collectors.Collectors(config, git_runner=self.git)

    def assert_run(self, dashboard, checkout, run_id):
        self.assertEqual(dashboard._live_run_dir(), self.run_dir(checkout))
        panel = dashboard.runs(run_id)
        self.assertEqual(Path(panel["run_worktree"]).expanduser(), checkout)
        self.assertEqual([row["run_id"] for row in panel["runs"]], [run_id])
        self.assertEqual(panel["runs"][0]["passed"], 1)
        self.assertEqual(panel["selected"]["run_id"], run_id)

    def test_declared_registered_checkout_wins_without_a_reader_or_live_probes(self):
        self.claim(self.active)
        # The noncanonical checkout's own claim must never redirect the dashboard.
        self.claim(self.other, checkout=self.other)
        with mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"}):
            dashboard = self.dashboard(root=self.other)
            self.assert_run(dashboard, self.active, "active-run")
        self.matches.assert_not_called()
        with self.assertRaises(PermissionError):
            dashboard.gate.read_text(self.active / ".git")

    def test_presentation_interest_uses_only_named_campaign_in_claimed_worktree(self):
        self.claim(self.active)
        local = self.run_dir(self.main) / "trial-a"
        local.mkdir()
        (local / "census-join-interest.json").write_text("{}", encoding="utf-8")
        with mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"}):
            dashboard = self.dashboard()
            panel = dashboard.presentation_interest("trial-a")
            self.assertEqual(Path(panel["run_worktree"]).expanduser(), self.active)
            self.assertEqual(panel["status"], "not_captured")
            # Another allowed checkout's campaign must not be reachable via a junction.
            link = self.run_dir(self.active) / "trial-a"
            if sys.platform == "win32":
                import _winapi
                _winapi.CreateJunction(str(local), str(link))
            else:
                link.symlink_to(local, target_is_directory=True)
            self.assertEqual(dashboard.presentation_interest("trial-a")["status"], "artifact_refused")
        self.matches.assert_not_called()

    def test_foreign_prunable_stale_ended_and_future_claims_stay_local(self):
        foreign = self.root / "unregistered"
        self.write_run(foreign, "foreign-run")
        self.reader(self.active)
        for label, target, since, ended, git_detail in [
            ("unknown", foreign, self.since, False, ""),
            ("relative", Path("testing checkout"), self.since, False, ""),
            ("prunable", self.active, self.since, False, "\nprunable fixture"),
            ("stale", self.active, self.now - timedelta(days=1), False, ""),
            ("ended", self.active, self.since, True, ""),
            ("future", self.active, self.now + timedelta(hours=1), False, ""),
        ]:
            with self.subTest(label=label):
                self.listed[self.active] = git_detail
                self.claim(target, since=since, ended=ended)
                self.assert_run(self.dashboard(), self.main, "main-run")
        self.matches.assert_not_called()

    def test_registered_link_to_an_unregistered_run_directory_is_rejected(self):
        checkout = self.root / "linked"
        run = self.run_dir(checkout)
        run.parent.mkdir(parents=True)
        foreign = self.root / "unregistered"
        self.write_run(foreign, "foreign-run")
        if sys.platform == "win32":
            import _winapi
            _winapi.CreateJunction(str(self.run_dir(foreign)), str(run))
        else:
            run.symlink_to(self.run_dir(foreign), target_is_directory=True)
        self.listed[checkout] = ""
        self.claim(checkout)
        self.assert_run(self.dashboard(), self.main, "main-run")

    def test_legacy_claim_requires_unique_matching_live_boot_reader(self):
        self.claim()
        self.reader(self.active)
        self.assert_run(self.dashboard(), self.active, "active-run")
        self.matches.assert_called_with(321, 99991)
        self.reader(self.other)
        self.assert_run(self.dashboard(), self.main, "main-run")

    def test_legacy_receipt_must_match_claim_time_rows_and_pid_incarnation(self):
        self.claim()
        for changes in [
            {"claim": "another owner"}, {"by": "watch"},
            {"rows": str(self.run_dir(self.other) / "gc-watch.jsonl")},
            {"started": (self.since - timedelta(seconds=1)).timestamp()},
            {"started": (self.now + timedelta(hours=1)).timestamp()},
            {"started": True}, {"pid": "321"}, {"created": None},
            {"pid": 322}, {"created": 99990},
        ]:
            with self.subTest(changes=changes):
                self.reader(self.active, **changes)
                self.assert_run(self.dashboard(), self.main, "main-run")
        self.matches.assert_any_call(321, 99990)

    def test_disabled_probing_cannot_infer_an_old_claim_from_a_reader(self):
        self.claim()
        self.reader(self.active)
        self.assert_run(self.dashboard(probe_live=False), self.main, "main-run")
        with mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"}):
            self.assert_run(self.dashboard(), self.main, "main-run")
        self.matches.assert_not_called()

    def test_automatic_dashboard_follows_claim_but_explicit_root_stays_pinned(self):
        self.claim(self.active)
        os.environ.pop("SIMCC_REPO_ROOT", None)
        module = self.main / "tools" / "command_center" / "collectors.py"
        with mock.patch.object(collectors, "__file__", str(module)):
            self.assert_run(collectors.Collectors(git_runner=self.git), self.active, "active-run")
        with mock.patch.dict(os.environ, {"SIMCC_REPO_ROOT": str(self.other)}):
            self.assert_run(collectors.Collectors(git_runner=self.git), self.other, "other-run")
        pinned = collectors.CollectorConfig(repo_root=self.main, cache_ttl_s=0)
        self.assert_run(collectors.Collectors(pinned, git_runner=self.git), self.main, "main-run")
