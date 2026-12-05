<#
.SYNOPSIS
  Creates the Frontly tables in FrontlyDB on your PostgreSQL server and points both apps at it.

.DESCRIPTION
  1. Creates a login role "frontly" for the apps, with a new random password. The apps never
     use the admin account; this role owns the Frontly database and nothing else.
  2. Creates database FrontlyDB owned by that role, or hands an existing FrontlyDB to it.
  3. Creates the 32 tables, indexes and constraints from 01_schema.sql, signed in as the app
     role (skipped if they are already there). Frontly has no stored functions or triggers:
     all of its logic is in the application's own queries.
  4. Writes the connection string into the two git-ignored settings files:
       backend\AiReceptionist.Api\appsettings.Local.json
       backend\AiReceptionist.SuperAdmin\appsettings.Local.json
     Everything else in those files is kept. A copy of each is saved to %TEMP% first.

  Safe to run again: it gives the role a fresh password and updates both files to match.

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File database\postgresql\setup-local.ps1

.EXAMPLE
  # icarus on another host, port or admin login:
  powershell -ExecutionPolicy Bypass -File database\postgresql\setup-local.ps1 -DbHost 192.168.1.20 -Port 5433 -AdminUser postgres
#>
param(
    [string]$DbHost = 'localhost',
    [int]$Port = 5432,
    [string]$AdminUser = 'postgres',
    [string]$Database = 'FrontlyDB',
    [string]$AppUser = 'frontly'
)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$schema = Join-Path $PSScriptRoot '01_schema.sql'

foreach ($name in @($Database, $AppUser)) {
    if ($name -notmatch '^[A-Za-z_][A-Za-z0-9_]{0,62}$') { throw "'$name' is not a plain identifier (letters, digits, underscore)." }
}
if (-not (Test-Path $schema)) { throw "Cannot find $schema." }

# ---------------------------------------------------------------- psql
$psql = (Get-Command psql -ErrorAction SilentlyContinue).Source
if (-not $psql) {
    $psql = Get-ChildItem 'C:\Program Files\PostgreSQL\*\bin\psql.exe' -ErrorAction SilentlyContinue |
        Sort-Object { [int]($_.Directory.Parent.Name -replace '\D', '') } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}
if (-not $psql) { throw 'psql.exe was not found. Add PostgreSQL''s bin folder to PATH, or install the command line tools.' }

function Invoke-Psql([string]$User, [string]$Password, [string]$Db, [string]$Sql, [string]$File) {
    $env:PGPASSWORD = $Password
    # Windows PowerShell turns any stderr line from a native program into a terminating error
    # under 'Stop' (a harmless NOTICE included); the exit code is what decides here.
    $ErrorActionPreference = 'Continue'
    try {
        $common = @('-X', '-q', '-v', 'ON_ERROR_STOP=1', '-h', $DbHost, '-p', $Port, '-U', $User, '-d', $Db)
        # SQL goes in on stdin rather than the command line, so the new password is never in the process list.
        if ($File) { $out = & $psql @common -f $File 2>&1 }
        else { $out = $Sql | & $psql @common -t -A 2>&1 }
        if ($LASTEXITCODE -ne 0) { throw "psql failed ($User@$DbHost/$Db):`n$($out -join "`n")" }
        return $out
    }
    finally { Remove-Item Env:PGPASSWORD -ErrorAction SilentlyContinue }
}

Write-Host "PostgreSQL: $DbHost`:$Port   database: $Database   app login: $AppUser   ($psql)"
$secure = Read-Host "Password for admin login '$AdminUser'" -AsSecureString
$adminPassword = (New-Object System.Net.NetworkCredential('', $secure)).Password

# Hex, so it needs no quoting in SQL or in a connection string.
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
$bytes = New-Object byte[] 24
$rng.GetBytes($bytes)
$appPassword = -join ($bytes | ForEach-Object { $_.ToString('x2') })

# The server is sent only a SCRAM-SHA-256 verifier (what "\password" in psql does), so the
# password itself never reaches the server or its logs.
function Get-ScramVerifier([string]$Password) {
    $salt = New-Object byte[] 16
    $rng.GetBytes($salt)
    $kdf = [Security.Cryptography.Rfc2898DeriveBytes]::new($Password, $salt, 4096, [Security.Cryptography.HashAlgorithmName]::SHA256)
    $salted = $kdf.GetBytes(32)
    $hmac = [Security.Cryptography.HMACSHA256]::new($salted)
    $clientKey = $hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes('Client Key'))
    $serverKey = $hmac.ComputeHash([Text.Encoding]::ASCII.GetBytes('Server Key'))
    $storedKey = [Security.Cryptography.SHA256]::Create().ComputeHash($clientKey)
    'SCRAM-SHA-256$4096:{0}${1}:{2}' -f [Convert]::ToBase64String($salt), [Convert]::ToBase64String($storedKey), [Convert]::ToBase64String($serverKey)
}
$appVerifier = Get-ScramVerifier $appPassword

# ---------------------------------------------------------------- 1-2. role and database
Write-Host '==> Login role and database'
Invoke-Psql $AdminUser $adminPassword 'postgres' @"
\set app '$AppUser'
\set db '$Database'
\set pw '$appVerifier'
SELECT format('CREATE ROLE %I LOGIN PASSWORD %L', :'app', :'pw')
WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = :'app') \gexec
SELECT format('ALTER ROLE %I LOGIN PASSWORD %L', :'app', :'pw') \gexec
SELECT format('CREATE DATABASE %I OWNER %I', :'db', :'app')
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = :'db') \gexec
SELECT format('ALTER DATABASE %I OWNER TO %I', :'db', :'app') \gexec
"@ | Out-Null

# Anything already in an existing FrontlyDB (made by hand in pgAdmin, say) is handed to the app
# role too: at startup the apps check the schema, and only an owner may do that.
Invoke-Psql $AdminUser $adminPassword $Database @"
\set app '$AppUser'
GRANT USAGE, CREATE ON SCHEMA public TO :"app";
SELECT format('ALTER TABLE public.%I OWNER TO %I', tablename, :'app')
FROM pg_tables WHERE schemaname = 'public' AND tableowner <> :'app' \gexec
"@ | Out-Null
Remove-Variable adminPassword

# ---------------------------------------------------------------- 3. tables
Write-Host '==> Tables'
$exists = (Invoke-Psql $AppUser $appPassword $Database "SELECT to_regclass('public.organizations') IS NOT NULL;") -join ''
if ($exists.Trim() -eq 't') {
    Write-Host '    Already there; the apps bring them up to date at startup.'
}
else {
    Invoke-Psql $AppUser $appPassword $Database $null $schema | Out-Null
}
$summary = (Invoke-Psql $AppUser $appPassword $Database @"
SELECT count(*) || ' tables, ' ||
       (SELECT count(*) FROM pg_indexes WHERE schemaname = 'public') || ' indexes, encoding ' ||
       (SELECT pg_encoding_to_char(encoding) FROM pg_database WHERE datname = current_database())
FROM pg_tables WHERE schemaname = 'public';
"@) -join ''
Write-Host "    $($summary.Trim())"

# ---------------------------------------------------------------- 4. connection strings
Write-Host '==> Connection strings'
$connection = "Host=$DbHost;Port=$Port;Database=$Database;Username=$AppUser;Password=$appPassword"

function Set-ConnectionStrings([string]$Path, [hashtable]$Values) {
    $json = $null
    if (Test-Path $Path) {
        $backup = Join-Path ([IO.Path]::GetTempPath()) ("{0}.{1:yyyyMMddHHmmss}.bak" -f ($Path -replace '[\\/:]', '_'), (Get-Date))
        Copy-Item $Path $backup
        $text = Get-Content $Path -Raw
        if ($text -and $text.Trim()) {
            try { $json = $text | ConvertFrom-Json }
            catch { throw "$Path is not plain JSON (comments?). Set ConnectionStrings:AiDB there by hand to:`n$($Values['AiDB'])" }
        }
    }
    if (-not $json) { $json = [pscustomobject]@{} }
    if (-not $json.PSObject.Properties['ConnectionStrings']) {
        $json | Add-Member -NotePropertyName ConnectionStrings -NotePropertyValue ([pscustomobject]@{})
    }
    foreach ($key in $Values.Keys) {
        $json.ConnectionStrings | Add-Member -Force -NotePropertyName $key -NotePropertyValue $Values[$key]
    }
    $json | ConvertTo-Json -Depth 32 | Set-Content -Path $Path -Encoding UTF8
    Write-Host "    $Path"
}

# Windows PowerShell 5.1 would otherwise write any array in the file as {"value":[...],"Count":n}.
Remove-TypeData System.Array -ErrorAction SilentlyContinue

# Master is only for creating the database on first start; it exists now.
Set-ConnectionStrings (Join-Path $root 'backend\AiReceptionist.Api\appsettings.Local.json') @{ AiDB = $connection; Master = '' }
Set-ConnectionStrings (Join-Path $root 'backend\AiReceptionist.SuperAdmin\appsettings.Local.json') @{ AiDB = $connection }

Write-Host ''
Write-Host "Done. Start the API and the console as usual; they sign in to $Database as '$AppUser'."
