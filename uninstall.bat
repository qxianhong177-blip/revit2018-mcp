@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ==================================================================
echo   Revit 2018 Bridge MCP - Uninstaller
echo   Please make sure Autodesk Revit 2018 is CLOSED first.
echo ==================================================================
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0uninstall.ps1" %*
echo.
pause
