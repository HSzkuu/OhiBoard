using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OhiBoard.Hardware;

public enum PerformanceTier
{
    UltraLight = 0,
    Balanced = 1,
    HighPerformance = 2
}

public enum CpuVendor
{
    Unknown = 0,
    Intel = 1,
    Amd = 2,
    Arm = 3
}

public enum GpuVendor
{
    Unknown = 0,
    Software = 1,
    Intel = 2,
    Amd = 3,
    Nvidia = 4
}

public sealed record GpuAdapterInfo(
    string Name,
    GpuVendor Vendor,
    uint VendorId,
    uint DeviceId,
    long DedicatedVramMb,
    long SharedMemoryMb,
    bool IsDiscrete,
    bool IsSoftware);

public sealed record DisplayEnvironmentInfo(
    int PhysicalWidth,
    int PhysicalHeight,
    int RefreshRateHz,
    double DpiScale,
    double ExactRefreshRateHz = 0.0)
{
    public double ExactHz => ExactRefreshRateHz >= 23.5 && ExactRefreshRateHz <= 540.0
        ? ExactRefreshRateHz
        : Math.Clamp(RefreshRateHz, 24, 540);
    public double FrameBudgetMs => 1000.0 / Math.Clamp(ExactHz, 23.5, 540.0);
    public long PixelCount => (long)PhysicalWidth * PhysicalHeight;
    public string RefreshRateLabel => Math.Abs(ExactHz - Math.Round(ExactHz)) > 0.02
        ? $"{ExactHz:0.00}Hz"
        : $"{RefreshRateHz}Hz";
    public string ShortLabel => $"{PhysicalWidth}×{PhysicalHeight}@{RefreshRateLabel} (DPI {DpiScale * 100:0}%)";
}

public sealed record HardwareTuningPlan(
    PerformanceTier EffectiveTier,
    string ModeLabel,
    int RecommendedCamWidth,
    int RecommendedCamHeight,
    int CamMaxPixelBudget,
    double CamMinPreferredFps,
    bool EnableCameraHardwareMft,
    bool EnableInkGpuCache,
    int CommittedCacheMinStrokes,
    double CommittedCacheMaxDimPx,
    double CommittedCacheMaxScale,
    int CommittedCacheDebounceMs,
    bool EnableLowLatencySyncInk,
    double LiveInkFlushIntervalMs,
    double MinPointSpacingPx,
    double SplineStraightFastPathPx,
    bool UseHighQualityVideoScaling,
    bool UseLowQualityVideoScaling,
    bool EnableCameraStationaryPowerSave,
    double CameraPowerSaveShortSec,
    double CameraPowerSaveDeepSec,
    double CameraPowerSaveDeepIntervalMs,
    bool EnableSlideAnimations,
    int NativeDisplayRefreshHz,
    int PaperDetectorGridWidth,
    int StrokesPerGpuBucket = 32,
    double GpuCacheVramBudgetMb = 192.0);

public sealed record SystemHardwareProfile(
    PerformanceTier DetectedTier,
    string TierLabel,
    CpuVendor CpuVendor,
    string CpuName,
    int LogicalCores,
    bool HasAvx2,
    double TotalRamGb,
    GpuAdapterInfo PrimaryGpu,
    IReadOnlyList<GpuAdapterInfo> AllGpus,
    DisplayEnvironmentInfo Display,
    HardwareTuningPlan AutoTuning,
    string SummaryText,
    string DetailedSummaryText)
{
    // Convenience properties kept compatible with earlier callers
    public PerformanceTier Tier => DetectedTier;
    public int RecommendedWidth => AutoTuning.RecommendedCamWidth;
    public int RecommendedHeight => AutoTuning.RecommendedCamHeight;
    public int MaxPixelBudget => AutoTuning.CamMaxPixelBudget;
    public double MinPreferredFps => AutoTuning.CamMinPreferredFps;
}

/// <summary>
/// Universal, zero-dependency Windows hardware profiler supporting ALL CPU &amp; GPU vendors:
/// - CPUs: Intel Core / Ultra / Celeron / Pentium / Atom / Xeon, AMD Ryzen / Athlon / FX / EPYC, ARM64
/// - GPUs (via native DXGI 1.1 CreateDXGIFactory1): NVIDIA GeForce/RTX/Quadro, AMD Radeon RX/Pro/APU (Vega/680M/780M),
///   Intel Arc Discrete (A/B-series) &amp; Integrated (UHD/Iris Xe), and Software Render Driver fallback.
/// Produces a concrete HardwareTuningPlan applied across canvas GPU caching, spline math, video scaling,
/// animations, paper vision, and camera resolution selection.
/// </summary>
public static class SystemPerformanceProfiler
{
    private static readonly Lazy<SystemHardwareProfile> CachedProfile = new(DetectCore);
    private static volatile DisplayEnvironmentInfo? _activeDisplayOverride;

    public static SystemHardwareProfile Current => CachedProfile.Value;

