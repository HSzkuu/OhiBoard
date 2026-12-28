$ErrorActionPreference = 'Stop'
$stage = Join-Path $PSScriptRoot 'stage_pkg'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

# 1. Tiny root launcher OhiBoard.exe (starts app\OhiBoard.exe immediately with zero extraction!)
$launcherExe = Join-Path $PSScriptRoot 'OhiBoardLauncher.exe'
if (-not (Test-Path $launcherExe)) { throw "Missing $launcherExe" }
Copy-Item $launcherExe (Join-Path $stage 'OhiBoard.exe') -Force

# 2. Clean app\ subfolder holding multi-DLL .NET 10 ReadyToRun runtime (fast cold boot, spotless root!)
$srcApp = Resolve-Path (Join-Path $PSScriptRoot '..\OhiBoard\dist-net10-win-x64')
$appDir = Join-Path $stage 'app'
New-Item -ItemType Directory -Force -Path $appDir | Out-Null
Copy-Item "$srcApp\*" $appDir -Recurse -Force

# 3. Clean service\ subfolder
$svcExe = Join-Path $PSScriptRoot '..\CustomOneKeyStart\dist\CustomOneKeyStart.exe'
if (-not (Test-Path $svcExe)) { $svcExe = Join-Path $PSScriptRoot '..\dist\CustomOneKeyStart.exe' }
if (Test-Path $svcExe) {
    $svcDir = Join-Path $stage 'service'
    New-Item -ItemType Directory -Force -Path $svcDir | Out-Null
    Copy-Item $svcExe $svcDir -Force
    $svcSrcDir = Split-Path $svcExe -Parent
    $svcIni = Join-Path $svcSrcDir 'config.ini'
    if (-not (Test-Path $svcIni)) { $svcIni = Join-Path $PSScriptRoot '..\CustomOneKeyStart\config.ini' }
    if (Test-Path $svcIni) { Copy-Item $svcIni $svcDir -Force }
    $probeBat = Join-Path $svcSrcDir 'probe_camera.bat'
    if (-not (Test-Path $probeBat)) { $probeBat = Join-Path $PSScriptRoot '..\CustomOneKeyStart\probe_camera.bat' }
    if (Test-Path $probeBat) { Copy-Item $probeBat $svcDir -Force }
}

# 4. Clean docs\ subfolder
$docsDir = Join-Path $stage 'docs'
New-Item -ItemType Directory -Force -Path $docsDir | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'README_zh.txt') (Join-Path $docsDir '使用说明.txt') -Force

$zipPath = Join-Path $PSScriptRoot 'payload.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "Packaged root items:"
Get-ChildItem $stage | ForEach-Object { Write-Host ("  - {0}" -f $_.Name) }
Remove-Item $stage -Recurse -Force
Write-Host "Created payload.zip ($([math]::Round((Get-Item $zipPath).Length / 1MB, 2)) MB)"
