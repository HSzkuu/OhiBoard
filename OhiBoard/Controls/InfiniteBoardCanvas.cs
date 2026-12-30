using System.Buffers;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Input;
using OhiBoard.Models;
using OhiBoard.Rendering;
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
public sealed partial class InfiniteBoardCanvas : FrameworkElement, ICanvasInputHost
{
    private const int LiveChunkSize = 36;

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

    // R5/R8 Isolated single active committed-ink backend (Direct3D 11 SwapChain, Direct2D 1.1 GPU, or WPF 512px spatial tiles; never mixed!)
    private readonly RenderBackendContext _renderContext;
    private IBoardRenderBackend _renderBackend;
    private string _inkBackendSetting = "Wpf";
    private int _forcedD2DPixelWidth;
    private int _forcedD2DPixelHeight;
    private double _cachedDpiScale = 1.0;

    internal bool AllowNativeSwapChainHost { get; set; }
    internal event Action<D3D11SwapChainBoardBackend?>? NativeSwapChainBackendChanged;
    internal event Action? NativeCanvasPointerDown;
    private static readonly SolidColorBrush ChromaKeyCutoutBrush = FreezeBrush(D3D11SwapChainBoardBackend.ChromaKeyColor);

    // R3/R4 Single owners for logical editing, viewport transforms & per-pointer input state
    private readonly BoardEditor _editor = new();
    private readonly ViewportController _viewport;
    private readonly CanvasInputController _inputController;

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
    internal IBoardRenderBackend ActiveRenderBackend => _renderBackend;
    public bool IsDirect3D11BackendActive => _renderBackend is D3D11SwapChainBoardBackend && _renderBackend.IsReady;
    public bool IsDirect2DBackendActive => _renderBackend is D2DBoardRenderBackend && _renderBackend.IsReady;
    public string ActiveInkBackendLabel => _renderBackend.DisplayLabel;
    public bool IsCommittedGpuCacheActive => _renderBackend.IsGpuCacheActive;
    public int ActiveGpuBucketCount => _renderBackend.ActiveBucketCount;
    public double CommittedCacheScale => _renderBackend.CacheScale;
    private static double ActiveSplineStraightFastPathPx = SystemPerformanceProfiler.Current.AutoTuning.SplineStraightFastPathPx;

    public void SetInkRenderBackend(string mode)
    {
        string normalized = string.IsNullOrWhiteSpace(mode) ? "Auto" : mode.Trim();
        bool wantD3D11 = AllowNativeSwapChainHost &&
            (normalized.Equals("Direct3D11", StringComparison.OrdinalIgnoreCase)
             || normalized.Equals("Auto", StringComparison.OrdinalIgnoreCase));
        bool wantD2D = !wantD3D11
            && !normalized.Equals("Wpf", StringComparison.OrdinalIgnoreCase)
            && NativeGpuContext.Instance.HasDirect2D
            && NativeGpuContext.Instance.HasD3DImageBridge
            && !NativeGpuContext.Instance.IsDeviceLost();

        bool currentlyMatches = wantD3D11
            ? (_renderBackend is D3D11SwapChainBoardBackend && _renderBackend.IsReady)
            : (wantD2D
                ? (_renderBackend is D2DBoardRenderBackend)
                : (_renderBackend is WpfTileRenderBackend));
        if (normalized.Equals(_inkBackendSetting, StringComparison.OrdinalIgnoreCase) && currentlyMatches)
            return;

        _inkBackendSetting = normalized;

        if (wantD3D11)
        {
            try
            {
                double dpi = _cachedDpiScale > 0.25 ? _cachedDpiScale : 1.0;
                int initW = ActualWidth >= 16 ? Math.Max(64, (int)Math.Round(ActualWidth * dpi)) : 1280;
                int initH = ActualHeight >= 16 ? Math.Max(64, (int)Math.Round(ActualHeight * dpi)) : 720;
                var d3d11 = new D3D11SwapChainBoardBackend(_renderContext, initW, initH, dpi);
                SwitchRenderBackend(d3d11);
                return;
            }
            catch (Exception ex)
            {
                OhiBoardDebugLogger.LogError("D3D11", "Direct3D 11 SwapChain backend unavailable, falling back", ex);
                // Fall back to Direct2D if healthy, otherwise WPF
                wantD2D = NativeGpuContext.Instance.HasDirect2D
                    && NativeGpuContext.Instance.HasD3DImageBridge
                    && !NativeGpuContext.Instance.IsDeviceLost();
            }
        }

        if (wantD2D)
        {
            var d2d = new D2DBoardRenderBackend(_renderContext);
            if (_forcedD2DPixelWidth > 0 && _forcedD2DPixelHeight > 0)
            {
                d2d.SetForcedSurfaceSize(_forcedD2DPixelWidth, _forcedD2DPixelHeight);
            }
            SwitchRenderBackend(d2d);
        }
        else
        {
            SwitchRenderBackend(new WpfTileRenderBackend(_renderContext));
        }
    }

