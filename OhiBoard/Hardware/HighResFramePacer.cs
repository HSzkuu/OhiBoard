using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OhiBoard.Hardware;

/// <summary>
/// High-refresh-rate (75Hz–240Hz+) DWM VSync &amp; on-demand 1ms timer pacer.
/// Solves WPF's classic 15.625ms (64Hz) default Windows system timer truncation on high-Hz screens:
/// - Automatically requests timeBeginPeriod(1) ONLY during active writing, erasing, panning, or transitions on &gt;65Hz displays.
/// - Automatically calls timeEndPeriod(1) after 1.5s of idle inactivity so battery/idle CPU stay minimal.
/// - Strictly balanced &amp; shutdown-safe (never leaks elevated timer resolution).
/// - Exposes native DwmFlush() hardware VSync cadence measurement for accurate 30Hz–240Hz+ verification.
/// </summary>
public static class HighResFramePacer
{
    private static readonly object Sync = new();
    private static int _explicitLeases;
    private static bool _activityBoostActive;
    private static bool _timerBoostEnabled;
    private static long _activityExpireTicks;
    private static Timer? _releaseTimer;
    private static volatile bool _isHighRefreshDisplay = SystemPerformanceProfiler.ActiveDisplay.ExactHz > 65.0;

    public static bool IsHighRefreshDisplay => _isHighRefreshDisplay;
    public static bool IsBoostActive => _timerBoostEnabled;

    public static void UpdateDisplayRefreshRate(int refreshRateHz) => UpdateDisplayRefreshRate((double)refreshRateHz);

    public static void UpdateDisplayRefreshRate(double refreshRateHz)
    {
        bool high = refreshRateHz > 65.0;
        _isHighRefreshDisplay = high;
        if (!high)
        {
            lock (Sync)
            {
                _activityBoostActive = false;
                ReconcileTimerPeriodLocked();
            }
        }
    }

    /// <summary>
    /// Ultra-fast (~2ns) activity pulse called on active ink, erase, pan/zoom, or transitions.
    /// Elevates Windows timer resolution to 1ms on &gt;65Hz displays so WPF hits native 120/144/240Hz DWM VSync,
    /// then automatically releases after holdMs of inactivity.
    /// </summary>
    public static void PulseActivityBoost(int holdMs = 1500)
    {
        if (!_isHighRefreshDisplay) return;
        long targetExpire = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * (Math.Clamp(holdMs, 300, 10000) / 1000.0));
        Volatile.Write(ref _activityExpireTicks, targetExpire);

        if (_activityBoostActive) return;

        lock (Sync)
        {
            if (!_isHighRefreshDisplay) return;
            _activityBoostActive = true;
            ReconcileTimerPeriodLocked();
            _releaseTimer ??= new Timer(OnReleaseTimerTick, null, 500, 500);
            _releaseTimer.Change(500, 500);
        }
    }

    /// <summary>
    /// Acquires a deterministic scoped 1ms timer boost (e.g. during GPU compositing benchmark).
    /// Always dispose the returned handle.
    /// </summary>
    public static IDisposable AcquireBoost()
    {
        lock (Sync)
        {
            _explicitLeases++;
            ReconcileTimerPeriodLocked();
        }
        return new LeaseHandle();
    }

    public static void Shutdown()
    {
        lock (Sync)
        {
            _explicitLeases = 0;
            _activityBoostActive = false;
            try { _releaseTimer?.Dispose(); } catch { }
            _releaseTimer = null;
            if (_timerBoostEnabled)
            {
                try { timeEndPeriod(1); } catch { }
                _timerBoostEnabled = false;
            }
        }
    }

    private static void OnReleaseTimerTick(object? state)
    {
        long now = Stopwatch.GetTimestamp();
        long expire = Volatile.Read(ref _activityExpireTicks);
        if (now < expire) return;

        lock (Sync)
        {
            if (Stopwatch.GetTimestamp() < Volatile.Read(ref _activityExpireTicks)) return;
            _activityBoostActive = false;
            ReconcileTimerPeriodLocked();
            if (!_activityBoostActive && _explicitLeases == 0)
            {
                try { _releaseTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
            }
        }
    }

    private static void ReconcileTimerPeriodLocked()
    {
        bool wantBoost = _explicitLeases > 0 || (_activityBoostActive && _isHighRefreshDisplay);
        if (wantBoost && !_timerBoostEnabled)
        {
            try
            {
                if (timeBeginPeriod(1) == 0) _timerBoostEnabled = true;
            }
            catch { }
        }
        else if (!wantBoost && _timerBoostEnabled)
        {
            try { timeEndPeriod(1); } catch { }
            _timerBoostEnabled = false;
        }
    }

    /// <summary>
    /// Measures true Windows DWM hardware VSync cadence via DwmFlush() (zero tearing, exact 30–240Hz+ rate).
    /// </summary>
    public static bool TryMeasureDwmVsync(int sampleFrames, out double fps, out double avgMs)
    {
        fps = 0;
        avgMs = 0;
        sampleFrames = Math.Clamp(sampleFrames, 8, 60);
        try
        {
            using var _ = AcquireBoost();
            // Align to fresh VBlank first
            if (DwmFlush() != 0) return false;
            long t0 = Stopwatch.GetTimestamp();
            int okFrames = 0;
            for (int i = 0; i < sampleFrames; i++)
            {
                if (DwmFlush() != 0) break;
                okFrames++;
            }
            double totalMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            if (okFrames >= 6 && totalMs > 5.0)
            {
                avgMs = totalMs / okFrames;
                fps = 1000.0 / avgMs;
                return true;
            }
        }
        catch { }
        return false;
    }

    private sealed class LeaseHandle : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (Sync)
            {
                _explicitLeases = Math.Max(0, _explicitLeases - 1);
                ReconcileTimerPeriodLocked();
            }
        }
    }

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
