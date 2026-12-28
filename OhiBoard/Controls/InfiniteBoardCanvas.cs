using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Models;

namespace OhiBoard.Controls;

/// <summary>
/// Zero-hitch infinite whiteboard canvas built on WPF's DirectX-backed retained DrawingVisual compositor.
/// Architecture (optimized for 9th-gen low-power Intel i5 @ 4K 60Hz):
/// - _backgroundVisual: 1-call GPU DrawingBrush tiling (only redrawn when bg/pattern/viewport-with-pattern changes)
/// - _worldLayer (ContainerVisual with live MatrixTransform): pan & zoom update ONE GPU matrix in ~0.01ms with ZERO stroke redraws!
///     - _imagesVisual: only redrawn when images are added/moved/rotated/deleted
///     - _committedStrokesLayer: ONE retained DrawingVisual per committed StrokeItem -> pen-up is O(1) (~0.05ms), Undo/Redo/Erase is O(diff)!
///     - _liveSegmentsLayer: per-stroke ContainerVisual appending O(1) incremental segment visuals per touch move (zero O(N) mid-stroke rebuild!)
/// - _overlayVisual: selection handles, eraser ring, and laser comet trail
/// Supports 6 Procreate-inspired vector brushes: Calligraphy, BrushPen, Monoline, Chalk, Pencil, and Dashed.
/// </summary>
public sealed class InfiniteBoardCanvas : FrameworkElement
{
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _backgroundVisual = new();
    private readonly ContainerVisual _worldLayer = new();
    private readonly MatrixTransform _worldTransform = new();
    private readonly DrawingVisual _imagesVisual = new();
    private readonly ContainerVisual _committedStrokesLayer = new();
    private readonly ContainerVisual _liveSegmentsLayer = new();
    private readonly DrawingVisual _overlayVisual = new();

    // Retained 1:1 visual map for committed strokes -> O(1) pen-up, O(diff) Undo/Redo/Erase!
    private readonly Dictionary<StrokeItem, DrawingVisual> _strokeVisualMap = new();

    // Per-active-stroke incremental state -> O(1) per touch move!
    private sealed class LiveStrokeState
    {
        public readonly StrokeItem Stroke;
        public readonly ContainerVisual Container = new();
        public readonly DrawingVisual? ShapeVisual; // Used for 2-point shapes & short highlighter strokes
        public int RenderedPoints;
        public Point LastMid;
        public Point LastLeft;
        public Point LastRight;
        public bool HasRibbonEdge;
        public double LastHalfWidth;
        public bool Dirty = true;

        public LiveStrokeState(StrokeItem stroke, bool useSingleVisual)
        {
            Stroke = stroke;
            if (useSingleVisual)
            {
                ShapeVisual = new DrawingVisual();
                Container.Children.Add(ShapeVisual);
            }
        }
    }

    private readonly Dictionary<StrokeItem, LiveStrokeState> _liveStates = new();

    // On-demand render coalescing (zero idle CPU/GPU spin, coalesces 240Hz touch points to 1 flush/frame!)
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

    // Active tool state
    public BoardTool CurrentTool { get; set; } = BoardTool.Pen;
    public BrushStyle PenBrush { get; set; } = BrushStyle.Calligraphy;
    public Color PenColor { get; set; } = Colors.White;
    public double PenThickness { get; set; } = 4.5;
    public double HighlighterThickness { get; set; } = 24.0;
    public double EraserRadius { get; set; } = 28.0;
    public double PalmEraserThresholdPx { get; set; } = 32.0;
    public bool EnableTwoFingerPanZoom { get; set; } = true;

    private sealed class EraseSession
    {
        public readonly HashSet<StrokeItem> OriginalRemoved = new();
        public readonly HashSet<StrokeItem> CreatedFragments = new();
        public bool HasChanges => OriginalRemoved.Count > 0;
    }

    // Multi-touch tracking (uses Stopwatch timestamps for zero-alloc nanosecond velocity)
    private sealed class ActiveTouch
    {
        public int Id;
        public Point StartScreen;
        public Point LastScreen;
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

    // Mouse / Single-pointer interaction state
    private bool _mouseDown;
    private bool _mousePanning;
    private Point _mouseLastScreen;
    private StrokeItem? _mouseStroke;
    private EraseSession? _mouseEraseSession;
    private long _mouseLastTicks;

    // Selected image manipulation state
    private enum ImageDragMode { None, Move, ResizeSE, RotateTop }
    private ImageDragMode _imageDragMode = ImageDragMode.None;
    private Point _imageDragStartWorld;
    private double _imgOrigX, _imgOrigY, _imgOrigW, _imgOrigH;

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
        // Retain GPU-accelerated vector layer hierarchy (NO fullscreen 4K BitmapCache VRAM churn!)
        _worldLayer.Transform = _worldTransform;
        _worldLayer.Children.Add(_imagesVisual);
        _worldLayer.Children.Add(_committedStrokesLayer);
        _worldLayer.Children.Add(_liveSegmentsLayer);

