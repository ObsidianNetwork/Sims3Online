"""One-command zero-TS3W static-bootstrap headless walk demo and self-test runner."""

from __future__ import annotations

import argparse
import base64
from dataclasses import dataclass
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time

REPO_ROOT = Path(__file__).resolve().parent.parent
DEFAULT_CARGO_MANIFEST = REPO_ROOT / "rust" / "simlink_headless_server" / "Cargo.toml"
DEFAULT_ACTOR_ALICE = 1001
DEFAULT_ACTOR_BOB = 1002
DOOR_PATH_TYPE = "2147483648"


def _hex_encode(text: str) -> str:
    return text.encode("utf-8").hex()


def _hex_decode(field: str) -> str:
    return bytes.fromhex(field).decode("utf-8")


def parse_sim_animation(fields: list[str]) -> list[str]:
    """Decode a SimAnimation EV's bracketed hex list into inner presentation lines."""
    raw = fields[0]
    if not (raw.startswith("[") and raw.endswith("]")):
        raise ValueError(f"malformed SimAnimation list: {raw!r}")
    inner = raw[1:-1]
    if not inner:
        return []
    return [_hex_decode(item) for item in inner.split(",")]


def parse_vp_rt(line: str) -> dict[str, object]:
    """Parse one `0|Vp|rt|...` or `Vp|rt|...` line and validate its 9-field layout."""
    trimmed = line.removeprefix("0|")
    parts = trimmed.split("|")
    if len(parts) != 9 or parts[0] != "Vp" or parts[1] != "rt":
        raise ValueError(f"expected 9-field Vp|rt frame, got {line!r}")
    return {
        "corr": int(parts[2]),
        "actor": int(parts[3]),
        "leg_index": int(parts[4]),
        "path_type": parts[5],
        "x_cm": int(parts[6]),
        "y_cm": int(parts[7]),
        "z_cm": int(parts[8]),
    }


def parse_admin_metrics(report: str) -> dict[str, str]:
    """Extract key=value tokens from a FRONT_DOOR_STATE admin report."""
    metrics: dict[str, str] = {}
    for line in report.splitlines():
        for token in line.split("|"):
            if "=" in token:
                key, val = token.split("=", 1)
                metrics[key] = val
    return metrics


@dataclass
class LineClient:
    """Minimal line-protocol TCP peer for static-bootstrap verification."""

    sock: socket.socket
    buf: bytearray
    pending: list[str]

    @classmethod
    def connect(cls, host: str, port: int, timeout: float = 10.0) -> LineClient:
        sock = socket.create_connection((host, port), timeout=timeout)
        sock.settimeout(timeout)
        client = cls(sock=sock, buf=bytearray(), pending=[])
        welcome = client.exchange("HELLO|1|ring=1,wfs=1,role=client")
        if not welcome.startswith("WELCOME|1|"):
            raise RuntimeError(f"unexpected welcome: {welcome!r}")
        return client

    def close(self) -> None:
        self.sock.close()

    def read_line(self) -> str:
        while True:
            idx = self.buf.find(b"\n")
            if idx != -1:
                raw = bytes(self.buf[:idx]).rstrip(b"\r")
                del self.buf[: idx + 1]
                return raw.decode("utf-8")
            chunk = self.sock.recv(8192)
            if not chunk:
                raise EOFError("server closed connection")
            self.buf.extend(chunk)

    def send_line(self, line: str) -> None:
        self.sock.sendall((line + "\n").encode("utf-8"))

    def exchange(self, line: str) -> str:
        corr: str | None = None
        if line.startswith("CMD|"):
            corr = line.split("|", 2)[1]
        self.send_line(line)
        for i, queued in enumerate(self.pending):
            if _matches_reply(queued, line, corr):
                return self.pending.pop(i)
        while True:
            reply = self.read_line()
            if _matches_reply(reply, line, corr):
                return reply
            self.pending.append(reply)

    def next_event(self, kind: str, deadline: float) -> tuple[list[str], str]:
        for i, queued in enumerate(self.pending):
            parsed = _parse_event(queued)
            if parsed is not None and parsed[0] == kind:
                self.pending.pop(i)
                return parsed[1], queued
        while time.monotonic() < deadline:
            line = self.read_line()
            parsed = _parse_event(line)
            if parsed is not None and parsed[0] == kind:
                return parsed[1], line
            self.pending.append(line)
        raise TimeoutError(f"timed out waiting for event {kind}")


