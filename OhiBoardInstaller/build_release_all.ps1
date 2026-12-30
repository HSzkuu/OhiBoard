param(
    [string]$Version = "1.12.02-20261230",
    [string]$PluginVersion = "1.2.0",
    [string]$DotnetExe = "C:\Users\HShiz\AppData\Local\Microsoft\dotnet-sdk10\dotnet.exe"
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
$boardProj = Join-Path $root "OhiBoard\OhiBoard.csproj"
$desktopProj = Join-Path $root "OhiDesktop\OhiDesktop.csproj"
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

Write-Host "=== [2/4] Publishing Layered Edition (OhiBoard + OhiDesktop) & Building Installer Setup ===" -ForegroundColor Cyan
& $DotnetExe publish $boardProj -c Release -r win-x64 --self-contained false -p:PublishReadyToRun=true -o (Join-Path $root "OhiBoard\dist-net10-win-x64")
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (Test-Path $desktopProj) {
    & $DotnetExe publish $desktopProj -c Release -r win-x64 --self-contained false -o (Join-Path $root "OhiDesktop\dist-net10-win-x64")
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
cmd.exe /c "`"$(Join-Path $PSScriptRoot 'build_installer.bat')`" `"$Version`""
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== [3/4] Packaging Portable Edition (ZIP) ===" -ForegroundColor Cyan
$portableStage = Join-Path $PSScriptRoot "portable-stage"
if (Test-Path $portableStage) { Remove-Item $portableStage -Recurse -Force }
$portableFolder = Join-Path $portableStage "OhiBoard-Portable-$Version-win-x64"
New-Item -ItemType Directory -Force -Path $portableFolder | Out-Null

$cleanDir = Join-Path $root "OhiBoard\dist-clean"
Copy-Item (Join-Path $cleanDir "*") -Destination $portableFolder -Recurse -Force
# Pre-create sibling data\ folder (beside core\) so all config/logs/plugins stay inside the app directory!
$portableDataCfgDir = Join-Path $portableFolder "data\config"
New-Item -ItemType Directory -Force -Path `
    $portableDataCfgDir, `
    (Join-Path $portableFolder "data\logs"), `
    (Join-Path $portableFolder "data\plugins"), `
    (Join-Path $portableFolder "data\plugin-configs") | Out-Null
Set-Content -Path (Join-Path $portableDataCfgDir ".portable") -Value "Unified data directory: all settings, debug logs, and plugins are stored in data\ beside core\." -Encoding UTF8
Set-Content -Path (Join-Path $portableFolder "使用说明-绿色便携版.txt") -Value @"
OhiBoard v$Version 绿色便携版（免安装，解压即用 · 书写流畅度第一优先级）
=======================================================================
1. 双击 OhiBoard.exe 即可直接启动无限白板与高拍展台（内置完整 .NET 10 运行时，无需目标电脑安装任何环境）。
2. 双击 OhiDesktop.exe 可启动桌面小组件（支持此电脑、U盘检测安全弹出、自定义快捷应用与一键开关白板）。
3. 根目录已与 core\ 同级内置 data\ 统一数据目录：
   - data\config\         所有白板/展台/OhiDesktop 配置文件与班级名单（不写入 AppData，U 盘即拷即走！）
   - data\logs\           Debug 全量运行日志（在「设置 → 性能与调试」开启后记录书写/展台/渲染详情）
   - data\plugins\        用户导入的第三方插件（也可放入根目录 plugins\）
   - data\plugin-configs\ 插件持久化数据
4. 首次在新电脑启动时，会自动弹出「新设备性能实测」向导，用 OhiBoard 真实算法评估设备并优化至最流畅书写体验。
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

# Auto-generate update.json manifest (with exact SHA-256 & sizes for China CDN mirror auto-updates!)
$setupDst = Join-Path $outDir "OhiBoard-Setup-$Version.exe"
$tag = "v$Version"
$dlBase = "https://github.com/HSzkuu/OhiBoard/releases/download/$tag"
function Build-AssetEntry([string]$filePath) {
    $fi = Get-Item $filePath
    $hash = (Get-FileHash -Path $filePath -Algorithm SHA256).Hash.ToLowerInvariant()
    return [ordered]@{
        fileName = $fi.Name
        url = "$dlBase/$($fi.Name)"
        sizeBytes = $fi.Length
        sha256 = $hash
    }
}
$manifest = [ordered]@{
    version = $Version
    tag = $tag
    publishedAt = (Get-Date).ToString("yyyy-MM-ddTHH:mm:ssK")
    releasePageUrl = "https://github.com/HSzkuu/OhiBoard/releases/tag/$tag"
    notes = @"
• 高刷屏真 VSync 帧率解锁与平滑动效：新增 HighResFramePacer 按需 1ms 高精度时钟 + 滚轮时间驱动平滑缩放 + 展台 4K 过渡动画临时 GPU 缓存，严格贴合 DWM 原生 VSync（144Hz 屏实测 144.0 FPS / 6.94ms），静止 1.5s 自动省电
• 性能 HUD 升级：按 RenderingTime 帧去重、200ms 短窗统计真实活跃帧率、静止显示「静止省电 · NHz VSync 就绪」，并完整展示 P99 帧时间、Max 最大卡顿与 GC 次数
• 升级 13 项全真高压实机跑分套件（支持「实机短测」与「极限跑分」+ 0–1200 综合评分 + 六段式超详细 Markdown 报告与帧时间直方图）：直接驱动真实白板/展台/文件库界面完成全 6 笔刷、单笔 40,000 点、万笔写满宽幅漫游与深度缩放、满屏掌擦撤销、白板选择工具与 6 高清贴图 360° 互动、多页高负载快翻、边写边异步自动保存、4K 全景导出、真实 4K 展台+识纸+Direct2D 批注、展台漫游/360°自由旋转/缩放/选择与笔迹随动、500 份文件库冷热缓存、连续切展台泄漏审计与课堂续航测试
• 修复展台高频连续切换时的句柄累积（取消重叠的 2.8s 全屏重申任务 + 节流无设备重复枚举 + 异步 MediaFoundation 枚举消除首次滑入展台卡顿 + 释放 D3D11/COM 同步句柄）
• 空间瓦片 GPU 缓存与零 GC 流式保存：白板已提交笔迹升级为 1024×1024 空间瓦片分桶 + 硬性显存上限封顶 + 16 笔热尾缓冲 + 分帧重光栅化，彻底杜绝万笔写满漫游显存/内存暴涨；.ohib 异步保存升级为零 DTO 流式 Utf8JsonWriter，万笔撤销升级为 O(1) 精准增量更新，文件库改为每帧 12 卡分批构建
"@
    setup = Build-AssetEntry $setupDst
    portable = Build-AssetEntry $portableZip
    singleFile = Build-AssetEntry $singleDst
}
$manifestJson = $manifest | ConvertTo-Json -Depth 5
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText((Join-Path $outDir "update.json"), $manifestJson, $utf8NoBom)
$repoManifestPath = Join-Path $root "OhiBoard-GitHub\update.json"
if (Test-Path (Split-Path -Parent $repoManifestPath)) {
    [System.IO.File]::WriteAllText($repoManifestPath, $manifestJson, $utf8NoBom)
}

Write-Host "`n=== All Release Artifacts Ready in $outDir ===" -ForegroundColor Green
Get-ChildItem $outDir | Where-Object { $_.Name -like "*$Version*" -or $_.Name -like "*$PluginVersion*" } | Select-Object Name, @{N='SizeMB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize
