<#
.SYNOPSIS
  Builds the tenant API with the frontend inside it and uploads it to a MonsterASP free site.

.DESCRIPTION
  The free plan is one website and one database, so the API serves the built SPA from wwwroot
  and the SuperAdmin console and landing page are not deployed.

  First run: creates appsettings.Local.json here (git-ignored) with generated secrets and stops
  so you can paste in the database connection string and site address.
  Needs: the site's Web Deploy profile (Control Panel -> your site -> Deploy -> WebDeploy ->
  Download publish profile) saved in this folder. Profiles are git-ignored.

.PARAMETER PackageOnly
  Build the package into .publish and stop before uploading.
#>
param([switch]$PackageOnly)

$ErrorActionPreference = 'Stop'
$here      = $PSScriptRoot
$repo      = Resolve-Path (Join-Path $here '..\..')
$stage     = Join-Path $here '.publish'
$settings  = Join-Path $here 'appsettings.Local.json'
$template  = Join-Path $here 'appsettings.Local.json.example'

# Windows PowerShell turns a native tool's stderr into terminating errors whenever output is
# redirected (a log, a Run button), and npm and dotnet both write warnings there. Judge them by
# exit code instead.
function Invoke-Native([string]$Name, [scriptblock]$Command) {
    $ErrorActionPreference = 'Continue'
    & $Command 2>&1 | ForEach-Object {
        if ($_ -is [Management.Automation.ErrorRecord]) { $_.Exception.Message } else { $_ }
    }
    if ($LASTEXITCODE) { throw "$Name failed (exit $LASTEXITCODE)" }
}

function New-Secret([int]$Length) {
    $bytes = New-Object byte[] ($Length * 2)
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    ([Convert]::ToBase64String($bytes) -replace '[+/=]', '').Substring(0, $Length)
}

# ---------- Hosted settings ----------
if (-not (Test-Path $settings)) {
    $text = [IO.File]::ReadAllText($template)
    $text = $text.Replace('__JWT_SECRET__', (New-Secret 64)).Replace('__ADMIN_KEY__', (New-Secret 64))
    $text = $text.Replace('__ADMIN_PASSWORD__', (New-Secret 20)).Replace('__SUPERADMIN_PASSWORD__', (New-Secret 20))
    [IO.File]::WriteAllText($settings, $text)
    Write-Host "Created $settings with generated secrets."
    Write-Host "Fill in the two PASTE_ values (connection string, site address), then run this again."
    exit 1
}

$hosted = Get-Content $settings -Raw | ConvertFrom-Json
if ($hosted.ConnectionStrings.AiDB -like 'PASTE_*' -or $hosted.Cors.AllowedOrigins[0] -like 'PASTE_*') {
    $missing = "Fill in ConnectionStrings:AiDB and Cors:AllowedOrigins in $settings first."
    if (-not $PackageOnly) { throw $missing }
    Write-Warning $missing
}

# ---------- Build ----------
Write-Host '==> Building the frontend'
Push-Location (Join-Path $repo 'frontend')
try {
    if (-not (Test-Path 'node_modules')) { Invoke-Native 'npm ci' { npm ci } }
    Invoke-Native 'Frontend build' { npm run build }
} finally { Pop-Location }

Write-Host '==> Publishing the API'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
# Workstation GC: the free plan's app pool has 256 MB, and server GC sizes its heaps for a machine.
Invoke-Native 'dotnet publish' {
    dotnet publish (Join-Path $repo 'backend\AiReceptionist.Api\AiReceptionist.Api.csproj') -c Release -o $stage `
        -p:ServerGarbageCollection=false -p:ConcurrentGarbageCollection=false
}

Copy-Item (Join-Path $repo 'frontend\dist') (Join-Path $stage 'wwwroot') -Recurse
Copy-Item $settings (Join-Path $stage 'appsettings.Local.json')

Write-Host "==> Package ready in $stage"
if ($PackageOnly) { exit 0 }

# ---------- Upload (Web Deploy) ----------
$profileFile = Get-ChildItem $here -Filter '*.publishSettings' | Select-Object -First 1
if (-not $profileFile) {
    throw "No .publishSettings file in $here. Download it from Control Panel -> your site -> Deploy -> WebDeploy."
}
$deployProfile = ([xml](Get-Content $profileFile.FullName -Raw)).publishData.publishProfile |
    Where-Object { $_.publishMethod -eq 'MSDeploy' } | Select-Object -First 1
if (-not $deployProfile) { throw "$($profileFile.Name) has no Web Deploy (MSDeploy) profile." }

$site = $deployProfile.msdeploySite
$url  = $deployProfile.publishUrl
# Same defaults Visual Studio applies: a bare host means the Web Management Service on 8172.
if ($url -notmatch '://') {
    if ($url -match ':\d+$') { $url = "https://$url" } else { $url = "https://${url}:8172" }
}
if ($url -notmatch 'msdeploy\.axd') { $url = $url.TrimEnd('/') + '/msdeploy.axd' }
if ($url -notmatch '\?site=') { $url = "${url}?site=$site" }

$msdeploy = @(
    "$env:ProgramFiles\IIS\Microsoft Web Deploy V3\msdeploy.exe",
    "${env:ProgramFiles(x86)}\IIS\Microsoft Web Deploy V3\msdeploy.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $msdeploy) { throw 'Web Deploy (msdeploy.exe) is not installed.' }

Write-Host "==> Uploading to $site"
# AppOffline swaps in app_offline.htm while files copy, so IIS lets go of the DLLs it has loaded.
# DoNotDeleteRule leaves alone anything on the server this package does not contain.
Invoke-Native 'Upload' {
    & $msdeploy -verb:sync "-source:contentPath=$stage" `
        "-dest:contentPath=$site,computerName=$url,userName=$($deployProfile.userName),password=$($deployProfile.userPWD),authType=Basic" `
        -enableRule:AppOffline -enableRule:DoNotDeleteRule
}

$siteUrl = $hosted.Cors.AllowedOrigins[0]
Write-Host "==> Deployed. Open $siteUrl (health check: $siteUrl/health)"
