<#
.SYNOPSIS
  Copies the PostgreSQL database on this PC to the Vultr server, replacing what is there.
.EXAMPLE
  .\deploy\vultr\copy-database.ps1 -Server root@203.0.113.10
.DESCRIPTION
  Run it after setup.ps1 and, ideally, before the first publish. It takes the database named in
  backend\AiReceptionist.Api\appsettings.Local.json, leaves out the request log, and restores it on
  the server with frontly-restore-database, which first saves whatever the server had to
  /var/backups/frontly.

  Afterwards the demo accounts (superadmin@demo.com, admin@demo.com) have the server's own
  passwords (grep Seed__ /etc/frontly/api.env), everybody signs in again, and the LiveKit secret
  has to be entered again in the console. Other accounts keep the passwords they have here.
.PARAMETER Overwrite
  Replace the server's database even though it already holds real data.
.PARAMETER Settings
  A different appsettings file to read ConnectionStrings:AiDB from.
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [switch]$Overwrite,
    [string]$Settings
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Settings) { $Settings = Join-Path $repo 'backend\AiReceptionist.Api\appsettings.Local.json' }

# ---------- Which database ----------
$connection = (Get-Content $Settings -Raw | ConvertFrom-Json).ConnectionStrings.AiDB
if (-not $connection) { throw "No ConnectionStrings:AiDB in $Settings." }
$parts = @{}
foreach ($pair in $connection.Split(';')) {
    $i = $pair.IndexOf('=')
    if ($i -gt 0) { $parts[$pair.Substring(0, $i).Trim().ToLowerInvariant()] = $pair.Substring($i + 1).Trim() }
}
$dbHost = if ($parts['host']) { $parts['host'] } else { 'localhost' }
$port = if ($parts['port']) { $parts['port'] } else { '5432' }
foreach ($key in 'database', 'username', 'password') {
    if (-not $parts[$key]) { throw "The AiDB connection string in $Settings has no $key." }
}

# The newest PostgreSQL client tools installed here. The server runs 18, which restores dumps
# from 18 and older.
$pgDump = Get-ChildItem 'C:\Program Files\PostgreSQL\*\bin\pg_dump.exe' -ErrorAction SilentlyContinue |
    Sort-Object { [int]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
if (-not $pgDump) { throw 'pg_dump.exe was not found under C:\Program Files\PostgreSQL.' }
$major = [int]$pgDump.Directory.Parent.Name
if ($major -gt 18) { throw "pg_dump $major makes dumps PostgreSQL 18 on the server cannot read." }

# ---------- Dump ----------
$dump = Join-Path $env:TEMP 'frontly-local.dump'
Write-Host "==> Dumping $($parts['database']) on ${dbHost}:$port"
$env:PGPASSWORD = $parts['password']
try {
    # The request log is the API's own diagnostics on this machine: no use on the server.
    & $pgDump.FullName -h $dbHost -p $port -U $parts['username'] -d $parts['database'] `
        --format=custom --no-owner --no-privileges --exclude-table-data=apirequestlogs --file=$dump
    if ($LASTEXITCODE) { throw "pg_dump failed (exit $LASTEXITCODE)." }
} finally {
    Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue
}
Write-Host ("    {0:N1} MB" -f ((Get-Item $dump).Length / 1MB))

# ---------- Restore on the server ----------
try {
    Write-Host "==> Uploading to $Server"
    & scp $dump "${Server}:/root/frontly/local.dump"
    if ($LASTEXITCODE) { throw 'Upload failed.' }
    $flag = if ($Overwrite) { ' --overwrite' } else { '' }
    & ssh $Server "frontly-restore-database /root/frontly/local.dump$flag"
    if ($LASTEXITCODE) { throw 'The copy failed (see above). Unless it got as far as "Switching over", the server keeps the database it had.' }
} finally {
    Remove-Item $dump -ErrorAction SilentlyContinue
}
Write-Host ''
Write-Host 'Copied. The demo accounts now use the server passwords:'
Write-Host "  ssh $Server `"grep Seed__ /etc/frontly/api.env`""
