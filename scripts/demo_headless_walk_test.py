"""Offline unit and end-to-end tests for scripts/demo_headless_walk.py."""

from __future__ import annotations

import contextlib
import io
import json
from pathlib import Path
import socket
import subprocess
import sys
import threading
import unittest
from unittest.mock import patch

try:
    from . import demo_headless_walk as demo_module
    from .demo_headless_walk import (
        REPO_ROOT,
        format_lan_join_hints,
        main,
        parse_admin_metrics,
        parse_connect_target,
        parse_front_door_report,
        parse_host_port,
        parse_sim_animation,
        parse_vp_rt,
        resolve_connect_endpoint,
    )
except ImportError:
    import demo_headless_walk as demo_module
    from demo_headless_walk import (
        REPO_ROOT,
        format_lan_join_hints,
        main,
        parse_admin_metrics,
        parse_connect_target,
        parse_front_door_report,
        parse_host_port,
        parse_sim_animation,
        parse_vp_rt,
        resolve_connect_endpoint,
    )


class DemoHeadlessWalkTests(unittest.TestCase):
    def test_help_exits_zero_and_documents_lan_options(self) -> None:
        result = subprocess.run(
            [sys.executable, str(Path(__file__).resolve().with_name("demo_headless_walk.py")), "--help"],
            cwd=REPO_ROOT,
            capture_output=True,
            text=True,
            check=False,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        for flag in ("--offline-self-test", "--public", "--connect-host", "--clients", "--status"):
            self.assertIn(flag, result.stdout)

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

    def test_parse_admin_metrics_and_front_door_report(self) -> None:
        report = (
            "client|1|remote=127.0.0.1:50001|queue=0|last_seq=4|ack_lag=0|drops=0|relay_gaps=0|history_trimmed=0\n"
            "totals|joins_completed=2|tick_drops_during_join=0|outbound_drops=0|navigate_requests=2|plans_served=2"
        )
        metrics = parse_admin_metrics(report)
        self.assertEqual(metrics["tick_drops_during_join"], "0")
        self.assertEqual(metrics["plans_served"], "2")
        parsed = parse_front_door_report(report)
        self.assertEqual(len(parsed["clients"]), 1)
        self.assertEqual(parsed["clients"][0]["player_id"], "1")
        self.assertEqual(parsed["clients"][0]["remote"], "127.0.0.1:50001")

    def test_lan_endpoint_parsing_resolution_and_hints(self) -> None:
        self.assertEqual(parse_host_port("0.0.0.0:34019"), ("0.0.0.0", 34019))
        self.assertEqual(parse_host_port("[::]:34019"), ("::", 34019))
        self.assertEqual(parse_connect_target("192.168.1.50"), ("192.168.1.50", None))
        self.assertEqual(parse_connect_target("192.168.1.50:34019"), ("192.168.1.50", 34019))
        self.assertEqual(resolve_connect_endpoint(("0.0.0.0", 34019), "192.168.1.50"), ("192.168.1.50", 34019))
        self.assertEqual(resolve_connect_endpoint(("127.0.0.1", 40000), "10.0.0.5:34019"), ("10.0.0.5", 34019))
        with patch.object(demo_module, "detect_lan_ipv4", return_value="10.20.30.40"):
            self.assertEqual(resolve_connect_endpoint(("0.0.0.0", 34019), None), ("10.20.30.40", 34019))
        hints = format_lan_join_hints(("10.20.30.40", 34019))
        self.assertEqual(hints["endpoint"], "10.20.30.40:34019")
        self.assertIn('-Server "10.20.30.40:34019"', hints["tester_kit_join"])
        self.assertIn("--endpoint 10.20.30.40:34019", hints["dotnet_client"])

    def test_standalone_status_queries_loopback_admin_socket(self) -> None:
        listener = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        listener.bind(("127.0.0.1", 0))
        listener.listen(4)
        host, port = listener.getsockname()

        def serve_two() -> None:
            try:
                for _ in range(2):
                    conn, _ = listener.accept()
                    with conn:
                        req = conn.recv(1024).decode("utf-8").strip()
                        if req == "FRONT_DOOR_STATE":
                            payload = {
                                "ok": True,
                                "accepted": True,
                                "report": (
                                    "client|2|remote=192.168.1.99:55112|last_seq=3\n"
                                    "totals|joins_completed=1|tick_drops_during_join=0|native_oracle_owned=0"
                                ),
                            }
                        else:
                            payload = {"ok": True, "accepted": True, "report": "p2=Rt:1/Vp:9"}
                        conn.sendall((json.dumps(payload) + "\n").encode("utf-8"))
            finally:
                listener.close()

        thread = threading.Thread(target=serve_two, daemon=True)
        thread.start()
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = main(["--status", "--admin", f"{host}:{port}"])
        thread.join(timeout=2.0)
        self.assertEqual(code, 0)
        report = json.loads(out.getvalue())
        self.assertTrue(report["passed"])
        self.assertTrue(report["reachable"])
        self.assertEqual(report["clients"][0]["remote"], "192.168.1.99:55112")
        self.assertEqual(report["presentation"], "p2=Rt:1/Vp:9")

    def test_zero_clients_host_mode_and_status_end_to_end(self) -> None:
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = main([
                "--public", "127.0.0.1:0",
                "--connect-host", "127.0.0.1",
                "--clients", "0",
                "--status",
                "--wait-seconds", "0.1",
            ])
        self.assertEqual(code, 0)
        payload = json.loads(out.getvalue())
        self.assertTrue(payload["passed"])
        self.assertEqual(payload["clients"], 0)
        self.assertTrue(payload["status_report"]["passed"])

    def test_remote_attach_defaults_port_and_extracts_status_metrics(self) -> None:
        fake_walk = {
            "world_folder": "StaticBootstrap.sims3",
            "walk1_rt": "Rt|5|1001|10|9710f6902a4af75c|10500",
            "walk1_legs": 10,
            "walk1_door_legs": 2,
            "walk2_rt": "Rt|6|1001|10|57f83f83315b6fe8|10500",
            "walk2_first_cm": [900, 0, 100],
            "walk2_last_cm": [100, 0, 100],
            "walk2_pose_ack": "ACK|7|QuerySimPose|1001|1000|0|1000|100|0|0|active=0",
            "unsupported_refusal": "ERR|8|StaticBootstrapUnsupported|QueueInteraction|",
        }
        fake_status = {
            "passed": True,
            "reachable": True,
            "admin_endpoint": "127.0.0.1:34029",
            "clients": [],
            "metrics": {
                "joins_completed": "2",
                "tick_drops_during_join": "0",
                "navigate_requests": "2",
                "plans_served": "2",
                "native_oracle_owned": "0",
            },
            "presentation": "p1=Rt:2/Vp:20",
        }
        with (
            patch.object(demo_module, "_verify_client_sessions", return_value=fake_walk) as verify,
            patch.object(demo_module, "query_status", return_value=fake_status) as status,
            patch.object(demo_module, "find_or_build_binary") as build,
        ):
            summary = demo_module.run_demo(
                connect_host="192.168.0.250",
                admin="127.0.0.1:34029",
                clients=2,
                include_status=True,
            )
        build.assert_not_called()
        verify.assert_called_once_with(("192.168.0.250", demo_module.DEFAULT_PUBLIC_PORT), 2, 15.0)
        status.assert_called_once_with("127.0.0.1", 34029, timeout=15.0)
        self.assertTrue(summary["passed"])
        self.assertEqual(summary["mode"], "static-bootstrap-remote")
        self.assertEqual(summary["simnav_files_written"], 0)
        self.assertEqual(summary["join_drops"], 0)
        self.assertEqual(summary["plans_served"], 2)

    def test_offline_self_test_end_to_end(self) -> None:
        self.assertEqual(main(["--offline-self-test"]), 0)


if __name__ == "__main__":
    unittest.main()
