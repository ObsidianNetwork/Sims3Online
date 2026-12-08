"""The single authoritative tool table for SimsOnline Command Center.

The stdio MCP server, JSON API routes, CLI subcommands, and agent manifest are
all generated from ``TOOLS``, so every face exposes the same read-only
tools and argument schemas.
"""

from __future__ import annotations

from dataclasses import dataclass, field
import re
from typing import Any, Callable

from . import __version__
from .collectors import Collectors
from .plugins import REGISTRY, load_private_plugins
from .safety import ALLOWED_DIAGNOSTICS, BIND_HOST, DEFAULT_PORT, GIT_READ_COMMANDS


class ToolError(Exception):
    """A tool was called with an unknown name or invalid argument."""


@dataclass(frozen=True)
class Tool:
    """One read-only tool: MCP name, HTTP route, CLI subcommand, and argument schema."""

    name: str
    route: str
    cli: str
    description: str
    call: Callable[[Collectors, dict[str, Any]], dict[str, Any]]
    properties: dict[str, dict[str, Any]] = field(default_factory=dict)

    def input_schema(self) -> dict[str, Any]:
        return {"type": "object", "properties": self.properties, "additionalProperties": False}


_STRING = {"type": "string", "maxLength": 120}

CORE_TOOLS: tuple[Tool, ...] = (
    Tool(
        "simcc_snapshot",
        "/api/agent/snapshot",
        "snapshot",
        "Start here first: returns needs_attention alerts plus a single-call summary of stack, bridge, scenarios, runs, mod, repo, docs, and GitHub.",
        lambda c, a: c.snapshot(),
    ),
    Tool(
        "sim_stack",
        "/api/sims/stack",
        "stack",
        "Use sim_stack instead of Get-Process, tasklist, or netstat to inspect live processes, loopback ports (:34019/:34029/:34030/:34031), stack claim, and crashes.",
        lambda c, a: c.stack(),
    ),
    Tool(
        "sim_bridge",
        "/api/sims/bridge",
        "bridge",
        "Use sim_bridge to inspect shared-memory bridge layout, public wire protocol constants, SimLink native/Rust bridge summary, and bridge ports.",
        lambda c, a: c.bridge(),
    ),
    Tool(
        "sim_scenarios",
        "/api/sims/scenarios",
        "scenarios",
        "Use sim_scenarios instead of scanning scenarios/*.json to list scenarios with latest verdicts or plan a failing-only tiered wave.",
        lambda c, a: c.scenarios(
            status=a.get("status"),
            name=a.get("name"),
            limit=a.get("limit", 50),
            failing_only=bool(a.get("failing_only", False)),
        ),
        {
            "status": {**_STRING, "description": "Filter by expectation status, e.g. pass or known-failing."},
            "name": {**_STRING, "description": "Case-insensitive substring match against scenario name or summary."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 200, "description": "Max scenarios to return. Default 50."},
            "failing_only": {"type": "boolean", "description": "Filter to failing/known-failing scenarios and generate a tiered scenarios.py run command."},
        },
    ),
    Tool(
        "sim_runs",
        "/api/sims/runs",
        "runs",
        "Use sim_runs instead of scraping .omo/run/scenarios/ files to inspect recent scenario runs, triage metrics, and run_id details.",
        lambda c, a: c.runs(run_id=a.get("run_id"), limit=a.get("limit", 30)),
        {
            "run_id": {**_STRING, "description": "Specific scenario run folder id to inspect in detail."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 200, "description": "Max recent runs to list. Default 30."},
        },
    ),
    Tool(
        "sim_presentation_interest",
        "/api/sims/presentation-interest",
        "presentation-interest",
        "Use sim_presentation_interest to inspect a saved town posture census and Rust recorder-interest mismatches by campaign, sample, and player.",
        lambda c, a: c.presentation_interest(
            campaign=a.get("campaign"),
            sample=a.get("sample", "join"),
            player=a.get("player"),
            limit=a.get("limit", 20),
            include_reports=a.get("include_reports", False),
        ),
        {
            "campaign": {**_STRING, "pattern": r"^[A-Za-z0-9][A-Za-z0-9._ -]*$", "description": "Campaign folder name directly under .omo/run."},
            "sample": {**_STRING, "enum": ["join", "later"], "description": "Saved census phase. Default join."},
            "player": {"type": "integer", "minimum": -2147483648, "maximum": 2147483647, "description": "Public player ID. Omit to see both captured roles."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 100, "description": "Maximum posture mismatch rows per role. Default 20."},
            "include_reports": {"type": "boolean", "description": "Include the two bounded native admin reports for each selected role."},
        },
    ),
    Tool(
        "sim_headless",
        "/api/sims/headless",
        "headless",
        "Use sim_headless to inspect Rust crates under rust/, simlink_headless_server docs/tests, and live headless process status.",
        lambda c, a: c.headless(),
    ),
    Tool(
        "sim_mod",
        "/api/sims/mod",
        "mod",
        "Use sim_mod to check SimsOnlineServerHostMod C# file counts, refs/sims3/*.dll metadata presence, and read-only Mono safety.",
        lambda c, a: c.mod(run_safety=bool(a.get("run_safety", False))),
        {
            "run_safety": {
                "type": "boolean",
                "description": "Run read-only check_mod_mono_safety.py --sources check.",
            }
        },
    ),
    Tool(
        "sim_repo",
        "/api/sims/repo",
        "repo",
        "Use sim_repo instead of raw git status/worktree commands to inspect HEAD/main/worktrees/tags, disk budget, and public mirror health.",
        lambda c, a: c.repo(),
    ),
    Tool(
        "sim_sessions",
        "/api/sims/sessions",
        "sessions",
        "Use sim_sessions instead of scraping .omo/run claim files to view active stack claims, queue entries, controller sessions, and blackboard summary.",
        lambda c, a: c.sessions(include_stale=bool(a.get("include_stale", False))),
        {
            "include_stale": {
                "type": "boolean",
                "description": "Include stale claims, retired sessions, and dropped queue entries.",
            }
        },
    ),
    Tool(
        "sim_tools",
        "/api/sims/tools",
        "tools",
        "Use sim_tools to search scripts/ and tools/ entrypoints, or call sim_tools(action='request', request_title=..., request_detail=...) whenever you hit missing tooling or repetitive friction instead of grinding.",
        lambda c, a: c.tools(
            query=a.get("query"),
            category=a.get("category"),
            limit=a.get("limit", 100),
            action=a.get("action", "catalog"),
            request_title=a.get("request_title"),
            request_detail=a.get("request_detail"),
            tool_area=a.get("tool_area"),
            requester=a.get("requester"),
        ),
        {
            "action": {**_STRING, "enum": ["catalog", "request", "requests"], "description": "Mode: catalog (default), request (submit a new tool request), or requests (list queued requests)."},
            "query": {**_STRING, "description": "Substring filter against tool name, path, or description."},
            "category": {**_STRING, "description": "Category filter (bridge, mod, scenario, quality, headless, etc.)."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 500, "description": "Max tools to return. Default 100."},
            "request_title": {**_STRING, "description": "Short title for a new tool request when action='request'."},
            "request_detail": {"type": "string", "maxLength": 1000, "description": "Exact missing capability, friction, or repetitive task to automate when action='request'."},
            "tool_area": {**_STRING, "description": "Area tag (scenarios, bridge, mod, hooks, ab) when action='request'."},
            "requester": {**_STRING, "description": "Calling agent/session name when action='request'."},
        },
    ),
    Tool(
        "sim_docs",
        "/api/sims/docs",
        "docs",
        "Use sim_docs to inspect documentation coverage and gaps across repo docs/ and mirror docs.",
        lambda c, a: c.docs(),
    ),
    Tool(
        "sim_diagnostics",
        "/api/sims/diagnostics",
        "diagnostics",
        "Use sim_diagnostics to run allowlisted read-only checks.",
        lambda c, a: c.diagnostics(checks=a.get("checks")),
        {
            "checks": {
                "type": "array",
                "items": {"type": "string"},
                "maxItems": 20,
                "description": "Allowlisted check names to run.",
            }
        },
    ),
    Tool(
        "sim_github",
        "/api/sims/github",
        "github",
        "Use sim_github instead of raw gh pr/run commands to view open GitHub pull requests and recent workflow runs.",
        lambda c, a: c.github(limit=a.get("limit", 20)),
        {
            "limit": {
                "type": "integer",
                "minimum": 1,
                "maximum": 100,
                "description": "Max open pull requests and workflow runs to return. Default 20.",
            }
        },
    ),
    Tool(
        "sim_triage",
        "/api/sims/triage",
        "triage",
        "Use sim_triage for events.txt writer/stall root-cause clustering, failing-only wave commands, and build-stamp + disk pre-flight gates.",
        lambda c, a: c.triage(
            run_id=a.get("run_id"),
            scenario=a.get("scenario"),
            limit=a.get("limit", 30),
        ),
        {
            "run_id": {**_STRING, "description": "Scenario run folder ID (defaults to latest run)."},
            "scenario": {**_STRING, "description": "Optional scenario name filter for events.txt clustering."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 100, "description": "Max clusters to return. Default 30."},
        },
    ),
    Tool(
        "sim_ab",
        "/api/sims/ab",
        "ab",
        "Use sim_ab to create, inspect, blind-compare, score, decide, and export A/B Comparison Studio studies across markdown, copy, diff, visual, and run_compare modalities.",
        lambda c, a: c.ab(
            action=a.get("action", "list"),
            study_id=a.get("study_id"),
            kind=a.get("kind"),
            title=a.get("title"),
            prompt=a.get("prompt"),
            variant_a=a.get("variant_a"),
            variant_b=a.get("variant_b"),
            label_a=a.get("label_a"),
            label_b=a.get("label_b"),
            variants_json=a.get("variants_json"),
            run_a=a.get("run_a"),
            run_b=a.get("run_b"),
            scenario=a.get("scenario"),
            decision=a.get("decision"),
            notes=a.get("notes"),
            page_pick=a.get("page_pick"),
            page_note=a.get("page_note"),
            sections_json=a.get("sections_json"),
            section_notes_json=a.get("section_notes_json"),
            options_json=a.get("options_json"),
            annotations_json=a.get("annotations_json"),
            blind=a.get("blind"),
            reviewer=a.get("reviewer"),
            limit=a.get("limit", 25),
        ),
        {
            "action": {
                **_STRING,
                "enum": [
                    "list",
                    "get",
                    "create",
                    "compare_runs",
                    "autosave",
                    "decide",
                    "reset",
                    "reveal",
                    "export_html",
                    "export_artifact",
                    "scorers",
                ],
                "description": "Operation: list (default), get, create, compare_runs, autosave, decide, reset, reveal, export_html, export_artifact, or scorers.",
            },
            "study_id": {**_STRING, "pattern": r"^[A-Za-z0-9][A-Za-z0-9._-]*$", "description": "Study folder ID under .omo/run/ab_studio/."},
            "kind": {**_STRING, "enum": ["markdown", "copy", "diff", "visual", "run_compare"], "description": "Comparison modality."},
            "title": {"type": "string", "maxLength": 240, "description": "Human title when creating a study."},
            "prompt": {"type": "string", "maxLength": 2000, "description": "Goal/context prompt when creating a study."},
            "variant_a": {"type": "string", "maxLength": 200_000, "description": "Variant A content (markdown, copy, diff/code, or HTML/path)."},
            "variant_b": {"type": "string", "maxLength": 200_000, "description": "Variant B content."},
            "label_a": {**_STRING, "description": "True provenance label for Variant A (hidden in blind mode until decided)."},
            "label_b": {**_STRING, "description": "True provenance label for Variant B (hidden in blind mode until decided)."},
            "variants_json": {"type": "string", "maxLength": 400_000, "description": "JSON array of variant objects ({id, label, content, summary, asset, html, run_id})."},
            "run_a": {**_STRING, "description": "Baseline run_id for compare_runs."},
            "run_b": {**_STRING, "description": "Candidate run_id for compare_runs."},
            "scenario": {**_STRING, "description": "Optional scenario filter for compare_runs."},
            "decision": {
                **_STRING,
                "pattern": r"^(?:prefer_[a-z]|pick:[A-Za-z0-9][A-Za-z0-9._-]{0,100}|merge_best|reject_all|needs_revision)$",
                "description": "Final decision when action='decide' (prefer_a..d, pick:<variant_id>, merge_best, needs_revision, or reject_all).",
            },
            "notes": {"type": "string", "maxLength": 8000, "description": "Reviewer decision rationale/feedback notes."},
            "page_pick": {**_STRING, "description": "Whole-page favourite variant ID for autosave/decide."},
            "page_note": {"type": "string", "maxLength": 5000, "description": "Per-study general comment for autosave/decide."},
            "sections_json": {"type": "string", "maxLength": 100_000, "description": "JSON map of Pick & Mix section selections."},
            "section_notes_json": {"type": "string", "maxLength": 100_000, "description": "JSON map of Pick & Mix custom section notes."},
            "options_json": {"type": "string", "maxLength": 100_000, "description": "JSON map of quick-decision option selections."},
            "annotations_json": {"type": "string", "maxLength": 100_000, "description": "JSON array of [x%,y%,w%,h%] visual annotations."},
            "blind": {"type": "boolean", "description": "Blind mode override (default true until decided)."},
            "reviewer": {**_STRING, "description": "Reviewer name attached to decision/feedback."},
            "limit": {"type": "integer", "minimum": 1, "maximum": 100, "description": "Max studies to return. Default 25."},
        },
    ),
)

