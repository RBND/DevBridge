//! Finds the running game to talk to from the per-port session files DevBridge writes.

use serde_json::{json, Value};
use std::env;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Target {
    pub port: u16,
    pub token: String,
}

#[derive(Clone, Debug)]
pub struct SessionFile {
    pub port: u16,
    pub pid: u32,
    pub token: String,
    pub instance_id: String,
    pub version: String,
    pub alive: bool,
}

impl SessionFile {
    fn summary(&self) -> Value {
        json!({
            "instance": self.port,
            "port": self.port,
            "pid": self.pid,
            "instanceId": self.instance_id,
            "version": self.version
        })
    }
}

fn non_empty_env(name: &str) -> Option<String> {
    env::var(name).ok().filter(|s| !s.is_empty())
}

pub fn default_data_dir() -> PathBuf {
    if let Some(dir) = non_empty_env("DEVBRIDGE_DATA_DIR") {
        return PathBuf::from(dir);
    }
    if cfg!(windows) {
        if let Some(local) = non_empty_env("LOCALAPPDATA") {
            return PathBuf::from(local).join("DevBridge");
        }
        let home = env::var("USERPROFILE").unwrap_or_else(|_| ".".to_string());
        PathBuf::from(home).join("AppData").join("Local").join("DevBridge")
    } else {
        if let Some(xdg) = non_empty_env("XDG_DATA_HOME") {
            return PathBuf::from(xdg).join("devbridge");
        }
        let home = env::var("HOME").unwrap_or_else(|_| ".".to_string());
        PathBuf::from(home).join(".local").join("share").join("devbridge")
    }
}

fn sessions_dir() -> PathBuf {
    match non_empty_env("DEVBRIDGE_SESSIONS_DIR") {
        Some(dir) => PathBuf::from(dir),
        None => default_data_dir().join("sessions"),
    }
}

pub fn env_port() -> Option<u16> {
    env::var("DEVBRIDGE_PORT")
        .ok()
        .and_then(|s| s.trim().parse::<u16>().ok())
        .filter(|&p| p > 0)
}

#[cfg(windows)]
fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 {
        return false;
    }
    const PROCESS_QUERY_LIMITED_INFORMATION: u32 = 0x1000;
    const STILL_ACTIVE: u32 = 259;

    extern "system" {
        fn OpenProcess(access: u32, inherit: i32, pid: u32) -> *mut core::ffi::c_void;
        fn GetExitCodeProcess(handle: *mut core::ffi::c_void, code: *mut u32) -> i32;
        fn CloseHandle(handle: *mut core::ffi::c_void) -> i32;
    }

    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return false;
        }
        let mut exit_code: u32 = 0;
        let ok = GetExitCodeProcess(handle, &mut exit_code);
        CloseHandle(handle);
        ok != 0 && exit_code == STILL_ACTIVE
    }
}

#[cfg(unix)]
fn is_pid_alive(pid: u32) -> bool {
    if pid == 0 || pid > i32::MAX as u32 {
        return false;
    }
    extern "C" {
        fn kill(pid: i32, sig: i32) -> i32;
    }
    unsafe {
        let rc = kill(pid as i32, 0);
        if rc == 0 {
            return true;
        }
        io::Error::last_os_error().raw_os_error() == Some(1) // EPERM
    }
}

#[cfg(not(any(windows, unix)))]
fn is_pid_alive(_pid: u32) -> bool {
    true
}

fn is_session_filename(name: &str) -> bool {
    name.strip_suffix(".json")
        .or_else(|| name.strip_suffix(".JSON"))
        .is_some_and(|stem| !stem.is_empty() && stem.bytes().all(|b| b.is_ascii_digit()))
}

fn read_session_file(path: &Path) -> Option<SessionFile> {
    let data: Value = serde_json::from_str(&fs::read_to_string(path).ok()?).ok()?;
    let text = |key: &str| {
        data.get(key)
            .and_then(Value::as_str)
            .unwrap_or_default()
            .to_string()
    };
    let port = u16::try_from(data.get("port")?.as_u64()?).ok()?;
    let token = text("token");
    if token.is_empty() {
        return None;
    }
    let pid = data
        .get("pid")
        .and_then(Value::as_u64)
        .and_then(|p| u32::try_from(p).ok())
        .unwrap_or(0);
    Some(SessionFile {
        port,
        pid,
        token,
        instance_id: text("instanceId"),
        version: text("version"),
        alive: is_pid_alive(pid),
    })
}

fn read_sessions(dir: &Path) -> Result<Vec<SessionFile>, Value> {
    let entries = match fs::read_dir(dir) {
        Ok(entries) => entries,
        Err(err) if err.kind() == io::ErrorKind::NotFound => return Ok(Vec::new()),
        Err(err) => {
            return Err(json!({
                "ok": false,
                "error": "session_dir_unreadable",
                "detail": err.to_string()
            }));
        }
    };
    Ok(entries
        .flatten()
        .filter(|e| is_session_filename(&e.file_name().to_string_lossy()))
        .filter_map(|e| read_session_file(&e.path()))
        .collect())
}

