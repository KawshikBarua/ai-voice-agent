@echo off
rem Stops the voice agent worker on this PC. Double-click to run.
cd /d "%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0retire-local-worker.ps1"
echo.
pause
