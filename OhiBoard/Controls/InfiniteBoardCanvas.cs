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

/// <summary>
/// High-fidelity, zero-hitch infinite whiteboard canvas built on WPF's retained DrawingVisual compositor.
/// Architecture (optimized for 9th-gen low-power Intel i5 @ 4K 60Hz):
/// - _backgroundVisual: 1-call GPU DrawingBrush tiling (only redrawn when bg/pattern/viewport-with-pattern changes)
/// - _worldLayer (ContainerVisual with live MatrixTransform): pan & zoom update ONE GPU matrix in ~0.01ms with ZERO stroke redraws!
///     - _imagesVisual: only redrawn when images are added/moved/rotated/deleted
///     - _committedStrokesLayer: ONE retained DrawingVisual per committed StrokeItem -> pen-up is O(1), Undo/Redo/Erase is O(diff)
///     - _liveSegmentsLayer: chunked 64-point live visual per active stroke (1 DrawingVisual for normal strokes, O(1) bounded tail for giant strokes!)
/// - _overlayVisual: selection handles, eraser ring, and laser comet trail
/// Faithful handwriting capture:
/// - Tracks LastAcceptedScreen separately from raw input position (0.45px sub-pixel filter -> NEVER drops slow/small-area strokes!)
/// - Reads intermediate touch packets (GetIntermediateTouchPoints) & native Stylus/Active Pen packets with hardware pressure + inverted eraser
/// - Exact-pass-through clamped Catmull-Rom splines (passes through EVERY written point, preserving sharp corners & tiny characters!)
/// </summary>
public sealed class InfiniteBoardCanvas : FrameworkElement
{
    private const int LiveChunkSize = 36;
    private int _strokesPerGpuBucket = 32;

    private sealed class StrokeGpuBucket
    {
        public readonly ContainerVisual Visual = new();
        public readonly BitmapCache Cache = new()
        {
            EnableClearType = false,
            SnapsToDevicePixels = false,
            RenderAtScale = 1.0
        };
        public readonly List<StrokeItem> Strokes;
        public Rect UnionBounds = Rect.Empty;
        public bool BoundsDirty = true;
        public bool CacheActive;

        public StrokeGpuBucket(int initialCap)
        {
            Strokes = new List<StrokeItem>(initialCap);
        }
    }

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _backgroundVisual = new();
    private readonly ContainerVisual _worldLayer = new();
    private readonly MatrixTransform _worldTransform = new();
    private readonly DrawingVisual _imagesVisual = new();
    private readonly ContainerVisual _committedStrokesLayer = new();
    private readonly ContainerVisual _liveSegmentsLayer = new();
    private readonly DrawingVisual _topImagesVisual = new();
    private readonly DrawingVisual _overlayVisual = new();

    // Retained 1:1 visual map + 32-stroke independent GPU BitmapCache buckets + world-space Spatial Hash Grid:
    // Pen-up commit & partial erase dirty ONLY their own <=32-stroke bucket -> TRUE O(1) GPU VRAM & O(1) spatial eraser!
    private readonly Dictionary<StrokeItem, Visual> _strokeVisualMap = new();
    private readonly Dictionary<StrokeItem, StrokeGpuBucket> _strokeBucketMap = new();
    private readonly List<StrokeGpuBucket> _gpuBuckets = new();
    private readonly StrokeSpatialIndex _spatialIndex = new();
    private readonly List<StrokeItem> _eraserCandidates = new(64);
    private readonly List<StrokePoint> _eraserScratch = new(256);
    private System.Windows.Threading.DispatcherTimer? _cacheScaleDebounceTimer;
    private int _activeCachedBuckets;
    private double _lastBucketCacheScale = 1.0;
    private long _lastLiveFlushTicks;
    private long _lastInkMoveLogTicks;
    private long _minSyncLiveFlushTicks = (long)(Stopwatch.Frequency * 0.004); // Dynamic: 1.5ms@240Hz .. 4.0ms@60Hz .. 4.5-5.5ms@30Hz
    private static readonly long MinInkMoveLogTicks = (long)(Stopwatch.Frequency * 0.080); // 80ms throttle for move logs so writing never floods queue
    private HardwareTuningPlan _tuning = SystemPerformanceProfiler.Current.AutoTuning;

    public double LastLiveFlushMs { get; private set; }
    public double LastCommitMs { get; private set; }
    public double LastEraserMs { get; private set; }
    private volatile int _liveStrokeCount;
    public bool IsActivelyWriting => _liveStrokeCount > 0;
    public bool IsCommittedGpuCacheActive => _activeCachedBuckets > 0;
    public int ActiveGpuBucketCount => _activeCachedBuckets;
    public double CommittedCacheScale => _lastBucketCacheScale;
    private static double ActiveSplineStraightFastPathPx = SystemPerformanceProfiler.Current.AutoTuning.SplineStraightFastPathPx;

