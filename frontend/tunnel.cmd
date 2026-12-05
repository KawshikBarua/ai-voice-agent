@echo off
rem Opens the Frontly dashboard, with the API behind it, on the ngrok address. See scripts\tunnel.ps1.
title Frontly tunnel setup
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0scripts\tunnel.ps1" %*
echo.
pause
