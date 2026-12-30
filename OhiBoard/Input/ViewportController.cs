using System.Diagnostics;
using System.Windows;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Input;

/// <summary>
/// Single owner for screen DIP &lt;-&gt; world &lt;-&gt; physical pixel coordinate transforms,
/// anchored zoom, pan, ResetView, time-driven smooth zoom, and viewport present coalescing.
/// Writes directly to BoardPage.Zoom / OffsetX / OffsetY so no second competing viewport state exists.
/// </summary>
internal sealed class ViewportController
{
    public const double MinZoom = 0.15;
    public const double MaxZoom = 10.0;

    private readonly Func<BoardPage> _getPage;

    private bool _smoothZoomActive;
    private double _smoothZoomTarget = 1.0;
    private Point _smoothZoomAnchor;
    private long _smoothZoomLastTicks;

    private long _viewportRevision;
    private long _presentedRevision;

    public ViewportController(Func<BoardPage> getPage)
    {
        _getPage = getPage ?? throw new ArgumentNullException(nameof(getPage));
    }

    public bool IsSmoothZoomActive => _smoothZoomActive;
    public double SmoothZoomTarget => _smoothZoomTarget;
    public long ViewportRevision => _viewportRevision;
    public bool HasPendingViewportPresent => _viewportRevision != _presentedRevision;

    public Point ScreenToWorld(Point screenDip)
    {
        var page = _getPage();
        double z = Math.Max(0.0001, page.Zoom);
        return new Point(
            (screenDip.X - page.OffsetX) / z,
            (screenDip.Y - page.OffsetY) / z);
    }

    public Point WorldToScreen(Point worldPt)
    {
        var page = _getPage();
        return new Point(
            worldPt.X * page.Zoom + page.OffsetX,
            worldPt.Y * page.Zoom + page.OffsetY);
    }

    public static Point DipToPhysicalPixels(Point screenDip, double dpiScale)
    {
        double s = dpiScale > 0.1 ? dpiScale : 1.0;
        return new Point(screenDip.X * s, screenDip.Y * s);
    }

    public static Point PhysicalPixelsToDip(Point physicalPx, double dpiScale)
    {
        double s = dpiScale > 0.1 ? dpiScale : 1.0;
        return new Point(physicalPx.X / s, physicalPx.Y / s);
    }

    public Point WorldToPhysicalPixels(Point worldPt, double dpiScale)
        => DipToPhysicalPixels(WorldToScreen(worldPt), dpiScale);

    public Point PhysicalPixelsToWorld(Point physicalPx, double dpiScale)
        => ScreenToWorld(PhysicalPixelsToDip(physicalPx, dpiScale));

    public Rect GetVisibleWorldRect(double viewportWidthDip, double viewportHeightDip)
    {
        Point tl = ScreenToWorld(new Point(0, 0));
        Point br = ScreenToWorld(new Point(Math.Max(1.0, viewportWidthDip), Math.Max(1.0, viewportHeightDip)));
        return new Rect(tl, br);
    }

    public void PanBy(double dxDip, double dyDip)
    {
        var page = _getPage();
        page.OffsetX += dxDip;
        page.OffsetY += dyDip;
        MarkViewportPending();
    }

    /// <summary>
    /// Anchored zoom: keeps the world point under screenAnchorDip invariant before and after zoom.
    /// </summary>
    public bool ZoomAt(double factor, Point screenAnchorDip)
    {
        if (double.IsNaN(factor) || double.IsInfinity(factor) || factor <= 0) return false;
        var page = _getPage();
        Point worldBefore = ScreenToWorld(screenAnchorDip);
        double newZoom = Math.Clamp(page.Zoom * factor, MinZoom, MaxZoom);
        if (Math.Abs(newZoom - page.Zoom) < 1e-9) return false;

        page.Zoom = newZoom;
        page.OffsetX = screenAnchorDip.X - worldBefore.X * newZoom;
        page.OffsetY = screenAnchorDip.Y - worldBefore.Y * newZoom;
        MarkViewportPending();
        return true;
    }

