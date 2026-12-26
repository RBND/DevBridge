#!/usr/bin/env node
// Zero-dependency stdio MCP server for DevBridge (7 Days to Die v2.6-v3.5.0).
// Supports automatic per-port session discovery, dual framing (newline JSON and Content-Length),
// MCP resources, prompts, and optional image content blocks.

import { execFileSync, spawn } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";

export const VERSION = "1.0.0";
const DEFAULT_PORT = 18477;
const PROTOCOL_VERSION = "2024-11-05";

// Graceful exit on broken pipe when MCP client closes stdout.
process.stdout.on("error", (err) => {
  if (err && err.code === "EPIPE") {
    process.exit(0);
  }
});

let responseFraming = null; // "content-length" | "newline"

function getDefaultDataDir() {
  if (process.env.DEVBRIDGE_DATA_DIR) {
    return process.env.DEVBRIDGE_DATA_DIR;
  }
  if (process.platform === "win32") {
    const localAppData = process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
    return path.join(localAppData, "DevBridge");
  }
  const xdg = process.env.XDG_DATA_HOME || path.join(os.homedir(), ".local", "share");
  return path.join(xdg, "devbridge");
}

function getSessionsDir() {
  return process.env.DEVBRIDGE_SESSIONS_DIR || path.join(getDefaultDataDir(), "sessions");
}

function isPidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return err && err.code === "EPERM";
  }
}

export function discoverSession() {
  const envPortRaw = process.env.DEVBRIDGE_PORT;
  const envPort = envPortRaw ? Number(envPortRaw) : null;
  const envToken = process.env.DEVBRIDGE_TOKEN || "";
  const sessionsDir = getSessionsDir();

  if (envPort && envToken) {
    return {
      ok: true,
      port: envPort,
      token: envToken,
      source: "env"
    };
  }

  let files = [];
  try {
    if (fs.existsSync(sessionsDir)) {
      files = fs.readdirSync(sessionsDir).filter((f) => /^\d+\.json$/i.test(f));
    }
  } catch (err) {
    return { ok: false, error: "session_dir_unreadable", detail: String(err.message || err) };
  }

  const parsed = [];
  for (const file of files) {
    try {
      const full = path.join(sessionsDir, file);
      const data = JSON.parse(fs.readFileSync(full, "utf8"));
      const port = Number(data.port);
      const pid = Number(data.pid);
      if (Number.isInteger(port) && typeof data.token === "string" && data.token.length > 0) {
        parsed.push({
          ...data,
          port,
          pid,
          alive: isPidAlive(pid),
          file: full
        });
      }
    } catch {
      // Skip malformed/transient session file.
    }
  }

  if (envPort) {
    const exact = parsed.find((s) => s.port === envPort);
    if (exact) {
      return {
        ok: true,
        ...exact,
        token: envToken || exact.token,
        source: envToken ? "env_token_session_file" : "session_file"
      };
    }
    if (envToken) {
      return { ok: true, port: envPort, token: envToken, source: "env" };
    }
    return {
      ok: false,
      error: "session_not_found_for_port",
      port: envPort,
      sessionsDir
    };
  }

  const live = parsed.filter((s) => s.alive);
  if (live.length === 1) {
    return {
      ok: true,
      ...live[0],
      token: envToken || live[0].token,
      source: "auto_live_session"
    };
  }
  if (live.length > 1) {
    return {
      ok: false,
      error: "multiple_live_instances",
      detail: "Set DEVBRIDGE_PORT to select one instance.",
      instances: live.map((s) => ({ port: s.port, pid: s.pid, instanceId: s.instanceId, version: s.version }))
    };
  }

  return {
    ok: false,
    error: "no_live_session",
    detail: `No active DevBridge session found in ${sessionsDir}. Launch 7 Days to Die (EAC off) with DevBridge installed, or set DEVBRIDGE_PORT and DEVBRIDGE_TOKEN.`
  };
}

function parseLibraryFoldersVdf(vdfPath) {
  const roots = [];
  if (!fs.existsSync(vdfPath)) return roots;
  try {
    const text = fs.readFileSync(vdfPath, "utf8");
    const regex = /"path"\s+"([^"]+)"/gi;
    let m;
    while ((m = regex.exec(text)) !== null) {
      roots.push(m[1].replace(/\\\\/g, "\\"));
    }
  } catch {
    // Ignore parse error.
  }
  return roots;
}

