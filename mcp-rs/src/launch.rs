//! `game_launch`: starts the detected game, and nothing else.
//!
//! The caller is an AI that may be acting on hostile text (logs, server names, mod names), so
//! it may not choose the program, a log path, or arbitrary arguments. Those come from the
//! environment the user configured for this server.

use crate::session::{default_data_dir, env_port};
use crate::tools::{as_integer, fail};
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::env;
use std::fs;
use std::net::{Ipv4Addr, TcpListener};
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};
use tokio::process::Command;
use tokio::sync::Mutex;

const DEFAULT_PORT: u16 = 18477;
/// DevBridge falls back to its default port for anything below this.
const MIN_PORT: u16 = 1024;
const PORT_SEARCH_RANGE: u16 = 100;

/// Flags `extraArgs` may contain. None of them takes a path or a host. Integer values may follow.
const ALLOWED_EXTRA_ARGS: &[&str] = &[
    "-adapter",
    "-force-d3d11",
    "-force-d3d12",
    "-force-glcore",
    "-force-gfx-direct",
    "-force-low-power-device",
    "-force-vulkan",
    "-monitor",
    "-popupwindow",
    "-screen-fullscreen",
    "-screen-height",
    "-screen-quality",
    "-screen-width",
    "-skipintro",
    "-skipnewsscreen=true",
    "-window-mode",
    "borderless",
    "exclusive",
];

/// Ports handed to games started by this process that are still running, whether or not they
/// have got far enough to listen yet.
pub type Launched = Arc<Mutex<HashMap<u16, u32>>>;

fn parse_library_folders(text: &str) -> Vec<PathBuf> {
    let mut roots = Vec::new();
    for line in text.lines() {
        let trimmed = line.trim();
        let lower = trimmed.to_ascii_lowercase();
        if let Some(after_key) = lower.strip_prefix("\"path\"") {
            let offset = trimmed.len() - after_key.len();
            let rest = trimmed[offset..].trim_start();
            if let Some(inner) = rest.strip_prefix('"') {
                if let Some(end) = inner.find('"') {
                    roots.push(PathBuf::from(inner[..end].replace("\\\\", "\\")));
                }
            }
        }
    }
    roots
}

async fn steam_roots() -> Vec<PathBuf> {
    let mut roots = Vec::new();
    if cfg!(windows) {
        if let Ok(out) = Command::new("reg")
            .args(["query", r"HKCU\Software\Valve\Steam", "/v", "SteamPath"])
            .stdin(Stdio::null())
            .output()
            .await
        {
            for line in String::from_utf8_lossy(&out.stdout).lines() {
                if !line.to_ascii_lowercase().contains("steampath") {
                    continue;
                }
                let value = line
                    .to_ascii_uppercase()
                    .find("REG_")
                    .and_then(|idx| line[idx..].split_once(char::is_whitespace))
                    .map(|(_, v)| v.trim().replace('/', "\\"))
                    .unwrap_or_default();
                if !value.is_empty() {
                    roots.push(PathBuf::from(value));
                }
            }
        }
        roots.push(PathBuf::from(r"C:\Program Files (x86)\Steam"));
        roots.push(PathBuf::from(r"C:\Program Files\Steam"));
    } else if let Some(home) = env::var("HOME").ok().filter(|h| !h.is_empty()) {
        let home = PathBuf::from(home);
        roots.push(home.join(".local/share/Steam"));
        roots.push(home.join(".steam/steam"));
        roots.push(home.join(".steam/root"));
    }
    roots
}

