# DevBridge MCP Server

Standalone stdio MCP server wrapping the local `DevBridge` HTTP API.

Both programs are included in this folder and need nothing else installed:

- **Windows:** `devbridge-mcp.exe`
- **Linux (x86-64):** `devbridge-mcp`. Zip files do not keep the executable flag, so set it once:

```bash
chmod +x /path/to/DevBridge/mcp/devbridge-mcp
```

There is no ready-made macOS program. To make one, get the [source](https://github.com/RBND/DevBridge) and [Rust](https://rustup.rs), then run `cargo build --release` in `mcp-rs/`.

Your AI client launches `devbridge-mcp` automatically in the background and discovers all tools, resources, and prompts over the MCP handshake. You do not need to run it manually.

## Automatic Session Discovery
DevBridge generates a fresh random bearer token on every launch and writes it to a user-only session file:
- Windows: `%LOCALAPPDATA%\DevBridge\sessions\<port>.json`
- Linux/macOS: `~/.local/share/devbridge/sessions/<port>.json`

`devbridge-mcp` automatically reads the matching live session file and sends `Authorization: Bearer <token>` on every request.

## Several Games at Once
`game_launch` picks a free port and returns it as `instance`. Pass that `instance` to any other tool to choose the game it acts on. To pin one game for the whole session, set `DEVBRIDGE_PORT`.

## Client Configuration Examples
These use Windows paths. On Linux, use the path to `devbridge-mcp` instead.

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

## Tool Timeouts
Some clients stop a tool call after 60 seconds, so `game_wait_phase` waits 50 seconds by default and can simply be called again. `game_sequence` and `game_bench` can run for up to 65 seconds. In Codex, raise the limit in `config.toml`:
```toml
[mcp_servers.devbridge]
tool_timeout_sec = 120
```

## Optional Environment Variables
- `DEVBRIDGE_PORT`: Port of the game to use when a tool call has no `instance` (default: the only one running). `game_launch` looks for a free port starting here, or at `18477`.
- `DEVBRIDGE_TOKEN`: Bearer token for the game on `DEVBRIDGE_PORT`, instead of reading the session file.
- `DEVBRIDGE_GAME_EXE`: Override auto-detected Steam path to `7DaysToDie.exe` / `7DaysToDie.x86_64`.
- `DEVBRIDGE_LAUNCH_ARGS`: Extra game arguments for every `game_launch`, separated by spaces. Unlike the tool's own `extraArgs`, these are not restricted.
- `DEVBRIDGE_DATA_DIR`: Override the folder for session files and game logs.
- `DEVBRIDGE_SERVER_PASSWORD`: The only password `game_connect` can send (never logged; restored after handshake).
- `DEVBRIDGE_SESSIONS_DIR`: Override session discovery directory.

## Dedicated Server Companion Testing
DevBridge intentionally skips dedicated servers. For automated multiplayer mod testing, launch your EAC-disabled dedicated server with Telnet enabled on `127.0.0.1` alongside a DevBridge-enabled client.