/// Picks the game to talk to. `instance` (a port or an instanceId) comes from the tool call
/// and wins over DEVBRIDGE_PORT, which wins over "the only one running".
pub fn select_session(
    sessions: &[SessionFile],
    instance: Option<&str>,
    env_port: Option<u16>,
    env_token: Option<&str>,
    dir: &Path,
) -> Result<Target, Value> {
    let live = || sessions.iter().filter(|s| s.alive);
    let summaries = || live().map(SessionFile::summary).collect::<Vec<_>>();

    if let Some(wanted) = instance {
        let wanted_port = wanted.parse::<u16>().ok();
        // DEVBRIDGE_TOKEN belongs to DEVBRIDGE_PORT only; never send it to another instance.
        if let (Some(port), Some(token)) = (env_port, env_token) {
            if wanted_port == Some(port) {
                return Ok(Target { port, token: token.to_string() });
            }
        }
        return live()
            .find(|s| match wanted_port {
                Some(port) => s.port == port,
                None => s.instance_id.eq_ignore_ascii_case(wanted),
            })
            .map(|s| Target { port: s.port, token: s.token.clone() })
            .ok_or_else(|| {
                json!({
                    "ok": false,
                    "error": "instance_not_found",
                    "instance": wanted,
                    "instances": summaries()
                })
            });
    }

    if let Some(port) = env_port {
        if let Some(token) = env_token {
            return Ok(Target { port, token: token.to_string() });
        }
        return sessions
            .iter()
            .find(|s| s.port == port)
            .map(|s| Target { port, token: s.token.clone() })
            .ok_or_else(|| {
                json!({
                    "ok": false,
                    "error": "session_not_found_for_port",
                    "port": port,
                    "sessionsDir": dir.to_string_lossy(),
                    "instances": summaries()
                })
            });
    }

    let mut running = live();
    match (running.next(), running.next()) {
        (Some(only), None) => Ok(Target {
            port: only.port,
            token: env_token.unwrap_or(&only.token).to_string(),
        }),
        (Some(_), Some(_)) => Err(json!({
            "ok": false,
            "error": "multiple_live_instances",
            "detail": "Pass instance (the port of the game you want) on this tool call, or set DEVBRIDGE_PORT to pick a default.",
            "instances": summaries()
        })),
        (None, _) => Err(json!({
            "ok": false,
            "error": "no_live_session",
            "detail": format!(
                "No active DevBridge session found in {}. Launch 7 Days to Die (EAC off) with DevBridge installed. If the game is running, check its log for [DevBridge] errors: DevBridge does not start when config.json is invalid or sets enabled to false.",
                dir.to_string_lossy()
            )
        })),
    }
}

pub fn discover(instance: Option<&str>) -> Result<Target, Value> {
    let dir = sessions_dir();
    let env_token = non_empty_env("DEVBRIDGE_TOKEN");
    let sessions = read_sessions(&dir)?;
    select_session(&sessions, instance, env_port(), env_token.as_deref(), &dir)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn session(port: u16, id: &str, alive: bool) -> SessionFile {
        SessionFile {
            port,
            pid: 1,
            token: format!("token-{port}"),
            instance_id: id.to_string(),
            version: "1".to_string(),
            alive,
        }
    }

    fn pick(
        sessions: &[SessionFile],
        instance: Option<&str>,
        env_port: Option<u16>,
        env_token: Option<&str>,
    ) -> Result<(u16, String), String> {
        select_session(sessions, instance, env_port, env_token, Path::new("dir"))
            .map(|t| (t.port, t.token))
            .map_err(|e| e["error"].as_str().unwrap().to_string())
    }

    #[test]
    fn sole_live_session_is_the_default() {
        let s = [session(1, "a", false), session(2, "b", true)];
        assert_eq!(pick(&s, None, None, None), Ok((2, "token-2".into())));
        assert_eq!(pick(&s[..1], None, None, None), Err("no_live_session".into()));
    }

    #[test]
    fn instance_selects_by_port_or_id_and_beats_env_port() {
        let s = [session(1, "abc", true), session(2, "def", true)];
        assert_eq!(pick(&s, None, None, None), Err("multiple_live_instances".into()));
        assert_eq!(pick(&s, Some("2"), None, None), Ok((2, "token-2".into())));
        assert_eq!(pick(&s, Some("ABC"), None, None), Ok((1, "token-1".into())));
        assert_eq!(pick(&s, Some("2"), Some(1), None), Ok((2, "token-2".into())));
        assert_eq!(pick(&s, Some("9"), None, None), Err("instance_not_found".into()));
    }

    #[test]
    fn env_token_is_only_used_for_env_port() {
        let s = [session(1, "a", true), session(2, "b", true)];
        assert_eq!(pick(&s, Some("1"), Some(1), Some("env")), Ok((1, "env".into())));
        assert_eq!(pick(&s, Some("2"), Some(1), Some("env")), Ok((2, "token-2".into())));
    }

    #[test]
    fn session_filenames() {
        assert!(is_session_filename("18477.json"));
        assert!(!is_session_filename("18477.json.abc.tmp"));
        assert!(!is_session_filename(".json"));
    }
}
