import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import fs from "node:fs";
import http from "node:http";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const MCP_PATH = path.resolve(__dirname, "..", "mcp", "devbridge-mcp.mjs");

function startMockServer(handler) {
  return new Promise((resolve) => {
    const server = http.createServer(handler);
    server.listen(0, "127.0.0.1", () => {
      const addr = server.address();
      resolve({ server, port: addr.port });
    });
  });
}

function runMcpClient(env, messages, useContentLength) {
  return new Promise((resolve, reject) => {
    const mcpBin = process.env.DEVBRIDGE_MCP_BIN;
    const cmd = mcpBin || process.execPath;
    const args = mcpBin ? [] : [MCP_PATH];
    const child = spawn(cmd, args, {
      env: { ...process.env, ...env },
      stdio: ["pipe", "pipe", "pipe"]
    });
    let outBuf = Buffer.alloc(0);
    let errText = "";
    const responses = [];

    function parseOut() {
      while (outBuf.length > 0) {
        if (useContentLength) {
          const sep = outBuf.indexOf("\r\n\r\n");
          if (sep < 0) return;
          const hdr = outBuf.subarray(0, sep).toString("ascii");
          const m = /Content-Length:\s*(\d+)/i.exec(hdr);
          if (!m) return;
          const len = Number(m[1]);
          if (outBuf.length < sep + 4 + len) return;
          const body = outBuf.subarray(sep + 4, sep + 4 + len).toString("utf8");
          outBuf = outBuf.subarray(sep + 4 + len);
          responses.push(JSON.parse(body));
        } else {
          const nl = outBuf.indexOf("\n");
          if (nl < 0) return;
          const line = outBuf.subarray(0, nl).toString("utf8").trim();
          outBuf = outBuf.subarray(nl + 1);
          if (line) responses.push(JSON.parse(line));
        }
      }
    }

    child.stdout.on("data", (chunk) => {
      outBuf = Buffer.concat([outBuf, chunk]);
      parseOut();
    });
    child.stderr.on("data", (chunk) => { errText += chunk.toString("utf8"); });
    child.on("error", reject);

    for (const msg of messages) {
      const json = JSON.stringify(msg);
      if (useContentLength) {
        child.stdin.write(`Content-Length: ${Buffer.byteLength(json, "utf8")}\r\n\r\n${json}`);
      } else {
        child.stdin.write(json + "\n");
      }
    }

    setTimeout(() => {
      child.stdin.end();
      setTimeout(() => {
        child.kill();
        resolve({ responses, errText });
      }, 150);
    }, 500);
  });
}

