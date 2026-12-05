# Stops the voice agent worker on this PC now that the agent runs on LiveKit Cloud: removes the
# "Frontly voice agent" log-on task and ends any worker still running. `.\scripts\autostart.ps1`
# brings it back.
$ErrorActionPreference = 'Stop'
$agent = Split-Path $PSScriptRoot -Parent

if (Get-ScheduledTask -TaskName 'Frontly voice agent' -ErrorAction SilentlyContinue) {
    & (Join-Path $PSScriptRoot 'autostart.ps1') -Remove
} else {
    "No 'Frontly voice agent' task."
}

# Ending run-worker.ts does not always end the worker it started, nor a worker started by hand.
$local = @(Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object {
    $_.CommandLine -match 'src[\\/]main\.ts\s+(dev|start)' -or
    $_.CommandLine -match 'run-worker\.ts' -or
    $_.CommandLine -match [regex]::Escape($agent)
})
foreach ($proc in $local) { Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue }
"Stopped $($local.Count) agent process(es) on this PC."
Add-Content (Join-Path $agent 'logs\cloud-setup.log') `
    "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] Retired the local worker: stopped $($local.Count) process(es)."
