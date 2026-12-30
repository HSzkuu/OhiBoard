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
public sealed partial class InfiniteBoardCanvas : FrameworkElement
{
    private const int LiveChunkSize = 36;
    private int _strokesPerGpuBucket = 32;
    private const double GpuTileSizeWorld = 512.0;
    private const double MaxSingleTileCacheDimPx = 1024.0;
    private const int HotTailCapacity = 16;

    private sealed class StrokeGpuBucket
    {
        public readonly long TileKey;
        public readonly bool IsHotTail;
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

        public StrokeGpuBucket(int initialCap, long tileKey = 0, bool isHotTail = false)
        {
            TileKey = tileKey;
            IsHotTail = isHotTail;
            Strokes = new List<StrokeItem>(initialCap);
        }
    }

    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _backgroundVisual = new();
    private readonly ContainerVisual _belowInkWorldLayer = new();
    private readonly DrawingVisual _d2dCommittedVisual = new();
    private readonly ContainerVisual _worldLayer = new();
    private readonly MatrixTransform _worldTransform = new();
    private readonly DrawingVisual _imagesVisual = new();
    private readonly ContainerVisual _committedStrokesLayer = new();
    private readonly ContainerVisual _liveSegmentsLayer = new();
    private readonly DrawingVisual _topImagesVisual = new();
    private readonly DrawingVisual _overlayVisual = new();

    // Route-A Native Direct2D 1.1 + Direct3D 11 Zero-Copy GPU Ink Backend (toggleable with WPF fallback!)
    private NativeD2DBoardRenderer? _d2dRenderer;
    private string _inkBackendSetting = "Wpf"; // Default WPF (CamInkCanvas); MainWindow enables "Auto"/"Direct2D" on BoardCanvas
    private bool _d2dBackendActive;
    private double _d2dLastZoom = 1.0;
    private double _d2dBoundWidth;
    private double _d2dBoundHeight;
    private System.Windows.Interop.D3DImage? _d2dBoundImage;
    private System.Windows.Threading.DispatcherTimer? _d2dZoomRebuildTimer;
    private bool _d2dProgressivePumpScheduled;
    private Rect _pendingD2DEraseDirtyWorld = Rect.Empty;
    private long _renderOrderCounter;
    private double _cachedDpiScale = 1.0;

    // O(1) index map for _page.Strokes so eraser swap-remove NEVER executes O(n) List.IndexOf!
    private readonly Dictionary<StrokeItem, int> _strokeIndexMap = new();

    // Retained 1:1 visual map + Spatial Tile GPU BitmapCache (1024x1024 world tiles, hard VRAM cap!)
    // + tiny uncached Hot-Tail buffer (<=16 recent strokes) for 0.03ms pen-up commits + Spatial Hash Grid!
    private readonly Dictionary<StrokeItem, Visual> _strokeVisualMap = new();
    private readonly Dictionary<StrokeItem, StrokeGpuBucket> _strokeBucketMap = new();
    private readonly Dictionary<long, StrokeGpuBucket> _spatialTileBuckets = new();
    private readonly List<StrokeGpuBucket> _gpuBuckets = new();
    private StrokeGpuBucket? _hotTailBucket;
    private readonly Queue<StrokeGpuBucket> _pendingScaleRefreshQueue = new();
    private bool _staggeredScaleRefreshScheduled;
    private readonly HashSet<StrokeGpuBucket> _eraserDemotedBuckets = new();
    private System.Windows.Threading.DispatcherTimer? _eraserRecacheTimer;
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
    public long LastActivityTicks { get; private set; }
    private volatile int _liveStrokeCount;
    public bool IsActivelyWriting => _liveStrokeCount > 0;

    private void MarkCanvasActive()
    {
        LastActivityTicks = Stopwatch.GetTimestamp();
        HighResFramePacer.PulseActivityBoost();
    }
    public bool IsDirect2DBackendActive => _d2dBackendActive && _d2dRenderer != null && _d2dRenderer.IsReady;
    public string ActiveInkBackendLabel => IsDirect2DBackendActive
        ? $"Direct2D 1.1 GPU ({_d2dRenderer!.PixelWidth}×{_d2dRenderer.PixelHeight}px / ~{_d2dRenderer.EstimatedVramMb:0.0}MB)"
        : "WPF 512px 空间瓦片";
    public bool IsCommittedGpuCacheActive => IsDirect2DBackendActive || _activeCachedBuckets > 0;
    public int ActiveGpuBucketCount => IsDirect2DBackendActive ? 1 : _activeCachedBuckets;
    public double CommittedCacheScale => _lastBucketCacheScale;
    private static double ActiveSplineStraightFastPathPx = SystemPerformanceProfiler.Current.AutoTuning.SplineStraightFastPathPx;

    public void SetInkRenderBackend(string mode)
    {
        string normalized = string.IsNullOrWhiteSpace(mode) ? "Auto" : mode.Trim();
        bool wantD2D = !normalized.Equals("Wpf", StringComparison.OrdinalIgnoreCase)
            && NativeGpuContext.Instance.HasDirect2D
            && NativeGpuContext.Instance.HasD3DImageBridge
            && !NativeGpuContext.Instance.IsDeviceLost();

        if (normalized.Equals(_inkBackendSetting, StringComparison.OrdinalIgnoreCase) && wantD2D == _d2dBackendActive)
            return;

        _inkBackendSetting = normalized;
        if (wantD2D)
        {
            _d2dRenderer ??= new NativeD2DBoardRenderer();
            _d2dBackendActive = true;
            ClearWpfCommittedVisualsOnly();
            _d2dLastZoom = _page.Zoom;
            _dirtyCommittedSync = true;
            ScheduleRender();
        }
        else
        {
            DisableD2DBackendAndFallbackToWpf();
        }
    }

    private void DisableD2DBackendAndFallbackToWpf()
    {
        _d2dZoomRebuildTimer?.Stop();
        _d2dBackendActive = false;
        _d2dBoundImage = null;
        _d2dBoundWidth = 0;
        _d2dBoundHeight = 0;
        using (DrawingContext dc = _d2dCommittedVisual.RenderOpen()) { }
        _d2dRenderer?.Dispose();
        _d2dRenderer = null;
        _dirtyCommittedSync = true;
        ScheduleRender();
    }

    public void DisposeGpuResources()
    {
        _d2dZoomRebuildTimer?.Stop();
        _d2dBackendActive = false;
        _d2dBoundImage = null;
        using (DrawingContext dc = _d2dCommittedVisual.RenderOpen()) { }
        _d2dRenderer?.Dispose();
        _d2dRenderer = null;
    }

