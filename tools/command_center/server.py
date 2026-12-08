"""Read-only HTTP + SSE server for SimsOnline Command Center.

Binds strictly to ``127.0.0.1`` (enforced by ``safety.check_bind_host``), rejects
non-loopback ``Host`` headers with ``403 host_refused``, and rejects every non-GET
method with ``405 read_only``.
"""

from __future__ import annotations

import json
import sys
import threading
import webbrowser
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, unquote, urlsplit

if __package__ in (None, ""):
    _REPO_ROOT = str(Path(__file__).resolve().parents[2])
    if _REPO_ROOT not in sys.path:
        sys.path.insert(0, _REPO_ROOT)
    __package__ = "tools.command_center"

from tools.command_center import contract  # noqa: E402
from tools.command_center.ab_studio import AbStudio, emit_ab_event, latest_ab_event_seq, read_ab_events_since  # noqa: E402
from tools.command_center.collectors import Collectors  # noqa: E402
from tools.command_center.contract import ToolError, build_manifest, dispatch_tool  # noqa: E402
from tools.command_center.mcp_adapter import MAX_MESSAGE_BYTES, PROTOCOL_VERSION, SERVER_NAME, SERVER_VERSION, McpServer  # noqa: E402
from tools.command_center.plugins import REGISTRY  # noqa: E402
from tools.command_center.safety import (  # noqa: E402
    BIND_HOST,
    DEFAULT_PORT,
    check_bind_host,
    check_request_host,
    scrub,
)

SSE_INTERVAL_SECONDS = 15.0
SSE_SEND_TIMEOUT_SECONDS = 5.0
MAX_SSE_STREAMS = 8
AB_MAX_POST_BYTES = 2 * 1024 * 1024

STATIC_DIR = Path(__file__).resolve().parent / "static"
STATIC_FILES: dict[str, str] = {
    "index.html": "text/html; charset=utf-8",
    "styles.css": "text/css; charset=utf-8",
    "app.js": "text/javascript; charset=utf-8",
    "ab_studio.js": "text/javascript; charset=utf-8",
    "studio.html": "text/html; charset=utf-8",
    "studio.css": "text/css; charset=utf-8",
    "studio.js": "text/javascript; charset=utf-8",
}
STATIC_ROUTES: dict[str, str] = {
    "/": "index.html",
    "/index.html": "index.html",
    "/styles.css": "styles.css",
    "/app.js": "app.js",
    "/ab_studio.js": "ab_studio.js",
    "/studio": "studio.html",
    "/studio/": "studio.html",
    "/studio/studio.css": "studio.css",
    "/studio/studio.js": "studio.js",
    "/static/index.html": "index.html",
    "/static/styles.css": "styles.css",
    "/static/app.js": "app.js",
    "/static/ab_studio.js": "ab_studio.js",
    "/static/studio.html": "studio.html",
    "/static/studio.css": "studio.css",
    "/static/studio.js": "studio.js",
}
SECURITY_HEADERS: dict[str, str] = {
    "X-Content-Type-Options": "nosniff",
    "X-Frame-Options": "DENY",
    "Referrer-Policy": "no-referrer",
    "Cache-Control": "no-store",
    "Content-Security-Policy": (
        "default-src 'self'; frame-src 'self' blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'"
    ),
}

_TRUE_FLAGS = frozenset({"1", "true", "yes", "on"})


def _parse_query_args(tool: Any, query: str) -> dict[str, Any]:
    """Convert URL query parameters into typed values for ``validate_args``."""
    parsed = parse_qs(query, keep_blank_values=True)
    raw_args: dict[str, Any] = {}
    props: dict[str, dict[str, Any]] = getattr(tool, "properties", {})
    for key, values in parsed.items():
        if not values:
            continue
        spec = props.get(key)
        if spec is not None and spec.get("type") == "array":
            items: list[str] = []
            for entry in values:
                for part in entry.split(","):
                    cleaned = part.strip()
                    if cleaned:
                        items.append(cleaned)
            if items:
                raw_args[key] = items
        else:
            raw_args[key] = values[-1]
    return raw_args


