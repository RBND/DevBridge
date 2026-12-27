# DevBridge

Zero-Harmony localhost automation, inspection, and MCP bridge for **7 Days to Die** mod development and AI-assisted testing (`v2.6` through `v3.5.0`).

- **License**: Source-Available Non-Commercial (`LICENSE.txt`)
- **Author**: RobotsNeverDie (RBND)
- **Website**: https://rbnd.cc
- **Source**: https://github.com/RBND/DevBridge

## Who This Is For
DevBridge is built for mod authors and testers who want an AI agent or local script to launch 7 Days to Die, inspect live patched XML, check Harmony patches, tail exception logs, inspect entities/blocks/XUi, inject InControl actions, run benchmarks, and capture screenshots safely. It is **not** intended for normal gameplay or anti-cheat-enabled multiplayer servers.

## Security & Privacy (Plain Language)
- **On by default on EAC-off clients only**: DevBridge automatically skips dedicated servers and includes `<SkipWithAntiCheat value="true" />` so Easy Anti-Cheat prevents loading it.
- **Localhost only (`127.0.0.1`)**: DevBridge never binds to a LAN/public interface and never contacts external servers.
- **Automatic random per-session password**: Every launch generates a fresh 256-bit random bearer token required on **every** endpoint (including `GET /health`), stored in a private per-port session file (`%LOCALAPPDATA%\DevBridge\sessions\<port>.json` on Windows, `~/.local/share/devbridge/sessions/<port>.json` with `0700`/`0600` permissions on Linux).
- **Browser & CSRF blocking**: Strict `Host` validation, `Origin` blocking, `Sec-Fetch-Site` blocking, and strict HTTP method checks (`GET` for reads, `POST` for actions).
- **Locked capture folder**: Screenshot writes are sandboxed to `%LOCALAPPDATA%\DevBridge\captures` (or `captureDir` in `config.json`) unless `allowArbitraryPaths` is explicitly set to `true`.
- **Easy disable / restrict**: Edit `DevBridge/config.json` and restart the game:
  - `"enabled": false` turns DevBridge off.
  - `"readOnly": true` allows inspection, screenshots, waits and benchmarks, and blocks everything that changes the game. It overrides the switches below.
  - `allowConsole`, `allowInput` (UI clicks and typing, input actions, movement, teleport, looking, buffs), `allowFileWrite`, `allowConnect`, `allowXmlReload` and `allowExtensions` turn off one ability each. Console commands can also teleport or give buffs, so set `allowConsole` to `false` as well if that matters.
  - If `config.json` is invalid, or a switch is not `true` or `false`, DevBridge does not start and logs the reason. It never falls back to the defaults.
- **Limits on the AI client**: `game_launch` only starts the detected game (or `DEVBRIDGE_GAME_EXE`) with a fixed list of harmless flags, and `game_connect` only ever sends `DEVBRIDGE_SERVER_PASSWORD`.

## Install
1. Copy the `DevBridge/` folder into your 7 Days to Die `Mods/` directory.
2. Launch 7 Days to Die with Easy Anti-Cheat disabled (`-eac-disabled`).
3. Configure your MCP client to run `DevBridge/mcp/devbridge-mcp.exe`, or `DevBridge/mcp/devbridge-mcp` on Linux (see `mcp/README.md`).

That is all: both programs are included, and there is no runtime or other software to install.

## Build & Verify
Only needed to change DevBridge itself, not to use it.
```powershell
.\build.ps1 -PackageZip
.\verify.ps1
```
Requires Visual Studio 2022 or Build Tools and [Rust](https://rustup.rs). `verify.ps1` also needs the .NET SDK, and Node.js to run the MCP smoke test.

Pass `-GameDir "<path>"` if 7 Days to Die is installed outside standard Steam libraries.

## Extension API (Third-Party Mods)
Mods can register custom endpoints behind DevBridge's bearer token middleware without modifying DevBridge:
```csharp
DevBridge.DevBridgeExtensions.Register("MyMod", "diag", "GET", ctx =>
    new Dictionary<string, object> { ["ok"] = true, ["status"] = "ready" },
    "Read MyMod diagnostics");
```
Requests are served at `GET /ext/MyMod/diag` (controlled by `allowExtensions` in `config.json`).

## Endpoint Summary
- **Core**: `GET /health`, `GET /state`, `POST /continue`, `POST /connect`, `POST /spawn`, `POST /cmd`, `POST /disconnect`, `POST /quit`
- **Movement**: `POST /teleport`, `POST /look`, `POST /move`
- **Mod Dev (Tier 1)**: `GET /log`, `GET /mods`, `GET /harmony/patches`, `GET /xml`, `POST /xml/reload`, `GET /localization`, `POST /sequence`, `POST /wait`, `GET /job/{id}`, `GET /ext`, `GET/POST /ext/<mod>/<action>`
- **Scene, Player, UI & Input (Tier 2)**: `GET /entities`, `GET /raycast`, `GET /block`, `GET /scene/find`, `GET /player/inventory`, `GET /player/buffs`, `POST /player/buff`, `GET /ui`, `POST /ui/click`, `POST /ui/input`, `POST /ui/open`, `POST /ui/close`, `POST /input/action`
- **Perf, Net & Capture (Tier 3)**: `GET /perf`, `POST /bench`, `GET /net/packages`, `GET /net/stats`, `POST /capture`

## Antivirus Note
Unsigned local HTTP DLLs occasionally trigger heuristic warnings in some antivirus tools. The entire source is publicly auditable on GitHub, and `build.ps1` produces deterministic builds from source.
