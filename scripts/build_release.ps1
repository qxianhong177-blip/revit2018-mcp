<#
.SYNOPSIS
    Packages a clean GitHub Release zip for Revit 2018 Bridge MCP and generates SHA256SUMS.txt.
.EXAMPLE
    .\scripts\build_release.ps1
.EXAMPLE
    .\scripts\build_release.ps1 -Version "5.1.0" -DryRun
#>
[CmdletBinding()]
param(
    [string]$Version = "",
    [string]$OutDir = "",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot

if ([string]::IsNullOrWhiteSpace($Version)) {
    $mcpPy = Get-Content (Join-Path $repoRoot "src\revit2018_mcp.py") -Raw -Encoding UTF8
    if ($mcpPy -match '"version"\s*:\s*"([^"]+)"') {
        $Version = $Matches[1]
    } else {
        throw "Could not auto-detect version from src\revit2018_mcp.py; pass -Version explicitly."
    }
}

if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot "dist"
}

$zipName = "revit2018-mcp-v$Version.zip"
$zipPath = Join-Path $OutDir $zipName
$sumPath = Join-Path $OutDir "SHA256SUMS.txt"

$includeItems = @(
    "README.md",
    "LICENSE",
    "install.bat",
    "install.ps1",
    "uninstall.bat",
    "uninstall.ps1",
    "doctor.bat",
    "docs",
    "examples",
    "src"
)

$missing = $includeItems | Where-Object { -not (Test-Path (Join-Path $repoRoot $_)) }
if ($missing.Count -gt 0) {
    throw "Missing required release files: $($missing -join ', ')"
}

Write-Host "[Release] Version : v$Version" -ForegroundColor Cyan
Write-Host "[Release] Zip     : $zipPath" -ForegroundColor Cyan
Write-Host "[Release] Checksum: $sumPath" -ForegroundColor Cyan

if ($DryRun) {
    Write-Host "[DryRun] Would stage clean copy (excluding __pycache__/*.pyc) and write $zipPath + $sumPath" -ForegroundColor Yellow
    exit 0
}

New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
$stageParent = Join-Path ([System.IO.Path]::GetTempPath()) ("revit2018_mcp_stage_" + [Guid]::NewGuid().ToString("N"))
$stageRoot = Join-Path $stageParent "revit2018-mcp-v$Version"
New-Item -ItemType Directory -Path $stageRoot -Force | Out-Null

try {
    foreach ($item in $includeItems) {
        $src = Join-Path $repoRoot $item
        $dst = Join-Path $stageRoot $item
        Copy-Item -Path $src -Destination $dst -Recurse -Force
    }
    # Strip any __pycache__ / *.pyc artifacts from staged src/
    Get-ChildItem -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -eq "__pycache__" -or $_.Extension -eq ".pyc" } |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue

    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path "$stageRoot\*" -DestinationPath $zipPath -CompressionLevel Optimal

    $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumLine = "$hash  $zipName"
    [System.IO.File]::WriteAllText($sumPath, $sumLine + "`n", (New-Object System.Text.UTF8Encoding($false)))

    $zInfo = Get-Item $zipPath
    Write-Host ("  [OK] Built {0} ({1:N0} bytes)" -f $zipPath, $zInfo.Length) -ForegroundColor Green
    Write-Host "  [OK] SHA256: $sumLine" -ForegroundColor Green
    Write-Host ""
    Write-Host "Verify on Windows PowerShell:" -ForegroundColor DarkGray
    Write-Host "  Get-FileHash .\$zipName -Algorithm SHA256" -ForegroundColor DarkGray
}
finally {
    if (Test-Path $stageParent) {
        Remove-Item $stageParent -Recurse -Force -ErrorAction SilentlyContinue
    }
}
