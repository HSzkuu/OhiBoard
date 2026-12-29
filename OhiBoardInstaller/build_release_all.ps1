param(
    [string]$Version = "1.9.0",
    [string]$PluginVersion = "1.2.0",
    [string]$DotnetExe = "C:\Users\HShiz\AppData\Local\Microsoft\dotnet-sdk10\dotnet.exe"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$boardProj = Join-Path $root "OhiBoard\OhiBoard.csproj"
$pluginProj = Join-Path $root "OhiBoard.ClassIslandPlugin\OhiBoard.ClassIslandPlugin.csproj"
$outDir = Join-Path $PSScriptRoot "output"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

Stop-Process -Name "OhiBoard*","OhiDesktop*" -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 300

Write-Host "=== [1/4] Building ClassIsland Plugin v$PluginVersion ===" -ForegroundColor Cyan
& $DotnetExe build $pluginProj -c Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$cipxSrc = Join-Path $root "OhiBoard.ClassIslandPlugin\cipx\OhiBoard.ClassIslandPlugin.cipx"
$cipxDst = Join-Path $outDir "OhiBoard.ClassIslandPlugin-$PluginVersion.cipx"
Copy-Item $cipxSrc $cipxDst -Force

Write-Host "=== [2/4] Publishing Layered Edition & Building Installer Setup ===" -ForegroundColor Cyan
& $DotnetExe publish $boardProj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o (Join-Path $root "OhiBoard\dist-net10-win-x64")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
cmd.exe /c "`"$(Join-Path $PSScriptRoot 'build_installer.bat')`""
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== [3/4] Packaging Portable Edition (ZIP) ===" -ForegroundColor Cyan
$portableStage = Join-Path $PSScriptRoot "portable-stage"
if (Test-Path $portableStage) { Remove-Item $portableStage -Recurse -Force }
$portableFolder = Join-Path $portableStage "OhiBoard-Portable-$Version-win-x64"
New-Item -ItemType Directory -Force -Path $portableFolder | Out-Null

$cleanDir = Join-Path $root "OhiBoard\dist-clean"
Copy-Item (Join-Path $cleanDir "*") -Destination $portableFolder -Recurse -Force
# Pre-create config\ folder so OhiBoard automatically runs in true Portable mode (stores settings locally!)
$portableCfgDir = Join-Path $portableFolder "config"
New-Item -ItemType Directory -Force -Path $portableCfgDir | Out-Null
Set-Content -Path (Join-Path $portableCfgDir ".portable") -Value "Portable mode enabled: settings.json is stored inside this folder." -Encoding UTF8
Set-Content -Path (Join-Path $portableFolder "使用说明-绿色便携版.txt") -Value @"
OhiBoard v$Version 绿色便携版（免安装，解压即用）
=================================================
1. 双击 OhiBoard.exe 即可直接启动无限白板与高拍展台（内置完整 .NET 10 运行时，无需目标电脑安装任何环境）。
2. 双击 OhiDesktop.exe 可启动桌面小组件（支持此电脑、U盘检测安全弹出、自定义快捷应用与一键开关白板）。
3. 根目录已内置 config\ 文件夹：所有设置与配置将自动保存在本目录的 config\ 内，拷贝到 U 盘即可随身带走！
4. 如需使用第三方插件，请直接将 .ohip / .dll 放入 plugins\ 目录，或在软件内「设置 → 插件扩展 → 安装插件」导入。
"@ -Encoding UTF8

$portableZip = Join-Path $outDir "OhiBoard-Portable-$Version-win-x64.zip"
if (Test-Path $portableZip) { Remove-Item $portableZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($portableStage, $portableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Remove-Item $portableStage -Recurse -Force

Write-Host "=== [4/4] Publishing Single-File Standalone EXE ===" -ForegroundColor Cyan
$singleStage = Join-Path $root "OhiBoard\dist-singlefile-win-x64"
if (Test-Path $singleStage) { Remove-Item $singleStage -Recurse -Force }
& $DotnetExe publish $boardProj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $singleStage
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$singleDst = Join-Path $outDir "OhiBoard-SingleFile-$Version-win-x64.exe"
Copy-Item (Join-Path $singleStage "OhiBoard.exe") $singleDst -Force

Write-Host "`n=== All Release Artifacts Ready in $outDir ===" -ForegroundColor Green
Get-ChildItem $outDir | Where-Object { $_.Name -like "*$Version*" -or $_.Name -like "*$PluginVersion*" } | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
