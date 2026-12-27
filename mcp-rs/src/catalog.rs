use serde_json::{json, Value};

const INSTANCE_DESCRIPTION: &str =
    "Port of the game to use. Only needed when several games are running.";

pub fn tools_list() -> Value {
    let mut tools = tool_definitions();
    for tool in tools.as_array_mut().into_iter().flatten() {
        if tool["name"] != "game_launch" {
            tool["inputSchema"]["properties"]["instance"] =
                json!({ "type": "number", "description": INSTANCE_DESCRIPTION });
        }
    }
    tools
}

/// Capture options shared by game_capture and the capture step of game_sequence.
fn capture_properties() -> Value {
    json!({
        "path": { "type": "string", "description": "Relative filename or path inside the sandboxed captureDir." },
        "format": { "type": "string", "enum": ["png", "jpg"], "default": "png" },
        "quality": { "type": "number", "default": 88 },
        "maxWidth": { "type": "number", "default": 0 },
        "maxHeight": { "type": "number", "default": 0 },
        "includeRoi": { "type": "boolean", "default": true },
        "roiOnly": { "type": "boolean", "default": false },
        "returnBase64": { "type": "boolean", "default": false, "description": "Return the image itself. Set maxWidth to keep it small." },
        "roi": {
            "type": "object",
            "properties": {
                "x": { "type": "number" },
                "y": { "type": "number" },
                "width": { "type": "number" },
                "height": { "type": "number" }
            }
        }
    })
}

