using OhiBoard.Services;

namespace OhiBoard.Hardware;

/// <summary>
/// Phase 7 Runtime Dynamic Hysteresis Performance Scheduler.
/// Continuously monitors real frame pacing against the active display's frame budget (30Hz–240Hz+)
/// and steps through progressive, non-destructive degradation levels (0..3) with hysteresis &amp; cooldowns.
///
/// Strict Invariants (NEVER degraded):
/// - Raw stroke geometry &amp; pressure fidelity
/// - Input responsiveness &amp; writing latency
/// - Spatial eraser accuracy
/// - Full-resolution photo capture &amp; .ohib save reliability
/// </summary>
public sealed class RuntimePerformanceScheduler
{
    public const int MaxDegradationLevel = 3;

    private readonly double _downgradeCooldownSec;
    private readonly double _upgradeCooldownSec;
    private readonly int _requiredOverloadWindows;
    private readonly int _requiredHeadroomWindows;

    private int _consecutiveOverload;
    private int _consecutiveHeadroom;
    private DateTime _lastTransitionUtc = DateTime.MinValue;

    public int DegradationLevel { get; private set; }
    public string StatusLabel => DegradationLevel switch
    {
        0 => "正常",
        1 => "轻度节流(识纸降频)",
        2 => "中度节流(关过渡动画·展台降载)",
        _ => "强力保流畅(收紧缓存显存)"
    };

    public RuntimePerformanceScheduler(
        double downgradeCooldownSec = 12.0,
        double upgradeCooldownSec = 20.0,
        int requiredOverloadWindows = 2,
        int requiredHeadroomWindows = 3)
    {
        _downgradeCooldownSec = downgradeCooldownSec;
        _upgradeCooldownSec = upgradeCooldownSec;
        _requiredOverloadWindows = Math.Max(1, requiredOverloadWindows);
        _requiredHeadroomWindows = Math.Max(1, requiredHeadroomWindows);
    }

    /// <summary>
    /// Evaluates one independent sampling window. Returns true if DegradationLevel changed.
    /// Fully proportional across 29.97Hz / 30Hz / 50Hz / 59.94Hz / 60Hz / 75Hz / 90Hz / 120Hz / 144Hz / 165Hz / 240Hz+:
    /// - Overload is strictly proportional to native frameBudgetMs (NO fixed 12ms floor that blinds 240Hz!).
    /// - Recovery is VSync-aware (steady full-rate VSync frames hover at ~1.00-1.12x frameBudgetMs, NOT <0.80x!).
    /// </summary>
    public bool EvaluateWindow(double p95FrameMs, double p95LiveFlushMs, int activeDisplayHz, DateTime? nowUtcOverride = null)
        => EvaluateWindow(p95FrameMs, p95LiveFlushMs, (double)activeDisplayHz, droppedFrameRatio: 0.0, frameCount: 0, nowUtcOverride: nowUtcOverride);

