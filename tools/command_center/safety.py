"""Safety boundaries for SimsOnline Command Center.

Every outward step is constrained here:

1. ``check_bind_host`` / ``check_request_host``: loopback-only binding (127.0.0.1)
   and DNS-rebinding rejection on HTTP Host headers.
2. ``FileGate``: confines file reads to explicit roots after resolving symlinks
   and Windows junctions, and refuses secrets, key material, credentials,
   signing material, and binary game assemblies under ``refs/sims3/``.
3. ``run_git``: read-only git subcommands with ``--no-optional-locks`` and
   strict flag filtering.
4. ``run_gh_read``: allowlisted read-only ``gh pr list`` / ``gh run list``
   with bounded timeout, scrubbed output, and ``SIMCC_PROBE`` support.
5. ``run_diagnostic``: read-only allowlisted repository diagnostic commands.
6. ``probe_tcp`` / ``list_processes_windows_safe``: loopback-only TCP probes
   and safe ``tasklist /FO CSV /NH`` inspection (never ``os.kill(pid, 0)``),
   gated by ``SIMCC_PROBE``.
7. ``scrub`` / ``scrub_text``: redacts tokens, private keys, secret-named
   dict keys, Windows SIDs, and user home path prefixes.
"""

from __future__ import annotations

import csv
import hashlib
import io
import os
import re
import shutil
import socket
import subprocess
import sys
import time
from collections.abc import Iterable, Sequence
from pathlib import Path
from typing import Any

# ---------------------------------------------------------------- binding ----

BIND_HOST = "127.0.0.1"
DEFAULT_PORT = 7380


def check_bind_host(host: str) -> str:
    """Return ``host`` if it is exactly ``127.0.0.1``. Raise ``ValueError`` otherwise."""
    if host != BIND_HOST:
        raise ValueError(
            f"refused: the command center binds to {BIND_HOST} only, not {host!r}"
        )
    return host


def check_request_host(host_header: str | None, port: int) -> bool:
    """Accept only ``127.0.0.1:<port>``, ``localhost:<port>``, or bare loopback when port is default."""
    if not host_header or not isinstance(host_header, str):
        return False
    normalized = host_header.strip().lower()
    if not normalized:
        return False
    port_num = int(port)
    allowed = {f"127.0.0.1:{port_num}", f"localhost:{port_num}"}
    if port_num == DEFAULT_PORT:
        allowed.update({"127.0.0.1", "localhost"})
    return normalized in allowed


# ----------------------------------------------------------------- probes ----

_OFF_VALUES = frozenset({"off", "0", "false", "no"})


def probes_enabled() -> bool:
    """Return False when ``SIMCC_PROBE`` disables TCP/process probing."""
    return os.environ.get("SIMCC_PROBE", "on").strip().lower() not in _OFF_VALUES


def reader_process_matches(pid: int, created: int) -> bool:
    """Check a gc-watch reader's PID and exact Windows creation FILETIME on one handle."""
    if sys.platform != "win32" or not probes_enabled():
        return False
    if type(pid) is not int or not 0 < pid <= 0xFFFFFFFF or type(created) is not int or created <= 0:
        return False

    import _winapi
    import ctypes

    try:
        # PROCESS_QUERY_LIMITED_INFORMATION for GetProcessTimes; SYNCHRONIZE for the zero-time wait.
        handle = _winapi.OpenProcess(0x1000 | _winapi.SYNCHRONIZE, False, pid)
    except OSError:
        return False
    try:
        get_times = ctypes.WinDLL("kernel32").GetProcessTimes
        ticks = ctypes.c_uint64
        get_times.argtypes = [ctypes.c_void_p, *([ctypes.POINTER(ticks)] * 4)]
        creation, exit_time, kernel_time, user_time = ticks(), ticks(), ticks(), ticks()
        return bool(get_times(handle, ctypes.byref(creation), ctypes.byref(exit_time),
                              ctypes.byref(kernel_time), ctypes.byref(user_time))
                    and creation.value == created
                    and _winapi.WaitForSingleObject(handle, 0) == _winapi.WAIT_TIMEOUT)
    except OSError:
        return False
    finally:
        _winapi.CloseHandle(handle)


