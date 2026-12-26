#![recursion_limit = "256"]

mod catalog;
mod http;

use serde_json::{json, Map, Value};
use std::collections::HashSet;
use std::env;
use std::fs;
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub const VERSION: &str = "1.0.1";
const DEFAULT_PORT: u16 = 18477;
const PROTOCOL_VERSION: &str = "2024-11-05";

#[derive(Clone, Copy, PartialEq, Eq)]
enum Framing {
    Newline,
    ContentLength,
}

fn default_data_dir() -> PathBuf {
    if let Ok(dir) = env::var("DEVBRIDGE_DATA_DIR") {
        if !dir.is_empty() {
            return PathBuf::from(dir);
        }
    }
    if cfg!(windows) {
        if let Ok(local) = env::var("LOCALAPPDATA") {
            if !local.is_empty() {
                return PathBuf::from(local).join("DevBridge");
            }
        }
        let home = env::var("USERPROFILE").unwrap_or_else(|_| ".".to_string());
        PathBuf::from(home).join("AppData").join("Local").join("DevBridge")
    } else {
        if let Ok(xdg) = env::var("XDG_DATA_HOME") {
            if !xdg.is_empty() {
                return PathBuf::from(xdg).join("devbridge");
            }
        }
        let home = env::var("HOME").unwrap_or_else(|_| ".".to_string());
        PathBuf::from(home).join(".local").join("share").join("devbridge")
    }
}

fn sessions_dir() -> PathBuf {
    if let Ok(dir) = env::var("DEVBRIDGE_SESSIONS_DIR") {
        if !dir.is_empty() {
            return PathBuf::from(dir);
        }
    }
    default_data_dir().join("sessions")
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
        std::io::Error::last_os_error().raw_os_error() == Some(1) // EPERM
    }
}

#[cfg(not(any(windows, unix)))]
fn is_pid_alive(_pid: u32) -> bool {
    true
}

struct SessionInfo {
    port: u16,
    token: String,
}

fn is_session_filename(name: &str) -> bool {
    if let Some(stem) = name.strip_suffix(".json").or_else(|| name.strip_suffix(".JSON")) {
        !stem.is_empty() && stem.bytes().all(|b| b.is_ascii_digit())
    } else {
        false
    }
}

