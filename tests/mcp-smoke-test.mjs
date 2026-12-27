// End-to-end test of the devbridge-mcp binary against a mock DevBridge HTTP server.
// Usage: cargo build --release --manifest-path mcp-rs/Cargo.toml && node tests/mcp-smoke-test.mjs
// Set DEVBRIDGE_MCP_BIN to test a binary somewhere else.
import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { setTimeout as sleep } from "node:timers/promises";
import { fileURLToPath } from "node:url";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const EXE = process.platform === "win32" ? ".exe" : "";
const BIN = process.env.DEVBRIDGE_MCP_BIN || path.join(ROOT, "mcp-rs", "target", "release", `devbridge-mcp${EXE}`);
const VERSION = /<Version value="([^"]+)"/.exec(fs.readFileSync(path.join(ROOT, "mod", "ModInfo.xml"), "utf8"))[1];
const PNG = "iVBORw0KGgo=";
const tmp = fs.mkdtempSync(path.join(os.tmpdir(), "devbridge_mcp_test_"));

/** A mock game. `requests` records what it was sent. */
async function startGame(name, sessionsDir) {
  const requests = [];
  const server = http.createServer(async (req, res) => {
    let body = "";
    for await (const chunk of req) body += chunk;
    const entry = { method: req.method, url: req.url, headers: req.headers, body: body ? JSON.parse(body) : null, aborted: false };
    requests.push(entry);
    res.on("close", () => { entry.aborted = !res.writableEnded; });
    const json = (value) => {
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify(value));
    };
    switch (req.url.split("?")[0]) {
      case "/health": return json({ ok: true, name });
      case "/state": return json({ ok: true, phase: "main_menu" });
      case "/mods":
        res.writeHead(500, { "Content-Type": "text/plain" });
        return res.end("not json");
      case "/capture": return json({ ok: true, width: 1, mimeType: "image/png", base64: PNG });
      case "/sequence":
        return json({ ok: true, steps: [1, 2].map((step) => ({ step, capture: { mimeType: "image/png", base64: PNG } })) });
      case "/connect": return json({ ok: true, hasPassword: Boolean(entry.body.password) });
      case "/teleport": await sleep(200); return json({ ok: true });
      case "/wait": await sleep(4000); return json({ ok: true });
      default: return json({ ok: true, url: req.url });
    }
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  const { port } = server.address();
  const token = `token_${name}`;
  fs.writeFileSync(path.join(sessionsDir, `${port}.json`),
    JSON.stringify({ port, token, pid: process.pid, instanceId: name, version: VERSION }));
  return { port, token, requests, last: (url) => requests.findLast((r) => r.url === url), stop: () => { server.closeAllConnections(); server.close(); } };
}

class Client {
  constructor(env) {
    this.child = spawn(BIN, [], { env: { ...process.env, DEVBRIDGE_PORT: "", DEVBRIDGE_TOKEN: "", ...env }, stdio: ["pipe", "pipe", "inherit"] });
    this.exited = new Promise((resolve) => this.child.on("exit", resolve));
    this.responses = new Map();
    this.waiters = new Map();
    this.nextId = 1;
    let buffer = "";
    this.child.stdout.setEncoding("utf8").on("data", (chunk) => {
      buffer += chunk;
      const lines = buffer.split("\n");
      buffer = lines.pop();
      for (const line of lines.filter(Boolean)) {
        const msg = JSON.parse(line);
        this.responses.set(msg.id, msg);
        this.waiters.get(msg.id)?.(msg);
      }
    });
  }
  send(msg) { this.child.stdin.write(JSON.stringify({ jsonrpc: "2.0", ...msg }) + "\n"); }
  request(method, params = {}, id = this.nextId++) {
    const reply = new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`no reply to ${method}`)), 10_000);
      this.waiters.set(id, (msg) => { clearTimeout(timer); resolve(msg); });
    });
    this.send({ id, method, params });
    return reply;
  }
  async initialize(protocolVersion = "2025-06-18") {
    const reply = await this.request("initialize", { protocolVersion, capabilities: {}, clientInfo: { name: "test", version: "1" } });
    this.send({ method: "notifications/initialized" });
    return reply.result;
  }
  async raw(name, args = {}) { return (await this.request("tools/call", { name, arguments: args })).result; }
  async call(name, args) { return JSON.parse((await this.raw(name, args)).content.at(-1).text); }
  async close() { this.child.stdin.end(); return this.exited; }
}

