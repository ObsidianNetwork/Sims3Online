"""simscc: unified read-only CLI for the SimsOnline Command Center.

    python -I -X utf8 tools/command_center/simscc.py snapshot
    python -m tools.command_center.simscc tools --query bridge --json
    python -I -X utf8 tools/command_center/simscc.py serve --port 7380
    python -I -X utf8 tools/command_center/simscc.py mcp

Every command reads. None writes, launches, stops, spends, or pushes.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

if __package__ in (None, ""):
    _REPO_ROOT = str(Path(__file__).resolve().parents[2])
    if _REPO_ROOT not in sys.path:
        sys.path.insert(0, _REPO_ROOT)
    __package__ = "tools.command_center"

from tools.command_center import __version__, contract  # noqa: E402
from tools.command_center.collectors import Collectors  # noqa: E402
from tools.command_center.contract import ToolError, build_manifest, dispatch_tool  # noqa: E402
from tools.command_center.safety import BIND_HOST, DEFAULT_PORT, scrub  # noqa: E402


def render(value: Any, indent: int = 0) -> list[str]:
    """Render a JSON-compatible structure into readable plain-text lines."""
    pad = "  " * indent
    lines: list[str] = []
    if isinstance(value, dict):
        for key, item in value.items():
            if isinstance(item, (dict, list)) and item:
                lines.append(f"{pad}{key}:")
                lines.extend(render(item, indent + 1))
            else:
                lines.append(f"{pad}{key}: {_scalar(item)}")
    elif isinstance(value, list):
        for item in value:
            if isinstance(item, dict):
                first = True
                for line in render(item, indent + 1):
                    lines.append(f"{pad}- {line.strip()}" if first else line)
                    first = False
            else:
                lines.append(f"{pad}- {_scalar(item)}")
    else:
        lines.append(pad + _scalar(value))
    return lines


def _scalar(value: Any) -> str:
    if value is None:
        return "-"
    if isinstance(value, (dict, list)):
        return "(none)"
    return str(value)


def _normalize_cli_arg(spec: dict[str, Any], value: Any) -> Any:
    if value is None:
        return None
    if spec.get("type") == "array":
        items: list[str] = []
        raw_list = value if isinstance(value, list) else [value]
        for group in raw_list:
            parts = group if isinstance(group, list) else [group]
            for entry in parts:
                for token in str(entry).split(","):
                    cleaned = token.strip()
                    if cleaned:
                        items.append(cleaned)
        return items
    return value


def _escape_argparse_help(text: str | None) -> str | None:
    """Escape literal '%' characters so argparse percent-interpolation never fails."""
    return text.replace("%", "%%") if text else text


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="simscc",
        description="Command center for SimsOnline and Sims3Online.",
    )
    parser.add_argument("--version", action="version", version=f"simscc {__version__}")
    commands = parser.add_subparsers(dest="command", required=True)

    serve_cmd = commands.add_parser("serve", help="run the web UI, JSON/SSE API, and MCP on 127.0.0.1")
    serve_cmd.add_argument("--host", default=BIND_HOST, help="bind address (only 127.0.0.1 is accepted)")
    serve_cmd.add_argument("--port", type=int, default=DEFAULT_PORT, help=f"TCP port (default {DEFAULT_PORT})")
    serve_cmd.add_argument("--open", action="store_true", help="open the dashboard URL in the default browser")

    commands.add_parser("mcp", help="run the stdio JSON-RPC 2.0 MCP server")

    manifest_cmd = commands.add_parser("manifest", help="show every tool, route, CLI command, and safety rule")
    manifest_cmd.add_argument("--json", action="store_true", help="print JSON output")

    for tool in contract.TOOLS:
        sub = commands.add_parser(tool.cli, help=_escape_argparse_help(tool.description))
        sub.add_argument("--json", action="store_true", help="print JSON output")
        for name, spec in tool.properties.items():
            flag = "--" + name.replace("_", "-")
            kind = spec.get("type", "string")
            help_text = _escape_argparse_help(spec.get("description"))
            if kind == "boolean":
                sub.add_argument(flag, dest=name, action="store_true", default=None, help=help_text)
            elif kind == "integer":
                sub.add_argument(flag, dest=name, type=int, default=None, help=help_text)
            elif kind == "array":
                sub.add_argument(flag, dest=name, action="append", nargs="+", default=None, help=help_text)
            else:
                sub.add_argument(flag, dest=name, default=None, help=help_text)
    return parser


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="replace")

    args = build_parser().parse_args(argv)

    if args.command == "serve":
        from tools.command_center.server import serve

        try:
            return serve(port=args.port, host=args.host, open_browser=bool(args.open))
        except ValueError as exc:
            print(str(exc), file=sys.stderr)
            return 2

    if args.command == "mcp":
        from tools.command_center.mcp_adapter import main as mcp_main

        return mcp_main()

    if args.command == "manifest":
        payload: Any = build_manifest()
    else:
        tool = contract.TOOL_BY_CLI[args.command]
        raw_args: dict[str, Any] = {}
        for name, spec in tool.properties.items():
            val = getattr(args, name, None)
            if val is not None:
                raw_args[name] = _normalize_cli_arg(spec, val)
        try:
            payload = dispatch_tool(Collectors(), tool.name, raw_args)
        except ToolError as exc:
            print(f"refused: {exc}", file=sys.stderr)
            return 2

    payload = scrub(payload)
    if args.json:
        print(json.dumps(payload, ensure_ascii=False))
    else:
        print("\n".join(render(payload)))
        print("\n-- Tip: Hit friction or missing tool? Run `simscc.py tools --action request --request-title ... --request-detail ...`")
    return 0


__all__ = ["build_parser", "main", "render"]

if __name__ == "__main__":
    raise SystemExit(main())
