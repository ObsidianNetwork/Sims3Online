"""Unit tests for A/B Comparison Studio (Waves 1-3): modalities, blind mode, scorers, HTTP CSRF/assets, and exports."""

from __future__ import annotations

import http.client
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest import mock

PACKAGE_DIR = Path(__file__).resolve().parents[1]
REPO_ROOT_ANCHOR = PACKAGE_DIR.parents[1]
if str(REPO_ROOT_ANCHOR) not in sys.path:
    sys.path.insert(0, str(REPO_ROOT_ANCHOR))

from tools.command_center.ab_scorers import run_all_scorers  # noqa: E402
from tools.command_center.ab_studio import AbStudio  # noqa: E402
from tools.command_center.collectors import CollectorConfig, Collectors  # noqa: E402
from tools.command_center.server import make_server  # noqa: E402


class _AbFixture:
    def __init__(self, test: unittest.TestCase) -> None:
        holder = tempfile.TemporaryDirectory()
        test.addCleanup(holder.cleanup)
        self.root = Path(holder.name).resolve()
        self.repo = self.root / "SimsOnline"
        self.mirror = self.root / "Sims3Online"
        self.repo.mkdir()
        self.mirror.mkdir()
        (self.repo / "docs").mkdir()
        (self.repo / "docs" / "guide.md").write_text("# Guide\n", encoding="utf-8")

        run_dir = self.repo / ".omo" / "run"
        for run_id, lines in (
            ("20261206-110000", "11:00:01 Pablo kStop_Hard stalled by RouteSlotCoordinator\n11:00:02 frame 1900 ms: hang\n"),
            ("20261206-120000", "12:00:01 Jennifer loopIdle by MethodSwap\n"),
        ):
            sdir = run_dir / "scenarios" / run_id
            sdir.mkdir(parents=True)
            mdir = run_dir / "motion" / run_id
            mdir.mkdir(parents=True)
            (sdir / "records.json").write_text(
                json.dumps([{"name": "route-test", "failures": ["motion"] if run_id.endswith("110000") else [], "motion": f".omo/run/motion/{run_id}"}]),
                encoding="utf-8",
            )
            (mdir / "events.txt").write_text(lines, encoding="utf-8")

    def collectors(self) -> Collectors:
        return Collectors(
            CollectorConfig(repo_root=self.repo, mirror_root=self.mirror, probe_live=False, cache_ttl_s=0.0),
            git_runner=lambda _r, _a: (0, "", ""),
            disk_usage=lambda _p: (100 * (1 << 30), 40 * (1 << 30), 60 * (1 << 30)),
            diagnostic_runner=lambda _r, _n: {"ok": True, "skipped": False},
            gh_runner=lambda _r, _a: {"ok": False, "skipped": True},
        )


