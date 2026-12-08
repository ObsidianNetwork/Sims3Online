# SimsOnline Command Center

Observability dashboard, A/B Comparison Studio, and telemetry suite across the
SimsOnline stack, shared-memory bridge, `SimsOnlineServerHostMod`, scenarios,
Rust headless crates, sibling `Sims3Online` mirror, and repository diagnostics.

Four interfaces share the same collectors and contract:

- **Web UI**: `http://127.0.0.1:7380/` (includes Tab 9: A/B Comparison Studio + plugin `extra_tabs`)
- **JSON API**: `GET /api/agent/manifest`, `GET /api/agent/snapshot`, `GET /api/sims/*`, `GET /api/events` (SSE), `GET /api/ab/assets/<id>/<file>`, `POST /api/ab/feedback`, `POST /api/ab/notify`
- **CLI**: `tools/command_center/simscc.py`
- **MCP**: `tools/command_center/simscc.py mcp` (stdio) and `POST /mcp` (Streamable HTTP)

Zero external dependencies: Python 3.12+ / 3.13 standard library only.

Optional extension plugins (`tools.command_center.plugins.load_private_plugins()`)
are discovered and loaded automatically at runtime when installed alongside the
core package. Standalone public mirror checkouts run cleanly with zero external
extensions.

## Usage

```
python -I tools/command_center/simscc.py snapshot
python -I tools/command_center/simscc.py scenarios --status known-failing --json
python -I tools/command_center/simscc.py ab --action list --json
python -I tools/command_center/simscc.py manifest --json
python -I tools/command_center/simscc.py serve
python -I tools/command_center/simscc.py mcp
```

`serve --host` accepts `127.0.0.1` only.

## Environment Overrides

- `SIMCC_REPO_ROOT` pins the source checkout and runtime panels to an explicit checkout.
  By default the runtime panels follow the shared stack claim to its registered Git worktree.
- `SIMCC_MIRROR_ROOT`: override the sibling `Sims3Online` public mirror checkout (defaults to `<repo_root>/../Sims3Online`).
- `SIMCC_PROBE=off|0|false|no`: disable live TCP port probes, `tasklist` process inspection, and `gh` CLI queries.

## Core Tools

| MCP tool | Route | CLI | Description |
| --- | --- | --- | --- |
| `simcc_snapshot` | `GET /api/agent/snapshot` | `snapshot` | Needs-attention alerts + summary of all panels |
| `sim_stack` | `GET /api/sims/stack` | `stack` | Loopback ports (`34019/34029/34030/34031`), processes, `.omo/run` states, claim, crashes |
| `sim_bridge` | `GET /api/sims/bridge` | `bridge` | Shared-memory layout, public protocol constants, SimLink native/Rust bridge |
| `sim_scenarios` | `GET /api/sims/scenarios` | `scenarios` | Scenarios catalog (`--status`, `--name`, `--limit`) |
| `sim_runs` | `GET /api/sims/runs` | `runs` | Recent scenario runs and triage metrics (`--run-id`, `--limit`) |
| `sim_presentation_interest` | `GET /api/sims/presentation-interest` | `presentation-interest` | Saved recorder-interest census evidence for a public player (`--campaign`, `--sample join\|later`, `--player`, `--limit`, `--include-reports`) |
| `sim_headless` | `GET /api/sims/headless` | `headless` | `rust/*` crates, `simlink_headless_server` docs/tests, live status |
| `sim_mod` | `GET /api/sims/mod` | `mod` | `SimsOnlineServerHostMod` counts, `refs/sims3/*.dll` presence, `--run-safety` |
| `sim_repo` | `GET /api/sims/repo` | `repo` | Git HEAD/main/worktrees/tags, disk budget, mirror health |
| `sim_sessions` | `GET /api/sims/sessions` | `sessions` | Stack claims, queue, controller sessions (`--include-stale`) |
| `sim_tools` | `GET /api/sims/tools` | `tools` | Searchable `scripts/` & `tools/` catalog (`--query`, `--category`, `--limit`, `--action request`) |
| `sim_docs` | `GET /api/sims/docs` | `docs` | Repo `docs/` and `Sims3Online` mirror docs; `gaps` from `scripts/doc_gaps.py` |
| `sim_diagnostics` | `GET /api/sims/diagnostics` | `diagnostics` | Allowlisted read-only checks (`--checks`) |
| `sim_github` | `GET /api/sims/github` | `github` | Open GitHub pull requests and recent workflow runs (`--limit`) |
| `sim_triage` | `GET /api/sims/triage` | `triage` | `events.txt` writer/stall clustering, failing-only wave planner, build-stamp & disk preflight |
| `sim_ab` | `GET /api/sims/ab` | `ab` | A/B Comparison Studio: blind-compare `markdown`, `copy`, `diff`, `visual`, and `run_compare` studies, run zero-LLM scorers, decide & export |

## Safety Rules

1. **Loopback only:** Server binds `127.0.0.1` and rejects DNS-rebinding `Host` headers (`403 host_refused`).
2. **CSRF-guarded A/B Studio writes:** `/api/sims/*` and `/api/agent/*` are strictly read-only GET routes; `POST /api/ab/feedback` and `POST /api/ab/notify` require matching same-origin `Origin`/`Sec-Fetch-Site: same-origin` headers and enforce a `2 MiB` body cap with atomic writes to `.omo/run/ab_studio/`.
3. **FileGate & Path Containment:** Resolves symlinks/junctions, confines reads to allowed roots (plus `within()` containment for `/api/ab/assets/`), and refuses `.env*`, `*.key`, `*.pem`, `secrets*`, `auth.json`, `credentials/*`, `signing/*`, and `refs/sims3/*.dll` binary reads.
4. **Read-only git & GitHub:** Only `rev-parse`, `rev-list`, `status`, `for-each-ref`, `log`, `worktree list`, and `tag --list` with `--no-optional-locks`, plus `gh pr list` / `gh run list` (disabled when `SIMCC_PROBE=off`).
5. **Allowlisted diagnostics:** Core public checks (`mono_safety`, `docs_check`, `doc_gaps`, `lint`, `proprietary_guard`), extendable via `plugins.register_diagnostic`.
6. **Windows-safe probing:** Uses `tasklist /FO CSV /NH` (never `os.kill(pid, 0)`); disabled when `SIMCC_PROBE=off`.
7. **Scrubbed & tagged:** Every payload is scrubbed of tokens, keys, SIDs, and home paths, and carries `untrusted_agent_text: true`.

## Tests

```
python -m unittest discover -s tools/command_center/tests
```