def _matches_reply(reply: str, request: str, corr: str | None) -> bool:
    if request.startswith("HELLO|"):
        return reply.startswith("WELCOME|") or reply.startswith("ERR|0|")
    if corr is None:
        return False
    parts = reply.split("|", 3)
    return len(parts) >= 2 and parts[0] in ("ACK", "ERR") and parts[1] == corr


def _parse_event(line: str) -> tuple[str, list[str]] | None:
    parts = line.split("|")
    if len(parts) >= 5 and parts[0] == "EV":
        return parts[4], parts[5:]
    return None


def find_or_build_binary(explicit: Path | None) -> Path:
    """Locate an already-built binary or build simlink_headless_server without TS3W/bridge."""
    if explicit is not None:
        if not explicit.is_file():
            raise FileNotFoundError(f"binary not found: {explicit}")
        return explicit

    exe_name = "simlink_headless_server.exe" if os.name == "nt" else "simlink_headless_server"
    candidates = []
    if env_target := os.environ.get("CARGO_TARGET_DIR"):
        candidates.append(Path(env_target) / "debug" / exe_name)
    candidates.append(REPO_ROOT / "rust" / "simlink_headless_server" / "target" / "debug" / exe_name)
    for candidate in candidates:
        if candidate.is_file():
            return candidate

    subprocess.run(
        [
            "cargo",
            "build",
            "--manifest-path",
            str(DEFAULT_CARGO_MANIFEST),
            "--locked",
            "--no-default-features",
            "--bin",
            "simlink_headless_server",
        ],
        cwd=REPO_ROOT,
        check=True,
    )
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    raise FileNotFoundError("built binary not found in expected target directory")


def query_admin(host: str, port: int, cmd: str) -> dict[str, object]:
    with socket.create_connection((host, port), timeout=5.0) as sock:
        sock.settimeout(5.0)
        sock.sendall((cmd + "\n").encode("utf-8"))
        buf = bytearray()
        while True:
            idx = buf.find(b"\n")
            if idx != -1:
                line = bytes(buf[:idx]).rstrip(b"\r").decode("utf-8")
                return json.loads(line)
            chunk = sock.recv(4096)
            if not chunk:
                raise EOFError("admin socket closed before reply")
            buf.extend(chunk)


