# DevBridge MCP Server

Standalone stdio MCP server wrapping the local `DevBridge` HTTP API.

- **Native binary (recommended):** `devbridge-mcp.exe` (Windows) / `devbridge-mcp` (Linux), built from `mcp-rs/` in Rust. No Node.js or other runtime required.
- **Script fallback:** `devbridge-mcp.mjs` (zero-dependency Node.js 18+ script).

Your AI client launches `devbridge-mcp` automatically in the background and discovers all tools, resources, and prompts over the MCP handshake. You do not need to run it manually.

## Automatic Session Discovery
DevBridge generates a fresh random bearer token on every launch and writes it to a user-only session file:
- Windows: `%LOCALAPPDATA%\DevBridge\sessions\<port>.json`
- Linux/macOS: `~/.local/share/devbridge/sessions/<port>.json`

`devbridge-mcp` automatically reads the matching live session file and sends `Authorization: Bearer <token>` on every request. Set `DEVBRIDGE_PORT` when running multiple game instances.

## Client Configuration Examples

### Claude Code
```bash
claude mcp add devbridge -- "C:\path\to\DevBridge\mcp\devbridge-mcp.exe"
```

### Codex
```bash
codex mcp add devbridge -- "C:\path\to\DevBridge\mcp\devbridge-mcp.exe"
```

### Antigravity / Cursor / VS Code (`mcp.json`)
```json
{
  "mcpServers": {
    "devbridge": {
      "command": "C:/path/to/DevBridge/mcp/devbridge-mcp.exe"
    }
  }
}
```

### Claude Desktop (`claude_desktop_config.json`)
```json
{
  "mcpServers": {
    "devbridge": {
      "command": "C:\\path\\to\\DevBridge\\mcp\\devbridge-mcp.exe"
    }
  }
}
```

If using the Node.js fallback instead, set `command` to `"node"` and `args` to `["C:/path/to/DevBridge/mcp/devbridge-mcp.mjs"]`.

## Optional Environment Variables
- `DEVBRIDGE_PORT`: Select a specific instance port (default auto-selects sole live session, launches on `18477`).
- `DEVBRIDGE_TOKEN`: Override bearer token instead of reading the session file.
- `DEVBRIDGE_GAME_EXE`: Override auto-detected Steam path to `7DaysToDie.exe` / `7DaysToDie.x86_64`.
- `DEVBRIDGE_SERVER_PASSWORD`: Password read by `game_connect` (never logged; restored after handshake).
- `DEVBRIDGE_SESSIONS_DIR`: Override session discovery directory.

## Dedicated Server Companion Testing
DevBridge intentionally skips dedicated servers. For automated multiplayer mod testing, launch your EAC-disabled dedicated server with Telnet enabled on `127.0.0.1` alongside a DevBridge-enabled client.