    public void ResetView(double viewportWidthDip, double viewportHeightDip, Rect contentBounds)
    {
        StopSmoothZoom();
        var page = _getPage();
        page.Zoom = 1.0;
        if (!contentBounds.IsEmpty)
        {
            page.OffsetX = viewportWidthDip * 0.5 - (contentBounds.X + contentBounds.Width * 0.5);
            page.OffsetY = viewportHeightDip * 0.5 - (contentBounds.Y + contentBounds.Height * 0.5);
        }
        else
        {
            page.OffsetX = 0;
            page.OffsetY = 0;
        }
        MarkViewportPending();
    }

    /// <summary>
    /// Starts or retargets time-driven smooth zoom. Returns true iff the caller needs to attach to VSync.
    /// </summary>
    public bool BeginSmoothZoom(double factor, Point screenAnchorDip, long nowTicks)
    {
        var page = _getPage();
        double baseZoom = _smoothZoomActive ? _smoothZoomTarget : page.Zoom;
        _smoothZoomTarget = Math.Clamp(baseZoom * factor, MinZoom, MaxZoom);
        _smoothZoomAnchor = screenAnchorDip;

        if (!_smoothZoomActive)
        {
            _smoothZoomActive = true;
            _smoothZoomLastTicks = nowTicks;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Advances smooth zoom by elapsed wall time (independent of 29.97/30/60/120/144/240Hz refresh rate).
    /// Returns true if still animating, false when settled at target.
    /// </summary>
    public bool StepSmoothZoom(long nowTicks, long ticksPerSecond = 0)
    {
        if (!_smoothZoomActive) return false;
        long freq = ticksPerSecond > 0 ? ticksPerSecond : Stopwatch.Frequency;
        double dt = Math.Clamp((nowTicks - _smoothZoomLastTicks) / (double)freq, 0.001, 0.050);
        _smoothZoomLastTicks = nowTicks;

        var page = _getPage();
        double diffRatio = Math.Abs(_smoothZoomTarget - page.Zoom) / Math.Max(0.05, page.Zoom);
        double nextZoom;
        bool stillActive;
        if (diffRatio < 0.0015)
        {
            nextZoom = _smoothZoomTarget;
            _smoothZoomActive = false;
            stillActive = false;
        }
        else
        {
            // Time-driven exponential ease-out: consistent ~140ms feel across 29.97/30/60/120/144/240Hz!
            double alpha = 1.0 - Math.Exp(-24.0 * dt);
            nextZoom = page.Zoom + (_smoothZoomTarget - page.Zoom) * alpha;
            stillActive = true;
        }

        Point worldBefore = ScreenToWorld(_smoothZoomAnchor);
        page.Zoom = nextZoom;
        page.OffsetX = _smoothZoomAnchor.X - worldBefore.X * nextZoom;
        page.OffsetY = _smoothZoomAnchor.Y - worldBefore.Y * nextZoom;
        MarkViewportPending();
        return stillActive;
    }

    public bool StopSmoothZoom()
    {
        if (!_smoothZoomActive) return false;
        _smoothZoomActive = false;
        return true;
    }

    public void MarkViewportPending() => _viewportRevision++;

    /// <summary>
    /// Coalesces multiple rapid viewport updates into a single present step per VSync.
    /// </summary>
    public bool TryConsumePendingViewport(out long revision)
    {
        revision = _viewportRevision;
        if (_presentedRevision == revision) return false;
        _presentedRevision = revision;
        return true;
    }

    /// <summary>
    /// Computes the hardware- &amp; refresh-rate-adaptive live ink synchronous flush budget in milliseconds.
    /// Decouples digitizer input sampling frequency from monitor refresh rate (29.97/30/60/120/144/240Hz).
    /// </summary>
    public static double ComputeLiveFlushIntervalMs(double exactHz, PerformanceTier tier, int logicalCores, bool isSoftwareGpu)
        => SystemPerformanceProfiler.ComputeLiveInkFlushIntervalMs(exactHz, tier, logicalCores, isSoftwareGpu);
}
