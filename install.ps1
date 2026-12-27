<#
.SYNOPSIS
    One-click installer for Revit 2018 Bridge MCP (zero Visual Studio / NuGet / pip dependencies).
.DESCRIPTION
    1. Auto-detects Autodesk Revit 2018 installation directory (or accepts -RevitDir).
    2. Compiles src\Revit2018Bridge.cs using Windows built-in .NET Framework 4.x csc.exe.
    3. Writes %APPDATA%\Autodesk\Revit\Addins\2018\Revit2018Bridge.addin automatically.
    4. Detects Python 3 and prints ready-to-paste MCP config JSON for Antigravity / Cursor / Claude Desktop / Cline.
.EXAMPLE
    .\install.ps1
.EXAMPLE
    .\install.ps1 -RevitDir "E:\Autodesk\Revit 2018"
.EXAMPLE
    .\install.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$RevitDir = "",
    [string]$InstallDir = "",
    [switch]$DryRun,
    [switch]$AutoConfigure,
    [switch]$NoAutoConfigure
)

$ErrorActionPreference = "Stop"

function Write-Step($msg) { Write-Host "[Revit2018-MCP] $msg" -ForegroundColor Cyan }
function Write-Ok($msg)   { Write-Host "  [OK] $msg" -ForegroundColor Green }
function Write-Warn($msg) { Write-Host "  [WARN] $msg" -ForegroundColor Yellow }
function Write-Err($msg)  { Write-Host "  [ERROR] $msg" -ForegroundColor Red }

function Find-Revit2018Dir([string]$UserDir) {
    $candidates = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($UserDir)) {
        $candidates.Add($UserDir.Trim('"'))
    }

    # 1) Check Windows Registry for Revit 2018 install paths
    $regPaths = @(
        "HKLM:\SOFTWARE\Autodesk\Revit\2018",
        "HKLM:\SOFTWARE\Autodesk\Revit\Autodesk Revit 2018",
        "HKLM:\SOFTWARE\Autodesk\Revit\2018\REVIT-05:0804",
        "HKLM:\SOFTWARE\Autodesk\Revit\2018\REVIT-05:0409"
    )
    foreach ($rp in $regPaths) {
        if (Test-Path $rp) {
            try {
                $props = Get-ItemProperty -Path $rp -ErrorAction SilentlyContinue
                foreach ($pName in @("InstallationLocation", "InstallLocation", "RevitPath")) {
                    if ($props.$pName) { $candidates.Add([string]$props.$pName) }
                }
            } catch {}
        }
    }

    # Scan Uninstall keys for Autodesk Revit 2018
    $uninstKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
    if (Test-Path $uninstKey) {
        Get-ChildItem $uninstKey -ErrorAction SilentlyContinue | ForEach-Object {
            try {
                $p = Get-ItemProperty $_.PSPath -ErrorAction SilentlyContinue
                if ($p.DisplayName -and $p.DisplayName -match "Revit 2018" -and $p.InstallLocation) {
                    $candidates.Add([string]$p.InstallLocation)
                }
            } catch {}
        }
    }

    # 2) Scan common installation paths across local drives
    $drives = @("C", "D", "E", "F")
    foreach ($d in $drives) {
        $candidates.Add("${d}:\Program Files\Autodesk\Revit 2018")
        $candidates.Add("${d}:\Autodesk\Revit 2018")
        $candidates.Add("${d}:\BIM\Revit 2018")
        $candidates.Add("${d}:\Revit 2018")
    }

    $seen = @{}
    foreach ($dir in $candidates) {
        if ([string]::IsNullOrWhiteSpace($dir)) { continue }
        $clean = $dir.TrimEnd('\')
        if ($seen.ContainsKey($clean.ToLower())) { continue }
        $seen[$clean.ToLower()] = $true
        $api = Join-Path $clean "RevitAPI.dll"
        $ui  = Join-Path $clean "RevitAPIUI.dll"
        if ((Test-Path $api) -and (Test-Path $ui)) {
            return $clean
        }
    }
    return $null
}

function Find-Python3 {
    $candidates = New-Object System.Collections.Generic.List[string]
    # Check py launcher first
    $pyLauncher = Get-Command py -ErrorAction SilentlyContinue
    if ($pyLauncher) {
        try {
            $exe = (& py -3 -c "import sys; print(sys.executable)" 2>$null).Trim()
            if ($exe -and (Test-Path $exe) -and ($exe -notmatch "WindowsApps")) { $candidates.Add($exe) }
        } catch {}
    }
    # Check PATH python (skip Windows Store stub)
    $pyCmd = Get-Command python -ErrorAction SilentlyContinue
    if ($pyCmd -and $pyCmd.Source -and ($pyCmd.Source -notmatch "WindowsApps")) {
        $candidates.Add($pyCmd.Source)
    }
    # Common user/system installs
    foreach ($ver in @("313", "312", "311", "310", "39", "38")) {
        $candidates.Add((Join-Path $env:LOCALAPPDATA "Programs\Python\Python$ver\python.exe"))
        $candidates.Add("C:\Python$ver\python.exe")
    }
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c) -and ($c -notmatch "WindowsApps")) {
            return $c
        }
    }
    return $null
}

