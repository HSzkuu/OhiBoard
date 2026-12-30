param(
    [string]$Backends = "Wpf,D2D,SwapChain",
    [int]$Runs = 3,
    [double]$DurationSec = 4.0,
    [string]$InternalRes = "2560x1440",
    [string]$OutputRes = "native",
    [int]$Latency = 1,
    [string]$OutDir = "",
    [switch]$IncludeLatency2,
    [switch]$SkipBuild,
    [switch]$TestBoundaries
)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Resolve-Path (Join-Path $scriptDir '..\..')

# Locate .NET 10 SDK
$dotnetExe = 'dotnet'
$localSdk = 'C:\Users\HShiz\AppData\Local\Microsoft\dotnet-sdk10\dotnet.exe'
if (Test-Path $localSdk) { $dotnetExe = $localSdk }

$projPath = Join-Path $scriptDir 'OhiBoard.RenderBench.csproj'
$exePath  = Join-Path $scriptDir 'bin\Release\net10.0-windows\win-x64\OhiBoard.RenderBench.exe'

if (-not $SkipBuild) {
    Write-Host "=== Building OhiBoard.RenderBench (Release win-x64) ===" -ForegroundColor Cyan
    & $dotnetExe build $projPath -c Release -r win-x64
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not (Test-Path $exePath)) {
    throw "Benchmark executable not found at $exePath"
}

if ($TestBoundaries) {
    Write-Host "`n=== Running Phase 0 Boundary Tests (Direct2D + Wpf) ===" -ForegroundColor Cyan
    & $exePath --test-boundaries --backend Direct2D
    $d2dCode = $LASTEXITCODE
    & $exePath --test-boundaries --backend Wpf
    $wpfCode = $LASTEXITCODE
    if ($d2dCode -ne 0 -or $wpfCode -ne 0) { exit 1 }
    exit 0
}

# Use isolated temporary output workspace by default (never touches user settings/documents!)
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $OutDir = Join-Path ([IO.Path]::GetTempPath()) "OhiBoard_RenderBench_$stamp"
}
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# Detect current git commit SHA if available
$commitSha = 'local'
$gitDir = Join-Path $repoRoot 'OhiBoard-GitHub'
if (-not (Test-Path (Join-Path $gitDir '.git'))) { $gitDir = $repoRoot }
try {
    $sha = (& git -C $gitDir rev-parse --short HEAD 2>$null)
    if ($sha) { $commitSha = $sha.Trim() }
} catch {}

$backendList = @($Backends.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
if ($IncludeLatency2 -and ($backendList -contains 'SwapChain') -and ($backendList -notcontains 'SwapChain-L2')) {
    $backendList += 'SwapChain-L2'
}

Write-Host "`n=== Starting Rotated Multi-Backend Benchmark ===" -ForegroundColor Green
Write-Host "Backends : $($backendList -join ', ')"
Write-Host "Runs     : $Runs (rotated order ABC -> BCA -> CAB, independent process per run)"
Write-Host "Duration : ${DurationSec}s/scenario | Internal=$InternalRes | Output=$OutputRes | OutDir=$OutDir"

for ($r = 1; $r -le $Runs; $r++) {
    $offset = ($r - 1) % $backendList.Count
    $order = @()
    for ($i = 0; $i -lt $backendList.Count; $i++) {
        $order += $backendList[($i + $offset) % $backendList.Count]
    }
    Write-Host "`n--- Round $r / $Runs : $($order -join ' -> ') ---" -ForegroundColor Yellow

    foreach ($b in $order) {
        $effLatency = $Latency
        $effBackend = $b
        if ($b -eq 'SwapChain-L2') {
            $effBackend = 'SwapChain'
            $effLatency = 2
        }
        & $exePath --backend $effBackend --internal-res $InternalRes --output-res $OutputRes --latency $effLatency --duration-sec $DurationSec --run-index $r --out-dir $OutDir --commit $commitSha
        if ($LASTEXITCODE -ne 0) {
            Write-Warning "Backend $b round $r exited with code $LASTEXITCODE"
        }
        Start-Sleep -Milliseconds 600
    }
}

Write-Host "`n=== Merging Reports (CSV / JSON / Markdown) ===" -ForegroundColor Cyan
& $exePath --merge-dir $OutDir
Write-Host "Report directory : $OutDir" -ForegroundColor Green
Write-Host "Comparison table : $(Join-Path $OutDir 'comparison.md')"
Write-Host "Summary JSON     : $(Join-Path $OutDir 'summary.json')"
