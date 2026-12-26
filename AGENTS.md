# DevBridge - Project Guidelines

## Overview
- **Project**: DevBridge (`RBND/DevBridge`) - standalone, zero-Harmony localhost automation and diagnostics bridge for 7 Days to Die mod development and AI-assisted testing.
- **Stack**: C# (.NET Framework 4.8 mod DLL + .NET Core-compatible `mod/src/Core/`), Rust native stdio MCP server (`mcp-rs/`, compiles to standalone `devbridge-mcp.exe` / `devbridge-mcp`), Node.js fallback script (`mcp/devbridge-mcp.mjs`), PowerShell (`build.ps1`, `verify.ps1`).
- **License**: Custom Source-Available Non-Commercial (`LICENSE.txt`).

## Rules
1. Keep `DevBridge` 100% Harmony-free (no compile-time `0Harmony.dll` reference; reflection-only inspection).
2. Keep `mod/src/Core/` completely free of Unity and 7D2D references so `dotnet test tests/DevBridge.Tests.csproj` runs anywhere.
3. Never weaken localhost/token/`Host`/`Origin`/`Sec-Fetch-Site` security defaults or add arbitrary file-write bypasses by default.
4. Keep `DevBridge` free of mod-specific commands or hardcoded developer machine paths.
5. Do not use em dashes in code comments, docs, or release copy.
6. Increment `ModInfo.xml`, `AssemblyInfo.cs`, `DevBridgeMod.Version`, and `mcp/devbridge-mcp.mjs` versions together on releases.