# =========================================================================
# 1. Locate Source, Revit 2018, and .NET Framework 4.x csc.exe
# =========================================================================
$repoRoot  = $PSScriptRoot
$csCore    = Join-Path $repoRoot "src\Revit2018Bridge.cs"
$csModel   = Join-Path $repoRoot "src\Revit2018Bridge.Modeling.cs"
$csPro     = Join-Path $repoRoot "src\Revit2018Bridge.Pro.cs"
$csStruct  = Join-Path $repoRoot "src\Revit2018Bridge.Structure.cs"
$csRebar   = Join-Path $repoRoot "src\Revit2018Bridge.Rebar.cs"
$mcpPy     = Join-Path $repoRoot "src\revit2018_mcp.py"
$cfgPy     = Join-Path $repoRoot "src\configure_clients.py"

if (-not (Test-Path $csCore) -or -not (Test-Path $csModel) -or -not (Test-Path $csPro) -or -not (Test-Path $csStruct) -or -not (Test-Path $csRebar)) {
    Write-Err "Cannot find src\Revit2018Bridge*.cs. Please run install.ps1 from the repository root."
    exit 1
}

Write-Step "1/6 Detecting Autodesk Revit 2018 installation..."
$detectedRevit = Find-Revit2018Dir $RevitDir
if (-not $detectedRevit) {
    Write-Err "Revit 2018 was not found automatically (RevitAPI.dll / RevitAPIUI.dll missing)."
    Write-Host '  Please specify your Revit 2018 folder manually, e.g.:' -ForegroundColor Yellow
    Write-Host '    .\install.ps1 -RevitDir "C:\Program Files\Autodesk\Revit 2018"' -ForegroundColor Yellow
    exit 1
}
$revitApi   = Join-Path $detectedRevit "RevitAPI.dll"
$revitApiUi = Join-Path $detectedRevit "RevitAPIUI.dll"
Write-Ok "Revit 2018 found: $detectedRevit"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$sysWebExt = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\System.Web.Extensions.dll"
if (-not (Test-Path $csc)) {
    Write-Err ".NET Framework 4.x x64 compiler not found at $csc"
    exit 1
}
Write-Ok "Compiler found: $csc"

# =========================================================================
# 2. Compile Revit2018Bridge_v2.dll
# =========================================================================
if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "Revit2018Bridge"
}
$outDll    = Join-Path $InstallDir "Revit2018Bridge_v2.dll"
$tokenFile = Join-Path $InstallDir "bridge.token"
$addinDir  = Join-Path $env:APPDATA "Autodesk\Revit\Addins\2018"
$addinXml  = Join-Path $addinDir "Revit2018Bridge.addin"

Write-Step "2/6 Compiling Revit2018Bridge v5.0.1 DLL (48 native tools: 16G101 3D Rebar, Smart CAD Wall/Col Recognition, Civil Frame, Curtain Walls, Clash Radar, BOM CSV)..."
if ($DryRun) {
    Write-Warn "[DryRun] Would compile $csCore + $csModel + $csPro + $csStruct + $csRebar -> $outDll"
} else {
    New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
    & $csc /nologo /target:library /platform:x64 /optimize+ `
        "/out:$outDll" `
        "/r:$revitApi" `
        "/r:$revitApiUi" `
        "/r:$sysWebExt" `
        /r:System.dll /r:System.Core.dll /r:Microsoft.CSharp.dll `
        "$csCore" "$csModel" "$csPro" "$csStruct" "$csRebar"
    if ($LASTEXITCODE -ne 0) {
        Write-Err "Compilation failed (exit code $LASTEXITCODE). If Revit 2018 is currently open, close Revit first so the DLL is not locked."
        exit $LASTEXITCODE
    }
    $dllInfo = Get-Item $outDll
    Write-Ok ("Compiled: {0} ({1:N0} bytes)" -f $dllInfo.FullName, $dllInfo.Length)
}

# =========================================================================
# 3. Generate / Preserve Local Security Token (bridge.token)
# =========================================================================
Write-Step "3/6 Setting up local security token (X-Bridge-Token)..."
$bridgeToken = ""
if (Test-Path $tokenFile) {
    $bridgeToken = (Get-Content $tokenFile -Raw -Encoding UTF8).Trim()
    if ($bridgeToken.Length -ge 16) {
        Write-Ok "Reusing existing local token: $tokenFile"
    }
}
if ($bridgeToken.Length -lt 16) {
    $bytes = New-Object byte[] 16
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $bridgeToken = ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
    if ($DryRun) {
        Write-Warn "[DryRun] Would create local security token -> $tokenFile"
    } else {
        New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
        [System.IO.File]::WriteAllText($tokenFile, $bridgeToken, (New-Object System.Text.UTF8Encoding($false)))
        Write-Ok "Generated new local token: $tokenFile"
    }
}

