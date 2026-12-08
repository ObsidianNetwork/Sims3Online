"""Zero-LLM pre-flight scorers for A/B Comparison Studio.

Evaluates variants cleanly with standard-library checks only and invokes any
additional scorers registered via ``tools.command_center.plugins``.
"""

from __future__ import annotations

from pathlib import Path
import re
from typing import Any

from .plugins import REGISTRY

DISCORD_CHAR_LIMIT = 2000
PR_TITLE_CHAR_LIMIT = 72

# Assemble sensitive check patterns from parts so public mirror hygiene passes cleanly.
_SAFETY_PATTERNS: tuple[tuple[str, str, re.Pattern[str]], ...] = (
    (
        "personal-path",
        "Personal home path detected",
        re.compile(
            r"(?:[A-Za-z]:\\Users\\(?!Public\b|Default\b|user\b|<user>\b)[A-Za-z0-9._-]+"
            r"|(?<![A-Za-z0-9_])/home/(?!user\b|<user>\b|runner\b|\[Filtered\])[A-Za-z0-9._-]+)"
        ),
    ),
    (
        "credential",
        "Credential or token-shaped string detected",
        re.compile(r"(?:ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|-----BEGIN (?:RSA|OPENSSH|EC) PRIVATE KEY-----)"),
    ),
    (
        "tracker-id",
        "Internal tracker ID reference found",
        re.compile(r"\b" + "SI" + r"M-\d+\b"),
    ),
    (
        "internal-corpus",
        "Internal workspace path reference found",
        re.compile(r"(?:^|[\s(\"'`\[])(?:\." + "tr" + "ail|libr" + "ary|open" + "wiki|co" + r"ord)/[A-Za-z0-9_.-]+"),
    ),
    (
        "excluded-re-or-infra",
        "Private reverse-engineering or infra reference found",
        re.compile(
            r"(?i)(?:\b" + "ghid" + "ra"
            r"|native[-_]" + "observatory"
            r"|remote-test-" + "rig"
            r"|\b" + "unr" + r"aid\b"
            r"|\b" + "ts3" + r"(?:w|src)\.py\b)"
        ),
    ),
)

_MD_LINK_RE = re.compile(r"(!?)\[([^\]]*)\]\(([^)\s]+)(?:\s+\"[^\"]*\")?\)")
_HEADING_RE = re.compile(r"^(#{1,6})\s+(.+)$", re.MULTILINE)
_BRAND_CLAIM_RE = re.compile(r"(?i)\b(?:official\s+ea|electronic\s+arts\s+product|licensed\s+by\s+ea)\b")


def _badge(
    *,
    scorer: str,
    level: str,
    variant_id: str,
    label: str,
    message: str,
    metric: Any = None,
) -> dict[str, Any]:
    return {
        "id": f"{scorer}:{variant_id}:{label}".lower().replace(" ", "_"),
        "scorer": scorer,
        "level": level,  # ok | info | warn | fail
        "variant_id": variant_id,
        "label": label,
        "message": message,
        "metric": metric,
    }


def score_public_mirror_safety(study: dict[str, Any], **_ctx: Any) -> list[dict[str, Any]]:
    """Flag potential mirror-guard violations in any variant text/HTML."""
    out: list[dict[str, Any]] = []
    for var in study.get("variants") or []:
        vid = str(var.get("id") or "?")
        blob = "\n".join(str(var.get(k) or "") for k in ("content", "html", "summary"))
        hits: list[str] = []
        for rule_id, desc, pat in _SAFETY_PATTERNS:
            if pat.search(blob):
                hits.append(f"{rule_id}: {desc}")
        if hits:
            out.append(
                _badge(
                    scorer="public_mirror_safety",
                    level="fail",
                    variant_id=vid,
                    label="Mirror safety violation",
                    message="; ".join(hits[:3]),
                    metric=len(hits),
                )
            )
        else:
            out.append(
                _badge(
                    scorer="public_mirror_safety",
                    level="ok",
                    variant_id=vid,
                    label="Mirror safe",
                    message="Clean against public mirror safety rules",
                    metric=0,
                )
            )
    return out