async function withClient(env, run) {
  const client = new Client(env);
  try {
    await run(client);
  } finally {
    client.child.kill();
  }
}

const sessions = path.join(tmp, "sessions");
fs.mkdirSync(sessions);
const baseEnv = { DEVBRIDGE_SESSIONS_DIR: sessions, DEVBRIDGE_DATA_DIR: path.join(tmp, "data") };
const alpha = await startGame("alpha", sessions);
let beta;

const tests = {
  async "handshake, catalog and clean exit"() {
    await withClient(baseEnv, async (c) => {
      const init = await c.initialize();
      assert.equal(init.protocolVersion, "2025-06-18");
      assert.deepEqual({ name: init.serverInfo.name, version: init.serverInfo.version }, { name: "devbridge", version: VERSION });
      assert.ok(init.capabilities.tools && init.capabilities.resources && init.capabilities.prompts);
      const { tools } = (await c.request("tools/list")).result;
      assert.equal(tools.length, 41);
      assert.ok(tools.every((t) => t.inputSchema.type === "object" && (t.name === "game_launch") !== ("instance" in t.inputSchema.properties)));
      const { resources } = (await c.request("resources/list")).result;
      assert.equal(resources.length, 4);
      const { prompts } = (await c.request("prompts/list")).result;
      assert.equal(prompts.length, 3);
      for (const { name } of prompts) assert.ok((await c.request("prompts/get", { name, arguments: {} })).result.messages.length);
      const read = await c.request("resources/read", { uri: "game://state" });
      assert.equal(JSON.parse(read.result.contents[0].text).phase, "main_menu");
      assert.ok((await c.request("resources/read", { uri: "game://nope" })).error);
      assert.ok((await c.request("tools/call", { name: "nope", arguments: {} })).error);
      assert.equal(await c.close(), 0);
    });
  },

  async "2026-07-28 clients work without initialize"() {
    await withClient(baseEnv, async (c) => {
      const _meta = {
        "io.modelcontextprotocol/protocolVersion": "2026-07-28",
        "io.modelcontextprotocol/clientInfo": { name: "test", version: "1" },
        "io.modelcontextprotocol/clientCapabilities": {}
      };
      const discovered = await c.request("server/discover", { _meta });
      assert.ok(discovered.result.supportedVersions.includes("2026-07-28"), JSON.stringify(discovered));
      const reply = await c.request("tools/call", { name: "game_health", arguments: {}, _meta });
      assert.equal(reply.result.resultType, "complete");
      assert.equal(JSON.parse(reply.result.content[0].text).ok, true);
    });
  },

  async "requests, errors and images"() {
    await withClient(baseEnv, async (c) => {
      await c.initialize();
      assert.equal((await c.call("game_health")).ok, true);
      const { headers } = alpha.last("/health");
      assert.equal(headers.authorization, `Bearer ${alpha.token}`);
      assert.equal(headers.origin, undefined);

      const mods = await c.raw("game_mods");
      assert.equal(mods.isError, true);
      assert.equal(JSON.parse(mods.content[0].text).error, "non_json_response");

      const image = { type: "image", data: PNG, mimeType: "image/png" };
      const capture = await c.raw("game_capture", { returnBase64: true });
      assert.deepEqual(capture.content[0], image);
      const sequence = await c.raw("game_sequence", { steps: [{}, {}] });
      assert.deepEqual(sequence.content.slice(0, 2), [image, image]);
      assert.ok(!sequence.content[2].text.includes(PNG));

      assert.equal((await c.call("game_block", { x: 10.5, y: 60.0, z: -3 })).url, "/block?x=10.5&y=60&z=-3");
    });
  },

  async "a long wait blocks nothing and can be cancelled"() {
    await withClient(baseEnv, async (c) => {
      await c.initialize();
      const wait = c.request("tools/call", { name: "game_wait_phase", arguments: { phases: ["in_world"], timeoutSec: 3 } });
      c.request("tools/call", { name: "game_wait", arguments: { frames: 1 } }, "slow").catch(() => {});
      const started = Date.now();
      await c.request("ping");
      assert.equal((await c.call("game_health")).ok, true);
      assert.ok(Date.now() - started < 1000, "blocked behind a wait");
      c.send({ method: "notifications/cancelled", params: { requestId: "slow" } });
      await sleep(300);
      assert.equal(alpha.last("/wait").aborted, true);
      const result = JSON.parse((await wait).result.content[0].text);
      assert.equal(result.error, "wait_phase_timeout");
      assert.equal(result.last.phase, "main_menu");
      // Used to crash the process.
      c.request("tools/call", { name: "game_wait_phase", arguments: { phases: ["in_world"], timeoutSec: 1e20 } }).catch(() => {});
      await sleep(100);
      assert.equal((await c.call("game_health")).ok, true);
    });
  },

  async "actions sent together reach the game in order"() {
    await withClient(baseEnv, async (c) => {
      await c.initialize();
      const before = alpha.requests.length;
      await Promise.all([1, 2, 3].map((x) => c.call("game_teleport", { x })).concat(c.call("game_capture")));
      const seen = alpha.requests.slice(before);
      assert.deepEqual(seen.map((r) => r.body.x ?? r.url), [1, 2, 3, "/capture"]);
    });
  },

  async "game_connect sends only DEVBRIDGE_SERVER_PASSWORD"() {
    await withClient({ ...baseEnv, DEVBRIDGE_SERVER_PASSWORD: "server_pw", OTHER_SECRET: "leak" }, async (c) => {
      await c.initialize();
      await c.call("game_connect", { omitPassword: true });
      assert.equal(alpha.last("/connect").body.password, "");
      await c.call("game_connect", { ip: "1.2.3.4" });
      assert.deepEqual(alpha.last("/connect").body, { ip: "1.2.3.4", port: 26900, password: "server_pw" });
      const count = alpha.requests.length;
      assert.equal((await c.call("game_connect", { passwordEnv: "OTHER_SECRET" })).error, "password_env_not_allowed");
      assert.equal(alpha.requests.length, count);
    });
  },

  async "several games: instance picks one"() {
    beta = await startGame("beta", sessions);
    await withClient(baseEnv, async (c) => {
      await c.initialize();
      const ambiguous = await c.call("game_health");
      assert.equal(ambiguous.error, "multiple_live_instances");
      assert.deepEqual(ambiguous.instances.map((i) => i.instance).sort(), [alpha.port, beta.port].sort());
      assert.equal((await c.call("game_health", { instance: beta.port })).name, "beta");
      assert.equal((await c.call("game_health", { instance: String(alpha.port) })).name, "alpha");
      assert.equal((await c.call("game_health", { instance: "beta" })).name, "beta");
      assert.equal((await c.call("game_health", { instance: 1 })).error, "instance_not_found");
      await c.call("game_teleport", { instance: beta.port, x: 1 });
      assert.deepEqual(beta.last("/teleport").body, { x: 1 });
    });
    await withClient({ ...baseEnv, DEVBRIDGE_PORT: String(alpha.port), DEVBRIDGE_TOKEN: "pinned" }, async (c) => {
      await c.initialize();
      assert.equal((await c.call("game_health")).name, "alpha");
      assert.equal(alpha.last("/health").headers.authorization, "Bearer pinned");
      assert.equal((await c.call("game_health", { instance: beta.port })).name, "beta");
      assert.equal(beta.last("/health").headers.authorization, `Bearer ${beta.token}`);
    });
  },

  async "game_launch starts only the configured game"() {
    if (process.platform === "win32") return "skipped on Windows (needs a shell script as the fake game)";
    const game = path.join(tmp, "game.sh");
    const evil = path.join(tmp, "evil.sh");
    const report = path.join(tmp, "report");
    fs.writeFileSync(game, `#!/bin/sh\necho "$DEVBRIDGE_PORT|$DEVBRIDGE_ENABLED|$DEVBRIDGE_SERVER_PASSWORD|$*" > "${report}.tmp"\nmv "${report}.tmp" "${report}"\nexec sleep 1\n`, { mode: 0o755 });
    fs.writeFileSync(evil, `#!/bin/sh\ntouch "${tmp}/evil-ran"\n`, { mode: 0o755 });
    const env = { ...baseEnv, DEVBRIDGE_GAME_EXE: game, DEVBRIDGE_ENABLED: "", DEVBRIDGE_SERVER_PASSWORD: "pw", DEVBRIDGE_LAUNCH_ARGS: "-userarg", DEVBRIDGE_PORT: String(alpha.port) };
    await withClient(env, async (c) => {
      await c.initialize();
      assert.equal((await c.call("game_launch", { exe: evil })).error, "exe_not_allowed");
      assert.equal((await c.call("game_launch", { extraArgs: ["-logfile", "/tmp/x"] })).error, "extra_arg_not_allowed");
      assert.equal((await c.call("game_launch", { logFile: "/tmp/x.log" })).error, "log_file_not_allowed");
      assert.equal((await c.call("game_launch", { port: alpha.port })).error, "port_in_use");
      assert.ok(!fs.existsSync(report) && !fs.existsSync(path.join(tmp, "evil-ran")));

      const first = await c.call("game_launch", { logFile: "run.log", extraArgs: ["-monitor", "2"], width: 800, height: 600 });
      assert.equal(first.ok, true, JSON.stringify(first));
      assert.notEqual(first.port, alpha.port);
      assert.equal((await c.call("game_launch")).error, "game_already_running");
      const second = await c.call("game_launch", { allowMultiple: true });
      assert.ok(second.ok && second.port !== first.port);
      await sleep(300);
      assert.ok(fs.existsSync(report));

      // Once the games exit, launching works again (they used to linger as zombies on Linux).
      await sleep(1200);
      fs.rmSync(report);
      const third = await c.call("game_launch", { logFile: "run.log", extraArgs: ["-monitor", "2"] });
      assert.equal(third.ok, true, JSON.stringify(third));
      await sleep(300);
      const logFile = path.join(tmp, "data", "run.log");
      assert.equal(fs.readFileSync(report, "utf8").trim(), `${third.port}|||-eac-disabled -logfile ${logFile} -monitor 2 -userarg`);
      await c.close();
      process.kill(third.pid, 0); // The game outlives the MCP server.
    });

    if (process.platform !== "linux") return;
    await sleep(1000);
    for (const [argv0, blocked] of [["/x/7DaysToDieServer.x86_64", false], ["/x/7DaysToDie.x86_64", true]]) {
      const other = spawn("sleep", ["5"], { argv0, stdio: "ignore" });
      await sleep(100);
      await withClient(env, async (c) => {
        await c.initialize();
        assert.equal((await c.call("game_launch")).error, blocked ? "game_already_running" : undefined, argv0);
      });
      other.kill();
    }
  }
};

let failed = 0;
try {
  if (!fs.existsSync(BIN)) throw new Error(`${BIN} not found. Run: cargo build --release --manifest-path mcp-rs/Cargo.toml`);
  for (const [name, run] of Object.entries(tests)) {
    try {
      const note = await run();
      console.log(`[OK] ${name}${note ? `: ${note}` : ""}`);
    } catch (err) {
      failed++;
      console.error(`[FAIL] ${name}\n`, err);
    }
  }
} finally {
  alpha.stop();
  beta?.stop();
  fs.rmSync(tmp, { recursive: true, force: true });
}
console.log(failed ? `mcp-smoke-test: ${failed} FAILED` : "mcp-smoke-test: ALL PASSED");
process.exit(failed ? 1 : 0);
