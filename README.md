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
- **Easy disable / restrict**: Edit `DevBridge/config.json` (set `"enabled": false`, or toggle `allowConsole`, `allowInput`, `allowFileWrite`, `allowConnect`, `allowXmlReload`, `allowExtensions`).

## Install
1. Copy the `DevBridge/` folder into your 7 Days to Die `Mods/` directory.
2. Launch 7 Days to Die with Easy Anti-Cheat disabled (`-eac-disabled`).
3. Configure your MCP client to run `node mcp/devbridge-mcp.mjs` (see `mcp/README.md`).

## Build & Verify
```powershell
.\build.ps1 -PackageZip
.\verify.ps1
```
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
