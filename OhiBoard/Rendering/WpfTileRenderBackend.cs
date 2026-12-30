using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Rendering;

/// <summary>
/// Stable WPF retained-visual rendering backend with 512x512 world-space spatial tile BitmapCache,
/// hard VRAM budget enforcement, uncached 16-stroke Hot-Tail for O(1) pen-up commits, and
/// generation-guarded async tile refreshes so stale timers/callbacks never leak or mutate old pages.
/// </summary>
internal sealed class WpfTileRenderBackend : IBoardRenderBackend
{
    private const double GpuTileSizeWorld = 512.0;
    private const int HotTailCapacity = 16;
    private const double MaxSingleTileCacheDimPx = 1024.0;

    private sealed class StrokeGpuBucket
    {
        public readonly ContainerVisual Visual = new();
        public readonly BitmapCache Cache = new() { EnableClearType = false, SnapsToDevicePixels = false, RenderAtScale = 1.0 };
        public readonly List<StrokeItem> Strokes;
        public readonly long TileKey;
        public readonly bool IsHotTail;
        public Rect UnionBounds = Rect.Empty;
        public bool BoundsDirty;
        public bool CacheActive;

        public StrokeGpuBucket(int initialCap, long tileKey = 0, bool isHotTail = false)
        {
            TileKey = tileKey;
            IsHotTail = isHotTail;
            Strokes = new List<StrokeItem>(initialCap);
        }
    }

    private readonly RenderBackendContext _ctx;
    private ContainerVisual? _committedLayer;
    private bool _attached;
    private bool _disposed;
    private long _generation;
    private Guid _boundPageId;

    private readonly Dictionary<StrokeItem, Visual> _strokeVisualMap = new();
    private readonly Dictionary<StrokeItem, StrokeGpuBucket> _strokeBucketMap = new();
    private readonly Dictionary<long, StrokeGpuBucket> _spatialTileBuckets = new();
    private readonly List<StrokeGpuBucket> _gpuBuckets = new();
    private StrokeGpuBucket? _hotTailBucket;
    private readonly Queue<StrokeGpuBucket> _pendingScaleRefreshQueue = new();
    private bool _staggeredScaleRefreshScheduled;
    private readonly HashSet<StrokeGpuBucket> _eraserDemotedBuckets = new();
    private DispatcherTimer? _eraserRecacheTimer;
    private DispatcherTimer? _cacheScaleDebounceTimer;
    private int _strokesPerGpuBucket = 64;
    private int _activeCachedBuckets;
    private double _lastBucketCacheScale = 1.0;

