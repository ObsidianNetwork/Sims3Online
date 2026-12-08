"""A/B Comparison Studio backend for SimsOnline Command Center.

Supports 5 modalities (``markdown``, ``copy``, ``diff``, ``visual``, ``run_compare``),
Blind Mode defaults (hiding variant provenance until a decision is made or explicitly
revealed), Pick & Mix section synthesis, proportional ``[x%,y%,w%,h%]`` visual
annotations, zero-LLM pre-flight scorers, atomic feedback persistence under
``.omo/run/ab_studio/``, SSE change notifications, single-file offline HTML export,
and Markdown artifact generation.
"""

from __future__ import annotations

from datetime import datetime, timezone
import difflib
import html
import json
import os
from pathlib import Path
import re
import threading
import uuid
from typing import Any

from .ab_scorers import DISCORD_CHAR_LIMIT, PR_TITLE_CHAR_LIMIT, run_all_scorers
from .plugins import REGISTRY
from .safety import scrub, within

VALID_KINDS = frozenset({"markdown", "copy", "diff", "visual", "run_compare"})
VALID_DECISIONS = frozenset({"prefer_a", "prefer_b", "prefer_c", "prefer_d", "merge_best", "reject_all", "needs_revision"})
_PREFER_SLOT_RE = re.compile(r"^prefer_[a-z]$")
_PICK_DECISION_RE = re.compile(r"^pick:([A-Za-z0-9][A-Za-z0-9._-]{0,119})$")
VALID_TAGS = frozenset({"love", "change", "final", "note", "blocker", "polish", "win"})
TAG_LABELS: dict[str, str] = {
    "love": "Love / Keep",
    "change": "Change / Dislike",
    "final": "Use in Final",
    "note": "Note / Question",
    "blocker": "Change / Blocker",
    "polish": "Polish",
    "win": "Love / Win",
}
STUDY_ID_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,119}$")
ASSET_NAME_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")
_MD_HEADING_RE = re.compile(r"^(#{1,4})\s+(.+)$", re.MULTILINE)
_WORD_SPLIT_RE = re.compile(r"(\s+)")
_NULL_SCORE_RE = re.compile(
    r"\s*\(\s*(?:None|null|undefined)\s*(?:->|→)\s*(?:None|null|undefined)(?:/100)?\s*\)",
    re.IGNORECASE,
)


def _clean_variant_summary(summary: Any) -> str:
    text = str(summary or "").strip()
    if not text:
        return ""
    return _NULL_SCORE_RE.sub("", text).strip()

_ASSET_MIME_TYPES: dict[str, str] = {
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".webp": "image/webp",
    ".gif": "image/gif",
    ".svg": "image/svg+xml; charset=utf-8",
    ".html": "text/html; charset=utf-8",
    ".txt": "text/plain; charset=utf-8",
    ".md": "text/markdown; charset=utf-8",
    ".json": "application/json; charset=utf-8",
}

_STUDY_EVENT_LOCK = threading.Lock()
_STUDY_EVENT_SEQ = 0
_STUDY_EVENT_LOG: list[dict[str, Any]] = []


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def emit_ab_event(event_type: str, payload: dict[str, Any]) -> dict[str, Any]:
    """Record an in-memory SSE event consumed by ``Handler._send_events``."""
    global _STUDY_EVENT_SEQ
    with _STUDY_EVENT_LOCK:
        _STUDY_EVENT_SEQ += 1
        entry = {
            "seq": _STUDY_EVENT_SEQ,
            "event": event_type,
            "data": {**scrub(payload), "ts": _now_iso()},
        }
        _STUDY_EVENT_LOG.append(entry)
        if len(_STUDY_EVENT_LOG) > 100:
            del _STUDY_EVENT_LOG[: len(_STUDY_EVENT_LOG) - 100]
        return entry


def read_ab_events_since(last_seq: int) -> list[dict[str, Any]]:
    """Return all queued A/B SSE events strictly newer than ``last_seq``."""
    with _STUDY_EVENT_LOCK:
        return [dict(item) for item in _STUDY_EVENT_LOG if item["seq"] > last_seq]


def latest_ab_event_seq() -> int:
    with _STUDY_EVENT_LOCK:
        return _STUDY_EVENT_SEQ


def _atomic_write_text(target: Path, text: str) -> None:
    target.parent.mkdir(parents=True, exist_ok=True)
    tmp = target.with_name(f".{target.name}.{os.getpid()}.{uuid.uuid4().hex[:8]}.tmp")
    tmp.write_text(text, encoding="utf-8")
    os.replace(tmp, target)


def _extract_sections(kind: str, content: str) -> list[dict[str, str]]:
    text = content or ""
    if not text.strip():
        return []
    if kind in {"diff"}:
        hunks: list[dict[str, str]] = []
        current_title = "Header"
        buf: list[str] = []
        idx = 0
        for line in text.splitlines():
            if line.startswith(("diff --git ", "@@ ")):
                if buf:
                    idx += 1
                    hunks.append({"id": f"s{idx}", "title": current_title, "body": "\n".join(buf)})
                    buf = []
                current_title = line[:90]
            else:
                buf.append(line)
        if buf:
            idx += 1
            hunks.append({"id": f"s{idx}", "title": current_title, "body": "\n".join(buf)})
        return hunks[:40]

    matches = list(_MD_HEADING_RE.finditer(text))
    if not matches:
        return [{"id": "s1", "title": "Main Body", "body": text.strip()}]

    sections: list[dict[str, str]] = []
    if matches[0].start() > 0:
        preamble = text[: matches[0].start()].strip()
        if preamble:
            sections.append({"id": "s0", "title": "Preamble", "body": preamble})
    for idx, match in enumerate(matches):
        start = match.end()
        end = matches[idx + 1].start() if idx + 1 < len(matches) else len(text)
        body = text[start:end].strip()
        sections.append({"id": f"s{idx + 1}", "title": match.group(2).strip(), "body": body})
    return sections[:40]


