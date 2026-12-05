# Starts everything a phone call needs from this PC, in order:
#   1. the Frontly API on port 5200 (in its own window, if it is not already running),
#   2. the ngrok tunnel the cloud agent reaches the API through (the "Frontly API tunnel" task),
#   3. then shows the cloud agent's status.
# Safe to run again: anything already running is left alone. It does not deploy agent code;
# cloud-setup-run.cmd does that.
param([int]$ApiPort = 5200)

$ErrorActionPreference = 'Stop'
$agent = Split-Path $PSScriptRoot -Parent
$api = Join-Path (Split-Path $agent -Parent) 'backend\AiReceptionist.Api'
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
    [Environment]::GetEnvironmentVariable('Path', 'User')

# The HTTP status a URL answers with, or 0 when nothing answered. curl.exe rather than
# Invoke-WebRequest: Windows PowerShell's default TLS settings are refused by ngrok.
function Get-Status([string]$Url) {
    $ErrorActionPreference = 'Continue'
    $code = & curl.exe -s -o NUL -w '%{http_code}' --max-time 8 -H 'ngrok-skip-browser-warning: 1' $Url 2>$null
    if ($code -match '^\d{3}$') { [int]$code } else { 0 }
}

function Wait-For([string]$Url, [int]$Seconds) {
    for ($waited = 0; $waited -lt $Seconds; $waited += 3) {
        if ((Get-Status $Url) -eq 200) { return $true }
        Start-Sleep -Seconds 3
    }
    return $false
}

# ---------- 1. The API ----------
$local = "http://localhost:$ApiPort/health"
if ((Get-Status $local) -eq 200) {
    Write-Host "[1/3] API: already running on port $ApiPort."
} else {
    Write-Host "[1/3] API: starting in a window called 'Frontly API' (close that window to stop it)..."
    Start-Process -FilePath 'cmd.exe' -WorkingDirectory $api `
        -ArgumentList '/k', "title Frontly API && dotnet run --urls http://localhost:$ApiPort"
    # The first start after a code change builds first, which can take a minute or two.
    if (Wait-For $local 240) {
        Write-Host '      API is up.'
    } else {
        Write-Host '      The API did not come up. Look at the Frontly API window for the error.' -ForegroundColor Yellow
        exit 1
    }
}

# ---------- 2. The ngrok tunnel ----------
$task = Get-ScheduledTask -TaskName 'Frontly API tunnel' -ErrorAction SilentlyContinue
if (-not $task) {
    Write-Host "[2/3] The 'Frontly API tunnel' task is not set up yet. Run cloud-setup-run.cmd once." -ForegroundColor Yellow
    exit 1
}
$domain = if ($task.Actions[0].Arguments -match 'https://([^\s"]+)') { $Matches[1] } else { $null }
if ($task.State -eq 'Disabled') { Enable-ScheduledTask -TaskName 'Frontly API tunnel' | Out-Null }
if (-not (Get-Process ngrok -ErrorAction SilentlyContinue)) {
    Start-ScheduledTask -TaskName 'Frontly API tunnel'
    Write-Host "[2/3] Tunnel: started (https://$domain)."
} else {
    Write-Host "[2/3] Tunnel: already running (https://$domain)."
}
if (Wait-For "https://$domain/health" 45) {
    Write-Host '      The API answers through the tunnel.'
} else {
    Write-Host "      The API does not answer at https://$domain yet. See agent\logs\ngrok.log." -ForegroundColor Yellow
}

# ---------- 3. The cloud agent ----------
foreach ($line in Get-Content (Join-Path $agent '.env.local')) {
    if ($line -match '^\s*(LIVEKIT_URL|LIVEKIT_API_KEY|LIVEKIT_API_SECRET)\s*=\s*(.*?)\s*$') {
        Set-Item "env:$($Matches[1])" $Matches[2]
    }
}
Write-Host '[3/3] Cloud agent:'
if (Get-Command lk -ErrorAction SilentlyContinue) {
    Set-Location $agent
    $ErrorActionPreference = 'Continue'
    & lk agent status 2>&1 | ForEach-Object { "      $_" }
} else {
    Write-Host '      The LiveKit CLI (lk) is not installed, so the status cannot be shown.'
}

Write-Host ''
Write-Host 'Ready. The agent runs in LiveKit Cloud. If it shows Sleeping, the next call wakes it,'
Write-Host 'which adds 10-20 seconds before it answers that first call.'