    public WpfTileRenderBackend(RenderBackendContext ctx)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _strokesPerGpuBucket = Math.Clamp(ctx.GetTuning().StrokesPerGpuBucket, 16, 128);
    }

    public string BackendId => "Wpf";
    public string DisplayLabel => "WPF 512px 空间瓦片";
    public bool IsReady => _attached && !_disposed;
    public bool IsGpuCacheActive => _activeCachedBuckets > 0;
    public int ActiveBucketCount => _activeCachedBuckets;
    public double CacheScale => _lastBucketCacheScale;
    public bool SupportsLiveChunkStreaming => false;
    public long Generation => _generation;

    public void Attach(ContainerVisual committedLayer, DrawingVisual d2dLayer)
    {
        if (_disposed) return;
        _committedLayer = committedLayer;
        _attached = true;
        _generation++;
        // Ensure D2D surface visual is empty when WPF backend owns committed ink
        using (DrawingContext dc = d2dLayer.RenderOpen()) { }
    }

    public void Detach()
    {
        _generation++;
        _attached = false;
        StopTimers();
        ClearVisualsOnly();
        _committedLayer = null;
    }

    public void BindPage(BoardPage page)
    {
        _generation++;
        _boundPageId = page.Id;
        StopTimers();
        ClearVisualsOnly();
    }

    public void OnViewportChanged(BoardPage page)
    {
        if (!_attached || _disposed) return;
        ScheduleCommittedCacheScaleRefresh(page);
    }

    public void OnResize(double viewportWidthDip, double viewportHeightDip, double dpiScale)
    {
        if (!_attached || _disposed) return;
        ScheduleCommittedCacheScaleRefresh(_ctx.GetPage());
    }

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        _strokesPerGpuBucket = Math.Clamp(plan.StrokesPerGpuBucket, 16, 128);
        if (_cacheScaleDebounceTimer != null)
        {
            _cacheScaleDebounceTimer.Interval = TimeSpan.FromMilliseconds(plan.CommittedCacheDebounceMs);
        }
        if (_attached && !_disposed)
        {
            UpdateCommittedLayerCacheMode(_ctx.GetPage());
        }
    }

    public bool TryStreamLiveChunk(StrokeItem stroke, int startIndex, int endIndex, BoardPage page) => false;
    public void CancelStreamedLiveStroke(StrokeItem stroke, BoardPage page) { }
    public void FlushPresent() { }

    public bool ApplyEditDelta(BoardEditDelta delta, LiveCommitHint? liveHint = null)
    {
        if (!_attached || _disposed) return false;
        if (delta.RequiresFullStrokeResync) return false;

        if (delta.Kind == BoardEditKind.StrokeAdded && delta.SingleAddedStroke != null)
        {
            var stroke = delta.SingleAddedStroke;
            Visual committedVisual;
            if (liveHint.HasValue && liveHint.Value.PromotedWpfVisual != null)
            {
                committedVisual = liveHint.Value.PromotedWpfVisual;
            }
            else
            {
                if (stroke.Points.Count <= 1500) stroke.CachedGeometry ??= _ctx.BuildStrokeGeometry(stroke);
                committedVisual = CreateCommittedStrokeVisual(stroke);
            }
            MountStrokeIntoLastBucket(stroke, committedVisual);
            return true;
        }

        if (delta.Kind == BoardEditKind.EraseStep)
        {
            ApplyEraseStepVisuals(delta.RemovedStrokes, delta.AddedStrokes);
            return true;
        }

        if (delta.Kind is BoardEditKind.Undo or BoardEditKind.Redo)
        {
            ApplyUndoRedoVisuals(delta.RemovedStrokes, delta.AddedStrokes);
            return true;
        }

        return true;
    }

    public void ClearAll()
    {
        _generation++;
        StopTimers();
        ClearVisualsOnly();
    }

    public void SyncFullPage(BoardPage page)
    {
        if (!_attached || _disposed) return;
        _boundPageId = page.Id;

        var activeSet = new HashSet<StrokeItem>(page.Strokes);
        List<StrokeItem>? toRemove = null;
        foreach (var kv in _strokeVisualMap)
        {
            if (!activeSet.Contains(kv.Key))
            {
                toRemove ??= new List<StrokeItem>();
                toRemove.Add(kv.Key);
            }
        }

        if (toRemove != null)
        {
            foreach (var rem in toRemove)
            {
                if (_strokeVisualMap.TryGetValue(rem, out var dv))
                {
                    if (_strokeBucketMap.TryGetValue(rem, out var bucket))
                    {
                        bucket.Visual.Children.Remove(dv);
                        bucket.Strokes.Remove(rem);
                        bucket.BoundsDirty = true;
                        _strokeBucketMap.Remove(rem);
                    }
                    _strokeVisualMap.Remove(rem);
                }
            }
            PruneEmptyBuckets();
        }

        // Collect strokes needing geometry pre-build; run multi-core Parallel.For when >= 16 strokes!
        List<StrokeItem>? needGeom = null;
        for (int i = 0; i < page.Strokes.Count; i++)
        {
            var s = page.Strokes[i];
            if (s.CachedGeometry == null || s.Bounds.IsEmpty)
            {
                needGeom ??= new List<StrokeItem>();
                needGeom.Add(s);
            }
        }
        if (needGeom != null)
        {
            if (needGeom.Count >= 16)
            {
                Parallel.For(0, needGeom.Count, i =>
                {
                    var st = needGeom[i];
                    if (st.Bounds.IsEmpty) st.RecomputeBounds();
                    st.CachedGeometry ??= _ctx.BuildStrokeGeometry(st);
                });
            }
            else
            {
                for (int i = 0; i < needGeom.Count; i++)
                {
                    var st = needGeom[i];
                    if (st.Bounds.IsEmpty) st.RecomputeBounds();
                    st.CachedGeometry ??= _ctx.BuildStrokeGeometry(st);
                }
            }
        }

        for (int i = 0; i < page.Strokes.Count; i++)
        {
            var s = page.Strokes[i];
            if (!_strokeVisualMap.ContainsKey(s))
            {
                var dv = CreateCommittedStrokeVisual(s);
                MountStrokeIntoSpatialTile(s, dv, deferCacheUpdate: true);
            }
        }

        UpdateCommittedLayerCacheMode(page);
    }

    public double EstimateMemoryMb()
    {
        double totalMb = 0;
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            totalMb += EstimateBucketMemoryMb(_gpuBuckets[i]);
        }
        return totalMb;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Detach();
        _disposed = true;
    }

    private void ApplyEraseStepVisuals(IReadOnlyList<StrokeItem>? removed, IReadOnlyList<StrokeItem>? added)
    {
        StrokeGpuBucket? preferredBucket = null;

        if (removed != null)
        {
            for (int i = 0; i < removed.Count; i++)
            {
                var s = removed[i];
                if (_strokeVisualMap.TryGetValue(s, out var oldVisual))
                {
                    if (_strokeBucketMap.TryGetValue(s, out var hostBucket))
                    {
                        SuspendTileCacheDuringErase(hostBucket);
                        hostBucket.Visual.Children.Remove(oldVisual);
                        int bIdx = hostBucket.Strokes.IndexOf(s);
                        if (bIdx >= 0)
                        {
                            int lastBIdx = hostBucket.Strokes.Count - 1;
                            if (bIdx != lastBIdx) hostBucket.Strokes[bIdx] = hostBucket.Strokes[lastBIdx];
                            hostBucket.Strokes.RemoveAt(lastBIdx);
                        }
                        _strokeBucketMap.Remove(s);
                        preferredBucket ??= hostBucket;
                    }
                    _strokeVisualMap.Remove(s);
                }
            }
        }

        if (added != null)
        {
            for (int i = 0; i < added.Count; i++)
            {
                var frag = added[i];
                if (frag.Points.Count <= 1500) frag.CachedGeometry = _ctx.BuildStrokeGeometry(frag);
                var fragDv = CreateCommittedStrokeVisual(frag);
                if (preferredBucket != null && preferredBucket.Strokes.Count > 0)
                {
                    _strokeVisualMap[frag] = fragDv;
                    _strokeBucketMap[frag] = preferredBucket;
                    preferredBucket.Strokes.Add(frag);
                    preferredBucket.Visual.Children.Add(fragDv);
                }
                else
                {
                    MountStrokeIntoLastBucket(frag, fragDv);
                }
            }
        }

        if (removed != null) PruneEmptyBuckets();
    }

    private void ApplyUndoRedoVisuals(IReadOnlyList<StrokeItem>? toRemove, IReadOnlyList<StrokeItem>? toAdd)
    {
        if ((toRemove == null || toRemove.Count == 0) && (toAdd == null || toAdd.Count == 0))
            return;

        var touchedBuckets = new HashSet<StrokeGpuBucket>();

        if (toRemove != null)
        {
            for (int i = 0; i < toRemove.Count; i++)
            {
                var s = toRemove[i];
                if (_strokeVisualMap.TryGetValue(s, out var vis))
                {
                    if (_strokeBucketMap.TryGetValue(s, out var b))
                    {
                        b.Visual.Children.Remove(vis);
                        b.Strokes.Remove(s);
                        b.BoundsDirty = true;
                        _strokeBucketMap.Remove(s);
                        touchedBuckets.Add(b);
                    }
                    _strokeVisualMap.Remove(s);
                }
            }
        }

        if (toAdd != null)
        {
            for (int i = 0; i < toAdd.Count; i++)
            {
                var s = toAdd[i];
                if (_strokeVisualMap.ContainsKey(s)) continue;
                if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
                s.CachedGeometry ??= _ctx.BuildStrokeGeometry(s);
                var dv = CreateCommittedStrokeVisual(s);
                var tile = MountStrokeIntoSpatialTile(s, dv, deferCacheUpdate: true);
                touchedBuckets.Add(tile);
            }
        }

        var page = _ctx.GetPage();
        Rect visibleWorld = GetExpandedVisibleWorldRect(page);
        foreach (var b in touchedBuckets)
        {
            if (b.Strokes.Count == 0) RemoveEmptyBucket(b);
            else UpdateSingleBucketCacheMode(b, page, visibleWorld);
        }
        EnforceGpuCacheVramBudget(visibleWorld);
    }

    private DrawingVisual CreateCommittedStrokeVisual(StrokeItem stroke)
    {
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            _ctx.DrawStroke(stroke, dc);
        }
        return dv;
    }

    private void ClearVisualsOnly()
    {
        _eraserDemotedBuckets.Clear();
        _pendingScaleRefreshQueue.Clear();
        _strokeVisualMap.Clear();
        _strokeBucketMap.Clear();
        _spatialTileBuckets.Clear();
        foreach (var b in _gpuBuckets)
        {
            b.Visual.CacheMode = null;
            b.Visual.Children.Clear();
            b.Strokes.Clear();
            b.CacheActive = false;
        }
        _gpuBuckets.Clear();
        if (_hotTailBucket != null)
        {
            _hotTailBucket.Visual.Children.Clear();
            _hotTailBucket.Strokes.Clear();
            _hotTailBucket = null;
        }
        _committedLayer?.Children.Clear();
        _activeCachedBuckets = 0;
    }

    private void StopTimers()
    {
        _eraserRecacheTimer?.Stop();
        _cacheScaleDebounceTimer?.Stop();
    }

    private void PruneEmptyBuckets()
    {
        for (int b = _gpuBuckets.Count - 1; b >= 0; b--)
        {
            if (_gpuBuckets[b].Strokes.Count == 0) RemoveEmptyBucket(_gpuBuckets[b]);
        }
        if (_hotTailBucket != null && _hotTailBucket.Strokes.Count == 0)
        {
            RemoveEmptyBucket(_hotTailBucket);
        }
    }

    private void ScheduleCommittedCacheScaleRefresh(BoardPage page)
    {
        if (_gpuBuckets.Count == 0) return;

        var tuning = _ctx.GetTuning();
        double desired = Math.Clamp(page.Zoom, 0.5, Math.Min(tuning.CommittedCacheMaxScale, 1.5));
        bool zoomChanged = Math.Abs(desired - _lastBucketCacheScale) / Math.Max(0.1, _lastBucketCacheScale) >= 0.22;
        if (!zoomChanged && _activeCachedBuckets >= _gpuBuckets.Count) return;

        long capturedGen = _generation;
        Guid capturedPageId = page.Id;
        if (_cacheScaleDebounceTimer == null)
        {
            _cacheScaleDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(tuning.CommittedCacheDebounceMs)
            };
        }
        else
        {
            _cacheScaleDebounceTimer.Stop();
        }
        _cacheScaleDebounceTimer.Tag = (capturedGen, capturedPageId);
        _cacheScaleDebounceTimer.Tick -= OnCacheScaleDebounceTick;
        _cacheScaleDebounceTimer.Tick += OnCacheScaleDebounceTick;
        _cacheScaleDebounceTimer.Start();
    }

    private void OnCacheScaleDebounceTick(object? sender, EventArgs e)
    {
        _cacheScaleDebounceTimer?.Stop();
        if (!_attached || _disposed) return;
        if (_cacheScaleDebounceTimer?.Tag is ValueTuple<long, Guid> token)
        {
            if (token.Item1 != _generation || _ctx.GetPage().Id != token.Item2) return;
        }
        BeginStaggeredCommittedCacheRefresh(_ctx.GetPage());
    }

    private void BeginStaggeredCommittedCacheRefresh(BoardPage page)
    {
        var tuning = _ctx.GetTuning();
        if (!tuning.EnableInkGpuCache || _gpuBuckets.Count == 0) return;
        Rect visibleWorld = GetExpandedVisibleWorldRect(page);
        _pendingScaleRefreshQueue.Clear();

        var offscreenTiles = new List<StrokeGpuBucket>();
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (b.IsHotTail || b.Strokes.Count == 0) continue;
            bool visible = b.UnionBounds.IsEmpty || b.UnionBounds.IntersectsWith(visibleWorld);
            if (visible) _pendingScaleRefreshQueue.Enqueue(b);
            else offscreenTiles.Add(b);
        }
        foreach (var off in offscreenTiles) _pendingScaleRefreshQueue.Enqueue(off);
        EnforceGpuCacheVramBudget(visibleWorld);
        PumpStaggeredScaleRefresh();
    }

    private void PumpStaggeredScaleRefresh()
    {
        if (_staggeredScaleRefreshScheduled || _pendingScaleRefreshQueue.Count == 0 || !_attached || _disposed) return;
        _staggeredScaleRefreshScheduled = true;
        long capturedGen = _generation;
        Guid capturedPageId = _ctx.GetPage().Id;

        _ctx.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _staggeredScaleRefreshScheduled = false;
            if (!_attached || _disposed || capturedGen != _generation) return;
            var page = _ctx.GetPage();
            if (page.Id != capturedPageId || _pendingScaleRefreshQueue.Count == 0) return;

            var tuning = _ctx.GetTuning();
            Rect visibleWorld = GetExpandedVisibleWorldRect(page);
            double budgetSoftMb = Math.Max(32.0, tuning.GpuCacheVramBudgetMb) * 0.85;
            int processed = 0;
            while (_pendingScaleRefreshQueue.Count > 0 && processed < 1)
            {
                var b = _pendingScaleRefreshQueue.Dequeue();
                if (b.Strokes.Count == 0 || b.IsHotTail) continue;
                bool isVisible = b.UnionBounds.IsEmpty || b.UnionBounds.IntersectsWith(visibleWorld);
                if (!isVisible && !b.CacheActive && EstimateMemoryMb() >= budgetSoftMb)
                    continue;
                UpdateSingleBucketCacheMode(b, page, visibleWorld, allowOffscreenPreCache: true);
                processed++;
            }
            EnforceGpuCacheVramBudget(visibleWorld);
            if (_pendingScaleRefreshQueue.Count > 0)
            {
                PumpStaggeredScaleRefresh();
            }
        });
    }

    private double GetEffectiveTileDimCap() => _ctx.GetTuning().EffectiveTier switch
    {
        PerformanceTier.UltraLight => 768.0,
        PerformanceTier.Balanced => 896.0,
        _ => MaxSingleTileCacheDimPx
    };

    private double EstimateBucketMemoryMb(StrokeGpuBucket b)
    {
        if (!b.CacheActive || b.UnionBounds.IsEmpty) return 0;
        var tuning = _ctx.GetTuning();
        double s = Math.Max(0.25, b.Cache.RenderAtScale);
        double dimCap = Math.Min(tuning.CommittedCacheMaxDimPx, GetEffectiveTileDimCap());
        double w = Math.Min(dimCap, Math.Max(1.0, b.UnionBounds.Width * s));
        double h = Math.Min(dimCap, Math.Max(1.0, b.UnionBounds.Height * s));
        return (w * h * 4.0) / (1024.0 * 1024.0);
    }

    private double ComputeSafeBucketCacheScale(StrokeGpuBucket bucket, BoardPage page)
    {
        var tuning = _ctx.GetTuning();
        double target = Math.Clamp(page.Zoom, 0.5, Math.Min(tuning.CommittedCacheMaxScale, 1.5));
        if (bucket.BoundsDirty)
        {
            bucket.UnionBounds = Rect.Empty;
            foreach (var s in bucket.Strokes)
            {
                if (s.Bounds.IsEmpty) s.RecomputeBounds();
                if (!s.Bounds.IsEmpty) bucket.UnionBounds.Union(s.Bounds);
            }
            bucket.BoundsDirty = false;
        }
        if (!bucket.UnionBounds.IsEmpty)
        {
            double maxDim = Math.Max(bucket.UnionBounds.Width, bucket.UnionBounds.Height);
            double maxTex = Math.Min(tuning.CommittedCacheMaxDimPx, GetEffectiveTileDimCap());
            if (maxDim * target > maxTex && maxDim > 1.0)
            {
                target = Math.Clamp(maxTex / maxDim, 0.25, Math.Min(tuning.CommittedCacheMaxScale, 1.5));
            }
        }
        return target;
    }

    private Rect GetExpandedVisibleWorldRect(BoardPage page)
    {
        Size vp = _ctx.GetViewportSizeDip();
        double w = vp.Width > 10 ? vp.Width : 1920;
        double h = vp.Height > 10 ? vp.Height : 1080;
        double invZ = 1.0 / Math.Max(0.05, page.Zoom);
        double left = (0 - page.OffsetX) * invZ;
        double top = (0 - page.OffsetY) * invZ;
        double ww = w * invZ;
        double wh = h * invZ;
        return new Rect(left - ww * 0.5, top - wh * 0.5, ww * 2.0, wh * 2.0);
    }

    private void UpdateSingleBucketCacheMode(StrokeGpuBucket bucket, BoardPage page, Rect? visibleWorldOpt = null, bool allowOffscreenPreCache = false)
    {
        if (bucket.IsHotTail || _eraserDemotedBuckets.Contains(bucket)) return;
        var tuning = _ctx.GetTuning();
        bool isVisible = !visibleWorldOpt.HasValue || bucket.UnionBounds.IsEmpty || bucket.UnionBounds.IntersectsWith(visibleWorldOpt.Value);
        bool shouldCache = tuning.EnableInkGpuCache && (isVisible || allowOffscreenPreCache) &&
            (bucket.Strokes.Count >= tuning.CommittedCacheMinStrokes ||
             (page.Strokes.Count >= tuning.CommittedCacheMinStrokes && bucket.Strokes.Count >= 4));

        if (shouldCache)
        {
            double safeScale = ComputeSafeBucketCacheScale(bucket, page);
            if (!bucket.CacheActive)
            {
                bucket.Cache.RenderAtScale = safeScale;
                bucket.Visual.CacheMode = bucket.Cache;
                bucket.CacheActive = true;
                _activeCachedBuckets++;
            }
            else if (Math.Abs(safeScale - bucket.Cache.RenderAtScale) / Math.Max(0.1, bucket.Cache.RenderAtScale) > 0.22)
            {
                bucket.Cache.RenderAtScale = safeScale;
            }
            _lastBucketCacheScale = safeScale;
        }
        else if (bucket.CacheActive)
        {
            bucket.Visual.CacheMode = null;
            bucket.CacheActive = false;
            _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
        }
    }

    private void UpdateCommittedLayerCacheMode(BoardPage page)
    {
        int prevActive = _activeCachedBuckets;
        var tuning = _ctx.GetTuning();
        Rect visibleWorld = GetExpandedVisibleWorldRect(page);
        double budgetSoftMb = Math.Max(32.0, tuning.GpuCacheVramBudgetMb) * 0.85;
        double estMb = 0;

        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (b.IsHotTail) continue;
            bool visible = b.UnionBounds.IsEmpty || b.UnionBounds.IntersectsWith(visibleWorld);
            if (visible)
            {
                UpdateSingleBucketCacheMode(b, page, visibleWorld, allowOffscreenPreCache: false);
                estMb += EstimateBucketMemoryMb(b);
            }
        }

        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (b.IsHotTail || b.CacheActive) continue;
            if (estMb >= budgetSoftMb) break;
            UpdateSingleBucketCacheMode(b, page, visibleWorld, allowOffscreenPreCache: true);
            estMb += EstimateBucketMemoryMb(b);
        }

        EnforceGpuCacheVramBudget(visibleWorld);
        if (_activeCachedBuckets != prevActive)
        {
            OhiBoardDebugLogger.LogInk($"GpuTiles active={_activeCachedBuckets}/{_gpuBuckets.Count} strokes={page.Strokes.Count} scale={_lastBucketCacheScale:0.00} estVram={EstimateMemoryMb():0.0}MB");
        }
    }

    private void EnforceGpuCacheVramBudget(Rect visibleWorld)
    {
        double budgetMb = Math.Max(32.0, _ctx.GetTuning().GpuCacheVramBudgetMb);
        double totalMb = EstimateMemoryMb();
        if (totalMb <= budgetMb) return;

        double targetMb = budgetMb * 0.82;
        double viewCx = visibleWorld.Left + visibleWorld.Width * 0.5;
        double viewCy = visibleWorld.Top + visibleWorld.Height * 0.5;

        var offscreen = new List<(StrokeGpuBucket Bucket, double DistSq, double EstMb)>();
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (!b.CacheActive || b.UnionBounds.IsEmpty) continue;
            if (b.UnionBounds.IntersectsWith(visibleWorld)) continue;
            double bcx = b.UnionBounds.Left + b.UnionBounds.Width * 0.5;
            double bcy = b.UnionBounds.Top + b.UnionBounds.Height * 0.5;
            double dx = bcx - viewCx, dy = bcy - viewCy;
            offscreen.Add((b, dx * dx + dy * dy, EstimateBucketMemoryMb(b)));
        }
        offscreen.Sort((a, b) => b.DistSq.CompareTo(a.DistSq));
        for (int i = 0; i < offscreen.Count && totalMb > targetMb; i++)
        {
            var (bucket, _, estMb) = offscreen[i];
            bucket.Visual.CacheMode = null;
            bucket.CacheActive = false;
            _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
            totalMb -= estMb;
        }
        if (totalMb <= budgetMb) return;

        double scaleRatio = Math.Sqrt(targetMb / Math.Max(1.0, totalMb));
        totalMb = 0;
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (!b.CacheActive) continue;
            double nextScale = Math.Clamp(b.Cache.RenderAtScale * scaleRatio, 0.25, 1.5);
            if (Math.Abs(nextScale - b.Cache.RenderAtScale) > 0.03)
            {
                b.Cache.RenderAtScale = nextScale;
            }
            totalMb += EstimateBucketMemoryMb(b);
        }
        if (totalMb <= budgetMb) return;

        var activeList = new List<(StrokeGpuBucket Bucket, double DistSq, double EstMb)>(_activeCachedBuckets);
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (!b.CacheActive) continue;
            double bcx = b.UnionBounds.Left + b.UnionBounds.Width * 0.5;
            double bcy = b.UnionBounds.Top + b.UnionBounds.Height * 0.5;
            double dx = bcx - viewCx, dy = bcy - viewCy;
            activeList.Add((b, dx * dx + dy * dy, EstimateBucketMemoryMb(b)));
        }
        activeList.Sort((a, b) => b.DistSq.CompareTo(a.DistSq));
        for (int i = 0; i < activeList.Count && totalMb > targetMb; i++)
        {
            var (bucket, _, estMb) = activeList[i];
            bucket.Visual.CacheMode = null;
            bucket.CacheActive = false;
            _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
            totalMb -= estMb;
        }
    }

    private static long ComputeSpatialTileKey(StrokeItem stroke)
    {
        if (stroke.Bounds.IsEmpty && stroke.Points.Count > 0) stroke.RecomputeBounds();
        var b = stroke.Bounds;
        int tx = b.IsEmpty ? 0 : (int)Math.Floor((b.Left + b.Width * 0.5) / GpuTileSizeWorld);
        int ty = b.IsEmpty ? 0 : (int)Math.Floor((b.Top + b.Height * 0.5) / GpuTileSizeWorld);
        return ((long)tx << 32) | (uint)ty;
    }

    private void SuspendTileCacheDuringErase(StrokeGpuBucket bucket)
    {
        if (bucket.IsHotTail) return;
        if (bucket.CacheActive)
        {
            bucket.Visual.CacheMode = null;
            bucket.CacheActive = false;
            _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
        }
        _eraserDemotedBuckets.Add(bucket);

        long capturedGen = _generation;
        if (_eraserRecacheTimer == null)
        {
            _eraserRecacheTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(240) };
            _eraserRecacheTimer.Tick += OnEraserRecacheTick;
        }
        _eraserRecacheTimer.Tag = capturedGen;
        _eraserRecacheTimer.Stop();
        _eraserRecacheTimer.Start();
    }

    private void OnEraserRecacheTick(object? sender, EventArgs e)
    {
        _eraserRecacheTimer?.Stop();
        if (!_attached || _disposed) return;
        if (_eraserRecacheTimer?.Tag is long gen && gen != _generation) return;
        if (_eraserDemotedBuckets.Count == 0) return;

        foreach (var b in _eraserDemotedBuckets)
        {
            if (b.Strokes.Count > 0 && !b.IsHotTail)
            {
                b.BoundsDirty = true;
                _pendingScaleRefreshQueue.Enqueue(b);
            }
        }
        _eraserDemotedBuckets.Clear();
        PumpStaggeredScaleRefresh();
    }

    private void RemoveEmptyBucket(StrokeGpuBucket bucket)
    {
        _eraserDemotedBuckets.Remove(bucket);
        if (bucket.CacheActive) _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
        bucket.Visual.CacheMode = null;
        bucket.CacheActive = false;
        _committedLayer?.Children.Remove(bucket.Visual);
        if (bucket.IsHotTail)
        {
            if (ReferenceEquals(_hotTailBucket, bucket)) _hotTailBucket = null;
        }
        else
        {
            _spatialTileBuckets.Remove(bucket.TileKey);
            _gpuBuckets.Remove(bucket);
        }
    }

    private void FlushHotTailToSpatialTiles()
    {
        var tail = _hotTailBucket;
        if (tail == null || tail.Strokes.Count == 0) return;

        var moved = new List<(StrokeItem Stroke, Visual Visual)>(tail.Strokes.Count);
        for (int i = 0; i < tail.Strokes.Count; i++)
        {
            var s = tail.Strokes[i];
            if (_strokeVisualMap.TryGetValue(s, out var vis))
            {
                moved.Add((s, vis));
            }
        }
        tail.Visual.Children.Clear();
        tail.Strokes.Clear();

        var touchedTiles = new HashSet<StrokeGpuBucket>();
        for (int i = 0; i < moved.Count; i++)
        {
            var (s, vis) = moved[i];
            var tile = MountStrokeIntoSpatialTile(s, vis, deferCacheUpdate: true);
            touchedTiles.Add(tile);
        }

        var page = _ctx.GetPage();
        Rect visibleWorld = GetExpandedVisibleWorldRect(page);
        foreach (var tile in touchedTiles) UpdateSingleBucketCacheMode(tile, page, visibleWorld);
        EnforceGpuCacheVramBudget(visibleWorld);
    }

    private StrokeGpuBucket MountStrokeIntoSpatialTile(StrokeItem stroke, Visual visual, bool deferCacheUpdate = false)
    {
        long key = ComputeSpatialTileKey(stroke);
        if (!_spatialTileBuckets.TryGetValue(key, out var bucket))
        {
            bucket = new StrokeGpuBucket(Math.Max(32, _strokesPerGpuBucket), key, isHotTail: false);
            _spatialTileBuckets[key] = bucket;
            _gpuBuckets.Add(bucket);
            if (_committedLayer != null)
            {
                int insertIdx = (_hotTailBucket != null && _committedLayer.Children.Count > 0)
                    ? _committedLayer.Children.Count - 1
                    : _committedLayer.Children.Count;
                _committedLayer.Children.Insert(insertIdx, bucket.Visual);
            }
        }

        bucket.Strokes.Add(stroke);
        bucket.Visual.Children.Add(visual);
        if (!stroke.Bounds.IsEmpty)
        {
            if (bucket.UnionBounds.IsEmpty) bucket.UnionBounds = stroke.Bounds;
            else bucket.UnionBounds.Union(stroke.Bounds);
        }
        _strokeVisualMap[stroke] = visual;
        _strokeBucketMap[stroke] = bucket;

        if (!deferCacheUpdate)
        {
            var page = _ctx.GetPage();
            Rect visibleWorld = GetExpandedVisibleWorldRect(page);
            UpdateSingleBucketCacheMode(bucket, page, visibleWorld);
            EnforceGpuCacheVramBudget(visibleWorld);
        }
        return bucket;
    }

    private void MountStrokeIntoLastBucket(StrokeItem stroke, Visual visual)
    {
        if (_hotTailBucket == null)
        {
            _hotTailBucket = new StrokeGpuBucket(HotTailCapacity, tileKey: 0, isHotTail: true);
            _committedLayer?.Children.Add(_hotTailBucket.Visual);
        }
        else if (_hotTailBucket.Strokes.Count >= HotTailCapacity)
        {
            FlushHotTailToSpatialTiles();
        }

        if (stroke.Bounds.IsEmpty && stroke.Points.Count > 0) stroke.RecomputeBounds();
        _hotTailBucket.Strokes.Add(stroke);
        _hotTailBucket.Visual.Children.Add(visual);
        _strokeVisualMap[stroke] = visual;
        _strokeBucketMap[stroke] = _hotTailBucket;
    }
}