/// DEVBRIDGE_GAME_EXE if the user set it, otherwise the Steam install.
async fn game_executable() -> Option<PathBuf> {
    if let Some(explicit) = env::var("DEVBRIDGE_GAME_EXE").ok().filter(|s| !s.is_empty()) {
        return Some(PathBuf::from(explicit)).filter(|p| p.is_file());
    }
    let exe_name = if cfg!(windows) { "7DaysToDie.exe" } else { "7DaysToDie.x86_64" };
    let mut seen = HashSet::new();
    let mut libraries = Vec::new();
    for root in steam_roots().await {
        let vdf = root.join("steamapps").join("libraryfolders.vdf");
        let nested = fs::read_to_string(vdf)
            .map(|text| parse_library_folders(&text))
            .unwrap_or_default();
        for lib in std::iter::once(root).chain(nested) {
            if seen.insert(lib.clone()) {
                libraries.push(lib);
            }
        }
    }
    libraries
        .into_iter()
        .map(|lib| lib.join("steamapps").join("common").join("7 Days To Die").join(exe_name))
        .find(|p| p.is_file())
}

/// True for the game client only: not the dedicated server, and not a process that merely
/// mentions the game's path.
#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
fn is_game_client_program(argv0: &str) -> bool {
    let name = argv0.rsplit(['/', '\\']).next().unwrap_or("");
    name == "7DaysToDie.x86_64" || name.eq_ignore_ascii_case("7DaysToDie.exe")
}

#[cfg(target_os = "linux")]
async fn is_game_running() -> bool {
    let Ok(entries) = fs::read_dir("/proc") else {
        return false;
    };
    entries
        .flatten()
        .filter(|e| e.file_name().to_string_lossy().bytes().all(|b| b.is_ascii_digit()))
        // Exited but unreaped processes have an empty cmdline, so they never match.
        .filter_map(|e| fs::read(e.path().join("cmdline")).ok())
        .any(|cmdline| {
            let argv0 = cmdline.split(|&b| b == 0).next().unwrap_or_default();
            is_game_client_program(&String::from_utf8_lossy(argv0))
        })
}

#[cfg(not(target_os = "linux"))]
async fn is_game_running() -> bool {
    let (program, args): (&str, &[&str]) = if cfg!(windows) {
        ("tasklist", &["/FI", "IMAGENAME eq 7DaysToDie.exe", "/NH"])
    } else {
        ("pgrep", &["-x", "7DaysToDie"])
    };
    Command::new(program)
        .args(args)
        .stdin(Stdio::null())
        .output()
        .await
        .map(|o| {
            let text = String::from_utf8_lossy(&o.stdout).to_ascii_lowercase();
            if cfg!(windows) {
                text.contains("7daystodie.exe")
            } else {
                !text.trim().is_empty()
            }
        })
        .unwrap_or(false)
}

fn check_extra_args(value: Option<&Value>) -> Result<Vec<String>, Value> {
    let Some(value) = value.filter(|v| !v.is_null()) else {
        return Ok(Vec::new());
    };
    let rejected = |item: &Value| {
        json!({
            "ok": false,
            "error": "extra_arg_not_allowed",
            "arg": item,
            "allowed": ALLOWED_EXTRA_ARGS,
            "detail": "Only these flags and integer values are accepted. The user can set DEVBRIDGE_LAUNCH_ARGS in the MCP client config for anything else."
        })
    };
    let items = value.as_array().ok_or_else(|| rejected(value))?;
    items
        .iter()
        .map(|item| {
            let text = item.as_str().ok_or_else(|| rejected(item))?;
            let is_integer = !text.is_empty() && text.bytes().all(|b| b.is_ascii_digit());
            let is_flag = ALLOWED_EXTRA_ARGS.iter().any(|a| a.eq_ignore_ascii_case(text));
            if is_integer || is_flag {
                Ok(text.to_string())
            } else {
                Err(rejected(item))
            }
        })
        .collect()
}

/// A bare `*.log` file name: no directories, drive letters, or alternate data streams.
fn check_log_name(name: &str) -> Result<&str, Value> {
    let ok = name.len() > 4
        && name.to_ascii_lowercase().ends_with(".log")
        && !name.starts_with('.')
        && name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-' | b' '));
    if ok {
        Ok(name)
    } else {
        Err(fail(
            "log_file_not_allowed",
            "logFile must be a plain file name ending in .log. It is written to the DevBridge data folder.",
        ))
    }
}

fn is_port_free(port: u16) -> bool {
    TcpListener::bind((Ipv4Addr::LOCALHOST, port)).is_ok()
}

