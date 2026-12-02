# `sims3online_launcher`

Fast-compiling, zero-dependency pure-Rust (`std`-only) player and host launcher for **Sims3Online**. It provides a dark-glass desktop dashboard UI (`msedge --app=...` / `chrome --app=...`) and a concise player CLI for detecting The Sims 3 1.67, compiling the local clean-room gameplay fork on the player's own PC, querying live server Sims, hosting or joining multiplayer sessions, and syncing verified updates from GitHub Releases.

> Follow the [security notes](../../docs/security.md) and [reference assembly policy](../../refs/sims3/README.md) before running local game-backed workflows.

## Architecture and Fast-Build Design

- **Independent `[workspace]`**: `rust/sims3online_launcher/Cargo.toml` declares its own `[workspace]`, so building or testing the launcher never triggers rebuilds of `simlink_bridge` or other Rust crates.
- **Zero external crates**: `[dependencies]` is completely empty — pure Rust `std` only (`edition = "2021"`).
- **Memory-safe**: `#![forbid(unsafe_code)]`, `[lints.rust] unsafe_code = "forbid"`, and `[lints.clippy] all = "deny"`.
- **Fast dev profile**: `[profile.dev]` uses `opt-level = 0`, `debug = "line-tables-only"`, and `incremental = true`.
- **Loopback-only HTTP server**: the UI server strictly validates bind targets to loopback (`127.0.0.1` / `::1`) and serves an embedded Obsidian dark-mode 4-tab dashboard (`src/ui/index.html`) with zero external CDN requests.
- **Zero Python/`stackctl.py` dependency**: spawns `SimsOnline.DedicatedServer.exe` and `SimsOnline.Client.exe` directly and speaks the Sims3Online `line` wire protocol natively in Rust.
- **Fail-closed GitHub Releases updater**: queries `https://api.github.com/repos/ObsidianNetwork/Sims3Online/releases?per_page=100`, enforces HTTPS + allowlisted GitHub hosts, and verifies SHA-256 against `SHA256SUMS.txt` or `<asset>.sha256` before unpacking.

## Measured Build Times

Measured on Windows with `Measure-Command` (Rust 1.99.1, fresh external `--target-dir`):

| Measurement | Command | Measured Wall Time | Cargo Reported | Target |
| --- | --- | --- | --- | --- |
| Cold build | `cargo build --manifest-path rust/sims3online_launcher/Cargo.toml --target-dir <scratch>` | **4.896s** | 4.84s | < 5.0s |
| Warm incremental rebuild (1-line edit) | `cargo build --manifest-path rust/sims3online_launcher/Cargo.toml --target-dir <scratch>` | **1.212s** | 1.16s | < 1.5s |

## Building and Running

Build or run directly with Cargo:

```powershell
cargo build --manifest-path rust/sims3online_launcher/Cargo.toml
cargo run --manifest-path rust/sims3online_launcher/Cargo.toml -- --help
```

If `sccache` is installed on your machine, set `RUSTC_WRAPPER` before invoking Cargo to share compilation artifacts across target directories:

```powershell
$env:RUSTC_WRAPPER = "sccache"
cargo build --manifest-path rust/sims3online_launcher/Cargo.toml
```

## CLI Subcommands

```text
sims3online_launcher [ui] [--port 34080] [--no-open] [--data-dir <dir>]
sims3online_launcher status [--json] [--data-dir <dir>]
sims3online_launcher compile [--game-dir <dir>] [--profile-dir <dir>] [--dry-run] [--data-dir <dir>]
sims3online_launcher uninstall [--dry-run] [--data-dir <dir>]
sims3online_launcher sims --server <ip:port> [--player <n>] [--json] [--data-dir <dir>]
sims3online_launcher join --server <ip:port> --sim <name|id> [--player <n>] [--display <name>] [--dry-run] [--data-dir <dir>]
sims3online_launcher host [--save <name.sims3>] [--bind <ip:port>] [--dry-run] [--data-dir <dir>]
sims3online_launcher update check|apply [--channel stable|beta] [--version <tag>] [--releases-url <url>] [--json] [--data-dir <dir>]
sims3online_launcher stop [--data-dir <dir>]
```

## Verification

```sh
cargo clippy --manifest-path rust/sims3online_launcher/Cargo.toml --all-targets -- -D warnings
cargo test --manifest-path rust/sims3online_launcher/Cargo.toml
```
