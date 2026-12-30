$ErrorActionPreference = 'Stop'

# Locate .NET 10 runtime root (works locally and on GitHub Actions!)
function Find-DotNet10Root {
    $candidates = @()
    if ($env:DOTNET_SDK10_ROOT) { $candidates += $env:DOTNET_SDK10_ROOT }
    $candidates += 'C:\Users\HShiz\AppData\Local\Microsoft\dotnet-sdk10'
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += (Split-Path $cmd.Source -Parent) }
    $candidates += 'C:\Program Files\dotnet'

    foreach ($c in $candidates | Select-Object -Unique) {
        if ($c -and (Test-Path (Join-Path $c 'shared\Microsoft.WindowsDesktop.App'))) {
            $v = Get-ChildItem (Join-Path $c 'shared\Microsoft.WindowsDesktop.App') -Directory -Filter '10.0.*' -ErrorAction SilentlyContinue |
                 Sort-Object Name -Descending | Select-Object -First 1
            if ($v) { return @{ Root = $c; Version = $v.Name } }
        }
    }
    throw "Could not locate .NET 10 WindowsDesktop runtime (shared\Microsoft.WindowsDesktop.App\10.0.*)"
}

function Patch-AppHostPath([string]$srcExe, [string]$dstExe, [string]$oldDllName, [string]$newRelPath) {
    $bytes = [IO.File]::ReadAllBytes($srcExe)
    $oldBytes = [Text.Encoding]::UTF8.GetBytes($oldDllName)
    $newBytes = [Text.Encoding]::UTF8.GetBytes($newRelPath)
    $found = -1
    for ($i = 0; $i -le $bytes.Length - $oldBytes.Length - 1; $i++) {
        $match = $true
        for ($j = 0; $j -lt $oldBytes.Length; $j++) {
            if ($bytes[$i + $j] -ne $oldBytes[$j]) { $match = $false; break }
        }
        if ($match -and $bytes[$i + $oldBytes.Length] -eq 0) {
            $found = $i
            break
        }
    }
    if ($found -lt 0) { throw "Could not find embedded '$oldDllName' path inside apphost $srcExe" }
    for ($k = 0; $k -lt $newBytes.Length; $k++) { $bytes[$found + $k] = $newBytes[$k] }
    $bytes[$found + $newBytes.Length] = 0
    [IO.File]::WriteAllBytes($dstExe, $bytes)
}

$dn = Find-DotNet10Root
$dotnetRoot = $dn.Root
$rtVer = $dn.Version
Write-Host "Using .NET 10 runtime $rtVer from $dotnetRoot"

$srcFdd = Resolve-Path (Join-Path $PSScriptRoot '..\OhiBoard\dist-net10-win-x64')
$launcherExe = Join-Path $PSScriptRoot 'OhiBoardLauncher.exe'
if (-not (Test-Path $launcherExe)) { throw "Missing $launcherExe" }

$stage = Join-Path $PSScriptRoot 'stage_pkg'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

# 1. Spotless root: ONLY OhiBoard.exe launcher (ZERO DLLs in root!)
Copy-Item $launcherExe (Join-Path $stage 'OhiBoard.exe') -Force

# 2. core\ -> ONLY OhiBoard core assembly + config JSONs + satellite locales
$coreDir = Join-Path $stage 'core'
$libsDir = Join-Path $stage 'libs'
$rtDir   = Join-Path $stage 'runtime'
New-Item -ItemType Directory -Force -Path $coreDir, $libsDir, $rtDir | Out-Null

Copy-Item (Join-Path $srcFdd 'OhiBoard.dll') $coreDir -Force
Copy-Item (Join-Path $srcFdd 'OhiBoard.deps.json') $coreDir -Force
Copy-Item (Join-Path $srcFdd 'OhiBoard.runtimeconfig.json') $coreDir -Force
foreach ($loc in @('zh-Hans', 'en')) {
    $locSrc = Join-Path $srcFdd $loc
    if (Test-Path $locSrc) { Copy-Item $locSrc (Join-Path $coreDir $loc) -Recurse -Force }
}

# 3. libs\ -> Third-party / ClassIsland IPC & ONNX Runtime DLLs (cleanly separated from core!)
Get-ChildItem $srcFdd -Filter '*.dll' | Where-Object { $_.Name -ne 'OhiBoard.dll' } | ForEach-Object {
    Copy-Item $_.FullName $libsDir -Force
}
$nativeDir = Join-Path $srcFdd 'runtimes\win-x64\native'
if (Test-Path $nativeDir) {
    Get-ChildItem $nativeDir -Filter '*.dll' | ForEach-Object {
        Copy-Item $_.FullName $libsDir -Force
    }
}

# 3b. models\ -> Built-in offline Apache 2.0 ONNX models (DocAligner + PP-LCNet orientation)
$srcModels = Join-Path $srcFdd 'models'
if (Test-Path $srcModels) {
    $modelsDir = Join-Path $stage 'models'
    New-Item -ItemType Directory -Force -Path $modelsDir | Out-Null
    Copy-Item (Join-Path $srcModels '*.onnx') $modelsDir -Force
}

# 4. runtime\ -> Official .NET 10 shared runtime + patched apphost (ZERO DLLs next to OhiBoard.exe!)
Patch-AppHostPath (Join-Path $srcFdd 'OhiBoard.exe') (Join-Path $rtDir 'OhiBoard.exe') 'OhiBoard.dll' '../core/OhiBoard.dll'

