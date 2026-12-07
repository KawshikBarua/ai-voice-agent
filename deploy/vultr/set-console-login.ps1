<#
.SYNOPSIS
  Changes the super admin console's sign-in (email and password) on the server.
.EXAMPLE
  .\deploy\vultr\set-console-login.ps1 -Server root@203.0.113.10 -Email you@example.com
.DESCRIPTION
  The console has no page for changing its own sign-in. This asks for the new password (twice,
  hidden) and changes the one super admin account in place, so it is also how to change that
  password later. The password reaches the server as input over SSH, never on a command line, and
  only its bcrypt hash is stored.
.PARAMETER DryRun
  Do everything, then undo it: checks that a change would work.
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$Email,
    [securestring]$Password,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$Email = $Email.Trim().ToLowerInvariant()
if ($Email -notmatch '^[^@\s'',"]+@[^@\s'',"]+\.[^@\s'',"]+$') { throw "'$Email' is not an email address." }

function ConvertTo-Plain([securestring]$Secure) {
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
}

# Runs SQL on the server's database, sent as UTF-8 input with plain line ends: psql's \ commands
# must not see a carriage return, and Windows PowerShell's own pipe would add one.
function Invoke-ServerSql([string]$Sql) {
    $psi = New-Object Diagnostics.ProcessStartInfo 'ssh'
    $psi.Arguments = "$Server ""cd / && sudo -u postgres psql -X -q -tA -F , -v ON_ERROR_STOP=1 -d frontly"""
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [Diagnostics.Process]::Start($psi)
    $errors = $p.StandardError.ReadToEndAsync()
    $bytes = (New-Object Text.UTF8Encoding $false).GetBytes(($Sql -replace "`r`n", "`n") + "`n")
    $p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
    $p.StandardInput.Close()
    $out = $p.StandardOutput.ReadToEnd()
    $p.WaitForExit()
    [pscustomobject]@{ ExitCode = $p.ExitCode; Output = $out.Trim(); Errors = $errors.Result.Trim() }
}

# Read before asking for anything: is there exactly one super admin, and is the email free?
$check = Invoke-ServerSql @"
SELECT (SELECT count(*) FROM users WHERE role = 'SuperAdmin' AND NOT isdeleted),
       (SELECT count(*) FROM users WHERE lower(email) = '$Email' AND role <> 'SuperAdmin' AND NOT isdeleted);
"@
if ($check.ExitCode -or $check.Output -notmatch '^(\d+),(\d+)$') {
    throw "Could not read the accounts on the server. $($check.Output) $($check.Errors)"
}
if ($Matches[1] -ne '1') { throw "Expected one super admin account on the server, found $($Matches[1])." }
if ($Matches[2] -ne '0') { throw "$Email already signs in to a business in the web app. Use another address for the console." }

if (-not $Password) {
    Write-Host "New console password for $Email (at least 12 characters; nothing shows as you type)."
    $Password = Read-Host 'Password' -AsSecureString
    $again = Read-Host 'Same password again' -AsSecureString
    if ((ConvertTo-Plain $Password) -cne (ConvertTo-Plain $again)) { throw 'The two passwords differ. Nothing was changed.' }
}
$plain = ConvertTo-Plain $Password
if ($plain.Length -lt 12) { throw 'Use at least 12 characters: this account controls every customer. Nothing was changed.' }

# The password is hashed in a statement of its own that cannot fail, so it never reaches the
# server's error log; the statements that could fail see only the hash. pgcrypto lives in a
# throwaway schema for the moment it is needed, as in restore-database.sh.
$sql = @"
BEGIN;
CREATE SCHEMA login_tmp;
CREATE EXTENSION pgcrypto SCHEMA login_tmp;
SELECT login_tmp.crypt('$($plain -replace "'", "''")', login_tmp.gen_salt('bf', 11)) AS hash \gset
DROP EXTENSION pgcrypto;
DROP SCHEMA login_tmp;
UPDATE users SET email = '$Email', passwordhash = :'hash', emailverified = true
 WHERE role = 'SuperAdmin' AND NOT isdeleted;
SELECT :ROW_COUNT = 1 AS one_row \gset
\if :one_row
$(if ($DryRun) { 'ROLLBACK;' } else { 'COMMIT;' })
\echo OK
\else
ROLLBACK;
\echo NOT CHANGED: the account was not found.
\endif
"@
$plain = $null
$result = Invoke-ServerSql $sql
$sql = $null
if ($result.ExitCode -or $result.Output -ne 'OK') {
    throw "The change failed on the server; nothing was changed. $($result.Output) $($result.Errors)"
}

if ($DryRun) { Write-Host 'Dry run: the change works, and was undone.'; exit 0 }
Write-Host ''
Write-Host "Done. Sign in to the console as $Email with the new password."
Write-Host 'Open it with the Frontly Admin shortcut (or .\deploy\vultr\admin.ps1). If you are signed in already, sign out first.'