fn discover_session() -> Result<SessionInfo, Value> {
    let env_port = env::var("DEVBRIDGE_PORT")
        .ok()
        .and_then(|s| s.trim().parse::<u16>().ok())
        .filter(|&p| p > 0);
    let env_token = env::var("DEVBRIDGE_TOKEN").unwrap_or_default();
    let dir = sessions_dir();

    if let Some(port) = env_port {
        if !env_token.is_empty() {
            return Ok(SessionInfo {
                port,
                token: env_token,
            });
        }
    }

    let entries = match fs::read_dir(&dir) {
        Ok(e) => Some(e),
        Err(err) if err.kind() == io::ErrorKind::NotFound => None,
        Err(err) => {
            return Err(json!({
                "ok": false,
                "error": "session_dir_unreadable",
                "detail": err.to_string()
            }));
        }
    };

    let mut parsed: Vec<(u16, u32, String, bool, Value)> = Vec::new();
    if let Some(read_dir) = entries {
        for entry in read_dir.flatten() {
            let file_name = entry.file_name().to_string_lossy().to_string();
            if !is_session_filename(&file_name) {
                continue;
            }
            let Ok(text) = fs::read_to_string(entry.path()) else {
                continue;
            };
            let Ok(data) = serde_json::from_str::<Value>(&text) else {
                continue;
            };
            let Some(port) = data.get("port").and_then(|v| v.as_u64()).and_then(|p| u16::try_from(p).ok()) else {
                continue;
            };
            let pid = data.get("pid").and_then(|v| v.as_u64()).unwrap_or(0) as u32;
            let Some(token) = data.get("token").and_then(|v| v.as_str()).filter(|s| !s.is_empty()) else {
                continue;
            };
            let alive = is_pid_alive(pid);
            let summary = json!({
                "port": port,
                "pid": pid,
                "instanceId": data.get("instanceId").cloned().unwrap_or(Value::Null),
                "version": data.get("version").cloned().unwrap_or(Value::Null)
            });
            parsed.push((port, pid, token.to_string(), alive, summary));
        }
    }

    if let Some(target_port) = env_port {
        if let Some((port, _, file_token, _, _)) = parsed.into_iter().find(|(p, _, _, _, _)| *p == target_port) {
            return Ok(SessionInfo {
                port,
                token: if env_token.is_empty() { file_token } else { env_token },
            });
        }
        return Err(json!({
            "ok": false,
            "error": "session_not_found_for_port",
            "port": target_port,
            "sessionsDir": dir.to_string_lossy()
        }));
    }

    let live: Vec<_> = parsed.into_iter().filter(|(_, _, _, alive, _)| *alive).collect();
    if live.len() == 1 {
        let (port, _, file_token, _, _) = live.into_iter().next().unwrap();
        return Ok(SessionInfo {
            port,
            token: if env_token.is_empty() { file_token } else { env_token },
        });
    }
    if live.len() > 1 {
        let instances: Vec<Value> = live.into_iter().map(|(_, _, _, _, s)| s).collect();
        return Err(json!({
            "ok": false,
            "error": "multiple_live_instances",
            "detail": "Set DEVBRIDGE_PORT to select one instance.",
            "instances": instances
        }));
    }

    Err(json!({
        "ok": false,
        "error": "no_live_session",
        "detail": format!(
            "No active DevBridge session found in {}. Launch 7 Days to Die (EAC off) with DevBridge installed, or set DEVBRIDGE_PORT and DEVBRIDGE_TOKEN.",
            dir.to_string_lossy()
        )
    }))
}

fn parse_library_folders_vdf(vdf_path: &Path) -> Vec<PathBuf> {
    let Ok(text) = fs::read_to_string(vdf_path) else {
        return Vec::new();
    };
    let mut roots = Vec::new();
    for line in text.lines() {
        let trimmed = line.trim();
        let lower = trimmed.to_ascii_lowercase();
        if let Some(after_key) = lower.strip_prefix("\"path\"") {
            let offset = trimmed.len() - after_key.len();
            let rest = trimmed[offset..].trim_start();
            if let Some(inner) = rest.strip_prefix('"') {
                if let Some(end) = inner.find('"') {
                    let raw = &inner[..end];
                    roots.push(PathBuf::from(raw.replace("\\\\", "\\")));
                }
            }
        }
    }
    roots
}

fn detect_game_executable() -> Option<PathBuf> {
    if let Ok(explicit) = env::var("DEVBRIDGE_GAME_EXE") {
        if !explicit.is_empty() {
            return Some(PathBuf::from(explicit));
        }
    }

    let exe_name = if cfg!(windows) {
        "7DaysToDie.exe"
    } else {
        "7DaysToDie.x86_64"
    };

    let mut steam_roots = Vec::new();
    if cfg!(windows) {
        if let Ok(out) = Command::new("reg")
            .args(["query", r"HKCU\Software\Valve\Steam", "/v", "SteamPath"])
            .output()
        {
            let text = String::from_utf8_lossy(&out.stdout);
            for line in text.lines() {
                if line.to_ascii_lowercase().contains("steampath") {
                    if let Some(idx) = line.to_ascii_uppercase().find("REG_") {
                        let after_type = &line[idx..];
                        if let Some(ws) = after_type.find(char::is_whitespace) {
                            let val = after_type[ws..].trim().replace('/', "\\");
                            if !val.is_empty() {
                                steam_roots.push(PathBuf::from(val));
                            }
                        }
                    }
                }
            }
        }
        steam_roots.push(PathBuf::from(r"C:\Program Files (x86)\Steam"));
        steam_roots.push(PathBuf::from(r"C:\Program Files\Steam"));
    } else {
        let home = env::var("HOME").unwrap_or_default();
        if !home.is_empty() {
            let h = PathBuf::from(home);
            steam_roots.push(h.join(".local/share/Steam"));
            steam_roots.push(h.join(".steam/steam"));
            steam_roots.push(h.join(".steam/root"));
        }
    }

    let mut seen = HashSet::new();
    let mut libraries = Vec::new();
    for root in steam_roots {
        if seen.insert(root.clone()) {
            libraries.push(root.clone());
        }
        let vdf = root.join("steamapps").join("libraryfolders.vdf");
        for lib in parse_library_folders_vdf(&vdf) {
            if seen.insert(lib.clone()) {
                libraries.push(lib);
            }
        }
    }

    for lib in libraries {
        let candidate = lib
            .join("steamapps")
            .join("common")
            .join("7 Days To Die")
            .join(exe_name);
        if candidate.is_file() {
            return Some(candidate);
        }
    }
    None
}

