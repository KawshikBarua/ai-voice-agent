@echo off
rem Runs cloud-setup.ps1 for the frontly ngrok domain. Double-click to run; the window stays open at the end.
cd /d "%~dp0.."
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0cloud-setup.ps1" -Domain nash-glumpiest-workably.ngrok-free.dev
echo.
echo Finished with exit code %ERRORLEVEL%.
pause