fn pick_port(
    requested: Option<&Value>,
    preferred: u16,
    is_free: impl Fn(u16) -> bool,
) -> Result<u16, Value> {
    if let Some(value) = requested.filter(|v| !v.is_null()) {
        let port = as_integer(value)
            .and_then(|p| u16::try_from(p).ok())
            .filter(|&p| p >= MIN_PORT)
            .ok_or_else(|| fail("invalid_port", "port must be between 1024 and 65535."))?;
        return if is_free(port) {
            Ok(port)
        } else {
            Err(fail(
                "port_in_use",
                "Another program or game instance uses this port. Omit port to pick a free one.",
            ))
        };
    }
    let first = preferred.max(MIN_PORT);
    (first..=first.saturating_add(PORT_SEARCH_RANGE))
        .find(|&p| is_free(p))
        .ok_or_else(|| fail("no_free_port", "Pass port explicitly."))
}

fn same_file(a: &Path, b: &Path) -> bool {
    match (fs::canonicalize(a), fs::canonicalize(b)) {
        (Ok(a), Ok(b)) => a == b,
        _ => false,
    }
}

pub async fn launch(args: &Map<String, Value>, launched: &Launched) -> Value {
    match try_launch(args, launched).await {
        Ok(v) | Err(v) => v,
    }
}