fn is_game_process_running() -> bool {
    if cfg!(windows) {
        Command::new("tasklist")
            .args(["/FI", "IMAGENAME eq 7DaysToDie.exe", "/NH"])
            .output()
            .map(|o| {
                String::from_utf8_lossy(&o.stdout)
                    .to_ascii_lowercase()
                    .contains("7daystodie.exe")
            })
            .unwrap_or(false)
    } else {
        Command::new("pgrep")
            .args(["-f", "7DaysToDie"])
            .output()
            .map(|o| !String::from_utf8_lossy(&o.stdout).trim().is_empty())
            .unwrap_or(false)
    }
}

fn encode_uri_component(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    for b in s.bytes() {
        match b {
            b'A'..=b'Z' | b'a'..=b'z' | b'0'..=b'9' | b'-' | b'_' | b'.' | b'~' => {
                out.push(b as char);
            }
            _ => out.push_str(&format!("%{b:02X}")),
        }
    }
    out
}

fn json_scalar_to_string(v: &Value) -> Option<String> {
    match v {
        Value::Null => None,
        Value::String(s) if s.is_empty() => None,
        Value::String(s) => Some(s.clone()),
        Value::Bool(b) => Some(if *b { "true" } else { "false" }.to_string()),
        Value::Number(n) => Some(n.to_string()),
        _ => None,
    }
}

fn build_query(params: Option<&Map<String, Value>>) -> String {
    let Some(map) = params else {
        return String::new();
    };
    let mut pairs = Vec::new();
    for (k, v) in map {
        if let Some(s) = json_scalar_to_string(v) {
            pairs.push(format!(
                "{}={}",
                encode_uri_component(k),
                encode_uri_component(&s)
            ));
        }
    }
    if pairs.is_empty() {
        String::new()
    } else {
        format!("?{}", pairs.join("&"))
    }
}

fn api_request(method: &str, url_path: &str, body: Option<&Value>, timeout_ms: u64) -> Value {
    let session = match discover_session() {
        Ok(s) => s,
        Err(err_val) => return err_val,
    };

    let body_bytes = if method == "POST" {
        let default_obj = json!({});
        let target = body.unwrap_or(&default_obj);
        match serde_json::to_vec(target) {
            Ok(b) => Some(b),
            Err(e) => {
                return json!({
                    "ok": false,
                    "error": "request_serialize_failed",
                    "detail": e.to_string()
                });
            }
        }
    } else {
        None
    };

    let res = match http::localhost_request(
        method,
        session.port,
        url_path,
        &session.token,
        body_bytes.as_deref(),
        Duration::from_millis(timeout_ms),
    ) {
        Ok(r) => r,
        Err(detail) => {
            return json!({
                "ok": false,
                "error": "request_failed",
                "detail": detail,
                "port": session.port
            });
        }
    };

    let ct = res.content_type().to_ascii_lowercase();
    let text = String::from_utf8_lossy(&res.body);
    if !ct.contains("application/json") {
        let preview: String = text.chars().take(300).collect();
        return json!({
            "ok": false,
            "error": "non_json_response",
            "status": res.status,
            "contentType": ct,
            "bodyPreview": preview
        });
    }

    let mut parsed: Value = match serde_json::from_str(&text) {
        Ok(v) => v,
        Err(err) => {
            let preview: String = text.chars().take(300).collect();
            return json!({
                "ok": false,
                "error": "invalid_json_response",
                "status": res.status,
                "detail": err.to_string(),
                "bodyPreview": preview
            });
        }
    };

    if !(200..300).contains(&res.status) {
        if let Some(obj) = parsed.as_object_mut() {
            if !obj.contains_key("ok") {
                obj.insert("ok".to_string(), Value::Bool(false));
                obj.insert("status".to_string(), json!(res.status));
            }
        }
    }
    parsed
}