    private void RebuildStrokeIndexMap()
    {
        _strokeIndexMap.Clear();
        var strokes = _page.Strokes;
        for (int i = 0; i < strokes.Count; i++)
        {
            _strokeIndexMap[strokes[i]] = i;
        }
    }

    private void AddPageStrokeO1(StrokeItem s)
    {
        int idx = _page.Strokes.Count;
        _page.Strokes.Add(s);
        _strokeIndexMap[s] = idx;
    }

    private bool RemovePageStrokeO1(StrokeItem s)
    {
        if (!_strokeIndexMap.TryGetValue(s, out int idx)
            || idx < 0
            || idx >= _page.Strokes.Count
            || !ReferenceEquals(_page.Strokes[idx], s))
        {
            RebuildStrokeIndexMap();
            if (!_strokeIndexMap.TryGetValue(s, out idx)) return false;
        }
        int lastIdx = _page.Strokes.Count - 1;
        if (idx != lastIdx)
        {
            var moved = _page.Strokes[lastIdx];
            _page.Strokes[idx] = moved;
            _strokeIndexMap[moved] = idx;
        }
        _page.Strokes.RemoveAt(lastIdx);
        _strokeIndexMap.Remove(s);
        _page.MarkStructuralMutation();
        return true;
    }

    private double ComputeD2DRebuildStepBudgetMs()
    {
        double hz = SystemPerformanceProfiler.ActiveDisplay.ExactHz;
        if (hz >= 120.0) return 2.5;
        if (hz >= 75.0) return 3.2;
        if (hz <= 35.0) return 6.0;
        return 4.0;
    }

    private bool EnsureD2DSurfaceReady()
    {
        if (!_d2dBackendActive || _d2dRenderer == null) return false;
        if (ActualWidth < 16 || ActualHeight < 16) return false;
        double dpiScale = _cachedDpiScale > 0.5 ? _cachedDpiScale : 1.0;

        if (!_d2dRenderer.EnsureSurface(ActualWidth, ActualHeight, dpiScale, _tuning))
        {
            OhiBoardDebugLogger.Log("D2D", "Direct2D surface unavailable -> seamless fallback to WPF spatial tiles.");
            DisableD2DBackendAndFallbackToWpf();
            return false;
        }

        var img = _d2dRenderer.ImageSource;
        if (img != null && (!ReferenceEquals(img, _d2dBoundImage) || Math.Abs(_d2dBoundWidth - ActualWidth) > 0.5 || Math.Abs(_d2dBoundHeight - ActualHeight) > 0.5))
        {
            using (DrawingContext dc = _d2dCommittedVisual.RenderOpen())
            {
                dc.DrawImage(img, new Rect(0, 0, ActualWidth, ActualHeight));
            }
            _d2dBoundImage = img;
            _d2dBoundWidth = ActualWidth;
            _d2dBoundHeight = ActualHeight;
        }
        return true;
    }

    private void ScheduleD2DZoomRebuild()
    {
        if (_d2dZoomRebuildTimer == null)
        {
            _d2dZoomRebuildTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            _d2dZoomRebuildTimer.Tick += (_, _) =>
            {
                _d2dZoomRebuildTimer.Stop();
                if (!IsDirect2DBackendActive) return;
                if (EnsureD2DSurfaceReady())
                {
                    _d2dLastZoom = _page.Zoom;
                    // Double-buffered time-budgeted progressive rebuild into _scratchBitmap (0 extra VRAM!):
                    // Keeps existing complete zoomed visual on screen until atomic swap -> ZERO blanking, ZERO spikes!
                    _d2dRenderer!.RebuildViewport(
                        _spatialIndex,
                        _page.Strokes,
                        _page.OffsetX,
                        _page.OffsetY,
                        _page.Zoom,
                        allowProgressive: true,
                        keepCurrentVisualWhileRebuilding: true,
                        stepBudgetMs: ComputeD2DRebuildStepBudgetMs());
                    ScheduleD2DProgressivePump();
                }
            };
        }
        _d2dZoomRebuildTimer.Stop();
        _d2dZoomRebuildTimer.Start();
    }

