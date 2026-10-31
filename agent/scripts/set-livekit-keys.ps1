# Puts the LiveKit Cloud project's URL, API key and secret into both places that need them —
# agent/.env.local and the API's appsettings.Local.json (both git-ignored) — so the two can never
# disagree. Prompts for the values; the secret is typed hidden and never echoed.
#
#   powershell -ExecutionPolicy Bypass -File agent\scripts\set-livekit-keys.ps1
#
# Any value not passed as a parameter is asked for. Prefer the prompt for the secret: a parameter
# ends up in the shell's history.

param([string]$Url, [string]$ApiKey, [string]$ApiSecret)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$envPath = Join-Path $repo 'agent\.env.local'
$apiPath = Join-Path $repo 'backend\AiReceptionist.Api\appsettings.Local.json'

$url = $(if ($Url) { $Url } else { Read-Host 'LiveKit URL (wss://...livekit.cloud)' }).Trim()
$key = $(if ($ApiKey) { $ApiKey } else { Read-Host 'API key' }).Trim()
if ($ApiSecret) { $secret = $ApiSecret.Trim() }
else {
    $secure = Read-Host 'API secret' -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { $secret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim() }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

# The dashboard shows the project URL as https:// in some places and wss:// in others; the agent
# connects with wss://, and a trailing slash would end up in every request path.
$url = ($url -replace '^https://', 'wss://').TrimEnd('/')
if ($url -notmatch '^wss://[^/\s]+$') { throw "The URL should look like wss://your-project.livekit.cloud (got '$url')." }
if (-not $key -or -not $secret) { throw 'The API key and secret are both required.' }

# agent/.env.local — created from .env.example if it is missing. Values are set with a match
# evaluator, so a '$' in the secret is written as it is rather than read as a regex group.
if (-not (Test-Path $envPath)) { Copy-Item (Join-Path $repo 'agent\.env.example') $envPath }
$text = [IO.File]::ReadAllText($envPath)
foreach ($pair in @(@('LIVEKIT_URL', $url), @('LIVEKIT_API_KEY', $key), @('LIVEKIT_API_SECRET', $secret))) {
    $line = "$($pair[0])=$($pair[1])"
    $pattern = "(?m)^$($pair[0])=.*$"
    if ([regex]::IsMatch($text, $pattern)) {
        $text = [regex]::Replace($text, $pattern, [Text.RegularExpressions.MatchEvaluator] { param($m) $line })
    } else {
        $text = $text.TrimEnd() + "`n$line`n"
    }
}
[IO.File]::WriteAllText($envPath, $text)

# The API's appsettings.Local.json: only the LiveKit block changes.
$json = [IO.File]::ReadAllText($apiPath) | ConvertFrom-Json
if (-not $json.PSObject.Properties['LiveKit']) { $json | Add-Member -NotePropertyName LiveKit -NotePropertyValue ([pscustomobject]@{}) }
foreach ($pair in @(@('Url', $url), @('ApiKey', $key), @('ApiSecret', $secret))) {
    $json.LiveKit | Add-Member -NotePropertyName $pair[0] -NotePropertyValue $pair[1] -Force
}
[IO.File]::WriteAllText($apiPath, ($json | ConvertTo-Json -Depth 32))

Write-Host "Saved the LiveKit keys to:"
Write-Host "  $envPath"
Write-Host "  $apiPath"