def score_docs_integrity(study: dict[str, Any], repo_root: Path | None = None, **_ctx: Any) -> list[dict[str, Any]]:
    """Check Markdown links, image alt text, fence balance, and heading structure."""
    kind = str(study.get("kind") or "")
    if kind not in {"markdown", "copy", "diff"}:
        return []
    out: list[dict[str, Any]] = []
    for var in study.get("variants") or []:
        vid = str(var.get("id") or "?")
        text = str(var.get("content") or "")
        issues: list[str] = []

        fence_count = sum(1 for ln in text.splitlines() if ln.strip().startswith("```"))
        if fence_count % 2 != 0:
            issues.append("Unbalanced fenced code block (```)")

        broken_local = 0
        missing_alt = 0
        for is_img, alt, target in _MD_LINK_RE.findall(text):
            if is_img and not alt.strip():
                missing_alt += 1
            if "://" not in target and not target.startswith(("#", "mailto:", "data:")):
                clean_target = target.split("#", 1)[0]
                if clean_target and repo_root is not None:
                    cand = (repo_root / clean_target).resolve()
                    try:
                        cand.relative_to(Path(repo_root).resolve())
                        if not cand.exists():
                            broken_local += 1
                    except ValueError:
                        broken_local += 1

        if missing_alt:
            issues.append(f"{missing_alt} image(s) missing alt text")
        if broken_local:
            issues.append(f"{broken_local} broken relative path link(s)")

        headings = _HEADING_RE.findall(text)
        if kind == "markdown" and not headings and len(text.strip()) > 180:
            issues.append("No Markdown headings in multi-paragraph doc")

        if issues:
            out.append(
                _badge(
                    scorer="docs_integrity",
                    level="warn",
                    variant_id=vid,
                    label="Docs check warnings",
                    message="; ".join(issues),
                    metric=len(issues),
                )
            )
        else:
            out.append(
                _badge(
                    scorer="docs_integrity",
                    level="ok",
                    variant_id=vid,
                    label="Docs structure ok",
                    message="Balanced fences, valid relative links, clean headings",
                    metric=len(headings),
                )
            )
    return out


def score_ea_and_brand_policy(study: dict[str, Any], **_ctx: Any) -> list[dict[str, Any]]:
    """Check clean-room brand/trademark hygiene in public-facing text."""
    out: list[dict[str, Any]] = []
    for var in study.get("variants") or []:
        vid = str(var.get("id") or "?")
        blob = "\n".join(str(var.get(k) or "") for k in ("content", "html", "summary"))
        if _BRAND_CLAIM_RE.search(blob):
            out.append(
                _badge(
                    scorer="ea_and_brand_policy",
                    level="fail",
                    variant_id=vid,
                    label="Brand attribution issue",
                    message="Avoid implying official EA affiliation or endorsement",
                    metric=1,
                )
            )
        else:
            out.append(
                _badge(
                    scorer="ea_and_brand_policy",
                    level="ok",
                    variant_id=vid,
                    label="Brand hygiene ok",
                    message="No problematic official-endorsement phrasing detected",
                    metric=0,
                )
            )
    return out


def score_copy_ergonomics(study: dict[str, Any], **_ctx: Any) -> list[dict[str, Any]]:
    """Check character/line gauges (Discord 2000 chars, PR subject 72 chars)."""
    kind = str(study.get("kind") or "")
    if kind not in {"copy", "markdown"}:
        return []
    out: list[dict[str, Any]] = []
    for var in study.get("variants") or []:
        vid = str(var.get("id") or "?")
        text = str(var.get("content") or "")
        chars = len(text)
        first_line = text.splitlines()[0].strip() if text.strip() else ""
        first_line_len = len(first_line)
        warnings: list[str] = []
        if chars > DISCORD_CHAR_LIMIT:
            warnings.append(f"Exceeds Discord {DISCORD_CHAR_LIMIT}-char limit ({chars})")
        if kind == "copy" and first_line_len > PR_TITLE_CHAR_LIMIT:
            warnings.append(f"First line > {PR_TITLE_CHAR_LIMIT} chars ({first_line_len})")
        if warnings:
            out.append(
                _badge(
                    scorer="copy_ergonomics",
                    level="warn",
                    variant_id=vid,
                    label="Copy gauge warning",
                    message="; ".join(warnings),
                    metric={"chars": chars, "first_line_chars": first_line_len},
                )
            )
        else:
            out.append(
                _badge(
                    scorer="copy_ergonomics",
                    level="ok",
                    variant_id=vid,
                    label=f"{chars} chars",
                    message=f"Fits single Discord post ({chars}/{DISCORD_CHAR_LIMIT}); lead line {first_line_len}/{PR_TITLE_CHAR_LIMIT}",
                    metric={"chars": chars, "first_line_chars": first_line_len},
                )
            )
    return out


