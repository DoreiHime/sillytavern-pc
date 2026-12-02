<#
  Import the current web SillyTavern installation (config + user data + third-party
  extensions) into the desktop client's data directory.

  Source: any SillyTavern install folder that has config.yaml and data\default-user
  Target: the client's st folder (default: %LOCALAPPDATA%\SillyTavern\st)

  Usage:
    powershell -ExecutionPolicy Bypass -File import-web-data.ps1
    powershell -ExecutionPolicy Bypass -File import-web-data.ps1 -Source "D:\SillyTavern" -Target "D:\STClient\st"
    ... -IncludeBackups   # also copy data\default-user\backups (usually huge, not needed)

  The imported config is adjusted for the desktop build:
    listen: false, browserLaunch.enabled: false, skipContentCheck: true,
    extensions.autoUpdate: false
#>
param(
    [string]$Source = (Join-Path $env:USERPROFILE 'Documents\SillyTavern'),
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'SillyTavern\st'),
    [switch]$IncludeBackups
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path (Join-Path $Source 'config.yaml'))) {
    throw "No config.yaml under $Source - is this a SillyTavern folder?"
}

Write-Host "==> import from $Source"
Write-Host "==> into        $Target"

New-Item -ItemType Directory -Force -Path $Target | Out-Null

# 1) config.yaml: keep user settings, adjust the desktop-safe switches
$cfgTarget = Join-Path $Target 'config.yaml'
Copy-Item (Join-Path $Source 'config.yaml') $cfgTarget -Force
$cfg = Get-Content $cfgTarget -Raw
$cfg = [regex]::Replace($cfg, '(?m)^listen:[^\r\n]*$', 'listen: false')
$cfg = [regex]::Replace($cfg, '(browserLaunch:\s*\r?\n\s+enabled:\s*)true', '${1}false')
$cfg = [regex]::Replace($cfg, '(?m)^port:[^\r\n]*$', 'port: 8000')
$cfg = [regex]::Replace($cfg, '(?m)^skipContentCheck:[^\r\n]*$', 'skipContentCheck: true')
if ($cfg -notmatch '(?m)^skipContentCheck:') {
    $cfg = $cfg.TrimEnd() + "`nskipContentCheck: true`n"
}
$cfg = [regex]::Replace($cfg, '(extensions:\s*\r?\n\s+enabled:[^\r\n]*\r?\n\s+autoUpdate:\s*)true', '${1}false')
# Cap unlimited backup retention (the web install already had 200+ MB of backups)
$cfg = [regex]::Replace($cfg, '(?m)^(\s+)maxTotalBackups:[^\r\n]*$', '${1}maxTotalBackups: 200')
[System.IO.File]::WriteAllText($cfgTarget, $cfg, (New-Object System.Text.UTF8Encoding($false)))

# 2) user data (characters, chats, settings, worlds, presets, themes, backgrounds, secrets)
$dataArgs = @(
    (Join-Path $Source 'data\default-user'),
    (Join-Path $Target 'data\default-user'),
    '/E', '/NFL', '/NDL', '/NJH', '/NJS', '/NP',
    '/XF', 'content.log', '*.bak', '*.bak-*', '*.bak.*'
)
if (-not $IncludeBackups) {
    $dataArgs += @('/XD', 'backups')
}
robocopy @dataArgs | Out-Null

# 3) third-party extensions (e.g. JS-Slash-Runner)
$extSrc = Join-Path $Source 'public\scripts\extensions\third-party'
if (Test-Path $extSrc) {
    robocopy $extSrc (Join-Path $Target 'public\scripts\extensions\third-party') /E /NFL /NDL /NJH /NJS /NP /XD .git .github .vscode node_modules | Out-Null
}

# 4) summary
$size = (Get-ChildItem $Target -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
$chars = @(Get-ChildItem (Join-Path $Target 'data\default-user\characters') -Filter *.png -File -ErrorAction SilentlyContinue).Count
$chats = @(Get-ChildItem (Join-Path $Target 'data\default-user\chats') -Recurse -Filter *.jsonl -File -ErrorAction SilentlyContinue).Count
Write-Host ("Done: {0} ({1:N1} MB, {2} character cards, {3} chat files)" -f $Target, $size, $chars, $chats) -ForegroundColor Green