    /// <summary>
    /// Live display environment of the monitor currently hosting the OhiBoard window
    /// (supports 30Hz–240Hz+, multi-monitor mixed Hz, projector hot-plug &amp; display changes).
    /// </summary>
    public static DisplayEnvironmentInfo ActiveDisplay => _activeDisplayOverride ?? Current.Display;

    /// <summary>
    /// Refreshes ActiveDisplay for the given window handle (returns true if resolution, Hz, or DPI changed).
    /// </summary>
    public static bool RefreshActiveDisplay(IntPtr hwnd)
    {
        var prev = ActiveDisplay;
        var next = hwnd != IntPtr.Zero ? DetectDisplayForWindow(hwnd) : DetectPrimaryDisplay();
        _activeDisplayOverride = next;
        return prev.PhysicalWidth != next.PhysicalWidth
            || prev.PhysicalHeight != next.PhysicalHeight
            || prev.RefreshRateHz != next.RefreshRateHz
            || Math.Abs(prev.ExactHz - next.ExactHz) > 0.02
            || Math.Abs(prev.DpiScale - next.DpiScale) > 0.01;
    }

    /// <summary>
    /// Continuous refresh-rate &amp; CPU-aware live ink flush interval (29.97Hz–240Hz+ — never hardcodes fixed tiers,
    /// decouples high-Hz touch sampling from low-Hz displays, and never demotes PC tier just because screen is 30Hz!).
    /// </summary>
    public static double ComputeLiveInkFlushIntervalMs(int refreshRateHz, PerformanceTier tier, int logicalCores, bool isSoftwareGpu)
        => ComputeLiveInkFlushIntervalMs((double)refreshRateHz, tier, logicalCores, isSoftwareGpu);

    public static double ComputeLiveInkFlushIntervalMs(double refreshRateHz, PerformanceTier tier, int logicalCores, bool isSoftwareGpu)
    {
        double hz = Math.Clamp(refreshRateHz, 23.5, 540.0);
        double baseMs;
        if (hz <= 35)
        {
            // 29.97Hz / 30Hz: decouple 120–240Hz touch sampling from 33.33ms VSync; coalesce redraws while keeping tip ultra-fresh
            baseMs = 4.5;
        }
        else if (hz <= 55)
        {
            // 35..55Hz (e.g., 50Hz PAL/projector): linear 4.5 -> 4.2ms
            baseMs = 4.5 - (hz - 35.0) * (0.3 / 20.0);
        }
        else if (hz <= 65)
        {
            // 59.94Hz / 60Hz
            baseMs = 4.0;
        }
        else if (hz <= 75)
        {
            // 65..75Hz: 4.0 -> 3.5ms
            baseMs = 4.0 - (hz - 65.0) * (0.5 / 10.0);
        }
        else if (hz <= 90)
        {
            // 75..90Hz: 3.5 -> 3.0ms
            baseMs = 3.5 - (hz - 75.0) * (0.5 / 15.0);
        }
        else if (hz <= 120)
        {
            // 90..120Hz: 3.0 -> 2.5ms
            baseMs = 3.0 - (hz - 90.0) * (0.5 / 30.0);
        }
        else if (hz <= 144)
        {
            // 120..144Hz: 2.5 -> 2.0ms
            baseMs = 2.5 - (hz - 120.0) * (0.5 / 24.0);
        }
        else if (hz <= 165)
        {
            // 144..165Hz: 2.0 -> 1.8ms
            baseMs = 2.0 - (hz - 144.0) * (0.2 / 21.0);
        }
        else
        {
            // 165..240Hz+: 1.8 -> 1.5ms (floor 1.4ms)
            baseMs = Math.Clamp(1.8 - (hz - 165.0) * (0.3 / 75.0), 1.4, 1.8);
        }

        if (tier == PerformanceTier.UltraLight && (logicalCores <= 4 || isSoftwareGpu))
        {
            baseMs = Math.Min(5.5, baseMs + 1.0);
        }

        return Math.Round(baseMs, 2);
    }

