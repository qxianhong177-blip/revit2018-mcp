<#
.SYNOPSIS
    Cleanly uninstalls Revit 2018 Bridge Add-in manifest and compiled DLL.
.EXAMPLE
    .\uninstall.ps1
.EXAMPLE
    .\uninstall.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$InstallDir = "",
    [switch]$DryRun
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($InstallDir)) {
    $InstallDir = Join-Path $env:LOCALAPPDATA "Revit2018Bridge"
}
$addinXml = Join-Path $env:APPDATA "Autodesk\Revit\Addins\2018\Revit2018Bridge.addin"

Write-Host "[Revit2018-MCP] Uninstalling Revit 2018 Bridge..." -ForegroundColor Cyan

if (Test-Path $addinXml) {
    if ($DryRun) {
        Write-Host "  [DryRun] Would remove: $addinXml" -ForegroundColor Yellow
    } else {
        Remove-Item $addinXml -Force
        Write-Host "  [OK] Removed: $addinXml" -ForegroundColor Green
    }
} else {
    Write-Host "  [SKIP] Manifest not found: $addinXml" -ForegroundColor DarkGray
}

if (Test-Path $InstallDir) {
    if ($DryRun) {
        Write-Host "  [DryRun] Would remove folder: $InstallDir" -ForegroundColor Yellow
    } else {
        try {
            Remove-Item $InstallDir -Recurse -Force
            Write-Host "  [OK] Removed folder: $InstallDir" -ForegroundColor Green
        } catch {
            Write-Host "  [ERROR] Could not remove $InstallDir (close Revit 2018 first so the DLL is unlocked)." -ForegroundColor Red
            exit 1
        }
    }
} else {
    Write-Host "  [SKIP] Install folder not found: $InstallDir" -ForegroundColor DarkGray
}

Write-Host "[Revit2018-MCP] Done. Also remove 'revit2018-bridge' from your MCP client config JSON if desired." -ForegroundColor Green
