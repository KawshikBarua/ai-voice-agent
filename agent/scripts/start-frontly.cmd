@echo off
rem Starts the Frontly API and the ngrok tunnel, then shows the cloud agent's status. Double-click to run.
cd /d "%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0start-frontly.ps1"
echo.
pause
