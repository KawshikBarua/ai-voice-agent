# Saves the cloud agent's status and 90 seconds of its live log to logs\cloud-agent.log, for
# troubleshooting. Call the Frontly number while it runs so the log shows the call.
$ErrorActionPreference = 'Stop'
$agent = Split-Path $PSScriptRoot -Parent
Set-Location $agent

# The CLI reads the project from these, as cloud-setup.ps1 does.
foreach ($line in Get-Content (Join-Path $agent '.env.local')) {
    if ($line -match '^\s*(LIVEKIT_URL|LIVEKIT_API_KEY|LIVEKIT_API_SECRET)\s*=\s*(.*?)\s*$') {
        Set-Item "env:$($Matches[1])" $Matches[2]
    }
}
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
    [Environment]::GetEnvironmentVariable('Path', 'User')
$lk = (Get-Command lk).Source

$out = Join-Path $agent 'logs\cloud-agent.log'
$stream = Join-Path $agent 'logs\cloud-agent.stream.log'
$streamErr = Join-Path $agent 'logs\cloud-agent.stream.err.log'

$ErrorActionPreference = 'Continue'
"== lk agent status  ($(Get-Date -Format 'yyyy-MM-dd HH:mm:ss'))" | Set-Content $out
& $lk agent status 2>&1 | ForEach-Object { "$_" } | Add-Content $out
$ErrorActionPreference = 'Stop'

Write-Host ''
Write-Host 'Collecting the cloud agent log for 90 seconds.'
Write-Host '>>> Call your Frontly number now and stay on the line for about 20 seconds. <<<'
Write-Host ''
$proc = Start-Process -FilePath $lk -ArgumentList 'agent', 'logs', '--log-type', 'deploy' -WorkingDirectory $agent `
    -RedirectStandardOutput $stream -RedirectStandardError $streamErr -PassThru -NoNewWindow
for ($s = 90; $s -gt 0; $s -= 10) { Write-Host "  $s s left..."; Start-Sleep -Seconds 10 }
Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

"`n== lk agent logs --log-type deploy (90 s)" | Add-Content $out
foreach ($file in $stream, $streamErr) {
    if (Test-Path $file) { Get-Content $file | Add-Content $out; Remove-Item $file -ErrorAction SilentlyContinue }
}
Write-Host ''
Write-Host "Saved to $out"