fn tool_definitions() -> Value {
    let mut capture = capture_properties();
    capture["waitFrames"] = json!({ "type": "number", "default": 1 });
    json!([
        {
            "name": "game_launch",
            "description": "Launch 7 Days to Die client with -eac-disabled and optional resolution/logfile. Finds the Steam install by itself and guards against duplicate running instances. Returns the instance to use on later calls.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "windowed": { "type": "boolean", "description": "Pass -popupwindow for windowed capture." },
                    "width": { "type": "number" },
                    "height": { "type": "number" },
                    "port": { "type": "number", "description": "DevBridge port for this launch, 1024 to 65535. Omit to pick a free one." },
                    "logFile": { "type": "string", "description": "Plain file name ending in .log, written to the DevBridge data folder." },
                    "allowMultiple": { "type": "boolean", "default": false, "description": "Allow launching even if 7DaysToDie is already running." },
                    "extraArgs": { "type": "array", "items": { "type": "string" }, "description": "Unity graphics and window flags such as -force-d3d11 or -monitor 2. Anything else is rejected." }
                }
            }
        },
        {
            "name": "game_health",
            "description": "Check whether DevBridge is alive on 127.0.0.1 and inspect active capabilities and instanceId.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_state",
            "description": "Get game phase (initializing, news_splash, main_menu, loading, spawn_screen, in_world, paused), player pos/rot/POI/biome, world time, FPS, camera rect, and open windows.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_wait_phase",
            "description": "Poll /state until phase matches one of the target phases or timeoutSec expires (tries at least once even if timeoutSec <= 0).",
            "inputSchema": {
                "type": "object",
                "required": ["phases"],
                "properties": {
                    "phases": { "type": "array", "items": { "type": "string" } },
                    "timeoutSec": { "type": "number", "default": 50, "maximum": 3600, "description": "Some clients stop a call after 60 seconds, so prefer calling again over a long timeout." }
                }
            }
        },
        {
            "name": "game_continue",
            "description": "Dismiss XUiC_NewsScreen if open, otherwise trigger XUiC_MainMenu.quickContinue() to load the latest single-player save.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_connect",
            "description": "Connect to a multiplayer server by IP/port. Sends the password in DEVBRIDGE_SERVER_PASSWORD, if set, unless omitPassword is true. Transient passwords are restored after handshake.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "ip": { "type": "string", "default": "127.0.0.1" },
                    "port": { "type": "number", "default": 26900 },
                    "omitPassword": { "type": "boolean", "default": false }
                }
            }
        },
        {
            "name": "game_spawn",
            "description": "Click Spawn on XUiC_SpawnSelectionWindow.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "method": { "type": "string", "enum": ["default", "bedroll", "nearbedroll", "backpack", "random", "death"], "default": "default" }
                }
            }
        },
        {
            "name": "game_cmd",
            "description": "Execute a 7D2D console command synchronously via SdtdConsole.Instance.ExecuteSync (requires allowConsole).",
            "inputSchema": {
                "type": "object",
                "required": ["cmd"],
                "properties": { "cmd": { "type": "string" } }
            }
        },
        {
            "name": "game_teleport",
            "description": "Teleport local player to world coordinates (x, y, z) and optional (yaw, pitch).",
            "inputSchema": {
                "type": "object",
                "required": ["x", "y", "z"],
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" },
                    "yaw": { "type": "number" },
                    "pitch": { "type": "number" }
                }
            }
        },
        {
            "name": "game_look",
            "description": "Set or nudge local player look angles (pitch/yaw or dpitch/dyaw) with consistent player/camera pitch sign.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "pitch": { "type": "number" },
                    "yaw": { "type": "number" },
                    "dpitch": { "type": "number" },
                    "dyaw": { "type": "number" }
                }
            }
        },
        {
            "name": "game_move",
            "description": "Move local player relative to facing direction (forward, right, up, optional dyaw/dpitch).",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "forward": { "type": "number", "default": 0 },
                    "right": { "type": "number", "default": 0 },
                    "up": { "type": "number", "default": 0 },
                    "dyaw": { "type": "number" },
                    "dpitch": { "type": "number" }
                }
            }
        },
        {
            "name": "game_capture",
            "description": "Capture an end-of-frame screenshot with off-thread encoding, optional GPU resize, ROI pixel stats, roiOnly mode, and optional MCP image content block (returnBase64).",
            "inputSchema": {
                "type": "object",
                "properties": capture
            }
        },
        {
            "name": "game_sequence",
            "description": "Run an ordered sequence of console commands, waits, and captures with guaranteed finally cleanup commands even on error.",
            "inputSchema": {
                "type": "object",
                "required": ["steps"],
                "properties": {
                    "steps": {
                        "type": "array",
                        "description": "Run in order. Within a step the order is cmd, waitFrames, waitMs, capture. Every field is optional.",
                        "items": {
                            "type": "object",
                            "properties": {
                                "cmd": { "type": "string", "description": "Console command." },
                                "waitFrames": { "type": "number", "minimum": 0, "maximum": 300 },
                                "waitMs": { "type": "number", "minimum": 0, "maximum": 15000 },
                                "capture": { "type": "object", "description": "Take a screenshot. {} saves it with default options.", "properties": capture_properties() }
                            }
                        }
                    },
                    "cleanup": { "type": "array", "items": { "type": "string" }, "description": "Console commands that always run at the end, even after an error." },
                    "stopOnError": { "type": "boolean", "default": false },
                    "async": { "type": "boolean", "default": false }
                }
            }
        },
        {
            "name": "game_wait",
            "description": "Wait N frames and/or milliseconds synchronously or as an async job.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "frames": { "type": "number", "default": 0 },
                    "ms": { "type": "number", "default": 0 },
                    "async": { "type": "boolean", "default": false }
                }
            }
        },
        {
            "name": "game_job",
            "description": "Poll the status of an async job started by game_sequence or game_wait.",
            "inputSchema": {
                "type": "object",
                "required": ["id"],
                "properties": { "id": { "type": "string" } }
            }
        },
        {
            "name": "game_log",
            "description": "Tail structured Unity log entries with monotonic sinceId cursor, level filter, text filter, and stack traces.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "sinceId": { "type": "number", "default": 0 },
                    "count": { "type": "number", "default": 50 },
                    "level": { "type": "string", "enum": ["", "Log", "Warning", "Error", "Exception", "Assert"] },
                    "filter": { "type": "string" },
                    "includeStack": { "type": "boolean", "default": true }
                }
            }
        },
        {
            "name": "game_mods",
            "description": "List loaded 7D2D mods in load order with version, author, path, and assemblies.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_harmony_patches",
            "description": "Inspect active Harmony patches across all loaded mods via reflection (zero Harmony compile-time dependency).",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "filter": { "type": "string" },
                    "owner": { "type": "string" },
                    "limit": { "type": "number", "default": 200 }
                }
            }
        },
        {
            "name": "game_xml",
            "description": "List live loaded XML definitions or query a live patched XML document with optional XPath.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "name": { "type": "string", "description": "XML config name (e.g., items, blocks, buffs)." },
                    "xpath": { "type": "string", "description": "Optional XPath expression." },
                    "limit": { "type": "number", "default": 50 }
                }
            }
        },
        {
            "name": "game_xml_reload",
            "description": "Hot-reload a supported XML config via XmlPatcher so mod patches are preserved (requires allowXmlReload).",
            "inputSchema": {
                "type": "object",
                "required": ["name"],
                "properties": { "name": { "type": "string" } }
            }
        },
        {
            "name": "game_localization",
            "description": "Look up a localization key or search localization entries.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "key": { "type": "string" },
                    "filter": { "type": "string" },
                    "caseInsensitive": { "type": "boolean", "default": false },
                    "language": { "type": "string" },
                    "limit": { "type": "number", "default": 100 }
                }
            }
        },
        {
            "name": "game_entities",
            "description": "Query nearby world entities (type, HP, distance, position, buffs).",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "radius": { "type": "number", "default": 64 },
                    "filter": { "type": "string" },
                    "limit": { "type": "number", "default": 64 }
                }
            }
        },
        {
            "name": "game_raycast",
            "description": "Raycast from the local player camera returning hit block, biome, POI, GameObject, sharedMaterial, and shader.",
            "inputSchema": {
                "type": "object",
                "properties": { "distance": { "type": "number", "default": 128 } }
            }
        },
        {
            "name": "game_block",
            "description": "Inspect block metadata, light values, biome, and POI at world coordinates (x, y, z). Fractional coordinates are rounded down to the block that contains them.",
            "inputSchema": {
                "type": "object",
                "required": ["x", "y", "z"],
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" }
                }
            }
        },
        {
            "name": "game_scene_find",
            "description": "Find Unity GameObjects by name substring and inspect components safely (sharedMaterials only; optional fields-only read).",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "name": { "type": "string" },
                    "fields": { "type": "boolean", "default": false },
                    "limit": { "type": "number", "default": 25 }
                }
            }
        },
        {
            "name": "game_player_inventory",
            "description": "Read local player toolbelt and bag slots (item name, count, quality, durability, meta).",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_player_buffs",
            "description": "Read local player active buffs, CVars, quests, and progression level/skill points.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_player_buff",
            "description": "Add/remove a buff or set a CVar on the local player.",
            "inputSchema": {
                "type": "object",
                "required": ["op", "name"],
                "properties": {
                    "op": { "type": "string", "enum": ["add", "remove", "cvar"] },
                    "name": { "type": "string" },
                    "duration": { "type": "number" },
                    "value": { "type": "number" }
                }
            }
        },
        {
            "name": "game_ui",
            "description": "List open XUi windows and interactive controls (buttons, simple buttons, toggles, text inputs, sprites, labels) with unique selectors.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "limit": { "type": "number", "default": 128 },
                    "depth": { "type": "number", "default": 12 }
                }
            }
        },
        {
            "name": "game_ui_click",
            "description": "Click a UI control by selector or id (automatically resolves XUiC_SimpleButton child clickable).",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "selector": { "type": "string" },
                    "id": { "type": "string" },
                    "window": { "type": "string" }
                }
            }
        },
        {
            "name": "game_ui_input",
            "description": "Set text on an XUiC_TextInput control and optionally submit.",
            "inputSchema": {
                "type": "object",
                "required": ["text"],
                "properties": {
                    "selector": { "type": "string" },
                    "id": { "type": "string" },
                    "window": { "type": "string" },
                    "text": { "type": "string" },
                    "submit": { "type": "boolean", "default": false }
                }
            }
        },
        {
            "name": "game_ui_open",
            "description": "Open a named GUI window via GUIWindowManager.Open.",
            "inputSchema": {
                "type": "object",
                "required": ["window"],
                "properties": {
                    "window": { "type": "string" },
                    "modal": { "type": "boolean", "default": true }
                }
            }
        },
        {
            "name": "game_ui_close",
            "description": "Close a named GUI window via GUIWindowManager.Close.",
            "inputSchema": {
                "type": "object",
                "required": ["window"],
                "properties": { "window": { "type": "string" } }
            }
        },
        {
            "name": "game_input_action",
            "description": "Inject a virtual InControl action (MoveForward, Jump, Primary, Activate, Reload, etc.) with zero Harmony hooks (requires allowInput).",
            "inputSchema": {
                "type": "object",
                "required": ["action"],
                "properties": {
                    "action": { "type": "string" },
                    "set": { "type": "string", "enum": ["auto", "local", "permanent", "gui"], "default": "auto" },
                    "value": { "type": "number", "default": 1 },
                    "durationMs": { "type": "number", "default": 100 }
                }
            }
        },
        {
            "name": "game_perf",
            "description": "Read current frame-pacing ring metrics (Avg FPS, 1%/0.1% lows, P50/P95/P99/Max ms), GC counts, and Unity memory.",
            "inputSchema": {
                "type": "object",
                "properties": { "samples": { "type": "number", "default": 0 } }
            }
        },
        {
            "name": "game_bench",
            "description": "Measure N fresh frames after warmup and report frame-pacing percentiles, lows, GC counts, and memory.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "frames": { "type": "number", "default": 300 },
                    "warmupFrames": { "type": "number", "default": 15 }
                }
            }
        },
        {
            "name": "game_net_packages",
            "description": "List registered NetPackageManager IDs and class names.",
            "inputSchema": {
                "type": "object",
                "properties": { "filter": { "type": "string" } }
            }
        },
        {
            "name": "game_net_stats",
            "description": "Get multiplayer connection state, server info, and player ping.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_ext",
            "description": "List registered third-party mod extensions or call /ext/<mod>/<action>.",
            "inputSchema": {
                "type": "object",
                "properties": {
                    "mod": { "type": "string" },
                    "action": { "type": "string" },
                    "method": { "type": "string", "enum": ["GET", "POST"], "default": "POST" },
                    "query": { "type": "object" },
                    "body": { "type": "object" }
                }
            }
        },
        {
            "name": "game_disconnect",
            "description": "Disconnect from the current world/server back to the main menu.",
            "inputSchema": { "type": "object", "properties": {} }
        },
        {
            "name": "game_quit",
            "description": "Quit 7 Days to Die cleanly.",
            "inputSchema": { "type": "object", "properties": {} }
        }
    ])
}

