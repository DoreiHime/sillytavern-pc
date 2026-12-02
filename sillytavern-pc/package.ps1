<#
  Package the SillyTavern desktop app (WebView2 shell).
  dotnet publish -> dist-pc\SillyTavern\SillyTavern.exe
  plus server\st (SillyTavern + node_modules) and server\node (Node runtime).

  Usage:
    powershell -ExecutionPolicy Bypass -File package.ps1
    powershell -ExecutionPolicy Bypass -File package.ps1 -Zip
#>
param(
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$root = Split-Path -Parent $here
$payload = Join-Path $root 'sillytavern-desktop\vendor'
$dst = Join-Path $root 'dist-pc\SillyTavern'
$pub = Join-Path $here 'bin\Release\net10.0-windows\win-x64\publish'

if (-not (Test-Path (Join-Path $payload 'sillytavern\server.js'))) {
    throw "Missing SillyTavern payload: $payload\sillytavern"
}
if (-not (Test-Path (Join-Path $payload 'node\node.exe'))) {
    throw "Missing Node runtime: $payload\node"
}

Write-Host '==> dotnet publish' -ForegroundColor Cyan
Push-Location $here
try { dotnet publish -c Release -r win-x64 --self-contained true } finally { Pop-Location }

Write-Host '==> assemble dist-pc' -ForegroundColor Cyan
if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item (Join-Path $pub '*') $dst -Recurse -Force
Copy-Item (Join-Path $here 'usage.txt') $dst -Force
Copy-Item (Join-Path $here 'install.cmd') $dst -Force
Copy-Item (Join-Path $here 'install.ps1') $dst -Force
Copy-Item (Join-Path $here 'portable.cmd') $dst -Force
Copy-Item (Join-Path $here 'uninstall.cmd') $dst -Force

robocopy (Join-Path $payload 'sillytavern') (Join-Path $dst 'server\st') /E /NFL /NDL /NJH /NJS /NP /XD .git .github | Out-Null
robocopy (Join-Path $payload 'node') (Join-Path $dst 'server\node') /E /NFL /NDL /NJH /NJS /NP | Out-Null

$size = (Get-ChildItem $dst -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Done: {0} ({1:N0} MB)" -f $dst, $size) -ForegroundColor Green

if ($Zip) {
    $zipPath = Join-Path $root 'dist-pc\SillyTavern-PC-1.0.0.zip'
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Write-Host '==> zip' -ForegroundColor Cyan
    Compress-Archive -Path (Join-Path $dst '*') -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host ("Zip: {0} ({1:N0} MB)" -f $zipPath, ((Get-Item $zipPath).Length / 1MB)) -ForegroundColor Green
}