    private void ScheduleD2DProgressivePump()
    {
        if (_d2dProgressivePumpScheduled || _d2dRenderer == null || !_d2dRenderer.HasPendingProgressiveRebuild) return;
        _d2dProgressivePumpScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _d2dProgressivePumpScheduled = false;
            if (!IsDirect2DBackendActive || _d2dRenderer == null || !_d2dRenderer.HasPendingProgressiveRebuild) return;
            if (_d2dRenderer.StepProgressiveRebuild(_spatialIndex, ComputeD2DRebuildStepBudgetMs()))
            {
                ScheduleD2DProgressivePump();
            }
        });
    }

    private void FlushPendingD2DEraseDirtyNow()
    {
        if (_pendingD2DEraseDirtyWorld.IsEmpty) return;
        Rect dirty = _pendingD2DEraseDirtyWorld;
        _pendingD2DEraseDirtyWorld = Rect.Empty;
        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            if (!_d2dRenderer!.InvalidateDirtyWorldRect(dirty, _spatialIndex, _page.OffsetX, _page.OffsetY, _page.Zoom))
            {
                _d2dRenderer.RebuildViewport(_spatialIndex, _page.Strokes, _page.OffsetX, _page.OffsetY, _page.Zoom, allowProgressive: true, keepCurrentVisualWhileRebuilding: true, stepBudgetMs: ComputeD2DRebuildStepBudgetMs());
                ScheduleD2DProgressivePump();
            }
        }
    }

    private double GetEffectiveTileDimCap() => _tuning.EffectiveTier switch
    {
        PerformanceTier.UltraLight => 768.0,
        PerformanceTier.Balanced => 896.0,
        _ => MaxSingleTileCacheDimPx
    };

    private double EstimateBucketMemoryMb(StrokeGpuBucket b)
    {
        if (!b.CacheActive || b.UnionBounds.IsEmpty) return 0;
        double s = Math.Max(0.25, b.Cache.RenderAtScale);
        double dimCap = Math.Min(_tuning.CommittedCacheMaxDimPx, GetEffectiveTileDimCap());
        double w = Math.Min(dimCap, Math.Max(1.0, b.UnionBounds.Width * s));
        double h = Math.Min(dimCap, Math.Max(1.0, b.UnionBounds.Height * s));
        return (w * h * 4.0) / (1024.0 * 1024.0);
    }

    public double EstimateGpuCacheMemoryMb()
    {
        if (IsDirect2DBackendActive) return _d2dRenderer!.EstimatedVramMb;
        double totalMb = 0;
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            totalMb += EstimateBucketMemoryMb(_gpuBuckets[i]);
        }
        return totalMb;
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
        if (_d2dBackendActive)
        {
            int prevW = _d2dRenderer?.PixelWidth ?? 0;
            int prevH = _d2dRenderer?.PixelHeight ?? 0;
            if (EnsureD2DSurfaceReady() && (_d2dRenderer!.PixelWidth != prevW || _d2dRenderer.PixelHeight != prevH))
            {
                _dirtyCommittedSync = true;
                ScheduleRender();
            }
        }
        else
        {
            UpdateCommittedLayerCacheMode();
        }
    }

    // Chunked live stroke state: 1 DrawingVisual for normal strokes (zero MIL node spam!), O(1) bounded <=44pt tail for medium/huge strokes!
    private sealed class LiveStrokeState
    {
        public readonly StrokeItem Stroke;
        public readonly ContainerVisual Container = new();
        public readonly DrawingVisual ActiveTailVisual = new();
        public readonly bool SingleVisualOnly;
        public int CommittedChunkEndIndex;
        public int D2DStreamedEndIndex;
        public bool D2DStreamedContinuous = true;
        public double D2DStreamedOffsetX;
        public double D2DStreamedOffsetY;
        public double D2DStreamedZoom = 1.0;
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
            ClearWpfCommittedVisualsOnly();
            _spatialIndex.Clear();
            _d2dZoomRebuildTimer?.Stop();
            _d2dRenderer?.CancelProgressiveRebuild();
            _pendingD2DEraseDirtyWorld = Rect.Empty;
            UpdateWorldTransformNow();
            RedrawAll();
            ViewportChanged?.Invoke();
            DocumentChanged?.Invoke();
        }
    }

    public BoardImageItem? SelectedImage => _selectedImage;

    public InfiniteBoardCanvas()
    {
        _belowInkWorldLayer.Transform = _worldTransform;
        _belowInkWorldLayer.Children.Add(_imagesVisual);

        _worldLayer.Transform = _worldTransform;
        _worldLayer.Children.Add(_committedStrokesLayer);
        _worldLayer.Children.Add(_liveSegmentsLayer);
        _worldLayer.Children.Add(_topImagesVisual);

        _visuals = new VisualCollection(this)
        {
            _backgroundVisual,
            _belowInkWorldLayer,
            _d2dCommittedVisual,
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

        Loaded += (_, _) =>
        {
            try { _cachedDpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
        };
        SizeChanged += (_, _) =>
        {
            try { _cachedDpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
            _dirtyBg = true;
            _dirtyOverlay = true;
            if (_d2dBackendActive) _dirtyCommittedSync = true;
            ScheduleRender();
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedDpiScale = newDpi.DpiScaleX > 0.5 ? newDpi.DpiScaleX : 1.0;
        if (_d2dBackendActive)
        {
            _dirtyCommittedSync = true;
            ScheduleRender();
        }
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
        MarkCanvasActive();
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
        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            FlushPendingD2DEraseDirtyNow();
            if (_d2dRenderer!.IsZoomSynced(_page.Zoom))
            {
                _d2dRenderer.PanTo(_page.OffsetX, _page.OffsetY, _page.Zoom, _spatialIndex, _page.Strokes);
            }
            else
            {
                _d2dLastZoom = _page.Zoom;
                _d2dRenderer.PreviewTransform(_page.OffsetX, _page.OffsetY, _page.Zoom, _spatialIndex);
                ScheduleD2DZoomRebuild();
            }
        }
        else
        {
            ScheduleCommittedCacheScaleRefresh();
        }
        ViewportChanged?.Invoke();
    }

    private void ScheduleCommittedCacheScaleRefresh()
    {
        if (_gpuBuckets.Count == 0) return;

        // Fast skip during pure panning when all spatial tiles are already cached and zoom hasn't meaningfully changed!
        double desired = Math.Clamp(_page.Zoom, 0.5, Math.Min(_tuning.CommittedCacheMaxScale, 1.5));
        bool zoomChanged = Math.Abs(desired - _lastBucketCacheScale) / Math.Max(0.1, _lastBucketCacheScale) >= 0.22;
        if (!zoomChanged && _activeCachedBuckets >= _gpuBuckets.Count) return;

        if (_cacheScaleDebounceTimer == null)
        {
            _cacheScaleDebounceTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(_tuning.CommittedCacheDebounceMs)
            };
            _cacheScaleDebounceTimer.Tick += (_, _) =>
            {
                _cacheScaleDebounceTimer.Stop();
                BeginStaggeredCommittedCacheRefresh();
            };
        }
        _cacheScaleDebounceTimer.Stop();
        _cacheScaleDebounceTimer.Start();
    }

    private void BeginStaggeredCommittedCacheRefresh()
    {
        if (!_tuning.EnableInkGpuCache || _gpuBuckets.Count == 0) return;
        Rect visibleWorld = GetExpandedVisibleWorldRect();
        _pendingScaleRefreshQueue.Clear();

        // Queue visible tiles FIRST, then off-screen tiles (only cached if spare VRAM budget remains)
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
        if (_staggeredScaleRefreshScheduled || _pendingScaleRefreshQueue.Count == 0) return;
        _staggeredScaleRefreshScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            _staggeredScaleRefreshScheduled = false;
            if (_pendingScaleRefreshQueue.Count == 0) return;
            Rect visibleWorld = GetExpandedVisibleWorldRect();
            double budgetSoftMb = Math.Max(32.0, _tuning.GpuCacheVramBudgetMb) * 0.85;
            // Refresh at most 1 dense spatial tile per frame so even Intel UHD iGPUs NEVER drop frames after zoom!
            int processed = 0;
            while (_pendingScaleRefreshQueue.Count > 0 && processed < 1)
            {
                var b = _pendingScaleRefreshQueue.Dequeue();
                if (b.Strokes.Count == 0 || b.IsHotTail) continue;
                bool isVisible = b.UnionBounds.IsEmpty || b.UnionBounds.IntersectsWith(visibleWorld);
                // Pre-cache adjacent off-screen tiles ONLY if total VRAM stays safely under budgetSoftMb
                if (!isVisible && !b.CacheActive && EstimateGpuCacheMemoryMb() >= budgetSoftMb)
                    continue;
                UpdateSingleBucketCacheMode(b, visibleWorld, allowOffscreenPreCache: true);
                processed++;
            }
            EnforceGpuCacheVramBudget(visibleWorld);
            if (_pendingScaleRefreshQueue.Count > 0)
            {
                PumpStaggeredScaleRefresh();
            }
        });
    }

    private double ComputeSafeBucketCacheScale(StrokeGpuBucket bucket)
    {
        double target = Math.Clamp(_page.Zoom, 0.5, Math.Min(_tuning.CommittedCacheMaxScale, 1.5));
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
            double maxTex = Math.Min(_tuning.CommittedCacheMaxDimPx, GetEffectiveTileDimCap());
            // Tier-adaptive single-tile cap: 1024px (UltraLight=4MB) / 1280px (iGPU=6MB) / 1536px (dGPU=9MB)
            if (maxDim * target > maxTex && maxDim > 1.0)
            {
                target = Math.Clamp(maxTex / maxDim, 0.25, Math.Min(_tuning.CommittedCacheMaxScale, 1.5));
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
        // Inflate 50% around viewport so panning finds neighboring spatial tiles pre-cached in GPU memory
        return new Rect(left - ww * 0.5, top - wh * 0.5, ww * 2.0, wh * 2.0);
    }

    private void UpdateSingleBucketCacheMode(StrokeGpuBucket bucket, Rect? visibleWorldOpt = null, bool allowOffscreenPreCache = false)
    {
        if (bucket.IsHotTail || _eraserDemotedBuckets.Contains(bucket)) return;
        bool isVisible = !visibleWorldOpt.HasValue || bucket.UnionBounds.IsEmpty || bucket.UnionBounds.IntersectsWith(visibleWorldOpt.Value);
        bool shouldCache = _tuning.EnableInkGpuCache && (isVisible || allowOffscreenPreCache) &&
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

    private void UpdateCommittedLayerCacheMode()
    {
        int prevActive = _activeCachedBuckets;
        Rect visibleWorld = GetExpandedVisibleWorldRect();
        double budgetSoftMb = Math.Max(32.0, _tuning.GpuCacheVramBudgetMb) * 0.85;
        double estMb = 0;

        // Pass 1: Cache all visible tiles immediately
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (b.IsHotTail) continue;
            bool visible = b.UnionBounds.IsEmpty || b.UnionBounds.IntersectsWith(visibleWorld);
            if (visible)
            {
                UpdateSingleBucketCacheMode(b, visibleWorld, allowOffscreenPreCache: false);
                estMb += EstimateBucketMemoryMb(b);
            }
        }

        // Pass 2: Pre-cache nearby off-screen spatial tiles ONLY while plenty of VRAM budget remains,
        // so full-board panning hits 100% pre-cached GPU tiles (zero raw vector stutter on iGPU!)
        for (int i = 0; i < _gpuBuckets.Count; i++)
        {
            var b = _gpuBuckets[i];
            if (b.IsHotTail || b.CacheActive) continue;
            if (estMb >= budgetSoftMb) break;
            UpdateSingleBucketCacheMode(b, visibleWorld, allowOffscreenPreCache: true);
            estMb += EstimateBucketMemoryMb(b);
        }

        EnforceGpuCacheVramBudget(visibleWorld);
        if (_activeCachedBuckets != prevActive)
        {
            OhiBoardDebugLogger.LogInk($"GpuTiles active={_activeCachedBuckets}/{_gpuBuckets.Count} strokes={_page.Strokes.Count} scale={_lastBucketCacheScale:0.00} estVram={EstimateGpuCacheMemoryMb():0.0}MB");
        }
    }

    /// <summary>
    /// Phase 4.2 HARD Total VRAM Budget Guard:
    /// Strictly guarantees total GPU BitmapCache memory <= GpuCacheVramBudgetMb on every device (even 8GB iGPU laptops!):
    /// 1) Only evicts farthest off-screen tiles when totalMb exceeds budgetMb (preserving pre-cached tiles when under budget!).
    /// 2) If visible tiles alone still exceed budgetMb, proportionally downscales RenderAtScale.
    /// 3) Final fallback evicts farthest tiles until strictly <= budgetMb.
    /// </summary>
    private void EnforceGpuCacheVramBudget(Rect visibleWorld)
    {
        double budgetMb = Math.Max(32.0, _tuning.GpuCacheVramBudgetMb);
        double totalMb = EstimateGpuCacheMemoryMb();
        if (totalMb <= budgetMb) return;

        double targetMb = budgetMb * 0.82;
        double viewCx = visibleWorld.Left + visibleWorld.Width * 0.5;
        double viewCy = visibleWorld.Top + visibleWorld.Height * 0.5;

        // Pass 1: Evict farthest off-screen cached tiles first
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

        // Pass 2: Proportionally scale down remaining active tiles so ALL visible tiles stay cached under budget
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

        // Pass 3: Hard ceiling fallback — evict farthest tiles until strictly under budgetMb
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

    /// <summary>
    /// Temporarily suspends BitmapCache ONLY on the small 512x512 tile(s) actively being erased.
    /// Prevents WPF MIL from re-allocating &amp; re-rasterizing an offscreen RenderTarget every single frame
    /// while the user drags the eraser, then smoothly re-caches touched tiles 240ms after erasing stops!
    /// </summary>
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

        if (_eraserRecacheTimer == null)
        {
            _eraserRecacheTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(240)
            };
            _eraserRecacheTimer.Tick += (_, _) =>
            {
                _eraserRecacheTimer.Stop();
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
            };
        }
        _eraserRecacheTimer.Stop();
        _eraserRecacheTimer.Start();
    }

    private void RemoveEmptyBucket(StrokeGpuBucket bucket)
    {
        _eraserDemotedBuckets.Remove(bucket);
        if (bucket.CacheActive) _activeCachedBuckets = Math.Max(0, _activeCachedBuckets - 1);
        bucket.Visual.CacheMode = null;
        bucket.CacheActive = false;
        _committedStrokesLayer.Children.Remove(bucket.Visual);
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
            var tile = MountStrokeIntoSpatialTile(s, vis, insertIntoSpatialIndex: false, deferCacheUpdate: true);
            touchedTiles.Add(tile);
        }

        Rect visibleWorld = GetExpandedVisibleWorldRect();
        foreach (var tile in touchedTiles) UpdateSingleBucketCacheMode(tile, visibleWorld);
        EnforceGpuCacheVramBudget(visibleWorld);
    }

    private StrokeGpuBucket MountStrokeIntoSpatialTile(StrokeItem stroke, Visual visual, bool insertIntoSpatialIndex = true, bool deferCacheUpdate = false)
    {
        long key = ComputeSpatialTileKey(stroke);
        if (!_spatialTileBuckets.TryGetValue(key, out var bucket))
        {
            bucket = new StrokeGpuBucket(Math.Max(32, _strokesPerGpuBucket), key, isHotTail: false);
            _spatialTileBuckets[key] = bucket;
            _gpuBuckets.Add(bucket);
            // Insert spatial tiles BEFORE the uncached hot-tail visual so new live ink stays on top
            int insertIdx = (_hotTailBucket != null && _committedStrokesLayer.Children.Count > 0)
                ? _committedStrokesLayer.Children.Count - 1
                : _committedStrokesLayer.Children.Count;
            _committedStrokesLayer.Children.Insert(insertIdx, bucket.Visual);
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
        if (insertIntoSpatialIndex) _spatialIndex.Insert(stroke);

        if (!deferCacheUpdate)
        {
            Rect visibleWorld = GetExpandedVisibleWorldRect();
            UpdateSingleBucketCacheMode(bucket, visibleWorld);
            EnforceGpuCacheVramBudget(visibleWorld);
        }
        return bucket;
    }

    private void MountStrokeIntoLastBucket(StrokeItem stroke, Visual visual)
    {
        // Fast O(1) pen-up path: mount into uncached Hot-Tail (<=16 strokes) so writing NEVER re-rasterizes
        // a dense spatial tile on every pen-up! Flush to spatial tiles every 16 strokes.
        if (_hotTailBucket == null)
        {
            _hotTailBucket = new StrokeGpuBucket(HotTailCapacity, tileKey: 0, isHotTail: true);
            _committedStrokesLayer.Children.Add(_hotTailBucket.Visual);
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
        _spatialIndex.Insert(stroke);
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
            _pendingD2DEraseDirtyWorld = Rect.Empty;
            SyncCommittedVisualsWithPage();
        }
        else if (!_pendingD2DEraseDirtyWorld.IsEmpty)
        {
            FlushPendingD2DEraseDirtyNow();
        }
        if (_dirtyLive)
        {
            _dirtyLive = false;
            FlushLiveStrokes();
        }
        if (_d2dBackendActive && _d2dRenderer != null && _d2dRenderer.HasPendingPresent)
        {
            _d2dRenderer.FlushPendingPresent();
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

    // Smooth time-driven inertial mouse-wheel zoom (runs at native 30–240Hz+ VSync; unsubscribes immediately when settled -> 0 idle cost!)
    private bool _smoothZoomActive;
    private double _smoothZoomTarget = 1.0;
    private Point _smoothZoomAnchor;
    private long _smoothZoomLastTicks;

    public void ZoomBy(double factor, Point? screenAnchor = null)
    {
        StopSmoothZoom();
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        Point worldBefore = ScreenToWorld(anchor);
        double newZoom = Math.Clamp(_page.Zoom * factor, 0.15, 10.0);
        _page.Zoom = newZoom;
        _page.OffsetX = anchor.X - worldBefore.X * newZoom;
        _page.OffsetY = anchor.Y - worldBefore.Y * newZoom;
        OnViewportTransformChanged();
    }

    public void ZoomBySmooth(double factor, Point? screenAnchor = null)
    {
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        double baseZoom = _smoothZoomActive ? _smoothZoomTarget : _page.Zoom;
        _smoothZoomTarget = Math.Clamp(baseZoom * factor, 0.15, 10.0);
        _smoothZoomAnchor = anchor;
        MarkCanvasActive();

        if (!_smoothZoomActive)
        {
            _smoothZoomActive = true;
            _smoothZoomLastTicks = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnSmoothZoomRendering;
        }
    }

    private void StopSmoothZoom()
    {
        if (!_smoothZoomActive) return;
        _smoothZoomActive = false;
        CompositionTarget.Rendering -= OnSmoothZoomRendering;
    }

    private void OnSmoothZoomRendering(object? sender, EventArgs e)
    {
        if (!_smoothZoomActive) return;
        long now = Stopwatch.GetTimestamp();
        double dt = Math.Clamp((now - _smoothZoomLastTicks) / (double)Stopwatch.Frequency, 0.001, 0.050);
        _smoothZoomLastTicks = now;

        double diffRatio = Math.Abs(_smoothZoomTarget - _page.Zoom) / Math.Max(0.05, _page.Zoom);
        double nextZoom;
        if (diffRatio < 0.0015)
        {
            nextZoom = _smoothZoomTarget;
            StopSmoothZoom();
        }
        else
        {
            // Time-driven exponential ease-out: consistent ~140ms feel across 30Hz, 60Hz, 120Hz, 144Hz & 240Hz!
            double alpha = 1.0 - Math.Exp(-24.0 * dt);
            nextZoom = _page.Zoom + (_smoothZoomTarget - _page.Zoom) * alpha;
        }

        Point worldBefore = ScreenToWorld(_smoothZoomAnchor);
        _page.Zoom = nextZoom;
        _page.OffsetX = _smoothZoomAnchor.X - worldBefore.X * nextZoom;
        _page.OffsetY = _smoothZoomAnchor.Y - worldBefore.Y * nextZoom;
        OnViewportTransformChanged();
    }

    // Real foreground stress-test driver hooks (drives the exact production ink/eraser/GPU bucket pipeline on screen!)
    private StrokeItem? _testLiveStroke;
    private Point _testLastScreen;
    private Point _testLastAccepted;
    private MicroStabilizer _testStabilizer;
    private long _testLastTicks;
    private EraseSession? _testEraseSession;

    public void TestBeginStroke(Point screenPt, Color color, BrushStyle brush, double thickness)
        => TestBeginToolStroke(BoardTool.Pen, screenPt, color, brush, thickness);

    public void TestBeginToolStroke(BoardTool tool, Point screenPt, Color color, BrushStyle brush, double thickness)
    {
        CurrentTool = tool;
        if (tool == BoardTool.Highlighter)
        {
            HighlighterColor = color;
            HighlighterThickness = thickness;
        }
        else
        {
            PenColor = color;
            PenBrush = brush;
            PenThickness = thickness;
        }
        _testLastScreen = screenPt;
        _testLastAccepted = screenPt;
        _testStabilizer.Reset(screenPt);
        _testLastTicks = Stopwatch.GetTimestamp();
        _testLiveStroke = CreateStrokeAt(ScreenToWorld(screenPt), null);
        StartLiveStroke(_testLiveStroke);
    }

    public void TestTransformAllImages(double dx, double dy, double deltaRotDeg, double scaleFactor, bool toggleLayer)
    {
        for (int i = 0; i < _page.Images.Count; i++)
        {
            var img = _page.Images[i];
            img.X += dx;
            img.Y += dy;
            img.RotationDegrees = ((img.RotationDegrees + deltaRotDeg) % 360.0 + 360.0) % 360.0;
            if (Math.Abs(scaleFactor - 1.0) > 0.001)
            {
                double cx = img.X + img.Width * 0.5;
                double cy = img.Y + img.Height * 0.5;
                img.Width = Math.Clamp(img.Width * scaleFactor, 90, 900);
                img.Height = Math.Clamp(img.Height * scaleFactor, 60, 600);
                img.X = cx - img.Width * 0.5;
                img.Y = cy - img.Height * 0.5;
            }
            if (toggleLayer) img.IsAboveStrokes = !img.IsAboveStrokes;
        }
        _dirtyImages = true;
        _dirtyOverlay = true;
        MarkCanvasActive();
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void TestMoveStroke(Point screenPt)
    {
        if (_testLiveStroke == null) return;
        _testLastScreen = screenPt;
        if (AppendStrokePoint(_testLiveStroke, screenPt, ref _testStabilizer, ref _testLastAccepted, ref _testLastTicks, null))
        {
            MarkLiveStrokeDirty(_testLiveStroke);
        }
    }

    public void TestSetForcedD2DSurfaceSize(int pixelWidth, int pixelHeight)
    {
        _d2dRenderer ??= new NativeD2DBoardRenderer();
        _d2dRenderer.ForcedPixelWidth = pixelWidth;
        _d2dRenderer.ForcedPixelHeight = pixelHeight;
        if (_d2dBackendActive)
        {
            _dirtyCommittedSync = true;
            ScheduleRender();
        }
    }

    public int TestCurrentLivePointCount => _testLiveStroke?.Points.Count ?? 0;

    public void TestForceLiveFlushNow()
    {
        _dirtyLive = false;
        FlushLiveStrokes();
        _lastLiveFlushTicks = Stopwatch.GetTimestamp();
    }

    public void TestCancelStroke()
    {
        if (_testLiveStroke == null) return;
        CancelLiveStroke(_testLiveStroke);
        _testLiveStroke = null;
    }

    public void TestFlushRenderNow()
    {
        FlushDirtyVisuals();
    }

    public void TestEndStroke()
    {
        if (_testLiveStroke == null) return;
        FlushFinalStrokePoint(_testLiveStroke, _testLastScreen, _testLastAccepted);
        FinalizeStroke(_testLiveStroke);
        _testLiveStroke = null;
    }

    public void TestPalmEraseStep(Point screenPt, double radiusPx, bool isStart, bool isEnd)
    {
        if (isStart || _testEraseSession == null) _testEraseSession = new EraseSession();
        _eraserIndicatorScreen = screenPt;
        _eraserIndicatorRadiusPx = radiusPx;
        _eraserIndicatorIsPalm = true;
        EraseAtScreenPoint(screenPt, radiusPx, _testEraseSession);
        RedrawOverlay();
        if (isEnd)
        {
            if (_testEraseSession.HasChanges)
            {
                _page.PushUndo(new ReplaceStrokesAction(_testEraseSession.OriginalRemoved.ToList(), _testEraseSession.CreatedFragments.ToList()));
                DocumentChanged?.Invoke();
            }
            _testEraseSession = null;
            _eraserIndicatorScreen = null;
            _eraserIndicatorIsPalm = false;
            RedrawOverlay();
        }
    }

    public void TestBulkMountStrokes(IReadOnlyList<StrokeItem> strokes)
    {
        for (int i = 0; i < strokes.Count; i++) AddPageStrokeO1(strokes[i]);
        _page.MarkStructuralMutation();
        SyncCommittedVisualsWithPage();
    }

    public void TestPanBy(double dx, double dy)
    {
        _page.OffsetX += dx;
        _page.OffsetY += dy;
        OnViewportTransformChanged();
    }

    public void TestSelectTool(BoardTool tool)
    {
        CurrentTool = tool;
    }

    public bool TestSelectImageAtIndex(int imageIndex)
    {
        if (imageIndex < 0 || imageIndex >= _page.Images.Count) return false;
        var img = _page.Images[imageIndex];
        Point centerScreen = WorldToScreen(new Point(img.X + img.Width * 0.5, img.Y + img.Height * 0.5));
        CurrentTool = BoardTool.PanSelect;
        BeginSelectOrPanAt(centerScreen);
        return _selectedImage != null;
    }

    public void TestDragSelectionOrPan(Point fromScreen, Point toScreen)
    {
        MoveSelectOrPan(toScreen, fromScreen);
    }

    public void TestBeginSelectOrPan(Point screenPt)
    {
        CurrentTool = BoardTool.PanSelect;
        BeginSelectOrPanAt(screenPt);
    }

    public void TestEndSelectOrPan()
    {
        FinishImageDragIfNeeded();
    }

    public void TestToggleSelectedImageLayer()
    {
        if (_selectedImage != null) ToggleSelectedImageLayer();
    }

    public void TestRotateSelectedImage(double deltaDeg)
    {
        if (_selectedImage != null) RotateSelectedImage(deltaDeg);
    }

    public void TestClearSelection()
    {
        if (_selectedImage != null)
        {
            _selectedImage = null;
            _dirtyOverlay = true;
            ScheduleRender();
        }
    }

    public BoardImageItem? TestSelectedImage => _selectedImage;

    public void TestStopAll()
    {
        _testLiveStroke = null;
        _testEraseSession = null;
        CancelAllActiveInputs();
        RedrawOverlay();
    }

    private bool TryApplyIncrementalUndoRedoVisuals(IBoardUndoAction act, bool isUndo)
    {
        IReadOnlyList<StrokeItem>? toRemove = null;
        IReadOnlyList<StrokeItem>? toAdd = null;

        if (act is AddStrokeAction addAct)
        {
            if (isUndo) toRemove = [addAct.Stroke];
            else toAdd = [addAct.Stroke];
        }
        else if (act is RemoveStrokesAction remAct)
        {
            if (isUndo) toAdd = remAct.Removed;
            else toRemove = remAct.Removed;
        }
        else if (act is ReplaceStrokesAction repAct)
        {
            toRemove = isUndo ? repAct.Added : repAct.Removed;
            toAdd = isUndo ? repAct.Removed : repAct.Added;
        }
        else
        {
            return false;
        }

        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            FlushPendingD2DEraseDirtyNow();
            Rect dirtyWorld = Rect.Empty;
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                {
                    var s = toRemove[i];
                    _spatialIndex.Remove(s);
                    if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
                    if (!s.Bounds.IsEmpty)
                    {
                        var r = s.Bounds;
                        r.Inflate(s.BaseThickness * 1.4 + 6.0, s.BaseThickness * 1.4 + 6.0);
                        dirtyWorld = dirtyWorld.IsEmpty ? r : Rect.Union(dirtyWorld, r);
                    }
                }
            }
            if (toAdd != null)
            {
                for (int i = 0; i < toAdd.Count; i++)
                {
                    var s = toAdd[i];
                    if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
                    if (s.RenderOrder == 0) s.RenderOrder = ++_renderOrderCounter;
                    _spatialIndex.Insert(s);
                    if (!s.Bounds.IsEmpty)
                    {
                        var r = s.Bounds;
                        r.Inflate(s.BaseThickness * 1.4 + 6.0, s.BaseThickness * 1.4 + 6.0);
                        dirtyWorld = dirtyWorld.IsEmpty ? r : Rect.Union(dirtyWorld, r);
                    }
                }
            }

            // Single-stroke Redo fast path -> O(1) GPU AppendStroke
            if ((toRemove == null || toRemove.Count == 0) && toAdd != null && toAdd.Count == 1)
            {
                if (_d2dRenderer!.AppendStroke(toAdd[0], _page.OffsetX, _page.OffsetY, _page.Zoom, deferPresent: true))
                    return true;
            }
            if (!dirtyWorld.IsEmpty)
            {
                if (!_d2dRenderer!.InvalidateDirtyWorldRect(dirtyWorld, _spatialIndex, _page.OffsetX, _page.OffsetY, _page.Zoom))
                    _d2dRenderer.RebuildViewport(_spatialIndex, _page.Strokes, _page.OffsetX, _page.OffsetY, _page.Zoom);
            }
            return true;
        }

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
                    _spatialIndex.Remove(s);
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
                s.CachedGeometry ??= BuildStrokeGeometry(s);
                var dv = CreateCommittedStrokeVisual(s);
                var tile = MountStrokeIntoSpatialTile(s, dv, insertIntoSpatialIndex: true, deferCacheUpdate: true);
                touchedBuckets.Add(tile);
            }
        }

        Rect visibleWorld = GetExpandedVisibleWorldRect();
        foreach (var b in touchedBuckets)
        {
            if (b.Strokes.Count == 0) RemoveEmptyBucket(b);
            else UpdateSingleBucketCacheMode(b, visibleWorld);
        }
        EnforceGpuCacheVramBudget(visibleWorld);
        return true;
    }

    public void Undo()
    {
        if (_page.UndoStack.Count == 0) return;
        var act = _page.UndoStack.Pop();
        act.Undo(_page);
        _page.MarkStructuralMutation();
        RebuildStrokeIndexMap();
        _page.RedoStack.Push(act);
        if (_selectedImage != null && !_page.Images.Contains(_selectedImage))
            _selectedImage = null;
        if (!TryApplyIncrementalUndoRedoVisuals(act, isUndo: true))
        {
            _dirtyCommittedSync = true;
        }
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void Redo()
    {
        if (_page.RedoStack.Count == 0) return;
        var act = _page.RedoStack.Pop();
        act.Redo(_page);
        _page.MarkStructuralMutation();
        RebuildStrokeIndexMap();
        _page.UndoStack.Push(act);
        if (!TryApplyIncrementalUndoRedoVisuals(act, isUndo: false))
        {
            _dirtyCommittedSync = true;
        }
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        DocumentChanged?.Invoke();
    }

    public void ClearPage()
    {
        if (_page.Strokes.Count == 0 && _page.Images.Count == 0) return;
        var action = new ClearPageAction(_page.Strokes, _page.Images);
        _page.Strokes.Clear();
        _strokeIndexMap.Clear();
        _page.Images.Clear();
        _page.MarkStructuralMutation();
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
        stroke.EnsureBoundsReady();
        stroke.GetOrCreateSnapshotChunks();
        if (stroke.RenderOrder == 0) stroke.RenderOrder = ++_renderOrderCounter;
        AddPageStrokeO1(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));

        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            _spatialIndex.Insert(stroke);
            if (_d2dRenderer!.AppendStroke(stroke, _page.OffsetX, _page.OffsetY, _page.Zoom, deferPresent: true))
                ScheduleRender();
            else
                _d2dRenderer.RebuildViewport(_spatialIndex, _page.Strokes, _page.OffsetX, _page.OffsetY, _page.Zoom);
        }
        else
        {
            stroke.CachedGeometry = BuildStrokeGeometry(stroke);
            var committedDv = CreateCommittedStrokeVisual(stroke);
            MountStrokeIntoLastBucket(stroke, committedDv);
        }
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
        StopSmoothZoom();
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

    private void ClearWpfCommittedVisualsOnly()
    {
        _eraserRecacheTimer?.Stop();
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
        }
        _gpuBuckets.Clear();
        if (_hotTailBucket != null)
        {
            _hotTailBucket.Visual.CacheMode = null;
            _hotTailBucket.Visual.Children.Clear();
            _hotTailBucket.Strokes.Clear();
            _hotTailBucket = null;
        }
        _committedStrokesLayer.Children.Clear();
        _activeCachedBuckets = 0;
    }

    private void ClearCommittedStrokeVisuals()
    {
        ClearWpfCommittedVisualsOnly();
        _spatialIndex.Clear();
        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            _d2dZoomRebuildTimer?.Stop();
            _d2dLastZoom = _page.Zoom;
            _d2dRenderer!.ClearAll(_page.OffsetX, _page.OffsetY, _page.Zoom);
        }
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
        RebuildStrokeIndexMap();
        if (_d2dBackendActive && EnsureD2DSurfaceReady())
        {
            _d2dZoomRebuildTimer?.Stop();
            _d2dRenderer?.CancelProgressiveRebuild();
            _pendingD2DEraseDirtyWorld = Rect.Empty;
            // Direct2D 1.1 GPU path: ZERO WPF DrawingVisuals & ZERO StreamGeometries needed for committed strokes!
            for (int i = 0; i < _page.Strokes.Count; i++)
            {
                var s = _page.Strokes[i];
                if (s.Bounds.IsEmpty && s.Points.Count > 0) s.RecomputeBounds();
                if (s.RenderOrder == 0) s.RenderOrder = ++_renderOrderCounter;
            }
            _spatialIndex.Rebuild(_page.Strokes);
            _d2dLastZoom = _page.Zoom;
            if (!_d2dRenderer!.RebuildViewport(_spatialIndex, _page.Strokes, _page.OffsetX, _page.OffsetY, _page.Zoom, allowProgressive: false))
            {
                DisableD2DBackendAndFallbackToWpf();
            }
            return;
        }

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
                    RemoveEmptyBucket(_gpuBuckets[b]);
                }
            }
            if (_hotTailBucket != null && _hotTailBucket.Strokes.Count == 0)
            {
                RemoveEmptyBucket(_hotTailBucket);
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

        // Mount any missing strokes directly into localized 1024x1024 Spatial Tile GPU buckets (deferred single VRAM budget pass!)
        for (int i = 0; i < _page.Strokes.Count; i++)
        {
            var s = _page.Strokes[i];
            if (!_strokeVisualMap.ContainsKey(s))
            {
                var dv = CreateCommittedStrokeVisual(s);
                MountStrokeIntoSpatialTile(s, dv, insertIntoSpatialIndex: true, deferCacheUpdate: true);
            }
        }

        UpdateCommittedLayerCacheMode();
    }

    private void StartLiveStroke(StrokeItem stroke)
    {
        bool isShape = stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse;
        // Shapes & translucent Highlighter/alpha strokes stay in 1 unified visual for zero seam artifacts
        bool singleOnly = isShape || stroke.IsHighlighter || stroke.Color.A < 250;
        var state = new LiveStrokeState(stroke, singleOnly);
        _liveStates[stroke] = state;
        _liveStrokeCount = _liveStates.Count;
        MarkCanvasActive();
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

    /// <summary>
    /// Detaches live stroke visuals on NORMAL pen-up without triggering cancel cleanup or full-page rebuild.
    /// </summary>
    private LiveStrokeState? DetachLiveStrokeForCommit(StrokeItem stroke)
    {
        if (!_liveStates.TryGetValue(stroke, out var state)) return null;
        _liveSegmentsLayer.Children.Remove(state.Container);
        _liveStates.Remove(stroke);
        _liveStrokeCount = _liveStates.Count;
        return state;
    }

    private void CancelLiveStroke(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            _liveSegmentsLayer.Children.Remove(state.Container);
            _liveStates.Remove(stroke);
            _liveStrokeCount = _liveStates.Count;
            if (state.D2DStreamedEndIndex > 0 && IsDirect2DBackendActive)
            {
                // True cancel: erase only the streamed stroke's dirty rect when viewport matches (O(1), 0 full rebuilds!),
                // falling back to full resync only if viewport drifted mid-stroke.
                stroke.EnsureBoundsReady();
                bool cleanedLocal = false;
                if (!stroke.Bounds.IsEmpty && _d2dRenderer != null)
                {
                    var r = stroke.Bounds;
                    r.Inflate(stroke.BaseThickness * 1.6 + 8.0, stroke.BaseThickness * 1.6 + 8.0);
                    cleanedLocal = _d2dRenderer.InvalidateDirtyWorldRect(r, _spatialIndex, _page.OffsetX, _page.OffsetY, _page.Zoom);
                }
                if (!cleanedLocal)
                {
                    _dirtyCommittedSync = true;
                }
                ScheduleRender();
            }
        }
    }

    private void MarkLiveStrokeDirty(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            state.Dirty = true;
            MarkCanvasActive();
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

            // Chunk completed sections: in Direct2D GPU mode, stream completed chunks directly to GPU VRAM
            // ONLY while continuous on the same baked viewport, always leaving >=9 pts unstreamed for exit taper!
            bool streamToD2D = IsDirect2DBackendActive && _d2dRenderer != null && state.D2DStreamedContinuous
                && (state.D2DStreamedEndIndex == 0 ||
                    (Math.Abs(state.D2DStreamedOffsetX - _page.OffsetX) <= 0.5 &&
                     Math.Abs(state.D2DStreamedOffsetY - _page.OffsetY) <= 0.5 &&
                     Math.Abs(state.D2DStreamedZoom - _page.Zoom) < 1e-4));
            bool d2dChunkAppended = false;
            while (total - state.CommittedChunkEndIndex > LiveChunkSize + 8)
            {
                int chunkStart = state.CommittedChunkEndIndex;
                int chunkEnd = chunkStart + LiveChunkSize;
                if (streamToD2D && chunkStart == state.D2DStreamedEndIndex
                    && _d2dRenderer!.AppendStrokeRange(s, chunkStart, chunkEnd, _page.OffsetX, _page.OffsetY, _page.Zoom, deferPresent: true))
                {
                    if (state.D2DStreamedEndIndex == 0)
                    {
                        state.D2DStreamedOffsetX = _page.OffsetX;
                        state.D2DStreamedOffsetY = _page.OffsetY;
                        state.D2DStreamedZoom = _page.Zoom;
                    }
                    state.D2DStreamedEndIndex = chunkEnd;
                    state.CommittedChunkEndIndex = chunkEnd;
                    d2dChunkAppended = true;
                }
                else
                {
                    if (streamToD2D) state.D2DStreamedContinuous = false;
                    var chunkDv = new DrawingVisual();
                    using (DrawingContext dc = chunkDv.RenderOpen())
                    {
                        DrawFreehandRange(dc, s, chunkStart, chunkEnd, capStart: chunkStart == 0, capEnd: false);
                    }
                    int tailIdx = Math.Max(0, state.Container.Children.Count - 1);
                    state.Container.Children.Insert(tailIdx, chunkDv);
                    state.CommittedChunkEndIndex = chunkEnd;
                }
            }
            if (d2dChunkAppended) ScheduleRender();

            using (DrawingContext dc = state.ActiveTailVisual.RenderOpen())
            {
                DrawFreehandRange(dc, s, state.CommittedChunkEndIndex, total - 1,
                    capStart: state.CommittedChunkEndIndex == 0, capEnd: true);
            }
        }

        long t1 = Stopwatch.GetTimestamp();
        LastLiveFlushMs = (t1 - t0) * InvTimestampFreqMs;
        if (OhiBoardPerfMonitor.LightweightSamplingEnabled || OhiBoardPerfMonitor.Enabled)
            OhiBoardPerfMonitor.RecordLiveFlush(LastLiveFlushMs);
        if (OhiBoardDebugLogger.Enabled && OhiBoardDebugLogger.LogInkEvents &&
            (t1 - _lastInkMoveLogTicks >= MinInkMoveLogTicks || LastLiveFlushMs >= 4.0))
        {
            _lastInkMoveLogTicks = t1;
            OhiBoardDebugLogger.LogInk($"LiveFlush active={_liveStates.Count} pts={maxPts} flushMs={LastLiveFlushMs:0.00} sync={_tuning.EnableLowLatencySyncInk}");
        }
    }

    #endregion

}
