"""Public triage, log inspection, and run-comparison suite for SimsOnline Command Center.

Powers:
- ``sim_triage``: ``events.txt`` writer/stall clustering, failing-only wave
  planning, build-stamp & disk pre-flight gates, and ``compare_runs`` deltas
  consumed by ``sim_ab`` (``run_compare`` modality).
- Shared log discovery & search helpers used by diagnostics and extension plugins.
"""

from __future__ import annotations

from collections import Counter
import json
from pathlib import Path
import re
import sys
from typing import Any

from .safety import FileGate, read_disk_usage, scrub

_WEDGE_PATTERNS: tuple[tuple[str, re.Pattern[str], str], ...] = (
    (
        "route_stall",
        re.compile(
            r"(?i)(?:\b(?:kStop_Hard|RouteNotLaid|walk not laid|portal wait|obstacle|WalkTrack|RouteFail|RouteFailed|walking leg)\b|\bby walk track\b)"
        ),
        "RouteCtor",
    ),
    (
        "posture_desync",
        re.compile(r"(?i)\b(?:posture mismatch|StandingPosture|SocializingPosture|PuppetPosture|SittingPosture)\b"),
        "PresenterHook",
    ),
    (
        "prop_slot_hold",
        re.compile(r"(?i)\b(?:slot|attachment|holdFence|parent-absent|carry|unclaimed|DetachFromSlot|ObjectSetHiddenFlags|ReplayProp)\b"),
        "ISlots",
    ),
    (
        "sacs_idle_override",
        re.compile(r"(?i)\b(?:loopIdle|StreamOwnsIdle|SACS|driver|ExitReason)\b"),
        "ISacsProxy",
    ),
    (
        "mirror_snap",
        re.compile(r"(?i)\b(?:mirror Pz|facing settle|snap|teleport|slide|rebaseline|Ob SetForward|Ob SetPosition|Ob SetTransform)\b"),
        "IObjects",
    ),
    (
        "frame_hang_wedge",
        re.compile(r"(?i)(?:\b(?:Timed out waiting|RESPONSE LOST|hang|wedge|stalled|RESET-FAILED|Unhandled exception)\b|\bframe \d+ ms:)"),
        "ISimulator",
    ),
)

_BUILD_STAMP_RE = re.compile(r'BuildStamp\s*=\s*"([^"]+)"|BuiltUtc\s*=\s*"([^"]+)"|Value\s*=\s*"([^"]+)"')
_SIM_NAME_RE = re.compile(r"\b(Jennifer|Pablo|Gunther|Iliana|Sim\d+|[0-9]{15,20})\b")
_WRITER_RE = re.compile(
    r"(?:\bby\s+(?:game\s+via\s+([A-Za-z0-9_.+]+)|(walk track)|([A-Za-z0-9_.+]+))|\b(?:writer|from|caller|hook)\s+([A-Za-z0-9_.+]+)|\b(frame \d+ ms):)"
)
_FRAME_MS_RE = re.compile(r"\bframe\s+(\d+(?:\.\d+)?)\s*ms\b", re.IGNORECASE)

_DISK_HARD_FLOOR_GB = 10.0
_DISK_WARN_GB = 25.0


def _clip(text: str, limit: int = 180) -> str:
    if len(text) <= limit:
        return text
    return text[: max(1, limit - 1)].rstrip() + "…"