    public bool EvaluateWindow(
        double p95FrameMs,
        double p95LiveFlushMs,
        double activeDisplayHz,
        double droppedFrameRatio = 0.0,
        int frameCount = 0,
        DateTime? nowUtcOverride = null)
    {
        if (p95FrameMs <= 0.01 && p95LiveFlushMs <= 0.01) return false;

        DateTime nowUtc = nowUtcOverride ?? DateTime.UtcNow;
        double hz = Math.Clamp(activeDisplayHz, 23.5, 540.0);
        double frameBudgetMs = 1000.0 / hz;

        // Actual work budget (decoupled from VSync wait time):
        // - Live ink work budget scales proportionally with refresh rate (capped to [3.0ms @ 240Hz .. 8.0ms @ 30Hz])
        double liveOverloadMs = Math.Clamp(frameBudgetMs * 0.55, 3.0, 8.0);
        double liveHeadroomMs = Math.Clamp(frameBudgetMs * 0.35, 1.8, 3.5);

        // Proportional VSync frame pacing thresholds:
        // - Overload: P95 > 1.45x VSync budget (e.g. >48.3ms@30Hz, >24.2ms@60Hz, >10.1ms@144Hz, >6.04ms@240Hz)
        //   OR >=25% frames dropped in this window OR live ink flush exceeded work budget.
        bool frameOverloaded = p95FrameMs > frameBudgetMs * 1.45 && (frameCount == 0 || droppedFrameRatio >= 0.08);
        bool overloaded = frameOverloaded || droppedFrameRatio >= 0.25 || p95LiveFlushMs > liveOverloadMs;

        // VSync-aware recovery:
        // Under hardware VSync, steady full-refresh frames naturally sit at 1.00x..1.12x frameBudgetMs!
        // Require P95 <= 1.18x budget, dropped ratio <= 5%, and live ink work comfortably under liveHeadroomMs.
        bool frameHealthy = p95FrameMs <= 0.01 || p95FrameMs <= frameBudgetMs * 1.18;
        bool hasHeadroom = frameHealthy && droppedFrameRatio <= 0.05 && p95LiveFlushMs <= liveHeadroomMs;

        if (overloaded)
        {
            _consecutiveOverload++;
            _consecutiveHeadroom = 0;

            if (DegradationLevel < MaxDegradationLevel && _consecutiveOverload >= _requiredOverloadWindows)
            {
                if (_lastTransitionUtc == DateTime.MinValue || (nowUtc - _lastTransitionUtc).TotalSeconds >= _downgradeCooldownSec)
                {
                    DegradationLevel++;
                    _lastTransitionUtc = nowUtc;
                    _consecutiveOverload = 0;
                    OhiBoardDebugLogger.Log("SCHED", $"Runtime degrade -> Level {DegradationLevel} ({StatusLabel}) | p95Frame={p95FrameMs:0.0}ms budget={frameBudgetMs:0.00}ms@{hz:0.##}Hz drop={droppedFrameRatio * 100:0.#}% p95Live={p95LiveFlushMs:0.0}ms");
                    return true;
                }
            }
        }
        else if (hasHeadroom)
        {
            _consecutiveHeadroom++;
            _consecutiveOverload = 0;

            if (DegradationLevel > 0 && _consecutiveHeadroom >= _requiredHeadroomWindows)
            {
                if (_lastTransitionUtc == DateTime.MinValue || (nowUtc - _lastTransitionUtc).TotalSeconds >= _upgradeCooldownSec)
                {
                    DegradationLevel--;
                    _lastTransitionUtc = nowUtc;
                    _consecutiveHeadroom = 0;
                    OhiBoardDebugLogger.Log("SCHED", $"Runtime recover -> Level {DegradationLevel} ({StatusLabel}) | p95Frame={p95FrameMs:0.0}ms budget={frameBudgetMs:0.00}ms@{hz:0.##}Hz drop={droppedFrameRatio * 100:0.#}% p95Live={p95LiveFlushMs:0.0}ms");
                    return true;
                }
            }
        }
        else
        {
            // Neutral hysteresis band (1.18x .. 1.45x): slowly decay counters without oscillating
            _consecutiveOverload = Math.Max(0, _consecutiveOverload - 1);
            _consecutiveHeadroom = Math.Max(0, _consecutiveHeadroom - 1);
        }

        return false;
    }

    public void Reset()
    {
        DegradationLevel = 0;
        _consecutiveOverload = 0;
        _consecutiveHeadroom = 0;
        _lastTransitionUtc = DateTime.MinValue;
    }

    /// <summary>
    /// Applies current DegradationLevel onto a base HardwareTuningPlan following the strict degradation order:
    /// L1: lower paper vision compute -> L2: disable slide animations &amp; lower camera scaling -> L3: tighten GPU cache texture/VRAM cap.
    /// </summary>
    public HardwareTuningPlan ApplyDegradation(HardwareTuningPlan basePlan)
    {
        if (DegradationLevel <= 0) return basePlan;

        int gridW = Math.Min(basePlan.PaperDetectorGridWidth, 180);
        if (DegradationLevel == 1)
        {
            return basePlan with { PaperDetectorGridWidth = gridW };
        }

        bool slideAnim = false;
        double shortSec = Math.Min(basePlan.CameraPowerSaveShortSec, 0.45);
        double deepSec = Math.Min(basePlan.CameraPowerSaveDeepSec, 1.5);
        if (DegradationLevel == 2)
        {
            return basePlan with
            {
                PaperDetectorGridWidth = gridW,
                EnableSlideAnimations = slideAnim,
                UseHighQualityVideoScaling = false,
                UseLowQualityVideoScaling = true,
                EnableCameraStationaryPowerSave = true,
                CameraPowerSaveShortSec = shortSec,
                CameraPowerSaveDeepSec = deepSec
            };
        }

        return basePlan with
        {
            PaperDetectorGridWidth = gridW,
            EnableSlideAnimations = slideAnim,
            UseHighQualityVideoScaling = false,
            UseLowQualityVideoScaling = true,
            EnableCameraStationaryPowerSave = true,
            CameraPowerSaveShortSec = shortSec,
            CameraPowerSaveDeepSec = deepSec,
            CommittedCacheMaxDimPx = Math.Min(basePlan.CommittedCacheMaxDimPx, 2048.0),
            GpuCacheVramBudgetMb = Math.Min(basePlan.GpuCacheVramBudgetMb, 96.0)
        };
    }
}