pub fn resources_list() -> Value {
    json!([
        { "uri": "game://state", "name": "Game State", "description": "Live phase, player, camera, world time, and open windows.", "mimeType": "application/json" },
        { "uri": "game://logs", "name": "Unity Logs", "description": "Recent structured Unity log entries and last exception.", "mimeType": "application/json" },
        { "uri": "game://mods", "name": "Loaded Mods", "description": "Loaded 7D2D mods in load order.", "mimeType": "application/json" },
        { "uri": "game://harmony/patches", "name": "Harmony Patches", "description": "Active Harmony patches inspected via reflection.", "mimeType": "application/json" }
    ])
}

pub fn prompts_list() -> Value {
    json!([
        {
            "name": "triage_mod_errors",
            "description": "Diagnose mod loading or runtime errors using DevBridge logs, mod list, and Harmony patches.",
            "arguments": [{ "name": "modName", "description": "Optional mod name filter", "required": false }]
        },
        {
            "name": "verify_xml_patch",
            "description": "Verify that an XML modlet patch applied cleanly to live game data.",
            "arguments": [
                { "name": "xmlName", "description": "XML config name (e.g., items, blocks, buffs)", "required": true },
                { "name": "xpath", "description": "XPath query to verify", "required": true }
            ]
        },
        {
            "name": "compare_visual_capture",
            "description": "Capture a before/after visual sequence with guaranteed cleanup commands and ROI stats.",
            "arguments": [
                { "name": "toggleCommand", "description": "Console command used to toggle visual state", "required": true },
                { "name": "restoreCommand", "description": "Console command guaranteed to restore state", "required": true }
            ]
        }
    ])
}

