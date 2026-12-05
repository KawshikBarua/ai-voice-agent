<#
.SYNOPSIS
  Moves the voice agent from this PC to LiveKit Cloud, with the Frontly API reached through ngrok.

.DESCRIPTION
  Run once from the agent folder (re-running is safe):

    powershell -ExecutionPolicy Bypass -File .\scripts\cloud-setup.ps1 -Domain your-name.ngrok-free.app

  1. Registers the scheduled task "Frontly API tunnel": ngrok forwards https://<Domain> to the API on
     http://localhost:5200, starts at log-on with no window, and starts now. Its log: logs\ngrok.log.
  2. Checks the API answers through the tunnel. The API itself still has to be running on port 5200.
  3. Installs the LiveKit CLI with winget if it is missing.
  4. Deploys the agent to the LiveKit Cloud project in .env.local: `lk agent create` the first time
     (it writes livekit.toml), `lk agent deploy` after that. The agent's secrets are the API address,
     the agent key and name; LiveKit Cloud supplies its own LIVEKIT_* values.
  5. Once the cloud agent is deployed, removes the "Frontly voice agent" task and stops any worker
     still running on this PC, so every call goes to the cloud agent. `.\scripts\autostart.ps1`
     brings the local worker back.

  Each step is noted in logs\cloud-setup.log.
#>
param(
    [Parameter(Mandatory)][string]$Domain,
    [string]$Region = 'us-east',
    [int]$ApiPort = 5200
)

$ErrorActionPreference = 'Stop'
$agent = Split-Path $PSScriptRoot -Parent
$logDir = Join-Path $agent 'logs'
$logFile = Join-Path $logDir 'cloud-setup.log'
New-Item -ItemType Directory -Force $logDir | Out-Null
$Domain = ($Domain -replace '^https?://', '').TrimEnd('/')

function Note([string]$Line) {
    Add-Content -Path $logFile -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Line"
    Write-Host $Line
}

# Windows PowerShell turns a native tool's stderr into a terminating error once it is redirected, so
# run the tools whose output is read here with errors left to their exit code.
function Read-Native([scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    (& $Command 2>&1 | ForEach-Object { "$_" }) -join "`n"
}

# ---------- Settings from .env.local ----------
$settings = @{}
foreach ($line in Get-Content (Join-Path $agent '.env.local')) {
    if ($line -match '^\s*([A-Za-z0-9_]+)\s*=\s*(.*?)\s*$') { $settings[$Matches[1]] = $Matches[2] }
}
foreach ($name in 'LIVEKIT_URL', 'LIVEKIT_API_KEY', 'LIVEKIT_API_SECRET', 'FRONTLY_AGENT_KEY') {
    if (-not $settings[$name]) { throw "$name is missing from .env.local." }
}
$agentName = if ($settings['AGENT_NAME']) { $settings['AGENT_NAME'] } else { 'frontly-receptionist' }
Note "Setting up LiveKit Cloud for '$agentName' with the API at https://$Domain"

# ---------- 1. The tunnel ----------
$ngrok = (Get-Command ngrok -ErrorAction SilentlyContinue).Source
if (-not $ngrok) {
    $candidates = @('D:\ngrok\ngrok.exe', (Join-Path $HOME 'Downloads\ngrok-v3-stable-windows-amd64\ngrok.exe')) +
        @(Get-ChildItem 'D:\ngrok' -Filter ngrok.exe -Recurse -ErrorAction SilentlyContinue | ForEach-Object FullName)
    $ngrok = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
}
if (-not $ngrok) { throw 'Could not find ngrok.exe. Put it on PATH or in D:\ngrok, then run this again.' }
Note "ngrok: $ngrok"

$configCheck = Read-Native { & $ngrok config check }
$configPath = if ($configCheck -match 'at (\S.*?\.yml)') { $Matches[1] } else { $null }
if (-not $configPath -or -not (Select-String -Path $configPath -Pattern '^\s*authtoken:' -Quiet)) {
    throw ('ngrok has no authtoken yet. Copy yours from https://dashboard.ngrok.com/get-started/your-authtoken, ' +
        "run: & '$ngrok' config add-authtoken <your token>, then run this again.")
}

# --url replaced --domain in ngrok 3.16.
$versionText = Read-Native { & $ngrok version }
$version = if ($versionText -match '(\d+\.\d+\.\d+)') { [version]$Matches[1] } else { [version]'3.0.0' }
$domainFlag = if ($version -ge [version]'3.16.0') { '--url' } else { '--domain' }
$tunnelArgs = "http $ApiPort $domainFlag https://$Domain --log `"$(Join-Path $logDir 'ngrok.log')`""

# A tunnel left from an earlier run holds the domain; ngrok allows one per domain.
Get-CimInstance Win32_Process -Filter "Name='ngrok.exe'" |
    Where-Object { $_.CommandLine -match [regex]::Escape($Domain) } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force }

$user = "$env:USERDOMAIN\$env:USERNAME"
# conhost --headless gives ngrok a console with no window, as autostart.ps1 does for the worker.
$action = New-ScheduledTaskAction -Execute "$env:WINDIR\System32\conhost.exe" `
    -Argument "--headless `"$ngrok`" $tunnelArgs" -WorkingDirectory $agent
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Limited
# Normal priority (4): the default (7) is below normal, which is what starved the worker on this PC.
$taskSettings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -Priority 4 `
    -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable `
    -MultipleInstances IgnoreNew -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName 'Frontly API tunnel' -Action $action -Trigger $trigger -Principal $principal `
    -Settings $taskSettings -Force `
    -Description "Forwards https://$Domain to the Frontly API on port $ApiPort for the cloud voice agent." | Out-Null
Start-ScheduledTask -TaskName 'Frontly API tunnel'
Note "Started the 'Frontly API tunnel' task (it also starts at log-on)."

# ---------- 2. Is the API reachable through it? ----------
# Any answer without ngrok's own error header came from the API; a 401 here is expected.
$reached = $false
for ($try = 1; $try -le 6 -and -not $reached; $try++) {
    Start-Sleep -Seconds 5
    $headers = Read-Native {
        curl.exe -s -D - -o NUL --max-time 20 -H 'ngrok-skip-browser-warning: 1' `
            "https://$Domain/api/v1/voice/agent/by-number/config?to=0"
    }
    if ($headers -match 'HTTP/\S+ \d{3}' -and $headers -notmatch '(?i)ngrok-error-code') { $reached = $true }
}
if ($reached) {
    Note 'The API answers through the tunnel.'
} else {
    Note "WARNING: the API did not answer at https://$Domain. Start it on port $ApiPort; calls fail without it."
}

