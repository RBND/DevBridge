[CmdletBinding()]
param(
    [string]$GameDir = "",
    [string]$CecilPath = "",
    [string[]]$ExtraManagedDirs = @()
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$failures = 0

function Pass([string]$msg) { Write-Host "[OK] $msg" }
function Fail([string]$msg) { Write-Host "[FAIL] $msg"; $script:failures++ }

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
        if ($c -and (Test-Path (Join-Path $c "7DaysToDie_Data\Managed\Assembly-CSharp.dll"))) { return $c }
    }
    return ""
}

if (-not $GameDir) { $GameDir = Find-GameDir }

Write-Host "=== 1. UNIT TESTS (DevBridge.Tests) ==="
dotnet test (Join-Path $root "tests\DevBridge.Tests.csproj") -c Release --nologo
if ($LASTEXITCODE -eq 0) { Pass "dotnet test passed" } else { Fail "dotnet test failed ($LASTEXITCODE)" }

Write-Host "=== 2. MCP SERVER TESTS ==="
$manifest = Join-Path $root "mcp-rs\Cargo.toml"
$targetDir = Join-Path $root "mcp-rs\target"
cargo test --locked --manifest-path $manifest --target-dir $targetDir
if ($LASTEXITCODE -eq 0) { Pass "cargo test passed" } else { Fail "cargo test failed ($LASTEXITCODE)" }
cargo build --release --locked --manifest-path $manifest --target-dir $targetDir
if ($LASTEXITCODE -eq 0) { Pass "cargo build passed" } else { Fail "cargo build failed ($LASTEXITCODE)" }
# Node.js is only needed to run this test, not to use DevBridge.
node (Join-Path $root "tests\mcp-smoke-test.mjs")
if ($LASTEXITCODE -eq 0) { Pass "mcp-smoke-test.mjs passed" } else { Fail "mcp-smoke-test.mjs failed ($LASTEXITCODE)" }

Write-Host "=== 3. PACKAGE & METADATA CHECKS ==="
$distMod = Join-Path $root "dist\DevBridge"
$dllPath = Join-Path $distMod "DevBridge.dll"
foreach ($req in @("DevBridge.dll", "ModInfo.xml", "config.json", "LICENSE.txt", "CHANGELOG.txt", "README.md", "mcp\devbridge-mcp.exe", "mcp\devbridge-mcp", "mcp\README.md")) {
    $p = Join-Path $distMod $req
    if (Test-Path $p) { Pass "Found $req" } else { Fail "Missing $p" }
}
[xml]$mi = Get-Content (Join-Path $root "mod\ModInfo.xml")
if ($mi.xml.Name.value -eq "DevBridge" -and $mi.xml.SkipWithAntiCheat.value -eq "true") {
    Pass "ModInfo.xml verified (Name=DevBridge, Version=$($mi.xml.Version.value), SkipWithAntiCheat=true)"
} else {
    Fail "ModInfo.xml Name/SkipWithAntiCheat mismatch"
}

Write-Host "=== 4. ZERO-HARMONY & HARDCODED-PATH CHECK ==="
$srcFiles = Get-ChildItem (Join-Path $root "mod\src") -Filter "*.cs" -Recurse
$badRefs = @()
foreach ($f in $srcFiles) {
    $txt = Get-Content $f.FullName -Raw
    if ($txt -match "DarkerNights|dn\.tl|D:\\+SteamLibrary|E:\\+7D2D") {
        $badRefs += $f.FullName
    }
}
if ($badRefs.Count -eq 0) { Pass "No mod-specific or hardcoded dev paths in mod/src/" } else { Fail "Found forbidden refs in: $($badRefs -join ', ')" }

if (-not $CecilPath -and $GameDir) {
    $tryCecil = Join-Path $GameDir "Mods\0_TFP_Harmony\Mono.Cecil.dll"
    if (Test-Path $tryCecil) { $CecilPath = $tryCecil }
}

if ($CecilPath -and (Test-Path $CecilPath) -and (Test-Path $dllPath)) {
    Write-Host "=== 5. MONO.CECIL AUDIT (ZERO-HARMONY & TYPE/MEMBER REFS) ==="
    Add-Type -Path $CecilPath
    $asm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($dllPath)
    $harmonyRef = $asm.MainModule.AssemblyReferences | Where-Object { $_.Name -match 'Harmony' }
    if ($harmonyRef) { Fail "DevBridge.dll references Harmony assembly: $($harmonyRef.Name)" } else { Pass "Zero compile-time Harmony references verified" }

    $dirs = @()
    if ($GameDir) { $dirs += (Join-Path $GameDir "7DaysToDie_Data\Managed") }
    foreach ($ed in $ExtraManagedDirs) {
        if ($ed -and (Test-Path $ed)) { $dirs += $ed }
    }

    foreach ($mdir in $dirs) {
        $resolver = New-Object Mono.Cecil.DefaultAssemblyResolver
        $resolver.AddSearchDirectory($mdir)
        $rp = New-Object Mono.Cecil.ReaderParameters
        $rp.AssemblyResolver = $resolver
        $targetAsm = [Mono.Cecil.AssemblyDefinition]::ReadAssembly($dllPath, $rp)
        $unresolved = New-Object System.Collections.Generic.List[string]
        foreach ($tr in $targetAsm.MainModule.GetTypeReferences()) {
            try {
                $resolved = $tr.Resolve()
                if (-not $resolved) { $unresolved.Add("Type: $($tr.FullName)") }
            } catch {
                $unresolved.Add("Type: $($tr.FullName)")
            }
        }
        if ($unresolved.Count -eq 0) {
            Pass "All TypeRefs resolved against: $mdir"
        } else {
            Fail "Unresolved TypeRefs against ${mdir}: $($unresolved -join '; ')"
        }
    }
} else {
    Write-Host "[SKIP] Mono.Cecil audit skipped (pass -CecilPath if needed)."
}

if ($failures -gt 0) {
    Write-Host "=== VERIFY FAILED ($failures failure(s)) ==="
    exit 1
}
Write-Host "=== ALL VERIFY CHECKS PASSED ==="