def probe_tcp(host: str, port: int, timeout_s: float = 0.25) -> dict[str, Any]:
    """Attempt a read-only loopback TCP connect probe with short timeout."""
    port_num = int(port)
    if host not in {"127.0.0.1", "localhost"}:
        raise ValueError(f"refused: TCP probes only target loopback, not {host!r}")
    if not probes_enabled():
        return {
            "host": host,
            "port": port_num,
            "open": False,
            "reachable": False,
            "probed": False,
            "latency_ms": None,
            "reason": "probe_disabled",
        }
    started = time.monotonic()
    sock: socket.socket | None = None
    try:
        sock = socket.create_connection((host, port_num), timeout=float(timeout_s))
        latency_ms = round((time.monotonic() - started) * 1000.0, 2)
        return {
            "host": host,
            "port": port_num,
            "open": True,
            "reachable": True,
            "probed": True,
            "latency_ms": latency_ms,
        }
    except OSError as exc:
        return {
            "host": host,
            "port": port_num,
            "open": False,
            "reachable": False,
            "probed": True,
            "latency_ms": None,
            "error": type(exc).__name__,
        }
    finally:
        if sock is not None:
            try:
                sock.close()
            except OSError:
                pass


def list_processes_windows_safe() -> list[dict[str, Any]]:
    """List running processes via ``tasklist /FO CSV /NH`` on Windows (never ``os.kill``)."""
    if not probes_enabled() or sys.platform != "win32":
        return []
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        done = subprocess.run(
            ["tasklist", "/FO", "CSV", "/NH"],
            capture_output=True,
            timeout=5.0,
            shell=False,
            creationflags=flags,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired):
        return []
    if done.returncode != 0:
        return []
    text = done.stdout.decode("utf-8", "replace")
    rows: list[dict[str, Any]] = []
    for row in csv.reader(io.StringIO(text)):
        if len(row) < 5:
            continue
        image, pid_raw, session_name, session_num_raw, mem_raw = row[:5]
        try:
            pid = int(pid_raw.strip())
        except ValueError:
            continue
        try:
            session_num = int(session_num_raw.strip())
        except ValueError:
            session_num = None
        rows.append(
            {
                "name": image.strip(),
                "pid": pid,
                "session": session_name.strip(),
                "session_id": session_num,
                "memory": mem_raw.strip(),
            }
        )
    return rows


# ------------------------------------------------------------------ files ----

FORBIDDEN_FILE_NAMES = frozenset({"auth.json", "opencode.json"})
FORBIDDEN_SUFFIXES = (
    ".key",
    ".pem",
    ".pfx",
    ".p12",
    ".db",
    ".db-wal",
    ".db-shm",
    ".sqlite",
    ".sqlite3",
)
FORBIDDEN_BINARY_EXTENSIONS = (".dll", ".exe", ".package", ".nhd", ".world", ".sims3", ".pdb", ".dmp", ".mdmp")


def _path_has_forbidden_rule(p: Path) -> bool:
    name = p.name.lower()
    if name == ".env" or name.startswith(".env.") or name.startswith(".env"):
        if name != ".env.example":
            return True
        # Brief requires refusing .env* broadly; refuse .env.example as well for strict safety.
        return True
    if name in FORBIDDEN_FILE_NAMES or name.startswith("secrets"):
        return True
    if name.endswith(FORBIDDEN_SUFFIXES):
        return True

    norm_parts = [part.lower() for part in p.parts]
    for idx, part in enumerate(norm_parts[:-1]):
        if part in {"credentials", "signing"} and name != "readme.md":
            return True
        if part == "refs" and idx + 1 < len(norm_parts) - 1 and norm_parts[idx + 1] == "sims3":
            if name.endswith(FORBIDDEN_BINARY_EXTENSIONS):
                return True
    return False


def is_forbidden_path(path: str | os.PathLike[str]) -> bool:
    """True for secrets, key material, credentials, signing files, and ``refs/sims3/*.dll``."""
    p = Path(path)
    if _path_has_forbidden_rule(p):
        return True
    try:
        resolved = p.resolve()
    except (OSError, RuntimeError):
        return True
    return _path_has_forbidden_rule(resolved)


