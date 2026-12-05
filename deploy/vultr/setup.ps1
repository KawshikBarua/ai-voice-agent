<#
.SYNOPSIS
  Sets up a new Vultr server for Frontly. Run once, from your PC:
    .\deploy\vultr\setup.ps1 -Server root@203.0.113.10 -Domain yourdomain.com
.DESCRIPTION
  1. Makes sure this PC can sign in to the server with its SSH key (it copies the key over if
     the server was created without it, asking for the root password once).
  2. Uploads the server scripts in this folder and runs setup-server.sh, which installs
     PostgreSQL 18, nginx and the firewall, creates the database, and writes every setting to
     /etc/frontly. Once the key works, password sign-in to the server is turned off.
  Safe to run again: the settings on the server are kept.
.PARAMETER KeepPasswordLogin
  Leave SSH password sign-in on.
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Domain,
    [switch]$KeepPasswordLogin
)

$ErrorActionPreference = 'Stop'
$Domain = ($Domain -replace '^https?://', '').Trim('/').ToLowerInvariant()
if ($Domain -notmatch '^[a-z0-9-]+(\.[a-z0-9-]+)+$') { throw "'$Domain' is not a domain name." }
if ($Domain -match '^(app|admin|www)\.') {
    throw "Give the bare domain (for example frontly.com), not $Domain. The app goes on app.<domain>."
}

# ---------- 1. Key sign-in ----------
$keyFile = Join-Path $env:USERPROFILE '.ssh\id_ed25519.pub'
function Test-KeyLogin {
    & ssh -o BatchMode=yes -o ConnectTimeout=15 -o StrictHostKeyChecking=accept-new $Server true 2>$null
    return ($LASTEXITCODE -eq 0)
}

if (-not (Test-KeyLogin)) {
    if (-not (Test-Path $keyFile)) {
        throw "This PC has no SSH key yet. Run: ssh-keygen -t ed25519   then run this again."
    }
    Write-Host "==> Copying your SSH key to $Server (enter the root password from the Vultr page)"
    # No double quotes in the remote command: Windows PowerShell 5.1 does not pass them through.
    Get-Content $keyFile | & ssh -o StrictHostKeyChecking=accept-new $Server `
        'umask 077; mkdir -p ~/.ssh; tr -d ''\r'' >> ~/.ssh/authorized_keys'
    if ($LASTEXITCODE) { throw 'Could not sign in to the server.' }
    if (-not (Test-KeyLogin)) { throw 'The key was copied, but key sign-in still fails.' }
}
Write-Host "==> Key sign-in to $Server works"

# ---------- 2. Upload and run ----------
# Linux needs LF line endings; a Windows checkout may have turned them into CRLF.
$stage = Join-Path $env:TEMP 'frontly-setup'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null
$files = 'setup-server.sh', 'release.sh', 'backup.sh', 'restore-database.sh',
         'frontly-api.service', 'frontly-admin.service', 'nginx.conf'
$utf8 = New-Object System.Text.UTF8Encoding $false
$staged = foreach ($name in $files) {
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $name)) -replace "`r`n", "`n"
    $target = Join-Path $stage $name
    [IO.File]::WriteAllText($target, $text, $utf8)
    $target
}

& ssh $Server 'mkdir -p /root/frontly && chmod 700 /root/frontly'
if ($LASTEXITCODE) { throw 'Could not create /root/frontly on the server.' }
& scp @staged "${Server}:/root/frontly/"
if ($LASTEXITCODE) { throw 'Upload failed.' }
Remove-Item $stage -Recurse -Force

$lock = if ($KeepPasswordLogin) { '' } else { ' --lock-passwords' }
Write-Host "==> Setting up the server (a few minutes)"
& ssh -t $Server "bash /root/frontly/setup-server.sh $Domain$lock"
if ($LASTEXITCODE) { throw 'Server setup failed (see the output above). It is safe to run this again.' }

Write-Host ''
Write-Host 'Done. Next (see deploy\vultr\README.md):'
Write-Host "  - only if you want your current data:  .\deploy\vultr\copy-database.ps1 -Server $Server"
Write-Host "  - publish:                             .\deploy\vultr\publish.ps1 -Server $Server -Domain $Domain"