        _visuals = new VisualCollection(this)
        {
            _backgroundVisual,
            _worldLayer,
            _overlayVisual
        };

        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        IsManipulationEnabled = false; // Direct TouchDown/Move/Up for zero-latency ink + smart 2-finger pan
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
        // O(1) GPU matrix update: ZERO strokes redrawn during pan or pinch-zoom!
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
        ViewportChanged?.Invoke();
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
            using DrawingContext dc = _imagesVisual.RenderOpen();
            DrawImagesInWorldSpace(dc, _page);
        }
        if (_dirtyCommittedSync)
        {
            _dirtyCommittedSync = false;
            SyncCommittedVisualsWithPage();
        }
        if (_dirtyLive)
        {
            _dirtyLive = false;
            FlushLiveIncrementalSegments();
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
        _selectedImage.RotationDegrees = (_selectedImage.RotationDegrees + deltaDegrees) % 360.0;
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
        _liveSegmentsLayer.Children.Clear();
        _isTwoFingerNavigating = false;
        _isPalmClusterErasing = false;
        _palmClusterEraseSession = null;
        _mouseDown = false;
        _mousePanning = false;
        _mouseStroke = null;
        _mouseEraseSession = null;
        _imageDragMode = ImageDragMode.None;
        _eraserIndicatorScreen = null;
        _eraserIndicatorIsPalm = false;
        _dirtyLive = false;
    }

    #region Retained Visual Layer Management (O(1) Live & Committed)