# Optional companion: OhiDesktop floating classroom dock (shares the exact same .NET 10 runtime!)
$srcDesktop = Join-Path $PSScriptRoot '..\OhiDesktop\dist-net10-win-x64'
if (Test-Path (Join-Path $srcDesktop 'OhiDesktop.exe')) {
    Copy-Item $launcherExe (Join-Path $stage 'OhiDesktop.exe') -Force
    Copy-Item (Join-Path $srcDesktop 'OhiDesktop.dll') $coreDir -Force
    Copy-Item (Join-Path $srcDesktop 'OhiDesktop.deps.json') $coreDir -Force
    Copy-Item (Join-Path $srcDesktop 'OhiDesktop.runtimeconfig.json') $coreDir -Force
    Patch-AppHostPath (Join-Path $srcDesktop 'OhiDesktop.exe') (Join-Path $rtDir 'OhiDesktop.exe') 'OhiDesktop.dll' '../core/OhiDesktop.dll'
}

$fxrVer = (Get-ChildItem (Join-Path $dotnetRoot 'host\fxr') -Directory -Filter '10.0.*' | Sort-Object Name -Descending | Select-Object -First 1).Name
$fxrDst = Join-Path $rtDir "host\fxr\$fxrVer"
New-Item -ItemType Directory -Force -Path $fxrDst | Out-Null
Copy-Item (Join-Path $dotnetRoot "host\fxr\$fxrVer\hostfxr.dll") $fxrDst -Force

$netCoreDst = Join-Path $rtDir "shared\Microsoft.NETCore.App\$rtVer"
$winDeskDst = Join-Path $rtDir "shared\Microsoft.WindowsDesktop.App\$rtVer"
New-Item -ItemType Directory -Force -Path $netCoreDst, $winDeskDst | Out-Null
Copy-Item (Join-Path $dotnetRoot "shared\Microsoft.NETCore.App\$rtVer\*") $netCoreDst -Recurse -Force
Copy-Item (Join-Path $dotnetRoot "shared\Microsoft.WindowsDesktop.App\$rtVer\*") $winDeskDst -Recurse -Force

# Strip non-zh-Hans/en foreign satellite folders from WindowsDesktop runtime to keep package lean
Get-ChildItem $winDeskDst -Directory | Where-Object { $_.Name -notin @('zh-Hans', 'en') } | Remove-Item -Recurse -Force

# Also mirror clean portable layout to ..\OhiBoard\dist-clean so direct testing has the exact same spotless layout!
$portableDir = Join-Path $PSScriptRoot '..\OhiBoard\dist-clean'
if (Test-Path $portableDir) { Remove-Item $portableDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $portableDir | Out-Null
Copy-Item "$stage\*" $portableDir -Recurse -Force

# 5. service\ -> Sunplus UVC arm-lift auto-start service
$svcExe = Join-Path $PSScriptRoot '..\dist\CustomOneKeyStart.exe'
if (Test-Path $svcExe) {
    $svcDir = Join-Path $stage 'service'
    New-Item -ItemType Directory -Force -Path $svcDir | Out-Null
    Copy-Item $svcExe $svcDir -Force
    $svcIni = Join-Path $PSScriptRoot '..\dist\config.ini'
    if (Test-Path $svcIni) { Copy-Item $svcIni $svcDir -Force }
    $probeBat = Join-Path $PSScriptRoot '..\dist\probe_camera.bat'
    if (Test-Path $probeBat) { Copy-Item $probeBat $svcDir -Force }
}

# 6. data\, docs\ & plugins\ -> Unified sibling user data directory (beside core\), user guide & plugins
$dataDir = Join-Path $stage 'data'
$docsDir = Join-Path $stage 'docs'
$pluginsDir = Join-Path $stage 'plugins'
New-Item -ItemType Directory -Force -Path `
    (Join-Path $dataDir 'config'), `
    (Join-Path $dataDir 'logs'), `
    (Join-Path $dataDir 'plugins'), `
    (Join-Path $dataDir 'plugin-configs'), `
    $docsDir, `
    $pluginsDir | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'README_zh.txt') (Join-Path $docsDir '使用说明.txt') -Force
Set-Content -Path (Join-Path $dataDir 'README.txt') -Encoding UTF8 -Value "OhiBoard 统一数据目录（与 core\ 同级，不再分散写入 AppData）：`r`n- config\         软件与 OhiDesktop 配置文件、点名名单、ClassIsland 桥接端口`r`n- logs\           Debug 全量运行日志（开启设置中的 Debug 日志后写入）`r`n- plugins\        用户导入的第三方插件`r`n- plugin-configs\ 插件持久化配置目录"
Set-Content -Path (Join-Path $pluginsDir 'README.txt') -Encoding UTF8 -Value "OhiBoard 插件目录：将第三方插件文件夹（含 plugin.json + *.dll）或单个插件 .dll 放入此处（或 data\plugins\），在 OhiBoard「系统设置 → 插件扩展」中点击「安装插件」或「重新扫描」即可启用。"
New-Item -ItemType Directory -Force -Path `
    (Join-Path $portableDir 'data\config'), `
    (Join-Path $portableDir 'data\logs'), `
    (Join-Path $portableDir 'data\plugins'), `
    (Join-Path $portableDir 'data\plugin-configs'), `
    (Join-Path $portableDir 'plugins') | Out-Null
Copy-Item (Join-Path $dataDir 'README.txt') (Join-Path $portableDir 'data\README.txt') -Force
Copy-Item (Join-Path $pluginsDir 'README.txt') (Join-Path $portableDir 'plugins\README.txt') -Force

$zipPath = Join-Path $PSScriptRoot 'payload.zip'
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)

Write-Host "Packaged root items (0 DLLs in root!):"
Get-ChildItem $stage | ForEach-Object { Write-Host ("  - {0}" -f $_.Name) }
Remove-Item $stage -Recurse -Force
Write-Host "Created payload.zip ($([math]::Round((Get-Item $zipPath).Length / 1MB, 2)) MB)"