class FileGate:
    """Confines reads to allowed roots after resolving symlinks and Windows junctions."""

    def __init__(self, roots: Iterable[str | os.PathLike[str]]):
        self._roots: list[Path] = []
        for root in roots:
            self.add_root(root)

    def add_root(self, root: str | os.PathLike[str]) -> None:
        resolved = Path(root).resolve()
        if resolved not in self._roots:
            self._roots.append(resolved)

    def _inside_roots(self, resolved: Path) -> bool:
        return any(resolved == root or root in resolved.parents for root in self._roots)

    def check(self, path: str | os.PathLike[str]) -> Path:
        """Resolve ``path`` and verify it is non-forbidden and inside allowed roots."""
        candidate = Path(path)
        if is_forbidden_path(candidate):
            raise PermissionError(f"refused: {candidate.name} is a protected path")
        try:
            resolved = candidate.resolve()
        except (OSError, RuntimeError) as exc:
            raise PermissionError(f"refused: cannot resolve {candidate}: {exc}") from None
        if not self._inside_roots(resolved):
            raise PermissionError(f"refused: {resolved} is outside allowed roots")
        return resolved

    def read_text(self, path: str | os.PathLike[str], limit: int = 400_000) -> str:
        resolved = self.check(path)
        with open(resolved, "r", encoding="utf-8", errors="replace") as handle:
            return handle.read(limit)

    def sha256(self, path: str | os.PathLike[str]) -> str:
        resolved = self.check(path)
        digest = hashlib.sha256()
        with open(resolved, "rb") as handle:
            for block in iter(lambda: handle.read(1 << 20), b""):
                digest.update(block)
        return digest.hexdigest()

    def list_dir(self, path: str | os.PathLike[str]) -> list[Path]:
        """Sorted entries of a directory, excluding links/junctions resolving outside roots."""
        resolved = self.check(path)
        if not resolved.is_dir():
            return []
        kept: list[Path] = []
        for entry in resolved.iterdir():
            try:
                target = entry.resolve()
            except (OSError, RuntimeError):
                continue
            if self._inside_roots(target):
                kept.append(entry)
        return sorted(kept, key=lambda item: item.name.lower())


def read_disk_usage(path: str | os.PathLike[str]) -> tuple[int, int, int] | None:
    """Return ``(total, used, free)`` bytes for the filesystem holding ``path``, or None."""
    try:
        usage = shutil.disk_usage(path)
    except OSError:
        return None
    return int(usage.total), int(usage.used), int(usage.free)


# -------------------------------------------------------------------- git ----

GIT_READ_COMMANDS = frozenset({"rev-parse", "rev-list", "status", "for-each-ref", "log", "worktree", "tag"})
_GIT_REFUSED_ARG = re.compile(
    r"^(--output|-o$|--exec|--upload-pack|--receive-pack|-c$|--config|--git-dir|--work-tree"
    r"|--ext-diff|--textconv|--delete$|-d$|-D$|--force$|-f$|-m$|-M$|-a$|--annotate$"
    r"|-s$|--sign$|-u$|--local-user$|--set-upstream|--edit-description|--unset|--replace-all"
    r"|--add|--remove|--prune)",
    re.IGNORECASE,
)
_GIT_TAG_ALLOWED_FLAGS = frozenset(
    {
        "-l",
        "--list",
        "-n",
        "--sort",
        "--merged",
        "--no-merged",
        "--contains",
        "--no-contains",
        "--points-at",
        "--format",
        "--column",
        "--no-column",
        "-i",
        "--ignore-case",
        "-v",
        "--verify",
    }
)
HEX_COMMIT = re.compile(r"^[0-9a-f]{7,40}$")


class GitRefused(ValueError):
    """The git command is not on the read-only allowlist."""


def check_git_args(args: Sequence[str]) -> list[str]:
    """Raise ``GitRefused`` unless ``args`` is an allowed read-only git invocation."""
    arg_list = list(args)
    if not arg_list or arg_list[0] not in GIT_READ_COMMANDS:
        raise GitRefused(f"git {arg_list[0] if arg_list else '(nothing)'} is not on the read list")
    subcmd = arg_list[0]
    if subcmd == "worktree" and arg_list[1:2] != ["list"]:
        raise GitRefused("only 'git worktree list' is allowed")
    for arg in arg_list[1:]:
        if _GIT_REFUSED_ARG.match(arg):
            raise GitRefused(f"git argument {arg!r} is refused")
    if subcmd == "tag":
        # Require explicit read-only listing (--list/-l) or zero positional tag-creation args.
        has_list_flag = any(arg in {"-l", "--list"} for arg in arg_list[1:])
        for arg in arg_list[1:]:
            if arg.startswith("-"):
                flag = arg.split("=", 1)[0]
                if flag not in _GIT_TAG_ALLOWED_FLAGS:
                    raise GitRefused(f"git tag flag {arg!r} is refused")
            elif not has_list_flag:
                raise GitRefused(f"git tag positional argument {arg!r} requires --list")
    return arg_list


def run_git(repo: Path, args: Sequence[str], timeout_s: float = 5.0) -> tuple[int, str, str]:
    """Run one read-only git command with ``--no-optional-locks``. Returns ``(rc, stdout, stderr)``."""
    arg_list = check_git_args(args)
    env = dict(os.environ)
    env["GIT_OPTIONAL_LOCKS"] = "0"
    env["GIT_TERMINAL_PROMPT"] = "0"
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if sys.platform == "win32" else 0
    try:
        done = subprocess.run(
            ["git", "--no-optional-locks", "-C", str(repo), *arg_list],
            capture_output=True,
            timeout=float(timeout_s),
            env=env,
            shell=False,
            creationflags=flags,
            check=False,
        )
    except (OSError, subprocess.TimeoutExpired) as exc:
        return 1, "", scrub_text(str(exc))
    stdout = scrub_text(done.stdout.decode("utf-8", "replace"))
    stderr = scrub_text(done.stderr.decode("utf-8", "replace"))
    return done.returncode, stdout, stderr


# ----------------------------------------------------------------- github ----

GH_READ_SUBCOMMANDS: tuple[tuple[str, str], ...] = (("pr", "list"), ("run", "list"))
_GH_ALLOWED_FLAGS = frozenset({"--state", "-s", "--limit", "-L", "--json", "--branch", "-b", "--workflow", "--status"})


class GhRefused(ValueError):
    """The gh command is not on the read-only allowlist."""


def check_gh_args(args: Sequence[str]) -> list[str]:
    """Raise ``GhRefused`` unless ``args`` is ``gh pr list`` or ``gh run list`` with safe flags."""
    arg_list = list(args)
    if len(arg_list) < 2 or (arg_list[0], arg_list[1]) not in GH_READ_SUBCOMMANDS:
        raise GhRefused("only 'gh pr list' and 'gh run list' are allowed")
    expect_value = False
    for arg in arg_list[2:]:
        if expect_value:
            if not arg or arg.startswith("-"):
                raise GhRefused(f"missing value before gh flag {arg!r}")
            expect_value = False
            continue
        if not arg.startswith("-"):
            raise GhRefused(f"unexpected gh positional argument {arg!r}")
        if "=" in arg:
            flag, val = arg.split("=", 1)
            if flag not in _GH_ALLOWED_FLAGS or not val:
                raise GhRefused(f"gh flag {arg!r} is refused")
        else:
            if arg not in _GH_ALLOWED_FLAGS:
                raise GhRefused(f"gh flag {arg!r} is refused")
            expect_value = True
    if expect_value:
        raise GhRefused(f"gh flag {arg_list[-1]!r} requires a value")
    return arg_list


def run_gh_read(repo: Path, args: Sequence[str], timeout_s: float = 8.0) -> dict[str, Any]:
    """Run one allowlisted read-only ``gh`` command with bounded timeout and scrubbed output."""
    arg_list = check_gh_args(args)
    if not probes_enabled():
        return {
            "ok": False,
            "skipped": True,
            "returncode": None,
            "stdout": "",
            "stderr": "",
            "error": "probe_disabled",
            "duration_ms": 0.0,
        }

    bounded_timeout = max(1.0, min(float(timeout_s), 15.0))
    env = dict(os.environ)
    env["GH_PROMPT_DISABLED"] = "1"
    env["NO_COLOR"] = "1"
    env["GIT_TERMINAL_PROMPT"] = "0"
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if sys.platform == "win32" else 0
    started = time.monotonic()
    try:
        done = subprocess.run(
            ["gh", *arg_list],
            cwd=Path(repo),
            stdin=subprocess.DEVNULL,
            capture_output=True,
            timeout=bounded_timeout,
            env=env,
            shell=False,
            creationflags=flags,
            check=False,
        )
    except subprocess.TimeoutExpired:
        return {
            "ok": False,
            "skipped": False,
            "returncode": None,
            "stdout": "",
            "stderr": "",
            "error": "timeout",
            "duration_ms": round((time.monotonic() - started) * 1000.0, 2),
        }
    except OSError as exc:
        return {
            "ok": False,
            "skipped": False,
            "returncode": None,
            "stdout": "",
            "stderr": "",
            "error": scrub_text(type(exc).__name__),
            "duration_ms": round((time.monotonic() - started) * 1000.0, 2),
        }
    duration_ms = round((time.monotonic() - started) * 1000.0, 2)
    stdout = scrub_text(done.stdout.decode("utf-8", "replace"))
    stderr = scrub_text(done.stderr.decode("utf-8", "replace"))
    return {
        "ok": done.returncode == 0,
        "skipped": False,
        "returncode": done.returncode,
        "stdout": stdout[:200_000],
        "stderr": stderr[:4000],
        "error": None if done.returncode == 0 else (stderr.splitlines()[0][:160] if stderr else f"exit_{done.returncode}"),
        "duration_ms": duration_ms,
    }


# ------------------------------------------------------------ diagnostics ----

ALLOWED_DIAGNOSTICS: dict[str, tuple[str, ...]] = {
    "mono_safety": (sys.executable, "scripts/check_mod_mono_safety.py", "--sources"),
    "docs_check": (sys.executable, "scripts/check_docs.py", "--json"),
    "lint": (sys.executable, "scripts/dev.py", "lint"),
    "proprietary_guard": (sys.executable, "scripts/proprietary_input_guard.py", "--base", "origin/main"),
    "doc_gaps": (
        sys.executable,
        "scripts/doc_gaps.py",
        "--base",
        "origin/main",
        "--json",
        "--summary",
        "--limit",
        "8",
    ),
}


def register_diagnostic(name: str, argv: tuple[str, ...]) -> None:
    """Register an allowlisted read-only diagnostic check from an extension plugin."""
    clean = name.strip()
    if not clean or not argv:
        raise ValueError("diagnostic name and argv must be non-empty")
    ALLOWED_DIAGNOSTICS[clean] = tuple(argv)


def within(child: Path, parent: Path) -> bool:
    """Return True iff resolved ``child`` lies inside resolved ``parent`` (Windows-safe)."""
    try:
        resolved_child = Path(child).resolve()
        resolved_parent = Path(parent).resolve()
        resolved_child.relative_to(resolved_parent)
        return True
    except (OSError, ValueError):
        return False


class DiagnosticRefused(ValueError):
    """The diagnostic name is not on the read-only allowlist."""


def run_diagnostic(repo: Path, name: str, timeout_s: float = 30.0) -> dict[str, Any]:
    """Run one allowlisted read-only diagnostic script and return scrubbed output."""
    if name not in ALLOWED_DIAGNOSTICS:
        raise DiagnosticRefused(f"diagnostic {name!r} is not on the allowlist")
    cmd = ALLOWED_DIAGNOSTICS[name]
    repo_path = Path(repo)
    script_rel = cmd[1]
    if not (repo_path / script_rel).is_file():
        return {
            "name": name,
            "ok": False,
            "skipped": True,
            "returncode": None,
            "error": "script_not_found",
            "script": script_rel,
            "duration_ms": 0.0,
        }
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if sys.platform == "win32" else 0
    started = time.monotonic()
    try:
        done = subprocess.run(
            list(cmd),
            cwd=repo_path,
            capture_output=True,
            timeout=float(timeout_s),
            shell=False,
            creationflags=flags,
            check=False,
        )
    except subprocess.TimeoutExpired:
        return {
            "name": name,
            "ok": False,
            "skipped": False,
            "returncode": None,
            "error": "timeout",
            "duration_ms": round((time.monotonic() - started) * 1000.0, 2),
        }
    except OSError as exc:
        return {
            "name": name,
            "ok": False,
            "skipped": False,
            "returncode": None,
            "error": scrub_text(type(exc).__name__),
            "duration_ms": round((time.monotonic() - started) * 1000.0, 2),
        }
    duration_ms = round((time.monotonic() - started) * 1000.0, 2)
    stdout = scrub_text(done.stdout.decode("utf-8", "replace"))
    stderr = scrub_text(done.stderr.decode("utf-8", "replace"))
    return {
        "name": name,
        "ok": done.returncode == 0,
        "skipped": False,
        "returncode": done.returncode,
        "duration_ms": duration_ms,
        "stdout": stdout[:8000],
        "stderr": stderr[:4000],
    }


