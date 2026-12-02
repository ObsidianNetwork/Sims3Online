#![forbid(unsafe_code)]

use std::fs;
use std::io::{BufRead, BufReader};
use std::net::UdpSocket;
use std::path::{Path, PathBuf};
use std::process::{Child, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, SystemTime, UNIX_EPOCH};

use crate::config::LauncherConfig;
use crate::game_detect::detect_environment;
use crate::json::{JsonObj, JsonValue};
use crate::logs::{LogStore, LogStream};
use crate::wire;

pub const CLIENT_ENV_SET: [(&str, &str); 2] = [
    ("SIMSONLINE_SIMLINK_CLIENT_RING", "1"),
    ("SIMSONLINE_WORLD_FROM_SERVER", "1"),
];

pub const CLIENT_ENV_CLEAR: [&str; 4] = [
    "SIMSONLINE_AUTHORITY_GATE",
    "SIMSONLINE_MIRROR_INTERACTIONS",
    "SIMSONLINE_SIMLINK_SHADOW",
    "SIMSONLINE_SIMLINK_SERVER_RING",
];

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SessionKind {
    Host,
    Client,
}

impl SessionKind {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Host => "host",
            Self::Client => "client",
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct HostRequest {
    pub save: String,
    pub bind: String,
    pub dry_run: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct JoinRequest {
    pub server: String,
    pub sim: String,
    pub player: u8,
    pub display: String,
    pub dry_run: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct PlannedProcess {
    pub kind: SessionKind,
    pub program: String,
    pub args: Vec<String>,
    pub working_dir: String,
    pub env_set: Vec<(String, String)>,
    pub env_clear: Vec<String>,
    pub share_address: Option<String>,
    pub resolved_sim: Option<wire::SimInfo>,
    pub state_file: String,
    pub dry_run: bool,
}

impl PlannedProcess {
    pub fn to_json(&self) -> JsonValue {
        let env_set_items: Vec<JsonValue> = self
            .env_set
            .iter()
            .map(|(k, v)| JsonObj::new().insert("key", k.as_str()).insert("value", v.as_str()).build())
            .collect();
        let mut obj = JsonObj::new()
            .insert("kind", self.kind.as_str())
            .insert("program", self.program.as_str())
            .insert("args", JsonValue::from_str_slice(&self.args))
            .insert("working_dir", self.working_dir.as_str())
            .insert("env_set", JsonValue::Array(env_set_items))
            .insert("env_clear", JsonValue::from_str_slice(&self.env_clear))
            .insert_opt_str("share_address", self.share_address.as_deref())
            .insert("state_file", self.state_file.as_str())
            .insert("dry_run", self.dry_run);
        obj = match &self.resolved_sim {
            Some(sim) => obj.insert("resolved_sim", sim.to_json()),
            None => obj.insert("resolved_sim", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ActiveSessionInfo {
    pub active: bool,
    pub kind: Option<SessionKind>,
    pub pid: Option<u32>,
    pub stage: String,
    pub endpoint: Option<String>,
    pub share_address: Option<String>,
    pub sim_name: Option<String>,
    pub started_ms: Option<u64>,
    pub last_exit_code: Option<i32>,
    pub error: Option<String>,
}

impl Default for ActiveSessionInfo {
    fn default() -> Self {
        Self {
            active: false,
            kind: None,
            pid: None,
            stage: "Idle".to_string(),
            endpoint: None,
            share_address: None,
            sim_name: None,
            started_ms: None,
            last_exit_code: None,
            error: None,
        }
    }
}

impl ActiveSessionInfo {
    pub fn to_json(&self) -> JsonValue {
        let mut obj = JsonObj::new()
            .insert("active", self.active)
            .insert_opt_str("kind", self.kind.map(SessionKind::as_str))
            .insert("stage", self.stage.as_str())
            .insert_opt_str("endpoint", self.endpoint.as_deref())
            .insert_opt_str("share_address", self.share_address.as_deref())
            .insert_opt_str("sim_name", self.sim_name.as_deref())
            .insert_opt_str("error", self.error.as_deref());
        obj = match self.pid {
            Some(pid) => obj.insert("pid", u64::from(pid)),
            None => obj.insert("pid", JsonValue::Null),
        };
        obj = match self.started_ms {
            Some(ms) => obj.insert("started_ms", ms),
            None => obj.insert("started_ms", JsonValue::Null),
        };
        obj = match self.last_exit_code {
            Some(code) => obj.insert("last_exit_code", code),
            None => obj.insert("last_exit_code", JsonValue::Null),
        };
        obj.build()
    }
}

#[derive(Debug)]
struct TrackedChild {
    pid: u32,
    child: Child,
}

#[derive(Debug, Default)]
struct SessionInner {
    info: ActiveSessionInfo,
    tracked: Option<TrackedChild>,
}

/// Manages at most one tracked Host or Join child process at a time.
#[derive(Debug, Clone, Default)]
pub struct SessionManager {
    inner: Arc<Mutex<SessionInner>>,
}

impl SessionManager {
    pub fn snapshot(&self, data_dir: &Path) -> ActiveSessionInfo {
        let Ok(mut guard) = self.inner.lock() else {
            return ActiveSessionInfo::default();
        };
        if let Some(tracked) = guard.tracked.as_mut() {
            if let Ok(Some(status)) = tracked.child.try_wait() {
                let code = status.code().unwrap_or(1);
                guard.info.active = false;
                guard.info.pid = None;
                guard.info.last_exit_code = Some(code);
                guard.info.stage = if code == 0 {
                    "Stopped".to_string()
                } else {
                    format!("Exited ({code})")
                };
                guard.tracked = None;
                clear_pid_file(data_dir);
            }
        }
        guard.info.clone()
    }

    pub fn plan_host(
        &self,
        cfg: &LauncherConfig,
        data_dir: &Path,
        repo_root: Option<&Path>,
        req: &HostRequest,
    ) -> Result<PlannedProcess, String> {
        let env_info = detect_environment(cfg, data_dir, repo_root);
        let exe = env_info.runtime.dedicated_server_exe.ok_or_else(|| {
            "SimsOnline.DedicatedServer.exe was not found. Check Updates or Runtime Directory in Settings."
                .to_string()
        })?;
        let ts3 = env_info.game.ts3w_path.ok_or_else(|| {
            "The Sims 3 executable (TS3W.exe) was not found. Configure your Game Folder first."
                .to_string()
        })?;
        let save = if req.save.trim().is_empty() {
            env_info
                .profile
                .saves
                .first()
                .cloned()
                .unwrap_or_else(|| "Sunset Valley.sims3".to_string())
        } else {
            req.save.trim().to_string()
        };
        let bind = if req.bind.trim().is_empty() {
            cfg.host_bind.clone()
        } else {
            req.bind.trim().to_string()
        };

        let logs_dir = data_dir.join("logs");
        let state_file = logs_dir.join("server.state.json").display().to_string();
        let share_address = Some(compute_share_address(&bind));
        let work_dir = Path::new(&exe)
            .parent()
            .unwrap_or(data_dir)
            .display()
            .to_string();

        Ok(PlannedProcess {
            kind: SessionKind::Host,
            program: exe,
            args: vec![
                "--ts3".to_string(),
                ts3,
                "--save".to_string(),
                save,
                "--listen".to_string(),
                bind,
                "--state-file".to_string(),
                state_file.clone(),
            ],
            working_dir: work_dir,
            env_set: Vec::new(),
            env_clear: Vec::new(),
            share_address,
            resolved_sim: None,
            state_file,
            dry_run: req.dry_run,
        })
    }

    pub fn plan_join(
        &self,
        cfg: &LauncherConfig,
        data_dir: &Path,
        repo_root: Option<&Path>,
        req: &JoinRequest,
    ) -> Result<PlannedProcess, String> {
        let server = req.server.trim();
        if server.is_empty() || !server.contains(':') {
            return Err("Server address must be <ip>:<port> (e.g. 100.101.102.103:34019).".to_string());
        }
        let sim_query = req.sim.trim();
        if sim_query.is_empty() {
            return Err("Choose a Sim name or enter a Sim ID before joining.".to_string());
        }

        let env_info = detect_environment(cfg, data_dir, repo_root);
        let exe = env_info.runtime.client_exe.ok_or_else(|| {
            "SimsOnline.Client.exe was not found. Check Updates or Runtime Directory in Settings."
                .to_string()
        })?;
        let ts3 = env_info.game.ts3w_path.ok_or_else(|| {
            "The Sims 3 executable (TS3W.exe) was not found. Configure your Game Folder first."
                .to_string()
        })?;
        let profile_dir = env_info.profile.profile_dir.ok_or_else(|| {
            "No 'Documents\\Electronic Arts\\The Sims 3' profile folder found.".to_string()
        })?;
        let saves_dir = PathBuf::from(&profile_dir).join("Saves");

        let resolved_sim = if req.dry_run && sim_query.bytes().all(|b| b.is_ascii_digit()) {
            wire::SimInfo {
                id: sim_query.to_string(),
                name: sim_query.to_string(),
                owner: None,
            }
        } else if req.dry_run {
            wire::SimInfo {
                id: format!("<resolved-from-{sim_query}>"),
                name: sim_query.to_string(),
                owner: None,
            }
        } else if sim_query.bytes().all(|b| b.is_ascii_digit()) {
            wire::SimInfo {
                id: sim_query.to_string(),
                name: sim_query.to_string(),
                owner: None,
            }
        } else {
            let sims = wire::query_server_sims(server, req.player, Duration::from_secs(15))?;
            wire::resolve_sim_selection(&sims, sim_query, req.player)?
        };

        let display = if req.display.trim().is_empty() {
            if cfg.player_name.trim().is_empty() {
                format!("player-{}", req.player)
            } else {
                cfg.player_name.trim().to_string()
            }
        } else {
            req.display.trim().to_string()
        };

        let logs_dir = data_dir.join("logs");
        let state_file = logs_dir.join("client.state.json").display().to_string();
        let work_dir = Path::new(&exe)
            .parent()
            .unwrap_or(data_dir)
            .display()
            .to_string();

        let args = vec![
            "--endpoint".to_string(),
            server.to_string(),
            "--wire".to_string(),
            "line".to_string(),
            "--player".to_string(),
            req.player.to_string(),
            "--display".to_string(),
            display,
            "--role".to_string(),
            "client".to_string(),
            "--enable-mirror".to_string(),
            "--claim-sim".to_string(),
            resolved_sim.id.clone(),
            "--client-save".to_string(),
            "Sunset Valley.sims3".to_string(),
            "--client-world-from-server".to_string(),
            "--client-ts3".to_string(),
            ts3,
            "--client-saves-dir".to_string(),
            saves_dir.display().to_string(),
            "--state-file".to_string(),
            state_file.clone(),
            "--connect-timeout".to_string(),
            "60".to_string(),
        ];

        let env_set = CLIENT_ENV_SET
            .iter()
            .map(|(k, v)| ((*k).to_string(), (*v).to_string()))
            .collect();
        let env_clear = CLIENT_ENV_CLEAR.iter().map(|s| (*s).to_string()).collect();

        Ok(PlannedProcess {
            kind: SessionKind::Client,
            program: exe,
            args,
            working_dir: work_dir,
            env_set,
            env_clear,
            share_address: None,
            resolved_sim: Some(resolved_sim),
            state_file,
            dry_run: req.dry_run,
        })
    }

    pub fn start_planned(
        &self,
        plan: &PlannedProcess,
        data_dir: &Path,
        logs: &LogStore,
        job_id: u64,
        wait_for_exit: bool,
    ) -> Result<ActiveSessionInfo, String> {
        if plan.dry_run {
            logs.push(
                job_id,
                LogStream::Meta,
                format!("[dry-run] {} {}", plan.program, plan.args.join(" ")),
            );
            for (k, v) in &plan.env_set {
                logs.push(job_id, LogStream::Meta, format!("[dry-run] set {k}={v}"));
            }
            for k in &plan.env_clear {
                logs.push(job_id, LogStream::Meta, format!("[dry-run] unset {k}"));
            }
            if let Some(share) = &plan.share_address {
                logs.push(
                    job_id,
                    LogStream::Meta,
                    format!("[dry-run] share address: {share}"),
                );
            }
            return Ok(ActiveSessionInfo {
                active: false,
                kind: Some(plan.kind),
                pid: None,
                stage: "Dry run complete".to_string(),
                endpoint: extract_arg(&plan.args, "--endpoint")
                    .or_else(|| extract_arg(&plan.args, "--listen")),
                share_address: plan.share_address.clone(),
                sim_name: plan.resolved_sim.as_ref().map(|s| s.name.clone()),
                started_ms: None,
                last_exit_code: Some(0),
                error: None,
            });
        }

        {
            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "session lock poisoned".to_string())?;
            let active_kind = guard.info.kind;
            if let Some(tracked) = guard.tracked.as_mut() {
                let tracked_pid = tracked.pid;
                if tracked.child.try_wait().ok().flatten().is_none() {
                    return Err(format!(
                        "a {} session (PID {tracked_pid}) is already running. Stop it first.",
                        active_kind.map(SessionKind::as_str).unwrap_or("session")
                    ));
                }
                guard.tracked = None;
            }
        }

        fs::create_dir_all(data_dir.join("logs"))
            .map_err(|e| format!("failed creating logs dir: {e}"))?;
        if plan.kind == SessionKind::Client {
            if let Some(saves_dir) = extract_arg(&plan.args, "--client-saves-dir") {
                fs::create_dir_all(&saves_dir)
                    .map_err(|e| format!("failed creating Saves dir '{saves_dir}': {e}"))?;
            }
        }

        let mut cmd = Command::new(&plan.program);
        cmd.args(&plan.args)
            .current_dir(&plan.working_dir)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        for (k, v) in &plan.env_set {
            cmd.env(k, v);
        }
        for k in &plan.env_clear {
            cmd.env_remove(k);
        }

        let mut child = cmd
            .spawn()
            .map_err(|e| format!("failed starting '{}': {e}", plan.program))?;
        let pid = child.id();
        let stdout = child.stdout.take();
        let stderr = child.stderr.take();

        write_pid_file(data_dir, pid, plan.kind);

        let initial_stage = match plan.kind {
            SessionKind::Host => "Starting dedicated server".to_string(),
            SessionKind::Client => "Starting The Sims 3".to_string(),
        };
        let info = ActiveSessionInfo {
            active: true,
            kind: Some(plan.kind),
            pid: Some(pid),
            stage: initial_stage.clone(),
            endpoint: extract_arg(&plan.args, "--endpoint")
                .or_else(|| extract_arg(&plan.args, "--listen")),
            share_address: plan.share_address.clone(),
            sim_name: plan.resolved_sim.as_ref().map(|s| s.name.clone()),
            started_ms: Some(now_ms()),
            last_exit_code: None,
            error: None,
        };

        {
            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "session lock poisoned".to_string())?;
            guard.info = info.clone();
            guard.tracked = Some(TrackedChild { pid, child });
        }
        logs.set_stage(&initial_stage);
        logs.push(
            job_id,
            LogStream::Meta,
            format!("Started {} (PID {pid})", plan.kind.as_str()),
        );

        let mgr_out = self.clone();
        let logs_out = logs.clone();
        let kind = plan.kind;
        let out_handle = thread::spawn(move || {
            if let Some(out) = stdout {
                let reader = BufReader::new(out);
                for line in reader.lines().map_while(Result::ok) {
                    if let Some(stage) = parse_friendly_session_stage(kind, &line) {
                        mgr_out.update_stage(stage);
                        logs_out.set_stage(stage);
                    }
                    if wait_for_exit {
                        println!("{line}");
                    }
                    logs_out.push(job_id, LogStream::Stdout, line);
                }
            }
        });

        let logs_err = logs.clone();
        let err_handle = thread::spawn(move || {
            if let Some(err) = stderr {
                let reader = BufReader::new(err);
                for line in reader.lines().map_while(Result::ok) {
                    if wait_for_exit {
                        eprintln!("{line}");
                    }
                    logs_err.push(job_id, LogStream::Stderr, line);
                }
            }
        });

        if wait_for_exit {
            let _ = out_handle.join();
            let _ = err_handle.join();
            let code = self.wait_for_tracked(data_dir)?;
            if code != 0 {
                return Err(format!("session exited with code {code}"));
            }
        } else {
            let mgr_watch = self.clone();
            let data_dir_buf = data_dir.to_path_buf();
            let logs_watch = logs.clone();
            thread::spawn(move || {
                let _ = out_handle.join();
                let _ = err_handle.join();
                if let Ok(code) = mgr_watch.wait_for_tracked(&data_dir_buf) {
                    logs_watch.push(
                        job_id,
                        LogStream::Meta,
                        format!("Session ended (exit code {code})"),
                    );
                }
            });
        }

        Ok(info)
    }

    fn update_stage(&self, stage: &str) {
        if let Ok(mut guard) = self.inner.lock() {
            guard.info.stage = stage.to_string();
        }
    }

    fn wait_for_tracked(&self, data_dir: &Path) -> Result<i32, String> {
        loop {
            {
                let mut guard = self
                    .inner
                    .lock()
                    .map_err(|_| "session lock poisoned".to_string())?;
                let Some(tracked) = guard.tracked.as_mut() else {
                    return Ok(guard.info.last_exit_code.unwrap_or(0));
                };
                if let Some(status) = tracked
                    .child
                    .try_wait()
                    .map_err(|e| format!("failed checking child status: {e}"))?
                {
                    let code = status.code().unwrap_or(1);
                    guard.info.active = false;
                    guard.info.pid = None;
                    guard.info.last_exit_code = Some(code);
                    guard.info.stage = if code == 0 {
                        "Stopped".to_string()
                    } else {
                        format!("Exited ({code})")
                    };
                    guard.tracked = None;
                    clear_pid_file(data_dir);
                    return Ok(code);
                }
            }
            thread::sleep(Duration::from_millis(150));
        }
    }

    /// Stops ONLY the tracked child PID started by this launcher (never touches unrelated processes).
    pub fn stop(&self, data_dir: &Path) -> Result<Option<u32>, String> {
        let mut stopped_pid: Option<u32> = None;
        {
            let mut guard = self
                .inner
                .lock()
                .map_err(|_| "session lock poisoned".to_string())?;
            if let Some(mut tracked) = guard.tracked.take() {
                let pid = tracked.pid;
                terminate_pid_or_child(&mut tracked.child, pid)?;
                guard.info.active = false;
                guard.info.pid = None;
                guard.info.stage = "Stopped".to_string();
                stopped_pid = Some(pid);
            }
        }

        if stopped_pid.is_none() {
            if let Some(pid) = read_pid_file(data_dir) {
                terminate_pid(pid)?;
                stopped_pid = Some(pid);
            }
        }
        clear_pid_file(data_dir);
        Ok(stopped_pid)
    }
}

pub fn parse_friendly_session_stage(kind: SessionKind, line: &str) -> Option<&'static str> {
    match kind {
        SessionKind::Client => {
            if line.contains("client_ts3_starting") {
                Some("Starting The Sims 3")
            } else if line.contains("world_requested") {
                Some("Downloading host world")
            } else if line.contains("world_received") {
                Some("Loading world")
            } else if line.contains("client_ts3_session_ready")
                || line.contains("\"session_joined\"")
            {
                Some("Joining session")
            } else if line.contains("\"sim_claimed\"") {
                Some("Playing")
            } else {
                None
            }
        }
        SessionKind::Host => {
            if line.contains("session-starting") || line.contains("load save") {
                Some("Loading host world")
            } else if line.contains("session-started") || line.contains("Listening") {
                Some("Hosting — friends can join")
            } else {
                None
            }
        }
    }
}

/// Computes a friendly `<ip>:<port>` share address for a host bind string like `0.0.0.0:34019`.
pub fn compute_share_address(bind: &str) -> String {
    let port = bind.rsplit(':').next().unwrap_or("34019");
    let host_part = bind
        .rsplit_once(':')
        .map(|(h, _)| h.trim())
        .unwrap_or("0.0.0.0");

    if host_part != "0.0.0.0" && host_part != "::" && host_part != "[::]" {
        return bind.to_string();
    }

    if let Some(ts_ip) = detect_tailscale_ipv4() {
        return format!("{ts_ip}:{port}");
    }
    if let Some(lan_ip) = detect_primary_lan_ipv4() {
        return format!("{lan_ip}:{port}");
    }
    format!("127.0.0.1:{port}")
}

fn detect_tailscale_ipv4() -> Option<String> {
    let out = Command::new("tailscale").args(["ip", "-4"]).output().ok()?;
    if !out.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&out.stdout);
    text.lines()
        .map(str::trim)
        .find(|line| !line.is_empty() && line.contains('.'))
        .map(ToString::to_string)
}

fn detect_primary_lan_ipv4() -> Option<String> {
    let sock = UdpSocket::bind("0.0.0.0:0").ok()?;
    sock.connect("8.8.8.8:80").ok()?;
    let ip = sock.local_addr().ok()?.ip();
    if ip.is_loopback() || ip.is_unspecified() {
        None
    } else {
        Some(ip.to_string())
    }
}

fn extract_arg(args: &[String], flag: &str) -> Option<String> {
    args.windows(2)
        .find(|w| w[0] == flag)
        .map(|w| w[1].clone())
}

fn pid_file_path(data_dir: &Path) -> PathBuf {
    data_dir.join("session.pid")
}

fn write_pid_file(data_dir: &Path, pid: u32, kind: SessionKind) {
    let _ = fs::create_dir_all(data_dir);
    let _ = fs::write(pid_file_path(data_dir), format!("{pid}\n{}\n", kind.as_str()));
}

fn read_pid_file(data_dir: &Path) -> Option<u32> {
    let raw = fs::read_to_string(pid_file_path(data_dir)).ok()?;
    raw.lines().next()?.trim().parse::<u32>().ok()
}

fn clear_pid_file(data_dir: &Path) {
    let _ = fs::remove_file(pid_file_path(data_dir));
}

fn terminate_pid_or_child(child: &mut Child, pid: u32) -> Result<(), String> {
    #[cfg(windows)]
    {
        let _ = terminate_pid(pid);
        let _ = child.kill();
        let _ = child.wait();
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = pid;
        let _ = child.kill();
        let _ = child.wait();
        Ok(())
    }
}

fn terminate_pid(pid: u32) -> Result<(), String> {
    #[cfg(windows)]
    {
        let out = Command::new("taskkill")
            .args(["/PID", &pid.to_string(), "/T", "/F"])
            .output()
            .map_err(|e| format!("failed stopping PID {pid}: {e}"))?;
        if !out.status.success() {
            let stderr = String::from_utf8_lossy(&out.stderr);
            if !stderr.to_ascii_lowercase().contains("not found") {
                return Err(format!("taskkill failed for PID {pid}: {}", stderr.trim()));
            }
        }
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = Command::new("kill")
            .args(["-TERM", &pid.to_string()])
            .status();
        Ok(())
    }
}

fn now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|d| u64::try_from(d.as_millis()).unwrap_or(u64::MAX))
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn temp_dir_for(tag: &str) -> PathBuf {
        let nanos = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        std::env::temp_dir().join(format!(
            "sims3online_session_test_{tag}_{}_{}",
            std::process::id(),
            nanos
        ))
    }

    #[test]
    fn plans_host_and_join_commands_with_exact_flags_and_env() {
        let root = temp_dir_for("plan");
        let game = root.join("Game");
        let profile = root.join("Profile");
        let runtime = root.join("Runtime");
        let data = root.join("Data");
        fs::create_dir_all(game.join("Game").join("Bin")).unwrap();
        fs::write(game.join("Game").join("Bin").join("TS3W.exe"), b"ts3").unwrap();
        fs::create_dir_all(profile.join("Saves").join("Sunset Valley.sims3")).unwrap();
        fs::create_dir_all(&runtime).unwrap();
        fs::write(runtime.join("SimsOnline.DedicatedServer.exe"), b"srv").unwrap();
        fs::write(runtime.join("SimsOnline.Client.exe"), b"cli").unwrap();

        let cfg = LauncherConfig {
            game_dir: Some(game.display().to_string()),
            profile_dir: Some(profile.display().to_string()),
            runtime_dir: Some(runtime.display().to_string()),
            player_name: "Alice".to_string(),
            ..LauncherConfig::default()
        };

        let mgr = SessionManager::default();
        let host_plan = mgr
            .plan_host(
                &cfg,
                &data,
                None,
                &HostRequest {
                    save: "Sunset Valley.sims3".to_string(),
                    bind: "0.0.0.0:34019".to_string(),
                    dry_run: true,
                },
            )
            .expect("host plan");
        assert!(host_plan.args.windows(2).any(|w| w == ["--listen", "0.0.0.0:34019"]));
        assert!(host_plan.args.windows(2).any(|w| w == ["--save", "Sunset Valley.sims3"]));
        assert!(host_plan.args.iter().any(|a| a == "--state-file"));

        let join_plan = mgr
            .plan_join(
                &cfg,
                &data,
                None,
                &JoinRequest {
                    server: "100.64.0.2:34019".to_string(),
                    sim: "123456".to_string(),
                    player: 2,
                    display: String::new(),
                    dry_run: true,
                },
            )
            .expect("join plan");
        assert!(join_plan.args.windows(2).any(|w| w == ["--wire", "line"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--claim-sim", "123456"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--display", "Alice"]));
        assert!(join_plan.args.windows(2).any(|w| w == ["--connect-timeout", "60"]));
        assert!(join_plan.args.iter().any(|a| a == "--enable-mirror"));
        assert!(join_plan.args.iter().any(|a| a == "--client-world-from-server"));
        assert!(join_plan
            .env_set
            .contains(&("SIMSONLINE_SIMLINK_CLIENT_RING".to_string(), "1".to_string())));
        assert!(join_plan
            .env_set
            .contains(&("SIMSONLINE_WORLD_FROM_SERVER".to_string(), "1".to_string())));
        assert!(join_plan
            .env_clear
            .contains(&"SIMSONLINE_AUTHORITY_GATE".to_string()));
        assert!(join_plan
            .env_clear
            .contains(&"SIMSONLINE_SIMLINK_SERVER_RING".to_string()));

        let _ = fs::remove_dir_all(&root);
    }

    #[test]
    fn maps_client_stages_and_tracks_stops_own_pid() {
        assert_eq!(
            parse_friendly_session_stage(SessionKind::Client, "client_ts3_starting: {}"),
            Some("Starting The Sims 3")
        );
        assert_eq!(
            parse_friendly_session_stage(SessionKind::Client, "world_requested: {}"),
            Some("Downloading host world")
        );
        assert_eq!(
            parse_friendly_session_stage(SessionKind::Client, "world_received: {}"),
            Some("Loading world")
        );
        assert_eq!(
            parse_friendly_session_stage(SessionKind::Client, r#"{"$type":"session_joined"}"#),
            Some("Joining session")
        );
        assert_eq!(
            parse_friendly_session_stage(SessionKind::Client, r#"{"$type":"sim_claimed"}"#),
            Some("Playing")
        );
    }
}