    internal void SwitchRenderBackend(IBoardRenderBackend nextBackend)
    {
        if (ReferenceEquals(_renderBackend, nextBackend)) return;
        var prev = _renderBackend;
        if (prev is D3D11SwapChainBoardBackend prevD3D11)
        {
            UnhookNativeSwapChainInput(prevD3D11.Presenter);
        }
        prev.Detach();
        prev.Dispose();

        _renderBackend = nextBackend;
        _renderBackend.Attach(_committedStrokesLayer, _d2dCommittedVisual);
        _renderBackend.BindPage(_page);
        if (_renderBackend is D3D11SwapChainBoardBackend nextD3D11)
        {
            HookNativeSwapChainInput(nextD3D11.Presenter);
        }

        _dirtyBg = true;
        _dirtyImages = true;
        _dirtyCommittedSync = true;
        _dirtyOverlay = true;
        ScheduleRender();
        NativeSwapChainBackendChanged?.Invoke(_renderBackend as D3D11SwapChainBoardBackend);
    }

    private void FallbackToWpfBackend()
    {
        if (_renderBackend is WpfTileRenderBackend) return;
        SwitchRenderBackend(new WpfTileRenderBackend(_renderContext));
    }

    public void DisposeGpuResources()
    {
        if (_renderBackend is D3D11SwapChainBoardBackend prevD3D11)
        {
            UnhookNativeSwapChainInput(prevD3D11.Presenter);
        }
        _renderBackend.Detach();
        _renderBackend.Dispose();
        _renderBackend = new WpfTileRenderBackend(_renderContext);
        NativeSwapChainBackendChanged?.Invoke(null);
    }

    public double EstimateGpuCacheMemoryMb() => _renderBackend.EstimateMemoryMb();

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        if (plan == null) return;
        _tuning = plan;
        ActiveSplineStraightFastPathPx = plan.SplineStraightFastPathPx;
        _minSyncLiveFlushTicks = (long)(Stopwatch.Frequency * Math.Clamp(plan.LiveInkFlushIntervalMs, 1.4, 10.0) / 1000.0);
        RenderOptions.SetBitmapScalingMode(this, plan.UseLowQualityVideoScaling
            ? BitmapScalingMode.LowQuality
            : (plan.UseHighQualityVideoScaling ? BitmapScalingMode.Fant : BitmapScalingMode.Linear));
        _renderBackend.ApplyHardwareTuning(plan);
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

    // Zero-allocation frozen Brush & Pen caches (thread-safe ConcurrentDictionary for multi-STA/offscreen safety)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, SolidColorBrush> BrushCache = new();
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(uint ColorKey, int ThickQ, int StyleKey), Pen> PenCache = new();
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