fn api_get(path: &str, timeout_ms: u64) -> Value {
    api_request("GET", path, None, timeout_ms)
}

fn api_post(path: &str, body: &Value, timeout_ms: u64) -> Value {
    api_request("POST", path, Some(body), timeout_ms)
}

fn call_tool(name: &str, args: &Value) -> Result<Value, String> {
    let empty_map = Map::new();
    let obj = args.as_object().unwrap_or(&empty_map);

    let res = match name {
        "game_launch" => {
            let allow_multiple = obj
                .get("allowMultiple")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            if !allow_multiple && is_game_process_running() {
                return Ok(json!({
                    "ok": false,
                    "error": "game_already_running",
                    "detail": "Pass allowMultiple: true to override."
                }));
            }
            let exe = obj
                .get("exe")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .map(PathBuf::from)
                .or_else(detect_game_executable);
            let Some(exe_path) = exe.filter(|p| p.exists()) else {
                return Ok(json!({
                    "ok": false,
                    "error": "game_exe_not_found",
                    "detail": "Set DEVBRIDGE_GAME_EXE or pass exe."
                }));
            };
            let port = obj
                .get("port")
                .and_then(|v| v.as_u64())
                .and_then(|p| u16::try_from(p).ok())
                .or_else(|| {
                    env::var("DEVBRIDGE_PORT")
                        .ok()
                        .and_then(|s| s.parse::<u16>().ok())
                })
                .unwrap_or(DEFAULT_PORT);

            let now_ms = SystemTime::now()
                .duration_since(UNIX_EPOCH)
                .map(|d| d.as_millis())
                .unwrap_or(0);
            let log_file = obj
                .get("logFile")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .map(PathBuf::from)
                .unwrap_or_else(|| default_data_dir().join(format!("player_{now_ms}.log")));
            if let Some(parent) = log_file.parent() {
                let _ = fs::create_dir_all(parent);
            }

            let mut launch_args = vec![
                "-eac-disabled".to_string(),
                "-logfile".to_string(),
                log_file.to_string_lossy().to_string(),
            ];
            if obj.get("windowed").and_then(|v| v.as_bool()).unwrap_or(false) {
                launch_args.push("-popupwindow".to_string());
            }
            if let (Some(w), Some(h)) = (
                obj.get("width").and_then(|v| v.as_u64()),
                obj.get("height").and_then(|v| v.as_u64()),
            ) {
                launch_args.push("-screen-width".to_string());
                launch_args.push(w.to_string());
                launch_args.push("-screen-height".to_string());
                launch_args.push(h.to_string());
            }
            if let Some(extra) = obj.get("extraArgs").and_then(|v| v.as_array()) {
                for item in extra {
                    if let Some(s) = item.as_str() {
                        launch_args.push(s.to_string());
                    }
                }
            }

            match Command::new(&exe_path)
                .args(&launch_args)
                .env("DEVBRIDGE_ENABLED", "1")
                .env("DEVBRIDGE_PORT", port.to_string())
                .stdin(Stdio::null())
                .stdout(Stdio::null())
                .stderr(Stdio::null())
                .spawn()
            {
                Ok(child) => json!({
                    "ok": true,
                    "pid": child.id(),
                    "exe": exe_path.to_string_lossy(),
                    "port": port,
                    "logFile": log_file.to_string_lossy(),
                    "args": launch_args
                }),
                Err(e) => json!({
                    "ok": false,
                    "error": "launch_failed",
                    "detail": e.to_string()
                }),
            }
        }
        "game_health" => api_get("/health", 10_000),
        "game_state" => api_get("/state", 15_000),
        "game_wait_phase" => {
            let targets: HashSet<String> = obj
                .get("phases")
                .and_then(|v| v.as_array())
                .map(|arr| {
                    arr.iter()
                        .filter_map(|x| x.as_str())
                        .map(|s| s.to_ascii_lowercase())
                        .collect()
                })
                .unwrap_or_default();
            let timeout_sec = obj
                .get("timeoutSec")
                .and_then(|v| v.as_f64())
                .unwrap_or(120.0)
                .max(0.0);
            let deadline = Instant::now() + Duration::from_secs_f64(timeout_sec);
            let mut last: Value;
            loop {
                last = api_get("/state", 10_000);
                let ok_flag = last.get("ok").and_then(|v| v.as_bool()).unwrap_or(true);
                let phase = last
                    .get("phase")
                    .and_then(|v| v.as_str())
                    .unwrap_or("")
                    .to_ascii_lowercase();
                if ok_flag && targets.contains(&phase) {
                    return Ok(last);
                }
                if Instant::now() >= deadline {
                    break;
                }
                std::thread::sleep(Duration::from_millis(1500));
            }
            json!({
                "ok": false,
                "error": "wait_phase_timeout",
                "last": last
            })
        }
        "game_continue" => api_post("/continue", &json!({}), 20_000),
        "game_connect" => {
            let omit_password = obj
                .get("omitPassword")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            let pw_var = obj
                .get("passwordEnv")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .unwrap_or("DEVBRIDGE_SERVER_PASSWORD");
            let password = if omit_password {
                String::new()
            } else {
                env::var(pw_var).unwrap_or_default()
            };
            let ip = obj
                .get("ip")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .unwrap_or("127.0.0.1");
            let port = obj.get("port").and_then(|v| v.as_u64()).unwrap_or(26900);
            api_post(
                "/connect",
                &json!({ "ip": ip, "port": port, "password": password }),
                20_000,
            )
        }
        "game_spawn" => {
            let method = obj
                .get("method")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .unwrap_or("default");
            api_post("/spawn", &json!({ "method": method }), 20_000)
        }
        "game_cmd" => api_post("/cmd", &json!({ "cmd": obj.get("cmd") }), 20_000),
        "game_teleport" => api_post("/teleport", args, 20_000),
        "game_look" => api_post("/look", args, 20_000),
        "game_move" => api_post("/move", args, 20_000),
        "game_capture" => api_post("/capture", args, 30_000),
        "game_sequence" => api_post("/sequence", args, 65_000),
        "game_wait" => api_post("/wait", args, 35_000),
        "game_job" => {
            let id = obj.get("id").and_then(|v| v.as_str()).unwrap_or("");
            api_get(&format!("/job/{}", encode_uri_component(id)), 10_000)
        }
        "game_log" => api_get(&format!("/log{}", build_query(args.as_object())), 15_000),
        "game_mods" => api_get("/mods", 15_000),
        "game_harmony_patches" => api_get(
            &format!("/harmony/patches{}", build_query(args.as_object())),
            20_000,
        ),
        "game_xml" => api_get(&format!("/xml{}", build_query(args.as_object())), 25_000),
        "game_xml_reload" => api_post("/xml/reload", &json!({ "name": obj.get("name") }), 35_000),
        "game_localization" => api_get(
            &format!("/localization{}", build_query(args.as_object())),
            15_000,
        ),
        "game_entities" => api_get(&format!("/entities{}", build_query(args.as_object())), 15_000),
        "game_raycast" => api_get(&format!("/raycast{}", build_query(args.as_object())), 15_000),
        "game_block" => api_get(&format!("/block{}", build_query(args.as_object())), 15_000),
        "game_scene_find" => api_get(
            &format!("/scene/find{}", build_query(args.as_object())),
            20_000,
        ),
        "game_player_inventory" => api_get("/player/inventory", 15_000),
        "game_player_buffs" => api_get("/player/buffs", 15_000),
        "game_player_buff" => api_post("/player/buff", args, 20_000),
        "game_ui" => api_get(&format!("/ui{}", build_query(args.as_object())), 15_000),
        "game_ui_click" => api_post("/ui/click", args, 20_000),
        "game_ui_input" => api_post("/ui/input", args, 20_000),
        "game_ui_open" => api_post("/ui/open", args, 20_000),
        "game_ui_close" => api_post("/ui/close", args, 20_000),
        "game_input_action" => api_post("/input/action", args, 20_000),
        "game_perf" => api_get(&format!("/perf{}", build_query(args.as_object())), 15_000),
        "game_bench" => api_post("/bench", args, 65_000),
        "game_net_packages" => api_get(
            &format!("/net/packages{}", build_query(args.as_object())),
            15_000,
        ),
        "game_net_stats" => api_get("/net/stats", 15_000),
        "game_ext" => {
            let mod_name = obj.get("mod").and_then(|v| v.as_str()).filter(|s| !s.is_empty());
            let action = obj
                .get("action")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty());
            match (mod_name, action) {
                (Some(m), Some(a)) => {
                    let method = obj
                        .get("method")
                        .and_then(|v| v.as_str())
                        .unwrap_or("POST")
                        .to_ascii_uppercase();
                    let query = obj.get("query").and_then(|v| v.as_object());
                    let target = format!(
                        "/ext/{}/{}{}",
                        encode_uri_component(m),
                        encode_uri_component(a),
                        build_query(query)
                    );
                    if method == "GET" {
                        api_get(&target, 20_000)
                    } else {
                        let empty = json!({});
                        let body = obj.get("body").unwrap_or(&empty);
                        api_post(&target, body, 20_000)
                    }
                }
                _ => api_get("/ext", 10_000),
            }
        }
        "game_disconnect" => api_post("/disconnect", &json!({}), 20_000),
        "game_quit" => api_post("/quit", &json!({}), 20_000),
        _ => return Err(format!("Unknown tool: {name}")),
    };
    Ok(res)
}