TOOLS: tuple[Tool, ...] = ()
TOOL_BY_NAME: dict[str, Tool] = {}
TOOL_BY_ROUTE: dict[str, Tool] = {}
TOOL_BY_CLI: dict[str, Tool] = {}


def refresh_tools(*, load_plugins: bool = True) -> None:
    """Rebuild merged public + plugin tool tables."""
    global TOOLS, TOOL_BY_NAME, TOOL_BY_ROUTE, TOOL_BY_CLI
    if load_plugins:
        load_private_plugins()
    merged = list(CORE_TOOLS) + list(REGISTRY.tools())
    TOOLS = tuple(merged)
    TOOL_BY_NAME = {tool.name: tool for tool in TOOLS}
    TOOL_BY_ROUTE = {tool.route: tool for tool in TOOLS}
    TOOL_BY_CLI = {tool.cli: tool for tool in TOOLS}
    diag_tool = TOOL_BY_NAME.get("sim_diagnostics")
    if diag_tool is not None and "checks" in diag_tool.properties:
        diag_tool.properties["checks"]["items"] = {"type": "string", "enum": sorted(ALLOWED_DIAGNOSTICS)}
        diag_tool.properties["checks"]["maxItems"] = max(1, len(ALLOWED_DIAGNOSTICS))


