using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public sealed partial class InfiniteBoardCanvas
{
    #region Stroke & Image Editing Helpers

    private StrokeItem CreateStrokeAt(Point worldPt, float? hwPressure)
    {
        bool isHi = CurrentTool == BoardTool.Highlighter;
        double thicknessWorld = (isHi ? HighlighterThickness : PenThickness) / Math.Sqrt(Math.Max(0.25, _page.Zoom));
        var brush = isHi ? BrushStyle.Monoline : PenBrush;
        float initPressure = hwPressure.HasValue
            ? MapHardwarePressure(brush, hwPressure.Value)
            : (brush == BrushStyle.BrushPen ? 1.18f : 1.0f);

        var stroke = new StrokeItem
        {
            Color = isHi ? Color.FromArgb(115, HighlighterColor.R, HighlighterColor.G, HighlighterColor.B) : PenColor,
            BaseThickness = Math.Clamp(thicknessWorld, 1.0, 120.0),
            IsHighlighter = isHi,
            ShapeKind = CurrentTool,
            Brush = brush
        };
        stroke.AddPoint(new StrokePoint(worldPt.X, worldPt.Y, initPressure));
        return stroke;
    }

    private static float MapHardwarePressure(BrushStyle brush, float hwP)
    {
        return brush switch
        {
            BrushStyle.BrushPen => 0.35f + hwP * 1.45f,    // 0.35..1.80
            BrushStyle.Calligraphy => 0.65f + hwP * 0.65f, // 0.65..1.30
            BrushStyle.Pencil => 0.70f + hwP * 0.50f,      // 0.70..1.20
            _ => 1.0f
        };
    }

    /// <summary>
    /// Appends a micro-stabilized stroke point.
    /// Applies a lightweight velocity-adaptive 1€ micro anti-jitter filter (cancels ±1..2px sensor wobble
    /// while preserving sharp corners &amp; fast strokes) and checks 0.75px spacing against lastAcceptedScreen.
    /// </summary>
    private bool AppendStrokePoint(
        StrokeItem stroke,
        Point rawScreenPt,
        ref MicroStabilizer stabilizer,
        ref Point lastAcceptedScreen,
        ref long lastTicks,
        float? hwPressure)
    {
        if (stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse)
        {
            Point w = ScreenToWorld(rawScreenPt);
            if (stroke.Points.Count == 1)
                stroke.Points.Add(new StrokePoint(w.X, w.Y, 1.0f));
            else
                stroke.Points[^1] = new StrokePoint(w.X, w.Y, 1.0f);
            lastAcceptedScreen = rawScreenPt;
            stroke.CachedGeometry = null;
            return true;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        double dtMs = Math.Max(0.5, (nowTicks - lastTicks) * InvTimestampFreqMs);

        Point filteredScreen = stabilizer.Filter(rawScreenPt, dtMs * 0.001, MicroStabilizerLevel);
        double dx = filteredScreen.X - lastAcceptedScreen.X;
        double dy = filteredScreen.Y - lastAcceptedScreen.Y;
        double distSq = dx * dx + dy * dy;
        // Hardware-adaptive point spacing (0.65px high-end, 0.75px balanced, 1.05px low-power CPU)
        double minSpSq = _tuning.MinPointSpacingPx * _tuning.MinPointSpacingPx;
        if (distSq < minSpSq) return false;

        lastAcceptedScreen = filteredScreen;
        lastTicks = nowTicks;

        Point worldPt = ScreenToWorld(filteredScreen);

        float targetPressure;
        float smoothing;
        if (hwPressure.HasValue)
        {
            targetPressure = MapHardwarePressure(stroke.Brush, hwPressure.Value);
            smoothing = 0.45f;
        }
        else
        {
            double speed = Math.Sqrt(distSq) / dtMs; // px/ms
            switch (stroke.Brush)
            {
                case BrushStyle.BrushPen:
                    targetPressure = (float)Math.Clamp(1.68 - speed * 0.62, 0.38, 1.68);
                    smoothing = 0.26f;
                    break;
                case BrushStyle.Calligraphy:
                    targetPressure = (float)Math.Clamp(1.20 - speed * 0.24, 0.72, 1.20);
                    smoothing = 0.28f;
                    break;
                case BrushStyle.Pencil:
                    targetPressure = (float)Math.Clamp(1.14 - speed * 0.16, 0.72, 1.14);
                    smoothing = 0.26f;
                    break;
                default:
                    targetPressure = 1.0f;
                    smoothing = 1.0f;
                    break;
            }
        }

        float prevPressure = stroke.Points.Count > 0 ? stroke.Points[^1].Pressure : 1.0f;
        float smoothPressure = prevPressure + (targetPressure - prevPressure) * smoothing;

        stroke.AddPoint(new StrokePoint(worldPt.X, worldPt.Y, smoothPressure));
        if (OhiBoardPerfMonitor.Enabled)
        {
            OhiBoardPerfMonitor.RecordInput((Stopwatch.GetTimestamp() - nowTicks) * InvTimestampFreqMs);
        }
        return true;
    }

    private void FlushFinalStrokePoint(StrokeItem stroke, Point finalRawScreen, Point lastAcceptedScreen)
    {
        if (stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse)
            return;
        double dx = finalRawScreen.X - lastAcceptedScreen.X;
        double dy = finalRawScreen.Y - lastAcceptedScreen.Y;
        if (dx * dx + dy * dy > 0.36) // > 0.6px: ensure stroke reaches the exact pen-up spot
        {
            Point w = ScreenToWorld(finalRawScreen);
            float p = stroke.Points.Count > 0 ? stroke.Points[^1].Pressure : 1.0f;
            stroke.AddPoint(new StrokePoint(w.X, w.Y, p));
        }
    }

    private void FinalizeStroke(StrokeItem stroke)
    {
        // Normal pen-up is strictly separated from CancelLiveStroke so 45..256pt chunked strokes
        // NEVER trigger _dirtyCommittedSync / full-board rebuild!
        LiveStrokeState? detachedLive = DetachLiveStrokeForCommit(stroke);

        // Apply gentle calligraphic exit taper ONLY on sufficiently long strokes (never shrinks tiny characters/dots!)
        int taperStartIdx = stroke.Points.Count;
        if (!stroke.IsHighlighter && stroke.ShapeKind == BoardTool.Pen && stroke.Points.Count >= 12)
        {
            double approxLen = EstimateStrokeLength(stroke);
            if (approxLen > 35.0)
            {
                if (stroke.Brush == BrushStyle.BrushPen)
                {
                    int tail = Math.Min(5, stroke.Points.Count / 4);
                    taperStartIdx = stroke.Points.Count - tail;
                    for (int i = 0; i < tail; i++)
                    {
                        int idx = stroke.Points.Count - 1 - i;
                        float factor = 0.32f + 0.68f * ((float)i / tail);
                        var p = stroke.Points[idx];
                        stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                    }
                    stroke.InvalidateTailSnapshotChunk(taperStartIdx);
                }
                else if (stroke.Brush == BrushStyle.Calligraphy)
                {
                    int tail = Math.Min(3, stroke.Points.Count / 5);
                    taperStartIdx = stroke.Points.Count - tail;
                    for (int i = 0; i < tail; i++)
                    {
                        int idx = stroke.Points.Count - 1 - i;
                        float factor = 0.68f + 0.32f * ((float)i / tail);
                        var p = stroke.Points[idx];
                        stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                    }
                    stroke.InvalidateTailSnapshotChunk(taperStartIdx);
                }
            }
        }

        long commitT0 = Stopwatch.GetTimestamp();
        stroke.EnsureBoundsReady();
        stroke.GetOrCreateSnapshotChunks();
        stroke.RenderOrder = ++_renderOrderCounter;
        AddPageStrokeO1(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));

        // Route-A Direct2D 1.1 Zero-Copy GPU Commit: O(1) hardware append with VSync-coalesced present!
        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            FlushPendingD2DEraseDirtyNow();
            _spatialIndex.Insert(stroke);
            bool canReuseD2DPrefix = detachedLive != null
                && !detachedLive.SingleVisualOnly
                && detachedLive.D2DStreamedContinuous
                && detachedLive.D2DStreamedEndIndex > 0
                && detachedLive.D2DStreamedEndIndex < stroke.Points.Count
                && detachedLive.D2DStreamedEndIndex <= taperStartIdx
                && Math.Abs(detachedLive.D2DStreamedOffsetX - _page.OffsetX) <= 0.5
                && Math.Abs(detachedLive.D2DStreamedOffsetY - _page.OffsetY) <= 0.5
                && Math.Abs(detachedLive.D2DStreamedZoom - _page.Zoom) < 1e-4;

            bool appended;
            if (canReuseD2DPrefix)
            {
                // Seamless O(1) tail commit for ALL chunked strokes (45..256pt AND 257..100,000pt):
                // prior chunks are already continuously baked at this exact viewport -> append ONLY the tail!
                appended = _d2dRenderer!.AppendStrokeRange(stroke, detachedLive!.D2DStreamedEndIndex, stroke.Points.Count - 1, _page.OffsetX, _page.OffsetY, _page.Zoom, deferPresent: true);
                if (appended) _d2dRenderer.NotifyStrokeCommittedDuringRebuild(stroke);
            }
            else if (detachedLive != null && detachedLive.D2DStreamedEndIndex > 0)
            {
                // Streamed chunks existed but viewport drifted or taper overlapped -> clean dirty-rect redraw of stroke bounds (no double-draw!)
                var r = stroke.Bounds;
                r.Inflate(stroke.BaseThickness * 1.6 + 8.0, stroke.BaseThickness * 1.6 + 8.0);
                appended = _d2dRenderer!.InvalidateDirtyWorldRect(r, _spatialIndex, _page.OffsetX, _page.OffsetY, _page.Zoom);
            }
            else
            {
                appended = _d2dRenderer!.AppendStroke(stroke, _page.OffsetX, _page.OffsetY, _page.Zoom, deferPresent: true);
            }

            if (appended)
            {
                ScheduleRender();
            }
            else
            {
                _d2dRenderer!.RebuildViewport(_spatialIndex, _page.Strokes, _page.OffsetX, _page.OffsetY, _page.Zoom, allowProgressive: true, keepCurrentVisualWhileRebuilding: true, stepBudgetMs: ComputeD2DRebuildStepBudgetMs());
                ScheduleD2DProgressivePump();
            }

            LastCommitMs = (Stopwatch.GetTimestamp() - commitT0) * InvTimestampFreqMs;
            if (OhiBoardPerfMonitor.Enabled) OhiBoardPerfMonitor.RecordCommit(LastCommitMs);
            if (OhiBoardDebugLogger.Enabled && OhiBoardDebugLogger.LogInkEvents)
            {
                OhiBoardDebugLogger.LogInk($"StrokeUp[D2D] brush={stroke.Brush} pts={stroke.Points.Count} commitMs={LastCommitMs:0.00} reusedPrefix={canReuseD2DPrefix} streamed={detachedLive?.D2DStreamedEndIndex ?? 0} totalStrokes={_page.Strokes.Count}");
            }
            DocumentChanged?.Invoke();
            return;
        }

        // WPF Retained Visual Backend: promote chunked live visual whenever continuous chunks exist & taper doesn't touch committed chunks
        bool canPromoteWpf = detachedLive != null
            && !detachedLive.SingleVisualOnly
            && detachedLive.CommittedChunkEndIndex > 0
            && detachedLive.D2DStreamedEndIndex == 0
            && detachedLive.CommittedChunkEndIndex <= taperStartIdx;

        Visual committedVisual;
        if (canPromoteWpf)
        {
            var promotedLiveState = detachedLive!;
            // Flush ONLY the remaining tail chunk after exit taper — zero rebuild of prior chunks!
            int total = stroke.Points.Count;
            while (total - promotedLiveState.CommittedChunkEndIndex > LiveChunkSize + 8)
            {
                int chunkStart = promotedLiveState.CommittedChunkEndIndex;
                int chunkEnd = chunkStart + LiveChunkSize;
                var chunkDv = new DrawingVisual();
                using (DrawingContext dc = chunkDv.RenderOpen())
                {
                    DrawFreehandRange(dc, stroke, chunkStart, chunkEnd, capStart: chunkStart == 0, capEnd: false);
                }
                int tailIdx = Math.Max(0, promotedLiveState.Container.Children.Count - 1);
                promotedLiveState.Container.Children.Insert(tailIdx, chunkDv);
                promotedLiveState.CommittedChunkEndIndex = chunkEnd;
            }
            using (DrawingContext dc = promotedLiveState.ActiveTailVisual.RenderOpen())
            {
                DrawFreehandRange(dc, stroke, promotedLiveState.CommittedChunkEndIndex, total - 1,
                    capStart: promotedLiveState.CommittedChunkEndIndex == 0, capEnd: true);
            }
            committedVisual = promotedLiveState.Container;
        }
        else
        {
            if (stroke.Points.Count <= 1500)
            {
                stroke.CachedGeometry = BuildStrokeGeometry(stroke);
            }
            committedVisual = CreateCommittedStrokeVisual(stroke);
        }

        // TRUE O(1) GPU bucket mount + O(1) spatial hash insert!
        MountStrokeIntoLastBucket(stroke, committedVisual);

        LastCommitMs = (Stopwatch.GetTimestamp() - commitT0) * InvTimestampFreqMs;
        if (OhiBoardPerfMonitor.Enabled) OhiBoardPerfMonitor.RecordCommit(LastCommitMs);
        if (OhiBoardDebugLogger.Enabled && OhiBoardDebugLogger.LogInkEvents)
        {
            OhiBoardDebugLogger.LogInk($"StrokeUp brush={stroke.Brush} pts={stroke.Points.Count} commitMs={LastCommitMs:0.00} promoted={canPromoteWpf} totalStrokes={_page.Strokes.Count} gpuBuckets={_activeCachedBuckets}/{_gpuBuckets.Count}");
        }

        DocumentChanged?.Invoke();
    }

    private static double EstimateStrokeLength(StrokeItem s)
    {
        double total = 0;
        for (int i = 1; i < s.Points.Count; i++)
        {
            double dx = s.Points[i].X - s.Points[i - 1].X;
            double dy = s.Points[i].Y - s.Points[i - 1].Y;
            total += Math.Sqrt(dx * dx + dy * dy);
            if (total > 40.0) return total;
        }
        return total;
    }

    /// <summary>
    /// Phase 3 Spatial-Hash + Swept-Capsule Partial Eraser:
    /// - O(1) candidate lookup via 256px world-space StrokeSpatialIndex (5,000+ strokes <= 1-3ms P95!)
    /// - Continuous swept capsule (prevWorld -> worldPt) prevents fast-swipe skip gaps even on 30Hz/60Hz displays
    /// - Segment-local densification only subdivides touched segments, preserving 100% original pressure &amp; brush texture
    /// </summary>
    private void EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session)
    {
        MarkCanvasActive();
        long t0 = Stopwatch.GetTimestamp();
        Point worldPt = ScreenToWorld(screenPt);
        Point prevWorld = session.LastWorldPoint ?? worldPt;
        session.LastWorldPoint = worldPt;

        double worldRadius = radiusPx / Math.Max(0.05, _page.Zoom);
        double sampleStep = Math.Max(2.0, worldRadius * 0.25);

        // Lazy rebuild safety if page strokes were mutated externally without going through SyncCommittedVisualsWithPage
        if (_spatialIndex.Count != _page.Strokes.Count && _page.Strokes.Count > 0)
        {
            _spatialIndex.Rebuild(_page.Strokes);
        }

        _spatialIndex.QuerySegment(prevWorld, worldPt, worldRadius, _eraserCandidates);
        if (_eraserCandidates.Count == 0)
        {
            LastEraserMs = (Stopwatch.GetTimestamp() - t0) * InvTimestampFreqMs;
            if (OhiBoardPerfMonitor.Enabled) OhiBoardPerfMonitor.RecordEraser(LastEraserMs);
            return;
        }

        bool useD2D = _d2dBackendActive && EnsureD2DSurfaceReady();
        Rect d2dDirtyWorld = Rect.Empty;

        for (int cIdx = 0; cIdx < _eraserCandidates.Count; cIdx++)
        {
            var s = _eraserCandidates[cIdx];
            if (!s.HitTestSegment(prevWorld, worldPt, worldRadius)) continue;

            var runs = CutStrokeWithSweptCapsule(s, prevWorld, worldPt, worldRadius, sampleStep, _eraserScratch, out bool anyErasedPoint);
            if (!anyErasedPoint) continue;

            if (!RemovePageStrokeO1(s)) continue;
            _spatialIndex.Remove(s);

            if (useD2D)
            {
                if (!s.Bounds.IsEmpty)
                {
                    Rect b = s.Bounds;
                    b.Inflate(s.BaseThickness * 1.4 + 6.0, s.BaseThickness * 1.4 + 6.0);
                    d2dDirtyWorld = d2dDirtyWorld.IsEmpty ? b : Rect.Union(d2dDirtyWorld, b);
                }

                if (!session.CreatedFragments.Remove(s)) session.OriginalRemoved.Add(s);

                foreach (var run in runs)
                {
                    var frag = new StrokeItem
                    {
                        Color = s.Color,
                        BaseThickness = s.BaseThickness,
                        IsHighlighter = s.IsHighlighter,
                        ShapeKind = s.IsHighlighter ? BoardTool.Highlighter : BoardTool.Pen,
                        Brush = s.Brush,
                        TextureSeed = s.TextureSeed,
                        RenderOrder = s.RenderOrder
                    };
                    frag.Points.AddRange(run);
                    frag.RecomputeBounds();
                    AddPageStrokeO1(frag);
                    session.CreatedFragments.Add(frag);
                    _spatialIndex.Insert(frag);
                }
                continue;
            }

            StrokeGpuBucket? hostBucket = null;
            if (_strokeVisualMap.TryGetValue(s, out var oldVisual))
            {
                if (_strokeBucketMap.TryGetValue(s, out hostBucket))
                {
                    // Suspend BitmapCache ONLY on this actively-erased 512x512 tile so WPF renders directly
                    // to the GPU backbuffer instead of rebuilding an offscreen RenderTarget every frame!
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
                }
                _strokeVisualMap.Remove(s);
            }

            if (!session.CreatedFragments.Remove(s))
            {
                session.OriginalRemoved.Add(s);
            }

            foreach (var run in runs)
            {
                var frag = new StrokeItem
                {
                    Color = s.Color,
                    BaseThickness = s.BaseThickness,
                    IsHighlighter = s.IsHighlighter,
                    ShapeKind = s.IsHighlighter ? BoardTool.Highlighter : BoardTool.Pen,
                    Brush = s.Brush,
                    TextureSeed = s.TextureSeed
                };
                frag.Points.AddRange(run);
                frag.RecomputeBounds();
                if (frag.Points.Count <= 1500) frag.CachedGeometry = BuildStrokeGeometry(frag);
                AddPageStrokeO1(frag);
                session.CreatedFragments.Add(frag);

                var fragDv = CreateCommittedStrokeVisual(frag);
                if (hostBucket != null)
                {
                    _strokeVisualMap[frag] = fragDv;
                    _strokeBucketMap[frag] = hostBucket;
                    hostBucket.Strokes.Add(frag);
                    _spatialIndex.Insert(frag);
                    hostBucket.Visual.Children.Add(fragDv);
                }
                else
                {
                    MountStrokeIntoLastBucket(frag, fragDv);
                }
            }

            if (hostBucket != null && hostBucket.Strokes.Count == 0)
            {
                RemoveEmptyBucket(hostBucket);
            }
        }

        if (useD2D && !d2dDirtyWorld.IsEmpty)
        {
            // Coalesce rapid 120-240Hz eraser dirty rects into ONE single GPU scissor redraw + ONE D3DImage.Lock per VSync frame!
            _pendingD2DEraseDirtyWorld = _pendingD2DEraseDirtyWorld.IsEmpty
                ? d2dDirtyWorld
                : Rect.Union(_pendingD2DEraseDirtyWorld, d2dDirtyWorld);
            ScheduleRender();
        }

        LastEraserMs = (Stopwatch.GetTimestamp() - t0) * InvTimestampFreqMs;
        if (OhiBoardPerfMonitor.Enabled) OhiBoardPerfMonitor.RecordEraser(LastEraserMs);
    }

    /// <summary>
    /// Phase 3.2 Segment-Local Partial Cutting:
    /// Only subdivides segments whose bounds overlap the swept eraser capsule (segA -> segB, effR).
    /// Untouched runs are preserved verbatim with exact original pressure &amp; coordinates!
    /// </summary>
    public static List<List<StrokePoint>> CutStrokeWithSweptCapsule(
        StrokeItem s,
        Point segA,
        Point segB,
        double worldRadius,
        double sampleStep,
        List<StrokePoint> scratch,
        out bool anyErasedPoint)
    {
        double effR = worldRadius + s.BaseThickness * 0.35;
        double effRSq = effR * effR;
        double minX = Math.Min(segA.X, segB.X) - effR;
        double maxX = Math.Max(segA.X, segB.X) + effR;
        double minY = Math.Min(segA.Y, segB.Y) - effR;
        double maxY = Math.Max(segA.Y, segB.Y) + effR;

        bool isShape = s.ShapeKind is BoardTool.Rectangle or BoardTool.Ellipse or BoardTool.Line or BoardTool.Arrow;
        List<StrokePoint> source;
        if (isShape)
        {
            source = DensifyStrokeToPolyline(s, sampleStep);
        }
        else
        {
            // Freehand fast path: build locally-densified polyline ONLY where segments overlap capsule AABB!
            scratch.Clear();
            var pts = s.Points;
            if (pts.Count > 0)
            {
                scratch.Add(pts[0]);
                for (int i = 0; i < pts.Count - 1; i++)
                {
                    var p0 = pts[i];
                    var p1 = pts[i + 1];
                    bool overlap = !(Math.Max(p0.X, p1.X) < minX || Math.Min(p0.X, p1.X) > maxX ||
                                     Math.Max(p0.Y, p1.Y) < minY || Math.Min(p0.Y, p1.Y) > maxY);
                    if (overlap)
                    {
                        double dx = p1.X - p0.X;
                        double dy = p1.Y - p0.Y;
                        double dist = Math.Sqrt(dx * dx + dy * dy);
                        if (dist > sampleStep)
                        {
                            int steps = Math.Min(200, (int)Math.Ceiling(dist / sampleStep));
                            for (int j = 1; j <= steps; j++)
                            {
                                double t = (double)j / steps;
                                scratch.Add(new StrokePoint(
                                    p0.X + dx * t,
                                    p0.Y + dy * t,
                                    (float)(p0.Pressure + (p1.Pressure - p0.Pressure) * t)));
                            }
                            continue;
                        }
                    }
                    scratch.Add(p1);
                }
            }
            source = scratch;
        }

        var runs = new List<List<StrokePoint>>();
        List<StrokePoint>? currentRun = null;
        anyErasedPoint = false;

        for (int k = 0; k < source.Count; k++)
        {
            var p = source[k];
            bool inside;
            if (p.X < minX || p.X > maxX || p.Y < minY || p.Y > maxY)
            {
                inside = false;
            }
            else
            {
                inside = StrokeItem.PointToSegmentDistSq(new Point(p.X, p.Y), segA, segB) <= effRSq;
            }

            if (inside)
            {
                anyErasedPoint = true;
                if (currentRun != null)
                {
                    if (currentRun.Count >= 2) runs.Add(currentRun);
                    currentRun = null;
                }
            }
            else
            {
                currentRun ??= new List<StrokePoint>();
                currentRun.Add(p);
            }
        }
        if (currentRun != null && currentRun.Count >= 2)
        {
            runs.Add(currentRun);
        }

        return runs;
    }

    private static List<StrokePoint> DensifyStrokeToPolyline(StrokeItem s, double maxStep)
    {
        var raw = new List<StrokePoint>();

        if (s.ShapeKind == BoardTool.Rectangle && s.Points.Count >= 2)
        {
            Rect r = new Rect(new Point(s.Points[0].X, s.Points[0].Y), new Point(s.Points[^1].X, s.Points[^1].Y));
            raw.Add(new StrokePoint(r.Left, r.Top));
            raw.Add(new StrokePoint(r.Right, r.Top));
            raw.Add(new StrokePoint(r.Right, r.Bottom));
            raw.Add(new StrokePoint(r.Left, r.Bottom));
            raw.Add(new StrokePoint(r.Left, r.Top));
        }
        else if (s.ShapeKind == BoardTool.Ellipse && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            double rx = Math.Abs(b.X - a.X) * 0.5;
            double ry = Math.Abs(b.Y - a.Y) * 0.5;
            int segs = Math.Clamp((int)(Math.PI * (rx + ry) / Math.Max(2.0, maxStep)), 24, 180);
            for (int i = 0; i <= segs; i++)
            {
                double ang = 2.0 * Math.PI * i / segs;
                raw.Add(new StrokePoint(cx + rx * Math.Cos(ang), cy + ry * Math.Sin(ang)));
            }
        }
        else if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow && s.Points.Count >= 2)
        {
            raw.Add(s.Points[0]);
            raw.Add(s.Points[^1]);
        }
        else
        {
            raw.AddRange(s.Points);
        }

        if (raw.Count <= 1) return raw;

        var dense = new List<StrokePoint>(raw.Count * 2);
        dense.Add(raw[0]);
        for (int i = 0; i < raw.Count - 1; i++)
        {
            var p0 = raw[i];
            var p1 = raw[i + 1];
            double dx = p1.X - p0.X;
            double dy = p1.Y - p0.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            if (dist > maxStep)
            {
                int steps = Math.Min(200, (int)Math.Ceiling(dist / maxStep));
                for (int j = 1; j <= steps; j++)
                {
                    double t = (double)j / steps;
                    dense.Add(new StrokePoint(
                        p0.X + dx * t,
                        p0.Y + dy * t,
                        (float)(p0.Pressure + (p1.Pressure - p0.Pressure) * t)));
                }
            }
            else
            {
                dense.Add(p1);
            }
        }
        return dense;
    }

    private void FinishImageDragIfNeeded()
    {
        if (_selectedImage != null)
        {
            if (_imageDragMode == ImageDragMode.RotateTop)
            {
                if (!_imgRotateDragged)
                {
                    // Quick tap on rotation handle smoothly rotates +90°; drag rotates freely 0°..360°!
                    RotateSelectedImage(90);
                }
                else
                {
                    _dirtyOverlay = true;
                    ScheduleRender();
                    DocumentChanged?.Invoke();
                }
            }
            else if (_imageDragMode is ImageDragMode.Move or ImageDragMode.ResizeSE)
            {
                // Phase 1 fix: notify document revision on move/resize so auto-save never misses image edits!
                DocumentChanged?.Invoke();
            }
        }
        _imageDragMode = ImageDragMode.None;
        _imgRotateDragged = false;
    }

    private void BeginSelectOrPanAt(Point screenPt)
    {
        Point worldPt = ScreenToWorld(screenPt);
        _imageDragMode = ImageDragMode.None;
        _imgRotateDragged = false;

        if (_selectedImage != null)
        {
            Rect outerRect = GetImageOuterScreenRect(_selectedImage);
            Point seHandle = outerRect.BottomRight;
            Point delHandle = new Point(outerRect.Right, outerRect.Top);
            Point rotHandle = new Point(outerRect.Left + outerRect.Width * 0.5, outerRect.Top - 28);
            Rect layerPill = GetImageLayerPillRect(outerRect);

            if (layerPill.Contains(screenPt))
            {
                ToggleSelectedImageLayer();
                return;
            }
            if ((screenPt - delHandle).Length <= 24)
            {
                DeleteSelectedImage();
                return;
            }
            if ((screenPt - rotHandle).Length <= 26)
            {
                _imageDragMode = ImageDragMode.RotateTop;
                _imgOrigRot = _selectedImage.RotationDegrees;
                double cx = _selectedImage.X + _selectedImage.Width * 0.5;
                double cy = _selectedImage.Y + _selectedImage.Height * 0.5;
                _imgRotateStartAngleDeg = Math.Atan2(worldPt.Y - cy, worldPt.X - cx) * 180.0 / Math.PI;
                _imgRotateDragged = false;
                return;
            }
            if ((screenPt - seHandle).Length <= 28)
            {
                _imageDragMode = ImageDragMode.ResizeSE;
                _imageDragStartWorld = worldPt;
                _imgOrigX = _selectedImage.X;
                _imgOrigY = _selectedImage.Y;
                _imgOrigW = _selectedImage.Width;
                _imgOrigH = _selectedImage.Height;
                double cx = _imgOrigX + _imgOrigW * 0.5;
                double cy = _imgOrigY + _imgOrigH * 0.5;
                _imgResizeStartDist = Math.Max(10.0, Math.Sqrt((worldPt.X - cx) * (worldPt.X - cx) + (worldPt.Y - cy) * (worldPt.Y - cy)));
                return;
            }
        }

        // Hit-test above-ink images first, then below-ink images (matching visual stacking!)
        BoardImageItem? hit = null;
        int hitIdx = -1;
        for (int pass = 0; pass < 2 && hit == null; pass++)
        {
            bool wantAbove = pass == 0;
            for (int i = _page.Images.Count - 1; i >= 0; i--)
            {
                var img = _page.Images[i];
                if (img.IsAboveStrokes != wantAbove) continue;
                if (img.HitTest(worldPt))
                {
                    hit = img;
                    hitIdx = i;
                    break;
                }
            }
        }

        if (hit != null && hitIdx >= 0)
        {
            _selectedImage = hit;
            _page.Images.RemoveAt(hitIdx);
            _page.Images.Add(hit);
            _imageDragMode = ImageDragMode.Move;
            _imageDragStartWorld = worldPt;
            _imgOrigX = hit.X;
            _imgOrigY = hit.Y;
            _dirtyImages = true;
            _dirtyOverlay = true;
            ScheduleRender();
            return;
        }

        if (_selectedImage != null)
        {
            _selectedImage = null;
            RedrawOverlay();
        }
    }

    private void MoveSelectOrPan(Point screenPt, Point prevScreenPt)
    {
        if (_selectedImage != null && _imageDragMode == ImageDragMode.Move)
        {
            Point worldNow = ScreenToWorld(screenPt);
            _selectedImage.X = _imgOrigX + (worldNow.X - _imageDragStartWorld.X);
            _selectedImage.Y = _imgOrigY + (worldNow.Y - _imageDragStartWorld.Y);
            _dirtyImages = true;
            _dirtyOverlay = true;
            ScheduleRender();
            return;
        }
        if (_selectedImage != null && _imageDragMode == ImageDragMode.RotateTop)
        {
            Point worldNow = ScreenToWorld(screenPt);
            double cx = _selectedImage.X + _selectedImage.Width * 0.5;
            double cy = _selectedImage.Y + _selectedImage.Height * 0.5;
            double curAngle = Math.Atan2(worldNow.Y - cy, worldNow.X - cx) * 180.0 / Math.PI;
            double delta = curAngle - _imgRotateStartAngleDeg;
            while (delta > 180.0) delta -= 360.0;
            while (delta < -180.0) delta += 360.0;

            if (Math.Abs(delta) >= 2.5) _imgRotateDragged = true;
            if (_imgRotateDragged)
            {
                double rawRot = ((_imgOrigRot + delta) % 360.0 + 360.0) % 360.0;
                // Gentle ±2.8° magnetic snap to 0° / 90° / 180° / 270°
                double nearestCard = Math.Round(rawRot / 90.0) * 90.0 % 360.0;
                double diffCard = Math.Abs(((rawRot - nearestCard + 540.0) % 360.0) - 180.0);
                _selectedImage.RotationDegrees = diffCard <= 2.8 ? nearestCard : Math.Round(rawRot, 1);
                _dirtyImages = true;
                _dirtyOverlay = true;
                ScheduleRender();
            }
            return;
        }
        if (_selectedImage != null && _imageDragMode == ImageDragMode.ResizeSE)
        {
            Point worldNow = ScreenToWorld(screenPt);
            double cx = _imgOrigX + _imgOrigW * 0.5;
            double cy = _imgOrigY + _imgOrigH * 0.5;
            double curDist = Math.Sqrt((worldNow.X - cx) * (worldNow.X - cx) + (worldNow.Y - cy) * (worldNow.Y - cy));
            double scale = Math.Max(80.0 / Math.Max(1.0, _imgOrigW * _page.Zoom), curDist / Math.Max(10.0, _imgResizeStartDist));
            double newW = _imgOrigW * scale;
            double newH = _imgOrigH * scale;
            _selectedImage.Width = newW;
            _selectedImage.Height = newH;
            _selectedImage.X = cx - newW * 0.5;
            _selectedImage.Y = cy - newH * 0.5;
            _dirtyImages = true;
            _dirtyOverlay = true;
            ScheduleRender();
            return;
        }

        _page.OffsetX += screenPt.X - prevScreenPt.X;
        _page.OffsetY += screenPt.Y - prevScreenPt.Y;
        OnViewportTransformChanged();
    }

    private Rect GetImageScreenRect(BoardImageItem img)
    {
        Point tl = WorldToScreen(new Point(img.X, img.Y));
        return new Rect(tl.X, tl.Y, img.Width * _page.Zoom, img.Height * _page.Zoom);
    }

    private Rect GetImageOuterScreenRect(BoardImageItem img)
    {
        Rect unrot = GetImageScreenRect(img);
        if (Math.Abs(img.RotationDegrees % 360.0) < 0.05) return unrot;

        double cx = unrot.Left + unrot.Width * 0.5;
        double cy = unrot.Top + unrot.Height * 0.5;
        double rad = img.RotationDegrees * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        double hw = unrot.Width * 0.5, hh = unrot.Height * 0.5;

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        double[] sx = [-hw, hw, hw, -hw];
        double[] sy = [-hh, -hh, hh, hh];
        for (int i = 0; i < 4; i++)
        {
            double x = cx + sx[i] * cos - sy[i] * sin;
            double y = cy + sx[i] * sin + sy[i] * cos;
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
        }
        return new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
    }

    private static Rect GetImageLayerPillRect(Rect outerRect)
        => new(outerRect.Left, outerRect.Top - 32, 92, 24);

    private static Point MidPoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    #endregion

}