fn read_resource(uri: &str) -> Result<Value, String> {
    match uri {
        "game://state" => Ok(api_get("/state", 15_000)),
        "game://logs" => Ok(api_get("/log?count=200&includeStack=true", 15_000)),
        "game://mods" => Ok(api_get("/mods", 15_000)),
        "game://harmony/patches" => Ok(api_get("/harmony/patches?limit=500", 20_000)),
        _ => Err(format!("Unknown resource: {uri}")),
    }
}

fn send_message(msg: &Value, framing: Framing) {
    let Ok(json) = serde_json::to_string(msg) else {
        return;
    };
    let stdout = io::stdout();
    let mut handle = stdout.lock();
    let res = match framing {
        Framing::ContentLength => {
            write!(handle, "Content-Length: {}\r\n\r\n{}", json.len(), json)
        }
        Framing::Newline => writeln!(handle, "{json}"),
    };
    if let Err(err) = res.and_then(|_| handle.flush()) {
        if err.kind() == io::ErrorKind::BrokenPipe {
            std::process::exit(0);
        }
    }
}

fn handle_message(msg: &Value, framing: Framing) {
    let Some(obj) = msg.as_object() else {
        return;
    };
    let id = obj.get("id");
    let method = obj.get("method").and_then(|v| v.as_str()).unwrap_or("");
    let params = obj.get("params");

    match method {
        "initialize" => {
            send_message(
                &json!({
                    "jsonrpc": "2.0",
                    "id": id,
                    "result": {
                        "protocolVersion": PROTOCOL_VERSION,
                        "capabilities": {
                            "tools": {},
                            "resources": {},
                            "prompts": {}
                        },
                        "serverInfo": { "name": "devbridge", "version": VERSION }
                    }
                }),
                framing,
            );
        }
        "notifications/initialized" => {}
        "ping" => {
            send_message(&json!({ "jsonrpc": "2.0", "id": id, "result": {} }), framing);
        }
        "tools/list" => {
            send_message(
                &json!({ "jsonrpc": "2.0", "id": id, "result": { "tools": catalog::tools_list() } }),
                framing,
            );
        }
        "tools/call" => {
            let tool_name = params
                .and_then(|p| p.get("name"))
                .and_then(|v| v.as_str())
                .unwrap_or("");
            let default_args = json!({});
            let tool_args = params
                .and_then(|p| p.get("arguments"))
                .unwrap_or(&default_args);

            match call_tool(tool_name, tool_args) {
                Ok(data) => {
                    let is_error = data.get("ok").and_then(|v| v.as_bool()) == Some(false);
                    let mut content = Vec::new();
                    if tool_name == "game_capture" {
                        if let (Some(base64), Some(mime)) = (
                            data.get("base64").and_then(|v| v.as_str()),
                            data.get("mimeType").and_then(|v| v.as_str()),
                        ) {
                            content.push(json!({
                                "type": "image",
                                "data": base64,
                                "mimeType": mime
                            }));
                            let mut meta = data.clone();
                            if let Some(m) = meta.as_object_mut() {
                                m.remove("base64");
                                m.remove("mimeType");
                            }
                            let meta_text = serde_json::to_string_pretty(&meta).unwrap_or_default();
                            content.push(json!({ "type": "text", "text": meta_text }));
                        } else {
                            let text = serde_json::to_string_pretty(&data).unwrap_or_default();
                            content.push(json!({ "type": "text", "text": text }));
                        }
                    } else {
                        let text = serde_json::to_string_pretty(&data).unwrap_or_default();
                        content.push(json!({ "type": "text", "text": text }));
                    }
                    send_message(
                        &json!({
                            "jsonrpc": "2.0",
                            "id": id,
                            "result": {
                                "content": content,
                                "isError": is_error
                            }
                        }),
                        framing,
                    );
                }
                Err(err) => {
                    send_message(
                        &json!({
                            "jsonrpc": "2.0",
                            "id": id,
                            "result": {
                                "content": [{
                                    "type": "text",
                                    "text": serde_json::to_string(&json!({ "ok": false, "error": err })).unwrap_or_default()
                                }],
                                "isError": true
                            }
                        }),
                        framing,
                    );
                }
            }
        }
        "resources/list" => {
            send_message(
                &json!({ "jsonrpc": "2.0", "id": id, "result": { "resources": catalog::resources_list() } }),
                framing,
            );
        }
        "resources/read" => {
            let uri = params
                .and_then(|p| p.get("uri"))
                .and_then(|v| v.as_str())
                .unwrap_or("");
            match read_resource(uri) {
                Ok(data) => {
                    let text = serde_json::to_string_pretty(&data).unwrap_or_default();
                    send_message(
                        &json!({
                            "jsonrpc": "2.0",
                            "id": id,
                            "result": {
                                "contents": [{
                                    "uri": uri,
                                    "mimeType": "application/json",
                                    "text": text
                                }]
                            }
                        }),
                        framing,
                    );
                }
                Err(err) => {
                    send_message(
                        &json!({
                            "jsonrpc": "2.0",
                            "id": id,
                            "error": { "code": -32002, "message": err }
                        }),
                        framing,
                    );
                }
            }
        }
        "prompts/list" => {
            send_message(
                &json!({ "jsonrpc": "2.0", "id": id, "result": { "prompts": catalog::prompts_list() } }),
                framing,
            );
        }
        "prompts/get" => {
            let prompt_name = params
                .and_then(|p| p.get("name"))
                .and_then(|v| v.as_str())
                .unwrap_or("");
            let default_args = json!({});
            let prompt_args = params
                .and_then(|p| p.get("arguments"))
                .unwrap_or(&default_args);
            match catalog::get_prompt(prompt_name, prompt_args) {
                Ok(prompt) => {
                    send_message(&json!({ "jsonrpc": "2.0", "id": id, "result": prompt }), framing);
                }
                Err(err) => {
                    send_message(
                        &json!({
                            "jsonrpc": "2.0",
                            "id": id,
                            "error": { "code": -32602, "message": err }
                        }),
                        framing,
                    );
                }
            }
        }
        _ => {
            if let Some(id_val) = id {
                send_message(
                    &json!({
                        "jsonrpc": "2.0",
                        "id": id_val,
                        "error": { "code": -32601, "message": format!("Method not found: {method}") }
                    }),
                    framing,
                );
            }
        }
    }
}

