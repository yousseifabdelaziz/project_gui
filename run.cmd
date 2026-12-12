@echo off
setlocal
title Chat demo launcher
cd /d "%~dp0"

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0run.ps1" %*
if errorlevel 1 (
    echo.
    echo The demo could not start. Read the message above.
    pause
    exit /b 1
)

echo.
echo Demo started. You can close this launcher window.
timeout /t 2 /nobreak >nul 2>&1
exit /b 0