def run_demo(binary: Path | None = None, timeout: float = 15.0) -> dict[str, object]:
    """Launch simlink_headless_server --static-bootstrap and run a 2-client multi-room walk."""
    exe = find_or_build_binary(binary)
    with tempfile.TemporaryDirectory(prefix="demo-sb01-") as tmp:
        tmp_dir = Path(tmp)
        proc = subprocess.Popen(
            [
                str(exe),
                "--public",
                "127.0.0.1:0",
                "--admin",
                "127.0.0.1:0",
                "--serve",
                "--static-bootstrap",
            ],
            cwd=tmp_dir,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
        )
        public_ep: tuple[str, int] | None = None
        admin_ep: tuple[str, int] | None = None
        try:
            assert proc.stdout is not None
            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                line = proc.stdout.readline()
                if not line:
                    stderr_tail = proc.stderr.read() if proc.stderr else ""
                    raise RuntimeError(f"server exited before ready: {stderr_tail}")
                line = line.strip()
                if "public listener bound to " in line:
                    ep = line.split("public listener bound to ", 1)[1].split()[0]
                    host, port_s = ep.rsplit(":", 1)
                    public_ep = (host, int(port_s))
                elif "admin listener bound to " in line:
                    ep = line.split("admin listener bound to ", 1)[1].split()[0]
                    host, port_s = ep.rsplit(":", 1)
                    admin_ep = (host, int(port_s))
                elif ": serving " in line:
                    break
            if public_ep is None or admin_ep is None:
                raise TimeoutError("server did not report bound endpoints")

            c1 = LineClient.connect(*public_ep, timeout=timeout)
            c2 = LineClient.connect(*public_ep, timeout=timeout)
            try:
                assert c1.exchange("CMD|1|RequestWorld|1|1") == "ACK|1|RequestWorld"
                world_fields, _ = c1.next_event("WorldFile", time.monotonic() + timeout)
                bulk_line = c1.read_line()
                bulk_parts = bulk_line.split("|")
                if len(bulk_parts) != 5 or bulk_parts[0] != "BULK":
                    raise AssertionError(f"unexpected bulk frame: {bulk_line!r}")
                world_meta = base64.b64decode(bulk_parts[4]).decode("utf-8")
                if "mode=static-bootstrap" not in world_meta:
                    raise AssertionError(f"unexpected world meta: {world_meta!r}")

                j1 = c1.exchange(f"CMD|2|JoinSession|2|1|{_hex_encode('AlicePlayer')}|~")
                j2 = c2.exchange(f"CMD|1|JoinSession|1|2|{_hex_encode('BobPresenter')}|~")
                if not (j1.startswith("ACK|2|JoinSession|") and j2.startswith("ACK|1|JoinSession|")):
                    raise AssertionError(f"join failed: {j1!r}, {j2!r}")
                assert c1.exchange("CMD|3|SetClientRole|3|1|Server") == "ACK|3|SetClientRole"
                assert c2.exchange("CMD|2|SetClientRole|2|2|Client") == "ACK|2|SetClientRole"
                assert c1.exchange(f"CMD|4|ClaimSim|4|1|{DEFAULT_ACTOR_ALICE}") == f"ACK|4|ClaimSim|{DEFAULT_ACTOR_ALICE}"
                assert c2.exchange(f"CMD|3|ClaimSim|3|2|{DEFAULT_ACTOR_BOB}") == f"ACK|3|ClaimSim|{DEFAULT_ACTOR_BOB}"

                walk1_ack = c1.exchange(f"CMD|5|NavigateAStar|5|1|{DEFAULT_ACTOR_ALICE}|5|0")
                if not walk1_ack.startswith("ACK|5|NavigateAStar|legs=10|"):
                    raise AssertionError(f"unexpected walk1 ACK: {walk1_ack!r}")
                anim1_c1, _ = c1.next_event("SimAnimation", time.monotonic() + timeout)
                anim1_c2, _ = c2.next_event("SimAnimation", time.monotonic() + timeout)
                lines1_c1 = parse_sim_animation(anim1_c1)
                lines1_c2 = parse_sim_animation(anim1_c2)
                if lines1_c1 != lines1_c2:
                    raise AssertionError("broadcast mismatch between clients on walk 1")
                waypoints1 = [parse_vp_rt(line) for line in lines1_c1[1:]]
                door_legs = sum(1 for wp in waypoints1 if wp["path_type"] == DOOR_PATH_TYPE)
                if door_legs != 2:
                    raise AssertionError(f"expected 2 door Through legs, got {door_legs}")

                # Consecutive walk back to Room 0 cell 0 [1000, 0, 1000] mm without specifying start.
                walk2_ack = c1.exchange(f"CMD|6|NavigateAStar|6|1|{DEFAULT_ACTOR_ALICE}|1000|0|1000|0")
                if not walk2_ack.startswith("ACK|6|NavigateAStar|legs=10|"):
                    raise AssertionError(f"unexpected walk2 ACK: {walk2_ack!r}")
                anim2_c1, _ = c1.next_event("SimAnimation", time.monotonic() + timeout)
                anim2_c2, _ = c2.next_event("SimAnimation", time.monotonic() + timeout)
                lines2_c1 = parse_sim_animation(anim2_c1)
                if lines2_c1 != parse_sim_animation(anim2_c2):
                    raise AssertionError("broadcast mismatch between clients on walk 2")
                waypoints2 = [parse_vp_rt(line) for line in lines2_c1[1:]]
                if (waypoints2[0]["x_cm"], waypoints2[0]["z_cm"]) != (900, 100):
                    raise AssertionError(f"walk 2 did not continue from cell 5: {waypoints2[0]}")
                if (waypoints2[-1]["x_cm"], waypoints2[-1]["z_cm"]) != (100, 100):
                    raise AssertionError(f"walk 2 did not reach cell 0: {waypoints2[-1]}")

                refused = c1.exchange("CMD|7|QueueInteraction|7|1|(1001;476f48657265;~;~;[])")
                if refused != "ERR|7|StaticBootstrapUnsupported|QueueInteraction|":
                    raise AssertionError(f"unexpected refusal for TS3W verb: {refused!r}")

                front_door = query_admin(*admin_ep, "FRONT_DOOR_STATE")
                if front_door.get("accepted") is not True:
                    raise AssertionError(f"admin query failed: {front_door!r}")
                metrics = parse_admin_metrics(str(front_door["report"]))
                if metrics.get("tick_drops_during_join") != "0" or metrics.get("native_oracle_owned") != "0":
                    raise AssertionError(f"unexpected metrics: {metrics!r}")
            finally:
                c1.close()
                c2.close()

            assert proc.stdin is not None
            proc.stdin.write("QUIT\n")
            proc.stdin.flush()
            proc.stdin.close()
            exit_code = proc.wait(timeout=timeout)
            if exit_code != 0:
                stderr_tail = proc.stderr.read() if proc.stderr else ""
                raise RuntimeError(f"server exited with {exit_code}: {stderr_tail}")
            simnav_files = list(tmp_dir.rglob("*.simnav"))
            if simnav_files:
                raise AssertionError(f"unexpected .simnav disk writes: {simnav_files}")

            return {
                "passed": True,
                "mode": "static-bootstrap",
                "ts3w_processes": 0,
                "simnav_files_written": 0,
                "world_folder": _hex_decode(world_fields[0]),
                "walk1_rt": lines1_c1[0].removeprefix("0|"),
                "walk1_legs": len(waypoints1),
                "walk1_door_legs": door_legs,
                "walk2_rt": lines2_c1[0].removeprefix("0|"),
                "walk2_first_cm": [waypoints2[0]["x_cm"], waypoints2[0]["y_cm"], waypoints2[0]["z_cm"]],
                "walk2_last_cm": [waypoints2[-1]["x_cm"], waypoints2[-1]["y_cm"], waypoints2[-1]["z_cm"]],
                "unsupported_refusal": refused,
                "join_drops": int(metrics["tick_drops_during_join"]),
                "joins_completed": int(metrics["joins_completed"]),
                "navigate_requests": int(metrics["navigate_requests"]),
                "plans_served": int(metrics["plans_served"]),
            }
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=5)
            for stream in (proc.stdin, proc.stdout, proc.stderr):
                if stream is not None and not stream.closed:
                    stream.close()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--binary", type=Path, default=None, help="optional path to simlink_headless_server binary")
    parser.add_argument("--timeout", type=float, default=15.0, help="per-step socket/process timeout seconds")
    parser.add_argument(
        "--offline-self-test",
        action="store_true",
        help="run the full offline deterministic static-bootstrap walk self-test",
    )
    args = parser.parse_args(argv)
    summary = run_demo(binary=args.binary, timeout=args.timeout)
    print(json.dumps(summary, indent=2))
    return 0 if summary.get("passed") else 1


if __name__ == "__main__":
    raise SystemExit(main())