async function main() {
  const tmpSessions = fs.mkdtempSync(path.join(os.tmpdir(), "devbridge_mcp_test_"));
  const testToken = "test_secret_token_abc123";
  let lastAuth = null;
  let lastOrigin = null;
  let lastConnectBody = null;

  const { server, port } = await startMockServer((req, res) => {
    lastAuth = req.headers.authorization || null;
    lastOrigin = req.headers.origin || null;

    if (req.url === "/health") {
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ ok: true, version: "1.0.0", port }));
      return;
    }
    if (req.url === "/state") {
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ ok: true, phase: "main_menu" }));
      return;
    }
    if (req.url === "/mods") {
      res.writeHead(500, { "Content-Type": "text/plain" });
      res.end("not json");
      return;
    }
    if (req.url === "/capture") {
      res.writeHead(200, { "Content-Type": "application/json" });
      res.end(JSON.stringify({ ok: true, width: 1, height: 1, format: "png", mimeType: "image/png", base64: "iVBORw0KGgo=" }));
      return;
    }
    if (req.url === "/connect") {
      let body = "";
      req.on("data", (c) => { body += c; });
      req.on("end", () => {
        lastConnectBody = JSON.parse(body);
        res.writeHead(200, { "Content-Type": "application/json" });
        res.end(JSON.stringify({ ok: true, hasPassword: Boolean(lastConnectBody.password) }));
      });
      return;
    }
    res.writeHead(404, { "Content-Type": "application/json" });
    res.end(JSON.stringify({ ok: false, error: "not_found" }));
  });

  try {
    // Write single live session file.
    fs.writeFileSync(path.join(tmpSessions, `${port}.json`), JSON.stringify({
      port,
      token: testToken,
      pid: process.pid,
      instanceId: "inst1",
      version: "1.0.0"
    }));

    // 1. Test newline-delimited framing + auto session discovery + capabilities + image block + omitPassword + non-JSON handling.
    const nlRes = await runMcpClient(
      { DEVBRIDGE_SESSIONS_DIR: tmpSessions, DEVBRIDGE_SERVER_PASSWORD: "should_not_be_sent_when_omitted" },
      [
        { jsonrpc: "2.0", id: 1, method: "initialize", params: {} },
        { jsonrpc: "2.0", id: 2, method: "tools/call", params: { name: "game_health", arguments: {} } },
        { jsonrpc: "2.0", id: 3, method: "tools/call", params: { name: "game_wait_phase", arguments: { phases: ["in_world"], timeoutSec: 0 } } },
        { jsonrpc: "2.0", id: 4, method: "tools/call", params: { name: "game_mods", arguments: {} } },
        { jsonrpc: "2.0", id: 5, method: "tools/call", params: { name: "game_capture", arguments: { returnBase64: true } } },
        { jsonrpc: "2.0", id: 6, method: "tools/call", params: { name: "game_connect", arguments: { omitPassword: true } } },
        { jsonrpc: "2.0", id: 7, method: "resources/list", params: {} },
        { jsonrpc: "2.0", id: 8, method: "prompts/list", params: {} }
      ],
      false
    );

    const byId = new Map(nlRes.responses.map((r) => [r.id, r]));
    assert.equal(byId.get(1).result.serverInfo.name, "devbridge");
    assert.equal(byId.get(1).result.serverInfo.version, "1.0.0");
    assert.ok(byId.get(1).result.capabilities.tools);
    assert.ok(byId.get(1).result.capabilities.resources);
    assert.ok(byId.get(1).result.capabilities.prompts);

    assert.equal(JSON.parse(byId.get(2).result.content[0].text).ok, true);
    assert.equal(lastAuth, `Bearer ${testToken}`);
    assert.equal(lastOrigin, null);

    const waitData = JSON.parse(byId.get(3).result.content[0].text);
    assert.equal(waitData.error, "wait_phase_timeout");
    assert.equal(waitData.last.phase, "main_menu");

    const modsData = JSON.parse(byId.get(4).result.content[0].text);
    assert.equal(modsData.error, "non_json_response");
    assert.equal(byId.get(4).result.isError, true);

    assert.equal(byId.get(5).result.content[0].type, "image");
    assert.equal(byId.get(5).result.content[0].mimeType, "image/png");

    assert.equal(lastConnectBody.password, "");
    assert.equal(byId.get(7).result.resources.length, 4);
    assert.equal(byId.get(8).result.prompts.length, 3);

    // 2. Test Content-Length framing.
    const clRes = await runMcpClient(
      { DEVBRIDGE_SESSIONS_DIR: tmpSessions },
      [
        { jsonrpc: "2.0", id: 10, method: "initialize", params: {} },
        { jsonrpc: "2.0", id: 11, method: "tools/call", params: { name: "game_health", arguments: {} } }
      ],
      true
    );
    assert.equal(clRes.responses.length, 2);
    assert.equal(clRes.responses[0].result.serverInfo.version, "1.0.0");
    assert.equal(JSON.parse(clRes.responses[1].result.content[0].text).ok, true);

    // 3. Test multi-instance disambiguation error.
    fs.writeFileSync(path.join(tmpSessions, `${port + 1}.json`), JSON.stringify({
      port: port + 1,
      token: "other_token",
      pid: process.pid,
      instanceId: "inst2",
      version: "1.0.0"
    }));
    const multiRes = await runMcpClient(
      { DEVBRIDGE_SESSIONS_DIR: tmpSessions },
      [{ jsonrpc: "2.0", id: 20, method: "tools/call", params: { name: "game_health", arguments: {} } }],
      false
    );
    const multiData = JSON.parse(multiRes.responses[0].result.content[0].text);
    assert.equal(multiData.error, "multiple_live_instances");
    assert.equal(multiData.instances.length, 2);

    console.log("mcp-smoke-test: ALL PASSED");
  } finally {
    server.close();
    fs.rmSync(tmpSessions, { recursive: true, force: true });
  }
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