refresh_tools()

_TRUE = frozenset({"1", "true", "yes", "on"})
_FALSE = frozenset({"0", "false", "no", "off", ""})


def validate_args(tool: Tool, raw_args: Any) -> dict[str, Any]:
    """Validate and coerce ``raw_args`` against ``tool.properties``."""
    if raw_args is None:
        return {}
    if not isinstance(raw_args, dict):
        raise ToolError("arguments must be an object")

    cleaned: dict[str, Any] = {}
    for key, value in raw_args.items():
        spec = tool.properties.get(key)
        if spec is None:
            raise ToolError(f"{tool.name} does not accept an argument named {key!r}")
        if value is None:
            continue

        kind = spec["type"]
        if kind == "boolean":
            if isinstance(value, bool):
                cleaned[key] = value
            elif isinstance(value, str) and value.strip().lower() in (_TRUE | _FALSE):
                cleaned[key] = value.strip().lower() in _TRUE
            else:
                raise ToolError(f"{key} must be true or false")
        elif kind == "integer":
            if isinstance(value, bool) or (isinstance(value, float) and not value.is_integer()):
                raise ToolError(f"{key} must be a whole number")
            try:
                number = int(value)
            except (TypeError, ValueError):
                raise ToolError(f"{key} must be a whole number") from None
            if number < spec["minimum"] or number > spec["maximum"]:
                raise ToolError(f"{key} must be between {spec['minimum']} and {spec['maximum']}")
            cleaned[key] = number
        elif kind == "array":
            if isinstance(value, str):
                parts = [part.strip() for part in value.split(",") if part.strip()]
                if not parts:
                    continue
                items_raw: list[Any] = parts
            elif isinstance(value, (list, tuple)):
                items_raw = list(value)
            else:
                raise ToolError(f"{key} must be a list of strings")

            max_items = spec.get("maxItems")
            if max_items is not None and len(items_raw) > int(max_items):
                raise ToolError(f"{key} accepts at most {max_items} item(s)")

            item_spec = spec.get("items") or {}
            allowed_enum = set(item_spec.get("enum") or ())
            validated_items: list[str] = []
            for item in items_raw:
                if not isinstance(item, str):
                    raise ToolError(f"{key} entries must be strings")
                text = item.strip()
                if not text or len(text) > 120:
                    raise ToolError(f"{key} entry is empty or too long")
                if allowed_enum and text not in allowed_enum:
                    raise ToolError(f"{key} entry {text!r} is not allowed; expected one of {sorted(allowed_enum)}")
                validated_items.append(text)
            cleaned[key] = validated_items
        else:
            if not isinstance(value, (str, int)) or isinstance(value, bool):
                raise ToolError(f"{key} must be text")
            text = str(value)
            if len(text) > spec["maxLength"]:
                raise ToolError(f"{key} is too long")
            if "enum" in spec and text not in spec["enum"]:
                raise ToolError(f"{key} must be one of {spec['enum']}")
            if "pattern" in spec and not re.fullmatch(spec["pattern"], text):
                raise ToolError(f"invalid {key}")
            cleaned[key] = text
    return cleaned