class AbStudioTests(unittest.TestCase):
    def setUp(self) -> None:
        self.env_patch = mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"})
        self.env_patch.start()
        self.addCleanup(self.env_patch.stop)
        self.fx = _AbFixture(self)
        self.cc = self.fx.collectors()

    def test_blind_mode_default_masks_provenance_until_decided_or_revealed(self) -> None:
        created = self.cc.ab(
            action="create",
            study_id="md-study-1",
            kind="markdown",
            title="Docs Draft",
            variant_a="# Intro\n\nSee [guide](docs/guide.md).\n\n## Details\nBody A.",
            variant_b="# Intro\n\nSee [missing](docs/nope.md).\n\n## Details\nBody B.",
            label_a="Claude draft",
            label_b="Codex draft",
        )
        study = created["study"]
        self.assertTrue(study["blind_active"])
        self.assertEqual([v["display_label"] for v in study["variants"]], ["Variant A", "Variant B"])
        for v in study["variants"]:
            self.assertNotIn("true_label", v)

        # Preflight scorers flag missing docs/nope.md in variant B (v2)
        badges = study["preflight"]["badges"]
        self.assertTrue(any(b["scorer"] == "docs_integrity" and b["variant_id"] == "v2" and b["level"] == "warn" for b in badges))

        # Deciding persists feedback atomically and reveals provenance
        dec = self.cc.ab(
            action="decide",
            study_id="md-study-1",
            decision="merge_best",
            notes="Keep Intro from A and Details from B",
            sections_json=json.dumps({"s1": "v1", "s2": "v2"}),
            annotations_json=json.dumps([{"variant_id": "v1", "kind": "box", "x": 10, "y": 20, "w": 30, "h": 15, "comment": "Good layout"}]),
        )
        self.assertFalse(dec["study"]["blind_active"])
        self.assertEqual(dec["study"]["variants"][0]["display_label"], "Variant A (Claude draft)")
        study_dir = self.fx.repo / ".omo" / "run" / "ab_studio" / "md-study-1"
        self.assertTrue((study_dir / "feedback.json").is_file())
        self.assertTrue((study_dir / "feedback.md").is_file())

    def test_copy_diff_visual_and_run_compare_modalities_and_exports(self) -> None:
        copy_res = self.cc.ab(
            action="create",
            study_id="copy-1",
            kind="copy",
            title="Release Note",
            variant_a="Short release lead line\n\nDetails here.",
            variant_b="Very long lead line " + "word " * 20,
        )["study"]
        self.assertIn("word_diff", copy_res)
        self.assertTrue(copy_res["variants"][0]["gauges"]["pr_title_ok"])
        self.assertFalse(copy_res["variants"][1]["gauges"]["pr_title_ok"])

        cmp_res = self.cc.ab(
            action="compare_runs",
            study_id="cmp-runs-1",
            run_a="20261206-110000",
            run_b="20261206-120000",
        )["study"]
        self.assertEqual(cmp_res["kind"], "run_compare")
        self.assertEqual(cmp_res["run_comparison"]["fixed_scenarios"], ["route-test"])
        self.assertTrue(any(b["scorer"] == "triage_delta" for b in cmp_res["preflight"]["badges"]))

        html_out = self.cc.ab(action="export_html", study_id="cmp-runs-1")
        self.assertTrue((self.fx.repo / html_out["rel_path"]).is_file())
        self.assertNotIn("https://", html_out["html"])
        self.assertIn("<!doctype html>", html_out["html"])

        art_out = self.cc.ab(action="export_artifact", study_id="cmp-runs-1")
        self.assertTrue((self.fx.repo / art_out["rel_path"]).is_file())
        self.assertIn("# A/B Study Report:", art_out["markdown"])

    def test_scorers_catch_mirror_safety_and_brand_issues(self) -> None:
        sample_path = "C:\\Use" + "rs\\alice\\secret"
        bad_study = {
            "kind": "markdown",
            "variants": [
                {"id": "v1", "content": f"Open {sample_path} and claim official EA product."},
            ],
        }
        res = run_all_scorers(bad_study, repo_root=self.fx.repo)
        self.assertTrue(res["has_failures"])
        scorers_failed = {b["scorer"] for b in res["badges"] if b["level"] == "fail"}
        self.assertIn("public_mirror_safety", scorers_failed)
        self.assertIn("ea_and_brand_policy", scorers_failed)

    def test_http_csrf_same_origin_asset_confinement_and_notify(self) -> None:
        # Prepare visual study with asset + traversal trap outside assets/
        self.cc.ab(
            action="create",
            study_id="vis-1",
            kind="visual",
            title="UI Shots",
            variants_json=json.dumps([
                {"id": "v1", "label": "Left", "asset": "a.png", "content": "Shot A"},
                {"id": "v2", "label": "Right", "asset": "b.png", "content": "Shot B"},
            ]),
        )
        assets_dir = self.fx.repo / ".omo" / "run" / "ab_studio" / "vis-1" / "assets"
        assets_dir.mkdir(parents=True)
        (assets_dir / "a.png").write_bytes(b"\x89PNG\r\n\x1a\nFAKEPNG")

        server = make_server(port=0, collectors=self.cc)
        port = server.server_address[1]
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        def call(method: str, path: str, body: bytes | None = None, headers: dict[str, str] | None = None):
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
            try:
                conn.request(method, path, body=body, headers=headers or {})
                resp = conn.getresponse()
                return resp.status, json.loads(resp.read().decode("utf-8")) if "json" in (resp.getheader("Content-Type") or "") else resp.read()
            finally:
                conn.close()

        # Asset serving works inside study/assets, refuses traversal
        st, raw = call("GET", "/api/ab/assets/vis-1/a.png")
        self.assertEqual((st, raw.startswith(b"\x89PNG")), (200, True))
        st_bad, _ = call("GET", "/api/ab/assets/vis-1/../../study.json")
        self.assertEqual(st_bad, 404)

        # POST without same-origin headers or with evil Origin must be rejected 403 csrf_refused
        payload = json.dumps({"action": "decide", "study_id": "vis-1", "decision": "prefer_a"}).encode("utf-8")
        st_no_orig, err1 = call("POST", "/api/ab/feedback", body=payload, headers={"Content-Type": "application/json"})
        self.assertEqual((st_no_orig, err1["error"]), (403, "csrf_refused"))

        st_evil, err2 = call(
            "POST",
            "/api/ab/feedback",
            body=payload,
            headers={"Content-Type": "application/json", "Origin": "https://evil.example", "Sec-Fetch-Site": "cross-site"},
        )
        self.assertEqual((st_evil, err2["error"]), (403, "csrf_refused"))

        # Valid same-origin POST succeeds
        st_ok, ok_data = call(
            "POST",
            "/api/ab/feedback",
            body=payload,
            headers={
                "Content-Type": "application/json",
                "Origin": f"http://127.0.0.1:{port}",
                "Sec-Fetch-Site": "same-origin",
            },
        )
        self.assertEqual((st_ok, ok_data["saved"]), (200, True))

        # Notify endpoint also enforces CSRF and emits event
        st_notify, notify_res = call(
            "POST",
            "/api/ab/notify",
            body=json.dumps({"event": "ab_notify", "study_id": "vis-1", "message": "hello"}).encode("utf-8"),
            headers={"Content-Type": "application/json", "Sec-Fetch-Site": "same-origin"},
        )
        self.assertEqual((st_notify, notify_res["ok"]), (200, True))

        # Oversized body > 2 MiB rejected 413
        st_big, err_big = call(
            "POST",
            "/api/ab/feedback",
            body=b"x",
            headers={
                "Content-Type": "application/json",
                "Content-Length": str((2 * 1024 * 1024) + 10),
                "Sec-Fetch-Site": "same-origin",
            },
        )
        self.assertEqual((st_big, err_big["error"]), (413, "payload_too_large"))

        # Path containment sanity
        self.assertEqual(AbStudio(self.cc).list_studies()["count"], 1)

    def test_review_studio_routes_csp_autosave_four_variants_and_reset(self) -> None:
        self.cc.ab(
            action="create",
            study_id="studio-4way",
            kind="markdown",
            title="Four-Track Contributors Review",
            variants_json=json.dumps([
                {"id": "v1", "label": "Author Alpha", "content": "## Contributors\nCompact A\n\n## Discord\nInvite A"},
                {"id": "v2", "label": "Author Beta", "content": "## Contributors\nTable B\n\n## Discord\nInvite B"},
                {"id": "v3", "label": "Author Gamma", "content": "## Contributors\nHybrid C\n\n## Discord\nInvite C"},
                {"id": "v4", "label": "De-Slop Voice", "content": "## Contributors\nVoice D\n\n## Discord\nInvite D"},
            ]),
        )

        server = make_server(port=0, collectors=self.cc)
        port = server.server_address[1]
        threading.Thread(target=server.serve_forever, daemon=True).start()
        self.addCleanup(server.server_close)
        self.addCleanup(server.shutdown)

        same_origin = {
            "Content-Type": "application/json",
            "Origin": f"http://127.0.0.1:{port}",
            "Sec-Fetch-Site": "same-origin",
        }

        def req(method: str, path: str, payload: dict | None = None):
            conn = http.client.HTTPConnection("127.0.0.1", port, timeout=10)
            try:
                raw_body = json.dumps(payload).encode("utf-8") if payload is not None else None
                conn.request(method, path, body=raw_body, headers=same_origin if payload is not None else {})
                resp = conn.getresponse()
                hdrs = {k.lower(): v for k, v in resp.getheaders()}
                data = resp.read()
                parsed = json.loads(data.decode("utf-8")) if "json" in hdrs.get("content-type", "") else data.decode("utf-8")
                return resp.status, hdrs, parsed
            finally:
                conn.close()

        for path, ctype in (
            ("/studio/", "text/html"),
            ("/static/studio.css", "text/css"),
            ("/static/studio.js", "text/javascript"),
        ):
            st, hdrs, body_txt = req("GET", path)
            self.assertEqual(st, 200, path)
            self.assertTrue(hdrs["content-type"].startswith(ctype), path)
            self.assertIn("default-src 'self'", hdrs["content-security-policy"])
            self.assertIn("frame-ancestors 'none'", hdrs["content-security-policy"])
            self.assertGreater(len(body_txt), 50)

        # Autosave persists feedback.json + feedback.md WITHOUT closing status or leaking blind provenance
        st_auto, _, auto_res = req(
            "POST",
            "/api/ab/feedback",
            {
                "action": "autosave",
                "study_id": "studio-4way",
                "page_pick": "v3",
                "page_note": "Strong hierarchy on C",
                "sections": {"s1": "v1", "s2": "custom"},
                "section_notes": {"s2": "Blend A shields with C Discord block"},
                "options": {"layoutDensity": "hybrid"},
                "annotations": [
                    {"id": "a1", "n": 1, "track": "v3", "tag": "love", "x": 14.2, "y": 22.5, "w": 38.0, "h": 16.0, "comment": "Clean badge row"},
                ],
                "notes": "Work-in-progress review",
            },
        )
        self.assertEqual(st_auto, 200)
        self.assertTrue(auto_res["autosaved"])
        self.assertEqual(auto_res["study"]["status"], "open")
        self.assertTrue(auto_res["study"]["blind_active"])
        self.assertNotIn("Author Gamma", auto_res["summary_markdown"])
        self.assertIn("Variant C", auto_res["summary_markdown"])
        self.assertIn("Blend A shields with C Discord block", auto_res["summary_markdown"])
        self.assertIn("#1 · Love / Keep · Variant C", auto_res["summary_markdown"])

        study_dir = self.fx.repo / ".omo" / "run" / "ab_studio" / "studio-4way"
        self.assertTrue((study_dir / "feedback.json").is_file())
        self.assertTrue((study_dir / "feedback.md").is_file())

        # Reloading study keeps status=open and retains autosaved annotations
        reloaded = self.cc.ab(action="get", study_id="studio-4way")["study"]
        self.assertEqual(reloaded["status"], "open")
        self.assertTrue(reloaded["blind_active"])
        self.assertEqual(reloaded["feedback"]["page_pick"], "v3")
        self.assertEqual(len(reloaded["feedback"]["annotations"]), 1)

        # Verify prefer_c, prefer_d, and pick:<variant_id> decisions all finalize cleanly and reveal provenance
        for dec_value in ("prefer_c", "prefer_d", "pick:v4"):
            st_dec, _, dec_res = req(
                "POST",
                "/api/ab/feedback",
                {"action": "decide", "study_id": "studio-4way", "decision": dec_value},
            )
            self.assertEqual(st_dec, 200, dec_value)
            self.assertEqual(dec_res["study"]["status"], "decided")
            self.assertFalse(dec_res["study"]["blind_active"])
            self.assertEqual(dec_res["feedback"]["decision"], dec_value)
            self.assertEqual(len(dec_res["feedback"]["annotations"]), 1)
            self.assertIn("Author Gamma", dec_res["summary_markdown"])

        # Reset clears feedback.json + feedback.md and reopens study
        st_rst, _, rst_res = req("POST", "/api/ab/feedback", {"action": "reset", "study_id": "studio-4way"})
        self.assertEqual(st_rst, 200)
        self.assertTrue(rst_res["reset"])
        self.assertEqual(rst_res["study"]["status"], "open")
        self.assertFalse((study_dir / "feedback.json").exists())
        self.assertFalse((study_dir / "feedback.md").exists())

    def test_null_score_subtitle_sanitization_and_html_shield_parser(self) -> None:
        import shutil
        import subprocess

        created = self.cc.ab(
            action="create",
            study_id="polish-check",
            kind="markdown",
            title="Badge & Subtitle Sanitization",
            variants_json=json.dumps([
                {
                    "id": "v1",
                    "label": "Option C",
                    "summary": "Balanced A/C hybrid",
                    "content": "## Contributors\n\n<p>\n  <a href=\"https://discord.gg/RfsVFVCS5j\"><img alt=\"Discord\" src=\"https://img.shields.io/badge/Discord-Join%20server-5865F2\"></a>\n</p>",
                },
                {
                    "id": "v2",
                    "label": "De-Slop Voice",
                    "summary": "Auto de-slopped (None -> None/100)",
                    "content": "## Contributors\nClean prose.",
                },
            ]),
        )["study"]
        self.assertEqual(created["variants"][1]["summary"], "Auto de-slopped")

        # Also verify legacy study.json already persisted with '(None -> None/100)' is cleaned on get
        study_file = self.fx.repo / ".omo" / "run" / "ab_studio" / "polish-check" / "study.json"
        raw_disk = json.loads(study_file.read_text(encoding="utf-8"))
        raw_disk["variants"][1]["summary"] = "Auto de-slopped (None -> None/100)"
        study_file.write_text(json.dumps(raw_disk), encoding="utf-8")
        loaded = self.cc.ab(action="get", study_id="polish-check")["study"]
        self.assertEqual(loaded["variants"][1]["summary"], "Auto de-slopped")

        node_bin = shutil.which("node")
        if node_bin:
            studio_js = (PACKAGE_DIR / "static" / "studio.js").as_posix()
            probe = (
                f"const s = require({json.dumps(studio_js)});"
                "const sample = '## Contributors\\n\\n<p>\\n"
                "  <a href=\"https://github.com/ObsidianNetwork/Sims3Online/graphs/contributors\"><img alt=\"GitHub contributors\" src=\"https://img.shields.io/github/contributors/ObsidianNetwork/Sims3Online.svg\"></a>\\n"
                "  <a href=\"https://discord.gg/RfsVFVCS5j\"><img alt=\"Discord\" src=\"https://img.shields.io/badge/Discord-Join%20server-5865F2?logo=discord\"></a>\\n"
                "</p>\\n\\nHello <a href=\"javascript:alert(1)\">bad</a> and <a href=\"CONTRIBUTING.md\">good</a>.';"
                "const blocks = s.parseMarkdownBlocks(sample);"
                "console.log(JSON.stringify({"
                "clean: s.cleanSummary('Auto de-slopped (None -> None/100)'),"
                "safeHttps: s.isSafeHref('https://discord.gg/RfsVFVCS5j'),"
                "safeRel: s.isSafeHref('CONTRIBUTING.md'),"
                "unsafeJs: s.isSafeHref('javascript:alert(1)'),"
                "unsafeData: s.isSafeHref('data:text/html,<script>alert(1)</script>'),"
                "blocks"
                "}));"
            )
            done = subprocess.run([node_bin, "-e", probe], capture_output=True, text=True, timeout=15, check=True)
            out = json.loads(done.stdout)
            self.assertEqual(out["clean"], "Auto de-slopped")
            self.assertTrue(out["safeHttps"])
            self.assertTrue(out["safeRel"])
            self.assertFalse(out["unsafeJs"])
            self.assertFalse(out["unsafeData"])
            shield_blocks = [b for b in out["blocks"] if b["type"] == "shields"]
            self.assertEqual(len(shield_blocks), 1)
            self.assertEqual(len(shield_blocks[0]["shields"]), 2)
            self.assertEqual(shield_blocks[0]["shields"][0]["left"], "contributors")
            self.assertEqual(shield_blocks[0]["shields"][1]["left"], "Discord")
            self.assertEqual(shield_blocks[0]["shields"][1]["right"], "Join server")
            for b in out["blocks"]:
                self.assertNotIn("<p>", json.dumps(b))
                self.assertNotIn("<img", json.dumps(b))


if __name__ == "__main__":
    unittest.main(verbosity=1)