    private BoardPage _page => _editor.Page;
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
            _editor.BindPage(value ?? new BoardPage());
            _selectedImage = null;
            CancelAllActiveInputs();
            _renderBackend.BindPage(_page);
            UpdateWorldTransformNow();
            RedrawAll();
            ViewportChanged?.Invoke();
        }
    }

    public BoardImageItem? SelectedImage => _selectedImage;

    public InfiniteBoardCanvas()
    {
        _viewport = new ViewportController(() => _page);
        _inputController = new CanvasInputController(this, _viewport);
        _renderContext = new RenderBackendContext
        {
            GetPage = () => _page,
            GetSpatialIndex = () => _editor.SpatialIndex,
            GetViewportSizeDip = () => new Size(ActualWidth, ActualHeight),
            GetDpiScale = () => _cachedDpiScale,
            GetTuning = () => _tuning,
            Dispatcher = Dispatcher,
            RequestFrameFlush = ScheduleRender,
            RequestFullResync = () => { _dirtyCommittedSync = true; ScheduleRender(); },
            DrawStroke = (s, dc) => DrawSingleStroke(dc, s),
            BuildStrokeGeometry = BuildStrokeGeometry,
            RequestFallbackToWpf = FallbackToWpfBackend
        };
        _renderBackend = new WpfTileRenderBackend(_renderContext);
        _renderBackend.Attach(_committedStrokesLayer, _d2dCommittedVisual);
        _renderBackend.BindPage(_page);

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
            _renderBackend.OnResize(ActualWidth, ActualHeight, _cachedDpiScale);
            ScheduleRender();
        };
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _cachedDpiScale = newDpi.DpiScaleX > 0.5 ? newDpi.DpiScaleX : 1.0;
        _renderBackend.OnResize(ActualWidth, ActualHeight, _cachedDpiScale);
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
        if (_page.Pattern != BackgroundPattern.None && !_renderBackend.OwnsFullCanvasPresentation)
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
        _renderBackend.OnViewportChanged(_page);
        ViewportChanged?.Invoke();
    }

    private void FlushDirtyVisuals()
    {
        _renderScheduled = false;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        bool fullGpu = _renderBackend.OwnsFullCanvasPresentation;
        if (_dirtyBg)
        {
            _dirtyBg = false;
            using DrawingContext dc = _backgroundVisual.RenderOpen();
            if (fullGpu)
            {
                dc.DrawRectangle(ChromaKeyCutoutBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
                _renderBackend.OnBackgroundChanged(_page);
            }
            else
            {
                DrawBackgroundForPage(dc, _page, ActualWidth, ActualHeight, _page.OffsetX, _page.OffsetY, _page.Zoom);
            }
        }
        if (_dirtyImages)
        {
            _dirtyImages = false;
            if (fullGpu)
            {
                using (DrawingContext dc = _imagesVisual.RenderOpen()) { }
                using (DrawingContext dcTop = _topImagesVisual.RenderOpen()) { }
                _renderBackend.OnImagesChanged(_page);
            }
            else
            {
                using (DrawingContext dc = _imagesVisual.RenderOpen())
                {
                    DrawImagesInWorldSpace(dc, _page, aboveStrokes: false);
                }
                using (DrawingContext dcTop = _topImagesVisual.RenderOpen())
                {
                    DrawImagesInWorldSpace(dcTop, _page, aboveStrokes: true);
                }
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
        _renderBackend.FlushPresent();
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

    public Point ScreenToWorld(Point screenPt) => _viewport.ScreenToWorld(screenPt);

    public Point WorldToScreen(Point worldPt) => _viewport.WorldToScreen(worldPt);

    public void SetBackgroundColor(Color color)
    {
        var delta = _editor.SetBackgroundColor(color);
        if (delta.BackgroundChanged) RedrawBackground();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void SetBackgroundPattern(BackgroundPattern pattern)
    {
        var delta = _editor.SetBackgroundPattern(pattern);
        if (delta.BackgroundChanged) RedrawBackground();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void ResetView()
    {
        StopSmoothZoom();
        Rect bounds = (_page.Strokes.Count == 0 && _page.Images.Count == 0) ? Rect.Empty : ComputeContentBounds();
        _viewport.ResetView(ActualWidth, ActualHeight, bounds);
        OnViewportTransformChanged();
    }

    // Smooth time-driven inertial mouse-wheel zoom driven by ViewportController (runs at native 29.97..240Hz+ VSync; unsubscribes immediately when settled -> 0 idle cost!)
    private bool _smoothZoomHooked;

    public void ZoomBy(double factor, Point? screenAnchor = null)
    {
        StopSmoothZoom();
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        _viewport.ZoomAt(factor, anchor);
        OnViewportTransformChanged();
    }

    public void ZoomBySmooth(double factor, Point? screenAnchor = null)
    {
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        bool attach = _viewport.BeginSmoothZoom(factor, anchor, Stopwatch.GetTimestamp());
        MarkCanvasActive();

        if (attach && !_smoothZoomHooked)
        {
            _smoothZoomHooked = true;
            CompositionTarget.Rendering += OnSmoothZoomRendering;
        }
    }

    private void StopSmoothZoom()
    {
        _viewport.StopSmoothZoom();
        if (!_smoothZoomHooked) return;
        _smoothZoomHooked = false;
        CompositionTarget.Rendering -= OnSmoothZoomRendering;
    }

    private void OnSmoothZoomRendering(object? sender, EventArgs e)
    {
        if (!_viewport.IsSmoothZoomActive)
        {
            StopSmoothZoom();
            return;
        }
        bool stillActive = _viewport.StepSmoothZoom(Stopwatch.GetTimestamp());
        if (!stillActive)
        {
            StopSmoothZoom();
        }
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
        _editor.NotifyImagesMutated();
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
        _forcedD2DPixelWidth = pixelWidth;
        _forcedD2DPixelHeight = pixelHeight;
        if (_renderBackend is D2DBoardRenderBackend d2d)
        {
            d2d.SetForcedSurfaceSize(pixelWidth, pixelHeight);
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
            var commitDelta = _editor.CommitEraseSession(_testEraseSession);
            if (commitDelta.DocumentDirty)
            {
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
        _editor.BulkMountStrokes(strokes);
        SyncCommittedVisualsWithPage();
    }

    public void TestPanBy(double dx, double dy)
    {
        _viewport.PanBy(dx, dy);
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

    public void Undo()
    {
        var delta = _editor.Undo();
        if (delta.Kind == BoardEditKind.None) return;
        if (_selectedImage != null && !_page.Images.Contains(_selectedImage))
            _selectedImage = null;
        if (!_renderBackend.ApplyEditDelta(delta))
        {
            _dirtyCommittedSync = true;
        }
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void Redo()
    {
        var delta = _editor.Redo();
        if (delta.Kind == BoardEditKind.None) return;
        if (_selectedImage != null && !_page.Images.Contains(_selectedImage))
            _selectedImage = null;
        if (!_renderBackend.ApplyEditDelta(delta))
        {
            _dirtyCommittedSync = true;
        }
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void ClearPage()
    {
        var delta = _editor.ClearPage();
        if (delta.Kind == BoardEditKind.None) return;
        _selectedImage = null;
        _renderBackend.ClearAll();
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void AddStrokeProgrammatically(StrokeItem stroke)
    {
        var delta = _editor.CommitStroke(stroke);
        if (delta.Kind == BoardEditKind.None) return;
        if (!_renderBackend.ApplyEditDelta(delta))
        {
            _dirtyCommittedSync = true;
            ScheduleRender();
        }
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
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
        var delta = _editor.AddImage(item);
        _selectedImage = item;

        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void DeleteSelectedImage()
    {
        if (_selectedImage == null) return;
        var delta = _editor.RemoveImage(_selectedImage);
        _selectedImage = null;
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void RotateSelectedImage(double deltaDegrees)
    {
        if (_selectedImage == null) return;
        var delta = _editor.RotateImage(_selectedImage, deltaDegrees);
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
    }

    public void ToggleSelectedImageLayer()
    {
        if (_selectedImage == null) return;
        var delta = _editor.ToggleImageLayer(_selectedImage);
        _dirtyImages = true;
        _dirtyOverlay = true;
        ScheduleRender();
        if (delta.DocumentDirty) DocumentChanged?.Invoke();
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
        _inputController.CancelAllActive();
        if (_renderBackend.OwnsFullCanvasPresentation && _liveStates.Count > 0)
        {
            foreach (var s in _liveStates.Keys)
            {
                _renderBackend.OnLiveStrokeCancelled(s);
            }
        }
        _liveStates.Clear();
        _liveStrokeCount = 0;
        _liveSegmentsLayer.Children.Clear();
        _imageDragMode = ImageDragMode.None;
        _eraserIndicatorScreen = null;
        _eraserIndicatorIsPalm = false;
        _dirtyLive = false;
    }

    #region Retained Visual Layer Management (Chunked O(1) Live + Backend Delegation)

    private void SyncCommittedVisualsWithPage()
    {
        _editor.ResyncFromPage();
        _renderBackend.SyncFullPage(_page);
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

        if (_renderBackend.OwnsFullCanvasPresentation)
        {
            long t0 = Stopwatch.GetTimestamp();
            _renderBackend.OnLiveStrokeStarted(stroke);
            state.Dirty = false;
            LastLiveFlushMs = (Stopwatch.GetTimestamp() - t0) * InvTimestampFreqMs;
            _lastLiveFlushTicks = Stopwatch.GetTimestamp();
        }
        else
        {
            _liveSegmentsLayer.Children.Add(state.Container);
            // Flush initial pen-down dot synchronously (0ms queue delay for immediate tactile feedback!)
            _dirtyLive = false;
            FlushLiveStrokes();
            _lastLiveFlushTicks = Stopwatch.GetTimestamp();
        }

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
        if (!_renderBackend.OwnsFullCanvasPresentation)
        {
            _liveSegmentsLayer.Children.Remove(state.Container);
        }
        _liveStates.Remove(stroke);
        _liveStrokeCount = _liveStates.Count;
        return state;
    }

    private void CancelLiveStroke(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            if (_renderBackend.OwnsFullCanvasPresentation)
            {
                _renderBackend.OnLiveStrokeCancelled(stroke);
            }
            else
            {
                _liveSegmentsLayer.Children.Remove(state.Container);
                if (state.D2DStreamedEndIndex > 0)
                {
                    _renderBackend.CancelStreamedLiveStroke(stroke, _page);
                }
            }
            _liveStates.Remove(stroke);
            _liveStrokeCount = _liveStates.Count;
        }
    }

    private void MarkLiveStrokeDirty(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            state.Dirty = true;
            MarkCanvasActive();
            long now = Stopwatch.GetTimestamp();

            if (_renderBackend.OwnsFullCanvasPresentation)
            {
                // Dedicated D3D11 render thread: incremental O(delta) tessellation + lock-free enqueue (zero WPF visual work!)
                state.Dirty = false;
                _renderBackend.OnLiveStrokeUpdated(stroke);
                long t1 = Stopwatch.GetTimestamp();
                LastLiveFlushMs = (t1 - now) * InvTimestampFreqMs;
                _lastLiveFlushTicks = t1;
                if (OhiBoardPerfMonitor.LightweightSamplingEnabled || OhiBoardPerfMonitor.Enabled)
                    OhiBoardPerfMonitor.RecordLiveFlush(LastLiveFlushMs);
                return;
            }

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

        if (_renderBackend.OwnsFullCanvasPresentation)
        {
            foreach (var state in _liveStates.Values)
            {
                if (!state.Dirty) continue;
                state.Dirty = false;
                _renderBackend.OnLiveStrokeUpdated(state.Stroke);
            }
            LastLiveFlushMs = (Stopwatch.GetTimestamp() - t0) * InvTimestampFreqMs;
            if (OhiBoardPerfMonitor.LightweightSamplingEnabled || OhiBoardPerfMonitor.Enabled)
                OhiBoardPerfMonitor.RecordLiveFlush(LastLiveFlushMs);
            return;
        }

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
            bool streamToBackend = _renderBackend.SupportsLiveChunkStreaming && state.D2DStreamedContinuous
                && (state.D2DStreamedEndIndex == 0 ||
                    (Math.Abs(state.D2DStreamedOffsetX - _page.OffsetX) <= 0.5 &&
                     Math.Abs(state.D2DStreamedOffsetY - _page.OffsetY) <= 0.5 &&
                     Math.Abs(state.D2DStreamedZoom - _page.Zoom) < 1e-4));
            bool backendChunkAppended = false;
            while (total - state.CommittedChunkEndIndex > LiveChunkSize + 8)
            {
                int chunkStart = state.CommittedChunkEndIndex;
                int chunkEnd = chunkStart + LiveChunkSize;
                if (streamToBackend && chunkStart == state.D2DStreamedEndIndex
                    && _renderBackend.TryStreamLiveChunk(s, chunkStart, chunkEnd, _page))
                {
                    if (state.D2DStreamedEndIndex == 0)
                    {
                        state.D2DStreamedOffsetX = _page.OffsetX;
                        state.D2DStreamedOffsetY = _page.OffsetY;
                        state.D2DStreamedZoom = _page.Zoom;
                    }
                    state.D2DStreamedEndIndex = chunkEnd;
                    state.CommittedChunkEndIndex = chunkEnd;
                    backendChunkAppended = true;
                }
                else
                {
                    if (streamToBackend) state.D2DStreamedContinuous = false;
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
            if (backendChunkAppended) ScheduleRender();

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