export function detectGameExecutable() {
  if (process.env.DEVBRIDGE_GAME_EXE) {
    return process.env.DEVBRIDGE_GAME_EXE;
  }

  const exeName = process.platform === "win32" ? "7DaysToDie.exe" : "7DaysToDie.x86_64";
  const steamRoots = [];

  if (process.platform === "win32") {
    try {
      const out = execFileSync("reg", ["query", "HKCU\\Software\\Valve\\Steam", "/v", "SteamPath"], { encoding: "utf8", timeout: 3000 });
      const match = /SteamPath\s+REG_\w+\s+(.+)/i.exec(out);
      if (match) steamRoots.push(match[1].trim().replace(/\//g, "\\"));
    } catch {
      // Ignore registry lookup failure.
    }
    steamRoots.push("C:\\Program Files (x86)\\Steam", "C:\\Program Files\\Steam");
  } else {
    steamRoots.push(
      path.join(os.homedir(), ".local", "share", "Steam"),
      path.join(os.homedir(), ".steam", "steam"),
      path.join(os.homedir(), ".steam", "root")
    );
  }

  const libraries = new Set();
  for (const root of steamRoots) {
    libraries.add(root);
    const vdf = path.join(root, "steamapps", "libraryfolders.vdf");
    for (const lib of parseLibraryFoldersVdf(vdf)) {
      libraries.add(lib);
    }
  }

  for (const lib of libraries) {
    const candidate = path.join(lib, "steamapps", "common", "7 Days To Die", exeName);
    if (fs.existsSync(candidate)) {
      return candidate;
    }
  }
  return null;
}

function isGameProcessRunning() {
  try {
    if (process.platform === "win32") {
      const out = execFileSync("tasklist", ["/FI", "IMAGENAME eq 7DaysToDie.exe", "/NH"], { encoding: "utf8", timeout: 4000 });
      return out.toLowerCase().includes("7daystodie.exe");
    }
    const out = execFileSync("pgrep", ["-f", "7DaysToDie"], { encoding: "utf8", timeout: 4000 });
    return out.trim().length > 0;
  } catch {
    return false;
  }
}

async function apiRequest(method, urlPath, body = undefined, timeoutMs = 20000) {
  const session = discoverSession();
  if (!session.ok) {
    return session;
  }
  const url = `http://127.0.0.1:${session.port}${urlPath}`;
  const headers = {
    Authorization: `Bearer ${session.token}`
  };
  const init = {
    method,
    headers,
    signal: AbortSignal.timeout(timeoutMs)
  };
  if (method === "POST") {
    headers["Content-Type"] = "application/json";
    init.body = JSON.stringify(body ?? {});
  }

  let res;
  try {
    res = await fetch(url, init);
  } catch (err) {
    return {
      ok: false,
      error: "request_failed",
      detail: String(err && err.name === "TimeoutError" ? `Request timed out after ${timeoutMs}ms` : (err.message || err)),
      port: session.port
    };
  }

  const contentType = (res.headers.get("content-type") || "").toLowerCase();
  const text = await res.text();
  if (!contentType.includes("application/json")) {
    return {
      ok: false,
      error: "non_json_response",
      status: res.status,
      contentType,
      bodyPreview: text.slice(0, 300)
    };
  }

  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch (err) {
    return {
      ok: false,
      error: "invalid_json_response",
      status: res.status,
      detail: String(err.message || err),
      bodyPreview: text.slice(0, 300)
    };
  }

  if (!res.ok && parsed && typeof parsed === "object" && parsed.ok === undefined) {
    return { ok: false, status: res.status, ...parsed };
  }
  return parsed;
}

const apiGet = (p, timeoutMs = 20000) => apiRequest("GET", p, undefined, timeoutMs);
const apiPost = (p, body = {}, timeoutMs = 20000) => apiRequest("POST", p, body, timeoutMs);

function buildQuery(params) {
  const sp = new URLSearchParams();
  for (const [k, v] of Object.entries(params || {})) {
    if (v !== undefined && v !== null && v !== "") {
      sp.set(k, String(v));
    }
  }
  const s = sp.toString();
  return s ? `?${s}` : "";
}

const TOOLS = [
  {
    name: "game_launch",
    description: "Launch 7 Days to Die client with -eac-disabled and optional resolution/logfile. Auto-detects Steam install path and guards against duplicate running instances.",
    inputSchema: {
      type: "object",
      properties: {
        exe: { type: "string", description: "Explicit path to 7DaysToDie.exe / 7DaysToDie.x86_64." },
        windowed: { type: "boolean", description: "Pass -popupwindow for windowed capture." },
        width: { type: "number" },
        height: { type: "number" },
        port: { type: "number", description: "Override DEVBRIDGE_PORT for this launch." },
        logFile: { type: "string", description: "Explicit -logfile path." },
        allowMultiple: { type: "boolean", default: false, description: "Allow launching even if 7DaysToDie is already running." },
        extraArgs: { type: "array", items: { type: "string" } }
      }
    }
  },
  {
    name: "game_health",
    description: "Check whether DevBridge is alive on 127.0.0.1 and inspect active capabilities and instanceId.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_state",
    description: "Get game phase (initializing, news_splash, main_menu, loading, spawn_screen, in_world, paused), player pos/rot/POI/biome, world time, FPS, camera rect, and open windows.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_wait_phase",
    description: "Poll /state until phase matches one of the target phases or timeoutSec expires (tries at least once even if timeoutSec <= 0).",
    inputSchema: {
      type: "object",
      required: ["phases"],
      properties: {
        phases: { type: "array", items: { type: "string" } },
        timeoutSec: { type: "number", default: 120 }
      }
    }
  },
  {
    name: "game_continue",
    description: "Dismiss XUiC_NewsScreen if open, otherwise trigger XUiC_MainMenu.quickContinue() to load the latest single-player save.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_connect",
    description: "Connect to a multiplayer server by IP/port. Reads password from passwordEnv (default DEVBRIDGE_SERVER_PASSWORD) unless omitPassword is true. Transient passwords are restored after handshake.",
    inputSchema: {
      type: "object",
      properties: {
        ip: { type: "string", default: "127.0.0.1" },
        port: { type: "number", default: 26900 },
        passwordEnv: { type: "string", default: "DEVBRIDGE_SERVER_PASSWORD" },
        omitPassword: { type: "boolean", default: false }
      }
    }
  },
  {
    name: "game_spawn",
    description: "Click Spawn on XUiC_SpawnSelectionWindow.",
    inputSchema: {
      type: "object",
      properties: {
        method: { type: "string", enum: ["default", "bedroll", "nearbedroll", "backpack", "random", "death"], default: "default" }
      }
    }
  },
  {
    name: "game_cmd",
    description: "Execute a 7D2D console command synchronously via SdtdConsole.Instance.ExecuteSync (requires allowConsole).",
    inputSchema: {
      type: "object",
      required: ["cmd"],
      properties: { cmd: { type: "string" } }
    }
  },
  {
    name: "game_teleport",
    description: "Teleport local player to world coordinates (x, y, z) and optional (yaw, pitch).",
    inputSchema: {
      type: "object",
      required: ["x", "y", "z"],
      properties: {
        x: { type: "number" },
        y: { type: "number" },
        z: { type: "number" },
        yaw: { type: "number" },
        pitch: { type: "number" }
      }
    }
  },
  {
    name: "game_look",
    description: "Set or nudge local player look angles (pitch/yaw or dpitch/dyaw) with consistent player/camera pitch sign.",
    inputSchema: {
      type: "object",
      properties: {
        pitch: { type: "number" },
        yaw: { type: "number" },
        dpitch: { type: "number" },
        dyaw: { type: "number" }
      }
    }
  },
  {
    name: "game_move",
    description: "Move local player relative to facing direction (forward, right, up, optional dyaw/dpitch).",
    inputSchema: {
      type: "object",
      properties: {
        forward: { type: "number", default: 0 },
        right: { type: "number", default: 0 },
        up: { type: "number", default: 0 },
        dyaw: { type: "number" },
        dpitch: { type: "number" }
      }
    }
  },
  {
    name: "game_capture",
    description: "Capture an end-of-frame screenshot with off-thread encoding, optional GPU resize, ROI pixel stats, roiOnly mode, and optional MCP image content block (returnBase64).",
    inputSchema: {
      type: "object",
      properties: {
        path: { type: "string", description: "Relative filename or path inside the sandboxed captureDir." },
        format: { type: "string", enum: ["png", "jpg"], default: "png" },
        quality: { type: "number", default: 88 },
        waitFrames: { type: "number", default: 1 },
        maxWidth: { type: "number", default: 0 },
        maxHeight: { type: "number", default: 0 },
        includeRoi: { type: "boolean", default: true },
        roiOnly: { type: "boolean", default: false },
        returnBase64: { type: "boolean", default: false },
        roi: {
          type: "object",
          properties: {
            x: { type: "number" },
            y: { type: "number" },
            width: { type: "number" },
            height: { type: "number" }
          }
        }
      }
    }
  },
  {
    name: "game_sequence",
    description: "Run an ordered sequence of console commands, waits, and captures with guaranteed finally cleanup commands even on error.",
    inputSchema: {
      type: "object",
      required: ["steps"],
      properties: {
        steps: { type: "array", items: { type: "object" } },
        cleanup: { type: "array", items: { type: "string" } },
        stopOnError: { type: "boolean", default: false },
        async: { type: "boolean", default: false }
      }
    }
  },
  {
    name: "game_wait",
    description: "Wait N frames and/or milliseconds synchronously or as an async job.",
    inputSchema: {
      type: "object",
      properties: {
        frames: { type: "number", default: 0 },
        ms: { type: "number", default: 0 },
        async: { type: "boolean", default: false }
      }
    }
  },
  {
    name: "game_job",
    description: "Poll the status of an async job started by game_sequence or game_wait.",
    inputSchema: {
      type: "object",
      required: ["id"],
      properties: { id: { type: "string" } }
    }
  },
  {
    name: "game_log",
    description: "Tail structured Unity log entries with monotonic sinceId cursor, level filter, text filter, and stack traces.",
    inputSchema: {
      type: "object",
      properties: {
        sinceId: { type: "number", default: 0 },
        count: { type: "number", default: 50 },
        level: { type: "string", enum: ["", "Log", "Warning", "Error", "Exception", "Assert"] },
        filter: { type: "string" },
        includeStack: { type: "boolean", default: true }
      }
    }
  },
  {
    name: "game_mods",
    description: "List loaded 7D2D mods in load order with version, author, path, and assemblies.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_harmony_patches",
    description: "Inspect active Harmony patches across all loaded mods via reflection (zero Harmony compile-time dependency).",
    inputSchema: {
      type: "object",
      properties: {
        filter: { type: "string" },
        owner: { type: "string" },
        limit: { type: "number", default: 200 }
      }
    }
  },
  {
    name: "game_xml",
    description: "List live loaded XML definitions or query a live patched XML document with optional XPath.",
    inputSchema: {
      type: "object",
      properties: {
        name: { type: "string", description: "XML config name (e.g., items, blocks, buffs)." },
        xpath: { type: "string", description: "Optional XPath expression." },
        limit: { type: "number", default: 50 }
      }
    }
  },
  {
    name: "game_xml_reload",
    description: "Hot-reload a supported XML config via XmlPatcher so mod patches are preserved (requires allowXmlReload).",
    inputSchema: {
      type: "object",
      required: ["name"],
      properties: { name: { type: "string" } }
    }
  },
  {
    name: "game_localization",
    description: "Look up a localization key or search localization entries.",
    inputSchema: {
      type: "object",
      properties: {
        key: { type: "string" },
        filter: { type: "string" },
        caseInsensitive: { type: "boolean", default: false },
        language: { type: "string" },
        limit: { type: "number", default: 100 }
      }
    }
  },
  {
    name: "game_entities",
    description: "Query nearby world entities (type, HP, distance, position, buffs).",
    inputSchema: {
      type: "object",
      properties: {
        radius: { type: "number", default: 64 },
        filter: { type: "string" },
        limit: { type: "number", default: 64 }
      }
    }
  },
  {
    name: "game_raycast",
    description: "Raycast from the local player camera returning hit block, biome, POI, GameObject, sharedMaterial, and shader.",
    inputSchema: {
      type: "object",
      properties: { distance: { type: "number", default: 128 } }
    }
  },
  {
    name: "game_block",
    description: "Inspect block metadata, light values, biome, and POI at world coordinates (x, y, z).",
    inputSchema: {
      type: "object",
      required: ["x", "y", "z"],
      properties: {
        x: { type: "number" },
        y: { type: "number" },
        z: { type: "number" }
      }
    }
  },
  {
    name: "game_scene_find",
    description: "Find Unity GameObjects by name substring and inspect components safely (sharedMaterials only; optional fields-only read).",
    inputSchema: {
      type: "object",
      properties: {
        name: { type: "string" },
        fields: { type: "boolean", default: false },
        limit: { type: "number", default: 25 }
      }
    }
  },
  {
    name: "game_player_inventory",
    description: "Read local player toolbelt and bag slots (item name, count, quality, durability, meta).",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_player_buffs",
    description: "Read local player active buffs, CVars, quests, and progression level/skill points.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_player_buff",
    description: "Add/remove a buff or set a CVar on the local player.",
    inputSchema: {
      type: "object",
      required: ["op", "name"],
      properties: {
        op: { type: "string", enum: ["add", "remove", "cvar"] },
        name: { type: "string" },
        duration: { type: "number" },
        value: { type: "number" }
      }
    }
  },
  {
    name: "game_ui",
    description: "List open XUi windows and interactive controls (buttons, simple buttons, toggles, text inputs, sprites, labels) with unique selectors.",
    inputSchema: {
      type: "object",
      properties: {
        limit: { type: "number", default: 128 },
        depth: { type: "number", default: 12 }
      }
    }
  },
  {
    name: "game_ui_click",
    description: "Click a UI control by selector or id (automatically resolves XUiC_SimpleButton child clickable).",
    inputSchema: {
      type: "object",
      properties: {
        selector: { type: "string" },
        id: { type: "string" },
        window: { type: "string" }
      }
    }
  },
  {
    name: "game_ui_input",
    description: "Set text on an XUiC_TextInput control and optionally submit.",
    inputSchema: {
      type: "object",
      required: ["text"],
      properties: {
        selector: { type: "string" },
        id: { type: "string" },
        window: { type: "string" },
        text: { type: "string" },
        submit: { type: "boolean", default: false }
      }
    }
  },
  {
    name: "game_ui_open",
    description: "Open a named GUI window via GUIWindowManager.Open.",
    inputSchema: {
      type: "object",
      required: ["window"],
      properties: {
        window: { type: "string" },
        modal: { type: "boolean", default: true }
      }
    }
  },
  {
    name: "game_ui_close",
    description: "Close a named GUI window via GUIWindowManager.Close.",
    inputSchema: {
      type: "object",
      required: ["window"],
      properties: { window: { type: "string" } }
    }
  },
  {
    name: "game_input_action",
    description: "Inject a virtual InControl action (MoveForward, Jump, Primary, Activate, Reload, etc.) with zero Harmony hooks (requires allowInput).",
    inputSchema: {
      type: "object",
      required: ["action"],
      properties: {
        action: { type: "string" },
        set: { type: "string", enum: ["auto", "local", "permanent", "gui"], default: "auto" },
        value: { type: "number", default: 1 },
        durationMs: { type: "number", default: 100 }
      }
    }
  },
  {
    name: "game_perf",
    description: "Read current frame-pacing ring metrics (Avg FPS, 1%/0.1% lows, P50/P95/P99/Max ms), GC counts, and Unity memory.",
    inputSchema: {
      type: "object",
      properties: { samples: { type: "number", default: 0 } }
    }
  },
  {
    name: "game_bench",
    description: "Measure N fresh frames after warmup and report frame-pacing percentiles, lows, GC counts, and memory.",
    inputSchema: {
      type: "object",
      properties: {
        frames: { type: "number", default: 300 },
        warmupFrames: { type: "number", default: 15 }
      }
    }
  },
  {
    name: "game_net_packages",
    description: "List registered NetPackageManager IDs and class names.",
    inputSchema: {
      type: "object",
      properties: { filter: { type: "string" } }
    }
  },
  {
    name: "game_net_stats",
    description: "Get multiplayer connection state, server info, and player ping.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_ext",
    description: "List registered third-party mod extensions or call /ext/<mod>/<action>.",
    inputSchema: {
      type: "object",
      properties: {
        mod: { type: "string" },
        action: { type: "string" },
        method: { type: "string", enum: ["GET", "POST"], default: "POST" },
        query: { type: "object" },
        body: { type: "object" }
      }
    }
  },
  {
    name: "game_disconnect",
    description: "Disconnect from the current world/server back to the main menu.",
    inputSchema: { type: "object", properties: {} }
  },
  {
    name: "game_quit",
    description: "Quit 7 Days to Die cleanly.",
    inputSchema: { type: "object", properties: {} }
  }
];

const RESOURCES = [
  { uri: "game://state", name: "Game State", description: "Live phase, player, camera, world time, and open windows.", mimeType: "application/json" },
  { uri: "game://logs", name: "Unity Logs", description: "Recent structured Unity log entries and last exception.", mimeType: "application/json" },
  { uri: "game://mods", name: "Loaded Mods", description: "Loaded 7D2D mods in load order.", mimeType: "application/json" },
  { uri: "game://harmony/patches", name: "Harmony Patches", description: "Active Harmony patches inspected via reflection.", mimeType: "application/json" }
];

const PROMPTS = [
  {
    name: "triage_mod_errors",
    description: "Diagnose mod loading or runtime errors using DevBridge logs, mod list, and Harmony patches.",
    arguments: [{ name: "modName", description: "Optional mod name filter", required: false }]
  },
  {
    name: "verify_xml_patch",
    description: "Verify that an XML modlet patch applied cleanly to live game data.",
    arguments: [
      { name: "xmlName", description: "XML config name (e.g., items, blocks, buffs)", required: true },
      { name: "xpath", description: "XPath query to verify", required: true }
    ]
  },
  {
    name: "compare_visual_capture",
    description: "Capture a before/after visual sequence with guaranteed cleanup commands and ROI stats.",
    arguments: [
      { name: "toggleCommand", description: "Console command used to toggle visual state", required: true },
      { name: "restoreCommand", description: "Console command guaranteed to restore state", required: true }
    ]
  }
];

async function callTool(name, args = {}) {
  switch (name) {
    case "game_launch": {
      if (!args.allowMultiple && isGameProcessRunning()) {
        return { ok: false, error: "game_already_running", detail: "Pass allowMultiple: true to override." };
      }
      const exe = args.exe || detectGameExecutable();
      if (!exe || !fs.existsSync(exe)) {
        return { ok: false, error: "game_exe_not_found", detail: "Set DEVBRIDGE_GAME_EXE or pass exe." };
      }
      const port = Number(args.port || process.env.DEVBRIDGE_PORT || DEFAULT_PORT);
      const logFile = args.logFile || path.join(getDefaultDataDir(), `player_${Date.now()}.log`);
      fs.mkdirSync(path.dirname(logFile), { recursive: true });

      const launchArgs = ["-eac-disabled", "-logfile", logFile];
      if (args.windowed) launchArgs.push("-popupwindow");
      if (args.width && args.height) launchArgs.push("-screen-width", String(args.width), "-screen-height", String(args.height));
      if (Array.isArray(args.extraArgs)) launchArgs.push(...args.extraArgs);

      const child = spawn(exe, launchArgs, {
        detached: true,
        stdio: "ignore",
        env: { ...process.env, DEVBRIDGE_ENABLED: "1", DEVBRIDGE_PORT: String(port) }
      });
      child.unref();
      return { ok: true, pid: child.pid, exe, port, logFile, args: launchArgs };
    }
    case "game_health": return await apiGet("/health", 10000);
    case "game_state": return await apiGet("/state", 15000);
    case "game_wait_phase": {
      const targets = new Set((args.phases || []).map((p) => String(p).toLowerCase()));
      const timeoutMs = Number(args.timeoutSec ?? 120) * 1000;
      const deadline = Date.now() + Math.max(0, timeoutMs);
      let last = null;
      do {
        try {
          last = await apiGet("/state", 10000);
          if (last && last.ok !== false && targets.has(String(last.phase || "").toLowerCase())) {
            return last;
          }
        } catch (err) {
          last = { ok: false, waiting: String(err.message || err) };
        }
        if (Date.now() >= deadline) break;
        await new Promise((r) => setTimeout(r, 1500));
      } while (Date.now() < deadline);
      return { ok: false, error: "wait_phase_timeout", last };
    }
    case "game_continue": return await apiPost("/continue", {});
    case "game_connect": {
      const omitPassword = Boolean(args.omitPassword);
      const pwVar = args.passwordEnv || "DEVBRIDGE_SERVER_PASSWORD";
      const password = omitPassword ? "" : (process.env[pwVar] || "");
      return await apiPost("/connect", { ip: args.ip || "127.0.0.1", port: args.port || 26900, password });
    }
    case "game_spawn": return await apiPost("/spawn", { method: args.method || "default" });
    case "game_cmd": return await apiPost("/cmd", { cmd: args.cmd });
    case "game_teleport": return await apiPost("/teleport", args);
    case "game_look": return await apiPost("/look", args);
    case "game_move": return await apiPost("/move", args);
    case "game_capture": return await apiPost("/capture", args, 30000);
    case "game_sequence": return await apiPost("/sequence", args, 65000);
    case "game_wait": return await apiPost("/wait", args, 35000);
    case "game_job": return await apiGet(`/job/${encodeURIComponent(args.id || "")}`, 10000);
    case "game_log": return await apiGet(`/log${buildQuery(args)}`, 15000);
    case "game_mods": return await apiGet("/mods", 15000);
    case "game_harmony_patches": return await apiGet(`/harmony/patches${buildQuery(args)}`, 20000);
    case "game_xml": return await apiGet(`/xml${buildQuery(args)}`, 25000);
    case "game_xml_reload": return await apiPost("/xml/reload", { name: args.name }, 35000);
    case "game_localization": return await apiGet(`/localization${buildQuery(args)}`, 15000);
    case "game_entities": return await apiGet(`/entities${buildQuery(args)}`, 15000);
    case "game_raycast": return await apiGet(`/raycast${buildQuery(args)}`, 15000);
    case "game_block": return await apiGet(`/block${buildQuery(args)}`, 15000);
    case "game_scene_find": return await apiGet(`/scene/find${buildQuery(args)}`, 20000);
    case "game_player_inventory": return await apiGet("/player/inventory", 15000);
    case "game_player_buffs": return await apiGet("/player/buffs", 15000);
    case "game_player_buff": return await apiPost("/player/buff", args);
    case "game_ui": return await apiGet(`/ui${buildQuery(args)}`, 15000);
    case "game_ui_click": return await apiPost("/ui/click", args);
    case "game_ui_input": return await apiPost("/ui/input", args);
    case "game_ui_open": return await apiPost("/ui/open", args);
    case "game_ui_close": return await apiPost("/ui/close", args);
    case "game_input_action": return await apiPost("/input/action", args);
    case "game_perf": return await apiGet(`/perf${buildQuery(args)}`, 15000);
    case "game_bench": return await apiPost("/bench", args, 65000);
    case "game_net_packages": return await apiGet(`/net/packages${buildQuery(args)}`, 15000);
    case "game_net_stats": return await apiGet("/net/stats", 15000);
    case "game_ext": {
      if (!args.mod || !args.action) return await apiGet("/ext", 10000);
      const method = String(args.method || "POST").toUpperCase();
      const target = `/ext/${encodeURIComponent(args.mod)}/${encodeURIComponent(args.action)}${buildQuery(args.query)}`;
      return method === "GET" ? await apiGet(target, 20000) : await apiPost(target, args.body || {}, 20000);
    }
    case "game_disconnect": return await apiPost("/disconnect", {});
    case "game_quit": return await apiPost("/quit", {});
    default: throw new Error(`Unknown tool: ${name}`);
  }
}

async function readResource(uri) {
  switch (uri) {
    case "game://state": return await apiGet("/state", 15000);
    case "game://logs": return await apiGet("/log?count=200&includeStack=true", 15000);
    case "game://mods": return await apiGet("/mods", 15000);
    case "game://harmony/patches": return await apiGet("/harmony/patches?limit=500", 20000);
    default: throw new Error(`Unknown resource: ${uri}`);
  }
}

function getPrompt(name, args = {}) {
  switch (name) {
    case "triage_mod_errors":
      return {
        description: "Triage mod loading or runtime errors",
        messages: [
          {
            role: "user",
            content: {
              type: "text",
              text: `Call game_log (level="Exception" and level="Error", includeStack=true), game_mods, and game_harmony_patches${args.modName ? ` filtered to "${args.modName}"` : ""}. Summarize root causes, conflicting patch owners, and next fix steps.`
            }
          }
        ]
      };
    case "verify_xml_patch":
      return {
        description: "Verify live patched XML",
        messages: [
          {
            role: "user",
            content: {
              type: "text",
              text: `Call game_xml with name="${args.xmlName || "items"}" and xpath="${args.xpath || "/items/item"}". Confirm whether the expected modlet edits are present in the live patched XML document.`
            }
          }
        ]
      };
    case "compare_visual_capture":
      return {
        description: "Capture before/after screenshots with guaranteed cleanup",
        messages: [
          {
            role: "user",
            content: {
              type: "text",
              text: `Use game_sequence to capture a before shot, run "${args.toggleCommand || ""}", wait 4 frames, capture an after shot, and include cleanup=["${args.restoreCommand || ""}"]. Compare ROI stats and inspect both captures.`
            }
          }
        ]
      };
    default:
      throw new Error(`Unknown prompt: ${name}`);
  }
}

function sendMessage(msg) {
  const json = JSON.stringify(msg);
  if (responseFraming === "content-length") {
    const byteLen = Buffer.byteLength(json, "utf8");
    process.stdout.write(`Content-Length: ${byteLen}\r\n\r\n${json}`);
  } else {
    process.stdout.write(json + "\n");
  }
}

async function handleMessage(msg) {
  if (!msg || typeof msg !== "object") return;
  const { id, method, params } = msg;

  if (method === "initialize") {
    sendMessage({
      jsonrpc: "2.0",
      id,
      result: {
        protocolVersion: PROTOCOL_VERSION,
        capabilities: {
          tools: {},
          resources: {},
          prompts: {}
        },
        serverInfo: { name: "devbridge", version: VERSION }
      }
    });
    return;
  }

  if (method === "notifications/initialized") return;

  if (method === "ping") {
    sendMessage({ jsonrpc: "2.0", id, result: {} });
    return;
  }

  if (method === "tools/list") {
    sendMessage({ jsonrpc: "2.0", id, result: { tools: TOOLS } });
    return;
  }

  if (method === "tools/call") {
    try {
      const data = await callTool(params?.name, params?.arguments || {});
      const content = [];
      if (params?.name === "game_capture" && data && data.base64 && data.mimeType) {
        const { base64, mimeType, ...meta } = data;
        content.push({ type: "image", data: base64, mimeType });
        content.push({ type: "text", text: JSON.stringify(meta, null, 2) });
      } else {
        content.push({ type: "text", text: JSON.stringify(data, null, 2) });
      }
      sendMessage({
        jsonrpc: "2.0",
        id,
        result: {
          content,
          isError: Boolean(data && data.ok === false)
        }
      });
    } catch (err) {
      sendMessage({
        jsonrpc: "2.0",
        id,
        result: {
          content: [{ type: "text", text: JSON.stringify({ ok: false, error: String(err.message || err) }) }],
          isError: true
        }
      });
    }
    return;
  }

  if (method === "resources/list") {
    sendMessage({ jsonrpc: "2.0", id, result: { resources: RESOURCES } });
    return;
  }

  if (method === "resources/read") {
    try {
      const data = await readResource(params?.uri);
      sendMessage({
        jsonrpc: "2.0",
        id,
        result: {
          contents: [
            {
              uri: params?.uri,
              mimeType: "application/json",
              text: JSON.stringify(data, null, 2)
            }
          ]
        }
      });
    } catch (err) {
      sendMessage({ jsonrpc: "2.0", id, error: { code: -32002, message: String(err.message || err) } });
    }
    return;
  }

  if (method === "prompts/list") {
    sendMessage({ jsonrpc: "2.0", id, result: { prompts: PROMPTS } });
    return;
  }

  if (method === "prompts/get") {
    try {
      const prompt = getPrompt(params?.name, params?.arguments || {});
      sendMessage({ jsonrpc: "2.0", id, result: prompt });
    } catch (err) {
      sendMessage({ jsonrpc: "2.0", id, error: { code: -32602, message: String(err.message || err) } });
    }
    return;
  }

  if (id !== undefined) {
    sendMessage({ jsonrpc: "2.0", id, error: { code: -32601, message: `Method not found: ${method}` } });
  }
}

// Dual-framing stdio parser: automatically handles Content-Length and newline-delimited JSON.
let buffer = Buffer.alloc(0);

function pumpInput() {
  while (buffer.length > 0) {
    // Trim leading CRLF/LF between frames.
    let start = 0;
    while (start < buffer.length && (buffer[start] === 0x0d || buffer[start] === 0x0a)) start++;
    if (start > 0) buffer = buffer.subarray(start);
    if (buffer.length === 0) return;

    const preview = buffer.subarray(0, Math.min(buffer.length, 32)).toString("ascii");
    if (/^content-length:/i.test(preview)) {
      responseFraming = "content-length";
      const sepIdx = buffer.indexOf("\r\n\r\n");
      const sepLen = sepIdx >= 0 ? 4 : 2;
      const headerEnd = sepIdx >= 0 ? sepIdx : buffer.indexOf("\n\n");
      if (headerEnd < 0) return;

      const headerStr = buffer.subarray(0, headerEnd).toString("ascii");
      const match = /content-length:\s*(\d+)/i.exec(headerStr);
      if (!match) {
        process.stderr.write("Invalid Content-Length header\n");
        buffer = buffer.subarray(headerEnd + sepLen);
        continue;
      }
      const length = Number(match[1]);
      const msgStart = headerEnd + sepLen;
      if (buffer.length < msgStart + length) return;

      const payload = buffer.subarray(msgStart, msgStart + length).toString("utf8");
      buffer = buffer.subarray(msgStart + length);
      dispatchJson(payload);
    } else {
      const nlIdx = buffer.indexOf("\n");
      if (nlIdx < 0) return;
      responseFraming = "newline";
      const line = buffer.subarray(0, nlIdx).toString("utf8").trim();
      buffer = buffer.subarray(nlIdx + 1);
      if (!line) continue;
      dispatchJson(line);
    }
  }
}

function dispatchJson(text) {
  let parsed;
  try {
    parsed = JSON.parse(text);
  } catch (err) {
    process.stderr.write("JSON parse error: " + String(err.message || err) + "\n");
    return;
  }
  handleMessage(parsed).catch((err) => {
    process.stderr.write("Handler error: " + String(err && err.stack ? err.stack : err) + "\n");
  });
}

// Only bind stdin when invoked directly as a CLI script.
if (import.meta.url === `file:///${process.argv[1].replace(/\\/g, "/")}` || process.argv[1]?.endsWith("devbridge-mcp.mjs")) {
  process.stdin.on("data", (chunk) => {
    buffer = Buffer.concat([buffer, chunk]);
    pumpInput();
  });
}