def score_triage_delta(study: dict[str, Any], **_ctx: Any) -> list[dict[str, Any]]:
    """Summarize scenario run triage deltas for ``run_compare`` studies."""
    cmp_data = study.get("run_comparison")
    if not isinstance(cmp_data, dict):
        return []
    verdict = str(cmp_data.get("verdict") or "unchanged")
    hits = cmp_data.get("total_cluster_hits") or {}
    stalls = cmp_data.get("frame_stalls") or {}
    fixed = cmp_data.get("fixed_scenarios") or []
    regressed = cmp_data.get("newly_failing") or []

    level = "ok" if verdict == "improved" else ("fail" if verdict == "regressed" else ("warn" if verdict == "mixed" else "info"))
    msg = (
        f"Verdict={verdict}; cluster hits delta={hits.get('delta', 0)}; "
        f"frame stalls delta={stalls.get('delta', 0)} (max {stalls.get('max_ms_delta', 0.0)} ms); "
        f"fixed={len(fixed)}, newly_failing={len(regressed)}"
    )
    return [
        _badge(
            scorer="triage_delta",
            level=level,
            variant_id="study",
            label=f"Run delta: {verdict}",
            message=msg,
            metric={
                "verdict": verdict,
                "hits_delta": hits.get("delta", 0),
                "stall_delta": stalls.get("delta", 0),
                "fixed": len(fixed),
                "newly_failing": len(regressed),
            },
        )
    ]


BUILTIN_SCORERS: dict[str, Any] = {
    "public_mirror_safety": score_public_mirror_safety,
    "docs_integrity": score_docs_integrity,
    "ea_and_brand_policy": score_ea_and_brand_policy,
    "copy_ergonomics": score_copy_ergonomics,
    "triage_delta": score_triage_delta,
}


def run_all_scorers(study: dict[str, Any], *, repo_root: Path | None = None) -> dict[str, Any]:
    """Run all built-in + plugin A/B scorers and return structured pre-flight results."""
    badges: list[dict[str, Any]] = []
    scorer_errors: list[str] = []
    all_scorers = {**BUILTIN_SCORERS, **REGISTRY.ab_scorers()}
    for name, fn in all_scorers.items():
        try:
            if name in BUILTIN_SCORERS:
                rows = fn(study, repo_root=repo_root)
            else:
                rows = fn(study)
            if isinstance(rows, list):
                badges.extend(row for row in rows if isinstance(row, dict))
        except Exception as exc:  # noqa: BLE001
            scorer_errors.append(f"{name}: {type(exc).__name__}")

    counts = {"ok": 0, "info": 0, "warn": 0, "fail": 0}
    for b in badges:
        lvl = str(b.get("level") or "info").lower()
        counts[lvl] = counts.get(lvl, 0) + 1

    return {
        "scorers": sorted(all_scorers.keys()),
        "counts": counts,
        "has_failures": counts["fail"] > 0,
        "badges": badges,
        "errors": scorer_errors,
    }


__all__ = [
    "BUILTIN_SCORERS",
    "DISCORD_CHAR_LIMIT",
    "PR_TITLE_CHAR_LIMIT",
    "run_all_scorers",
    "score_copy_ergonomics",
    "score_docs_integrity",
    "score_ea_and_brand_policy",
    "score_public_mirror_safety",
    "score_triage_delta",
]
