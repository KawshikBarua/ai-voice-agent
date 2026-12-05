@echo off
rem Saves the cloud agent's status and live log to logs\cloud-agent.log. Double-click to run.
cd /d "%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0cloud-agent-logs.ps1"
echo.
pause
