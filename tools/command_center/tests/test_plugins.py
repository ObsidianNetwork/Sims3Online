"""Tests for public plugin architecture (tools.command_center.plugins)."""

from __future__ import annotations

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

from tools.command_center import contract, plugins, safety  # noqa: E402
from tools.command_center.ab_scorers import run_all_scorers  # noqa: E402
from tools.command_center.collectors import CollectorConfig, Collectors  # noqa: E402
from tools.command_center.mcp_adapter import McpServer  # noqa: E402


class PluginRegistryTests(unittest.TestCase):
    def setUp(self) -> None:
        self.orig_diag = dict(safety.ALLOWED_DIAGNOSTICS)
        self.env_patch = mock.patch.dict(os.environ, {"SIMCC_PROBE": "off"})
        self.env_patch.start()
        self.addCleanup(self.env_patch.stop)
        self.addCleanup(self._restore)

    def _restore(self) -> None:
        plugins.REGISTRY.clear_plugins()
        safety.ALLOWED_DIAGNOSTICS.clear()
        safety.ALLOWED_DIAGNOSTICS.update(self.orig_diag)
        contract.refresh_tools(load_plugins=True)

    def test_plugin_hooks_end_to_end_and_standalone_missing_private(self) -> None:
        # 1. Clearing plugins + simulating missing tools.command_center_private works cleanly
        plugins.REGISTRY.clear_plugins()
        with mock.patch("tools.command_center.plugins.importlib.import_module", side_effect=ImportError("no private")):
            loaded = plugins.load_private_plugins(force=True)
            self.assertFalse(loaded)
        contract.refresh_tools(load_plugins=False)
        self.assertEqual([t.name for t in contract.TOOLS], [t.name for t in contract.CORE_TOOLS])

        # 2. Custom plugin hooks register cleanly
        plugins.register_tool(
            contract.Tool(
                "sim_custom_ping",
                "/api/sims/custom-ping",
                "custom-ping",
                "Custom test tool",
                lambda _c, _a: {"pong": True},
            )
        )
        plugins.register_extra_tab("custom-tab", "Custom Tab", "/api/sims/custom-ping", description="Plugin tab")
        plugins.register_route("GET", "/api/plugins/ping", lambda _c, _q: {"ok": True})
        plugins.register_ab_scorer(
            "custom_scorer",
            lambda study: [{"scorer": "custom_scorer", "level": "info", "variant_id": "study", "label": "Custom", "message": study.get("title", "")}],
        )
        hook_calls: list[str] = []
        plugins.register_ab_decision_hook(lambda _c, s, fb: hook_calls.append(f"{s['study_id']}:{fb['decision']}"))
        plugins.register_snapshot_provider("custom_section", lambda _c: ({"enabled": True}, [{"level": "info", "project": "simsonline", "what": "Plugin active", "detail": "ok"}]))

        contract.refresh_tools(load_plugins=False)
        manifest = contract.build_manifest()
        self.assertIn("sim_custom_ping", [t["name"] for t in manifest["tools"]])
        self.assertEqual(manifest["extra_tabs"][0]["id"], "custom-tab")
        self.assertIn("GET /api/plugins/ping", manifest["other_routes"])

        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            repo = root / "SimsOnline"
            mirror = root / "Sims3Online"
            repo.mkdir()
            mirror.mkdir()
            cc = Collectors(
                CollectorConfig(repo_root=repo, mirror_root=mirror, probe_live=False, cache_ttl_s=0.0),
                git_runner=lambda _r, _a: (0, "", ""),
                disk_usage=lambda _p: (100 * (1 << 30), 20 * (1 << 30), 80 * (1 << 30)),
                diagnostic_runner=lambda _r, _n: {"ok": True, "skipped": False},
                gh_runner=lambda _r, _a: {"ok": False, "skipped": True},
            )

            snap = cc.snapshot()
            self.assertEqual(snap["custom_section"], {"enabled": True})
            self.assertTrue(any(a["what"] == "Plugin active" for a in snap["needs_attention"]))

            res = cc.ab(
                action="create",
                study_id="plug-study",
                kind="copy",
                title="Plugin Check",
                variant_a="Alpha",
                variant_b="Beta",
            )
            self.assertTrue(any(b["scorer"] == "custom_scorer" for b in res["study"]["preflight"]["badges"]))
            cc.ab(action="decide", study_id="plug-study", decision="prefer_a")
            self.assertEqual(hook_calls, ["plug-study:prefer_a"])

            mcp = McpServer(cc)
            reply = mcp.handle_request({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": "sim_custom_ping", "arguments": {}}})
            self.assertFalse(reply["result"]["isError"])
            self.assertTrue(reply["result"]["structuredContent"]["pong"])

        # Scorer helper standalone
        sc = run_all_scorers({"title": "X", "kind": "copy", "variants": [{"id": "v1", "content": "hi"}]})
        self.assertIn("custom_scorer", sc["scorers"])


if __name__ == "__main__":
    unittest.main(verbosity=1)
