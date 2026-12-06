<#
.SYNOPSIS
  Builds Frontly on your PC and releases it to the Vultr server.
.EXAMPLE
  .\publish.ps1 -Server root@203.0.113.10 -Domain frontly.org
.PARAMETER SkipAdmin
  Leave the super admin console out.
.PARAMETER SkipLanding
  Leave the landing page out (if it is hosted somewhere else).
.PARAMETER PackageOnly
  Build the bundle and stop before uploading.
.PARAMETER AllowOutdatedRuntime
  Publish even though the .NET runtime it bundles is missing Microsoft's latest security release.
#>
param(
    [Parameter(Mandatory)][string]$Domain,
    [string]$Server,
    [switch]$SkipAdmin,
    [switch]$SkipLanding,
    [switch]$PackageOnly,
    [switch]$AllowOutdatedRuntime
)

$ErrorActionPreference = 'Stop'
if (-not $Server -and -not $PackageOnly) { throw 'Give -Server user@ip (or use -PackageOnly).' }
$repo   = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$stage  = Join-Path $env:TEMP 'frontly-publish'
$bundle = Join-Path $env:TEMP 'frontly-bundle.tar.gz'

# Windows PowerShell turns a native tool's stderr into errors; judge tools by exit code instead.
function Invoke-Native([string]$Name, [scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    & $Command 2>&1 | ForEach-Object {
        if ($_ -is [Management.Automation.ErrorRecord]) { $_.Exception.Message } else { $_ }
    }
    if ($LASTEXITCODE) { throw "$Name failed (exit $LASTEXITCODE)" }
}

function Build-Site([string]$Folder) {
    Push-Location (Join-Path $repo $Folder)
    try {
        Invoke-Native "$Folder npm ci" { npm ci }
        Invoke-Native "$Folder build" { npm run build }
    } finally { Pop-Location }
}

if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory $stage | Out-Null

Write-Host '==> Web app'
Build-Site 'frontend'

# Self-contained: the server needs no .NET installed.
$apps = @(@{ Name = 'api'; Project = 'AiReceptionist.Api' })
if (-not $SkipAdmin) { $apps += @{ Name = 'admin'; Project = 'AiReceptionist.SuperAdmin' } }
foreach ($app in $apps) {
    Write-Host "==> $($app.Project)"
    $out = Join-Path $stage $app.Name
    $project = Join-Path $repo "backend\$($app.Project)\$($app.Project).csproj"
    Invoke-Native 'dotnet publish' { dotnet publish $project -c Release -r linux-x64 --self-contained true -o $out }
    # Your development secrets must never reach the server.
    Remove-Item (Join-Path $out 'appsettings.Local.json'), (Join-Path $out 'appsettings.Development.json') -ErrorAction SilentlyContinue
}

# The bundle carries its own .NET runtime, so the server gets .NET security fixes only when this PC
# has them: the runtime bundled is the newest one the installed SDK knows of.
$runtimeConfig = Get-Content (Join-Path $stage 'api\AiReceptionist.Api.runtimeconfig.json') -Raw | ConvertFrom-Json
$bundled = [version]($runtimeConfig.runtimeOptions.includedFrameworks |
    Where-Object { $_.name -eq 'Microsoft.NETCore.App' }).version
try {
    $channel = "$($bundled.Major).$($bundled.Minor)"
    $latest = [version](Invoke-RestMethod -TimeoutSec 20 `
        "https://builds.dotnet.microsoft.com/dotnet/release-metadata/$channel/releases.json").'latest-runtime'
} catch {
    $latest = $null
    Write-Warning "Could not check for newer .NET $channel releases: $($_.Exception.Message)"
}
Write-Host "==> .NET runtime in the bundle: $bundled$(if ($latest) { " (latest: $latest)" })"
if ($latest -and $bundled -lt $latest) {
    $message = ".NET $latest has security fixes the bundle ($bundled) lacks. Update the SDK on this PC " +
        "(winget install Microsoft.DotNet.SDK.$($bundled.Major)), open a new terminal and publish again."
    if (-not $AllowOutdatedRuntime) { throw "$message Or add -AllowOutdatedRuntime." }
    Write-Warning $message
}

$webroot = Join-Path $stage 'api\wwwroot'
if (Test-Path $webroot) { Remove-Item $webroot -Recurse -Force }
Copy-Item (Join-Path $repo 'frontend\dist') $webroot -Recurse

if (-not $SkipLanding) {
    Write-Host '==> Landing page'
    $env:VITE_CONTENT_API = "https://$Domain"   # nginx passes /api/landing-content to the console
    try { Build-Site 'landing' } finally { Remove-Item Env:VITE_CONTENT_API }
    Copy-Item (Join-Path $repo 'landing\dist') (Join-Path $stage 'landing') -Recurse
}

# Windows' own tar: Git's GNU tar, if it comes first on PATH, reads "C:\..." as a remote host.
$tar = Join-Path $env:SystemRoot 'System32\tar.exe'
if (-not (Test-Path $tar)) { $tar = 'tar' }
Invoke-Native 'tar' { & $tar -czf $bundle -C $stage . }
Write-Host "==> Bundle: $bundle"
if ($PackageOnly) { exit 0 }

Write-Host "==> Uploading to $Server"
# release.sh goes up every time, so a fix to it reaches the server with the release it is for.
$release = Join-Path $env:TEMP 'release.sh'
[IO.File]::WriteAllText($release, ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'release.sh')) -replace "`r`n", "`n"),
    (New-Object System.Text.UTF8Encoding $false))
& scp $bundle $release "${Server}:/root/frontly/"
if ($LASTEXITCODE) { throw 'Upload failed.' }
Remove-Item $release
& ssh $Server 'bash /root/frontly/release.sh /root/frontly/frontly-bundle.tar.gz'
if ($LASTEXITCODE) { throw 'Release failed on the server (see the log above).' }
Write-Host "==> Done: https://app.$Domain"
