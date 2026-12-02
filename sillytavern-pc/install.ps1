# Install SillyTavern desktop build for the current user.
# Copies the app to %LOCALAPPDATA%\Programs\SillyTavern, creates Desktop and
# Start Menu shortcuts. User data stays in %LOCALAPPDATA%\SillyTavern.

$ErrorActionPreference = 'Stop'

$src = Split-Path -Parent $MyInvocation.MyCommand.Path
$dst = Join-Path $env:LOCALAPPDATA 'Programs\SillyTavern'

Write-Host "Source : $src"
Write-Host "Target : $dst"
Write-Host "Copying (about 540 MB, 20-60 s) ..."

New-Item -ItemType Directory -Force -Path $dst | Out-Null
robocopy $src $dst /E /NFL /NDL /NJH /NJS /NP /XF 'install.ps1' '*.zip' | Out-Null
if ($LASTEXITCODE -ge 8) {
    throw "robocopy failed with code $LASTEXITCODE"
}

$exe = Join-Path $dst 'SillyTavern.exe'
if (-not (Test-Path $exe)) {
    throw "SillyTavern.exe not found after copy: $exe"
}

$shell = New-Object -ComObject WScript.Shell

$desktopLnk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'SillyTavern.lnk'
$shortcut = $shell.CreateShortcut($desktopLnk)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $dst
$shortcut.IconLocation = "$exe,0"
$shortcut.Description = 'SillyTavern'
$shortcut.Save()
Write-Host "Desktop shortcut : $desktopLnk"

$startDir = Join-Path ([Environment]::GetFolderPath('Programs')) 'SillyTavern'
New-Item -ItemType Directory -Force -Path $startDir | Out-Null
$startLnk = Join-Path $startDir 'SillyTavern.lnk'
$shortcut = $shell.CreateShortcut($startLnk)
$shortcut.TargetPath = $exe
$shortcut.WorkingDirectory = $dst
$shortcut.IconLocation = "$exe,0"
$shortcut.Description = 'SillyTavern'
$shortcut.Save()
Write-Host "Start menu       : $startLnk"

Write-Host ''
Write-Host 'Done. Launch "SillyTavern" from the Desktop or Start Menu.'
Write-Host 'User data stays in %LOCALAPPDATA%\SillyTavern (removing the app does not delete it).'