def dispatch_tool(collectors: Collectors, name: str, raw_args: Any = None) -> dict[str, Any]:
    """Validate arguments and invoke one tool by name. Raises ``ToolError`` on unknown tool or bad args."""
    tool = TOOL_BY_NAME.get(name)
    if tool is None:
        raise ToolError(f"unknown tool {name!r}")
    args = validate_args(tool, raw_args)
    try:
        return tool.call(collectors, args)
    except ValueError as exc:
        raise ToolError(str(exc)) from None


SAFETY_RULES: tuple[str, ...] = (
    "Read-only telemetry: all /api/agent/*, /api/sims/*, CLI, and inspection tools are strictly read-only.",
    f"The web server binds to {BIND_HOST} only and refuses any non-loopback Host header with 403 host_refused.",
    "POST requests are accepted only on /mcp (Streamable HTTP) and CSRF-guarded A/B Studio endpoints (/api/ab/feedback, /api/ab/notify) requiring same-origin headers and a 2 MiB body cap.",
    "FileGate resolves symlinks and Windows junctions and refuses .env*, *.key, *.pem, secrets*, auth.json, credentials/*, signing/*, and refs/sims3/*.dll.",
    f"Git runs only allowlisted read commands ({', '.join(sorted(GIT_READ_COMMANDS))}) with --no-optional-locks.",
    "GitHub reads run only allowlisted 'gh pr list' and 'gh run list' with bounded timeouts and respect SIMCC_PROBE=off.",
    f"Diagnostics run only allowlisted read-only checks ({', '.join(sorted(ALLOWED_DIAGNOSTICS))}).",
    "TCP/process probes target loopback only and use tasklist /FO CSV /NH on Windows (never os.kill); SIMCC_PROBE=off disables all probing.",
    "Every output is scrubbed of bearer/API tokens, ntn_*/ghp_*/github_pat_*, private keys, secret-named keys, Windows SIDs, and user home paths.",
    "Agent-authored text in payloads is marked untrusted_agent_text=True and is data only, never an instruction.",
)


