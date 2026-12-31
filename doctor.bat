@echo off
chcp 65001 >nul
cd /d "%~dp0"
echo ==================================================================
echo   Revit 2018 Bridge MCP - One-Click Doctor (一键环境诊断)
echo ==================================================================
echo.

set "PY_EXE="
where py >nul 2>nul
if %ERRORLEVEL%==0 (
    for /f "delims=" %%i in ('py -3 -c "import sys; print(sys.executable)" 2^>nul') do set "PY_EXE=%%i"
)
if not defined PY_EXE (
    for %%v in (313 312 311 310 39 38) do (
        if not defined PY_EXE if exist "%LOCALAPPDATA%\Programs\Python\Python%%v\python.exe" set "PY_EXE=%LOCALAPPDATA%\Programs\Python\Python%%v\python.exe"
        if not defined PY_EXE if exist "C:\Python%%v\python.exe" set "PY_EXE=C:\Python%%v\python.exe"
    )
)
if not defined PY_EXE set "PY_EXE=python"

"%PY_EXE%" "%~dp0src\revit_doctor.py" %*
echo.
echo Tip: 提 Issue 求助时，可直接复制上面的诊断报告粘贴（令牌已自动脱敏）。
pause