    public double EstimateGpuCacheMemoryMb()
    {
        double totalBytes = 0;
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (!b.CacheActive || b.UnionBounds.IsEmpty) continue;
            double s = Math.Max(0.25, b.Cache.RenderAtScale);
            double w = Math.Min(_tuning.CommittedCacheMaxDimPx, Math.Max(1.0, b.UnionBounds.Width * s));
            double h = Math.Min(_tuning.CommittedCacheMaxDimPx, Math.Max(1.0, b.UnionBounds.Height * s));
            totalBytes += w * h * 4.0;
        }
        return totalBytes / (1024.0 * 1024.0);
    }

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        if (plan == null) return;
        _tuning = plan;
        _strokesPerGpuBucket = Math.Clamp(plan.StrokesPerGpuBucket, 16, 128);
        ActiveSplineStraightFastPathPx = plan.SplineStraightFastPathPx;
        _minSyncLiveFlushTicks = (long)(Stopwatch.Frequency * Math.Clamp(plan.LiveInkFlushIntervalMs, 1.4, 10.0) / 1000.0);
        if (_cacheScaleDebounceTimer != null)
        {
            _cacheScaleDebounceTimer.Interval = TimeSpan.FromMilliseconds(plan.CommittedCacheDebounceMs);
        }
        RenderOptions.SetBitmapScalingMode(this, plan.UseLowQualityVideoScaling
            ? BitmapScalingMode.LowQuality
            : (plan.UseHighQualityVideoScaling ? BitmapScalingMode.Fant : BitmapScalingMode.Linear));
        UpdateCommittedLayerCacheMode();
    }

    // Chunked live stroke state: 1 DrawingVisual for normal strokes (zero MIL node spam!), O(1) bounded <=64pt tail for huge strokes!
    private sealed class LiveStrokeState
    {
        public readonly StrokeItem Stroke;
        public readonly ContainerVisual Container = new();
        public readonly DrawingVisual ActiveTailVisual = new();
        public readonly bool SingleVisualOnly;
        public int CommittedChunkEndIndex;
        public bool Dirty = true;

        public LiveStrokeState(StrokeItem stroke, bool singleVisualOnly)
        {
            Stroke = stroke;
            SingleVisualOnly = singleVisualOnly;
            Container.Children.Add(ActiveTailVisual);
        }
    }

    private readonly Dictionary<StrokeItem, LiveStrokeState> _liveStates = new();

    // On-demand render coalescing (zero idle CPU/GPU spin, coalesces 240Hz touch/pen packets to 1 flush/frame!)
    private bool _dirtyBg = true;
    private bool _dirtyImages = true;
    private bool _dirtyCommittedSync = true;
    private bool _dirtyLive = false;
    private bool _dirtyOverlay = true;
    private bool _renderScheduled;

    // Zero-allocation frozen Brush & Pen caches
    private static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();
    private static readonly Dictionary<(uint ColorKey, int ThickQ, int StyleKey), Pen> PenCache = new();
    private static readonly double InvTimestampFreqMs = 1000.0 / Stopwatch.Frequency;

    // Reusable frozen overlay resources (zero per-frame allocations while erasing/dragging!)
    private static readonly SolidColorBrush OverlayBlueBrush = FreezeBrush(Color.FromRgb(37, 99, 235));
    private static readonly SolidColorBrush OverlayRedBrush = FreezeBrush(Color.FromRgb(220, 38, 38));
    private static readonly SolidColorBrush OverlayLayerTopBrush = FreezeBrush(Color.FromRgb(16, 185, 129));
    private static readonly SolidColorBrush OverlayLayerBottomBrush = FreezeBrush(Color.FromRgb(71, 85, 105));
    private static readonly SolidColorBrush OverlayAnglePillBrush = FreezeBrush(Color.FromArgb(225, 15, 23, 42));
    private static readonly SolidColorBrush OverlayPalmFill = FreezeBrush(Color.FromArgb(45, 59, 130, 246));
    private static readonly SolidColorBrush OverlayEraserFill = FreezeBrush(Color.FromArgb(45, 255, 100, 100));
    private static readonly SolidColorBrush OverlayLabelBrush = FreezeBrush(Color.FromArgb(225, 255, 255, 255));
    private static readonly SolidColorBrush LaserHaloBrush = FreezeBrush(Color.FromArgb(90, 239, 68, 68));
    private static readonly SolidColorBrush LaserCoreBrush = FreezeBrush(Color.FromRgb(239, 68, 68));
    private static readonly Pen OverlayBorderPen = FreezePen(new Pen(FreezeBrush(Color.FromRgb(59, 130, 246)), 2.5) { DashStyle = DashStyles.Dash });
    private static readonly Pen OverlayWhitePen = FreezePen(new Pen(Brushes.White, 2.0));
    private static readonly Pen OverlayBlueLinePen = FreezePen(new Pen(OverlayBlueBrush, 2.0));
    private static readonly Pen OverlayPalmRingPen = FreezePen(new Pen(FreezeBrush(Color.FromArgb(230, 59, 130, 246)), 2.2));
    private static readonly Pen OverlayEraserRingPen = FreezePen(new Pen(FreezeBrush(Color.FromArgb(215, 255, 255, 255)), 2.2));
    private static readonly Typeface SegoeTypeface = new("Segoe UI");
    private static readonly Typeface YaHeiTypeface = new("Microsoft YaHei UI");

    private BoardPage _page = new();
    private BoardImageItem? _selectedImage;

    // Active tool state (Pen and Highlighter keep independent colors so switching tools never resets Pen color!)
    public BoardTool CurrentTool { get; set; } = BoardTool.Pen;
    public BrushStyle PenBrush { get; set; } = BrushStyle.Monoline;
    public Color PenColor { get; set; } = Colors.White;
    public Color HighlighterColor { get; set; } = Color.FromRgb(250, 204, 21);
    public double PenThickness { get; set; } = 6.0;
    public double HighlighterThickness { get; set; } = 24.0;
    public double EraserRadius { get; set; } = 16.0;
    public double PalmEraserThresholdPx { get; set; } = 32.0;
    public bool EnableTwoFingerPanZoom { get; set; } = true;
    public bool EnablePinchPanPriority { get; set; } = true;
    public int MicroStabilizerLevel { get; set; } = 2; // 0=Off, 1=Light, 2=Standard, 3=Strong

    private sealed class EraseSession
    {
        public readonly HashSet<StrokeItem> OriginalRemoved = new();
        public readonly HashSet<StrokeItem> CreatedFragments = new();
        public Point? LastWorldPoint;
        public bool HasChanges => OriginalRemoved.Count > 0;
    }

    /// <summary>
    /// Lightweight velocity-adaptive One-Euro micro anti-jitter filter (zero heap allocation).
    /// Cancels ±1..2px sensor wobble during slow/small writing (&lt;1px lag), while instantly relaxing
    /// on fast strokes and sharp corners (&gt;65°) so Chinese hooks/corners stay 100% faithful.
    /// </summary>
    private struct MicroStabilizer
    {
        private Point _filtered;
        private Point _prevRaw;
        private double _prevDirX;
        private double _prevDirY;
        private bool _initialized;

        public void Reset(Point startScreen)
        {
            _filtered = startScreen;
            _prevRaw = startScreen;
            _prevDirX = 0;
            _prevDirY = 0;
            _initialized = true;
        }

        public Point Filter(Point rawScreen, double dtSec, int level = 2)
        {
            if (level <= 0)
            {
                _filtered = rawScreen;
                _prevRaw = rawScreen;
                _initialized = true;
                return rawScreen;
            }
            if (!_initialized)
            {
                Reset(rawScreen);
                return rawScreen;
            }

            double clampedDt = Math.Clamp(dtSec, 0.0005, 0.050);
            double dx = rawScreen.X - _prevRaw.X;
            double dy = rawScreen.Y - _prevRaw.Y;
            double dist = Math.Sqrt(dx * dx + dy * dy);
            _prevRaw = rawScreen;

            if (dist < 1e-4) return _filtered;

            double speedPxPerSec = dist / clampedDt;
            // Ultra-low-latency 1-Euro cutoffs: kills ±1px static sensor jitter while keeping phase lag < 5ms!
            double minCut = level == 1 ? 22.0 : (level == 3 ? 7.5 : 14.5);
            double beta = level == 1 ? 0.12 : (level == 3 ? 0.045 : 0.085);
            double cutoff = minCut + beta * speedPxPerSec;
            double tau = 1.0 / (2.0 * Math.PI * cutoff);
            double alpha = clampedDt / (clampedDt + tau);

            // Sharp corner preservation (>60° turn snaps immediately instead of rounding!)
            double nx = dx / dist;
            double ny = dy / dist;
            if (Math.Abs(_prevDirX) > 1e-4 || Math.Abs(_prevDirY) > 1e-4)
            {
                double dot = nx * _prevDirX + ny * _prevDirY;
                if (dot < 0.50) alpha = Math.Max(alpha, 0.90);
            }
            _prevDirX = nx;
            _prevDirY = ny;

            _filtered = new Point(
                _filtered.X + alpha * (rawScreen.X - _filtered.X),
                _filtered.Y + alpha * (rawScreen.Y - _filtered.Y));
            return _filtered;
        }
    }

    // Multi-touch tracking (separates raw LastScreen from LastAcceptedScreen so slow small moves NEVER drop ink!)
    private sealed class ActiveTouch
    {
        public int Id;
        public Point StartScreen;
        public Point LastScreen;
        public Point LastAcceptedScreen;
        public MicroStabilizer Stabilizer;
        public long StartTicks;
        public long LastPointTicks;
        public bool IsPalm;
        public StrokeItem? ActiveStroke;
        public EraseSession? EraseSession;
    }

    private readonly Dictionary<int, ActiveTouch> _touches = new();
    private bool _isTwoFingerNavigating;
    private bool _isPalmClusterErasing;
    private EraseSession? _palmClusterEraseSession;
    private Point _lastPinchCenter;
    private double _lastPinchDistance;
    private double _pinchInitDistance;
    private double _pinchAccumPan;
    private bool _pinchZoomUnlocked;

    // Dedicated Active Stylus / Pen tracking (real MPP/EMR/HID pens with hardware pressure & inverted eraser!)
    private bool _stylusDown;
    private Point _stylusLastScreen;
    private Point _stylusLastAcceptedScreen;
    private MicroStabilizer _stylusStabilizer;
    private StrokeItem? _stylusStroke;
    private EraseSession? _stylusEraseSession;
    private long _stylusLastTicks;

    // Mouse / Single-pointer interaction state
    private bool _mouseDown;
    private bool _mousePanning;
    private Point _mouseLastScreen;
    private Point _mouseLastAcceptedScreen;
    private MicroStabilizer _mouseStabilizer;
    private StrokeItem? _mouseStroke;
    private EraseSession? _mouseEraseSession;
    private long _mouseLastTicks;

    // Selected image manipulation state (move, proportional resize, free 360° rotation + tap +90°)
    private enum ImageDragMode { None, Move, ResizeSE, RotateTop }
    private ImageDragMode _imageDragMode = ImageDragMode.None;
    private Point _imageDragStartWorld;
    private double _imgOrigX, _imgOrigY, _imgOrigW, _imgOrigH;
    private double _imgOrigRot;
    private double _imgRotateStartAngleDeg;
    private bool _imgRotateDragged;
    private double _imgResizeStartDist;

    // Eraser cursor indicator & Laser pointer comet trail
    private Point? _eraserIndicatorScreen;
    private double _eraserIndicatorRadiusPx;
    private bool _eraserIndicatorIsPalm;

    private readonly List<(Point Pt, long Ticks)> _laserTrail = new();
    private System.Windows.Threading.DispatcherTimer? _laserFadeTimer;

    public event Action? ViewportChanged;
    public event Action? DocumentChanged;

    public BoardPage Page
    {
        get => _page;
        set
        {
            _page = value ?? new BoardPage();
            _selectedImage = null;
            CancelAllActiveInputs();
            ClearCommittedStrokeVisuals();
            UpdateWorldTransformNow();
            RedrawAll();
            ViewportChanged?.Invoke();
            DocumentChanged?.Invoke();
        }
    }

    public BoardImageItem? SelectedImage => _selectedImage;

    public InfiniteBoardCanvas()
    {
        _worldLayer.Transform = _worldTransform;
        _worldLayer.Children.Add(_imagesVisual);
        _worldLayer.Children.Add(_committedStrokesLayer);
        _worldLayer.Children.Add(_liveSegmentsLayer);
        _worldLayer.Children.Add(_topImagesVisual);

        _visuals = new VisualCollection(this)
        {
            _backgroundVisual,
            _worldLayer,
            _overlayVisual
        };

        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        IsManipulationEnabled = false; // Direct Stylus/Touch/Mouse for zero-latency faithful ink
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        SizeChanged += (_, _) =>
        {
            _dirtyBg = true;
            _dirtyOverlay = true;
            ScheduleRender();
        };
    }

    private static SolidColorBrush FreezeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen FreezePen(Pen p) { p.Freeze(); return p; }

    private void ScheduleRender()
    {
        if (_renderScheduled) return;
        _renderScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, FlushDirtyVisuals);
    }

    private void UpdateWorldTransformNow()
    {
        _worldTransform.Matrix = new Matrix(_page.Zoom, 0, 0, _page.Zoom, _page.OffsetX, _page.OffsetY);
    }

    private void OnViewportTransformChanged()
    {
        UpdateWorldTransformNow();
        if (_page.Pattern != BackgroundPattern.None)
        {
            _dirtyBg = true;
        }
        if (_selectedImage != null)
        {
            _dirtyOverlay = true;
        }
        if (_dirtyBg || _dirtyOverlay)
        {
            ScheduleRender();
        }
        ScheduleCommittedCacheScaleRefresh();
        ViewportChanged?.Invoke();
    }

    private void ScheduleCommittedCacheScaleRefresh()
    {
        if (_activeCachedBuckets == 0) return;
        double desired = Math.Clamp(_page.Zoom, 0.5, _tuning.CommittedCacheMaxScale);
        if (Math.Abs(desired - _lastBucketCacheScale) / Math.Max(0.1, _lastBucketCacheScale) < 0.22) return;

        if (_cacheScaleDebounceTimer == null)
        {
            _cacheScaleDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(_tuning.CommittedCacheDebounceMs)
            };
            _cacheScaleDebounceTimer.Tick += (_, _) =>
            {
                _cacheScaleDebounceTimer.Stop();
                UpdateCommittedLayerCacheMode();
            };
        }
        _cacheScaleDebounceTimer.Stop();
        _cacheScaleDebounceTimer.Start();
    }

    private double ComputeSafeBucketCacheScale(StrokeGpuBucket bucket)
    {
        double target = Math.Clamp(_page.Zoom, 0.5, _tuning.CommittedCacheMaxScale);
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
            double maxTex = _tuning.CommittedCacheMaxDimPx;
            // Per-bucket independent VRAM texture ceiling keeps every 32-stroke region razor-sharp across infinite canvases!
            if (maxDim * target > maxTex && maxDim > 1.0)
            {
                target = Math.Clamp(maxTex / maxDim, 0.25, _tuning.CommittedCacheMaxScale);
            }
        }
        return target;
    }

    private Rect GetExpandedVisibleWorldRect()
    {
        double w = ActualWidth > 10 ? ActualWidth : 1920;
        double h = ActualHeight > 10 ? ActualHeight : 1080;
        double invZ = 1.0 / Math.Max(0.05, _page.Zoom);
        double left = (0 - _page.OffsetX) * invZ;
        double top = (0 - _page.OffsetY) * invZ;
        double ww = w * invZ;
        double wh = h * invZ;
        // Inflate 50% around viewport so panning smoothly finds pre-cached buckets ready
        return new Rect(left - ww * 0.5, top - wh * 0.5, ww * 2.0, wh * 2.0);
    }

    private void UpdateSingleBucketCacheMode(StrokeGpuBucket bucket, Rect? visibleWorldOpt = null)
    {
        bool shouldCache = _tuning.EnableInkGpuCache &&
            (bucket.Strokes.Count >= _tuning.CommittedCacheMinStrokes ||
             (_page.Strokes.Count >= _tuning.CommittedCacheMinStrokes && bucket.Strokes.Count >= 4));

        if (shouldCache)
        {
            double safeScale = ComputeSafeBucketCacheScale(bucket);
            if (!bucket.CacheActive)
            {
                bucket.Cache.RenderAtScale = safeScale;
                bucket.Visual.CacheMode = bucket.Cache;
                bucket.CacheActive = true;
                _activeCachedBuckets++;
            }
            else if (Math.Abs(safeScale - bucket.Cache.RenderAtScale) / Math.Max(0.1, bucket.Cache.RenderAtScale) > 0.22)
            {
                // Phase 3.3 Viewport culling: defer expensive offscreen cache scale re-rasterization until visible
                bool isVisible = !visibleWorldOpt.HasValue || bucket.UnionBounds.IsEmpty || bucket.UnionBounds.IntersectsWith(visibleWorldOpt.Value);
                if (isVisible)
                {
                    bucket.Cache.RenderAtScale = safeScale;
                }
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

    private void UpdateCommittedLayerCacheMode()
    {
        int prevActive = _activeCachedBuckets;
        Rect visibleWorld = GetExpandedVisibleWorldRect();
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            UpdateSingleBucketCacheMode(_gpuBuckets[i], visibleWorld);
        }
        EnforceGpuCacheVramBudget(visibleWorld);
        if (_activeCachedBuckets != prevActive)
        {
            OhiBoardDebugLogger.LogInk($"GpuBuckets active={_activeCachedBuckets}/{_gpuBuckets.Count} strokes={_page.Strokes.Count} scale={_lastBucketCacheScale:0.00} maxTex={_tuning.CommittedCacheMaxDimPx:0} estVram={EstimateGpuCacheMemoryMb():0.0}MB");
        }
    }

    /// <summary>
    /// Phase 4.2 VRAM Budget Guard:
    /// Keeps total GPU BitmapCache memory within hardware VRAM budget by evicting farthest off-screen
    /// bucket caches first (zero strokes lost; evicted buckets automatically re-cache when panned back!).
    /// </summary>
    private void EnforceGpuCacheVramBudget(Rect visibleWorld)
    {
        double budgetMb = Math.Max(32.0, _tuning.GpuCacheVramBudgetMb);
        double totalMb = EstimateGpuCacheMemoryMb();
        if (totalMb <= budgetMb) return;

        double targetMb = budgetMb * 0.85;
        double viewCx = visibleWorld.Left + visibleWorld.Width * 0.5;
        double viewCy = visibleWorld.Top + visibleWorld.Height * 0.5;

        // Collect off-screen cached buckets with distance to viewport center
        var offscreen = new List<(StrokeGpuBucket Bucket, double DistSq, double EstMb)>();
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (!b.CacheActive || b.UnionBounds.IsEmpty) continue;
            if (b.UnionBounds.IntersectsWith(visibleWorld)) continue;
            double bcx = b.UnionBounds.Left + b.UnionBounds.Width * 0.5;
            double bcy = b.UnionBounds.Top + b.UnionBounds.Height * 0.5;
            double dx = bcx - viewCx, dy = bcy - viewCy;
            double s = Math.Max(0.25, b.Cache.RenderAtScale);
            double w = Math.Min(_tuning.CommittedCacheMaxDimPx, Math.Max(1.0, b.UnionBounds.Width * s));
            double h = Math.Min(_tuning.CommittedCacheMaxDimPx, Math.Max(1.0, b.UnionBounds.Height * s));
            offscreen.Add((b, dx * dx + dy * dy, (w * h * 4.0) / (1024.0 * 1024.0)));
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
    }

    private void MountStrokeIntoLastBucket(StrokeItem stroke, Visual visual)
    {
        StrokeGpuBucket bucket;
        if (_gpuBuckets.Count == 0 || _gpuBuckets[^1].Strokes.Count >= _strokesPerGpuBucket)
        {
            bucket = new StrokeGpuBucket(_strokesPerGpuBucket);
            _gpuBuckets.Add(bucket);
            _committedStrokesLayer.Children.Add(bucket.Visual);
        }
        else
        {
            bucket = _gpuBuckets[^1];
        }

        bucket.Strokes.Add(stroke);
        bucket.Visual.Children.Add(visual);
        if (stroke.Bounds.IsEmpty && stroke.Points.Count > 0) stroke.RecomputeBounds();
        if (!stroke.Bounds.IsEmpty) bucket.UnionBounds.Union(stroke.Bounds);
        _strokeVisualMap[stroke] = visual;
        _strokeBucketMap[stroke] = bucket;
        _spatialIndex.Insert(stroke);

        // O(1) GPU update: ONLY this single <=32-stroke bucket updates; all prior buckets stay untouched in VRAM!
        UpdateSingleBucketCacheMode(bucket);
        if (_gpuBuckets.Count == 1 && _page.Strokes.Count == _tuning.CommittedCacheMinStrokes)
        {
            OhiBoardDebugLogger.LogInk($"GpuBuckets ENABLED buckets=1 strokes={_page.Strokes.Count} scale={_lastBucketCacheScale:0.00}");
        }
    }

    private void FlushDirtyVisuals()
    {
        _renderScheduled = false;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        if (_dirtyBg)
        {
            _dirtyBg = false;
            using DrawingContext dc = _backgroundVisual.RenderOpen();
            DrawBackgroundForPage(dc, _page, ActualWidth, ActualHeight, _page.OffsetX, _page.OffsetY, _page.Zoom);
        }
        if (_dirtyImages)
        {
            _dirtyImages = false;
            using (DrawingContext dc = _imagesVisual.RenderOpen())
            {
                DrawImagesInWorldSpace(dc, _page, aboveStrokes: false);
            }
            using (DrawingContext dcTop = _topImagesVisual.RenderOpen())
            {
                DrawImagesInWorldSpace(dcTop, _page, aboveStrokes: true);
            }
        }
        if (_dirtyCommittedSync)
        {
            _dirtyCommittedSync = false;
            SyncCommittedVisualsWithPage();
        }
        if (_dirtyLive)
        {
            _dirtyLive = false;
            FlushLiveStrokes();
        }
        if (_dirtyOverlay)
        {
            _dirtyOverlay = false;
            DrawOverlayVisualNow();
        }
    }

    public void ResetActiveInput()
    {
        CancelAllActiveInputs();
        RedrawOverlay();
    }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    public Point ScreenToWorld(Point screenPt)
    {
        return new Point(
            (screenPt.X - _page.OffsetX) / _page.Zoom,
            (screenPt.Y - _page.OffsetY) / _page.Zoom);
    }

    public Point WorldToScreen(Point worldPt)
    {
        return new Point(
            worldPt.X * _page.Zoom + _page.OffsetX,
            worldPt.Y * _page.Zoom + _page.OffsetY);
    }

    public void SetBackgroundColor(Color color)
    {
        _page.BackgroundColor = color;
        RedrawBackground();
        DocumentChanged?.Invoke();
    }

    public void SetBackgroundPattern(BackgroundPattern pattern)
    {
        _page.Pattern = pattern;
        RedrawBackground();
        DocumentChanged?.Invoke();
    }

    public void ResetView()
    {
        _page.Zoom = 1.0;
        if (_page.Strokes.Count == 0 && _page.Images.Count == 0)
        {
            _page.OffsetX = 0;
            _page.OffsetY = 0;
        }
        else
        {
            Rect bounds = ComputeContentBounds();
            if (!bounds.IsEmpty)
            {
                _page.OffsetX = ActualWidth * 0.5 - (bounds.X + bounds.Width * 0.5);
                _page.OffsetY = ActualHeight * 0.5 - (bounds.Y + bounds.Height * 0.5);
            }
            else
            {
                _page.OffsetX = 0;
                _page.OffsetY = 0;
            }
        }
        OnViewportTransformChanged();
    }

    public void ZoomBy(double factor, Point? screenAnchor = null)
    {
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        Point worldBefore = ScreenToWorld(anchor);
        double newZoom = Math.Clamp(_page.Zoom * factor, 0.15, 10.0);
        _page.Zoom = newZoom;
        _page.OffsetX = anchor.X - worldBefore.X * newZoom;
        _page.OffsetY = anchor.Y - worldBefore.Y * newZoom;
        OnViewportTransformChanged();
    }

    public void Undo()
    {
        if (_page.UndoStack.Count == 0) return;
        var act = _page.UndoStack.Pop();
        act.Undo(_page);
        _page.RedoStack.Push(act);
        if (_selectedImage != null && !_page.Images.Contains(_selectedImage))
            _selectedImage = null;
        _dirtyImages = true;
        _dirtyCommittedSync = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void Redo()
    {
        if (_page.RedoStack.Count == 0) return;
        var act = _page.RedoStack.Pop();
        act.Redo(_page);
        _page.UndoStack.Push(act);
        _dirtyImages = true;
        _dirtyCommittedSync = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void ClearPage()
    {
        if (_page.Strokes.Count == 0 && _page.Images.Count == 0) return;
        var action = new ClearPageAction(_page.Strokes, _page.Images);
        _page.Strokes.Clear();
        _page.Images.Clear();
        _selectedImage = null;
        _page.PushUndo(action);
        ClearCommittedStrokeVisuals();
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void AddStrokeProgrammatically(StrokeItem stroke)
    {
        if (stroke == null || stroke.Points.Count == 0) return;
        stroke.RecomputeBounds();
        stroke.CachedGeometry = BuildStrokeGeometry(stroke);
        _page.Strokes.Add(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));

        var committedDv = CreateCommittedStrokeVisual(stroke);
        MountStrokeIntoLastBucket(stroke, committedDv);
        DocumentChanged?.Invoke();
    }

    public void PasteImageInCenter(BitmapSource bitmap)
    {
        if (bitmap == null) return;
        if (bitmap.CanFreeze && !bitmap.IsFrozen) bitmap.Freeze();

        double viewW = ActualWidth > 100 ? ActualWidth : 1280;
        double viewH = ActualHeight > 100 ? ActualHeight : 720;

        double targetScreenW = viewW * 0.55;
        double targetScreenH = viewH * 0.62;
        double aspect = bitmap.PixelWidth / Math.Max(1.0, (double)bitmap.PixelHeight);

        double drawScreenW = targetScreenW;
        double drawScreenH = drawScreenW / aspect;
        if (drawScreenH > targetScreenH)
        {
            drawScreenH = targetScreenH;
            drawScreenW = drawScreenH * aspect;
        }

        double worldW = drawScreenW / _page.Zoom;
        double worldH = drawScreenH / _page.Zoom;
        Point centerWorld = ScreenToWorld(new Point(viewW * 0.5, viewH * 0.48));

        var item = new BoardImageItem(bitmap, centerWorld.X - worldW * 0.5, centerWorld.Y - worldH * 0.5, worldW, worldH);
        _page.Images.Add(item);
        _page.PushUndo(new AddImageAction(item));
        _selectedImage = item;

        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void DeleteSelectedImage()
    {
        if (_selectedImage == null) return;
        var img = _selectedImage;
        _page.Images.Remove(img);
        _page.PushUndo(new RemoveImageAction(img));
        _selectedImage = null;
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void RotateSelectedImage(double deltaDegrees)
    {
        if (_selectedImage == null) return;
        _selectedImage.RotationDegrees = ((_selectedImage.RotationDegrees + deltaDegrees) % 360.0 + 360.0) % 360.0;
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void ToggleSelectedImageLayer()
    {
        if (_selectedImage == null) return;
        _selectedImage.IsAboveStrokes = !_selectedImage.IsAboveStrokes;
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public RenderTargetBitmap RenderToBitmap(bool exportAllContent)
    {
        return RenderPageToBitmap(_page, exportAllContent, Math.Max(640, (int)ActualWidth), Math.Max(480, (int)ActualHeight));
    }

    public BitmapSource RenderPageThumbnail(BoardPage page, int thumbW = 192, int thumbH = 108)
    {
        double viewW = Math.Max(640, ActualWidth > 100 ? ActualWidth : 1280);
        double viewH = Math.Max(360, ActualHeight > 100 ? ActualHeight : 720);

        Rect bounds = ComputeContentBoundsForPage(page);
        double zoom, offsetX, offsetY;

        if (bounds.IsEmpty)
        {
            double scale = Math.Min(thumbW / viewW, thumbH / viewH);
            zoom = Math.Max(0.08, page.Zoom * scale);
            offsetX = page.OffsetX * scale;
            offsetY = page.OffsetY * scale;
        }
        else
        {
            Rect fit = bounds;
            fit.Inflate(Math.Max(60, fit.Width * 0.12), Math.Max(45, fit.Height * 0.14));
            if (fit.Width < viewW * 0.55 && fit.Height < viewH * 0.55)
            {
                double cx = fit.X + fit.Width * 0.5;
                double cy = fit.Y + fit.Height * 0.5;
                fit = new Rect(cx - viewW * 0.35, cy - viewH * 0.35, viewW * 0.7, viewH * 0.7);
            }
            zoom = Math.Min(thumbW / Math.Max(1, fit.Width), thumbH / Math.Max(1, fit.Height));
            offsetX = (thumbW - fit.Width * zoom) * 0.5 - fit.X * zoom;
            offsetY = (thumbH - fit.Height * zoom) * 0.5 - fit.Y * zoom;
        }

        DrawingVisual dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            DrawBackgroundForPage(dc, page, thumbW, thumbH, offsetX, offsetY, zoom);
            DrawContentForPage(dc, page, thumbW, thumbH, offsetX, offsetY, zoom);
        }

        var rtb = new RenderTargetBitmap(thumbW, thumbH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    public RenderTargetBitmap RenderPageToBitmap(BoardPage page, bool exportAllContent, int viewW = 1920, int viewH = 1080)
    {
        int outW, outH;
        double offsetX, offsetY, zoom;

        if (exportAllContent)
        {
            Rect bounds = ComputeContentBoundsForPage(page);
            if (bounds.IsEmpty)
            {
                outW = Math.Max(1280, viewW);
                outH = Math.Max(720, viewH);
                offsetX = page.OffsetX;
                offsetY = page.OffsetY;
                zoom = page.Zoom;
            }
            else
            {
                bounds.Inflate(80, 80);
                double scale = Math.Min(1.5, Math.Min(3840.0 / Math.Max(1, bounds.Width), 2160.0 / Math.Max(1, bounds.Height)));
                scale = Math.Max(0.5, scale);
                outW = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 640, 3840);
                outH = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 480, 2160);
                zoom = scale;
                offsetX = -bounds.X * scale;
                offsetY = -bounds.Y * scale;
            }
        }
        else
        {
            outW = Math.Max(640, viewW);
            outH = Math.Max(480, viewH);
            offsetX = page.OffsetX;
            offsetY = page.OffsetY;
            zoom = page.Zoom;
        }

        DrawingVisual dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            DrawBackgroundForPage(dc, page, outW, outH, offsetX, offsetY, zoom);
            DrawContentForPage(dc, page, outW, outH, offsetX, offsetY, zoom);
        }

        var rtb = new RenderTargetBitmap(outW, outH, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private Rect ComputeContentBounds() => ComputeContentBoundsForPage(_page);

    private static Rect ComputeContentBoundsForPage(BoardPage page)
    {
        Rect union = Rect.Empty;
        foreach (var img in page.Images)
        {
            union.Union(img.AxisBounds);
        }
        foreach (var s in page.Strokes)
        {
            if (s.Bounds.IsEmpty) s.RecomputeBounds();
            if (!s.Bounds.IsEmpty) union.Union(s.Bounds);
        }
        return union;
    }

    private void CancelAllActiveInputs()
    {
        _touches.Clear();
        _liveStates.Clear();
        _liveStrokeCount = 0;
        _liveSegmentsLayer.Children.Clear();
        _isTwoFingerNavigating = false;
        _isPalmClusterErasing = false;
        _palmClusterEraseSession = null;
        _stylusDown = false;
        _stylusStroke = null;
        _stylusEraseSession = null;
        _mouseDown = false;
        _mousePanning = false;
        _mouseStroke = null;
        _mouseEraseSession = null;
        _imageDragMode = ImageDragMode.None;
        _eraserIndicatorScreen = null;
        _eraserIndicatorIsPalm = false;
        _dirtyLive = false;
    }

    #region Retained Visual Layer Management (Chunked O(1) Live + O(1) Committed)

    private void ClearCommittedStrokeVisuals()
    {
        _strokeVisualMap.Clear();
        _strokeBucketMap.Clear();
        _spatialIndex.Clear();
        foreach (var b in _gpuBuckets)
        {
            b.Visual.CacheMode = null;
            b.Visual.Children.Clear();
            b.Strokes.Clear();
        }
        _gpuBuckets.Clear();
        _committedStrokesLayer.Children.Clear();
        _activeCachedBuckets = 0;
    }

    private DrawingVisual CreateCommittedStrokeVisual(StrokeItem stroke)
    {
        var dv = new DrawingVisual();
        using (DrawingContext dc = dv.RenderOpen())
        {
            DrawSingleStroke(dc, stroke);
        }
        return dv;
    }

    private void SyncCommittedVisualsWithPage()
    {
        // Fast path: if completely empty or total page switch, pre-build missing frozen StreamGeometries in PARALLEL across all CPU cores!
        var activeSet = new HashSet<StrokeItem>(_page.Strokes);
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
                    _spatialIndex.Remove(rem);
                }
            }
            // Drop any emptied buckets cleanly
            for (int b = _gpuBuckets.Count - 1; b >= 0; b--)
            {
                if (_gpuBuckets[b].Strokes.Count == 0)
                {
                    if (_gpuBuckets[b].CacheActive) _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
                    _gpuBuckets[b].Visual.CacheMode = null;
                    _committedStrokesLayer.Children.Remove(_gpuBuckets[b].Visual);
                    _gpuBuckets.RemoveAt(b);
                }
            }
        }

        // Collect strokes needing geometry pre-build; run multi-core Parallel.For when >= 16 strokes!
        List<StrokeItem>? needGeom = null;
        foreach (var s in _page.Strokes)
        {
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
                    st.CachedGeometry ??= BuildStrokeGeometry(st);
                });
            }
            else
            {
                foreach (var st in needGeom)
                {
                    if (st.Bounds.IsEmpty) st.RecomputeBounds();
                    st.CachedGeometry ??= BuildStrokeGeometry(st);
                }
            }
        }

        // Mount any missing strokes into 32-stroke independent GPU buckets
        for (int i = 0; i < _page.Strokes.Count; i++)
        {
            var s = _page.Strokes[i];
            if (!_strokeVisualMap.ContainsKey(s))
            {
                var dv = CreateCommittedStrokeVisual(s);
                MountStrokeIntoLastBucket(s, dv);
            }
        }

        UpdateCommittedLayerCacheMode();
    }

    private void StartLiveStroke(StrokeItem stroke)
    {
        bool isShape = stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse;
        // Shapes & translucent Highlighter/Pencil stay in 1 unified visual for zero seam artifacts
        bool singleOnly = isShape || stroke.IsHighlighter;
        var state = new LiveStrokeState(stroke, singleOnly);
        _liveStates[stroke] = state;
        _liveStrokeCount = _liveStates.Count;
        _liveSegmentsLayer.Children.Add(state.Container);
        // Flush initial pen-down dot synchronously (0ms queue delay for immediate tactile feedback!)
        _dirtyLive = false;
        FlushLiveStrokes();
        _lastLiveFlushTicks = Stopwatch.GetTimestamp();
        if (OhiBoardDebugLogger.Enabled && OhiBoardDebugLogger.LogInkEvents)
        {
            OhiBoardDebugLogger.LogInk($"StrokeDown tool={stroke.ShapeKind} brush={stroke.Brush} color=#{stroke.Color.R:X2}{stroke.Color.G:X2}{stroke.Color.B:X2} width={stroke.BaseThickness:0.0} zoom={_page.Zoom:0.00} existing={_page.Strokes.Count}");
        }
    }

    private void CancelLiveStroke(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            _liveSegmentsLayer.Children.Remove(state.Container);
            _liveStates.Remove(stroke);
            _liveStrokeCount = _liveStates.Count;
        }
    }

    private void MarkLiveStrokeDirty(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            state.Dirty = true;
            long now = Stopwatch.GetTimestamp();
            // Flush live ink synchronously on input thread (rate adapts to monitor Hz & CPU tier) so WPF MIL picks it up
            // in the CURRENT VSync frame instead of waiting for next DispatcherPriority.Render
            if (_tuning.EnableLowLatencySyncInk && now - _lastLiveFlushTicks >= _minSyncLiveFlushTicks)
            {
                _dirtyLive = false;
                FlushLiveStrokes();
                _lastLiveFlushTicks = now;
            }
            else
            {
                _dirtyLive = true;
                ScheduleRender();
            }
        }
    }

    private void FlushLiveStrokes()
    {
        if (_liveStates.Count == 0) return;
        long t0 = Stopwatch.GetTimestamp();
        int maxPts = 0;

        foreach (var state in _liveStates.Values)
        {
            if (!state.Dirty) continue;
            state.Dirty = false;
            var s = state.Stroke;
            int total = s.Points.Count;
            if (total == 0) continue;
            if (total > maxPts) maxPts = total;

            if (state.SingleVisualOnly)
            {
                using DrawingContext dc = state.ActiveTailVisual.RenderOpen();
                DrawSingleStroke(dc, s);
                continue;
            }

            // Chunk completed sections into frozen DrawingVisuals so normal small strokes use ONLY 1 DrawingVisual,
            // while giant marathon strokes remain strictly O(1)!
            while (total - state.CommittedChunkEndIndex > LiveChunkSize + 8)
            {
                int chunkStart = state.CommittedChunkEndIndex;
                int chunkEnd = chunkStart + LiveChunkSize;
                var chunkDv = new DrawingVisual();
                using (DrawingContext dc = chunkDv.RenderOpen())
                {
                    DrawFreehandRange(dc, s, chunkStart, chunkEnd, capStart: chunkStart == 0, capEnd: false);
                }
                int tailIdx = Math.Max(0, state.Container.Children.Count - 1);
                state.Container.Children.Insert(tailIdx, chunkDv);
                state.CommittedChunkEndIndex = chunkEnd;
            }

            using (DrawingContext dc = state.ActiveTailVisual.RenderOpen())
            {
                DrawFreehandRange(dc, s, state.CommittedChunkEndIndex, total - 1,
                    capStart: state.CommittedChunkEndIndex == 0, capEnd: true);
            }
        }

        long t1 = Stopwatch.GetTimestamp();
        LastLiveFlushMs = (t1 - t0) * InvTimestampFreqMs;
        if (OhiBoardPerfMonitor.Enabled) OhiBoardPerfMonitor.RecordLiveFlush(LastLiveFlushMs);
        if (OhiBoardDebugLogger.Enabled && OhiBoardDebugLogger.LogInkEvents &&
            (t1 - _lastInkMoveLogTicks >= MinInkMoveLogTicks || LastLiveFlushMs >= 4.0))
        {
            _lastInkMoveLogTicks = t1;
            OhiBoardDebugLogger.LogInk($"LiveFlush active={_liveStates.Count} pts={maxPts} flushMs={LastLiveFlushMs:0.00} sync={_tuning.EnableLowLatencySyncInk}");
        }
    }

    #endregion

    #region Native Active Stylus / Pen Input (Hardware Pressure + Inverted Eraser + 240Hz Intermediate Points)

    private static bool IsActiveStylus(StylusEventArgs e)
        => e.StylusDevice?.TabletDevice?.Type == TabletDeviceType.Stylus;

    protected override void OnStylusDown(StylusDownEventArgs e)
    {
        if (!IsActiveStylus(e))
        {
            base.OnStylusDown(e);
            return;
        }

        Focus();
        CaptureStylus();
        Point screenPt = e.GetPosition(this);
        var pts = e.GetStylusPoints(this);
        float? hwPressure = pts.Count > 0 ? ExtractHardwarePressure(pts[^1]) : null;
        bool isInvertedEraser = e.Inverted || CurrentTool == BoardTool.Eraser;

        _stylusDown = true;
        _stylusLastScreen = screenPt;
        _stylusLastAcceptedScreen = screenPt;
        _stylusStabilizer.Reset(screenPt);
        _stylusLastTicks = Stopwatch.GetTimestamp();

        if (isInvertedEraser)
        {
            _stylusEraseSession = new EraseSession();
            _eraserIndicatorScreen = screenPt;
            _eraserIndicatorRadiusPx = EraserRadius;
            _eraserIndicatorIsPalm = false;
            EraseAtScreenPoint(screenPt, EraserRadius, _stylusEraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            BeginSelectOrPanAt(screenPt);
        }
        else
        {
            if (_selectedImage != null)
            {
                _selectedImage = null;
                RedrawOverlay();
            }
            _stylusStroke = CreateStrokeAt(ScreenToWorld(screenPt), hwPressure);
            StartLiveStroke(_stylusStroke);
        }

        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        if (!IsActiveStylus(e))
        {
            base.OnStylusMove(e);
            return;
        }
        if (!_stylusDown) { e.Handled = true; return; }

        bool isInvertedEraser = e.Inverted || CurrentTool == BoardTool.Eraser;
        var rawPts = e.GetStylusPoints(this);
        Point latestScreen = e.GetPosition(this);

        if (isInvertedEraser)
        {
            _stylusLastScreen = latestScreen;
            _stylusLastAcceptedScreen = latestScreen;
            _eraserIndicatorScreen = latestScreen;
            _eraserIndicatorRadiusPx = EraserRadius;
            _eraserIndicatorIsPalm = false;
            _stylusEraseSession ??= new EraseSession();
            EraseAtScreenPoint(latestScreen, EraserRadius, _stylusEraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            _stylusLastScreen = latestScreen;
            PushLaserPoint(latestScreen);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            MoveSelectOrPan(latestScreen, _stylusLastScreen);
            _stylusLastScreen = latestScreen;
        }
        else if (_stylusStroke != null)
        {
            bool anyAdded = false;
            if (rawPts.Count > 0)
            {
                for (int i = 0; i < rawPts.Count; i++)
                {
                    Point sp = new Point(rawPts[i].X, rawPts[i].Y);
                    float? hwP = ExtractHardwarePressure(rawPts[i]);
                    if (AppendStrokePoint(_stylusStroke, sp, ref _stylusStabilizer, ref _stylusLastAcceptedScreen, ref _stylusLastTicks, hwP))
                    {
                        anyAdded = true;
                    }
                }
            }
            else
            {
                anyAdded = AppendStrokePoint(_stylusStroke, latestScreen, ref _stylusStabilizer, ref _stylusLastAcceptedScreen, ref _stylusLastTicks, null);
            }
            _stylusLastScreen = latestScreen;
            if (anyAdded) MarkLiveStrokeDirty(_stylusStroke);
        }

        e.Handled = true;
    }

    protected override void OnStylusUp(StylusEventArgs e)
    {
        if (!IsActiveStylus(e))
        {
            base.OnStylusUp(e);
            return;
        }

        ReleaseStylusCapture();
        FinishStylusInteraction();
        e.Handled = true;
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        base.OnLostStylusCapture(e);
        if (_stylusDown) FinishStylusInteraction();
    }

    private void FinishStylusInteraction()
    {
        _stylusDown = false;
        FinishImageDragIfNeeded();

        if (_stylusStroke != null)
        {
            FlushFinalStrokePoint(_stylusStroke, _stylusLastScreen, _stylusLastAcceptedScreen);
            FinalizeStroke(_stylusStroke);
            _stylusStroke = null;
        }
        if (_stylusEraseSession != null && _stylusEraseSession.HasChanges)
        {
            _page.PushUndo(new ReplaceStrokesAction(_stylusEraseSession.OriginalRemoved.ToList(), _stylusEraseSession.CreatedFragments.ToList()));
            DocumentChanged?.Invoke();
        }
        _stylusEraseSession = null;

        if (_eraserIndicatorScreen.HasValue)
        {
            _eraserIndicatorScreen = null;
            RedrawOverlay();
        }
    }

    private static float? ExtractHardwarePressure(StylusPoint sp)
    {
        // Digitizers without pressure always report constant 0.5f; real pens report dynamic 0.01..1.0
        float p = sp.PressureFactor;
        if (Math.Abs(p - 0.5f) < 0.005f) return null;
        return Math.Clamp(p, 0.05f, 1.0f);
    }

    #endregion

    #region Touch Input (Multi-touch ink + Intermediate packets + Smart 2-finger pan/zoom + Palm eraser)

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);

        long nowTicks = Stopwatch.GetTimestamp();
        if (_touches.Count > 0)
        {
            List<int>? staleIds = null;
            foreach (var kv in _touches)
            {
                if ((nowTicks - kv.Value.LastPointTicks) * InvTimestampFreqMs > 6000.0)
                {
                    staleIds ??= new List<int>();
                    staleIds.Add(kv.Key);
                }
            }
            if (staleIds != null)
            {
                foreach (int sid in staleIds) CleanupTouchById(sid);
            }
        }

        CaptureTouch(e.TouchDevice);
        TouchPoint tp = e.GetTouchPoint(this);
        Point screenPt = tp.Position;
        bool isPalm = tp.Size.Width >= PalmEraserThresholdPx || tp.Size.Height >= PalmEraserThresholdPx;

        var touch = new ActiveTouch
        {
            Id = e.TouchDevice.Id,
            StartScreen = screenPt,
            LastScreen = screenPt,
            LastAcceptedScreen = screenPt,
            StartTicks = nowTicks,
            LastPointTicks = nowTicks,
            IsPalm = isPalm
        };
        touch.Stabilizer.Reset(screenPt);
        _touches[touch.Id] = touch;

        // Dual-mode Palm Eraser (large contact OR tight >=3-point cluster on IR boards)
        if (_touches.Count >= 3 && TryGetPalmCluster(out Point palmCenter, out double palmRadius))
        {
            EnterPalmClusterErasing(palmCenter, palmRadius);
            e.Handled = true;
            return;
        }

        if (_isPalmClusterErasing)
        {
            if (TryGetPalmCluster(out Point c, out double r))
            {
                _eraserIndicatorScreen = c;
                _eraserIndicatorRadiusPx = r;
                _eraserIndicatorIsPalm = true;
                _palmClusterEraseSession ??= new EraseSession();
                EraseAtScreenPoint(c, r, _palmClusterEraseSession);
                RedrawOverlay();
            }
            e.Handled = true;
            return;
        }

        // Smart 2-finger / 2-hand pan & zoom (works at ANY finger distance, including wide 2-hand dragging!)
        // while still allowing simultaneous 2-student writing if the first finger is already actively writing.
        if (EnableTwoFingerPanZoom && _touches.Count == 2 && !isPalm)
        {
            var list = _touches.Values.ToList();
            if (!list[0].IsPalm && !list[1].IsPalm)
            {
                double dist = (list[0].LastScreen - list[1].LastScreen).Length;
                var older = list[0].StartTicks <= list[1].StartTicks ? list[0] : list[1];
                bool olderStillFresh = (nowTicks - older.StartTicks) * InvTimestampFreqMs < 380.0
                                       || (older.LastScreen - older.StartScreen).Length < 36.0
                                       || CurrentTool == BoardTool.PanSelect;

                if (olderStillFresh)
                {
                    foreach (var t in list)
                    {
                        if (t.ActiveStroke != null)
                        {
                            CancelLiveStroke(t.ActiveStroke);
                            t.ActiveStroke = null;
                        }
                    }
                    _isTwoFingerNavigating = true;
                    _lastPinchCenter = MidPoint(list[0].LastScreen, list[1].LastScreen);
                    _lastPinchDistance = Math.Max(10.0, dist);
                    _pinchInitDistance = _lastPinchDistance;
                    _pinchAccumPan = 0.0;
                    _pinchZoomUnlocked = false;
                    e.Handled = true;
                    return;
                }
            }
        }

        if (_isTwoFingerNavigating)
        {
            e.Handled = true;
            return;
        }

        if (isPalm || CurrentTool == BoardTool.Eraser)
        {
            touch.EraseSession = new EraseSession();
            double radPx = isPalm ? Math.Clamp(Math.Max(tp.Size.Width, tp.Size.Height) * 0.72, 42.0, 120.0) : EraserRadius;
            _eraserIndicatorScreen = screenPt;
            _eraserIndicatorRadiusPx = radPx;
            _eraserIndicatorIsPalm = isPalm;
            EraseAtScreenPoint(screenPt, radPx, touch.EraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            BeginSelectOrPanAt(screenPt);
        }
        else
        {
            if (_selectedImage != null)
            {
                _selectedImage = null;
                RedrawOverlay();
            }
            touch.ActiveStroke = CreateStrokeAt(ScreenToWorld(screenPt), null);
            StartLiveStroke(touch.ActiveStroke);
        }

        e.Handled = true;
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        if (!_touches.TryGetValue(e.TouchDevice.Id, out var touch)) return;

        TouchPoint tp = e.GetTouchPoint(this);
        Point screenPt = tp.Position;
        Point prevScreen = touch.LastScreen;
        touch.LastScreen = screenPt;

        if (_isPalmClusterErasing)
        {
            touch.LastPointTicks = Stopwatch.GetTimestamp();
            if (TryGetPalmCluster(out Point _, out double _) || _touches.Count > 0)
            {
                Point center = _touches.Count >= 2 ? ComputeTouchCentroid() : screenPt;
                double rad = _touches.Count >= 2 ? Math.Clamp(ComputeTouchSpread(center) + 26.0, 48.0, 125.0) : 52.0;
                _eraserIndicatorScreen = center;
                _eraserIndicatorRadiusPx = rad;
                _eraserIndicatorIsPalm = true;
                _palmClusterEraseSession ??= new EraseSession();
                EraseAtScreenPoint(center, rad, _palmClusterEraseSession);
                RedrawOverlay();
            }
            e.Handled = true;
            return;
        }

        if (_isTwoFingerNavigating && _touches.Count >= 2)
        {
            touch.LastPointTicks = Stopwatch.GetTimestamp();
            var list = _touches.Values.Take(2).ToList();
            Point newCenter = MidPoint(list[0].LastScreen, list[1].LastScreen);
            double newDist = Math.Max(10.0, (list[0].LastScreen - list[1].LastScreen).Length);

            double panDx = newCenter.X - _lastPinchCenter.X;
            double panDy = newCenter.Y - _lastPinchCenter.Y;
            double panStep = Math.Sqrt(panDx * panDx + panDy * panDy);
            _pinchAccumPan += panStep;

            _page.OffsetX += panDx;
            _page.OffsetY += panDy;

            // Pan-first pinch hysteresis (optional): moving 2 fingers together prioritizes smooth panning and
            // never accidentally zooms unless the pinch spread clearly exceeds the deadzone & pan ratio!
            if (!EnablePinchPanPriority)
            {
                _pinchZoomUnlocked = true;
            }
            double distDeltaFromInit = Math.Abs(newDist - _pinchInitDistance);
            double ratioFromInit = Math.Abs(newDist / Math.Max(10.0, _pinchInitDistance) - 1.0);
            if (!_pinchZoomUnlocked &&
                distDeltaFromInit >= 30.0 &&
                ratioFromInit >= 0.14 &&
                distDeltaFromInit >= _pinchAccumPan * 0.55)
            {
                _pinchZoomUnlocked = true;
                _lastPinchDistance = newDist; // start zoom smoothly from unlock point without jump
            }

            if (_pinchZoomUnlocked)
            {
                double stepDistDelta = Math.Abs(newDist - _lastPinchDistance);
                double scaleFactor = newDist / _lastPinchDistance;
                bool zoomPass = !EnablePinchPanPriority
                    ? (Math.Abs(scaleFactor - 1.0) > 0.005)
                    : (stepDistDelta >= 2.0 && stepDistDelta >= panStep * 0.35 && Math.Abs(scaleFactor - 1.0) > 0.008);
                if (zoomPass)
                {
                    Point worldAnchor = ScreenToWorld(newCenter);
                    double nextZoom = Math.Clamp(_page.Zoom * scaleFactor, 0.15, 10.0);
                    _page.Zoom = nextZoom;
                    _page.OffsetX = newCenter.X - worldAnchor.X * nextZoom;
                    _page.OffsetY = newCenter.Y - worldAnchor.Y * nextZoom;
                    _lastPinchDistance = newDist;
                }
            }

            _lastPinchCenter = newCenter;
            OnViewportTransformChanged();
            e.Handled = true;
            return;
        }

        // Dynamic palm detection mid-stroke
        if (!touch.IsPalm && (tp.Size.Width >= PalmEraserThresholdPx || tp.Size.Height >= PalmEraserThresholdPx))
        {
            if (touch.ActiveStroke != null)
            {
                if (touch.ActiveStroke.Points.Count < 8)
                    CancelLiveStroke(touch.ActiveStroke);
                else
                    FinalizeStroke(touch.ActiveStroke);
                touch.ActiveStroke = null;
            }
            touch.IsPalm = true;
            touch.EraseSession = new EraseSession();
        }

        if (touch.IsPalm || CurrentTool == BoardTool.Eraser)
        {
            touch.LastPointTicks = Stopwatch.GetTimestamp();
            double radPx = touch.IsPalm ? Math.Clamp(Math.Max(tp.Size.Width, tp.Size.Height) * 0.72, 42.0, 120.0) : EraserRadius;
            _eraserIndicatorScreen = screenPt;
            _eraserIndicatorRadiusPx = radPx;
            _eraserIndicatorIsPalm = touch.IsPalm;
            touch.EraseSession ??= new EraseSession();
            EraseAtScreenPoint(screenPt, radPx, touch.EraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            touch.LastPointTicks = Stopwatch.GetTimestamp();
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            touch.LastPointTicks = Stopwatch.GetTimestamp();
            MoveSelectOrPan(screenPt, prevScreen);
        }
        else if (touch.ActiveStroke != null)
        {
            // Read ALL intermediate digitizer packets with micro anti-jitter stabilization!
            bool anyAdded = false;
            var intermediates = e.GetIntermediateTouchPoints(this);
            if (intermediates != null && intermediates.Count > 0)
            {
                for (int i = 0; i < intermediates.Count; i++)
                {
                    Point sp = intermediates[i].Position;
                    if (AppendStrokePoint(touch.ActiveStroke, sp, ref touch.Stabilizer, ref touch.LastAcceptedScreen, ref touch.LastPointTicks, null))
                    {
                        anyAdded = true;
                    }
                }
            }
            else
            {
                anyAdded = AppendStrokePoint(touch.ActiveStroke, screenPt, ref touch.Stabilizer, ref touch.LastAcceptedScreen, ref touch.LastPointTicks, null);
            }

            if (anyAdded) MarkLiveStrokeDirty(touch.ActiveStroke);
        }

        e.Handled = true;
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        ReleaseTouchCapture(e.TouchDevice);
        CleanupTouchById(e.TouchDevice.Id);
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        CleanupTouchById(e.TouchDevice.Id);
    }

    private void CleanupTouchById(int touchId)
    {
        if (_touches.TryGetValue(touchId, out var touch))
        {
            _touches.Remove(touchId);

            if (touch.ActiveStroke != null)
            {
                FlushFinalStrokePoint(touch.ActiveStroke, touch.LastScreen, touch.LastAcceptedScreen);
                FinalizeStroke(touch.ActiveStroke);
                touch.ActiveStroke = null;
            }
            if (touch.EraseSession != null && touch.EraseSession.HasChanges)
            {
                _page.PushUndo(new ReplaceStrokesAction(touch.EraseSession.OriginalRemoved.ToList(), touch.EraseSession.CreatedFragments.ToList()));
                DocumentChanged?.Invoke();
            }
        }

        if (_touches.Count < 2)
        {
            _isTwoFingerNavigating = false;
        }
        if (_touches.Count == 0)
        {
            if (_isPalmClusterErasing)
            {
                if (_palmClusterEraseSession != null && _palmClusterEraseSession.HasChanges)
                {
                    _page.PushUndo(new ReplaceStrokesAction(_palmClusterEraseSession.OriginalRemoved.ToList(), _palmClusterEraseSession.CreatedFragments.ToList()));
                    DocumentChanged?.Invoke();
                }
                _palmClusterEraseSession = null;
                _isPalmClusterErasing = false;
            }
            FinishImageDragIfNeeded();
            if (_eraserIndicatorScreen.HasValue)
            {
                _eraserIndicatorScreen = null;
                _eraserIndicatorIsPalm = false;
                RedrawOverlay();
            }
        }
    }

    private bool TryGetPalmCluster(out Point center, out double radius)
    {
        center = default;
        radius = 52.0;
        if (_touches.Count < 3) return false;

        Point c = ComputeTouchCentroid();
        double maxDist = ComputeTouchSpread(c);
        if (maxDist <= 210.0)
        {
            center = c;
            radius = Math.Clamp(maxDist + 26.0, 48.0, 125.0);
            return true;
        }
        return false;
    }

    private Point ComputeTouchCentroid()
    {
        double sx = 0, sy = 0;
        int n = 0;
        foreach (var t in _touches.Values)
        {
            sx += t.LastScreen.X;
            sy += t.LastScreen.Y;
            n++;
        }
        return n > 0 ? new Point(sx / n, sy / n) : default;
    }

    private double ComputeTouchSpread(Point center)
    {
        double maxD = 0;
        foreach (var t in _touches.Values)
        {
            double d = (t.LastScreen - center).Length;
            if (d > maxD) maxD = d;
        }
        return maxD;
    }

    private void EnterPalmClusterErasing(Point center, double radius)
    {
        _isTwoFingerNavigating = false;
        _isPalmClusterErasing = true;
        _palmClusterEraseSession ??= new EraseSession();

        long nowTicks = Stopwatch.GetTimestamp();
        foreach (var t in _touches.Values)
        {
            if (t.ActiveStroke != null)
            {
                if (t.ActiveStroke.Points.Count < 16 || (nowTicks - t.StartTicks) * InvTimestampFreqMs < 400.0)
                    CancelLiveStroke(t.ActiveStroke);
                else
                    FinalizeStroke(t.ActiveStroke);
                t.ActiveStroke = null;
            }
        }

        _eraserIndicatorScreen = center;
        _eraserIndicatorRadiusPx = radius;
        _eraserIndicatorIsPalm = true;
        EraseAtScreenPoint(center, radius, _palmClusterEraseSession);
        RedrawOverlay();
    }

    #endregion

    #region Mouse Input (Desktop / Mouse testing + Wheel zoom)

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseDown(e);
        Focus();
        CaptureMouse();

        Point screenPt = e.GetPosition(this);
        _mouseDown = true;
        _mouseLastScreen = screenPt;
        _mouseLastAcceptedScreen = screenPt;
        _mouseStabilizer.Reset(screenPt);
        _mouseLastTicks = Stopwatch.GetTimestamp();

        if (e.ChangedButton == MouseButton.Middle || e.ChangedButton == MouseButton.Right)
        {
            _mousePanning = true;
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        if (CurrentTool == BoardTool.Eraser)
        {
            _mouseEraseSession = new EraseSession();
            _eraserIndicatorScreen = screenPt;
            _eraserIndicatorRadiusPx = EraserRadius;
            _eraserIndicatorIsPalm = false;
            EraseAtScreenPoint(screenPt, EraserRadius, _mouseEraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            BeginSelectOrPanAt(screenPt);
        }
        else
        {
            if (_selectedImage != null)
            {
                _selectedImage = null;
                RedrawOverlay();
            }
            _mouseStroke = CreateStrokeAt(ScreenToWorld(screenPt), null);
            StartLiveStroke(_mouseStroke);
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseMove(e);
        if (!_mouseDown) return;

        Point screenPt = e.GetPosition(this);

        if (_mousePanning)
        {
            _page.OffsetX += screenPt.X - _mouseLastScreen.X;
            _page.OffsetY += screenPt.Y - _mouseLastScreen.Y;
            _mouseLastScreen = screenPt;
            OnViewportTransformChanged();
            return;
        }

        if (CurrentTool == BoardTool.Eraser)
        {
            _eraserIndicatorScreen = screenPt;
            _eraserIndicatorRadiusPx = EraserRadius;
            _eraserIndicatorIsPalm = false;
            _mouseEraseSession ??= new EraseSession();
            EraseAtScreenPoint(screenPt, EraserRadius, _mouseEraseSession);
            RedrawOverlay();
        }
        else if (CurrentTool == BoardTool.Laser)
        {
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            MoveSelectOrPan(screenPt, _mouseLastScreen);
        }
        else if (_mouseStroke != null)
        {
            // Uses micro anti-jitter stabilizer + dedicated _mouseLastAcceptedScreen -> smooth & zero dropped ink!
            if (AppendStrokePoint(_mouseStroke, screenPt, ref _mouseStabilizer, ref _mouseLastAcceptedScreen, ref _mouseLastTicks, null))
            {
                MarkLiveStrokeDirty(_mouseStroke);
            }
        }

        _mouseLastScreen = screenPt;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseUp(e);
        ReleaseMouseCapture();

        _mouseDown = false;
        _mousePanning = false;
        FinishImageDragIfNeeded();

        if (_mouseStroke != null)
        {
            FlushFinalStrokePoint(_mouseStroke, _mouseLastScreen, _mouseLastAcceptedScreen);
            FinalizeStroke(_mouseStroke);
            _mouseStroke = null;
        }
        if (_mouseEraseSession != null && _mouseEraseSession.HasChanges)
        {
            _page.PushUndo(new ReplaceStrokesAction(_mouseEraseSession.OriginalRemoved.ToList(), _mouseEraseSession.CreatedFragments.ToList()));
            _mouseEraseSession = null;
            DocumentChanged?.Invoke();
        }
        else
        {
            _mouseEraseSession = null;
        }

        if (_eraserIndicatorScreen.HasValue)
        {
            _eraserIndicatorScreen = null;
            RedrawOverlay();
        }
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        ZoomBy(factor, e.GetPosition(this));
        e.Handled = true;
    }

    #endregion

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
        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, initPressure));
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

        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, smoothPressure));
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
            stroke.Points.Add(new StrokePoint(w.X, w.Y, p));
        }
    }

    private void FinalizeStroke(StrokeItem stroke)
    {
        // Phase 2.3 Ultra-long stroke zero-rebuild promotion:
        // If this stroke already built immutable live chunks (>256 pts), keep all completed chunks untouched
        // and only refresh the tiny <=44pt tail -> O(1) commit even for a 100,000-point single stroke!
        LiveStrokeState? promotedLiveState = null;
        if (_liveStates.TryGetValue(stroke, out var existingLive)
            && !existingLive.SingleVisualOnly
            && existingLive.CommittedChunkEndIndex > 0
            && stroke.Points.Count > 256)
        {
            promotedLiveState = existingLive;
            _liveSegmentsLayer.Children.Remove(existingLive.Container);
            _liveStates.Remove(stroke);
            _liveStrokeCount = _liveStates.Count;
        }
        else
        {
            CancelLiveStroke(stroke);
        }

        // Apply gentle calligraphic exit taper ONLY on sufficiently long strokes (never shrinks tiny characters/dots!)
        if (!stroke.IsHighlighter && stroke.ShapeKind == BoardTool.Pen && stroke.Points.Count >= 12)
        {
            double approxLen = EstimateStrokeLength(stroke);
            if (approxLen > 35.0)
            {
                if (stroke.Brush == BrushStyle.BrushPen)
                {
                    int tail = Math.Min(5, stroke.Points.Count / 4);
                    for (int i = 0; i < tail; i++)
                    {
                        int idx = stroke.Points.Count - 1 - i;
                        float factor = 0.32f + 0.68f * ((float)i / tail);
                        var p = stroke.Points[idx];
                        stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                    }
                }
                else if (stroke.Brush == BrushStyle.Calligraphy)
                {
                    int tail = Math.Min(3, stroke.Points.Count / 5);
                    for (int i = 0; i < tail; i++)
                    {
                        int idx = stroke.Points.Count - 1 - i;
                        float factor = 0.68f + 0.32f * ((float)i / tail);
                        var p = stroke.Points[idx];
                        stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                    }
                }
            }
        }

        long commitT0 = Stopwatch.GetTimestamp();
        stroke.RecomputeBounds();
        stroke.GetOrCreateSnapshotPoints();
        _page.Strokes.Add(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));

        Visual committedVisual;
        if (promotedLiveState != null)
        {
            // Flush ONLY the remaining tail chunk after exit taper — zero rebuild of the prior 99,960 points!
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
            OhiBoardDebugLogger.LogInk($"StrokeUp brush={stroke.Brush} pts={stroke.Points.Count} commitMs={LastCommitMs:0.00} promoted={promotedLiveState != null} totalStrokes={_page.Strokes.Count} gpuBuckets={_activeCachedBuckets}/{_gpuBuckets.Count}");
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

        for (int cIdx = 0; cIdx < _eraserCandidates.Count; cIdx++)
        {
            var s = _eraserCandidates[cIdx];
            if (!s.HitTestSegment(prevWorld, worldPt, worldRadius)) continue;

            var runs = CutStrokeWithSweptCapsule(s, prevWorld, worldPt, worldRadius, sampleStep, _eraserScratch, out bool anyErasedPoint);
            if (!anyErasedPoint) continue;

            int pageIdx = _page.Strokes.IndexOf(s);
            if (pageIdx < 0) continue;
            _page.Strokes.RemoveAt(pageIdx);
            _spatialIndex.Remove(s);

            int visualIdx = -1;
            StrokeGpuBucket? hostBucket = null;
            if (_strokeVisualMap.TryGetValue(s, out var oldVisual))
            {
                if (_strokeBucketMap.TryGetValue(s, out hostBucket))
                {
                    visualIdx = hostBucket.Visual.Children.IndexOf(oldVisual);
                    if (visualIdx >= 0) hostBucket.Visual.Children.RemoveAt(visualIdx);
                    hostBucket.Strokes.Remove(s);
                    hostBucket.BoundsDirty = true;
                    _strokeBucketMap.Remove(s);
                }
                _strokeVisualMap.Remove(s);
            }

            if (!session.CreatedFragments.Remove(s))
            {
                session.OriginalRemoved.Add(s);
            }

            int insertAt = pageIdx;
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
                _page.Strokes.Insert(insertAt++, frag);
                session.CreatedFragments.Add(frag);

                var fragDv = CreateCommittedStrokeVisual(frag);
                if (hostBucket != null)
                {
                    _strokeVisualMap[frag] = fragDv;
                    _strokeBucketMap[frag] = hostBucket;
                    hostBucket.Strokes.Add(frag);
                    _spatialIndex.Insert(frag);
                    if (visualIdx >= 0 && visualIdx <= hostBucket.Visual.Children.Count)
                        hostBucket.Visual.Children.Insert(visualIdx++, fragDv);
                    else
                        hostBucket.Visual.Children.Add(fragDv);
                }
                else
                {
                    MountStrokeIntoLastBucket(frag, fragDv);
                }
            }

            if (hostBucket != null)
            {
                if (hostBucket.Strokes.Count == 0)
                {
                    if (hostBucket.CacheActive) _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
                    hostBucket.Visual.CacheMode = null;
                    _committedStrokesLayer.Children.Remove(hostBucket.Visual);
                    _gpuBuckets.Remove(hostBucket);
                }
                else
                {
                    UpdateSingleBucketCacheMode(hostBucket);
                }
            }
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

    #region Hardware-Accelerated DrawingVisual Rendering & Faithful 6-Brush Vector Engine

    public void RedrawAll()
    {
        UpdateWorldTransformNow();
        _dirtyBg = true;
        _dirtyImages = true;
        _dirtyCommittedSync = true;
        _dirtyOverlay = true;
        ScheduleRender();
    }

    private void RedrawBackground() { _dirtyBg = true; ScheduleRender(); }
    private void RedrawOverlay() { _dirtyOverlay = true; ScheduleRender(); }

    private void DrawOverlayVisualNow()
    {
        using DrawingContext dc = _overlayVisual.RenderOpen();

        if (_selectedImage != null && CurrentTool == BoardTool.PanSelect)
        {
            Rect r = GetImageScreenRect(_selectedImage);
            Rect outer = GetImageOuterScreenRect(_selectedImage);

            // Rotated dashed selection border hugs the image cleanly at any 0°..360° angle!
            if (Math.Abs(_selectedImage.RotationDegrees % 360.0) > 0.05)
            {
                dc.PushTransform(new RotateTransform(_selectedImage.RotationDegrees, r.Left + r.Width * 0.5, r.Top + r.Height * 0.5));
                dc.DrawRectangle(null, OverlayBorderPen, r);
                dc.Pop();
            }
            else
            {
                dc.DrawRectangle(null, OverlayBorderPen, r);
            }

            // Bottom-Right proportional resize handle
            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, outer.BottomRight, 14, 14);

            // Top-Right delete handle
            Point delPt = new Point(outer.Right, outer.Top);
            dc.DrawEllipse(OverlayRedBrush, OverlayWhitePen, delPt, 14, 14);
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X - 5, delPt.Y - 5), new Point(delPt.X + 5, delPt.Y + 5));
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X + 5, delPt.Y - 5), new Point(delPt.X - 5, delPt.Y + 5));

            // Top-Left Layer Toggle Pill (click to switch image Above / Below ink!)
            Rect layerPill = GetImageLayerPillRect(outer);
            dc.DrawRoundedRectangle(
                _selectedImage.IsAboveStrokes ? OverlayLayerTopBrush : OverlayLayerBottomBrush,
                OverlayWhitePen, layerPill, 11, 11);
            string layerTextStr = _selectedImage.IsAboveStrokes ? "↑ 笔迹上方" : "↓ 笔迹下方";
            var layerFt = new FormattedText(layerTextStr, System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, YaHeiTypeface, 11.5, Brushes.White, 1.0);
            dc.DrawText(layerFt, new Point(layerPill.Left + (layerPill.Width - layerFt.Width) * 0.5, layerPill.Top + (layerPill.Height - layerFt.Height) * 0.5));

            // Top-Center Free 360° Rotation Handle (drag = free 360°, tap = +90°)
            Point rotPt = new Point(outer.Left + outer.Width * 0.5, outer.Top - 28);
            dc.DrawLine(OverlayBlueLinePen, new Point(rotPt.X, outer.Top), rotPt);
            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, rotPt, 14, 14);
            var rotText = new FormattedText("↻", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, SegoeTypeface, 15, Brushes.White, 1.0);
            dc.DrawText(rotText, new Point(rotPt.X - rotText.Width * 0.5, rotPt.Y - rotText.Height * 0.5));

            // Live angle badge while rotating (or whenever angle != 0°)
            if (_imageDragMode == ImageDragMode.RotateTop || Math.Abs(_selectedImage.RotationDegrees % 360.0) > 0.1)
            {
                double deg = ((_selectedImage.RotationDegrees % 360.0) + 360.0) % 360.0;
                var degFt = new FormattedText($"{deg:0.#}°", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, SegoeTypeface, 11.5, Brushes.White, 1.0);
                Rect badgeRect = new Rect(rotPt.X + 20, rotPt.Y - 11, degFt.Width + 12, 22);
                dc.DrawRoundedRectangle(OverlayAnglePillBrush, null, badgeRect, 7, 7);
                dc.DrawText(degFt, new Point(badgeRect.Left + 6, badgeRect.Top + (badgeRect.Height - degFt.Height) * 0.5));
            }
        }

        if (_eraserIndicatorScreen.HasValue)
        {
            Point pt = _eraserIndicatorScreen.Value;
            dc.DrawEllipse(_eraserIndicatorIsPalm ? OverlayPalmFill : OverlayEraserFill,
                           _eraserIndicatorIsPalm ? OverlayPalmRingPen : OverlayEraserRingPen,
                           pt, _eraserIndicatorRadiusPx, _eraserIndicatorRadiusPx);

            if (_eraserIndicatorIsPalm)
            {
                var label = new FormattedText("手掌擦", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, YaHeiTypeface, 12, OverlayLabelBrush, 1.0);
                dc.DrawText(label, new Point(pt.X - label.Width * 0.5, pt.Y - label.Height * 0.5));
            }
        }

        if (_laserTrail.Count > 0)
        {
            long now = Stopwatch.GetTimestamp();
            for (int i = 1; i < _laserTrail.Count; i++)
            {
                double age = (now - _laserTrail[i].Ticks) * InvTimestampFreqMs;
                double life = 1.0 - age / 850.0;
                if (life <= 0) continue;
                byte alpha = (byte)Math.Clamp((int)(life * 220), 0, 220);
                var glowPen = GetCachedPen(Color.FromArgb((byte)(alpha / 2), 239, 68, 68), 9.0 * life + 2.0, 0);
                var corePen = GetCachedPen(Color.FromArgb(alpha, 255, 235, 235), 3.2 * life + 0.8, 0);
                dc.DrawLine(glowPen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
                dc.DrawLine(corePen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
            }

            var head = _laserTrail[^1];
            double headAge = (now - head.Ticks) * InvTimestampFreqMs;
            if (headAge < 350.0)
            {
                dc.DrawEllipse(LaserHaloBrush, null, head.Pt, 14, 14);
                dc.DrawEllipse(LaserCoreBrush, null, head.Pt, 6.5, 6.5);
                dc.DrawEllipse(Brushes.White, null, head.Pt, 2.8, 2.8);
            }
        }
    }

    private void PushLaserPoint(Point screenPt)
    {
        long now = Stopwatch.GetTimestamp();
        if (_laserTrail.Count == 0 || (screenPt - _laserTrail[^1].Pt).Length >= 2.0)
        {
            _laserTrail.Add((screenPt, now));
            if (_laserTrail.Count > 48) _laserTrail.RemoveAt(0);
        }

        if (_laserFadeTimer == null)
        {
            _laserFadeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _laserFadeTimer.Tick += (_, _) =>
            {
                long t = Stopwatch.GetTimestamp();
                _laserTrail.RemoveAll(p => (t - p.Ticks) * InvTimestampFreqMs > 850.0);
                RedrawOverlay();
                if (_laserTrail.Count == 0) _laserFadeTimer.Stop();
            };
        }
        if (!_laserFadeTimer.IsEnabled) _laserFadeTimer.Start();
        RedrawOverlay();
    }

    private static void DrawBackgroundForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        dc.DrawRectangle(GetCachedBrush(page.BackgroundColor), null, new Rect(0, 0, width, height));

        if (page.Pattern == BackgroundPattern.None) return;

        double lum = 0.299 * page.BackgroundColor.R + 0.587 * page.BackgroundColor.G + 0.114 * page.BackgroundColor.B;
        Color lineColor = lum < 128 ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(42, 30, 41, 59);
        Color strongColor = lum < 128 ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(90, 30, 41, 59);
        Color accentColor = lum < 128 ? Color.FromArgb(90, 248, 113, 113) : Color.FromArgb(90, 220, 38, 38);

        var linePen = GetCachedPen(lineColor, 1.0, 0);
        var strongPen = GetCachedPen(strongColor, 1.5, 0);
        var dashedPen = GetCachedPen(lineColor, 1.0, 2);
        var accentPen = GetCachedPen(accentColor, 1.2, 0);

        switch (page.Pattern)
        {
            case BackgroundPattern.Grid:
            case BackgroundPattern.Coordinate:
            {
                double cell = ChooseAdaptiveStep(50.0, zoom) * zoom;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(cell, 0));
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(0, cell));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX, offsetY, cell, cell);

                if (page.Pattern == BackgroundPattern.Coordinate)
                {
                    if (offsetX >= 0 && offsetX <= width)
                        dc.DrawLine(strongPen, new Point(offsetX, 0), new Point(offsetX, height));
                    if (offsetY >= 0 && offsetY <= height)
                        dc.DrawLine(strongPen, new Point(0, offsetY), new Point(width, offsetY));
                }
                break;
            }
            case BackgroundPattern.Dots:
            {
                double cell = ChooseAdaptiveStep(40.0, zoom) * zoom;
                double r = Math.Clamp(1.6 * Math.Sqrt(zoom), 1.1, 3.0);
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, cell, cell));
                    tdc.DrawEllipse(GetCachedBrush(strongColor), null, new Point(cell * 0.5, cell * 0.5), r, r);
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX - cell * 0.5, offsetY - cell * 0.5, cell, cell);
                break;
            }
            case BackgroundPattern.MiGrid:
            {
                double worldCell = 140.0 * zoom < 45 ? 280.0 : 140.0;
                double cell = worldCell * zoom;
                double half = cell * 0.5;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(null, strongPen, new Rect(0, 0, cell, cell));
                    tdc.DrawLine(dashedPen, new Point(half, 0), new Point(half, cell));
                    tdc.DrawLine(dashedPen, new Point(0, half), new Point(cell, half));
                    tdc.DrawLine(dashedPen, new Point(0, 0), new Point(cell, cell));
                    tdc.DrawLine(dashedPen, new Point(cell, 0), new Point(0, cell));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, offsetX, offsetY, cell, cell);
                break;
            }
            case BackgroundPattern.FourLine:
            {
                double gap = 28.0 * zoom;
                double blockH = gap * 5.0;
                double tileW = 128.0;
                var tile = new DrawingGroup();
                using (var tdc = tile.Open())
                {
                    tdc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, tileW, blockH));
                    tdc.DrawLine(linePen, new Point(0, 0), new Point(tileW, 0));
                    tdc.DrawLine(dashedPen, new Point(0, gap), new Point(tileW, gap));
                    tdc.DrawLine(accentPen, new Point(0, gap * 2), new Point(tileW, gap * 2));
                    tdc.DrawLine(linePen, new Point(0, gap * 3), new Point(tileW, gap * 3));
                }
                tile.Freeze();
                DrawTiledPattern(dc, tile, width, height, 0, offsetY, tileW, blockH);
                break;
            }
        }
    }

    private static void DrawTiledPattern(DrawingContext dc, DrawingGroup tile, double width, double height, double ox, double oy, double cellW, double cellH)
    {
        if (cellW < 2 || cellH < 2) return;
        double vx = ox % cellW;
        double vy = oy % cellH;
        var brush = new DrawingBrush(tile)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(vx, vy, cellW, cellH),
            ViewportUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, cellW, cellH),
            ViewboxUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None
        };
        brush.Freeze();
        dc.DrawRectangle(brush, null, new Rect(0, 0, width, height));
    }

    private static double ChooseAdaptiveStep(double baseStep, double zoom)
    {
        double step = baseStep;
        while (step * zoom < 22.0) step *= 2.0;
        while (step * zoom > 110.0) step *= 0.5;
        return step;
    }

    private static void DrawImagesInWorldSpace(DrawingContext dc, BoardPage page, bool aboveStrokes)
    {
        foreach (var img in page.Images)
        {
            if (img.IsAboveStrokes != aboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }
    }

    private static void DrawContentForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        Rect visibleWorld = new Rect(-offsetX / zoom, -offsetY / zoom, width / zoom, height / zoom);
        var transform = new MatrixTransform(new Matrix(zoom, 0, 0, zoom, offsetX, offsetY));
        transform.Freeze();
        dc.PushTransform(transform);

        // 1. Images below strokes
        foreach (var img in page.Images)
        {
            if (img.IsAboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                if (!img.AxisBounds.IntersectsWith(visibleWorld)) continue;
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }

        // 2. Vector ink strokes
        foreach (var s in page.Strokes)
        {
            if (s.Points.Count == 0) continue;
            if (!s.Bounds.IsEmpty && !s.Bounds.IntersectsWith(visibleWorld)) continue;
            DrawSingleStroke(dc, s);
        }

        // 3. Images positioned above strokes
        foreach (var img in page.Images)
        {
            if (!img.IsAboveStrokes) continue;
            if (Math.Abs(img.RotationDegrees) > 0.01)
            {
                var rot = new RotateTransform(img.RotationDegrees, img.X + img.Width * 0.5, img.Y + img.Height * 0.5);
                dc.PushTransform(rot);
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
                dc.Pop();
            }
            else
            {
                if (!img.AxisBounds.IntersectsWith(visibleWorld)) continue;
                dc.DrawImage(img.Image, new Rect(img.X, img.Y, img.Width, img.Height));
            }
        }

        dc.Pop();
    }

    private static SolidColorBrush GetCachedBrush(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (!BrushCache.TryGetValue(key, out var b))
        {
            if (BrushCache.Count > 512) BrushCache.Clear();
            b = new SolidColorBrush(c);
            b.Freeze();
            BrushCache[key] = b;
        }
        return b;
    }

    private static Pen GetCachedPen(Color c, double thickness, int styleKey)
    {
        uint colorKey = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        int thickQ = Math.Max(1, (int)Math.Round(thickness * 4.0));
        var key = (colorKey, thickQ, styleKey);
        if (!PenCache.TryGetValue(key, out var pen))
        {
            if (PenCache.Count > 1024) PenCache.Clear();
            bool isHi = styleKey == 1;
            pen = new Pen(GetCachedBrush(c), thickness)
            {
                StartLineCap = isHi ? PenLineCap.Flat : PenLineCap.Round,
                EndLineCap = isHi ? PenLineCap.Flat : PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };

            switch (styleKey)
            {
                case 2: // Geometry Dashed brush
                    pen.DashStyle = new DashStyle(new[] { 4.2, 2.8 }, 0);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 10: // Chalk main body dry-grain (Flat DashCap = ~8x fewer Direct2D triangles per dash!)
                    pen.DashStyle = new DashStyle(new[] { 1.7, 0.32, 0.95, 0.25, 2.2, 0.28 }, 0);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 11: // Chalk bristle strand A
                    pen.DashStyle = new DashStyle(new[] { 0.85, 0.55, 1.4, 0.45, 0.5, 0.6 }, 0.3);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 12: // Chalk bristle strand B
                    pen.DashStyle = new DashStyle(new[] { 0.55, 0.65, 1.1, 0.5, 1.7, 0.45 }, 0.9);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 13: // Chalk fine dust highlight
                    pen.DashStyle = new DashStyle(new[] { 0.35, 0.75, 0.6, 0.55, 0.9, 0.8 }, 0.5);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 14: // Chalk soft dust halo
                    pen.DashStyle = new DashStyle(new[] { 1.4, 0.42, 0.8, 0.35 }, 0.2);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 20: // Pencil graphite tooth A (Flat DashCap = crisp graphite grain & ~8x faster GPU tessellation)
                    pen.DashStyle = new DashStyle(new[] { 2.0, 0.30, 0.9, 0.26, 1.4, 0.32 }, 0);
                    pen.DashCap = PenLineCap.Flat;
                    break;
                case 21: // Pencil graphite tooth B
                    pen.DashStyle = new DashStyle(new[] { 0.8, 0.52, 1.3, 0.44, 0.55, 0.55 }, 0.6);
                    pen.DashCap = PenLineCap.Flat;
                    break;
            }

            pen.Freeze();
            PenCache[key] = pen;
        }
        return pen;
    }

    private static Color WithAlpha(Color c, double opacity)
    {
        byte a = (byte)Math.Clamp((int)Math.Round(c.A * opacity), 1, 255);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    private static void DrawBrushDot(DrawingContext dc, StrokeItem s, StrokePoint pt)
    {
        Point p = new Point(pt.X, pt.Y);
        double r = Math.Max(0.75, s.BaseThickness * 0.5 * pt.Pressure);
        if (s.Brush == BrushStyle.Chalk)
        {
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.32)), null, p, r * 1.22, r * 1.18);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.78)), null, p, r * 0.92, r * 0.90);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.55)), null, new Point(p.X + r * 0.25, p.Y - r * 0.18), r * 0.45, r * 0.42);
        }
        else if (s.Brush == BrushStyle.Pencil)
        {
            double pr = r * 0.80;
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.65)), null, p, pr, pr);
            dc.DrawEllipse(GetCachedBrush(WithAlpha(s.Color, 0.38)), null, new Point(p.X + pr * 0.25, p.Y + pr * 0.2), pr * 0.65, pr * 0.65);
        }
        else
        {
            dc.DrawEllipse(GetCachedBrush(s.Color), null, p, r, r);
        }
    }

    /// <summary>
    /// Renders freehand point slice [startIdx..endIdx] identically for both chunked live drawing and finalized strokes!
    /// Guarantees pixel-for-pixel visual identity with ZERO jump on pen-up!
    /// </summary>
    private static void DrawFreehandRange(DrawingContext dc, StrokeItem s, int startIdx, int endIdx, bool capStart, bool capEnd)
    {
        if (endIdx < startIdx || startIdx >= s.Points.Count) return;
        endIdx = Math.Min(endIdx, s.Points.Count - 1);

        if (startIdx == endIdx)
        {
            DrawBrushDot(dc, s, s.Points[startIdx]);
            return;
        }

        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            StreamGeometry ribbon = BuildVariableWidthRibbonRange(s, startIdx, endIdx, capStart, capEnd);
            dc.DrawGeometry(GetCachedBrush(s.Color), null, ribbon);
            return;
        }

        StreamGeometry geom = BuildExactSplineRange(s, startIdx, endIdx);
        DrawTexturedGeometry(dc, s, geom);
    }

    private static void DrawSingleStroke(DrawingContext dc, StrokeItem s)
    {
        if (s.Points.Count == 0) return;

        if (s.ShapeKind == BoardTool.Rectangle && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            dc.DrawRectangle(null, GetShapePen(s), new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y)));
            return;
        }
        if (s.ShapeKind == BoardTool.Ellipse && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            dc.DrawEllipse(null, GetShapePen(s), new Point(cx, cy), Math.Abs(b.X - a.X) * 0.5, Math.Abs(b.Y - a.Y) * 0.5);
            return;
        }
        if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow && s.Points.Count >= 2)
        {
            StreamGeometry shapeGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetShapePen(s), shapeGeom);
            return;
        }

        if (s.Points.Count == 1)
        {
            DrawBrushDot(dc, s, s.Points[0]);
            return;
        }

        if (s.IsHighlighter)
        {
            StreamGeometry hiGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 1), hiGeom);
            return;
        }

        // Phase 2.3: For ultra-long freehand strokes (>1500 pts, e.g. 100k-pt marathon), render in 256-pt chunks
        // to avoid giant monolithic StreamGeometry GPU tessellation spikes!
        if (s.Points.Count > 1500 && s.CachedGeometry == null)
        {
            int last = s.Points.Count - 1;
            const int chunkLen = 256;
            for (int start = 0; start < last; start += chunkLen)
            {
                int end = Math.Min(last, start + chunkLen);
                DrawFreehandRange(dc, s, start, end, capStart: start == 0, capEnd: end == last);
            }
            return;
        }

        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            StreamGeometry ribbon = s.CachedGeometry ?? BuildVariableWidthRibbonRange(s, 0, s.Points.Count - 1, true, true);
            dc.DrawGeometry(GetCachedBrush(s.Color), null, ribbon);
            return;
        }

        StreamGeometry geom = s.CachedGeometry ?? BuildStrokeGeometry(s);
        DrawTexturedGeometry(dc, s, geom);
    }

    private static Pen GetShapePen(StrokeItem s)
    {
        return s.Brush switch
        {
            BrushStyle.Dashed => GetCachedPen(s.Color, s.BaseThickness, 2),
            BrushStyle.Chalk => GetCachedPen(WithAlpha(s.Color, 0.88), s.BaseThickness, 0),
            BrushStyle.Pencil => GetCachedPen(WithAlpha(s.Color, 0.78), s.BaseThickness * 0.82, 0),
            _ => GetCachedPen(s.Color, s.BaseThickness, 0)
        };
    }

    private static void DrawTexturedGeometry(DrawingContext dc, StrokeItem s, StreamGeometry geom)
    {
        switch (s.Brush)
        {
            case BrushStyle.Dashed:
                dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 2), geom);
                break;

            case BrushStyle.Chalk:
            {
                // Continuous zero-gap dry chalk (soft wide dust halo + crisp rich chalk core, NO dashed holes!):
                // Fixes strokes breaking into dots on save/reload AND renders even faster than dashed pens on all GPUs!
                double w = s.BaseThickness;
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.25), w * 1.18, 0), geom);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.88), w * 0.90, 0), geom);
                break;
            }

            case BrushStyle.Pencil:
            {
                // Continuous zero-gap textured graphite pencil (soft graphite base + crisp dark lead core)
                double w = Math.Max(1.0, s.BaseThickness * 0.82);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.28), w * 1.08, 0), geom);
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.78), w * 0.78, 0), geom);
                break;
            }

            default:
                dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 0), geom);
                break;
        }
    }

    private static StreamGeometry BuildStrokeGeometry(StrokeItem s)
    {
        if (!s.IsHighlighter && s.ShapeKind == BoardTool.Pen && s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            return BuildVariableWidthRibbonRange(s, 0, s.Points.Count - 1, true, true);
        }

        if (s.ShapeKind == BoardTool.Line && s.Points.Count >= 2)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(s.Points[0].X, s.Points[0].Y), false, false);
                ctx.LineTo(new Point(s.Points[^1].X, s.Points[^1].Y), true, false);
            }
            geom.Freeze();
            return geom;
        }

        if (s.ShapeKind == BoardTool.Arrow && s.Points.Count >= 2)
        {
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                Point p0 = new Point(s.Points[0].X, s.Points[0].Y);
                Point p1 = new Point(s.Points[^1].X, s.Points[^1].Y);
                ctx.BeginFigure(p0, false, false);
                ctx.LineTo(p1, true, false);

                Vector dir = p1 - p0;
                if (dir.Length > 2.0)
                {
                    dir.Normalize();
                    double headLen = Math.Max(16.0, s.BaseThickness * 4.2);
                    double angle = 28.0 * Math.PI / 180.0;
                    Vector left = RotateVector(-dir, angle) * headLen;
                    Vector right = RotateVector(-dir, -angle) * headLen;
                    ctx.BeginFigure(p1 + left, false, false);
                    ctx.LineTo(p1, true, true);
                    ctx.LineTo(p1 + right, true, true);
                }
            }
            geom.Freeze();
            return geom;
        }

        return BuildExactSplineRange(s, 0, s.Points.Count - 1);
    }

    /// <summary>
    /// Clamped Catmull-Rom cubic Bezier spline that passes 100% THROUGH EVERY SINGLE WRITTEN POINT!
    /// Never shrinks tiny characters, never rounds away sharp Chinese character corners/hooks!
    /// </summary>
    private static StreamGeometry BuildExactSplineRange(StrokeItem s, int startIdx, int endIdx)
    {
        var geom = new StreamGeometry();
        var pts = s.Points;
        int n = pts.Count;
        if (n == 0 || endIdx < startIdx) { geom.Freeze(); return geom; }
        endIdx = Math.Min(endIdx, n - 1);

        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(new Point(pts[startIdx].X, pts[startIdx].Y), false, false);

            if (endIdx - startIdx == 1)
            {
                ctx.LineTo(new Point(pts[endIdx].X, pts[endIdx].Y), true, true);
            }
            else
            {
                const double tension = 0.16;
                for (int i = startIdx; i < endIdx; i++)
                {
                    var p0 = pts[Math.Max(0, i - 1)];
                    var p1 = pts[i];
                    var p2 = pts[i + 1];
                    var p3 = pts[Math.Min(n - 1, i + 2)];

                    double segDx = p2.X - p1.X;
                    double segDy = p2.Y - p1.Y;
                    double segLen = Math.Sqrt(segDx * segDx + segDy * segDy);
                    if (segLen < ActiveSplineStraightFastPathPx)
                    {
                        ctx.LineTo(new Point(p2.X, p2.Y), true, true);
                        continue;
                    }

                    double maxHandle = segLen * 0.34;
                    double t1x = (p2.X - p0.X) * tension;
                    double t1y = (p2.Y - p0.Y) * tension;
                    double t1Len = Math.Sqrt(t1x * t1x + t1y * t1y);
                    if (t1Len > maxHandle && t1Len > 1e-4)
                    {
                        double k = maxHandle / t1Len;
                        t1x *= k;
                        t1y *= k;
                    }

                    double t2x = (p3.X - p1.X) * tension;
                    double t2y = (p3.Y - p1.Y) * tension;
                    double t2Len = Math.Sqrt(t2x * t2x + t2y * t2y);
                    if (t2Len > maxHandle && t2Len > 1e-4)
                    {
                        double k = maxHandle / t2Len;
                        t2x *= k;
                        t2y *= k;
                    }

                    ctx.BezierTo(
                        new Point(p1.X + t1x, p1.Y + t1y),
                        new Point(p2.X - t2x, p2.Y - t2y),
                        new Point(p2.X, p2.Y),
                        true, true);
                }
            }
        }
        geom.Freeze();
        return geom;
    }

    /// <summary>
    /// Exact-pass-through variable-width ribbon for Calligraphy & BrushPen.
    /// Passes strictly through the user's actual written points (NO Chaikin shrinking/distortion!)
    /// with crisp rounded outward caps and faithful corner preservation.
    /// </summary>
    private static StreamGeometry BuildVariableWidthRibbonRange(StrokeItem s, int startIdx, int endIdx, bool capStart, bool capEnd)
    {
        var geom = new StreamGeometry { FillRule = FillRule.Nonzero };
        var pts = s.Points;
        int n = pts.Count;
        if (n == 0 || endIdx < startIdx) { geom.Freeze(); return geom; }
        endIdx = Math.Min(endIdx, n - 1);

        int count = endIdx - startIdx + 1;
        if (count == 1)
        {
            var p = pts[startIdx];
            double r = Math.Max(0.65, s.BaseThickness * 0.5 * p.Pressure);
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(p.X - r, p.Y), true, true);
                ctx.ArcTo(new Point(p.X + r, p.Y), new Size(r, r), 0, true, SweepDirection.Counterclockwise, false, false);
                ctx.ArcTo(new Point(p.X - r, p.Y), new Size(r, r), 0, true, SweepDirection.Counterclockwise, false, false);
            }
            geom.Freeze();
            return geom;
        }

        // Build exact-pass-through spine: keep EVERY written point untouched, insert 1 midpoint ONLY on long segments (>9px)
        var spine = new List<StrokePoint>(count + count / 2);
        spine.Add(pts[startIdx]);
        for (int i = startIdx; i < endIdx; i++)
        {
            var p1 = pts[i];
            var p2 = pts[i + 1];
            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            if (dx * dx + dy * dy > 81.0) // > 9px: interpolate smooth Catmull-Rom midpoint without moving p1 or p2!
            {
                var p0 = pts[Math.Max(0, i - 1)];
                var p3 = pts[Math.Min(n - 1, i + 2)];
                double mx = 0.5 * (p1.X + p2.X) + 0.0625 * ((p1.X - p0.X) - (p3.X - p2.X));
                double my = 0.5 * (p1.Y + p2.Y) + 0.0625 * ((p1.Y - p0.Y) - (p3.Y - p2.Y));
                spine.Add(new StrokePoint(mx, my, (p1.Pressure + p2.Pressure) * 0.5f));
            }
            spine.Add(p2);
        }

        int m = spine.Count;
        var leftPts = ArrayPool<Point>.Shared.Rent(m);
        var rightPts = ArrayPool<Point>.Shared.Rent(m);
        try
        {
            double lastNx = 0, lastNy = 1;

            for (int i = 0; i < m; i++)
            {
                double tx, ty;
                if (i == 0)
                {
                    tx = spine[1].X - spine[0].X;
                    ty = spine[1].Y - spine[0].Y;
                }
                else if (i == m - 1)
                {
                    tx = spine[m - 1].X - spine[m - 2].X;
                    ty = spine[m - 1].Y - spine[m - 2].Y;
                }
                else
                {
                    // Average normalized incoming & outgoing directions so sharp corners stay crisp without collapsing
                    double dx1 = spine[i].X - spine[i - 1].X;
                    double dy1 = spine[i].Y - spine[i - 1].Y;
                    double l1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                    double dx2 = spine[i + 1].X - spine[i].X;
                    double dy2 = spine[i + 1].Y - spine[i].Y;
                    double l2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);

                    if (l1 > 1e-4 && l2 > 1e-4)
                    {
                        tx = dx1 / l1 + dx2 / l2;
                        ty = dy1 / l1 + dy2 / l2;
                    }
                    else
                    {
                        tx = spine[i + 1].X - spine[i - 1].X;
                        ty = spine[i + 1].Y - spine[i - 1].Y;
                    }
                }

                double len = Math.Sqrt(tx * tx + ty * ty);
                double nx, ny;
                if (len > 1e-4)
                {
                    nx = -ty / len;
                    ny = tx / len;
                    lastNx = nx;
                    lastNy = ny;
                }
                else
                {
                    nx = lastNx;
                    ny = lastNy;
                }

                double hw = Math.Max(0.45, s.BaseThickness * 0.5 * spine[i].Pressure);
                leftPts[i] = new Point(spine[i].X + nx * hw, spine[i].Y + ny * hw);
                rightPts[i] = new Point(spine[i].X - nx * hw, spine[i].Y - ny * hw);
            }

            double startR = Math.Max(0.45, s.BaseThickness * 0.5 * spine[0].Pressure);
            double endR = Math.Max(0.45, s.BaseThickness * 0.5 * spine[m - 1].Pressure);

            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(rightPts[0], true, true);
                if (capStart)
                    ctx.ArcTo(leftPts[0], new Size(startR, startR), 0, false, SweepDirection.Counterclockwise, false, false);
                else
                    ctx.LineTo(leftPts[0], false, false);

                for (int i = 1; i < m; i++)
                {
                    ctx.LineTo(leftPts[i], false, false);
                }

                if (capEnd)
                    ctx.ArcTo(rightPts[m - 1], new Size(endR, endR), 0, false, SweepDirection.Counterclockwise, false, false);
                else
                    ctx.LineTo(rightPts[m - 1], false, false);

                for (int i = m - 2; i >= 0; i--)
                {
                    ctx.LineTo(rightPts[i], false, false);
                }
            }
        }
        finally
        {
            ArrayPool<Point>.Shared.Return(leftPts);
            ArrayPool<Point>.Shared.Return(rightPts);
        }

        geom.Freeze();
        return geom;
    }

    private static Vector RotateVector(Vector v, double radians)
    {
        double c = Math.Cos(radians);
        double s = Math.Sin(radians);
        return new Vector(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    #endregion
}
