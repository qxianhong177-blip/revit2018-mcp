@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ==================================================================
echo   Revit 2018 Bridge MCP - One-Click Installer
echo   Please make sure Autodesk Revit 2018 is CLOSED before installing.
echo ==================================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1" %*
echo.
pause
