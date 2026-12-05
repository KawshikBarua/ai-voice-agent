<#
.SYNOPSIS
  Opens the Frontly dashboard on the ngrok address, with the API behind the same address.

.DESCRIPTION
  Double-click tunnel.cmd in the frontend folder, or run from the frontend folder:

    powershell -ExecutionPolicy Bypass -File .\scripts\tunnel.ps1 [-Domain name.ngrok-free.dev]

  1. Starts the API (dotnet run, http://localhost:5200) in its own window, unless it is running already.
  2. Starts the dashboard (npm run dev, http://localhost:5173) in its own window, unless it is running.
  3. Points the ngrok domain at the dashboard. Vite forwards /api/* to the API (see vite.config.js), so
     the dashboard, the cloud voice agent and LiveKit's webhooks all keep using the one address. The
     "Frontly API tunnel" task, which sends the domain straight to the API, is stopped while this runs:
     a free ngrok account allows one tunnel session at a time.
  4. Checks the dashboard and the API through the tunnel, prints the address and opens it.

  The domain is read from the "Frontly API tunnel" task when -Domain is not given; with neither, ngrok
  hands out a random address. Close the ngrok window to stop the tunnel. To send the domain back to the
  API alone, run the "Frontly API tunnel" task (it also starts at log-on). While this tunnel is up the
  voice agent reaches the API through Vite, so keep the dashboard window open too.

  Each step is noted in agent\logs\tunnel.log.
#>
param(
    [string]$Domain,
    [int]$ApiPort = 5200,
    [int]$WebPort = 5173
)

$ErrorActionPreference = 'Stop'
$frontend = Split-Path $PSScriptRoot -Parent
$root = Split-Path $frontend -Parent
$api = Join-Path $root 'backend\AiReceptionist.Api'
$logDir = Join-Path $root 'agent\logs'
New-Item -ItemType Directory -Force $logDir | Out-Null
$logFile = Join-Path $logDir 'tunnel.log'
$tunnelLog = Join-Path $logDir 'ngrok-dashboard.log'
$apiTask = 'Frontly API tunnel'

function Note([string]$Line) {
    Add-Content -Path $logFile -Value "[$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')] $Line"
    Write-Host $Line
}

# Windows PowerShell turns a native tool's stderr into a terminating error once it is redirected.
function Read-Native([scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    (& $Command 2>&1 | ForEach-Object { "$_" }) -join "`n"
}

# Node and Kestrel may listen on IPv4 or IPv6 localhost depending on the machine, so try both.
function Test-Port([int]$Port) {
    foreach ($family in 'InterNetwork', 'InterNetworkV6') {
        $address = if ($family -eq 'InterNetwork') { '127.0.0.1' } else { '::1' }
        $client = New-Object System.Net.Sockets.TcpClient([System.Net.Sockets.AddressFamily]$family)
        try {
            $attempt = $client.BeginConnect($address, $Port, $null, $null)
            if ($attempt.AsyncWaitHandle.WaitOne(700) -and $client.Connected) { return $true }
        } catch {
        } finally {
            $client.Close()
        }
    }
    return $false
}

function Wait-Port([int]$Port, [int]$Seconds) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-Port $Port) { return $true }
        Start-Sleep -Seconds 2
    }
    return $false
}

# Status line and headers of one request through the tunnel. The header skips ngrok's browser warning.
function Get-Head([string]$Url) {
    Read-Native { curl.exe -s -D - -o NUL --max-time 25 -H 'ngrok-skip-browser-warning: 1' $Url }
}
function Get-Status([string]$Head) {
    if ($Head -match 'HTTP/\S+ (\d{3})') { return [int]$Matches[1] }
    return 0
}

try {
    Note '---- Frontly dashboard + API over ngrok ----'

    # ---------- The ngrok domain ----------
    if (-not $Domain) {
        $task = Get-ScheduledTask -TaskName $apiTask -ErrorAction SilentlyContinue
        if ($task -and $task.Actions[0].Arguments -match 'https://([^\s"]+)') { $Domain = $Matches[1] }
    }
    if ($Domain) { $Domain = ($Domain -replace '^https?://', '').TrimEnd('/') }

    $ngrok = (Get-Command ngrok -ErrorAction SilentlyContinue).Source
    if (-not $ngrok) {
        $candidates = @('D:\ngrok\ngrok.exe', (Join-Path $HOME 'Downloads\ngrok-v3-stable-windows-amd64\ngrok.exe')) +
            @(Get-ChildItem 'D:\ngrok' -Filter ngrok.exe -Recurse -ErrorAction SilentlyContinue | ForEach-Object FullName)
        $ngrok = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    }
    if (-not $ngrok) { throw 'Could not find ngrok.exe. Put it on PATH or in D:\ngrok, then run this again.' }

    # ---------- 1. The API ----------
    if (Test-Port $ApiPort) {
        Note "The API is already running on port $ApiPort."
    } else {
        if (-not (Test-Path $api)) { throw "Could not find the API project at $api." }
        Note "Starting the API on port $ApiPort (dotnet run) in the 'Frontly API' window..."
        Start-Process -FilePath $env:ComSpec -WorkingDirectory $api `
            -ArgumentList '/k', 'title Frontly API && dotnet run --launch-profile AiReceptionist.Api'
        if (-not (Wait-Port $ApiPort 240)) {
            throw "The API did not start on port $ApiPort within 4 minutes. Check the 'Frontly API' window."
        }
        Note 'The API is up.'
    }

    # ---------- 2. The dashboard ----------
    if (Test-Port $WebPort) {
        Note "The dashboard is already running on port $WebPort."
    } else {
        $install = if (Test-Path (Join-Path $frontend 'node_modules')) { '' } else { 'npm install && ' }
        Note "Starting the dashboard on port $WebPort (npm run dev) in the 'Frontly dashboard' window..."
        Start-Process -FilePath $env:ComSpec -WorkingDirectory $frontend `
            -ArgumentList '/k', "title Frontly dashboard && $install npm run dev"
        if (-not (Wait-Port $WebPort 180)) {
            throw "The dashboard did not start on port $WebPort. Check the 'Frontly dashboard' window."
        }
        Note 'The dashboard is up.'
    }

    # ---------- 3. The tunnel ----------
    # A free ngrok account has one session, and the domain belongs to whichever session holds it. The
    # tunnel that sends it to the API alone is closed through ngrok's own local API first: a process
    # that is only killed keeps the domain online at ngrok for up to a minute, and the new tunnel is
    # then refused with "endpoint is already online".
    try {
        $open = (Invoke-RestMethod 'http://127.0.0.1:4040/api/tunnels' -TimeoutSec 3).tunnels
        foreach ($t in $open) {
            Invoke-RestMethod -Method Delete -TimeoutSec 5 `
                "http://127.0.0.1:4040/api/tunnels/$([uri]::EscapeDataString($t.name))" | Out-Null
            Note "Closed the running tunnel $($t.public_url) -> $($t.config.addr)."
        }
    } catch { }
    if (Get-ScheduledTask -TaskName $apiTask -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $apiTask -ErrorAction SilentlyContinue
    }
    $running = @(Get-CimInstance Win32_Process -Filter "Name='ngrok.exe'")
    foreach ($proc in $running) { Stop-Process -Id $proc.ProcessId -Force -ErrorAction SilentlyContinue }
    if ($running.Count) { Note "Stopped $($running.Count) ngrok process(es) that held the domain." }

    # Wait for ngrok to report the domain offline (ERR_NGROK_3200) before claiming it again.
    if ($Domain) {
        $deadline = (Get-Date).AddSeconds(75)
        do {
            $head = Get-Head "https://$Domain/"
            if ($head -match 'ERR_NGROK_3200' -or (Get-Status $head) -eq 0) { break }
            Start-Sleep -Seconds 3
        } while ((Get-Date) -lt $deadline)
    }

    # --url replaced --domain in ngrok 3.16.
    $versionText = Read-Native { & $ngrok version }
    $version = if ($versionText -match '(\d+\.\d+\.\d+)') { [version]$Matches[1] } else { [version]'3.0.0' }
    $domainFlag = if ($version -ge [version]'3.16.0') { '--url' } else { '--domain' }

    $ngrokArgs = @('http', "http://localhost:$WebPort", '--log', "`"$tunnelLog`"")
    if ($Domain) { $ngrokArgs += @($domainFlag, "https://$Domain") }
    Note "Opening the tunnel: $(if ($Domain) { "https://$Domain" } else { 'a random ngrok address' }) -> dashboard on port $WebPort"

    # In a window of its own: it shows the requests as they come in, and closing it stops the tunnel.
    # ngrok quits within seconds when it is refused, so a quick exit is tried again a few times.
    $publicUrl = $null
    for ($start = 1; $start -le 4 -and -not $publicUrl; $start++) {
        $tunnelProc = Start-Process -FilePath $ngrok -ArgumentList $ngrokArgs -PassThru
        for ($try = 1; $try -le 10 -and -not $publicUrl -and -not $tunnelProc.HasExited; $try++) {
            Start-Sleep -Seconds 2
            try {
                $publicUrl = (Invoke-RestMethod 'http://127.0.0.1:4040/api/tunnels' -TimeoutSec 3).tunnels |
                    Where-Object { $_.public_url -like 'https://*' } |
                    Select-Object -First 1 -ExpandProperty public_url
            } catch { }
        }
        if (-not $publicUrl) {
            $why = (Get-Content $tunnelLog -Tail 30 -ErrorAction SilentlyContinue | Select-String 'lvl=eror|ERR_NGROK' |
                Select-Object -Last 1).Line -replace '.*?(err=|msg=)', ''
            Note "ngrok did not open the tunnel (try $start of 4)$(if ($why) { ": $why" })"
            if (-not $tunnelProc.HasExited) { Stop-Process -Id $tunnelProc.Id -Force -ErrorAction SilentlyContinue }
            if ($start -lt 4) { Start-Sleep -Seconds 15 }
        }
    }
    if (-not $publicUrl) {
        throw "ngrok could not open the tunnel. If the domain is in use elsewhere (another PC, or ngrok started by hand), stop it there. See $tunnelLog."
    }
    Note "Tunnel open: $publicUrl"

    # ---------- 4. Check both through it ----------
    $pageHead = Get-Head "$publicUrl/"
    $pageOk = (Get-Status $pageHead) -eq 200 -and $pageHead -notmatch '(?i)ngrok-error-code'
    Note "Dashboard through the tunnel: $(if ($pageOk) { 'OK' } else { "NOT OK (HTTP $(Get-Status $pageHead))" })"

    # Anonymous, and answered by the API itself: a 200 here has gone tunnel -> Vite -> API and back.
    $apiHead = Get-Head "$publicUrl/api/v1/crypto/handshake"
    $apiOk = (Get-Status $apiHead) -eq 200 -and $apiHead -notmatch '(?i)ngrok-error-code'
    Note "API through the tunnel: $(if ($apiOk) { 'OK' } else { "NOT OK (HTTP $(Get-Status $apiHead))" })"

    Note ''
    Note "Dashboard:  $publicUrl"
    Note "API:        $publicUrl/api/v1"
    Note 'Keep the ngrok, dashboard and API windows open. Close the ngrok window to stop the tunnel.'
    if ($pageOk) { Start-Process $publicUrl }
    if (-not ($pageOk -and $apiOk)) { exit 1 }
} catch {
    Note "FAILED: $($_.Exception.Message)"
    exit 1
}