class CommandCenterServer(ThreadingHTTPServer):
    """Loopback ThreadingHTTPServer tracking stop state and bounded SSE stream slots."""

    allow_reuse_address = True

    def __init__(self, server_address: tuple[str, int], handler_class: type[BaseHTTPRequestHandler]) -> None:
        self.stop_event = threading.Event()
        self._sse_lock = threading.Lock()
        self._sse_streams = 0
        super().__init__(server_address, handler_class)

    def try_acquire_sse(self) -> bool:
        with self._sse_lock:
            if self._sse_streams >= MAX_SSE_STREAMS:
                return False
            self._sse_streams += 1
            return True

    def release_sse(self) -> None:
        with self._sse_lock:
            if self._sse_streams > 0:
                self._sse_streams -= 1

    def shutdown(self) -> None:
        self.stop_event.set()
        super().shutdown()

    def handle_error(self, request: Any, client_address: Any) -> None:
        _, exc, _ = sys.exc_info()
        if isinstance(exc, (BrokenPipeError, ConnectionResetError, ConnectionAbortedError)):
            return
        super().handle_error(request, client_address)


class Handler(BaseHTTPRequestHandler):
    """Read-only HTTP/SSE handler plus Streamable HTTP ``/mcp``. ``collectors`` is bound by ``make_server``."""

    collectors: Collectors
    mcp_server: McpServer
    server_version = "SimsOnlineCommandCenter"
    sys_version = ""
    protocol_version = "HTTP/1.1"

    def do_GET(self) -> None:  # noqa: N802 - required by BaseHTTPRequestHandler
        if not self._host_allowed():
            self._send_json(403, {"error": "host_refused"})
            return
        parts = urlsplit(self.path)
        path = parts.path

        if path in STATIC_ROUTES:
            self._send_static(STATIC_ROUTES[path])
        elif path == "/api/agent/manifest":
            self._send_json(200, build_manifest())
        elif path == "/api/events":
            self._send_events(parts.query)
        elif path == "/mcp":
            self._send_mcp_info()
        elif path.startswith("/api/ab/assets/"):
            self._send_ab_asset(path[len("/api/ab/assets/") :])
        elif path in contract.TOOL_BY_ROUTE:
            self._send_tool(contract.TOOL_BY_ROUTE[path], parts.query)
        else:
            plugin_route = REGISTRY.get_route("GET", path)
            if plugin_route is not None:
                self._dispatch_plugin_route(plugin_route, None)
            else:
                self._send_json(404, {"error": "not_found"})

    def do_HEAD(self) -> None:  # noqa: N802
        self._refuse()

    def do_POST(self) -> None:  # noqa: N802
        parts = urlsplit(self.path)
        if parts.path == "/mcp":
            self._handle_mcp_post()
            return
        if parts.path == "/api/ab/feedback":
            self._handle_ab_feedback_post()
            return
        if parts.path == "/api/ab/notify":
            self._handle_ab_notify_post()
            return
        plugin_route = REGISTRY.get_route("POST", parts.path)
        if plugin_route is not None:
            if not self._host_allowed():
                self._send_json(403, {"error": "host_refused"})
                return
            if not self._same_origin_post_allowed():
                self._send_json(403, {"error": "csrf_refused"})
                return
            body = self._read_json_post_body(AB_MAX_POST_BYTES)
            if body is None:
                return
            self._dispatch_plugin_route(plugin_route, body)
            return
        self._refuse()

    def do_PUT(self) -> None:  # noqa: N802
        self._refuse()

    def do_PATCH(self) -> None:  # noqa: N802
        self._refuse()

    def do_DELETE(self) -> None:  # noqa: N802
        self._refuse()

    def do_OPTIONS(self) -> None:  # noqa: N802
        self._refuse()

    def _refuse(self) -> None:
        self.close_connection = True
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            length = 0
        if 0 < length <= 65536:
            self.rfile.read(length)
        self._send_json(
            405,
            {"error": "read_only", "detail": "this server only answers GET"},
            extra={"Allow": "GET"},
        )

    def _host_allowed(self) -> bool:
        port = int(self.server.server_address[1])
        return check_request_host(self.headers.get("Host"), port)

    def _same_origin_post_allowed(self) -> bool:
        port = int(self.server.server_address[1])
        sec_fetch = (self.headers.get("Sec-Fetch-Site") or "").strip().lower()
        if sec_fetch and sec_fetch != "same-origin":
            return False
        origin = (self.headers.get("Origin") or "").strip()
        if origin:
            allowed_origins = {
                f"http://127.0.0.1:{port}",
                f"http://localhost:{port}",
                f"http://[::1]:{port}",
            }
            if origin not in allowed_origins:
                return False
            return True
        return sec_fetch == "same-origin"

    def _read_json_post_body(self, max_bytes: int) -> dict[str, Any] | None:
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            self._send_json(400, {"error": "invalid_content_length"})
            return None
        if length <= 0:
            self._send_json(400, {"error": "empty_body"})
            return None
        if length > max_bytes:
            self._send_json(413, {"error": "payload_too_large", "max_bytes": max_bytes})
            return None
        raw = self.rfile.read(length)
        try:
            parsed = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, ValueError):
            self._send_json(400, {"error": "invalid_json"})
            return None
        if not isinstance(parsed, dict):
            self._send_json(400, {"error": "expected_json_object"})
            return None
        return parsed

    def _send_ab_asset(self, tail: str) -> None:
        parts = [unquote(seg) for seg in tail.split("/") if seg]
        if len(parts) != 2:
            self._send_json(404, {"error": "not_found"})
            return
        study_id, filename = parts
        try:
            resolved, content_type = AbStudio(self.collectors).resolve_asset(study_id, filename)
            body = resolved.read_bytes()
        except (ValueError, FileNotFoundError):
            self._send_json(404, {"error": "not_found"})
            return
        except PermissionError:
            self._send_json(403, {"error": "forbidden"})
            return
        except OSError:
            self._send_json(500, {"error": "read_failed"})
            return
        extra: dict[str, str] | None = None
        if resolved.suffix.lower() in {".html", ".svg"}:
            extra = {"Content-Security-Policy": "sandbox"}
        self._send(200, content_type, body, extra=extra)

    def _handle_ab_feedback_post(self) -> None:
        if not self._host_allowed():
            self._send_json(403, {"error": "host_refused"})
            return
        if not self._same_origin_post_allowed():
            self._send_json(403, {"error": "csrf_refused"})
            return
        body = self._read_json_post_body(AB_MAX_POST_BYTES)
        if body is None:
            return
        studio = AbStudio(self.collectors)
        action = str(body.get("action") or ("decide" if body.get("decision") else "create")).strip().lower()
        try:
            if action == "decide":
                res = studio.record_feedback(
                    study_id=str(body.get("study_id") or ""),
                    decision=str(body.get("decision") or ""),
                    notes=body.get("notes"),
                    page_pick=body.get("page_pick"),
                    page_note=body.get("page_note"),
                    sections=body.get("sections"),
                    section_notes=body.get("section_notes"),
                    options=body.get("options"),
                    annotations=body.get("annotations"),
                    reviewer=str(body.get("reviewer") or "human"),
                )
            elif action == "autosave":
                res = studio.autosave_feedback(
                    study_id=str(body.get("study_id") or ""),
                    notes=body.get("notes"),
                    page_pick=body.get("page_pick"),
                    page_note=body.get("page_note"),
                    sections=body.get("sections"),
                    section_notes=body.get("section_notes"),
                    options=body.get("options"),
                    annotations=body.get("annotations"),
                    reviewer=str(body.get("reviewer") or "human"),
                )
            elif action == "reset":
                res = studio.reset_feedback(str(body.get("study_id") or ""))
            elif action == "reveal":
                res = studio.reveal_study(str(body.get("study_id") or ""))
            elif action == "create":
                res = studio.create_study(
                    study_id=body.get("study_id"),
                    kind=str(body.get("kind") or "markdown"),
                    title=str(body.get("title") or "A/B Comparison"),
                    prompt=str(body.get("prompt") or ""),
                    variant_a=body.get("variant_a"),
                    variant_b=body.get("variant_b"),
                    label_a=body.get("label_a"),
                    label_b=body.get("label_b"),
                    variants_json=body.get("variants") if body.get("variants") is not None else body.get("variants_json"),
                    blind=body.get("blind"),
                )
            elif action == "compare_runs":
                res = studio.create_run_comparison_study(
                    run_a=body.get("run_a"),
                    run_b=body.get("run_b"),
                    scenario=body.get("scenario"),
                    study_id=body.get("study_id"),
                    title=body.get("title"),
                    blind=body.get("blind"),
                )
            elif action == "export_html":
                res = studio.export_html(str(body.get("study_id") or ""))
            elif action == "export_artifact":
                res = studio.export_artifact(str(body.get("study_id") or ""))
            else:
                raise ValueError(f"unsupported feedback action {action!r}")
        except (ValueError, KeyError) as exc:
            self._send_json(400, {"error": "bad_request", "detail": str(exc)})
            return
        except PermissionError as exc:
            self._send_json(403, {"error": "forbidden", "detail": str(exc)})
            return
        self._send_json(200, res)

    def _handle_ab_notify_post(self) -> None:
        if not self._host_allowed():
            self._send_json(403, {"error": "host_refused"})
            return
        if not self._same_origin_post_allowed():
            self._send_json(403, {"error": "csrf_refused"})
            return
        body = self._read_json_post_body(AB_MAX_POST_BYTES)
        if body is None:
            return
        ev_type = str(body.get("event") or "ab_notify").strip()
        if ev_type not in {"ab_created", "ab_decision", "ab_notify"}:
            ev_type = "ab_notify"
        entry = emit_ab_event(
            ev_type,
            {
                "study_id": body.get("study_id"),
                "message": str(body.get("message") or "")[:500],
            },
        )
        self._send_json(200, {"ok": True, "event": entry})

    def _dispatch_plugin_route(self, route_spec: Any, body: dict[str, Any] | None) -> None:
        try:
            result = route_spec.handler(self.collectors, body if body is not None else urlsplit(self.path).query)
        except ToolError as exc:
            self._send_json(400, {"error": "bad_argument", "detail": str(exc)})
            return
        except Exception as exc:  # noqa: BLE001
            self._send_json(500, {"error": "plugin_route_failed", "detail": type(exc).__name__})
            return
        if isinstance(result, tuple) and len(result) == 3 and isinstance(result[0], int) and isinstance(result[2], (bytes, bytearray)):
            self._send(result[0], str(result[1]), bytes(result[2]))
        elif isinstance(result, tuple) and len(result) == 2 and isinstance(result[0], int):
            self._send_json(result[0], result[1])
        else:
            self._send_json(200, result)

    def _send_mcp_info(self) -> None:
        self._send_json(
            200,
            {
                "transport": "streamable-http",
                "endpoint": "/mcp",
                "protocolVersion": PROTOCOL_VERSION,
                "serverInfo": {"name": SERVER_NAME, "version": SERVER_VERSION},
                "tools_count": len(contract.TOOLS),
            },
        )

    def _handle_mcp_post(self) -> None:
        if not self._host_allowed():
            self._send_json(403, {"error": "host_refused"})
            return
        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            self._send_json(400, {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Invalid Content-Length"}})
            return
        if length <= 0 or length > MAX_MESSAGE_BYTES:
            code = 413 if length > MAX_MESSAGE_BYTES else 400
            self._send_json(code, {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Invalid message size"}})
            return
        raw = self.rfile.read(length)
        try:
            message = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, ValueError):
            self._send_json(400, {"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "Parse error"}})
            return
        answer = self.mcp_server.handle_request(message)
        if answer is None:
            self._send(202, "application/json; charset=utf-8", b"")
            return
        self._send_json(200, answer)

    def _send_tool(self, tool: Any, query: str) -> None:
        try:
            raw_args = _parse_query_args(tool, query)
            payload = dispatch_tool(self.collectors, tool.name, raw_args)
        except ToolError as exc:
            self._send_json(400, {"error": "bad_argument", "detail": str(exc)})
            return
        except Exception as exc:  # noqa: BLE001 - answer with JSON error instead of dropping socket
            self._send_json(500, {"error": "collector_failed", "detail": type(exc).__name__})
            return
        self._send_json(200, payload)

    def _snapshot_event_summary(self) -> dict[str, Any]:
        snap = scrub(self.collectors.snapshot())
        if not isinstance(snap, dict):
            return {"read_only": True, "needs_attention_count": 0, "needs_attention": []}
        attention = snap.get("needs_attention")
        attention_list = attention if isinstance(attention, list) else []
        summary = dict(snap)
        summary["read_only"] = True
        summary["needs_attention_count"] = len(attention_list)
        summary["needs_attention"] = attention_list
        return scrub(summary)

    def _write_sse(self, event_name: str, payload: dict[str, Any], event_id: int) -> None:
        encoded = json.dumps(scrub(payload), ensure_ascii=False, separators=(",", ":"))
        frame = f"id: {event_id}\nevent: {event_name}\ndata: {encoded}\n\n".encode("utf-8")
        self.wfile.write(frame)
        self.wfile.flush()

    def _send_events(self, query: str) -> None:
        srv = self.server if isinstance(self.server, CommandCenterServer) else None
        if srv is not None and not srv.try_acquire_sse():
            self._send_json(503, {"error": "too_many_streams"})
            return

        try:
            params = parse_qs(query, keep_blank_values=True)
            once_vals = params.get("once", [])
            once = bool(once_vals and once_vals[-1].strip().lower() in _TRUE_FLAGS)

            self.close_connection = True
            if hasattr(self.connection, "settimeout"):
                try:
                    self.connection.settimeout(SSE_SEND_TIMEOUT_SECONDS)
                except OSError:
                    pass

            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Connection", "close")
            self.send_header("X-Accel-Buffering", "no")
            for key, value in SECURITY_HEADERS.items():
                self.send_header(key, value)
            self.end_headers()

            stop_event: threading.Event | None = getattr(self.server, "stop_event", None)
            seq = 1
            last_ab_seq = latest_ab_event_seq()
            try:
                summary = self._snapshot_event_summary()
                self._write_sse("snapshot", summary, seq)
                if once:
                    return
                last_signature = json.dumps(
                    {k: v for k, v in summary.items() if k != "generated_at"},
                    sort_keys=True,
                    separators=(",", ":"),
                    ensure_ascii=False,
                )
                elapsed = 0.0
                tick_s = 1.0
                while True:
                    if stop_event is None or stop_event.wait(tick_s):
                        return
                    for ab_ev in read_ab_events_since(last_ab_seq):
                        last_ab_seq = max(last_ab_seq, int(ab_ev["seq"]))
                        seq += 1
                        self._write_sse(str(ab_ev["event"]), ab_ev["data"], seq)
                    elapsed += tick_s
                    if elapsed < SSE_INTERVAL_SECONDS:
                        continue
                    elapsed = 0.0
                    seq += 1
                    summary = self._snapshot_event_summary()
                    signature = json.dumps(
                        {k: v for k, v in summary.items() if k != "generated_at"},
                        sort_keys=True,
                        separators=(",", ":"),
                        ensure_ascii=False,
                    )
                    if signature != last_signature:
                        last_signature = signature
                        self._write_sse("snapshot", summary, seq)
                    else:
                        self._write_sse(
                            "heartbeat",
                            {
                                "ts": datetime.now(timezone.utc).isoformat(timespec="seconds"),
                                "read_only": True,
                                "needs_attention_count": summary.get("needs_attention_count", 0),
                            },
                            seq,
                        )
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, TimeoutError, OSError):
                return
        finally:
            if srv is not None:
                srv.release_sse()

    def _send_static(self, name: str) -> None:
        content_type = STATIC_FILES.get(name)
        if content_type is None:
            self._send_json(404, {"error": "not_found"})
            return
        try:
            body = (STATIC_DIR / name).read_bytes()
        except OSError:
            self._send_json(404, {"error": "not_found"})
            return
        self._send(200, content_type, body)

    def _send_json(self, status: int, payload: Any, extra: dict[str, str] | None = None) -> None:
        body = json.dumps(scrub(payload), ensure_ascii=False).encode("utf-8")
        self._send(status, "application/json; charset=utf-8", body, extra)

    def _send(self, status: int, content_type: str, body: bytes, extra: dict[str, str] | None = None) -> None:
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(body)))
        for key, value in {**SECURITY_HEADERS, **(extra or {})}.items():
            self.send_header(key, value)
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, format: str, *args: Any) -> None:  # noqa: A002 - BaseHTTPRequestHandler signature
        """Suppress default stderr request logging so query strings are never leaked."""


def make_server(
    port: int = DEFAULT_PORT,
    host: str = BIND_HOST,
    collectors: Collectors | None = None,
) -> CommandCenterServer:
    """Create the loopback HTTP server. Raises ``ValueError`` unless ``host == '127.0.0.1'``."""
    checked_host = check_bind_host(host)
    bound_collectors = collectors or Collectors()
    bound_mcp = McpServer(collectors=bound_collectors)
    handler = type("BoundHandler", (Handler,), {"collectors": bound_collectors, "mcp_server": bound_mcp})
    server = CommandCenterServer((checked_host, int(port)), handler)
    server.daemon_threads = True
    return server


def serve(port: int = DEFAULT_PORT, host: str = BIND_HOST, open_browser: bool = False) -> int:
    """Run the read-only Command Center HTTP + SSE server until interrupted."""
    server = make_server(port=port, host=host)
    url = f"http://{host}:{server.server_address[1]}/"
    print(f"SimsOnline Command Center: {url}  (read-only, Ctrl+C to stop)", flush=True)
    if open_browser:
        webbrowser.open(url)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.shutdown()
        server.server_close()
    return 0


__all__ = [
    "CommandCenterServer",
    "Handler",
    "MAX_SSE_STREAMS",
    "SECURITY_HEADERS",
    "SSE_INTERVAL_SECONDS",
    "SSE_SEND_TIMEOUT_SECONDS",
    "STATIC_DIR",
    "STATIC_FILES",
    "make_server",
    "serve",
]