fn find_header_end(buf: &[u8]) -> Option<(usize, usize)> {
    for i in 0..buf.len().saturating_sub(1) {
        if i + 3 < buf.len() && &buf[i..i + 4] == b"\r\n\r\n" {
            return Some((i, 4));
        }
        if &buf[i..i + 2] == b"\n\n" {
            return Some((i, 2));
        }
    }
    None
}

fn parse_content_length(header: &str) -> Option<usize> {
    for line in header.lines() {
        if let Some((k, v)) = line.split_once(':') {
            if k.trim().eq_ignore_ascii_case("content-length") {
                return v.trim().parse::<usize>().ok();
            }
        }
    }
    None
}

fn pump_input(buffer: &mut Vec<u8>) {
    loop {
        let trim = buffer
            .iter()
            .take_while(|&&b| b == b'\r' || b == b'\n')
            .count();
        if trim > 0 {
            buffer.drain(0..trim);
        }
        if buffer.is_empty() {
            return;
        }

        let preview_len = buffer.len().min(32);
        let is_content_length = buffer[..preview_len]
            .get(..15)
            .map(|p| p.eq_ignore_ascii_case(b"content-length:"))
            .unwrap_or(false);

        if is_content_length {
            let Some((header_end, sep_len)) = find_header_end(buffer) else {
                return;
            };
            let header = String::from_utf8_lossy(&buffer[..header_end]).to_string();
            let Some(length) = parse_content_length(&header) else {
                let _ = writeln!(io::stderr(), "Invalid Content-Length header");
                buffer.drain(0..header_end + sep_len);
                continue;
            };
            let msg_start = header_end + sep_len;
            if buffer.len() < msg_start + length {
                return;
            }
            let payload = String::from_utf8_lossy(&buffer[msg_start..msg_start + length]).to_string();
            buffer.drain(0..msg_start + length);
            dispatch_json(&payload, Framing::ContentLength);
        } else {
            let Some(nl_idx) = buffer.iter().position(|&b| b == b'\n') else {
                return;
            };
            let line = String::from_utf8_lossy(&buffer[..nl_idx]).trim().to_string();
            buffer.drain(0..=nl_idx);
            if line.is_empty() {
                continue;
            }
            dispatch_json(&line, Framing::Newline);
        }
    }
}

fn dispatch_json(text: &str, framing: Framing) {
    match serde_json::from_str::<Value>(text) {
        Ok(parsed) => handle_message(&parsed, framing),
        Err(err) => {
            let _ = writeln!(io::stderr(), "JSON parse error: {err}");
        }
    }
}

fn main() {
    let stdin = io::stdin();
    let mut handle = stdin.lock();
    let mut buffer = Vec::new();
    let mut chunk = [0u8; 8192];

    loop {
        match handle.read(&mut chunk) {
            Ok(0) => break,
            Ok(n) => {
                buffer.extend_from_slice(&chunk[..n]);
                pump_input(&mut buffer);
            }
            Err(err) => {
                let _ = writeln!(io::stderr(), "stdin read error: {err}");
                break;
            }
        }
    }
}
