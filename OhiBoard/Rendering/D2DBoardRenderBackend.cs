using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Rendering;

/// <summary>
/// Native Direct2D 1.1 + Direct3D 11 Zero-Copy GPU rendering backend.
/// Isolates D3DImage surface binding, zoom-settled double-buffered progressive rebuilds,
/// coalesced eraser dirty-rect invalidation, and generation/page-guarded async pumps.
/// Seamlessly triggers WPF fallback on device lost without mutating BoardPage/BoardEditor state.
/// </summary>
internal sealed class D2DBoardRenderBackend : IBoardRenderBackend
{
    private readonly RenderBackendContext _ctx;
    private NativeD2DBoardRenderer? _renderer;
    private DrawingVisual? _d2dLayer;
    private D3DImage? _boundImage;
    private double _boundWidth;
    private double _boundHeight;
    private DispatcherTimer? _zoomRebuildTimer;
    private bool _progressivePumpScheduled;
    private Rect _pendingEraseDirtyWorld = Rect.Empty;
    private bool _attached;
    private bool _disposed;
    private long _generation;
    private Guid _boundPageId;

    public D2DBoardRenderBackend(RenderBackendContext ctx, NativeD2DBoardRenderer? existingRenderer = null)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _renderer = existingRenderer ?? new NativeD2DBoardRenderer();
    }

    public string BackendId => "Direct2D";
    public string DisplayLabel => IsReady
        ? $"Direct2D 1.1 GPU ({_renderer!.PixelWidth}×{_renderer.PixelHeight}px / ~{_renderer.EstimatedVramMb:0.0}MB)"
        : "Direct2D 1.1 GPU (未就绪)";
    public bool IsReady => _attached && !_disposed && _renderer != null && _renderer.IsReady;
    public bool IsGpuCacheActive => IsReady;
    public int ActiveBucketCount => IsReady ? 1 : 0;
    public double CacheScale => 1.0;
    public bool SupportsLiveChunkStreaming => IsReady;
    public long Generation => _generation;

    public void SetForcedSurfaceSize(int pixelWidth, int pixelHeight)
    {
        _renderer ??= new NativeD2DBoardRenderer();
        _renderer.ForcedPixelWidth = pixelWidth;
        _renderer.ForcedPixelHeight = pixelHeight;
    }

    public void Attach(ContainerVisual committedLayer, DrawingVisual d2dLayer)
    {
        if (_disposed) return;
        _d2dLayer = d2dLayer;
        _attached = true;
        _generation++;
        // Guarantee WPF committed layer is empty when D2D backend owns committed ink
        committedLayer.Children.Clear();
    }

    public void Detach()
    {
        _generation++;
        _attached = false;
        _zoomRebuildTimer?.Stop();
        _renderer?.CancelProgressiveRebuild();
        _pendingEraseDirtyWorld = Rect.Empty;
        _boundImage = null;
        _boundWidth = 0;
        _boundHeight = 0;
        if (_d2dLayer != null)
        {
            using DrawingContext dc = _d2dLayer.RenderOpen();
        }
        _d2dLayer = null;
    }

    public void BindPage(BoardPage page)
    {
        _generation++;
        _boundPageId = page.Id;
        _zoomRebuildTimer?.Stop();
        _renderer?.CancelProgressiveRebuild();
        _pendingEraseDirtyWorld = Rect.Empty;
    }

    public void OnViewportChanged(BoardPage page)
    {
        if (!_attached || _disposed || !EnsureSurfaceReady()) return;

        FlushPendingEraseDirtyNow(page);
        if (_renderer!.IsZoomSynced(page.Zoom))
        {
            _renderer.PanTo(page.OffsetX, page.OffsetY, page.Zoom, _ctx.GetSpatialIndex(), page.Strokes);
        }
        else
        {
            _renderer.PreviewTransform(page.OffsetX, page.OffsetY, page.Zoom, _ctx.GetSpatialIndex());
            ScheduleZoomRebuild(page);
        }
    }

    public void OnResize(double viewportWidthDip, double viewportHeightDip, double dpiScale)
    {
        if (!_attached || _disposed) return;
        if (EnsureSurfaceReady())
        {
            _ctx.RequestFullResync();
        }
    }

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        if (!_attached || _disposed) return;
        int prevW = _renderer?.PixelWidth ?? 0;
        int prevH = _renderer?.PixelHeight ?? 0;
        if (EnsureSurfaceReady() && (_renderer!.PixelWidth != prevW || _renderer.PixelHeight != prevH))
        {
            _ctx.RequestFullResync();
        }
    }

    public bool TryStreamLiveChunk(StrokeItem stroke, int startIndex, int endIndex, BoardPage page)
    {
        if (!IsReady || _renderer == null) return false;
        return _renderer.AppendStrokeRange(stroke, startIndex, endIndex, page.OffsetX, page.OffsetY, page.Zoom, deferPresent: true);
    }

    public void CancelStreamedLiveStroke(StrokeItem stroke, BoardPage page)
    {
        if (!IsReady || _renderer == null) return;
        stroke.EnsureBoundsReady();
        bool cleanedLocal = false;
        if (!stroke.Bounds.IsEmpty)
        {
            var r = stroke.Bounds;
            r.Inflate(stroke.BaseThickness * 1.6 + 8.0, stroke.BaseThickness * 1.6 + 8.0);
            cleanedLocal = _renderer.InvalidateDirtyWorldRect(r, _ctx.GetSpatialIndex(), page.OffsetX, page.OffsetY, page.Zoom);
        }
        if (!cleanedLocal)
        {
            _ctx.RequestFullResync();
        }
        else
        {
            _ctx.RequestFrameFlush();
        }
    }

    public bool ApplyEditDelta(BoardEditDelta delta, LiveCommitHint? liveHint = null)
    {
        if (!_attached || _disposed || !EnsureSurfaceReady()) return false;
        if (delta.RequiresFullStrokeResync) return false;

        var page = _ctx.GetPage();
        var spatial = _ctx.GetSpatialIndex();

        if (delta.Kind == BoardEditKind.StrokeAdded && delta.SingleAddedStroke != null)
        {
            var stroke = delta.SingleAddedStroke;
            FlushPendingEraseDirtyNow(page);

            bool canReusePrefix = liveHint.HasValue
                && !liveHint.Value.SingleVisualOnly
                && liveHint.Value.D2DStreamedContinuous
                && liveHint.Value.D2DStreamedEndIndex > 0
                && liveHint.Value.D2DStreamedEndIndex < stroke.Points.Count
                && liveHint.Value.D2DStreamedEndIndex <= liveHint.Value.TaperStartIndex
                && Math.Abs(liveHint.Value.D2DStreamedOffsetX - page.OffsetX) <= 0.5
                && Math.Abs(liveHint.Value.D2DStreamedOffsetY - page.OffsetY) <= 0.5
                && Math.Abs(liveHint.Value.D2DStreamedZoom - page.Zoom) < 1e-4;

            bool appended;
            if (canReusePrefix)
            {
                appended = _renderer!.AppendStrokeRange(stroke, liveHint!.Value.D2DStreamedEndIndex, stroke.Points.Count - 1, page.OffsetX, page.OffsetY, page.Zoom, deferPresent: true);
                if (appended) _renderer.NotifyStrokeCommittedDuringRebuild(stroke);
            }
            else if (liveHint.HasValue && liveHint.Value.D2DStreamedEndIndex > 0)
            {
                var r = stroke.Bounds;
                r.Inflate(stroke.BaseThickness * 1.6 + 8.0, stroke.BaseThickness * 1.6 + 8.0);
                appended = _renderer!.InvalidateDirtyWorldRect(r, spatial, page.OffsetX, page.OffsetY, page.Zoom);
            }
            else
            {
                appended = _renderer!.AppendStroke(stroke, page.OffsetX, page.OffsetY, page.Zoom, deferPresent: true);
            }

            if (appended)
            {
                _ctx.RequestFrameFlush();
            }
            else
            {
                _renderer!.RebuildViewport(spatial, page.Strokes, page.OffsetX, page.OffsetY, page.Zoom, allowProgressive: true, keepCurrentVisualWhileRebuilding: true, stepBudgetMs: ComputeRebuildStepBudgetMs());
                ScheduleProgressivePump(page);
            }
            return true;
        }

        if (delta.Kind == BoardEditKind.EraseStep)
        {
            if (!delta.DirtyWorldRect.IsEmpty)
            {
                _pendingEraseDirtyWorld = _pendingEraseDirtyWorld.IsEmpty
                    ? delta.DirtyWorldRect
                    : Rect.Union(_pendingEraseDirtyWorld, delta.DirtyWorldRect);
                _ctx.RequestFrameFlush();
            }
            return true;
        }

        if (delta.Kind is BoardEditKind.Undo or BoardEditKind.Redo)
        {
            FlushPendingEraseDirtyNow(page);
            if (delta.SingleAddedStroke != null && (delta.RemovedStrokes == null || delta.RemovedStrokes.Count == 0))
            {
                if (_renderer!.AppendStroke(delta.SingleAddedStroke, page.OffsetX, page.OffsetY, page.Zoom, deferPresent: true))
                    return true;
            }
            if (!delta.DirtyWorldRect.IsEmpty)
            {
                if (!_renderer!.InvalidateDirtyWorldRect(delta.DirtyWorldRect, spatial, page.OffsetX, page.OffsetY, page.Zoom))
                    _renderer.RebuildViewport(spatial, page.Strokes, page.OffsetX, page.OffsetY, page.Zoom);
            }
            return true;
        }

        return true;
    }

    public void SyncFullPage(BoardPage page)
    {
        if (!_attached || _disposed || !EnsureSurfaceReady()) return;
        _boundPageId = page.Id;
        _zoomRebuildTimer?.Stop();
        _renderer!.CancelProgressiveRebuild();
        _pendingEraseDirtyWorld = Rect.Empty;

        if (!_renderer.RebuildViewport(_ctx.GetSpatialIndex(), page.Strokes, page.OffsetX, page.OffsetY, page.Zoom, allowProgressive: false))
        {
            OhiBoardDebugLogger.Log("D2D", "Direct2D RebuildViewport failed -> triggering seamless fallback to WPF spatial tiles.");
            _ctx.RequestFallbackToWpf();
        }
    }

    public void ClearAll()
    {
        _generation++;
        _zoomRebuildTimer?.Stop();
        _renderer?.CancelProgressiveRebuild();
        _pendingEraseDirtyWorld = Rect.Empty;
        if (_attached && !_disposed && EnsureSurfaceReady())
        {
            var page = _ctx.GetPage();
            _renderer!.ClearAll(page.OffsetX, page.OffsetY, page.Zoom);
        }
    }

    public void FlushPresent()
    {
        if (!_attached || _disposed || _renderer == null) return;
        if (!_pendingEraseDirtyWorld.IsEmpty)
        {
            FlushPendingEraseDirtyNow(_ctx.GetPage());
        }
        if (_renderer.HasPendingPresent)
        {
            _renderer.FlushPendingPresent();
        }
    }

    public double EstimateMemoryMb() => IsReady ? _renderer!.EstimatedVramMb : 0;

    public void Dispose()
    {
        if (_disposed) return;
        Detach();
        _renderer?.Dispose();
        _renderer = null;
        _disposed = true;
    }

    private bool EnsureSurfaceReady()
    {
        if (!_attached || _disposed || _renderer == null) return false;
        Size vp = _ctx.GetViewportSizeDip();
        if (vp.Width < 16 || vp.Height < 16) return false;

        double dpiScale = _ctx.GetDpiScale();
        if (!_renderer.EnsureSurface(vp.Width, vp.Height, dpiScale > 0.5 ? dpiScale : 1.0, _ctx.GetTuning()))
        {
            OhiBoardDebugLogger.Log("D2D", "Direct2D surface unavailable -> seamless fallback to WPF spatial tiles.");
            _ctx.RequestFallbackToWpf();
            return false;
        }

        var img = _renderer.ImageSource;
        if (img != null && _d2dLayer != null && (!ReferenceEquals(img, _boundImage) || Math.Abs(_boundWidth - vp.Width) > 0.5 || Math.Abs(_boundHeight - vp.Height) > 0.5))
        {
            using (DrawingContext dc = _d2dLayer.RenderOpen())
            {
                dc.DrawImage(img, new Rect(0, 0, vp.Width, vp.Height));
            }
            _boundImage = img;
            _boundWidth = vp.Width;
            _boundHeight = vp.Height;
        }
        return true;
    }

    private void FlushPendingEraseDirtyNow(BoardPage page)
    {
        if (_pendingEraseDirtyWorld.IsEmpty) return;
        Rect dirty = _pendingEraseDirtyWorld;
        _pendingEraseDirtyWorld = Rect.Empty;
        if (EnsureSurfaceReady())
        {
            var spatial = _ctx.GetSpatialIndex();
            if (!_renderer!.InvalidateDirtyWorldRect(dirty, spatial, page.OffsetX, page.OffsetY, page.Zoom))
            {
                _renderer.RebuildViewport(spatial, page.Strokes, page.OffsetX, page.OffsetY, page.Zoom, allowProgressive: true, keepCurrentVisualWhileRebuilding: true, stepBudgetMs: ComputeRebuildStepBudgetMs());
                ScheduleProgressivePump(page);
            }
        }
    }

    private void ScheduleZoomRebuild(BoardPage page)
    {
        long capturedGen = _generation;
        Guid capturedPageId = page.Id;
        if (_zoomRebuildTimer == null)
        {
            _zoomRebuildTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _zoomRebuildTimer.Tick += OnZoomRebuildTick;
        }
        _zoomRebuildTimer.Tag = (capturedGen, capturedPageId);
        _zoomRebuildTimer.Stop();
        _zoomRebuildTimer.Start();
    }

    private void OnZoomRebuildTick(object? sender, EventArgs e)
    {
        _zoomRebuildTimer?.Stop();
        if (!_attached || _disposed || !IsReady) return;
        if (_zoomRebuildTimer?.Tag is ValueTuple<long, Guid> token)
        {
            if (token.Item1 != _generation || _ctx.GetPage().Id != token.Item2) return;
        }
        if (EnsureSurfaceReady())
        {
            var page = _ctx.GetPage();
            _renderer!.RebuildViewport(
                _ctx.GetSpatialIndex(),
                page.Strokes,
                page.OffsetX,
                page.OffsetY,
                page.Zoom,
                allowProgressive: true,
                keepCurrentVisualWhileRebuilding: true,
                stepBudgetMs: ComputeRebuildStepBudgetMs());
            ScheduleProgressivePump(page);
        }
    }

    private void ScheduleProgressivePump(BoardPage page)
    {
        if (_progressivePumpScheduled || _renderer == null || !_renderer.HasPendingProgressiveRebuild || !_attached || _disposed) return;
        _progressivePumpScheduled = true;
        long capturedGen = _generation;
        Guid capturedPageId = page.Id;
        long capturedRev = page.Revision;

        _ctx.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _progressivePumpScheduled = false;
            if (!_attached || _disposed || !IsReady || _renderer == null || !_renderer.HasPendingProgressiveRebuild) return;
            var curPage = _ctx.GetPage();
            if (capturedGen != _generation || curPage.Id != capturedPageId) return;
            _ = capturedRev; // Rebuild maintains newly committed strokes via NotifyStrokeCommittedDuringRebuild

            if (_renderer.StepProgressiveRebuild(_ctx.GetSpatialIndex(), ComputeRebuildStepBudgetMs()))
            {
                ScheduleProgressivePump(curPage);
            }
        });
    }

    private static double ComputeRebuildStepBudgetMs()
    {
        double hz = SystemPerformanceProfiler.ActiveDisplay.ExactHz;
        if (hz >= 120.0) return 2.5;
        if (hz >= 75.0) return 3.2;
        if (hz <= 35.0) return 6.0;
        return 4.0;
    }
}
