[CmdletBinding()]
param(
    [string]$GameDir = "",
    [string]$Configuration = "Release",
    [switch]$PackageZip
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

function Find-GameDir {
    $candidates = @()
    if ($env:DEVBRIDGE_GAME_DIR) { $candidates += $env:DEVBRIDGE_GAME_DIR }
    if (Test-Path "HKCU:\Software\Valve\Steam") {
        $steamPath = (Get-ItemProperty "HKCU:\Software\Valve\Steam" -ErrorAction SilentlyContinue).SteamPath
        if ($steamPath) {
            $steamPath = $steamPath -replace "/", "\"
            $candidates += (Join-Path $steamPath "steamapps\common\7 Days To Die")
            $vdf = Join-Path $steamPath "steamapps\libraryfolders.vdf"
            if (Test-Path $vdf) {
                $content = Get-Content $vdf -Raw
                foreach ($m in [regex]::Matches($content, '"path"\s+"([^"]+)"')) {
                    $lib = $m.Groups[1].Value -replace "\\\\", "\"
                    $candidates += (Join-Path $lib "steamapps\common\7 Days To Die")
                }
            }
        }
    }
    $candidates += "C:\Program Files (x86)\Steam\steamapps\common\7 Days To Die"
    $candidates += "D:\SteamLibrary\steamapps\common\7 Days To Die"
    foreach ($c in $candidates) {
        if ($c -and (Test-Path (Join-Path $c "7DaysToDie_Data\Managed\Assembly-CSharp.dll"))) {
            return $c
        }
    }
    return ""
}

if (-not $GameDir) {
    $GameDir = Find-GameDir
}
if (-not $GameDir) {
    throw "Could not auto-detect 7 Days to Die install directory. Pass -GameDir <path> or set DEVBRIDGE_GAME_DIR."
}

$managedDir = Join-Path $GameDir "7DaysToDie_Data\Managed"
if (-not (Test-Path (Join-Path $managedDir "Assembly-CSharp.dll"))) {
    throw "Managed directory not found at: $managedDir"
}

$msbuild = (Get-Command msbuild -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
if (-not $msbuild) {
    $vsCandidates = @(
        "C:\Program Files\Microsoft Visual Studio\2022\Community\MSBuild\Current\Bin\MSBuild.exe",
        "C:\Program Files\Microsoft Visual Studio\2022\Professional\MSBuild\Current\Bin\MSBuild.exe",
        "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe",
        "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\MSBuild.exe"
    )
    foreach ($vc in $vsCandidates) {
        if (Test-Path $vc) { $msbuild = $vc; break }
    }
}
if (-not $msbuild) {
    throw "MSBuild.exe not found. Install Visual Studio 2022 or Build Tools."
}

$csproj = Join-Path $root "mod\DevBridge.csproj"
Write-Host "Building DevBridge ($Configuration) against $managedDir ..."
& $msbuild $csproj "/p:Configuration=$Configuration" "/p:GameManagedDir=$managedDir" /t:Rebuild /v:minimal /nologo
if ($LASTEXITCODE -ne 0) {
    throw "MSBuild failed with exit code $LASTEXITCODE"
}

[xml]$modInfo = Get-Content (Join-Path $root "mod\ModInfo.xml")
$version = $modInfo.xml.Version.value

$distRoot = Join-Path $root "dist"
$stageMod = Join-Path $distRoot "DevBridge"
$stageMcp = Join-Path $stageMod "mcp"
if (Test-Path $distRoot) { Remove-Item $distRoot -Recurse -Force }
New-Item -ItemType Directory -Path $stageMod -Force | Out-Null
New-Item -ItemType Directory -Path $stageMcp -Force | Out-Null

Copy-Item (Join-Path $root "mod\bin\$Configuration\DevBridge.dll") $stageMod -Force
Copy-Item (Join-Path $root "mod\ModInfo.xml") $stageMod -Force
Copy-Item (Join-Path $root "mod\config.json") $stageMod -Force
Copy-Item (Join-Path $root "LICENSE.txt") $stageMod -Force
Copy-Item (Join-Path $root "CHANGELOG.txt") $stageMod -Force
Copy-Item (Join-Path $root "README.md") $stageMod -Force
Copy-Item (Join-Path $root "mcp\devbridge-mcp.mjs") $stageMcp -Force
Copy-Item (Join-Path $root "mcp\README.md") $stageMcp -Force

$cargoManifest = Join-Path $root "mcp-rs\Cargo.toml"
$cargoCmd = Get-Command cargo -ErrorAction SilentlyContinue
if ($cargoCmd -and (Test-Path $cargoManifest)) {
    Write-Host "Building native Rust MCP server (devbridge-mcp) ..."
    & cargo build --release --manifest-path $cargoManifest
    if ($LASTEXITCODE -ne 0) {
        throw "Cargo build failed with exit code $LASTEXITCODE"
    }
    $rustBin = Join-Path $root "mcp-rs\target\release\devbridge-mcp.exe"
    if (Test-Path $rustBin) {
        Copy-Item $rustBin $stageMcp -Force
        $mcpHash = (Get-FileHash (Join-Path $stageMcp "devbridge-mcp.exe") -Algorithm SHA256).Hash
        Write-Host "devbridge-mcp.exe SHA-256: $mcpHash"
    }
} else {
    Write-Warning "cargo not found or mcp-rs/Cargo.toml missing; skipping native devbridge-mcp binary."
}

$dllHash = (Get-FileHash (Join-Path $stageMod "DevBridge.dll") -Algorithm SHA256).Hash
Write-Host "Staged DevBridge v$version at: $distRoot"
Write-Host "DevBridge.dll SHA-256: $dllHash"

if ($PackageZip) {
    $zipPath = Join-Path $distRoot "DevBridge_v$version.zip"
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path $stageMod -DestinationPath $zipPath -CompressionLevel Optimal
    $zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
    Write-Host "Packaged: $zipPath"
    Write-Host "Zip SHA-256: $zipHash"
}