# =========================================================================
# 4. Generate Revit 2018 .addin Manifest
# =========================================================================
Write-Step "4/6 Registering Revit 2018 Add-in manifest..."
$addinContent = @"
<?xml version="1.0" encoding="utf-8" standalone="no"?>
<RevitAddIns>
  <AddIn Type="Application">
    <Name>Revit2018Bridge</Name>
    <Assembly>$outDll</Assembly>
    <AddInId>9E74B312-2018-4B1D-9C4A-7F12018B1D02</AddInId>
    <FullClassName>Revit2018Bridge.BridgeApp</FullClassName>
    <VendorId>RVTB</VendorId>
    <VendorDescription>Revit 2018 Bridge MCP (Open Source)</VendorDescription>
  </AddIn>
</RevitAddIns>
"@

if ($DryRun) {
    Write-Warn "[DryRun] Would write manifest -> $addinXml"
} else {
    New-Item -ItemType Directory -Path $addinDir -Force | Out-Null
    [System.IO.File]::WriteAllText($addinXml, $addinContent, (New-Object System.Text.UTF8Encoding($false)))
    Write-Ok "Manifest written: $addinXml"
}

# =========================================================================
# 4. Detect Python 3 and Print Ready-to-Paste MCP Configuration
# =========================================================================
Write-Step "5/6 Checking Python 3 and generating MCP client config..."
$pyExe = Find-Python3
$hasRealPy = $false
if ($pyExe) {
    $hasRealPy = $true
    Write-Ok "Python 3 found: $pyExe"
} else {
    Write-Warn "Python 3 not auto-detected. Install Python 3.8+ from https://www.python.org/downloads/ and replace 'python' below."
    $pyExe = "python"
}

# =========================================================================
# 6. Auto-Detect & Optionally Auto-Configure Local AI MCP Clients
# =========================================================================
Write-Step "6/6 Detecting local AI clients (DeepSeek Harness / Cursor / Claude Desktop)..."
if ($hasRealPy -and (Test-Path $cfgPy) -and (-not $NoAutoConfigure)) {
    $detected = & $pyExe $cfgPy --python $pyExe --mcp $mcpPy --token $bridgeToken --detect-only 2>$null
    if ($detected -and ($detected -notcontains "NO_CLIENTS_DETECTED")) {
        foreach ($line in $detected) { Write-Ok "Detected client: $line" }
        $doApply = $false
        if ($DryRun) {
            & $pyExe $cfgPy --python $pyExe --mcp $mcpPy --token $bridgeToken --dry-run | ForEach-Object { Write-Warn $_ }
        } elseif ($AutoConfigure) {
            $doApply = $true
        } else {
            try {
                if (-not [Console]::IsInputRedirected) {
                    $ans = Read-Host "  Auto-write revit2018-bridge config into detected AI clients (auto-backups existing files)? [Y/n]"
                    if ([string]::IsNullOrWhiteSpace($ans) -or $ans.Trim().ToLower().StartsWith("y")) { $doApply = $true }
                }
            } catch {}
        }
        if ($doApply) {
            & $pyExe $cfgPy --python $pyExe --mcp $mcpPy --token $bridgeToken | ForEach-Object { Write-Ok $_ }
        }
    } else {
        Write-Warn "No pre-existing DSH / Cursor / Claude Desktop config folders detected (you can paste the JSON below manually)."
    }
}

$pyJson  = $pyExe.Replace('\', '\\')
$mcpJson = $mcpPy.Replace('\', '\\')

Write-Host ""
Write-Host "==================================================================" -ForegroundColor Green
if ($DryRun) {
    Write-Host " DryRun Passed! Run .\install.ps1 without -DryRun to install." -ForegroundColor Yellow
} else {
    Write-Host " Installation Complete! Restart Revit 2018 and click 'Always Load'." -ForegroundColor Green
}
Write-Host "==================================================================" -ForegroundColor Green
Write-Host ""
Write-Host "Paste the following into your MCP client config (Antigravity / Cursor / Claude Desktop / Cline):" -ForegroundColor White
Write-Host @"
{
  "mcpServers": {
    "revit2018-bridge": {
      "command": "$pyJson",
      "args": ["$mcpJson"],
      "env": {
        "REVIT_BRIDGE_URL": "http://127.0.0.1:48884",
        "REVIT_BRIDGE_TOKEN": "$bridgeToken"
      }
    }
  }
}
"@ -ForegroundColor Gray
Write-Host "Note: On the same PC, revit2018_mcp.py also auto-reads $tokenFile if REVIT_BRIDGE_TOKEN is omitted." -ForegroundColor DarkGray
