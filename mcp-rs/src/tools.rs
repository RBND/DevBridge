//! Maps MCP tool calls onto DevBridge's HTTP endpoints.

use crate::http;
use crate::launch::{self, Launched};
use crate::session;
use serde_json::{json, Map, Value};
use std::collections::{HashMap, HashSet};
use std::env;
use std::sync::Arc;
use std::time::Duration;
use tokio::sync::Mutex;
use tokio::time::Instant;

type Args = Map<String, Value>;

const PASSWORD_ENV: &str = "DEVBRIDGE_SERVER_PASSWORD";
/// Under the 60 second tool limit some MCP clients apply by default.
const DEFAULT_WAIT_PHASE_SEC: f64 = 50.0;
const MAX_WAIT_PHASE_SEC: f64 = 3600.0;

pub fn fail(error: &str, detail: &str) -> Value {
    json!({ "ok": false, "error": error, "detail": detail })
}

/// Accepts 5 and 5.0, since JSON clients send either for a whole number.
pub fn as_integer(v: &Value) -> Option<i64> {
    v.as_i64().or_else(|| {
        v.as_f64()
            .filter(|f| f.fract() == 0.0 && f.abs() < 9e15)
            .map(|f| f as i64)
    })
}

fn str_arg<'a>(args: &'a Args, key: &str) -> Option<&'a str> {
    args.get(key).and_then(Value::as_str).filter(|s| !s.is_empty())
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

fn scalar_to_string(v: &Value) -> Option<String> {
    match v {
        Value::String(s) if !s.is_empty() => Some(s.clone()),
        Value::Bool(b) => Some(b.to_string()),
        Value::Number(n) => Some(as_integer(v).map_or_else(|| n.to_string(), |i| i.to_string())),
        _ => None,
    }
}

fn build_query(params: &Args) -> String {
    let pairs: Vec<String> = params
        .iter()
        .filter_map(|(k, v)| {
            scalar_to_string(v)
                .map(|s| format!("{}={}", encode_uri_component(k), encode_uri_component(&s)))
        })
        .collect();
    if pairs.is_empty() {
        String::new()
    } else {
        format!("?{}", pairs.join("&"))
    }
}

/// Moves every embedded image (`base64` plus an image `mimeType`) out of `data`, so it can be
/// sent as an MCP image block. Left in place it would reach the model as base64 text.
pub fn take_images(data: &mut Value) -> Vec<(String, String)> {
    fn walk(v: &mut Value, out: &mut Vec<(String, String)>) {
        match v {
            Value::Object(map) => {
                let is_image = map.get("base64").is_some_and(Value::is_string)
                    && map
                        .get("mimeType")
                        .and_then(Value::as_str)
                        .is_some_and(|m| m.starts_with("image/"));
                if is_image {
                    if let (Some(Value::String(data)), Some(Value::String(mime))) =
                        (map.remove("base64"), map.remove("mimeType"))
                    {
                        out.push((data, mime));
                        map.insert("imageNumber".to_string(), json!(out.len()));
                    }
                }
                map.values_mut().for_each(|child| walk(child, out));
            }
            Value::Array(items) => items.iter_mut().for_each(|child| walk(child, out)),
            _ => {}
        }
    }
    let mut images = Vec::new();
    walk(data, &mut images);
    images
}

#[derive(Default)]
pub struct Bridge {
    launched: Launched,
    /// One queue per game for calls that act on it. Clients may send a batch such as teleport
    /// then capture in parallel, and those must still reach the game in order.
    action_queues: std::sync::Mutex<HashMap<u16, Arc<Mutex<()>>>>,
}

impl Bridge {
    fn action_queue(&self, port: u16) -> Arc<Mutex<()>> {
        let mut queues = self.action_queues.lock().unwrap_or_else(|e| e.into_inner());
        Arc::clone(queues.entry(port).or_default())
    }