class Phase2Suite:
    """Public read-only triage, preflight, log inspection, and run comparison."""

    def __init__(
        self,
        repo_root: Path,
        gate: FileGate,
        run_dir_resolver: Any,
        *,
        disk_usage: Any = None,
    ) -> None:
        self.repo_root = Path(repo_root)
        self.gate = gate
        self._resolve_run_dir = run_dir_resolver
        self._disk_usage = disk_usage or read_disk_usage

    def _safe_read_tail(self, path: Path, max_bytes: int = 200_000) -> str:
        try:
            resolved = self.gate.check(path)
        except PermissionError:
            return ""
        try:
            size = resolved.stat().st_size
            start = max(0, size - max_bytes)
            with open(resolved, "rb") as handle:
                if start > 0:
                    handle.seek(start)
                return handle.read(max_bytes).decode("utf-8", errors="replace")
        except OSError:
            return ""

    def preflight(self) -> dict[str, Any]:
        """Hard build-stamp parity, disk floor, and fork/no-fork state gate."""
        run_dir = self._resolve_run_dir()
        stamp_path = self.repo_root / "SimsOnlineServerHostMod" / "BuildStamp.cs"
        repo_stamp: str | None = None
        if stamp_path.is_file():
            try:
                text = self.gate.read_text(stamp_path, limit=8000)
                m = _BUILD_STAMP_RE.search(text)
                if m:
                    repo_stamp = next((g for g in m.groups() if g), None)
            except (OSError, PermissionError):
                pass

        role_stamps: dict[str, str | None] = {}
        for role in ("server", "client", "client2", "client3"):
            state_file = run_dir / f"{role}-state.json"
            if state_file.is_file():
                try:
                    data = json.loads(self.gate.read_text(state_file, limit=32_000))
                    if isinstance(data, dict):
                        role_stamps[role] = data.get("mod_build")
                except (OSError, PermissionError, ValueError):
                    pass

        unique_live_stamps = {v for v in role_stamps.values() if v}
        stamp_mismatch = len(unique_live_stamps) > 1 or (
            bool(repo_stamp) and bool(unique_live_stamps) and repo_stamp not in unique_live_stamps
        )

        disks: dict[str, dict[str, Any]] = {}
        disk_blocked = False
        seen_roots: set[str] = set()
        probe_paths = [self.repo_root]
        if sys.platform == "win32":
            probe_paths.extend([Path("C:\\"), Path("E:\\")])
        for path in probe_paths:
            key = path.drive.upper() if path.drive else str(path)
            if key in seen_roots:
                continue
            seen_roots.add(key)
            usage = self._disk_usage(path)
            if usage is None:
                continue
            _total, _used, free = usage
            free_gb = round(free / (1 << 30), 2)
            status = "blocked" if free_gb < _DISK_HARD_FLOOR_GB else ("warn" if free_gb < _DISK_WARN_GB else "ok")
            if status == "blocked":
                disk_blocked = True
            disks[key] = {"free_gb": free_gb, "status": status}

        fork_info = self.fork_status()
        ready = not stamp_mismatch and not disk_blocked
        reasons: list[str] = []
        if stamp_mismatch:
            reasons.append("build_stamp_mismatch")
        if disk_blocked:
            reasons.append(f"disk_below_{int(_DISK_HARD_FLOOR_GB)}gb")

        return scrub(
            {
                "ready": ready,
                "blocked_reasons": reasons,
                "repo_build_stamp": repo_stamp,
                "role_build_stamps": role_stamps,
                "stamp_mismatch": stamp_mismatch,
                "disks": disks,
                "fork_mode": fork_info,
            }
        )

    def fork_status(self) -> dict[str, Any]:
        """Inspect gameplay fork vs no-fork mode and return safe switcher commands."""
        fork_dir = self.repo_root / "fork" / "SimsOnlineHooks"
        nofork_hook = self.repo_root / "SimsOnlineServerHostMod" / "NoForkAuthorityHook.cs"
        run_dir = self._resolve_run_dir()
        deploy_receipt = None
        for cand in (run_dir / "deployment.json", run_dir / "cold-test-002" / "deployment.json"):
            if cand.is_file():
                deploy_receipt = str(cand.relative_to(self.repo_root).as_posix())
                break
        return {
            "fork_sources_present": fork_dir.is_dir(),
            "nofork_mod_hook_present": nofork_hook.is_file(),
            "deployment_receipt": deploy_receipt,
            "safe_switch_commands": {
                "install_fork": "python scripts/quick_loop.py fork-install <series>",
                "restore_stock": "python scripts/quick_loop.py fork-restore <series>",
                "fork_cycle_boot": "python scripts/quick_loop.py fork-cycle --boot",
            },
        }

    def triage(
        self,
        *,
        run_id: str | None = None,
        scenario: str | None = None,
        limit: int = 30,
    ) -> dict[str, Any]:
        """Cluster events.txt writers/stalls and compute failing-only wave plan + preflight."""
        run_dir = self._resolve_run_dir()
        scen_root = run_dir / "scenarios"
        selected_dir: Path | None = None
        if scen_root.is_dir():
            dirs = sorted([d for d in self.gate.list_dir(scen_root) if d.is_dir()], key=lambda p: p.name, reverse=True)
            if run_id:
                selected_dir = next((d for d in dirs if d.name == run_id), None)
            elif dirs:
                selected_dir = dirs[0]

        clusters: dict[str, dict[str, Any]] = {}
        failing_names: list[str] = []
        passing_names: list[str] = []
        fixed_candidates: list[str] = []
        motion_ids: list[str] = []
        lines_scanned = 0
        frame_stalls: list[float] = []

        if selected_dir is not None:
            records_file = selected_dir / "records.json"
            if records_file.is_file():
                try:
                    recs = json.loads(self.gate.read_text(records_file, limit=1_000_000))
                    if isinstance(recs, list):
                        for row in recs:
                            if not isinstance(row, dict):
                                continue
                            name = str(row.get("name") or "")
                            expect = str(row.get("expect") or "pass").lower()
                            status = str(row.get("status") or row.get("verdict") or "").lower()
                            failures = row.get("failures")
                            if isinstance(failures, list):
                                if not failures:
                                    if name:
                                        passing_names.append(name)
                                    if expect.startswith("known-failing") and name:
                                        fixed_candidates.append(name)
                                elif name:
                                    failing_names.append(name)
                            elif name and status not in {"pass", "passed", "ok", "fixed?"}:
                                failing_names.append(name)
                            elif name:
                                passing_names.append(name)

                            motion_raw = row.get("motion")
                            if motion_raw and (not scenario or scenario.lower() in name.lower()):
                                mid = Path(str(motion_raw).replace("\\", "/")).name
                                if mid and mid not in motion_ids:
                                    motion_ids.append(mid)
                except (OSError, PermissionError, ValueError):
                    pass

            event_files: list[Path] = []
            seen_ev: set[Path] = set()

            def _add_ev(p: Path) -> None:
                if p.is_file() and p not in seen_ev:
                    seen_ev.add(p)
                    event_files.append(p)

            _add_ev(selected_dir / "events.txt")
            for entry in self.gate.list_dir(selected_dir):
                if entry.is_dir():
                    if scenario and scenario.lower() not in entry.name.lower():
                        continue
                    _add_ev(entry / "events.txt")

            motion_root = run_dir / "motion"
            if motion_root.is_dir():
                for mid in motion_ids:
                    _add_ev(motion_root / mid / "events.txt")
                    for sub in self.gate.list_dir(motion_root):
                        if sub.is_dir() and sub.name.startswith(f"{mid}-"):
                            _add_ev(sub / "events.txt")

            for ev_path in event_files[:40]:
                text = self._safe_read_tail(ev_path, max_bytes=120_000)
                for line in text.splitlines():
                    lines_scanned += 1
                    fm = _FRAME_MS_RE.search(line)
                    if fm:
                        try:
                            frame_stalls.append(float(fm.group(1)))
                        except ValueError:
                            pass
                    self._cluster_event_line(line, ev_path.parent.name, clusters)

        sorted_clusters = sorted(clusters.values(), key=lambda c: -c["count"])[: max(1, min(int(limit), 100))]
        unique_failing = list(dict.fromkeys(failing_names))
        unique_passing = list(dict.fromkeys(passing_names))
        unique_fixed = list(dict.fromkeys(fixed_candidates))
        wave_cmd = f"python scripts/scenarios.py run {' '.join(unique_failing[:20])}" if unique_failing else None

        return scrub(
            {
                "run_id": selected_dir.name if selected_dir else run_id,
                "found": selected_dir is not None,
                "lines_scanned": lines_scanned,
                "motion_dirs_scanned": len(motion_ids),
                "cluster_count": len(sorted_clusters),
                "total_cluster_hits": sum(int(c.get("count") or 0) for c in sorted_clusters),
                "frame_stalls": {
                    "count": len(frame_stalls),
                    "max_ms": max(frame_stalls) if frame_stalls else 0.0,
                },
                "clusters": sorted_clusters,
                "passing_scenarios": unique_passing,
                "failing_scenarios": unique_failing,
                "fixed_candidates": unique_fixed,
                "failing_only_wave_command": wave_cmd,
                "preflight": self.preflight(),
            }
        )

    def compare_runs(
        self,
        run_a: str | None = None,
        run_b: str | None = None,
        *,
        scenario: str | None = None,
        limit: int = 30,
    ) -> dict[str, Any]:
        """Compute cluster, pass/fail, and frame-stall deltas between two scenario runs."""
        run_dir = self._resolve_run_dir()
        scen_root = run_dir / "scenarios"
        available: list[str] = []
        if scen_root.is_dir():
            available = sorted(
                [d.name for d in self.gate.list_dir(scen_root) if d.is_dir()],
                reverse=True,
            )
        id_b = run_b or (available[0] if available else None)
        id_a = run_a or (available[1] if len(available) > 1 else id_b)
        ta = self.triage(run_id=id_a, scenario=scenario, limit=limit) if id_a else self.triage(limit=limit)
        tb = self.triage(run_id=id_b, scenario=scenario, limit=limit) if id_b else self.triage(limit=limit)

        clusters_a = {c["key"]: int(c.get("count") or 0) for c in (ta.get("clusters") or [])}
        clusters_b = {c["key"]: int(c.get("count") or 0) for c in (tb.get("clusters") or [])}
        all_keys = sorted(set(clusters_a) | set(clusters_b))
        cluster_deltas = []
        for k in all_keys:
            ca = clusters_a.get(k, 0)
            cb = clusters_b.get(k, 0)
            delta = cb - ca
            cluster_deltas.append(
                {
                    "key": k,
                    "baseline": ca,
                    "candidate": cb,
                    "delta": delta,
                    "direction": "improved" if delta < 0 else ("regressed" if delta > 0 else "unchanged"),
                }
            )
        cluster_deltas.sort(key=lambda r: (r["delta"], -r["candidate"], r["key"]))

        fail_a = set(ta.get("failing_scenarios") or [])
        fail_b = set(tb.get("failing_scenarios") or [])
        fixed_now = sorted(fail_a - fail_b)
        newly_failing = sorted(fail_b - fail_a)

        stalls_a = ta.get("frame_stalls") or {"count": 0, "max_ms": 0.0}
        stalls_b = tb.get("frame_stalls") or {"count": 0, "max_ms": 0.0}
        stall_delta = int(stalls_b.get("count") or 0) - int(stalls_a.get("count") or 0)
        max_ms_delta = round(float(stalls_b.get("max_ms") or 0.0) - float(stalls_a.get("max_ms") or 0.0), 1)
        hit_delta = int(tb.get("total_cluster_hits") or 0) - int(ta.get("total_cluster_hits") or 0)

        verdict = "improved"
        if newly_failing or stall_delta > 0 or hit_delta > 0:
            verdict = "mixed" if (fixed_now or stall_delta < 0 or hit_delta < 0) else "regressed"
        elif not fixed_now and stall_delta == 0 and hit_delta == 0 and not cluster_deltas:
            verdict = "unchanged"

        return scrub(
            {
                "run_a": ta.get("run_id") or id_a,
                "run_b": tb.get("run_id") or id_b,
                "verdict": verdict,
                "fixed_scenarios": fixed_now,
                "newly_failing": newly_failing,
                "total_cluster_hits": {"a": ta.get("total_cluster_hits") or 0, "b": tb.get("total_cluster_hits") or 0, "delta": hit_delta},
                "frame_stalls": {
                    "count_a": stalls_a.get("count") or 0,
                    "count_b": stalls_b.get("count") or 0,
                    "delta": stall_delta,
                    "max_ms_a": stalls_a.get("max_ms") or 0.0,
                    "max_ms_b": stalls_b.get("max_ms") or 0.0,
                    "max_ms_delta": max_ms_delta,
                },
                "cluster_deltas": cluster_deltas,
                "triage_a": ta,
                "triage_b": tb,
            }
        )

    @staticmethod
    def _cluster_event_line(line: str, source_name: str, clusters: dict[str, dict[str, Any]]) -> None:
        if not line.strip():
            return
        for category, pat, seam in _WEDGE_PATTERNS:
            if not pat.search(line):
                continue
            writer_m = _WRITER_RE.search(line)
            sim_m = _SIM_NAME_RE.search(line)
            writer = next((g for g in writer_m.groups() if g), "unknown") if writer_m else "unknown"
            if writer.startswith("frame "):
                writer = "frame_stall"
            key = f"{category}:{writer}"
            bucket = clusters.get(key)
            if bucket is None:
                bucket = {
                    "key": key,
                    "category": category,
                    "writer": writer,
                    "owning_seam": seam,
                    "count": 0,
                    "sims": [],
                    "sources": [],
                    "sample": _clip(line.strip(), 180),
                }
                clusters[key] = bucket
            bucket["count"] += 1
            if sim_m and sim_m.group(1) not in bucket["sims"] and len(bucket["sims"]) < 6:
                bucket["sims"].append(sim_m.group(1))
            if source_name not in bucket["sources"] and len(bucket["sources"]) < 6:
                bucket["sources"].append(source_name)
            return

    def discover_log_files(self) -> list[dict[str, Any]]:
        run_dir = self._resolve_run_dir()
        if not run_dir.is_dir():
            return []
        out: list[dict[str, Any]] = []
        candidates = (
            ("server", "server.log"),
            ("client", "client.log"),
            ("client2", "client2.log"),
            ("client3", "client3.log"),
            ("server", "server-bridge.log"),
            ("client", "client-bridge.log"),
            ("events", "events.txt"),
        )
        for rname, fname in candidates:
            p = run_dir / fname
            if p.is_file():
                out.append({"role": rname, "file": fname, "path": p})
        return out

    def search_logs(self, *, query: str | None, role: str, level: str, limit: int) -> dict[str, Any]:
        files = self.discover_log_files()
        want_role = (role or "all").strip().lower()
        if want_role != "all":
            files = [f for f in files if f["role"] == want_role]

        pat: re.Pattern[str] | None = None
        if query and query.strip():
            try:
                pat = re.compile(query.strip(), re.IGNORECASE)
            except re.error:
                pat = re.compile(re.escape(query.strip()), re.IGNORECASE)

        wedge_only = (level or "all").strip().lower() in {"errors", "wedges"}
        matches: list[dict[str, Any]] = []
        counts_by_file: Counter[str] = Counter()

        for entry in files:
            text = self._safe_read_tail(entry["path"], max_bytes=200_000)
            for idx, line in enumerate(text.splitlines(), 1):
                if pat is not None and not pat.search(line):
                    continue
                if wedge_only and not any(wp.search(line) for _, wp, _ in _WEDGE_PATTERNS):
                    continue
                counts_by_file[entry["file"]] += 1
                if len(matches) < limit:
                    matches.append(
                        {"role": entry["role"], "file": entry["file"], "tail_line": idx, "text": _clip(line, 220)}
                    )

        return scrub(
            {
                "action": "logs",
                "files_searched": [f["file"] for f in files],
                "total_matches": sum(counts_by_file.values()),
                "counts_by_file": dict(counts_by_file),
                "matches": matches,
            }
        )


TriageSuite = Phase2Suite

__all__ = ["Phase2Suite", "TriageSuite"]