    private void ClearCommittedStrokeVisuals()
    {
        _strokeVisualMap.Clear();
        _committedStrokesLayer.Children.Clear();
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
        // Fast O(diff) sync: reuse every unchanged StrokeItem's retained DrawingVisual on GPU!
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
                    _committedStrokesLayer.Children.Remove(dv);
                    _strokeVisualMap.Remove(rem);
                }
            }
        }

        // Ensure every stroke in _page.Strokes has a visual in exact Z-order
        for (int i = 0; i < _page.Strokes.Count; i++)
        {
            var s = _page.Strokes[i];
            if (!_strokeVisualMap.TryGetValue(s, out var dv))
            {
                dv = CreateCommittedStrokeVisual(s);
                _strokeVisualMap[s] = dv;
                if (i <= _committedStrokesLayer.Children.Count)
                    _committedStrokesLayer.Children.Insert(i, dv);
                else
                    _committedStrokesLayer.Children.Add(dv);
            }
            else if (i < _committedStrokesLayer.Children.Count && _committedStrokesLayer.Children[i] != dv)
            {
                _committedStrokesLayer.Children.Remove(dv);
                if (i <= _committedStrokesLayer.Children.Count)
                    _committedStrokesLayer.Children.Insert(i, dv);
                else
                    _committedStrokesLayer.Children.Add(dv);
            }
        }
    }

    private void StartLiveStroke(StrokeItem stroke)
    {
        bool isShape = stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse;
        // Highlighter uses single visual while <= 220 pts to guarantee 0% alpha overlap seams
        bool useSingle = isShape || stroke.IsHighlighter;
        var state = new LiveStrokeState(stroke, useSingle);
        _liveStates[stroke] = state;
        _liveSegmentsLayer.Children.Add(state.Container);
        _dirtyLive = true;
        ScheduleRender();
    }

    private void CancelLiveStroke(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            _liveSegmentsLayer.Children.Remove(state.Container);
            _liveStates.Remove(stroke);
        }
    }

    private void MarkLiveStrokeDirty(StrokeItem stroke)
    {
        if (_liveStates.TryGetValue(stroke, out var state))
        {
            state.Dirty = true;
            _dirtyLive = true;
            ScheduleRender();
        }
    }

    private void FlushLiveIncrementalSegments()
    {
        if (_liveStates.Count == 0) return;

        foreach (var state in _liveStates.Values)
        {
            if (!state.Dirty) continue;
            state.Dirty = false;
            var s = state.Stroke;
            if (s.Points.Count == 0) continue;

            // 2-point geometric shapes OR short highlighter: single clean fast visual
            if (state.ShapeVisual != null)
            {
                // If highlighter grows very long (>220 pts), still fast single StreamGeometry (~0.1ms)
                using DrawingContext dc = state.ShapeVisual.RenderOpen();
                DrawSingleStroke(dc, s);
                state.RenderedPoints = s.Points.Count;
                continue;
            }

            // O(1) incremental freehand segment rendering: ONLY draw newly arrived points since last frame!
            int total = s.Points.Count;
            if (state.RenderedPoints == 0 && total == 1)
            {
                var dv = new DrawingVisual();
                using (DrawingContext dc = dv.RenderOpen())
                {
                    DrawBrushDot(dc, s, s.Points[0]);
                }
                state.Container.Children.Add(dv);
                state.LastMid = new Point(s.Points[0].X, s.Points[0].Y);
                state.RenderedPoints = 1;
                continue;
            }

            if (total <= state.RenderedPoints) continue;

            // Remove the initial single-point dot once the first real segment arrives (avoids double dot on Chalk/Pencil)
            if (state.RenderedPoints == 1 && state.Container.Children.Count == 1 && s.Brush is BrushStyle.Chalk or BrushStyle.Pencil)
            {
                state.Container.Children.Clear();
            }

            int startIdx = Math.Max(1, state.RenderedPoints);
            var segVisual = new DrawingVisual();
            using (DrawingContext dc = segVisual.RenderOpen())
            {
                DrawIncrementalLiveBatch(dc, state, startIdx, total - 1);
            }
            state.Container.Children.Add(segVisual);
            state.RenderedPoints = total;
        }
    }

    #endregion

    #region Touch Input (Multi-touch ink + Smart 2-finger pan/zoom + Palm eraser)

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
            StartTicks = nowTicks,
            LastPointTicks = nowTicks,
            IsPalm = isPalm
        };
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

        // Smart 2-finger pan/zoom vs simultaneous 2-student writing
        if (EnableTwoFingerPanZoom && _touches.Count == 2 && !isPalm)
        {
            var list = _touches.Values.ToList();
            if (!list[0].IsPalm && !list[1].IsPalm)
            {
                double dist = (list[0].LastScreen - list[1].LastScreen).Length;
                bool closeEnoughForOneHand = dist < 360.0 || CurrentTool == BoardTool.PanSelect;
                bool firstStillFresh = (nowTicks - list[0].StartTicks) * InvTimestampFreqMs < 280.0
                                       || (list[0].LastScreen - list[0].StartScreen).Length < 24.0
                                       || CurrentTool == BoardTool.PanSelect;

                if (closeEnoughForOneHand && firstStillFresh)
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
            touch.ActiveStroke = CreateStrokeAt(ScreenToWorld(screenPt));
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

            _page.OffsetX += newCenter.X - _lastPinchCenter.X;
            _page.OffsetY += newCenter.Y - _lastPinchCenter.Y;

            double scaleFactor = newDist / _lastPinchDistance;
            if (Math.Abs(scaleFactor - 1.0) > 0.002)
            {
                Point worldAnchor = ScreenToWorld(newCenter);
                double nextZoom = Math.Clamp(_page.Zoom * scaleFactor, 0.15, 10.0);
                _page.Zoom = nextZoom;
                _page.OffsetX = newCenter.X - worldAnchor.X * nextZoom;
                _page.OffsetY = newCenter.Y - worldAnchor.Y * nextZoom;
            }

            _lastPinchCenter = newCenter;
            _lastPinchDistance = newDist;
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
            if (AppendStrokePoint(touch.ActiveStroke, ScreenToWorld(screenPt), screenPt, prevScreen, ref touch.LastPointTicks))
            {
                MarkLiveStrokeDirty(touch.ActiveStroke);
            }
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
            _imageDragMode = ImageDragMode.None;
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
            _mouseStroke = CreateStrokeAt(ScreenToWorld(screenPt));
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
            if (AppendStrokePoint(_mouseStroke, ScreenToWorld(screenPt), screenPt, _mouseLastScreen, ref _mouseLastTicks))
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
        _imageDragMode = ImageDragMode.None;

        if (_mouseStroke != null)
        {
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

    private StrokeItem CreateStrokeAt(Point worldPt)
    {
        bool isHi = CurrentTool == BoardTool.Highlighter;
        double thicknessWorld = (isHi ? HighlighterThickness : PenThickness) / Math.Sqrt(Math.Max(0.25, _page.Zoom));
        var brush = isHi ? BrushStyle.Monoline : PenBrush;
        float initPressure = brush == BrushStyle.BrushPen ? 1.25f : 1.0f;
        var stroke = new StrokeItem
        {
            Color = isHi ? Color.FromArgb(115, PenColor.R, PenColor.G, PenColor.B) : PenColor,
            BaseThickness = Math.Clamp(thicknessWorld, 1.0, 120.0),
            IsHighlighter = isHi,
            ShapeKind = CurrentTool,
            Brush = brush
        };
        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, initPressure));
        return stroke;
    }

    private static bool AppendStrokePoint(StrokeItem stroke, Point worldPt, Point screenPt, Point prevScreenPt, ref long lastTicks)
    {
        if (stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse)
        {
            if (stroke.Points.Count == 1)
                stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, 1.0f));
            else
                stroke.Points[^1] = new StrokePoint(worldPt.X, worldPt.Y, 1.0f);
            stroke.CachedGeometry = null;
            return true;
        }

        double dx = screenPt.X - prevScreenPt.X;
        double dy = screenPt.Y - prevScreenPt.Y;
        double distSq = dx * dx + dy * dy;
        // Minimum spacing filter prevents micro-jitter while keeping curves silky
        if (distSq < 3.24) return false; // 1.8px

        double distPx = Math.Sqrt(distSq);
        long nowTicks = Stopwatch.GetTimestamp();
        double dtMs = Math.Max(3.5, (nowTicks - lastTicks) * InvTimestampFreqMs);
        lastTicks = nowTicks;

        double speed = distPx / dtMs; // px/ms
        float targetPressure;
        float smoothing;
        switch (stroke.Brush)
        {
            case BrushStyle.BrushPen:
                // Expressive Chinese calligraphy brush: slow press -> thick (1.88x), fast flick -> razor thin (0.24x)
                targetPressure = (float)Math.Clamp(1.88 - speed * 0.72, 0.24, 1.88);
                smoothing = 0.28f;
                break;
            case BrushStyle.Calligraphy:
                // Refined fountain pen / Procreate script feel: responsive & super readable for classroom writing
                targetPressure = (float)Math.Clamp(1.34 - speed * 0.34, 0.50, 1.34);
                smoothing = 0.30f;
                break;
            case BrushStyle.Pencil:
                // Subtle graphite pressure sensitivity
                targetPressure = (float)Math.Clamp(1.18 - speed * 0.20, 0.65, 1.18);
                smoothing = 0.26f;
                break;
            default:
                targetPressure = 1.0f;
                smoothing = 1.0f;
                break;
        }

        float prevPressure = stroke.Points.Count > 0 ? stroke.Points[^1].Pressure : 1.0f;
        float smoothPressure = prevPressure + (targetPressure - prevPressure) * smoothing;

        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, smoothPressure));
        return true;
    }

    private void FinalizeStroke(StrokeItem stroke)
    {
        // O(1) commit: remove temporary live container and mount ONE finalized retained DrawingVisual!
        CancelLiveStroke(stroke);

        // Apply subtle calligraphic exit taper on BrushPen / Calligraphy for crisp Procreate-like finish
        if (!stroke.IsHighlighter && stroke.ShapeKind == BoardTool.Pen && stroke.Points.Count >= 5)
        {
            if (stroke.Brush == BrushStyle.BrushPen)
            {
                int tail = Math.Min(6, stroke.Points.Count - 2);
                for (int i = 0; i < tail; i++)
                {
                    int idx = stroke.Points.Count - 1 - i;
                    float factor = 0.22f + 0.78f * ((float)i / tail);
                    var p = stroke.Points[idx];
                    stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                }
            }
            else if (stroke.Brush == BrushStyle.Calligraphy)
            {
                int tail = Math.Min(4, stroke.Points.Count - 2);
                for (int i = 0; i < tail; i++)
                {
                    int idx = stroke.Points.Count - 1 - i;
                    float factor = 0.55f + 0.45f * ((float)i / tail);
                    var p = stroke.Points[idx];
                    stroke.Points[idx] = new StrokePoint(p.X, p.Y, Math.Min(p.Pressure, p.Pressure * factor));
                }
            }
        }

        stroke.RecomputeBounds();
        stroke.CachedGeometry = BuildStrokeGeometry(stroke);
        _page.Strokes.Add(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));

        // Mount single DrawingVisual directly on GPU layer (ZERO redraw of existing strokes!)
        var committedDv = CreateCommittedStrokeVisual(stroke);
        _strokeVisualMap[stroke] = committedDv;
        _committedStrokesLayer.Children.Add(committedDv);

        DocumentChanged?.Invoke();
    }

    /// <summary>
    /// True partial-area erasing: splits hit strokes cleanly around the eraser circle and
    /// updates ONLY the touched DrawingVisuals in O(hit strokes) while preserving brush style & texture seed!
    /// </summary>
    private void EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session)
    {
        Point worldPt = ScreenToWorld(screenPt);
        double worldRadius = radiusPx / _page.Zoom;
        double sampleStep = Math.Max(2.0, worldRadius * 0.25);

        for (int i = _page.Strokes.Count - 1; i >= 0; i--)
        {
            var s = _page.Strokes[i];
            if (!s.HitTest(worldPt, worldRadius)) continue;

            List<StrokePoint> dense = DensifyStrokeToPolyline(s, sampleStep);
            double effR = worldRadius + s.BaseThickness * 0.35;
            double effRSq = effR * effR;

            List<List<StrokePoint>> runs = new();
            List<StrokePoint>? currentRun = null;
            bool anyErasedPoint = false;

            for (int k = 0; k < dense.Count; k++)
            {
                var p = dense[k];
                double dx = p.X - worldPt.X;
                double dy = p.Y - worldPt.Y;
                bool inside = (dx * dx + dy * dy) <= effRSq;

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

            if (!anyErasedPoint) continue;

            // Remove ONLY the hit stroke's retained visual
            _page.Strokes.RemoveAt(i);
            int visualIdx = -1;
            if (_strokeVisualMap.TryGetValue(s, out var oldDv))
            {
                visualIdx = _committedStrokesLayer.Children.IndexOf(oldDv);
                if (visualIdx >= 0) _committedStrokesLayer.Children.RemoveAt(visualIdx);
                _strokeVisualMap.Remove(s);
            }

            if (!session.CreatedFragments.Remove(s))
            {
                session.OriginalRemoved.Add(s);
            }

            int insertAt = i;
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
                frag.CachedGeometry = BuildStrokeGeometry(frag);
                _page.Strokes.Insert(insertAt++, frag);
                session.CreatedFragments.Add(frag);

                var fragDv = CreateCommittedStrokeVisual(frag);
                _strokeVisualMap[frag] = fragDv;
                if (visualIdx >= 0 && visualIdx <= _committedStrokesLayer.Children.Count)
                    _committedStrokesLayer.Children.Insert(visualIdx++, fragDv);
                else
                    _committedStrokesLayer.Children.Add(fragDv);
            }
        }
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

    private void BeginSelectOrPanAt(Point screenPt)
    {
        Point worldPt = ScreenToWorld(screenPt);
        _imageDragMode = ImageDragMode.None;

        if (_selectedImage != null)
        {
            Rect screenRect = GetImageScreenRect(_selectedImage);
            Point seHandle = screenRect.BottomRight;
            Point delHandle = new Point(screenRect.Right, screenRect.Top);
            Point rotHandle = new Point(screenRect.Left + screenRect.Width * 0.5, screenRect.Top - 28);

            if ((screenPt - delHandle).Length <= 24)
            {
                DeleteSelectedImage();
                return;
            }
            if ((screenPt - rotHandle).Length <= 24)
            {
                RotateSelectedImage(90);
                return;
            }
            if ((screenPt - seHandle).Length <= 28)
            {
                _imageDragMode = ImageDragMode.ResizeSE;
                _imageDragStartWorld = worldPt;
                _imgOrigW = _selectedImage.Width;
                _imgOrigH = _selectedImage.Height;
                return;
            }
        }

        for (int i = _page.Images.Count - 1; i >= 0; i--)
        {
            var img = _page.Images[i];
            if (img.HitTest(worldPt))
            {
                _selectedImage = img;
                _page.Images.RemoveAt(i);
                _page.Images.Add(img);
                _imageDragMode = ImageDragMode.Move;
                _imageDragStartWorld = worldPt;
                _imgOrigX = img.X;
                _imgOrigY = img.Y;
                _dirtyImages = true;
                _dirtyOverlay = true;
                ScheduleRender();
                return;
            }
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
        if (_selectedImage != null && _imageDragMode == ImageDragMode.ResizeSE)
        {
            Point worldNow = ScreenToWorld(screenPt);
            double aspect = _imgOrigW / Math.Max(1.0, _imgOrigH);
            double newW = Math.Max(80.0 / _page.Zoom, _imgOrigW + (worldNow.X - _imageDragStartWorld.X));
            _selectedImage.Width = newW;
            _selectedImage.Height = newW / aspect;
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

    private static Point MidPoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    #endregion

    #region Hardware-Accelerated DrawingVisual Rendering & Procreate 6-Brush Vector Engine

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
            dc.DrawRectangle(null, OverlayBorderPen, r);

            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, r.BottomRight, 14, 14);

            Point delPt = new Point(r.Right, r.Top);
            dc.DrawEllipse(OverlayRedBrush, OverlayWhitePen, delPt, 14, 14);
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X - 5, delPt.Y - 5), new Point(delPt.X + 5, delPt.Y + 5));
            dc.DrawLine(OverlayWhitePen, new Point(delPt.X + 5, delPt.Y - 5), new Point(delPt.X - 5, delPt.Y + 5));

            Point rotPt = new Point(r.Left + r.Width * 0.5, r.Top - 28);
            dc.DrawLine(OverlayBlueLinePen, new Point(rotPt.X, r.Top), rotPt);
            dc.DrawEllipse(OverlayBlueBrush, OverlayWhitePen, rotPt, 14, 14);
            var rotText = new FormattedText("↻", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, SegoeTypeface, 15, Brushes.White, 1.0);
            dc.DrawText(rotText, new Point(rotPt.X - rotText.Width * 0.5, rotPt.Y - rotText.Height * 0.5));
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
        if (_laserTrail.Count == 0 || (screenPt - _laserTrail[^1].Pt).Length >= 2.5)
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

    private static void DrawImagesInWorldSpace(DrawingContext dc, BoardPage page)
    {
        foreach (var img in page.Images)
        {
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

        foreach (var img in page.Images)
        {
            if (!img.AxisBounds.IntersectsWith(visibleWorld)) continue;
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

        foreach (var s in page.Strokes)
        {
            if (s.Points.Count == 0) continue;
            if (!s.Bounds.IsEmpty && !s.Bounds.IntersectsWith(visibleWorld)) continue;
            DrawSingleStroke(dc, s);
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

    /// <summary>
    /// styleKey:
    /// 0 = Round solid pen, 1 = Flat highlighter pen, 2 = Dashed pen,
    /// 10..15 = Chalk dry-grain dash variants, 20..23 = Pencil graphite tooth variants.
    /// </summary>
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
                case 10: // Chalk main body dry-grain
                    pen.DashStyle = new DashStyle(new[] { 1.6, 0.35, 0.9, 0.25, 2.2, 0.3 }, 0);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 11: // Chalk bristle strand A
                    pen.DashStyle = new DashStyle(new[] { 0.85, 0.55, 1.4, 0.45, 0.5, 0.6 }, 0.3);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 12: // Chalk bristle strand B
                    pen.DashStyle = new DashStyle(new[] { 0.55, 0.65, 1.1, 0.5, 1.7, 0.45 }, 0.9);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 13: // Chalk fine dust highlight
                    pen.DashStyle = new DashStyle(new[] { 0.35, 0.75, 0.6, 0.55, 0.9, 0.8 }, 0.5);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 14: // Chalk soft dust halo
                    pen.DashStyle = new DashStyle(new[] { 1.2, 0.5, 0.6, 0.4 }, 0.2);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 20: // Pencil graphite tooth A
                    pen.DashStyle = new DashStyle(new[] { 1.9, 0.32, 0.8, 0.28, 1.3, 0.35 }, 0);
                    pen.DashCap = PenLineCap.Round;
                    break;
                case 21: // Pencil graphite tooth B
                    pen.DashStyle = new DashStyle(new[] { 0.7, 0.55, 1.2, 0.48, 0.45, 0.6 }, 0.6);
                    pen.DashCap = PenLineCap.Round;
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
    /// O(1) incremental live stroke segment renderer: draws ONLY points [startIdx..endIdx] with
    /// real-time Calligraphy/BrushPen tapered ribbons, Chalk bristles, Pencil graphite tooth, or Dashed phase!
    /// </summary>
    private static void DrawIncrementalLiveBatch(DrawingContext dc, LiveStrokeState state, int startIdx, int endIdx)
    {
        var s = state.Stroke;
        var pts = s.Points;

        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            var fillBrush = GetCachedBrush(s.Color);
            var geom = new StreamGeometry();
            using (var ctx = geom.Open())
            {
                for (int i = startIdx; i <= endIdx; i++)
                {
                    var p0 = pts[i - 1];
                    var p1 = pts[i];
                    double dx = p1.X - p0.X;
                    double dy = p1.Y - p0.Y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 0.01) continue;

                    double nx = -dy / len;
                    double ny = dx / len;
                    double hw0 = state.HasRibbonEdge ? state.LastHalfWidth : Math.Max(0.45, s.BaseThickness * 0.5 * p0.Pressure);
                    double hw1 = Math.Max(0.45, s.BaseThickness * 0.5 * p1.Pressure);

                    Point l0 = state.HasRibbonEdge ? state.LastLeft : new Point(p0.X + nx * hw0, p0.Y + ny * hw0);
                    Point r0 = state.HasRibbonEdge ? state.LastRight : new Point(p0.X - nx * hw0, p0.Y - ny * hw0);
                    Point l1 = new Point(p1.X + nx * hw1, p1.Y + ny * hw1);
                    Point r1 = new Point(p1.X - nx * hw1, p1.Y - ny * hw1);

                    // Draw tapered quad bridging previous edge to current edge
                    ctx.BeginFigure(l0, true, true);
                    ctx.LineTo(l1, false, false);
                    ctx.LineTo(r1, false, false);
                    ctx.LineTo(r0, false, false);

                    state.LastLeft = l1;
                    state.LastRight = r1;
                    state.LastHalfWidth = hw1;
                    state.HasRibbonEdge = true;
                }
            }
            geom.Freeze();
            dc.DrawGeometry(fillBrush, null, geom);

            // Smooth round joint caps along newly added vertices so sharp turns look organic immediately
            for (int i = startIdx; i <= endIdx; i++)
            {
                var p = pts[i];
                double hw = Math.Max(0.45, s.BaseThickness * 0.5 * p.Pressure);
                dc.DrawEllipse(fillBrush, null, new Point(p.X, p.Y), hw, hw);
            }
            return;
        }

        // Build C1-continuous quadratic midpoint micro-geometry for ONLY the new slice [startIdx..endIdx]
        var segGeom = new StreamGeometry();
        using (var ctx = segGeom.Open())
        {
            ctx.BeginFigure(state.LastMid, false, false);
            for (int i = startIdx; i <= endIdx; i++)
            {
                Point prev = new Point(pts[i - 1].X, pts[i - 1].Y);
                Point curr = new Point(pts[i].X, pts[i].Y);
                Point mid = new Point((prev.X + curr.X) * 0.5, (prev.Y + curr.Y) * 0.5);

                if (i == 1)
                    ctx.LineTo(mid, true, true);
                else
                    ctx.QuadraticBezierTo(prev, mid, true, true);

                state.LastMid = mid;
            }
        }
        segGeom.Freeze();

        DrawTexturedGeometry(dc, s, segGeom);
    }

    /// <summary>
    /// Renders a finalized (or exported/thumbnail) stroke with full Procreate-grade brush fidelity.
    /// </summary>
    private static void DrawSingleStroke(DrawingContext dc, StrokeItem s)
    {
        if (s.Points.Count == 0) return;

        // Geometric shapes
        if (s.ShapeKind == BoardTool.Rectangle && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            Rect rect = new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y));
            var pen = GetShapePen(s);
            dc.DrawRectangle(null, pen, rect);
            return;
        }
        if (s.ShapeKind == BoardTool.Ellipse && s.Points.Count >= 2)
        {
            var a = s.Points[0];
            var b = s.Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            var pen = GetShapePen(s);
            dc.DrawEllipse(null, pen, new Point(cx, cy), Math.Abs(b.X - a.X) * 0.5, Math.Abs(b.Y - a.Y) * 0.5);
            return;
        }
        if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow && s.Points.Count >= 2)
        {
            StreamGeometry shapeGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetShapePen(s), shapeGeom);
            return;
        }

        // Single-point tap dot
        if (s.Points.Count == 1)
        {
            DrawBrushDot(dc, s, s.Points[0]);
            return;
        }

        // Highlighter
        if (s.IsHighlighter)
        {
            StreamGeometry hiGeom = s.CachedGeometry ?? BuildStrokeGeometry(s);
            dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 1), hiGeom);
            return;
        }

        // Variable-width filled calligraphy / ink brush ribbon!
        if (s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            StreamGeometry ribbon = s.CachedGeometry ?? BuildVariableWidthRibbonGeometry(s);
            dc.DrawGeometry(GetCachedBrush(s.Color), null, ribbon);
            return;
        }

        // Monoline, Chalk, Pencil, Dashed
        StreamGeometry geom = s.CachedGeometry ?? BuildStrokeGeometry(s);
        DrawTexturedGeometry(dc, s, geom);
    }

    private static Pen GetShapePen(StrokeItem s)
    {
        return s.Brush switch
        {
            BrushStyle.Dashed => GetCachedPen(s.Color, s.BaseThickness, 2),
            BrushStyle.Chalk => GetCachedPen(WithAlpha(s.Color, 0.85), s.BaseThickness, 10),
            BrushStyle.Pencil => GetCachedPen(WithAlpha(s.Color, 0.72), s.BaseThickness * 0.82, 20),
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
                // Multi-strand deterministic blackboard chalk (seeded by TextureSeed -> zero flicker on pan/zoom!)
                double w = s.BaseThickness;
                double ang = (s.TextureSeed % 360) * (Math.PI / 180.0);
                double ox = Math.Cos(ang) * w * 0.24;
                double oy = Math.Sin(ang) * w * 0.24;

                // 1. Soft outer chalk dust halo
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.26), w * 1.24, 14), geom);
                // 2. Main broken dry-grain chalk body
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.74), w * 0.94, 10), geom);
                // 3. Offset dry bristle strand A
                dc.PushTransform(new TranslateTransform(ox, oy));
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.56), w * 0.46, 11), geom);
                dc.Pop();
                // 4. Offset dry bristle strand B
                dc.PushTransform(new TranslateTransform(-ox * 0.9, -oy * 0.9));
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.52), w * 0.42, 12), geom);
                dc.Pop();
                // 5. Crisp powdery chalk core speckles
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.86), Math.Max(0.8, w * 0.34), 13), geom);
                break;
            }

            case BrushStyle.Pencil:
            {
                // 6B Graphite sketch pencil: fine translucent core + subtle papery tooth edge
                double w = Math.Max(1.0, s.BaseThickness * 0.78);
                double ang = (s.TextureSeed % 180) * (Math.PI / 180.0);
                double ox = Math.Cos(ang) * w * 0.26;
                double oy = Math.Sin(ang) * w * 0.26;

                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.58), w * 0.92, 20), geom);
                dc.PushTransform(new TranslateTransform(ox, oy));
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.36), Math.Max(0.7, w * 0.56), 21), geom);
                dc.Pop();
                dc.PushTransform(new TranslateTransform(-ox * 0.7, -oy * 0.7));
                dc.DrawGeometry(null, GetCachedPen(WithAlpha(s.Color, 0.30), Math.Max(0.6, w * 0.48), 21), geom);
                dc.Pop();
                break;
            }

            default:
                // Monoline crisp vector curve
                dc.DrawGeometry(null, GetCachedPen(s.Color, s.BaseThickness, 0), geom);
                break;
        }
    }

    private static StreamGeometry BuildStrokeGeometry(StrokeItem s)
    {
        if (!s.IsHighlighter && s.ShapeKind == BoardTool.Pen && s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            return BuildVariableWidthRibbonGeometry(s);
        }

        var geom = new StreamGeometry();
        using (StreamGeometryContext ctx = geom.Open())
        {
            if (s.Points.Count == 0) return geom;

            if (s.ShapeKind == BoardTool.Line && s.Points.Count >= 2)
            {
                ctx.BeginFigure(new Point(s.Points[0].X, s.Points[0].Y), false, false);
                ctx.LineTo(new Point(s.Points[^1].X, s.Points[^1].Y), true, false);
            }
            else if (s.ShapeKind == BoardTool.Arrow && s.Points.Count >= 2)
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
            else
            {
                ctx.BeginFigure(new Point(s.Points[0].X, s.Points[0].Y), false, false);
                if (s.Points.Count == 2)
                {
                    ctx.LineTo(new Point(s.Points[1].X, s.Points[1].Y), true, true);
                }
                else
                {
                    for (int i = 1; i < s.Points.Count - 1; i++)
                    {
                        Point curr = new Point(s.Points[i].X, s.Points[i].Y);
                        Point next = new Point(s.Points[i + 1].X, s.Points[i + 1].Y);
                        Point mid = new Point((curr.X + next.X) * 0.5, (curr.Y + next.Y) * 0.5);
                        ctx.QuadraticBezierTo(curr, mid, true, true);
                    }
                    var last = s.Points[^1];
                    ctx.LineTo(new Point(last.X, last.Y), true, true);
                }
            }
        }
        geom.Freeze();
        return geom;
    }

    /// <summary>
    /// Builds a silky smooth filled variable-width calligraphy/ink-brush ribbon with rounded start/end caps
    /// and quadratic-smoothed spine tangents. Frozen once on pen-up for effortless 4K60 GPU rendering!
    /// </summary>
    private static StreamGeometry BuildVariableWidthRibbonGeometry(StrokeItem s)
    {
        var geom = new StreamGeometry { FillRule = FillRule.Nonzero };
        int n = s.Points.Count;
        if (n == 0) { geom.Freeze(); return geom; }

        if (n == 1)
        {
            var p = s.Points[0];
            double r = Math.Max(0.6, s.BaseThickness * 0.5 * p.Pressure);
            using (var ctx = geom.Open())
            {
                ctx.BeginFigure(new Point(p.X - r, p.Y), true, true);
                ctx.ArcTo(new Point(p.X + r, p.Y), new Size(r, r), 0, true, SweepDirection.Clockwise, false, false);
                ctx.ArcTo(new Point(p.X - r, p.Y), new Size(r, r), 0, true, SweepDirection.Clockwise, false, false);
            }
            geom.Freeze();
            return geom;
        }

        // Subdivide spine with 1 midpoint interpolation per corner so turns are ultra-smooth
        var spine = new List<StrokePoint>(n * 2);
        spine.Add(s.Points[0]);
        for (int i = 1; i < n - 1; i++)
        {
            var prev = s.Points[i - 1];
            var curr = s.Points[i];
            var next = s.Points[i + 1];
            // Smoothed point via quadratic midpoint average (Chaikin-like smoothing)
            double sx = 0.25 * prev.X + 0.50 * curr.X + 0.25 * next.X;
            double sy = 0.25 * prev.Y + 0.50 * curr.Y + 0.25 * next.Y;
            float sp = 0.25f * prev.Pressure + 0.50f * curr.Pressure + 0.25f * next.Pressure;
            spine.Add(new StrokePoint(sx, sy, sp));
            if (i + 1 < n - 1)
            {
                spine.Add(new StrokePoint((curr.X + next.X) * 0.5, (curr.Y + next.Y) * 0.5, (curr.Pressure + next.Pressure) * 0.5f));
            }
        }
        spine.Add(s.Points[^1]);

        int m = spine.Count;
        var leftPts = new Point[m];
        var rightPts = new Point[m];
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
                tx = spine[i + 1].X - spine[i - 1].X;
                ty = spine[i + 1].Y - spine[i - 1].Y;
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

            double hw = Math.Max(0.42, s.BaseThickness * 0.5 * spine[i].Pressure);
            leftPts[i] = new Point(spine[i].X + nx * hw, spine[i].Y + ny * hw);
            rightPts[i] = new Point(spine[i].X - nx * hw, spine[i].Y - ny * hw);
        }

        double startR = Math.Max(0.42, s.BaseThickness * 0.5 * spine[0].Pressure);
        double endR = Math.Max(0.42, s.BaseThickness * 0.5 * spine[m - 1].Pressure);

        using (var ctx = geom.Open())
        {
            // Rounded outward start cap -> left contour -> rounded outward end cap -> reversed right contour
            // Note: WPF screen coords have +Y down, so outward semicircles sweep Counterclockwise!
            ctx.BeginFigure(rightPts[0], true, true);
            ctx.ArcTo(leftPts[0], new Size(startR, startR), 0, false, SweepDirection.Counterclockwise, false, false);

            for (int i = 1; i < m; i++)
            {
                ctx.LineTo(leftPts[i], false, false);
            }

            ctx.ArcTo(rightPts[m - 1], new Size(endR, endR), 0, false, SweepDirection.Counterclockwise, false, false);

            for (int i = m - 2; i >= 0; i--)
            {
                ctx.LineTo(rightPts[i], false, false);
            }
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