    /// <summary>
    /// Resolves the active tuning plan given user's PerformanceMode override ("Auto", "UltraLight", "Balanced", "HighPerformance", "Extreme", "Custom").
    /// </summary>
    public static HardwareTuningPlan ResolveTuningPlan(string? performanceMode)
    {
        var prof = Current;
        PerformanceTier effective = performanceMode?.Trim().ToLowerInvariant() switch
        {
            "ultralight" or "low" or "powersave" => PerformanceTier.UltraLight,
            "balanced" => PerformanceTier.Balanced,
            "high" or "highperformance" or "extreme" or "ultra" => PerformanceTier.HighPerformance,
            _ => prof.DetectedTier
        };

        return BuildTuningPlan(effective, prof.PrimaryGpu, prof.LogicalCores, prof.TotalRamGb, ActiveDisplay,
            isExtreme: string.Equals(performanceMode, "Extreme", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Resolves the exact live tuning plan combining benchmark/preset defaults AND every granular user setting in AppSettings!
    /// </summary>
    public static HardwareTuningPlan ResolveTuningPlan(Models.AppSettings? settings)
    {
        if (settings == null) return Current.AutoTuning;
        var basePlan = ResolveTuningPlan(settings.PerformanceMode);

        // Apply all granular user overrides cleanly
        double spacing = settings.InkSampleSpacingMode switch
        {
            "Fine" => 0.58,
            "PowerSave" => 1.05,
            _ => 0.75
        };
        double straightFast = settings.InkSampleSpacingMode switch
        {
            "Fine" => 1.8,
            "PowerSave" => 3.0,
            _ => 2.2
        };

        bool useHighScale = settings.CameraScalingQuality switch
        {
            "Fant" => true,
            "Linear" or "LowQuality" => false,
            _ => basePlan.UseHighQualityVideoScaling
        };
        bool useLowScale = settings.CameraScalingQuality switch
        {
            "LowQuality" => true,
            "Linear" or "Fant" => false,
            _ => basePlan.UseLowQualityVideoScaling
        };

        (double shortSec, double deepSec, double deepMs) = settings.CameraPowerSaveAggression switch
        {
            "Aggressive" => (0.45, 1.5, 500.0),
            "Gentle" => (1.0, 4.0, 200.0),
            _ => (0.65, 2.2, 500.0)
        };

        int paperGrid = settings.PaperDetectorPrecision switch
        {
            "Fast" => 180,
            "High" => 260,
            _ => 220
        };

        bool realGpu = !Current.PrimaryGpu.IsSoftware;
        double maxTex = Math.Clamp(settings.InkCacheMaxTextureDim, 1280, 4096);
        double maxScale = maxTex >= 4096 ? 2.5 : (maxTex >= 3072 ? 2.0 : 1.4);

        return basePlan with
        {
            EnableCameraHardwareMft = settings.EnableCameraHardwareMft && realGpu,
            EnableInkGpuCache = settings.EnableInkGpuCache,
            CommittedCacheMinStrokes = Math.Clamp(settings.InkCacheMinStrokes, 2, 64),
            CommittedCacheMaxDimPx = maxTex,
            CommittedCacheMaxScale = maxScale,
            EnableLowLatencySyncInk = settings.EnableLowLatencySyncInk,
            MinPointSpacingPx = spacing,
            SplineStraightFastPathPx = straightFast,
            UseHighQualityVideoScaling = useHighScale,
            UseLowQualityVideoScaling = useLowScale,
            EnableCameraStationaryPowerSave = settings.EnableCameraStationaryPowerSave,
            CameraPowerSaveShortSec = shortSec,
            CameraPowerSaveDeepSec = deepSec,
            CameraPowerSaveDeepIntervalMs = deepMs,
            EnableSlideAnimations = settings.EnableTransitionAnimations,
            PaperDetectorGridWidth = paperGrid
        };
    }

    public static CameraResolutionOption? PickBestResolution(IReadOnlyList<CameraResolutionOption> supported, string? performanceMode = null)
    {
        if (supported == null || supported.Count == 0) return null;
        var plan = ResolveTuningPlan(performanceMode);

        CameraResolutionOption? best = null;
        double bestScore = double.NegativeInfinity;
        double targetPixels = (double)plan.RecommendedCamWidth * plan.RecommendedCamHeight;

        foreach (var opt in supported)
        {
            long px = (long)opt.Width * opt.Height;
            if (px <= 0) continue;

            double score = 0;

            // 1. Frame rate smoothness is king for interactive teaching (penalize sluggish <20fps streams heavily!)
            if (opt.Fps >= plan.CamMinPreferredFps) score += 220;
            else if (opt.Fps >= 20) score += 120;
            else if (opt.Fps >= 15) score -= 80;
            else score -= 320;

            // 2. Native 4:3 document camera aspect ratio bonus (A4 / B5 papers)
            double aspect = (double)opt.Width / Math.Max(1, opt.Height);
            if (Math.Abs(aspect - 4.0 / 3.0) < 0.06) score += 110;
            else if (Math.Abs(aspect - 16.0 / 9.0) < 0.06) score += 45;

            // 3. Hardware pixel budget adherence
            if (px <= plan.CamMaxPixelBudget)
            {
                double ratio = px / Math.Max(1.0, targetPixels);
                double closeness = 1.0 - Math.Min(1.5, Math.Abs(Math.Log2(Math.Max(0.125, ratio))));
                score += closeness * 165;
            }
            else
            {
                double overRatio = (double)px / Math.Max(1, plan.CamMaxPixelBudget);
                score -= 185 * overRatio;
            }

            // 4. Hardware-friendly video codec preference across Intel QSV / AMD VCN / NVIDIA NVDEC
            if (opt.NativeFormat.Equals("MJPEG", StringComparison.OrdinalIgnoreCase) ||
                opt.NativeFormat.Equals("NV12", StringComparison.OrdinalIgnoreCase))
            {
                score += 26;
            }
            else if (opt.NativeFormat.Equals("YUY2", StringComparison.OrdinalIgnoreCase) && px > 1_300_000)
            {
                score -= 35;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = opt;
            }
        }

        return best;
    }

    private static SystemHardwareProfile DetectCore()
    {
        string cpuName = ReadCpuBrandString();
        CpuVendor cpuVendor = DetectCpuVendor(cpuName);
        int cores = Math.Max(1, Environment.ProcessorCount);
        bool hasAvx2 = Vector256.IsHardwareAccelerated;
        double ramGb = ReadTotalRamGb();

        var allGpus = EnumerateDxgiAdapters();
        var primaryGpu = SelectPrimaryGpu(allGpus);
        var display = DetectPrimaryDisplay();

        int cpuScore = ScoreCpu(cpuName, cpuVendor, cores, hasAvx2);
        int gpuScore = ScoreGpu(primaryGpu);
        int ramScore = ramGb >= 14.5 ? 2 : (ramGb >= 7.0 ? 1 : 0);

        PerformanceTier tier;
        if (primaryGpu.IsSoftware || cpuScore <= 0 || ramScore == 0)
        {
            tier = PerformanceTier.UltraLight;
        }
        else if ((primaryGpu.IsDiscrete && gpuScore >= 2 && cpuScore >= 1 && ramScore >= 1) ||
                 (cpuScore >= 2 && gpuScore >= 1 && ramScore >= 2))
        {
            tier = PerformanceTier.HighPerformance;
        }
        else
        {
            tier = PerformanceTier.Balanced;
        }

        var plan = BuildTuningPlan(tier, primaryGpu, cores, ramGb, display);
        string tierLabel = tier switch
        {
            PerformanceTier.UltraLight => "轻量节能档",
            PerformanceTier.HighPerformance => "高性能画质档",
            _ => "主流均衡档"
        };

        string gpuBadge = FormatGpuShort(primaryGpu);
        string cpuShort = ShortCpuName(cpuName);
        string summary = $"本机：{cpuShort} ({cores}线程/{ramGb:0.#}GB) + {gpuBadge} · {display.PhysicalWidth}×{display.PhysicalHeight}@{display.RefreshRateHz}Hz → 推荐展台 {plan.RecommendedCamWidth}×{plan.RecommendedCamHeight}（{tierLabel}）";
        string detail =
            $"CPU：{cpuShort}（{cpuVendor} · {cores} 逻辑核心 · {(hasAvx2 ? "AVX2 矢量加速" : "基础 SIMD")}）\n" +
            $"GPU：{primaryGpu.Name}（{FormatGpuVendorTag(primaryGpu)} · 独显显存 {primaryGpu.DedicatedVramMb} MB）\n" +
            $"屏幕：{display.ShortLabel} · 内存 {ramGb:0.#} GB · 推荐档位：{tierLabel}（缓存上限 {(int)plan.CommittedCacheMaxDimPx}px · 展台 {plan.RecommendedCamWidth}×{plan.RecommendedCamHeight}）";

        return new SystemHardwareProfile(
            tier,
            tierLabel,
            cpuVendor,
            cpuName,
            cores,
            hasAvx2,
            ramGb,
            primaryGpu,
            allGpus,
            display,
            plan,
            summary,
            detail);
    }

    private static HardwareTuningPlan BuildTuningPlan(
        PerformanceTier tier,
        GpuAdapterInfo gpu,
        int cores,
        double ramGb,
        DisplayEnvironmentInfo display,
        bool isExtreme = false)
    {
        bool strongDiscrete = (gpu.IsDiscrete && gpu.DedicatedVramMb >= 3072 && !gpu.IsSoftware) || isExtreme;
        bool hasRealGpu = !gpu.IsSoftware && gpu.Vendor != GpuVendor.Unknown;
        int hz = Math.Clamp(display.RefreshRateHz, 24, 360);
        int longEdge = Math.Max(display.PhysicalWidth, display.PhysicalHeight);
        bool isLowResDisplay = display.PhysicalHeight <= 900;   // 720p / 768p / 900p
        bool isHighResDisplay = display.PhysicalHeight >= 1400; // 2K / 1440p / 4K

        // Continuous 29.97Hz–240Hz+ & CPU-aware live ink flush interval (never demotes PC tier due to 30Hz monitor!)
        double flushMs = ComputeLiveInkFlushIntervalMs(display.ExactHz, tier, cores, gpu.IsSoftware);

        // Display-aware GPU texture cache budget (never waste 4K VRAM on a 1080p/768p screen, and scale cleanly up to 4K!)
        double ultraLightTex = gpu.IsSoftware ? 1600.0 : (isLowResDisplay ? 1600.0 : 2048.0);
        double balancedTex = isLowResDisplay ? 2048.0 : (isHighResDisplay ? (gpu.DedicatedVramMb >= 2048 ? 3584.0 : 3072.0) : 2560.0);
        double highPerfTex = strongDiscrete
            ? (isHighResDisplay ? 4096.0 : 3584.0)
            : (isHighResDisplay ? 3584.0 : 3072.0);

        // Display-aware + hardware-aware camera stream resolution (always prefers crisp 4:3 A4 ratio without wasted downscaling)
        (int balCamW, int balCamH, int balBudget) = isLowResDisplay
            ? (1280, 960, 1_400_000)
            : (1600, 1200, 2_250_000);
        (int hpCamW, int hpCamH, int hpBudget) = isLowResDisplay
            ? (1600, 1200, 2_250_000)
            : (strongDiscrete && isHighResDisplay
                ? (2592, 1944, 5_200_000)
                : (2048, 1536, 3_400_000));

        return tier switch
        {
            PerformanceTier.UltraLight => new HardwareTuningPlan(
                EffectiveTier: PerformanceTier.UltraLight,
                ModeLabel: "极简节能档（低性能 CPU / 老旧显卡优先流畅）",
                RecommendedCamWidth: 1280,
                RecommendedCamHeight: 960,
                CamMaxPixelBudget: 1_350_000,
                CamMinPreferredFps: 24.0,
                EnableCameraHardwareMft: hasRealGpu,
                EnableInkGpuCache: true,
                CommittedCacheMinStrokes: 4,
                CommittedCacheMaxDimPx: ultraLightTex,
                CommittedCacheMaxScale: gpu.IsSoftware ? 1.0 : Math.Max(1.0, Math.Min(1.4, display.DpiScale)),
                CommittedCacheDebounceMs: 240,
                EnableLowLatencySyncInk: true,
                LiveInkFlushIntervalMs: flushMs,
                MinPointSpacingPx: 1.05,
                SplineStraightFastPathPx: 3.0,
                UseHighQualityVideoScaling: false,
                UseLowQualityVideoScaling: true,
                EnableCameraStationaryPowerSave: true,
                CameraPowerSaveShortSec: 0.45,
                CameraPowerSaveDeepSec: 1.5,
                CameraPowerSaveDeepIntervalMs: 500.0,
                EnableSlideAnimations: hasRealGpu,
                NativeDisplayRefreshHz: hz,
                PaperDetectorGridWidth: 180,
                StrokesPerGpuBucket: 16,
                GpuCacheVramBudgetMb: gpu.IsSoftware ? 48.0 : 64.0),

            PerformanceTier.HighPerformance => new HardwareTuningPlan(
                EffectiveTier: PerformanceTier.HighPerformance,
                ModeLabel: isExtreme
                    ? $"满血旗舰档（{FormatGpuVendorTag(gpu)} · {hz}Hz 原生刷新率）"
                    : (strongDiscrete
                        ? $"高性能独显档（{FormatGpuVendorTag(gpu)} · {hz}Hz 原生加速）"
                        : $"高性能画质档（多核处理器 + 核显 · {hz}Hz）"),
                RecommendedCamWidth: hpCamW,
                RecommendedCamHeight: hpCamH,
                CamMaxPixelBudget: hpBudget,
                CamMinPreferredFps: 24.0,
                EnableCameraHardwareMft: hasRealGpu,
                EnableInkGpuCache: true,
                CommittedCacheMinStrokes: strongDiscrete ? 14 : 10,
                CommittedCacheMaxDimPx: highPerfTex,
                CommittedCacheMaxScale: strongDiscrete ? Math.Max(2.0, display.DpiScale * 1.25) : Math.Max(1.5, display.DpiScale),
                CommittedCacheDebounceMs: 120,
                EnableLowLatencySyncInk: true,
                LiveInkFlushIntervalMs: flushMs,
                MinPointSpacingPx: isExtreme ? 0.58 : 0.65,
                SplineStraightFastPathPx: 1.8,
                UseHighQualityVideoScaling: strongDiscrete,
                UseLowQualityVideoScaling: false,
                EnableCameraStationaryPowerSave: true,
                CameraPowerSaveShortSec: isExtreme ? 1.0 : 0.65,
                CameraPowerSaveDeepSec: isExtreme ? 4.0 : 2.2,
                CameraPowerSaveDeepIntervalMs: isExtreme ? 200.0 : 500.0,
                EnableSlideAnimations: true,
                NativeDisplayRefreshHz: hz,
                PaperDetectorGridWidth: isExtreme ? 260 : 240,
                StrokesPerGpuBucket: strongDiscrete ? 64 : 32,
                GpuCacheVramBudgetMb: strongDiscrete ? 384.0 : 256.0),

            _ => new HardwareTuningPlan(
                EffectiveTier: PerformanceTier.Balanced,
                ModeLabel: $"主流均衡档（{FormatGpuVendorTag(gpu)} · {longEdge}p/{hz}Hz 自适应）",
                RecommendedCamWidth: balCamW,
                RecommendedCamHeight: balCamH,
                CamMaxPixelBudget: balBudget,
                CamMinPreferredFps: 24.0,
                EnableCameraHardwareMft: hasRealGpu,
                EnableInkGpuCache: true,
                CommittedCacheMinStrokes: 8,
                CommittedCacheMaxDimPx: balancedTex,
                CommittedCacheMaxScale: Math.Clamp(display.DpiScale * 1.15, 1.25, 2.0),
                CommittedCacheDebounceMs: 180,
                EnableLowLatencySyncInk: true,
                LiveInkFlushIntervalMs: flushMs,
                MinPointSpacingPx: 0.75,
                SplineStraightFastPathPx: 2.2,
                UseHighQualityVideoScaling: false,
                UseLowQualityVideoScaling: false,
                EnableCameraStationaryPowerSave: true,
                CameraPowerSaveShortSec: 0.65,
                CameraPowerSaveDeepSec: 2.2,
                CameraPowerSaveDeepIntervalMs: 500.0,
                EnableSlideAnimations: true,
                NativeDisplayRefreshHz: hz,
                PaperDetectorGridWidth: 220,
                StrokesPerGpuBucket: 32,
                GpuCacheVramBudgetMb: gpu.DedicatedVramMb >= 2048 ? 256.0 : 192.0)
        };
    }

    private static CpuVendor DetectCpuVendor(string cpuName)
    {
        if (cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Ryzen", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Athlon", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("EPYC", StringComparison.OrdinalIgnoreCase))
            return CpuVendor.Amd;
        if (cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Xeon", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Pentium", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Celeron", StringComparison.OrdinalIgnoreCase))
            return CpuVendor.Intel;
        if (RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm)
            return CpuVendor.Arm;
        return CpuVendor.Unknown;
    }

    private static int ScoreCpu(string cpuName, CpuVendor vendor, int cores, bool hasAvx2)
    {
        // Universal low-power CPU detection (Intel + AMD!)
        bool isLowPower =
            cpuName.Contains("Celeron", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Pentium", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Atom", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Athlon", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Sempron", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(cpuName, @"\b(N\d{2,4}|J\d{4}|A[4689]-\d{4}|E[12]-\d{4}|FX-\d{4}|m[357]-\d)\b", RegexOptions.IgnoreCase);

        if (isLowPower || cores <= 4 || !hasAvx2)
            return 0;

        // Universal high-performance CPU detection (Intel 12th+/Ultra/Xeon + AMD Ryzen 5/7/9 Zen2+/Threadripper/EPYC)
        bool isModernHigh =
            Regex.IsMatch(cpuName, @"\b(i[579]-1[2-9]\d{2,3}|Ultra\s+[579]|Ryzen\s+[579]\s+[4-9]\d{3}|Ryzen\s+AI|Threadripper|EPYC|Xeon)\b", RegexOptions.IgnoreCase);

        if (cores >= 12 || (isModernHigh && cores >= 10))
            return 2;

        return 1;
    }

    private static int ScoreGpu(GpuAdapterInfo gpu)
    {
        if (gpu.IsSoftware || gpu.Vendor == GpuVendor.Unknown) return 0;

        // Discrete GPUs from NVIDIA (GeForce/RTX/GTX/Quadro), AMD (Radeon RX/Pro), or Intel (Arc A/B series)
        if (gpu.IsDiscrete)
        {
            if (gpu.DedicatedVramMb >= 3500) return 3; // Mid/High dGPU: RTX/GTX, Radeon RX, Intel Arc A580/A750/B580
            if (gpu.DedicatedVramMb >= 1500) return 2; // Entry dGPU: MX350/450/550, GT1030, RX550/6400, Arc A310/A380
            return 1;
        }

        // High-performance modern APUs/iGPUs (AMD Radeon 680M/780M/880M/890M, Intel Arc Graphics iGPU / Iris Xe)
        if (Regex.IsMatch(gpu.Name, @"(780M|880M|890M|680M|Arc\(TM\)|Arc\s+Graphics|Iris\s+Xe)", RegexOptions.IgnoreCase))
            return 2;

        return 1;
    }

    private static string FormatGpuVendorTag(GpuAdapterInfo gpu)
    {
        if (gpu.IsSoftware) return "软件渲染";
        return gpu.Vendor switch
        {
            GpuVendor.Nvidia => gpu.IsDiscrete ? "NVIDIA 独显" : "NVIDIA GPU",
            GpuVendor.Amd => gpu.IsDiscrete ? "AMD Radeon 独显" : "AMD Radeon 核显",
            GpuVendor.Intel => gpu.IsDiscrete ? "Intel Arc 独显" : "Intel 核显",
            _ => "通用 GPU"
        };
    }

    private static string FormatGpuShort(GpuAdapterInfo gpu)
    {
        string n = gpu.Name
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        n = Regex.Replace(n, @"\s+", " ");
        if (n.Length > 26) n = n[..26].Trim();
        return gpu.IsDiscrete ? $"{n} ({gpu.DedicatedVramMb / 1024.0:0.#}G 独显)" : n;
    }

    private static GpuAdapterInfo SelectPrimaryGpu(IReadOnlyList<GpuAdapterInfo> adapters)
    {
        if (adapters.Count == 0)
            return new GpuAdapterInfo("未知显卡", GpuVendor.Unknown, 0, 0, 0, 0, false, false);

        return adapters
            .OrderByDescending(a => !a.IsSoftware)
            .ThenByDescending(a => a.IsDiscrete)
            .ThenByDescending(a => a.DedicatedVramMb)
            .ThenByDescending(a => ScoreGpu(a))
            .First();
    }

    #region Native DXGI 1.1 GPU Enumeration (Zero NuGet, <2ms)

    private static List<GpuAdapterInfo> EnumerateDxgiAdapters()
    {
        var list = new List<GpuAdapterInfo>();
        IntPtr factoryPtr = IntPtr.Zero;
        try
        {
            Guid iidFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");
            int hr = CreateDXGIFactory1(ref iidFactory1, out factoryPtr);
            if (hr < 0 || factoryPtr == IntPtr.Zero) return list;

            // IDXGIFactory1 vtable: IUnknown(0..2) + IDXGIObject(3..6) + IDXGIFactory(7..11) + EnumAdapters1(12)
            IntPtr vtable = Marshal.ReadIntPtr(factoryPtr);
            IntPtr enumAdapters1Ptr = Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size);
            var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(enumAdapters1Ptr);

            for (uint i = 0; i < 16; i++)
            {
                int ehr = enumAdapters1(factoryPtr, i, out IntPtr adapterPtr);
                if (ehr < 0 || adapterPtr == IntPtr.Zero) break;

                try
                {
                    // IDXGIAdapter1 vtable: IUnknown(0..2) + IDXGIObject(3..6) + IDXGIAdapter(7..9) + GetDesc1(10)
                    IntPtr aVtable = Marshal.ReadIntPtr(adapterPtr);
                    IntPtr getDesc1Ptr = Marshal.ReadIntPtr(aVtable, 10 * IntPtr.Size);
                    var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(getDesc1Ptr);

                    if (getDesc1(adapterPtr, out DXGI_ADAPTER_DESC1 desc) >= 0)
                    {
                        bool isSoftware = (desc.Flags & 2u) != 0 || desc.VendorId == 0x1414;
                        GpuVendor vendor = desc.VendorId switch
                        {
                            0x10DE => GpuVendor.Nvidia,
                            0x1002 => GpuVendor.Amd,
                            0x8086 => GpuVendor.Intel,
                            0x1414 => GpuVendor.Software,
                            _ => isSoftware ? GpuVendor.Software : GpuVendor.Unknown
                        };

                        long vramMb = (long)((ulong)desc.DedicatedVideoMemory / (1024UL * 1024UL));
                        long sharedMb = (long)((ulong)desc.SharedSystemMemory / (1024UL * 1024UL));
                        string name = desc.Description?.Trim() ?? "GPU";

                        // Discrete GPU heuristic across NVIDIA / AMD / Intel Arc:
                        // Dedicated VRAM >= 1024 MB OR explicit NVIDIA/Radeon RX/Intel Arc discrete model name
                        bool isDiscrete = !isSoftware && (
                            vramMb >= 1024 ||
                            vendor == GpuVendor.Nvidia ||
                            Regex.IsMatch(name, @"\b(RTX|GTX|RX\s+\d{3,4}|Arc\s+[AB]\d{3}|Quadro|FirePro)\b", RegexOptions.IgnoreCase));

                        list.Add(new GpuAdapterInfo(
                            name,
                            vendor,
                            desc.VendorId,
                            desc.DeviceId,
                            vramMb,
                            sharedMb,
                            isDiscrete,
                            isSoftware));
                    }
                }
                finally
                {
                    Marshal.Release(adapterPtr);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (factoryPtr != IntPtr.Zero) Marshal.Release(factoryPtr);
        }
        return list;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 pDesc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    #endregion

    private static string ReadCpuBrandString()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return Regex.Replace(name.Trim(), @"\s+", " ");
            }
        }
        catch { }
        return "Unknown CPU";
    }

    private static string ShortCpuName(string raw)
    {
        string s = raw
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("CPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Processor", "", StringComparison.OrdinalIgnoreCase)
            .Replace("with Radeon Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Replace("w/ Radeon 780M Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Replace("12th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("13th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("14th Gen ", "", StringComparison.OrdinalIgnoreCase);
        int atIdx = s.IndexOf('@');
        if (atIdx > 0) s = s[..atIdx];
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 34 ? s[..34].Trim() : s;
    }

    private static double ReadTotalRamGb()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem))
            {
                return mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            }
        }
        catch { }
        return 8.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    public static DisplayEnvironmentInfo DetectDisplayForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return DetectPrimaryDisplay();
        try
        {
            IntPtr hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (hMon != IntPtr.Zero)
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref mi) && !string.IsNullOrWhiteSpace(mi.szDevice))
                {
                    int w = Math.Max(1, mi.rcMonitor.Right - mi.rcMonitor.Left);
                    int h = Math.Max(1, mi.rcMonitor.Bottom - mi.rcMonitor.Top);
                    int hz = 60;
                    double dpiScale = 1.0;

                    var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                    if (EnumDisplaySettings(mi.szDevice, ENUM_CURRENT_SETTINGS, ref dm))
                    {
                        if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
                        {
                            w = dm.dmPelsWidth;
                            h = dm.dmPelsHeight;
                        }
                        if (dm.dmDisplayFrequency >= 24 && dm.dmDisplayFrequency <= 540)
                        {
                            hz = dm.dmDisplayFrequency;
                        }
                    }

                    try
                    {
                        if (GetDpiForMonitor(hMon, MDT_EFFECTIVE_DPI, out uint dpiX, out _) == 0 && dpiX >= 72 && dpiX <= 480)
                        {
                            dpiScale = dpiX / 96.0;
                        }
                        else
                        {
                            uint sysDpi = GetDpiForSystem();
                            if (sysDpi >= 72 && sysDpi <= 480) dpiScale = sysDpi / 96.0;
                        }
                    }
                    catch
                    {
                        try
                        {
                            uint sysDpi = GetDpiForSystem();
                            if (sysDpi >= 72 && sysDpi <= 480) dpiScale = sysDpi / 96.0;
                        }
                        catch { }
                    }

                    double exactHz = TryQueryExactRefreshRateHz(mi.szDevice);
                    int roundedHz = exactHz >= 23.5 ? Math.Clamp((int)Math.Round(exactHz), 24, 540) : Math.Clamp(hz, 24, 540);
                    return new DisplayEnvironmentInfo(w, h, roundedHz, dpiScale, exactHz >= 23.5 ? exactHz : roundedHz);
                }
            }
        }
        catch { }

