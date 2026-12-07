<#
.SYNOPSIS
  Shows who logged in to the server, who tried to, and whether anything needs a look.
.EXAMPLE
  .\deploy\vultr\security-check.ps1 -Server root@203.0.113.10
.DESCRIPTION
  Read-only: it changes nothing on the server. Lines marked [!!] are worth a look; the rest is
  how things should be, plus the background noise every public server gets from automated bots.
.PARAMETER Days
  How far back to look (1 to 30 days).
#>
param(
    [Parameter(Mandatory)][string]$Server,
    [ValidateRange(1, 30)][int]$Days = 7
)

$ErrorActionPreference = 'Stop'

# This PC's SSH keys, so the report can tell them apart from any other key that can log in.
$fingerprints = @(Get-ChildItem (Join-Path $env:USERPROFILE '.ssh') -Filter '*.pub' -ErrorAction SilentlyContinue |
    ForEach-Object { ((& ssh-keygen -lf $_.FullName) -split ' ')[1] } | Where-Object { $_ }) -join ','

Write-Host "Checking $Server (last $Days days)..."

# The check runs on the server as bash, sent as input with plain line ends (bash will not run a
# script with Windows line ends, and Windows PowerShell's own pipe would add them).
$script = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'security-check.sh')) -replace "`r`n", "`n"
$psi = New-Object Diagnostics.ProcessStartInfo 'ssh'
$psi.Arguments = "$Server ""bash -s -- $Days $fingerprints"""
$psi.UseShellExecute = $false
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.StandardOutputEncoding = [Text.Encoding]::UTF8
$p = [Diagnostics.Process]::Start($psi)
$errors = $p.StandardError.ReadToEndAsync()
$bytes = (New-Object Text.UTF8Encoding $false).GetBytes($script)
$p.StandardInput.BaseStream.Write($bytes, 0, $bytes.Length)
$p.StandardInput.Close()
$report = $p.StandardOutput.ReadToEnd()
$p.WaitForExit()
if (-not $report.Trim()) { throw "The server did not answer. $($errors.Result.Trim())" }

$warnings = 0
foreach ($line in $report -split "`n") {
    if ($line -like '## *') { Write-Host ''; Write-Host $line.Substring(3) -ForegroundColor Cyan }
    elseif ($line -like 'OK *') { Write-Host "  [ok] $($line.Substring(3))" -ForegroundColor Green }
    elseif ($line -like '!! *') { Write-Host "  [!!] $($line.Substring(3))" -ForegroundColor Yellow; $warnings++ }
    elseif ($line.Trim()) { Write-Host "       $line" }
}

Write-Host ''
if ($warnings -eq 0) {
    Write-Host 'Nothing needs your attention.' -ForegroundColor Green
} else {
    Write-Host "$warnings line(s) marked [!!] are worth a look. If one has no explanation you know of, get help." -ForegroundColor Yellow
}
