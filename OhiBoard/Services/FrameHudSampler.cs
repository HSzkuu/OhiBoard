using System.Diagnostics;
using System.Windows.Media;
using OhiBoard.Hardware;

namespace OhiBoard.Services;

/// <summary>
/// Manages WPF CompositionTarget.Rendering subscription for two distinct tiers:
/// 1) Lightweight active-only frame sampling (for RuntimePerformanceScheduler when Debug HUD is OFF),
///    which attaches ONLY during active writing/panning/camera/transitions and detaches immediately on idle (0% idle CPU).
/// 2) Detailed Debug HUD live FPS/P99 readout, which detaches cleanly as soon as HUD is turned OFF or disposed.
/// Guarantees zero duplicate CompositionTarget.Rendering subscriptions and zero idle spin.
/// </summary>
internal sealed class FrameHudSampler : IDisposable
{
    private readonly Func<bool> _isActivelyRendering;
    private readonly Func<bool> _isSamplingBlocked;
    private readonly Action _onHudRefreshRequested;
    private readonly Action<EventHandler> _subscribeRendering;
    private readonly Action<EventHandler> _unsubscribeRendering;

    private bool _hudEnabled;
    private bool _hookAttached;
    private bool _disposed;
    private int _renderFrames;
    private long _windowStartTicks;
    private long _lastFrameTicks;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
    private double _measuredFps;
    private double _measuredFrameMs;
    private bool _showingIdle;

    public FrameHudSampler(
        Func<bool> isActivelyRendering,
        Func<bool> isSamplingBlocked,
        Action onHudRefreshRequested,
        Action<EventHandler>? subscribeRendering = null,
        Action<EventHandler>? unsubscribeRendering = null)
    {
        _isActivelyRendering = isActivelyRendering ?? throw new ArgumentNullException(nameof(isActivelyRendering));
        _isSamplingBlocked = isSamplingBlocked ?? throw new ArgumentNullException(nameof(isSamplingBlocked));
        _onHudRefreshRequested = onHudRefreshRequested ?? throw new ArgumentNullException(nameof(onHudRefreshRequested));
        _subscribeRendering = subscribeRendering ?? (h => CompositionTarget.Rendering += h);
        _unsubscribeRendering = unsubscribeRendering ?? (h => CompositionTarget.Rendering -= h);
    }

    public bool IsHookAttached => _hookAttached;
    public bool IsHudEnabled => _hudEnabled;
    public bool IsShowingIdle => _showingIdle;
    public double MeasuredRenderFps => _measuredFps;
    public double MeasuredFrameMs => _measuredFrameMs;

    public void SetHudEnabled(bool enabled)
    {
        if (_disposed) return;
        _hudEnabled = enabled;

        if (enabled)
        {
            if (!_hookAttached && !_isSamplingBlocked())
            {
                Attach();
            }
            _onHudRefreshRequested();
        }
        else if (_hookAttached && (_showingIdle || !_isActivelyRendering()))
        {
            Detach();
        }
    }

    public void EnsureActiveSamplingAttached()
    {
        if (_disposed || _hookAttached || _isSamplingBlocked()) return;
        if (!OhiBoardPerfMonitor.LightweightSamplingEnabled && !_hudEnabled) return;
        Attach();
    }

    public void Detach()
    {
        if (!_hookAttached) return;
        _unsubscribeRendering(OnCompositionRendering);
        _hookAttached = false;
    }

    public void ProcessFrameSample(long nowTicks, TimeSpan? renderingTime = null)
    {
        if (_disposed) return;
        if (renderingTime.HasValue)
        {
            if (renderingTime.Value == _lastRenderingTime) return;
            _lastRenderingTime = renderingTime.Value;
        }

        if (_isSamplingBlocked())
        {
            Detach();
            return;
        }

        bool active = _isActivelyRendering();
        if (active)
        {
            if (_showingIdle)
            {
                _showingIdle = false;
                _renderFrames = 0;
                _windowStartTicks = nowTicks;
                _lastFrameTicks = nowTicks;
            }
            else
            {
                _renderFrames++;
                if (_lastFrameTicks > 0)
                {
                    double frameMs = (nowTicks - _lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
                    if (frameMs > 0.1 && frameMs < 10000.0)
                    {
                        OhiBoardPerfMonitor.RecordFrameTime(frameMs, SystemPerformanceProfiler.ActiveDisplay.FrameBudgetMs);
                    }
                }
                _lastFrameTicks = nowTicks;
            }
        }
        else
        {
            if (!_hudEnabled)
            {
                _showingIdle = true;
                Detach();
                return;
            }

            if (!_showingIdle)
            {
                _showingIdle = true;
                _renderFrames = 0;
                _measuredFps = 0;
                _measuredFrameMs = 0;
                _windowStartTicks = nowTicks;
                _onHudRefreshRequested();
                return;
            }

            double idleSec = (nowTicks - _windowStartTicks) / (double)Stopwatch.Frequency;
            if (idleSec >= 1.5)
            {
                _windowStartTicks = nowTicks;
                _onHudRefreshRequested();
            }
            return;
        }

        if (!_hudEnabled) return;

        double sec = (nowTicks - _windowStartTicks) / (double)Stopwatch.Frequency;
        if (sec >= 0.20)
        {
            _measuredFps = _renderFrames / sec;
            _measuredFrameMs = _measuredFps > 0.1 ? 1000.0 / _measuredFps : 0;
            _renderFrames = 0;
            _windowStartTicks = nowTicks;
            _onHudRefreshRequested();
        }
    }

    private void Attach()
    {
        if (_hookAttached || _disposed) return;
        _renderFrames = 0;
        _windowStartTicks = Stopwatch.GetTimestamp();
        _lastFrameTicks = _windowStartTicks;
        _lastRenderingTime = TimeSpan.MinValue;
        _measuredFps = 0;
        _measuredFrameMs = 0;
        _showingIdle = _hudEnabled;
        _subscribeRendering(OnCompositionRendering);
        _hookAttached = true;
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        TimeSpan? rt = e is RenderingEventArgs rea ? rea.RenderingTime : null;
        ProcessFrameSample(Stopwatch.GetTimestamp(), rt);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
    }
}