        return DetectPrimaryDisplay();
    }

    public static IntPtr GetMonitorHandleForWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        try { return MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST); }
        catch { return IntPtr.Zero; }
    }

    private static DisplayEnvironmentInfo DetectPrimaryDisplay()
    {
        int w = 1920, h = 1080, hz = 60;
        double dpiScale = 1.0;
        try
        {
            var dm = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm))
            {
                if (dm.dmPelsWidth > 0 && dm.dmPelsHeight > 0)
                {
                    w = dm.dmPelsWidth;
                    h = dm.dmPelsHeight;
                }
                if (dm.dmDisplayFrequency >= 24 && dm.dmDisplayFrequency <= 540)
                {
                    hz = dm.dmDisplayFrequency;
                }
            }
        }
        catch { }

        try
        {
            uint dpi = GetDpiForSystem();
            if (dpi >= 72 && dpi <= 480) dpiScale = dpi / 96.0;
        }
        catch { }

        // Support 29.97/30Hz..240Hz+ natively — NEVER clamp 30Hz/50Hz up to 60Hz!
        double exactHz = TryQueryExactRefreshRateHz(null);
        int roundedHz = exactHz >= 23.5 ? Math.Clamp((int)Math.Round(exactHz), 24, 540) : Math.Clamp(hz, 24, 540);
        return new DisplayEnvironmentInfo(w, h, roundedHz, dpiScale, exactHz >= 23.5 ? exactHz : roundedHz);
    }

    /// <summary>
    /// Queries exact rational refresh rate (e.g. 29.97003Hz = 30000/1001, 59.94006Hz = 60000/1001, 144.000Hz)
    /// from Windows CCD QueryDisplayConfig for the specified GDI monitor name (or primary monitor when null).
    /// </summary>
    private static double TryQueryExactRefreshRateHz(string? gdiDeviceName)
    {
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
                return 0.0;

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
                return 0.0;

            double primaryFallback = 0.0;
            for (int i = 0; i < pathCount; i++)
            {
                var rate = paths[i].targetInfo.refreshRate;
                if (rate.Denominator == 0 || rate.Numerator == 0) continue;
                double hz = (double)rate.Numerator / rate.Denominator;
                if (hz < 23.5 || hz > 540.0) continue;

                var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = paths[i].sourceInfo.adapterId,
                        id = paths[i].sourceInfo.id
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref srcName) == 0 && !string.IsNullOrWhiteSpace(srcName.viewGdiDeviceName))
                {
                    if (!string.IsNullOrWhiteSpace(gdiDeviceName) &&
                        string.Equals(srcName.viewGdiDeviceName.TrimEnd('\0'), gdiDeviceName.TrimEnd('\0'), StringComparison.OrdinalIgnoreCase))
                    {
                        return hz;
                    }
                    if (primaryFallback <= 0.0) primaryFallback = hz;
                }
                else if (primaryFallback <= 0.0)
                {
                    primaryFallback = hz;
                }
            }
            return string.IsNullOrWhiteSpace(gdiDeviceName) ? primaryFallback : 0.0;
        }
        catch
        {
            return 0.0;
        }
    }

    private const uint QDC_ONLY_ACTIVE_PATHS = 2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        public ulong pad0, pad1, pad2, pad3, pad4, pad5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT_WIN32
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT_WIN32 rcMonitor;
        public RECT_WIN32 rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