# ---------- 3. The LiveKit CLI ----------
if (-not (Get-Command lk -ErrorAction SilentlyContinue)) {
    Note 'Installing the LiveKit CLI (winget install LiveKit.LiveKitCLI)...'
    winget install --id LiveKit.LiveKitCLI -e
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' +
        [Environment]::GetEnvironmentVariable('Path', 'User')
    if (-not (Get-Command lk -ErrorAction SilentlyContinue)) {
        throw 'The LiveKit CLI did not install. Open a new terminal and run this again.'
    }
}
Note "LiveKit CLI: $(Read-Native { lk --version })"

# ---------- 4. Deploy ----------
# The CLI reads the project from these, as LiveKit's CI action does.
$env:LIVEKIT_URL = $settings['LIVEKIT_URL']
$env:LIVEKIT_API_KEY = $settings['LIVEKIT_API_KEY']
$env:LIVEKIT_API_SECRET = $settings['LIVEKIT_API_SECRET']

# Outside the agent folder, so it is never uploaded with the build. Two idle call processes: the
# default (half the cores) would start one per core of LiveKit's host.
$secrets = Join-Path $env:TEMP 'frontly-agent-secrets.env'
[IO.File]::WriteAllLines($secrets, [string[]]@(
    "FRONTLY_API_BASE_URL=https://$Domain",
    "FRONTLY_AGENT_KEY=$($settings['FRONTLY_AGENT_KEY'])",
    "AGENT_NAME=$agentName",
    'AGENT_IDLE_PROCESSES=2'
))
try {
    if (Test-Path (Join-Path $agent 'livekit.toml')) {
        Note 'Deploying a new version (lk agent deploy)...'
        lk agent deploy --secrets-file $secrets $agent
    } else {
        Note "Creating the cloud agent in $Region (lk agent create)..."
        lk agent create --region $Region --secrets-file $secrets $agent
    }
    if ($LASTEXITCODE) { throw "The LiveKit CLI failed (exit $LASTEXITCODE). The worker on this PC was left running." }
} finally {
    Remove-Item $secrets -ErrorAction SilentlyContinue
}
Note 'The cloud agent is deployed.'

# ---------- 5. Retire the worker on this PC ----------
if (Get-ScheduledTask -TaskName 'Frontly voice agent' -ErrorAction SilentlyContinue) {
    & (Join-Path $PSScriptRoot 'autostart.ps1') -Remove | ForEach-Object { Note "$_" }
}
# Ending run-worker.ts does not always end the worker it started, and a worker started by hand
# (npm run dev) would still take calls under the same name.
$local = Get-CimInstance Win32_Process -Filter "Name='node.exe'" | Where-Object {
    $_.CommandLine -match 'src[\\/]main\.ts\s+(dev|start)' -or $_.CommandLine -match [regex]::Escape($agent)
}
foreach ($proc in $local) { Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue }
Note "Stopped $(@($local).Count) agent process(es) on this PC."
Note 'Done. Calls now go to the cloud agent. Check it with: lk agent status'