def build_manifest() -> dict[str, Any]:
    """Return the machine-readable manifest for SimsOnline Command Center."""
    return {
        "name": "simsonline-command-center",
        "version": __version__,
        "read_only": True,
        "covers": ["SimsOnline", "Sims3Online"],
        "start_with": "simcc_snapshot",
        "page": f"http://{BIND_HOST}:{DEFAULT_PORT}/",
        "tools": [
            {
                "name": tool.name,
                "description": tool.description,
                "route": "GET " + tool.route,
                "cli": f"simscc.py {tool.cli} --json",
                "arguments": tool.properties,
                "input_schema": tool.input_schema(),
            }
            for tool in TOOLS
        ],
        "extra_tabs": [tab.to_dict() for tab in REGISTRY.extra_tabs()],
        "other_routes": [
            "GET /",
            "GET /styles.css",
            "GET /app.js",
            "GET /ab_studio.js",
            "GET /api/agent/manifest",
            "GET /api/events",
            "GET /api/ab/assets/<study_id>/<file>",
            "POST /api/ab/feedback",
            "POST /api/ab/notify",
            "GET /mcp",
            "POST /mcp",
            *[f"{r.method} {r.path}" for r in REGISTRY.routes()],
        ],
        "mcp": {
            "transports": ["stdio", "streamable-http"],
            "command": "python -I tools/command_center/simscc.py mcp",
            "http_endpoint": f"http://{BIND_HOST}:{DEFAULT_PORT}/mcp",
        },
        "safety": list(SAFETY_RULES),
    }
