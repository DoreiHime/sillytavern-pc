param(
    [string]$Repo = 'DoreiHime/sillytavern-pc',
    [string]$ExpectedUser = 'DoreiHime'
)

$ErrorActionPreference = 'Stop'

function Fail([string]$Message) {
    Write-Host "FAIL: $Message" -ForegroundColor Red
    exit 1
}

$who = gh api user --jq '.login' 2>$null
if ($LASTEXITCODE -ne 0 -or $who -ne $ExpectedUser) {
    Fail "GitHub active account is '$who', expected '$ExpectedUser'"
}

$status = gh auth status 2>&1 | Out-String
if ($status -notmatch [regex]::Escape($ExpectedUser)) {
    Fail 'gh auth status does not show the expected account'
}

$repoJson = gh repo view $Repo --json nameWithOwner,owner,visibility 2>$null
if ($LASTEXITCODE -ne 0) {
    Fail "Repository $Repo is not accessible or does not exist yet"
}
$repoObj = $repoJson | ConvertFrom-Json
if ($repoObj.owner.login -ne $ExpectedUser) {
    Fail "Repository owner is '$($repoObj.owner.login)', expected '$ExpectedUser'"
}
$collabJson = gh api "repos/$Repo/collaborators" 2>$null
if ($LASTEXITCODE -ne 0) {
    Fail "Cannot read collaborators for $Repo"
}
$collaborators = @($collabJson | ConvertFrom-Json | ForEach-Object { $_.login })
$extra = @($collaborators | Where-Object { $_ -ne $ExpectedUser })
if ($extra.Count -gt 0) {
    Fail "Unexpected collaborators: $($extra -join ', ')"
}

$root = Split-Path -Parent $PSScriptRoot
$files = Get-ChildItem $root -Recurse -File -Force |
    Where-Object { $_.FullName -notmatch '\\.git\\' -and $_.Name -ne 'verify_release.ps1' -and $_.Name -ne '.npmrc' }

$blockedDirs = $files | Where-Object {
    $allowedTemplateCard = $_.Name -eq 'default_Assistant.png' -and
        $_.FullName -match '\\sillytavern-desktop\\vendor\\sillytavern\\data\\default-user\\characters\\default_Assistant\.png$'
    (-not $allowedTemplateCard) -and
        ($_.FullName -match '\\node_modules\\|\\data\\default-user\\|\\dist-pc\\|\\userdata\\|\\bin\\|\\obj\\')
}
if ($blockedDirs) {
    Fail "Blocked build/user-data paths present: $($blockedDirs[0].FullName)"
}

$patterns = @(
    'sk-(?:proj-)?[A-Za-z0-9_-]{24,}',
    'AIza[0-9A-Za-z_-]{20,}',
    'AQ\.[A-Za-z0-9_-]{20,}',
    '246810',
    'C:\\Users\\',
    'Dorei Hime'
)
$binaryExtensions = @('.png', '.jpg', '.jpeg', '.webp', '.gif', '.ico', '.ttf', '.woff', '.woff2', '.model', '.bin', '.pack', '.zip', '.db')
$hits = @()
foreach ($file in $files) {
    if ($file.Length -gt 8MB) { continue }
    if ($binaryExtensions -contains $file.Extension.ToLowerInvariant()) { continue }
    try {
        $text = Get-Content $file.FullName -Raw -ErrorAction Stop
    } catch {
        continue
    }
    foreach ($pattern in $patterns) {
        if ($text -match $pattern) {
            $hits += "$($file.FullName) :: $pattern"
        }
    }
}
if ($hits.Count -gt 0) {
    Write-Host 'Sensitive pattern matches:' -ForegroundColor Red
    $hits | ForEach-Object { Write-Host "  $_" }
    exit 1
}

Write-Host "PASS: account=$who repo=$Repo collaborators=$($collaborators -join ', ')" -ForegroundColor Green
Write-Host "PASS: scanned $($files.Count) files" -ForegroundColor Green
