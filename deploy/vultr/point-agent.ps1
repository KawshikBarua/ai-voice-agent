<#
.SYNOPSIS
  Points the voice agent on LiveKit Cloud at the Frontly API on the Vultr server.
.EXAMPLE
  .\deploy\vultr\point-agent.ps1 -Server root@203.0.113.10 -Domain yourdomain.com
.DESCRIPTION
  Run once HTTPS works on https://app.<Domain>. It gives the cloud agent the server's address and
  agent key (VoiceAgent__Secret in /etc/frontly/api.env) and restarts it, then removes the
  "Frontly API tunnel" task that let the cloud agent reach the API on this PC through ngrok.
  The LiveKit project and the agent come from agent\.env.local and agent\livekit.toml, as for
  agent\scripts\cloud-setup.ps1.
.PARAMETER KeepTunnel
  Leave the ngrok tunnel task on this PC alone.
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Domain,
    [switch]$KeepTunnel
)

$ErrorActionPreference = 'Stop'
$Domain = ($Domain -replace '^https?://', '').Trim('/').ToLowerInvariant()
$apiUrl = "https://app.$Domain"
$agent = (Resolve-Path (Join-Path $PSScriptRoot '..\..\agent')).Path

# Windows PowerShell turns a native tool's stderr into errors, and lk prints notices there;
# judge tools by exit code instead.
function Invoke-Native([string]$Name, [scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    & $Command 2>&1 | ForEach-Object {
        if ($_ -is [Management.Automation.ErrorRecord]) { $_.Exception.Message } else { $_ }
    }
    if ($LASTEXITCODE) { throw "$Name failed (exit $LASTEXITCODE)." }
}

# ---------- Is the API up, over HTTPS? ----------
try {
    $health = Invoke-WebRequest "$apiUrl/health" -UseBasicParsing -TimeoutSec 20
} catch {
    throw "$apiUrl/health does not answer. Publish first and turn on HTTPS (certbot), then run this again."
}
Write-Host "==> $apiUrl answers ($($health.StatusCode))"

# ---------- LiveKit project and CLI ----------
$settings = @{}
foreach ($line in Get-Content (Join-Path $agent '.env.local')) {
    if ($line -match '^\s*([A-Za-z0-9_]+)\s*=\s*(.*?)\s*$') { $settings[$Matches[1]] = $Matches[2] }
}
foreach ($name in 'LIVEKIT_URL', 'LIVEKIT_API_KEY', 'LIVEKIT_API_SECRET') {
    if (-not $settings[$name]) { throw "$name is missing from agent\.env.local." }
}
if (-not (Get-Command lk -ErrorAction SilentlyContinue)) {
    throw 'The LiveKit CLI is not installed: winget install LiveKit.LiveKitCLI, open a new terminal, run this again.'
}
$agentName = if ($settings['AGENT_NAME']) { $settings['AGENT_NAME'] } else { 'frontly-receptionist' }

# ---------- The server's agent key ----------
$agentKey = (& ssh $Server "sed -n 's/^VoiceAgent__Secret=//p' /etc/frontly/api.env" | Out-String).Trim()
if ($LASTEXITCODE -or $agentKey.Length -lt 32) { throw 'Could not read VoiceAgent__Secret from /etc/frontly/api.env on the server.' }

# ---------- Update the cloud agent ----------
$env:LIVEKIT_URL = $settings['LIVEKIT_URL']
$env:LIVEKIT_API_KEY = $settings['LIVEKIT_API_KEY']
$env:LIVEKIT_API_SECRET = $settings['LIVEKIT_API_SECRET']
# Outside the agent folder, so it is never uploaded with a build. The same set cloud-setup.ps1 gives.
$secrets = Join-Path $env:TEMP 'frontly-agent-secrets.env'
[IO.File]::WriteAllLines($secrets, [string[]]@(
    "FRONTLY_API_BASE_URL=$apiUrl",
    "FRONTLY_AGENT_KEY=$agentKey",
    "AGENT_NAME=$agentName",
    'AGENT_IDLE_PROCESSES=2'
))
# lk saves livekit.toml in the current folder, so run it from the agent folder.
Push-Location $agent
try {
    if (Test-Path (Join-Path $agent 'livekit.toml')) {
        Write-Host '==> Updating the cloud agent (lk agent update; it restarts)'
        Invoke-Native 'lk agent update' { lk agent update --secrets-file $secrets $agent }
    } else {
        Write-Host '==> Creating the cloud agent (lk agent create)'
        Invoke-Native 'lk agent create' { lk agent create --region us-east --secrets-file $secrets $agent }
    }
} finally {
    Pop-Location
    Remove-Item $secrets -ErrorAction SilentlyContinue
    Remove-Item Env:LIVEKIT_API_SECRET -ErrorAction SilentlyContinue
}

# ---------- Retire the tunnel to this PC ----------
if (-not $KeepTunnel -and (Get-ScheduledTask -TaskName 'Frontly API tunnel' -ErrorAction SilentlyContinue)) {
    Stop-ScheduledTask -TaskName 'Frontly API tunnel' -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName 'Frontly API tunnel' -Confirm:$false
    # Stopping the task leaves ngrok running; only the tunnel to the API's port is ended.
    Get-CimInstance Win32_Process -Filter "Name='ngrok.exe'" |
        Where-Object { $_.CommandLine -match 'http\s+5200\b' } |
        ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    Write-Host '==> Removed the "Frontly API tunnel" task; ngrok no longer exposes this PC.'
}

Write-Host ''
Write-Host "Done. The cloud agent now uses $apiUrl. Check it: lk agent status (in the agent folder)"
