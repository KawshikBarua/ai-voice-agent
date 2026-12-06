<#
.SYNOPSIS
  Opens the super admin console, which has no public address, through an SSH tunnel.
.EXAMPLE
  .\deploy\vultr\admin.ps1 -Server root@203.0.113.10
.DESCRIPTION
  The console listens only on the server itself. This forwards http://localhost:<LocalPort> on
  your PC to it over SSH, opens your browser there, and keeps the tunnel open until you close
  this window or press Ctrl+C. Only a PC holding the server's SSH key can do this.
.PARAMETER LocalPort
  The port on your PC. Not 5300, so it never collides with a console running locally.
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [int]$LocalPort = 5301
)

$ErrorActionPreference = 'Stop'
if (Get-NetTCPConnection -LocalPort $LocalPort -State Listen -ErrorAction SilentlyContinue) {
    throw "Port $LocalPort on this PC is already in use (a tunnel still open in another window?). Use that one, or add -LocalPort 5302."
}

$ssh = Start-Process ssh -NoNewWindow -PassThru -ArgumentList @(
    '-N', '-o', 'ExitOnForwardFailure=yes', '-o', 'ServerAliveInterval=30',
    '-L', "${LocalPort}:127.0.0.1:5300", $Server)
try {
    $open = $false
    for ($i = 0; $i -lt 40 -and -not $ssh.HasExited; $i++) {
        if (Get-NetTCPConnection -LocalPort $LocalPort -State Listen -ErrorAction SilentlyContinue) { $open = $true; break }
        Start-Sleep -Milliseconds 500
    }
    if (-not $open) { throw 'The tunnel did not open (see the message above).' }

    # localhost, not 127.0.0.1: browsers keep the console's secure sign-in cookie on http://localhost.
    Start-Process "http://localhost:$LocalPort/"
    Write-Host "The console is open at http://localhost:$LocalPort"
    Write-Host 'Keep this window open while you use it. Press Ctrl+C or close the window to end it.'
    Wait-Process -Id $ssh.Id
} finally {
    if (-not $ssh.HasExited) { Stop-Process -Id $ssh.Id -Force -ErrorAction SilentlyContinue }
}