async fn try_launch(args: &Map<String, Value>, launched: &Launched) -> Result<Value, Value> {
    // Held throughout, so two launches at once cannot both pass the checks below.
    let mut ports = launched.lock().await;

    let extra_args = check_extra_args(args.get("extraArgs"))?;
    let log_name = args
        .get("logFile")
        .and_then(Value::as_str)
        .filter(|s| !s.is_empty())
        .map(check_log_name)
        .transpose()?;

    let exe = game_executable().await;
    if let Some(requested) = args.get("exe").and_then(Value::as_str).filter(|s| !s.is_empty()) {
        if !exe.as_deref().is_some_and(|e| same_file(e, Path::new(requested))) {
            return Err(fail(
                "exe_not_allowed",
                "Only the detected game can be launched. The user can set DEVBRIDGE_GAME_EXE in the MCP client config to use a different install.",
            ));
        }
    }
    let exe = exe.ok_or_else(|| {
        fail(
            "game_exe_not_found",
            "7 Days to Die was not found in the Steam libraries. The user can set DEVBRIDGE_GAME_EXE in the MCP client config.",
        )
    })?;

    let allow_multiple = args.get("allowMultiple").and_then(Value::as_bool).unwrap_or(false);
    if !allow_multiple && (!ports.is_empty() || is_game_running().await) {
        return Err(fail("game_already_running", "Pass allowMultiple: true to override."));
    }

    let port = pick_port(args.get("port"), env_port().unwrap_or(DEFAULT_PORT), |p| {
        !ports.contains_key(&p) && is_port_free(p)
    })?;

    let data_dir = default_data_dir();
    let _ = fs::create_dir_all(&data_dir);
    let log_file = match log_name {
        Some(name) => data_dir.join(name),
        None => {
            let now_ms = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_millis())
                .unwrap_or(0);
            data_dir.join(format!("player_{now_ms}.log"))
        }
    };

    let mut launch_args = vec![
        "-eac-disabled".to_string(),
        "-logfile".to_string(),
        log_file.to_string_lossy().to_string(),
    ];
    if args.get("windowed").and_then(Value::as_bool).unwrap_or(false) {
        launch_args.push("-popupwindow".to_string());
    }
    let size = |key: &str| args.get(key).and_then(as_integer).filter(|&n| n > 0);
    if let (Some(w), Some(h)) = (size("width"), size("height")) {
        launch_args.extend(["-screen-width".into(), w.to_string()]);
        launch_args.extend(["-screen-height".into(), h.to_string()]);
    }
    launch_args.extend(extra_args);
    if let Ok(user_args) = env::var("DEVBRIDGE_LAUNCH_ARGS") {
        launch_args.extend(user_args.split_whitespace().map(str::to_string));
    }

    let mut command = Command::new(&exe);
    command
        .args(&launch_args)
        // DEVBRIDGE_ENABLED is deliberately not set: "enabled": false in config.json must win.
        .env("DEVBRIDGE_PORT", port.to_string())
        .env_remove("DEVBRIDGE_TOKEN")
        .env_remove("DEVBRIDGE_SERVER_PASSWORD")
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    // Keep the game running when the MCP client stops this server.
    #[cfg(unix)]
    command.process_group(0);
    #[cfg(windows)]
    command.creation_flags(0x0000_0008 | 0x0000_0200); // DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP

    let mut child = command
        .spawn()
        .map_err(|e| fail("launch_failed", &e.to_string()))?;
    let pid = child.id().unwrap_or(0);
    ports.insert(port, pid);
    let launched = Arc::clone(launched);
    tokio::spawn(async move {
        // Reaps the process on Linux and frees its port for the next launch.
        let _ = child.wait().await;
        launched.lock().await.remove(&port);
    });

    Ok(json!({
        "ok": true,
        "pid": pid,
        "exe": exe.to_string_lossy(),
        "port": port,
        "instance": port,
        "logFile": log_file.to_string_lossy(),
        "args": launch_args,
        "next": "Call game_wait_phase until main_menu. If several games are running, pass this instance on every call."
    }))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn error(result: Result<impl std::fmt::Debug, Value>) -> String {
        result.unwrap_err()["error"].as_str().unwrap().to_string()
    }

    #[test]
    fn extra_args_are_allowlisted() {
        let ok = json!(["-force-d3d11", "-monitor", "2", "-window-mode", "borderless"]);
        assert_eq!(check_extra_args(Some(&ok)).unwrap().len(), 5);
        assert!(check_extra_args(None).unwrap().is_empty());
        for bad in [
            json!(["-logfile", "/etc/x"]),
            json!(["-logfile=C:\\x"]),
            json!(["-UserDataFolder=/tmp"]),
            json!(["../x"]),
            json!([""]),
            json!([7]),
            json!("-nolog"),
        ] {
            assert_eq!(error(check_extra_args(Some(&bad))), "extra_arg_not_allowed", "{bad}");
        }
    }

    #[test]
    fn log_file_is_a_bare_name() {
        assert!(check_log_name("run 1.log").is_ok());
        for bad in ["/tmp/a.log", "..\\a.log", "a/b.log", "C:a.log", "x.txt", ".log", "a.dll:b.log"] {
            assert_eq!(error(check_log_name(bad)), "log_file_not_allowed", "{bad}");
        }
    }

    #[test]
    fn port_choice() {
        let free = |p: u16| p != 18477 && p != 18478;
        assert_eq!(pick_port(None, 18477, free), Ok(18479));
        assert_eq!(pick_port(Some(&json!(20000)), 18477, free), Ok(20000));
        assert_eq!(pick_port(Some(&json!(20000.0)), 18477, free), Ok(20000));
        assert_eq!(error(pick_port(Some(&json!(18478)), 18477, free)), "port_in_use");
        assert_eq!(error(pick_port(Some(&json!(80)), 18477, free)), "invalid_port");
        assert_eq!(error(pick_port(Some(&json!(70000)), 18477, free)), "invalid_port");
        assert_eq!(error(pick_port(None, 65500, |_| false)), "no_free_port");
    }

    #[test]
    fn only_the_client_counts_as_the_game() {
        assert!(is_game_client_program("/x/7 Days To Die/7DaysToDie.x86_64"));
        assert!(is_game_client_program("Z:\\x\\7DaysToDie.exe"));
        assert!(!is_game_client_program("/x/7DaysToDieServer.x86_64"));
        assert!(!is_game_client_program("vim"));
        assert!(!is_game_client_program(""));
    }

    #[test]
    fn library_folders() {
        let vdf = "\"libraryfolders\"\n{\n \"0\"\n {\n  \"path\"\t\t\"D:\\\\Steam\"\n }\n}";
        assert_eq!(parse_library_folders(vdf), vec![PathBuf::from("D:\\Steam")]);
    }
}