    async fn request(
        &self,
        instance: Option<&str>,
        method: &str,
        url_path: &str,
        body: Option<&Args>,
        timeout_ms: u64,
    ) -> Value {
        let target = match session::discover(instance) {
            Ok(t) => t,
            Err(err) => return err,
        };
        let queue = self.action_queue(target.port);
        let _turn = match body {
            Some(_) => Some(queue.lock().await),
            None => None,
        };
        let payload = body.map(|b| serde_json::to_vec(b).unwrap_or_default());
        let res = match http::localhost_request(
            method,
            target.port,
            url_path,
            &target.token,
            payload.as_deref(),
            Duration::from_millis(timeout_ms),
        )
        .await
        {
            Ok(r) => r,
            Err(detail) => {
                return json!({
                    "ok": false,
                    "error": "request_failed",
                    "detail": detail,
                    "port": target.port
                });
            }
        };

        let content_type = res.content_type().to_ascii_lowercase();
        let text = String::from_utf8_lossy(&res.body);
        let preview = || text.chars().take(300).collect::<String>();
        if !content_type.contains("application/json") {
            return json!({
                "ok": false,
                "error": "non_json_response",
                "status": res.status,
                "contentType": content_type,
                "bodyPreview": preview()
            });
        }
        let mut parsed: Value = match serde_json::from_str(&text) {
            Ok(v) => v,
            Err(err) => {
                return json!({
                    "ok": false,
                    "error": "invalid_json_response",
                    "status": res.status,
                    "detail": err.to_string(),
                    "bodyPreview": preview()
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

    async fn get(&self, instance: Option<&str>, path: &str, timeout_ms: u64) -> Value {
        self.request(instance, "GET", path, None, timeout_ms).await
    }

    async fn post(&self, instance: Option<&str>, path: &str, body: &Args, timeout_ms: u64) -> Value {
        self.request(instance, "POST", path, Some(body), timeout_ms).await
    }

    async fn connect(&self, instance: Option<&str>, args: &Args) -> Value {
        if str_arg(args, "passwordEnv").is_some_and(|name| name != PASSWORD_ENV) {
            return fail(
                "password_env_not_allowed",
                "Only DEVBRIDGE_SERVER_PASSWORD can be sent to a server.",
            );
        }
        let omit = args.get("omitPassword").and_then(Value::as_bool).unwrap_or(false);
        let password = if omit {
            String::new()
        } else {
            env::var(PASSWORD_ENV).unwrap_or_default()
        };
        let mut body = Args::new();
        body.insert("ip".into(), json!(str_arg(args, "ip").unwrap_or("127.0.0.1")));
        body.insert(
            "port".into(),
            json!(args.get("port").and_then(as_integer).unwrap_or(26900)),
        );
        body.insert("password".into(), json!(password));
        self.post(instance, "/connect", &body, 20_000).await
    }

    async fn wait_phase(&self, instance: Option<&str>, args: &Args) -> Value {
        let targets: HashSet<String> = args
            .get("phases")
            .and_then(Value::as_array)
            .into_iter()
            .flatten()
            .filter_map(Value::as_str)
            .map(str::to_ascii_lowercase)
            .collect();
        if targets.is_empty() {
            return fail("missing_phases", "Pass at least one phase name.");
        }
        let timeout_sec = args
            .get("timeoutSec")
            .and_then(Value::as_f64)
            .unwrap_or(DEFAULT_WAIT_PHASE_SEC)
            .clamp(0.0, MAX_WAIT_PHASE_SEC);
        let deadline = Instant::now() + Duration::from_secs_f64(timeout_sec);
        loop {
            // Near the deadline a hung game must not hold the call open much longer.
            let remaining = deadline.saturating_duration_since(Instant::now()).as_millis();
            let last = self
                .get(instance, "/state", remaining.clamp(2_000, 10_000) as u64)
                .await;
            let phase = last
                .get("phase")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_ascii_lowercase();
            if last.get("ok") != Some(&Value::Bool(false)) && targets.contains(&phase) {
                return last;
            }
            // Waiting cannot resolve this one: the caller has to choose.
            if last.get("error").and_then(Value::as_str) == Some("multiple_live_instances") {
                return last;
            }
            if Instant::now() >= deadline {
                return json!({ "ok": false, "error": "wait_phase_timeout", "last": last });
            }
            tokio::time::sleep(Duration::from_millis(1500)).await;
        }
    }

    async fn ext(&self, instance: Option<&str>, args: &Args) -> Value {
        let (Some(mod_name), Some(action)) = (str_arg(args, "mod"), str_arg(args, "action")) else {
            return self.get(instance, "/ext", 10_000).await;
        };
        let empty = Args::new();
        let object = |key: &str| args.get(key).and_then(Value::as_object).unwrap_or(&empty);
        let target = format!(
            "/ext/{}/{}{}",
            encode_uri_component(mod_name),
            encode_uri_component(action),
            build_query(object("query"))
        );
        if str_arg(args, "method").is_some_and(|m| m.eq_ignore_ascii_case("GET")) {
            self.get(instance, &target, 20_000).await
        } else {
            self.post(instance, &target, object("body"), 20_000).await
        }
    }

    /// Returns `None` for an unknown tool.
    pub async fn call_tool(&self, name: &str, mut args: Args) -> Option<Value> {
        let instance = args.remove("instance").as_ref().and_then(scalar_to_string);
        let at = instance.as_deref();
        let args = &args;
        let none = &Args::new();
        let q = |path: &str| format!("{path}{}", build_query(args));

        Some(match name {
            "game_launch" => launch::launch(args, &self.launched).await,
            "game_wait_phase" => self.wait_phase(at, args).await,
            "game_connect" => self.connect(at, args).await,
            "game_ext" => self.ext(at, args).await,
            "game_job" => {
                let id = encode_uri_component(str_arg(args, "id").unwrap_or(""));
                self.get(at, &format!("/job/{id}"), 10_000).await
            }

            "game_health" => self.get(at, "/health", 10_000).await,
            "game_state" => self.get(at, "/state", 15_000).await,
            "game_mods" => self.get(at, "/mods", 15_000).await,
            "game_player_inventory" => self.get(at, "/player/inventory", 15_000).await,
            "game_player_buffs" => self.get(at, "/player/buffs", 15_000).await,
            "game_net_stats" => self.get(at, "/net/stats", 15_000).await,

            "game_log" => self.get(at, &q("/log"), 15_000).await,
            "game_harmony_patches" => self.get(at, &q("/harmony/patches"), 20_000).await,
            "game_xml" => self.get(at, &q("/xml"), 25_000).await,
            "game_localization" => self.get(at, &q("/localization"), 15_000).await,
            "game_entities" => self.get(at, &q("/entities"), 15_000).await,
            "game_raycast" => self.get(at, &q("/raycast"), 15_000).await,
            "game_block" => self.get(at, &q("/block"), 15_000).await,
            "game_scene_find" => self.get(at, &q("/scene/find"), 20_000).await,
            "game_ui" => self.get(at, &q("/ui"), 15_000).await,
            "game_perf" => self.get(at, &q("/perf"), 15_000).await,
            "game_net_packages" => self.get(at, &q("/net/packages"), 15_000).await,

            "game_continue" => self.post(at, "/continue", none, 20_000).await,
            "game_disconnect" => self.post(at, "/disconnect", none, 20_000).await,
            "game_quit" => self.post(at, "/quit", none, 20_000).await,

            "game_spawn" => self.post(at, "/spawn", args, 20_000).await,
            "game_cmd" => self.post(at, "/cmd", args, 20_000).await,
            "game_teleport" => self.post(at, "/teleport", args, 20_000).await,
            "game_look" => self.post(at, "/look", args, 20_000).await,
            "game_move" => self.post(at, "/move", args, 20_000).await,
            "game_capture" => self.post(at, "/capture", args, 30_000).await,
            "game_sequence" => self.post(at, "/sequence", args, 65_000).await,
            "game_wait" => self.post(at, "/wait", args, 35_000).await,
            "game_xml_reload" => self.post(at, "/xml/reload", args, 35_000).await,
            "game_player_buff" => self.post(at, "/player/buff", args, 20_000).await,
            "game_ui_click" => self.post(at, "/ui/click", args, 20_000).await,
            "game_ui_input" => self.post(at, "/ui/input", args, 20_000).await,
            "game_ui_open" => self.post(at, "/ui/open", args, 20_000).await,
            "game_ui_close" => self.post(at, "/ui/close", args, 20_000).await,
            "game_input_action" => self.post(at, "/input/action", args, 20_000).await,
            "game_bench" => self.post(at, "/bench", args, 65_000).await,
            _ => return None,
        })
    }

    /// Returns `None` for an unknown URI.
    pub async fn read_resource(&self, uri: &str) -> Option<Value> {
        Some(match uri {
            "game://state" => self.get(None, "/state", 15_000).await,
            "game://logs" => self.get(None, "/log?count=200&includeStack=true", 15_000).await,
            "game://mods" => self.get(None, "/mods", 15_000).await,
            "game://harmony/patches" => self.get(None, "/harmony/patches?limit=500", 20_000).await,
            _ => return None,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn images_are_moved_out_of_nested_results() {
        let mut data = json!({
            "steps": [
                { "capture": { "width": 1, "base64": "AAA", "mimeType": "image/png" } },
                { "capture": { "base64": "BBB", "mimeType": "image/jpeg" } },
                { "lines": ["base64"], "base64": "kept", "mimeType": "text/plain" }
            ]
        });
        let images = take_images(&mut data);
        assert_eq!(
            images,
            vec![("AAA".into(), "image/png".into()), ("BBB".into(), "image/jpeg".into())]
        );
        assert_eq!(data["steps"][0]["capture"], json!({ "width": 1, "imageNumber": 1 }));
        assert_eq!(data["steps"][1]["capture"]["imageNumber"], 2);
        assert_eq!(data["steps"][2]["base64"], "kept");
    }

    #[test]
    fn query_values() {
        let args = json!({ "a": 50.0, "b": 10.5, "c": "x y&z", "d": null, "e": "", "f": true });
        assert_eq!(build_query(args.as_object().unwrap()), "?a=50&b=10.5&c=x%20y%26z&f=true");
        assert_eq!(build_query(&Args::new()), "");
    }

    #[tokio::test]
    async fn every_listed_tool_is_implemented() {
        // Every arm is reached with no game running, so each returns an error value, not None.
        let bridge = Bridge::default();
        for tool in crate::catalog::tools_list().as_array().unwrap() {
            let name = tool["name"].as_str().unwrap();
            if name == "game_launch" {
                continue; // Would start a real game on a developer's machine.
            }
            let args = json!({ "instance": "no-such-instance", "phases": ["x"], "timeoutSec": 0 });
            let result = bridge.call_tool(name, args.as_object().unwrap().clone()).await;
            assert_eq!(result.expect(name)["ok"], false, "{name}");
        }
        assert!(bridge.call_tool("nope", Args::new()).await.is_none());
    }
}