# ------------------------------------------------------------------ scrub ----

REDACTED = "[redacted]"

_SENSITIVE_KEY_RE = re.compile(
    r"(?i)(secret|passw(or)?d|api[_-]?key|apikey|authorization|credential|private[_-]?key"
    r"|(^|[_-])token$|access[_-]?token|refresh[_-]?token|bot[_-]?token|cookie|nonce)"
)
_SID_KEY_RE = re.compile(r"(?i)(^|_)sid$")

_PEM_BEGIN = "-----BEGIN "
_PEM_END = "-----END "
_VALUE_PATTERNS: tuple[tuple[re.Pattern[str], str], ...] = (
    (re.compile(_PEM_BEGIN + r"[A-Z0-9 ]*PRIVATE KEY-----[\s\S]*?(?:" + _PEM_END + r"[A-Z0-9 ]*PRIVATE KEY-----|$)"), REDACTED),
    (re.compile(r"\bbot\d{5,}:[A-Za-z0-9_-]{20,}"), REDACTED),
    (re.compile(r"\b\d{8,11}:[A-Za-z0-9_-]{30,}"), REDACTED),
    (re.compile(r"(?i)\bBearer\s+[A-Za-z0-9._~+/=-]{8,}"), "Bearer " + REDACTED),
    (re.compile(r"\bntn_[A-Za-z0-9_-]{10,}"), REDACTED),
    (re.compile(r"\bsk-[A-Za-z0-9_-]{16,}"), REDACTED),
    (re.compile(r"\bgh[pousr]_[A-Za-z0-9]{12,}"), REDACTED),
    (re.compile(r"\bgithub_pat_[A-Za-z0-9_]{12,}"), REDACTED),
    (re.compile(r"\bhf_[A-Za-z0-9]{16,}"), REDACTED),
    (re.compile(r"\bAKIA[0-9A-Z]{16}\b"), REDACTED),
    (re.compile(r"\bAIza[0-9A-Za-z_-]{30,}"), REDACTED),
    (re.compile(r"\bxox[abprs]-[A-Za-z0-9-]{10,}"), REDACTED),
    (re.compile(r"\blin_api_[A-Za-z0-9]{16,}"), REDACTED),
    (re.compile(r"\bS-1-5-21(-\d+){3,}"), "[sid]"),
    (
        re.compile(r"(?i)\b(api[_-]?key|token|secret|password|passwd|authorization)\b(\s*[=:]\s*)[\"']?[^\s\"',;]{6,}"),
        r"\1\2" + REDACTED,
    ),
)


def _home_patterns() -> tuple[re.Pattern[str], ...]:
    candidates: list[str] = []
    for raw in (str(Path.home()), Path.home().as_posix()):
        if len(raw) > 3 and raw not in candidates:
            candidates.append(raw)
    try:
        resolved = Path.home().resolve()
        for raw in (str(resolved), resolved.as_posix()):
            if len(raw) > 3 and raw not in candidates:
                candidates.append(raw)
    except OSError:
        pass
    flags = re.IGNORECASE if os.name == "nt" else 0
    patterns: list[re.Pattern[str]] = []
    for item in candidates:
        parts = [re.escape(part) for part in re.split(r"[/\\]+", item.rstrip("/\\")) if part]
        if parts:
            patterns.append(re.compile(r"[/\\]+".join(parts), flags))
    return tuple(patterns)


_HOME_PATTERNS = _home_patterns()


def scrub_text(text: str) -> str:
    """Replace token-shaped substrings, private keys, Windows SIDs, and home prefixes."""
    for pattern in _HOME_PATTERNS:
        text = pattern.sub("~", text)
    for pattern, replacement in _VALUE_PATTERNS:
        text = pattern.sub(replacement, text)
    return text


def scrub(value: Any) -> Any:
    """Return a copy of ``value`` with secrets redacted and SID fields dropped."""
    if isinstance(value, dict):
        out: dict[str, Any] = {}
        for key, item in value.items():
            name = str(key)
            if _SID_KEY_RE.search(name):
                continue
            if _SENSITIVE_KEY_RE.search(name):
                out[name] = item if item is None or isinstance(item, bool) else REDACTED
                continue
            out[name] = scrub(item)
        return out
    if isinstance(value, (list, tuple)):
        return [scrub(item) for item in value]
    if isinstance(value, str):
        return scrub_text(value)
    return value