pub fn get_prompt(name: &str, args: &Value) -> Result<Value, String> {
    match name {
        "triage_mod_errors" => {
            let filter_suffix = args
                .get("modName")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .map(|m| format!(" filtered to \"{m}\""))
                .unwrap_or_default();
            Ok(json!({
                "description": "Triage mod loading or runtime errors",
                "messages": [{
                    "role": "user",
                    "content": {
                        "type": "text",
                        "text": format!("Call game_log (level=\"Exception\" and level=\"Error\", includeStack=true), game_mods, and game_harmony_patches{filter_suffix}. Summarize root causes, conflicting patch owners, and next fix steps.")
                    }
                }]
            }))
        }
        "verify_xml_patch" => {
            let xml_name = args
                .get("xmlName")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .unwrap_or("items");
            let xpath = args
                .get("xpath")
                .and_then(|v| v.as_str())
                .filter(|s| !s.is_empty())
                .unwrap_or("/items/item");
            Ok(json!({
                "description": "Verify live patched XML",
                "messages": [{
                    "role": "user",
                    "content": {
                        "type": "text",
                        "text": format!("Call game_xml with name=\"{xml_name}\" and xpath=\"{xpath}\". Confirm whether the expected modlet edits are present in the live patched XML document.")
                    }
                }]
            }))
        }
        "compare_visual_capture" => {
            let toggle = args
                .get("toggleCommand")
                .and_then(|v| v.as_str())
                .unwrap_or("");
            let restore = args
                .get("restoreCommand")
                .and_then(|v| v.as_str())
                .unwrap_or("");
            Ok(json!({
                "description": "Capture before/after screenshots with guaranteed cleanup",
                "messages": [{
                    "role": "user",
                    "content": {
                        "type": "text",
                        "text": format!("Use game_sequence to capture a before shot, run \"{toggle}\", wait 4 frames, capture an after shot, and include cleanup=[\"{restore}\"]. Compare ROI stats and inspect both captures.")
                    }
                }]
            }))
        }
        _ => Err(format!("Unknown prompt: {name}")),
    }
}