def _word_diff_tokens(text_a: str, text_b: str) -> list[dict[str, str]]:
    toks_a = _WORD_SPLIT_RE.split(text_a or "")
    toks_b = _WORD_SPLIT_RE.split(text_b or "")
    sm = difflib.SequenceMatcher(a=toks_a, b=toks_b)
    ops: list[dict[str, str]] = []
    for tag, i1, i2, j1, j2 in sm.get_opcodes():
        if tag == "equal":
            ops.append({"op": "eq", "text": "".join(toks_a[i1:i2])})
        elif tag in {"replace", "delete"} and i2 > i1:
            ops.append({"op": "del", "text": "".join(toks_a[i1:i2])})
        if tag in {"replace", "insert"} and j2 > j1:
            ops.append({"op": "ins", "text": "".join(toks_b[j1:j2])})
    return ops[:600]


def _unified_line_diff(text_a: str, text_b: str, label_a: str = "A", label_b: str = "B") -> list[str]:
    lines_a = (text_a or "").splitlines()
    lines_b = (text_b or "").splitlines()
    return list(difflib.unified_diff(lines_a, lines_b, fromfile=label_a, tofile=label_b, lineterm=""))[:800]


class AbStudio:
    """Persistent A/B studio controller anchored under ``.omo/run/ab_studio``."""

    def __init__(self, collectors: Any) -> None:
        self.collectors = collectors
        self.repo_root = Path(collectors.repo_root)

    def studio_root(self) -> Path:
        root = Path(self.collectors._resolve_run_dir()) / "ab_studio"
        root.mkdir(parents=True, exist_ok=True)
        self.collectors.gate.add_root(root)
        return root

    def _study_dir(self, study_id: str) -> Path:
        clean_id = (study_id or "").strip()
        if not STUDY_ID_RE.fullmatch(clean_id):
            raise ValueError("invalid study_id; expected [A-Za-z0-9][A-Za-z0-9._-]*")
        root = self.studio_root()
        target = root / clean_id
        if not within(target, root):
            raise PermissionError("study_id escapes ab_studio root")
        return target

    def resolve_asset(self, study_id: str, filename: str) -> tuple[Path, str]:
        """Return validated ``(asset_path, content_type)`` confined to the study assets dir."""
        clean_file = (filename or "").strip()
        if not ASSET_NAME_RE.fullmatch(clean_file):
            raise ValueError("invalid asset filename")
        study_dir = self._study_dir(study_id)
        assets_dir = study_dir / "assets"
        candidate = assets_dir / clean_file
        if not assets_dir.is_dir() or not within(candidate, assets_dir) or not candidate.is_file():
            raise FileNotFoundError(f"asset {clean_file!r} not found")
        resolved = self.collectors.gate.check(candidate)
        ctype = _ASSET_MIME_TYPES.get(resolved.suffix.lower(), "application/octet-stream")
        return resolved, ctype

    def dispatch(self, *, action: str = "list", **kwargs: Any) -> dict[str, Any]:
        act = (action or "list").strip().lower()
        if act == "list":
            return self.list_studies(limit=int(kwargs.get("limit") or 25))
        if act == "get":
            return self.get_study(str(kwargs.get("study_id") or ""), blind=kwargs.get("blind"))
        if act == "create":
            return self.create_study(
                study_id=kwargs.get("study_id"),
                kind=str(kwargs.get("kind") or "markdown"),
                title=str(kwargs.get("title") or "A/B Comparison"),
                prompt=str(kwargs.get("prompt") or ""),
                variant_a=kwargs.get("variant_a"),
                variant_b=kwargs.get("variant_b"),
                label_a=kwargs.get("label_a"),
                label_b=kwargs.get("label_b"),
                variants_json=kwargs.get("variants_json"),
                blind=kwargs.get("blind"),
            )
        if act == "compare_runs":
            return self.create_run_comparison_study(
                run_a=kwargs.get("run_a"),
                run_b=kwargs.get("run_b"),
                scenario=kwargs.get("scenario"),
                study_id=kwargs.get("study_id"),
                title=kwargs.get("title"),
                blind=kwargs.get("blind"),
            )
        if act == "decide":
            return self.record_feedback(
                study_id=str(kwargs.get("study_id") or ""),
                decision=str(kwargs.get("decision") or ""),
                notes=kwargs.get("notes"),
                page_pick=kwargs.get("page_pick"),
                page_note=kwargs.get("page_note"),
                sections=kwargs.get("sections_json") if kwargs.get("sections_json") is not None else kwargs.get("sections"),
                section_notes=kwargs.get("section_notes_json") if kwargs.get("section_notes_json") is not None else kwargs.get("section_notes"),
                options=kwargs.get("options_json") if kwargs.get("options_json") is not None else kwargs.get("options"),
                annotations=kwargs.get("annotations_json") if kwargs.get("annotations_json") is not None else kwargs.get("annotations"),
                reviewer=str(kwargs.get("reviewer") or "human"),
            )
        if act == "autosave":
            return self.autosave_feedback(
                study_id=str(kwargs.get("study_id") or ""),
                notes=kwargs.get("notes"),
                page_pick=kwargs.get("page_pick"),
                page_note=kwargs.get("page_note"),
                sections=kwargs.get("sections_json") if kwargs.get("sections_json") is not None else kwargs.get("sections"),
                section_notes=kwargs.get("section_notes_json") if kwargs.get("section_notes_json") is not None else kwargs.get("section_notes"),
                options=kwargs.get("options_json") if kwargs.get("options_json") is not None else kwargs.get("options"),
                annotations=kwargs.get("annotations_json") if kwargs.get("annotations_json") is not None else kwargs.get("annotations"),
                reviewer=str(kwargs.get("reviewer") or "human"),
            )
        if act == "reset":
            return self.reset_feedback(str(kwargs.get("study_id") or ""))
        if act == "reveal":
            return self.reveal_study(str(kwargs.get("study_id") or ""))
        if act == "export_html":
            return self.export_html(str(kwargs.get("study_id") or ""))
        if act == "export_artifact":
            return self.export_artifact(str(kwargs.get("study_id") or ""))
        if act == "scorers":
            study = self._load_raw_study(str(kwargs.get("study_id") or ""))
            return {"study_id": study["study_id"], "preflight": run_all_scorers(study, repo_root=self.repo_root)}
        raise ValueError(
            f"unknown sim_ab action {action!r}; expected list, get, create, compare_runs, autosave, decide, reset, reveal, export_html, export_artifact, or scorers"
        )

    def _load_raw_study(self, study_id: str) -> dict[str, Any]:
        study_dir = self._study_dir(study_id)
        study_file = study_dir / "study.json"
        if not study_file.is_file():
            raise ValueError(f"study {study_id!r} not found")
        raw = json.loads(self.collectors.gate.read_text(study_file, limit=2_500_000))
        if not isinstance(raw, dict):
            raise ValueError("study.json must be a JSON object")
        fb_file = study_dir / "feedback.json"
        if fb_file.is_file():
            try:
                fb = json.loads(self.collectors.gate.read_text(fb_file, limit=1_000_000))
                if isinstance(fb, dict):
                    raw["feedback"] = fb
                    if fb.get("status") == "decided" or (fb.get("decision") and not fb.get("draft", False)):
                        raw["status"] = "decided"
            except (OSError, PermissionError, ValueError):
                pass
        return raw

    def _view_study(self, raw: dict[str, Any], *, blind_override: bool | None = None) -> dict[str, Any]:
        """Apply Blind Mode provenance masking and attach comparison computations + scores."""
        study = dict(raw)
        is_decided = study.get("status") == "decided"
        revealed = bool(study.get("revealed", False))
        if blind_override is False:
            blind_active = False
        elif blind_override is True:
            blind_active = True
        else:
            blind_active = bool(study.get("blind_default", True)) and not is_decided and not revealed

        study_id = str(study.get("study_id") or "")
        kind = str(study.get("kind") or "markdown")
        variants_view: list[dict[str, Any]] = []
        for idx, var in enumerate(study.get("variants") or []):
            v = dict(var)
            slot = v.get("slot_label") or f"Variant {chr(65 + idx)}"
            v["slot_label"] = slot
            v["summary"] = _clean_variant_summary(v.get("summary"))
            if blind_active:
                v["display_label"] = slot
                v.pop("true_label", None)
                v.pop("model", None)
                v.pop("author", None)
            else:
                true_lbl = v.get("true_label") or slot
                v["display_label"] = f"{slot} ({true_lbl})" if true_lbl != slot else slot
            if not v.get("sections"):
                v["sections"] = _extract_sections(kind, str(v.get("content") or ""))
            if v.get("asset") and not v.get("asset_url"):
                v["asset_url"] = f"/api/ab/assets/{study_id}/{v['asset']}"
            if kind == "copy":
                content = str(v.get("content") or "")
                lead = content.splitlines()[0].strip() if content.strip() else ""
                v["gauges"] = {
                    "chars": len(content),
                    "discord_limit": DISCORD_CHAR_LIMIT,
                    "discord_ok": len(content) <= DISCORD_CHAR_LIMIT,
                    "lead_chars": len(lead),
                    "pr_title_limit": PR_TITLE_CHAR_LIMIT,
                    "pr_title_ok": len(lead) <= PR_TITLE_CHAR_LIMIT,
                }
            variants_view.append(v)

        study["variants"] = variants_view
        study["blind_active"] = blind_active
        if len(variants_view) >= 2:
            a_text = str(variants_view[0].get("content") or "")
            b_text = str(variants_view[1].get("content") or "")
            study["line_diff"] = _unified_line_diff(
                a_text,
                b_text,
                variants_view[0]["slot_label"],
                variants_view[1]["slot_label"],
            )
            if kind == "copy":
                study["word_diff"] = _word_diff_tokens(a_text, b_text)
        else:
            study["line_diff"] = []

        study["preflight"] = run_all_scorers(study, repo_root=self.repo_root)
        return scrub(study)

    def list_studies(self, *, limit: int = 25) -> dict[str, Any]:
        root = self.studio_root()
        rows: list[dict[str, Any]] = []
        capped = max(1, min(int(limit), 100))
        dirs = sorted([d for d in self.collectors.gate.list_dir(root) if d.is_dir()], key=lambda p: p.name, reverse=True)
        for d in dirs[:capped]:
            sf = d / "study.json"
            if not sf.is_file():
                continue
            try:
                raw = self._load_raw_study(d.name)
                rows.append(
                    {
                        "study_id": raw.get("study_id") or d.name,
                        "title": raw.get("title") or d.name,
                        "kind": raw.get("kind") or "markdown",
                        "status": raw.get("status") or "open",
                        "blind_active": bool(raw.get("blind_default", True)) and raw.get("status") != "decided" and not raw.get("revealed"),
                        "variant_count": len(raw.get("variants") or []),
                        "created_at": raw.get("created_at"),
                        "updated_at": raw.get("updated_at"),
                        "decision": (raw.get("feedback") or {}).get("decision"),
                    }
                )
            except (OSError, PermissionError, ValueError):
                continue
        return scrub({"count": len(rows), "studies": rows})

    def get_study(self, study_id: str, *, blind: bool | None = None) -> dict[str, Any]:
        raw = self._load_raw_study(study_id)
        return {"study": self._view_study(raw, blind_override=blind)}

    def create_study(
        self,
        *,
        study_id: str | None = None,
        kind: str = "markdown",
        title: str = "A/B Comparison",
        prompt: str = "",
        variant_a: str | None = None,
        variant_b: str | None = None,
        label_a: str | None = None,
        label_b: str | None = None,
        variants_json: Any = None,
        blind: bool | None = None,
        extra_fields: dict[str, Any] | None = None,
    ) -> dict[str, Any]:
        norm_kind = (kind or "markdown").strip().lower()
        if norm_kind not in VALID_KINDS:
            raise ValueError(f"invalid kind {kind!r}; expected one of {sorted(VALID_KINDS)}")

        clean_id = (study_id or "").strip() or datetime.now(timezone.utc).strftime("ab-%Y%m%d-%H%M%S")
        if not STUDY_ID_RE.fullmatch(clean_id):
            raise ValueError("invalid study_id; expected [A-Za-z0-9][A-Za-z0-9._-]*")

        variants: list[dict[str, Any]] = []
        if variants_json is not None:
            parsed = json.loads(variants_json) if isinstance(variants_json, str) else variants_json
            if not isinstance(parsed, list) or not parsed:
                raise ValueError("variants_json must be a non-empty JSON array")
            for idx, item in enumerate(parsed):
                if not isinstance(item, dict):
                    raise ValueError("each variant must be an object")
                slot = f"Variant {chr(65 + idx)}"
                variants.append(
                    {
                        "id": str(item.get("id") or f"v{idx + 1}"),
                        "slot_label": slot,
                        "true_label": str(item.get("label") or item.get("true_label") or slot),
                        "summary": _clean_variant_summary(item.get("summary")),
                        "content": str(item.get("content") or ""),
                        "asset": item.get("asset"),
                        "html": item.get("html"),
                        "metrics": item.get("metrics"),
                        "sections": item.get("sections") or _extract_sections(norm_kind, str(item.get("content") or "")),
                    }
                )
        else:
            if variant_a is not None or variant_b is not None:
                for idx, (content, lbl) in enumerate(((variant_a or "", label_a), (variant_b or "", label_b))):
                    slot = f"Variant {chr(65 + idx)}"
                    variants.append(
                        {
                            "id": f"v{idx + 1}",
                            "slot_label": slot,
                            "true_label": str(lbl or slot),
                            "summary": "",
                            "content": content,
                            "sections": _extract_sections(norm_kind, content),
                        }
                    )

        # Allow plugin track generators to populate or augment variants when registered
        track_gen = REGISTRY.ab_track_generator(norm_kind)
        if track_gen is not None and not variants:
            gen_res = track_gen(self.collectors, {"title": title, "prompt": prompt})
            if isinstance(gen_res, dict) and isinstance(gen_res.get("variants"), list):
                for idx, item in enumerate(gen_res["variants"]):
                    slot = f"Variant {chr(65 + idx)}"
                    variants.append(
                        {
                            "id": str(item.get("id") or f"v{idx + 1}"),
                            "slot_label": slot,
                            "true_label": str(item.get("label") or slot),
                            "summary": _clean_variant_summary(item.get("summary")),
                            "content": str(item.get("content") or ""),
                            "sections": item.get("sections") or _extract_sections(norm_kind, str(item.get("content") or "")),
                        }
                    )

        if not variants:
            raise ValueError("at least one variant (variant_a/variant_b or variants_json) is required")

        study_dir = self._study_dir(clean_id)
        study_dir.mkdir(parents=True, exist_ok=True)
        now = _now_iso()
        study: dict[str, Any] = {
            "study_id": clean_id,
            "title": str(title or clean_id)[:240],
            "kind": norm_kind,
            "prompt": str(prompt or "")[:2000],
            "created_at": now,
            "updated_at": now,
            "status": "open",
            "blind_default": True if blind is None else bool(blind),
            "revealed": False if blind is None else (not bool(blind)),
            "variants": variants,
        }
        if extra_fields:
            study.update(extra_fields)

        _atomic_write_text(study_dir / "study.json", json.dumps(scrub(study), ensure_ascii=False, indent=2))
        emit_ab_event("ab_created", {"study_id": clean_id, "kind": norm_kind, "title": study["title"]})
        return {"created": True, "study": self._view_study(study)}

    def create_run_comparison_study(
        self,
        *,
        run_a: str | None = None,
        run_b: str | None = None,
        scenario: str | None = None,
        study_id: str | None = None,
        title: str | None = None,
        blind: bool | None = None,
    ) -> dict[str, Any]:
        """Compare two scenario runs via ``sim_triage`` and persist a ``run_compare`` study."""
        suite = self.collectors._phase2_suite()
        cmp_data = suite.compare_runs(run_a=run_a, run_b=run_b, scenario=scenario)
        id_a = str(cmp_data.get("run_a") or "baseline")
        id_b = str(cmp_data.get("run_b") or "candidate")
        ta = cmp_data.get("triage_a") or {}
        tb = cmp_data.get("triage_b") or {}

        def _render_run_md(label: str, tri: dict[str, Any]) -> str:
            stalls = tri.get("frame_stalls") or {}
            lines = [
                f"## Summary ({label})",
                f"- Run ID: `{tri.get('run_id')}`",
                f"- Failing scenarios: {len(tri.get('failing_scenarios') or [])}",
                f"- Total cluster hits: {tri.get('total_cluster_hits') or 0}",
                f"- Frame stalls: {stalls.get('count') or 0} (max {stalls.get('max_ms') or 0.0} ms)",
                "",
                "## Clusters",
            ]
            for c in (tri.get("clusters") or [])[:15]:
                lines.append(f"- `{c.get('key')}` x{c.get('count')} ({c.get('owning_seam')})")
            return "\n".join(lines)

        clean_id = (study_id or "").strip() or f"run-cmp-{id_a}-vs-{id_b}"
        clean_id = re.sub(r"[^A-Za-z0-9._-]+", "-", clean_id).strip("-")[:100] or "run-cmp"
        variants = [
            {
                "id": "v1",
                "label": f"Run {id_a}",
                "summary": f"{len(ta.get('failing_scenarios') or [])} failing, {ta.get('total_cluster_hits') or 0} cluster hits",
                "content": _render_run_md(id_a, ta),
                "metrics": {
                    "run_id": id_a,
                    "failing": len(ta.get("failing_scenarios") or []),
                    "cluster_hits": ta.get("total_cluster_hits") or 0,
                    "frame_stalls": (ta.get("frame_stalls") or {}).get("count") or 0,
                },
            },
            {
                "id": "v2",
                "label": f"Run {id_b}",
                "summary": f"{len(tb.get('failing_scenarios') or [])} failing, {tb.get('total_cluster_hits') or 0} cluster hits",
                "content": _render_run_md(id_b, tb),
                "metrics": {
                    "run_id": id_b,
                    "failing": len(tb.get("failing_scenarios") or []),
                    "cluster_hits": tb.get("total_cluster_hits") or 0,
                    "frame_stalls": (tb.get("frame_stalls") or {}).get("count") or 0,
                },
            },
        ]
        return self.create_study(
            study_id=clean_id,
            kind="run_compare",
            title=title or f"Run Compare: {id_a} vs {id_b}",
            prompt=f"Triage comparison (verdict: {cmp_data.get('verdict')})",
            variants_json=variants,
            blind=False if blind is None else blind,
            extra_fields={"run_comparison": cmp_data},
        )

    def reveal_study(self, study_id: str) -> dict[str, Any]:
        raw = self._load_raw_study(study_id)
        raw["revealed"] = True
        raw["updated_at"] = _now_iso()
        study_dir = self._study_dir(study_id)
        _atomic_write_text(study_dir / "study.json", json.dumps(scrub(raw), ensure_ascii=False, indent=2))
        return {"revealed": True, "study": self._view_study(raw, blind_override=False)}

    @staticmethod
    def _normalize_decision(decision: str) -> str:
        raw_dec = (decision or "").strip()
        m_pick = _PICK_DECISION_RE.fullmatch(raw_dec)
        if m_pick:
            return f"pick:{m_pick.group(1)}"
        norm = raw_dec.lower()
        if norm in VALID_DECISIONS or _PREFER_SLOT_RE.fullmatch(norm):
            return norm
        raise ValueError(
            f"invalid decision {decision!r}; expected one of {sorted(VALID_DECISIONS)}, prefer_<slot>, or pick:<variant_id>"
        )

    @staticmethod
    def _parse_feedback_fields(
        *,
        existing: dict[str, Any] | None,
        notes: Any = None,
        page_pick: Any = None,
        page_note: Any = None,
        sections: Any = None,
        section_notes: Any = None,
        options: Any = None,
        annotations: Any = None,
        now: str,
    ) -> dict[str, Any]:
        prev = existing if isinstance(existing, dict) else {}

        if sections is None:
            parsed_sections = dict(prev.get("sections") or {})
            parsed_sec_notes = dict(prev.get("section_notes") or {})
        else:
            obj = json.loads(sections) if isinstance(sections, str) else sections
            if not isinstance(obj, dict):
                raise ValueError("sections must be a JSON object")
            parsed_sections = {}
            parsed_sec_notes = dict(prev.get("section_notes") or {}) if section_notes is None else {}
            for k, v in obj.items():
                sec_key = str(k)[:120]
                if isinstance(v, dict):
                    pick_val = str(v.get("pick") or "").strip()[:120]
                    note_val = str(v.get("note") or "").strip()[:1000]
                    if pick_val:
                        parsed_sections[sec_key] = pick_val
                    if note_val:
                        parsed_sec_notes[sec_key] = note_val
                else:
                    pick_val = str(v).strip()[:120]
                    if pick_val:
                        parsed_sections[sec_key] = pick_val

        if section_notes is not None:
            sn_obj = json.loads(section_notes) if isinstance(section_notes, str) else section_notes
            if not isinstance(sn_obj, dict):
                raise ValueError("section_notes must be a JSON object")
            parsed_sec_notes = {str(k)[:120]: str(v)[:1000] for k, v in sn_obj.items() if str(v).strip()}

        if options is None:
            parsed_options = dict(prev.get("options") or {})
        else:
            opt_obj = json.loads(options) if isinstance(options, str) else options
            if not isinstance(opt_obj, dict):
                raise ValueError("options must be a JSON object")
            parsed_options = {str(k)[:120]: str(v)[:200] for k, v in opt_obj.items() if str(v).strip()}

        if annotations is None:
            parsed_annotations = list(prev.get("annotations") or [])
        else:
            arr = json.loads(annotations) if isinstance(annotations, str) else annotations
            if not isinstance(arr, list):
                raise ValueError("annotations must be a JSON array")
            parsed_annotations = []
            seen_ids: set[str] = set()
            for idx, item in enumerate(arr[:400]):
                if not isinstance(item, dict):
                    continue
                try:
                    x = round(max(0.0, min(100.0, float(item.get("x", 0.0)))), 2)
                    y = round(max(0.0, min(100.0, float(item.get("y", 0.0)))), 2)
                    w = round(max(0.1, min(100.0, float(item.get("w", 4.0)))), 2)
                    h = round(max(0.1, min(100.0, float(item.get("h", 4.0)))), 2)
                except (TypeError, ValueError):
                    continue
                ann_id = str(item.get("id") or f"ann-{idx + 1}")[:64]
                if ann_id in seen_ids:
                    continue
                seen_ids.add(ann_id)
                track = str(item.get("track") or item.get("variant_id") or "v1")[:80]
                raw_tag = str(item.get("tag") or item.get("severity") or "note").strip().lower()
                tag = raw_tag if raw_tag in VALID_TAGS else "note"
                raw_n = item.get("n")
                n_val = int(raw_n) if isinstance(raw_n, int) and not isinstance(raw_n, bool) and raw_n > 0 else None
                parsed_annotations.append(
                    {
                        "id": ann_id,
                        "n": n_val,
                        "track": track,
                        "variant_id": track,
                        "kind": "pin" if item.get("kind") == "pin" else "box",
                        "tag": tag,
                        "severity": tag,
                        "x": x,
                        "y": y,
                        "w": w,
                        "h": h,
                        "comment": str(item.get("comment") or "")[:4000],
                        "created_at": str(item.get("created_at") or item.get("createdAt") or now)[:40],
                    }
                )
            max_n = max((a["n"] or 0 for a in parsed_annotations), default=0)
            used_n: set[int] = set()
            for a in parsed_annotations:
                if not a["n"] or a["n"] in used_n:
                    max_n += 1
                    a["n"] = max_n
                used_n.add(int(a["n"]))
            parsed_annotations.sort(key=lambda item: int(item["n"]))

        clean_notes = str(prev.get("notes") or "")[:8000] if notes is None else str(notes or "")[:8000]
        clean_page_pick = str(prev.get("page_pick") or "")[:120] if page_pick is None else str(page_pick or "").strip()[:120]
        clean_page_note = str(prev.get("page_note") or "")[:5000] if page_note is None else str(page_note or "")[:5000]

        return {
            "page_pick": clean_page_pick,
            "page_note": clean_page_note,
            "sections": parsed_sections,
            "section_notes": parsed_sec_notes,
            "options": parsed_options,
            "annotations": parsed_annotations,
            "notes": clean_notes,
        }

    def autosave_feedback(
        self,
        *,
        study_id: str,
        notes: Any = None,
        page_pick: Any = None,
        page_note: Any = None,
        sections: Any = None,
        section_notes: Any = None,
        options: Any = None,
        annotations: Any = None,
        reviewer: str = "human",
    ) -> dict[str, Any]:
        """Atomically persist work-in-progress Review Studio feedback without closing ``status``."""
        raw = self._load_raw_study(study_id)
        prev_fb = raw.get("feedback") if isinstance(raw.get("feedback"), dict) else {}
        now = _now_iso()
        fields = self._parse_feedback_fields(
            existing=prev_fb,
            notes=notes,
            page_pick=page_pick,
            page_note=page_note,
            sections=sections,
            section_notes=section_notes,
            options=options,
            annotations=annotations,
            now=now,
        )
        is_decided = raw.get("status") == "decided"
        feedback: dict[str, Any] = {
            "study_id": raw["study_id"],
            "status": "decided" if is_decided else "open",
            "draft": not is_decided,
            "decision": prev_fb.get("decision") if is_decided else None,
            "decided_at": prev_fb.get("decided_at") if is_decided else None,
            "updated_at": now,
            "reviewer": str(reviewer or prev_fb.get("reviewer") or "human")[:120],
            **fields,
        }

        raw["updated_at"] = now
        raw["feedback"] = feedback
        study_dir = self._study_dir(study_id)
        _atomic_write_text(study_dir / "study.json", json.dumps(scrub(raw), ensure_ascii=False, indent=2))
        _atomic_write_text(study_dir / "feedback.json", json.dumps(scrub(feedback), ensure_ascii=False, indent=2))

        respect_blind = bool(raw.get("blind_default", True)) and not is_decided and not bool(raw.get("revealed", False))
        md = self._build_summary_markdown(raw, feedback, mask_provenance=respect_blind)
        _atomic_write_text(study_dir / "feedback.md", md)
        return {
            "ok": True,
            "saved": True,
            "autosaved": True,
            "updated_at": now,
            "feedback": scrub(feedback),
            "summary_markdown": md,
            "study": self._view_study(raw),
        }

    def reset_feedback(self, study_id: str) -> dict[str, Any]:
        """Clear saved feedback/annotations for ``study_id`` and reopen the study."""
        raw = self._load_raw_study(study_id)
        study_dir = self._study_dir(study_id)
        for fname in ("feedback.json", "feedback.md"):
            fp = study_dir / fname
            if fp.is_file():
                try:
                    fp.unlink()
                except OSError:
                    pass
        raw.pop("feedback", None)
        raw["status"] = "open"
        raw["updated_at"] = _now_iso()
        _atomic_write_text(study_dir / "study.json", json.dumps(scrub(raw), ensure_ascii=False, indent=2))
        return {"ok": True, "reset": True, "study": self._view_study(raw)}

    def record_feedback(
        self,
        *,
        study_id: str,
        decision: str,
        notes: Any = None,
        page_pick: Any = None,
        page_note: Any = None,
        sections: Any = None,
        section_notes: Any = None,
        options: Any = None,
        annotations: Any = None,
        reviewer: str = "human",
    ) -> dict[str, Any]:
        norm_dec = self._normalize_decision(decision)
        raw = self._load_raw_study(study_id)
        prev_fb = raw.get("feedback") if isinstance(raw.get("feedback"), dict) else {}
        now = _now_iso()
        fields = self._parse_feedback_fields(
            existing=prev_fb,
            notes=notes,
            page_pick=page_pick,
            page_note=page_note,
            sections=sections,
            section_notes=section_notes,
            options=options,
            annotations=annotations,
            now=now,
        )

        feedback: dict[str, Any] = {
            "study_id": raw["study_id"],
            "status": "decided",
            "draft": False,
            "decision": norm_dec,
            "reviewer": str(reviewer or "human")[:120],
            "decided_at": now,
            "updated_at": now,
            **fields,
        }

        raw["status"] = "decided"
        raw["revealed"] = True
        raw["updated_at"] = now
        raw["feedback"] = feedback

        study_dir = self._study_dir(study_id)
        _atomic_write_text(study_dir / "study.json", json.dumps(scrub(raw), ensure_ascii=False, indent=2))
        _atomic_write_text(study_dir / "feedback.json", json.dumps(scrub(feedback), ensure_ascii=False, indent=2))

        md = self._build_artifact_markdown(raw, feedback)
        summary_md = self._build_summary_markdown(raw, feedback, mask_provenance=False)
        _atomic_write_text(study_dir / "feedback.md", summary_md)
        _atomic_write_text(study_dir / "artifact.md", md)

        for hook in REGISTRY.ab_decision_hooks():
            try:
                hook(self.collectors, raw, feedback)
            except Exception:  # noqa: BLE001 - decision hooks must never fail atomic persistence
                pass

        emit_ab_event(
            "ab_decision",
            {"study_id": raw["study_id"], "decision": norm_dec, "reviewer": feedback["reviewer"]},
        )
        return {
            "ok": True,
            "saved": True,
            "updated_at": now,
            "feedback": scrub(feedback),
            "summary_markdown": summary_md,
            "study": self._view_study(raw, blind_override=False),
        }

    def _build_summary_markdown(
        self,
        raw: dict[str, Any],
        feedback: dict[str, Any] | None = None,
        *,
        mask_provenance: bool = False,
    ) -> str:
        fb = feedback or raw.get("feedback") or {}
        variants = raw.get("variants") or []
        var_labels: dict[str, str] = {}
        sec_titles: dict[str, str] = {}
        for idx, v in enumerate(variants):
            vid = str(v.get("id") or f"v{idx + 1}")
            slot = str(v.get("slot_label") or f"Variant {chr(65 + idx)}")
            true_lbl = str(v.get("true_label") or slot)
            lbl = slot if (mask_provenance or true_lbl == slot) else f"{slot} ({true_lbl})"
            var_labels[vid] = lbl
            var_labels[slot.lower()] = lbl
            for sec in v.get("sections") or _extract_sections(str(raw.get("kind") or "markdown"), str(v.get("content") or "")):
                if sec.get("id") and sec["id"] not in sec_titles:
                    sec_titles[str(sec["id"])] = str(sec.get("title") or sec["id"])
        var_labels.update({"drop": "Drop", "custom": "Custom Mix"})

        anns = fb.get("annotations") or []
        sections = fb.get("sections") or {}
        sec_notes = fb.get("section_notes") or {}
        options = fb.get("options") or {}
        lines = [
            f"# Review Studio Feedback — {raw.get('title') or raw.get('study_id')}",
            "",
            f"- **Study:** `{raw.get('study_id')}` (`{raw.get('kind')}`) · **Status:** `{raw.get('status') or 'open'}`",
            f"- **Updated:** `{fb.get('updated_at') or raw.get('updated_at') or _now_iso()}`",
            f"- **Highlights:** {len(anns)} · **Section picks:** {len(sections)}",
        ]
        if fb.get("decision"):
            lines.append(f"- **Decision:** `{fb['decision']}` by `{fb.get('reviewer') or 'human'}`")
        if fb.get("page_pick"):
            lines.append(f"- **Whole-page favourite:** {var_labels.get(str(fb['page_pick']), str(fb['page_pick']))}")
        lines.append("")

        if sections or sec_notes:
            lines.extend(["## Pick & Mix Sections", "", "| Section | Pick | Mix Note |", "| --- | --- | --- |"])
            all_sec_ids = list(dict.fromkeys([*sec_titles.keys(), *sections.keys(), *sec_notes.keys()]))
            for sid in all_sec_ids:
                pick_raw = str(sections.get(sid) or "")
                pick_lbl = var_labels.get(pick_raw, pick_raw) if pick_raw else "—"
                note_txt = str(sec_notes.get(sid) or "").replace("|", "\\|").replace("\n", " ").strip()
                title_txt = sec_titles.get(sid, sid).replace("|", "\\|")
                lines.append(f"| {title_txt} (`{sid}`) | {pick_lbl} | {note_txt} |")
            lines.append("")

        if options:
            lines.extend(["## Quick Options", ""])
            for k, v in options.items():
                lines.append(f"- **{k}:** `{v}`")
            lines.append("")

        if fb.get("page_note"):
            lines.extend(["## Study Comment", "", str(fb["page_note"]).strip(), ""])

        if fb.get("notes"):
            lines.extend(["## General Notes", "", str(fb["notes"]).strip(), ""])

        lines.extend([f"## Highlights & Annotations ({len(anns)})", ""])
        if not anns:
            lines.extend(["_No highlights recorded yet._", ""])
        else:
            for a in anns:
                track_key = str(a.get("track") or a.get("variant_id") or "v1")
                track_lbl = var_labels.get(track_key, track_key)
                tag_key = str(a.get("tag") or a.get("severity") or "note")
                tag_lbl = TAG_LABELS.get(tag_key, tag_key)
                n_num = a.get("n") or 1
                comment = str(a.get("comment") or "").strip().replace("\n", " ") or "_(no comment)_"
                lines.append(f"**#{n_num} · {tag_lbl} · {track_lbl}**")
                lines.append(f"- Area: `[{a.get('x', 0)}%, {a.get('y', 0)}%, {a.get('w', 0)}%, {a.get('h', 0)}%]`")
                lines.append(f"- Comment: {comment}")
                lines.append("")
        return scrub("\n".join(lines).rstrip() + "\n")

    def _build_artifact_markdown(self, raw: dict[str, Any], feedback: dict[str, Any] | None = None) -> str:
        fb = feedback or raw.get("feedback") or {}
        preflight = run_all_scorers(raw, repo_root=self.repo_root)
        lines = [
            f"# A/B Study Report: {raw.get('title') or raw.get('study_id')}",
            "",
            f"- **Study ID:** `{raw.get('study_id')}`",
            f"- **Modality:** `{raw.get('kind')}`",
            f"- **Status:** `{raw.get('status')}`",
        ]
        if fb:
            lines.append(f"- **Decision:** `{fb.get('decision')}` by `{fb.get('reviewer')}` at `{fb.get('decided_at')}`")
        if raw.get("prompt"):
            lines.extend(["", "## Prompt / Context", "", str(raw["prompt"])])

        lines.extend(["", "## Variants", ""])
        for v in raw.get("variants") or []:
            lines.append(f"### {v.get('slot_label')} — {v.get('true_label')}")
            if v.get("summary"):
                lines.append(f"Summary: {v['summary']}")
            lines.append("")
            lines.append(str(v.get("content") or ""))
            lines.append("")

        if preflight.get("badges"):
            lines.extend(["## Pre-flight Scorer Badges", "", "| Scorer | Variant | Level | Finding |", "| --- | --- | --- | --- |"])
            for b in preflight["badges"]:
                lines.append(f"| `{b.get('scorer')}` | `{b.get('variant_id')}` | **{b.get('level')}** | {b.get('label')}: {b.get('message')} |")

        sections = (fb or {}).get("sections") or {}
        if sections:
            lines.extend(["", "## Pick & Mix Selections", ""])
            for sec_id, choice in sections.items():
                lines.append(f"- `{sec_id}` -> `{choice}`")

        anns = (fb or {}).get("annotations") or []
        if anns:
            lines.extend(["", "## Visual Annotations", "", "| Variant | Coords (%) | Severity | Comment |", "| --- | --- | --- | --- |"])
            for a in anns:
                coords = f"x={a['x']:.1f}%, y={a['y']:.1f}%, w={a['w']:.1f}%, h={a['h']:.1f}%"
                lines.append(f"| `{a['variant_id']}` | {coords} | `{a['severity']}` | {a['comment']} |")

        if (fb or {}).get("notes"):
            lines.extend(["", "## Reviewer Notes", "", str(fb["notes"])])
        return scrub("\n".join(lines) + "\n")

    def export_artifact(self, study_id: str) -> dict[str, Any]:
        raw = self._load_raw_study(study_id)
        md = self._build_artifact_markdown(raw)
        study_dir = self._study_dir(study_id)
        out_path = study_dir / "artifact.md"
        _atomic_write_text(out_path, md)
        rel = str(out_path.relative_to(self.repo_root).as_posix()) if within(out_path, self.repo_root) else str(out_path)
        return {"study_id": raw["study_id"], "artifact_path": str(out_path), "rel_path": rel, "markdown": md}

    def export_html(self, study_id: str) -> dict[str, Any]:
        """Generate a portable offline single-file HTML snapshot with zero external dependencies."""
        view = self._view_study(self._load_raw_study(study_id))
        title_esc = html.escape(str(view.get("title") or study_id))
        blocks: list[str] = []
        for var in view.get("variants") or []:
            lbl = html.escape(str(var.get("display_label") or var.get("slot_label") or "Variant"))
            body = html.escape(str(var.get("content") or ""))
            blocks.append(f'<article class="card"><h2>{lbl}</h2><pre>{body}</pre></article>')

        badges_html = "".join(
            f'<li><strong>[{html.escape(str(b.get("level", "")).upper())}]</strong> '
            f'{html.escape(str(b.get("scorer", "")))}: {html.escape(str(b.get("label", "")))} — '
            f'{html.escape(str(b.get("message", "")))}</li>'
            for b in ((view.get("preflight") or {}).get("badges") or [])
        )
        diff_lines = html.escape("\n".join(view.get("line_diff") or []))
        fb = view.get("feedback") or {}
        decision_html = (
            f'<p class="dec">Decision: <strong>{html.escape(str(fb.get("decision")))}</strong> — {html.escape(str(fb.get("notes") or ""))}</p>'
            if fb
            else "<p class='dec'>Status: open (undecided)</p>"
        )

        doc = (
            "<!doctype html><html lang='en'><head><meta charset='utf-8'>"
            f"<title>{title_esc}</title>"
            "<style>body{font-family:system-ui,sans-serif;background:#0f1419;color:#e6edf3;margin:24px}"
            ".grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:16px}"
            ".card{background:#161d24;border:1px solid #2b3643;border-radius:8px;padding:14px}"
            "pre{white-space:pre-wrap;word-break:break-word;background:#0b1015;padding:10px;border-radius:6px}"
            ".dec{padding:10px;background:#1a2430;border-radius:6px;border-left:4px solid #3fb950}</style>"
            f"</head><body><h1>{title_esc}</h1>"
            f"<p>Study ID: <code>{html.escape(str(view.get('study_id')))}</code> · Modality: <code>{html.escape(str(view.get('kind')))}</code></p>"
            f"{decision_html}"
            f"<section class='grid'>{''.join(blocks)}</section>"
            f"<section><h2>Pre-flight Scorers</h2><ul>{badges_html}</ul></section>"
            f"<section><h2>Line Diff</h2><pre>{diff_lines}</pre></section>"
            "</body></html>"
        )
        study_dir = self._study_dir(study_id)
        out_path = study_dir / f"{view['study_id']}.html"
        _atomic_write_text(out_path, scrub(doc))
        rel = str(out_path.relative_to(self.repo_root).as_posix()) if within(out_path, self.repo_root) else str(out_path)
        return {"study_id": view["study_id"], "html_path": str(out_path), "rel_path": rel, "html": scrub(doc)}


__all__ = [
    "AbStudio",
    "VALID_DECISIONS",
    "VALID_KINDS",
    "emit_ab_event",
    "latest_ab_event_seq",
    "read_ab_events_since",
]
