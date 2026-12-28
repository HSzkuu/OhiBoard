using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Models;

namespace OhiBoard.Controls;

/// <summary>
/// High-performance infinite whiteboard canvas built on WPF's DirectX-backed DrawingVisual compositor.
/// Supports:
/// - Infinite pan & smooth pinch/wheel zoom (0.15x..10x)
/// - Multi-touch simultaneous writing (far-apart fingers write simultaneously; close 2 fingers pan/zoom!)
/// - Automatic palm-size eraser (large touch contact area)
/// - Custom background colors + seamless infinite tiled patterns
/// - Movable, scalable, rotatable pasted camera image cards that stay locked to ink annotations
/// - Freehand pen (velocity-smoothed), highlighter, object eraser, and vector shapes (line/arrow/rect/ellipse)
/// </summary>
public sealed class InfiniteBoardCanvas : FrameworkElement
{
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _backgroundVisual = new();
    private readonly DrawingVisual _contentVisual = new();
    private readonly DrawingVisual _liveStrokeVisual = new();
    private readonly DrawingVisual _overlayVisual = new();

    // Active in-progress strokes rendered on dedicated GPU live layer (O(1) per touch move!)
    private readonly List<StrokeItem> _activeLiveStrokes = new();

    // On-demand render coalescing (zero idle CPU/GPU spin, coalesces 240Hz touch points to 1 flush/frame!)
    private bool _dirtyBg = true;
    private bool _dirtyContent = true;
    private bool _dirtyLive = true;
    private bool _dirtyOverlay = true;
    private bool _renderScheduled;

    // Zero-allocation frozen Brush & Pen caches
    private static readonly Dictionary<uint, SolidColorBrush> BrushCache = new();
    private static readonly Dictionary<(uint ColorKey, int ThickQ, bool Hi), Pen> PenCache = new();

    private BoardPage _page = new();
    private BoardImageItem? _selectedImage;

    // Active tool state
    public BoardTool CurrentTool { get; set; } = BoardTool.Pen;
    public Color PenColor { get; set; } = Colors.White;
    public double PenThickness { get; set; } = 4.0;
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

    // Multi-touch tracking
    private sealed class ActiveTouch
    {
        public int Id;
        public Point StartScreen;
        public Point LastScreen;
        public DateTime StartTime;
        public bool IsPalm;
        public StrokeItem? ActiveStroke;
        public EraseSession? EraseSession;
        public DateTime LastPointTime;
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
    private DateTime _mouseLastTime;

    // Selected image manipulation state
    private enum ImageDragMode { None, Move, ResizeSE, RotateTop }
    private ImageDragMode _imageDragMode = ImageDragMode.None;
    private Point _imageDragStartWorld;
    private double _imgOrigX, _imgOrigY, _imgOrigW, _imgOrigH;

    // Eraser cursor indicator & Laser pointer comet trail
    private Point? _eraserIndicatorScreen;
    private double _eraserIndicatorRadiusPx;
    private bool _eraserIndicatorIsPalm;

    private readonly List<(Point Pt, DateTime Time)> _laserTrail = new();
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
            RedrawAll();
            ViewportChanged?.Invoke();
            DocumentChanged?.Invoke();
        }
    }

    public BoardImageItem? SelectedImage => _selectedImage;

    public InfiniteBoardCanvas()
    {
        // Keep DrawingVisuals in retained native DirectX vector mode (NO fullscreen 4K BitmapCache churn on pan/zoom!)
        _visuals = new VisualCollection(this)
        {
            _backgroundVisual,
            _contentVisual,
            _liveStrokeVisual,
            _overlayVisual
        };

        Focusable = true;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        IsManipulationEnabled = false; // We handle TouchDown/Move/Up directly for zero-latency ink + smart 2-finger pan
        Stylus.SetIsPressAndHoldEnabled(this, false);
        Stylus.SetIsFlicksEnabled(this, false);
        Stylus.SetIsTapFeedbackEnabled(this, false);
        Stylus.SetIsTouchFeedbackEnabled(this, false);

        SizeChanged += (_, _) => RedrawAll();
    }

    private void ScheduleRender()
    {
        if (_renderScheduled) return;
        _renderScheduled = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, FlushDirtyVisuals);
    }

    private void FlushDirtyVisuals()
    {
        _renderScheduled = false;
        if (ActualWidth <= 0 || ActualHeight <= 0) return;

        if (_dirtyBg)
        {
            _dirtyBg = false;
            using DrawingContext dc = _backgroundVisual.RenderOpen();
            DrawBackgroundInto(dc, ActualWidth, ActualHeight, _page.OffsetX, _page.OffsetY, _page.Zoom);
        }
        if (_dirtyContent)
        {
            _dirtyContent = false;
            using DrawingContext dc = _contentVisual.RenderOpen();
            DrawContentInto(dc, ActualWidth, ActualHeight, _page.OffsetX, _page.OffsetY, _page.Zoom);
        }
        if (_dirtyLive)
        {
            _dirtyLive = false;
            using DrawingContext dc = _liveStrokeVisual.RenderOpen();
            DrawLiveStrokesInto(dc, _page.OffsetX, _page.OffsetY, _page.Zoom);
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
        _page.OffsetX = ActualWidth * 0.5;
        _page.OffsetY = ActualHeight * 0.5;
        // If strokes exist near (0,0) or elsewhere, recenter to origin (0,0) at top-left or center cleanly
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
        }
        RedrawAll();
        ViewportChanged?.Invoke();
    }

    public void ZoomBy(double factor, Point? screenAnchor = null)
    {
        Point anchor = screenAnchor ?? new Point(ActualWidth * 0.5, ActualHeight * 0.5);
        Point worldBefore = ScreenToWorld(anchor);
        double newZoom = Math.Clamp(_page.Zoom * factor, 0.15, 10.0);
        _page.Zoom = newZoom;
        _page.OffsetX = anchor.X - worldBefore.X * newZoom;
        _page.OffsetY = anchor.Y - worldBefore.Y * newZoom;
        RedrawAll();
        ViewportChanged?.Invoke();
    }

    public void Undo()
    {
        if (_page.UndoStack.Count == 0) return;
        var act = _page.UndoStack.Pop();
        act.Undo(_page);
        _page.RedoStack.Push(act);
        if (_selectedImage != null && !_page.Images.Contains(_selectedImage))
            _selectedImage = null;
        RedrawContent();
        RedrawOverlay();
        DocumentChanged?.Invoke();
    }

    public void Redo()
    {
        if (_page.RedoStack.Count == 0) return;
        var act = _page.RedoStack.Pop();
        act.Redo(_page);
        _page.UndoStack.Push(act);
        RedrawContent();
        RedrawOverlay();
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
        RedrawContent();
        RedrawOverlay();
        DocumentChanged?.Invoke();
    }

    public void PasteImageInCenter(BitmapSource bitmap)
    {
        if (bitmap == null) return;
        if (bitmap.CanFreeze && !bitmap.IsFrozen) bitmap.Freeze();

        double viewW = ActualWidth > 100 ? ActualWidth : 1280;
        double viewH = ActualHeight > 100 ? ActualHeight : 720;

        // Fit nicely to ~55% of current viewport in world coordinates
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

        RedrawContent();
        RedrawOverlay();
        DocumentChanged?.Invoke();
    }

    public void DeleteSelectedImage()
    {
        if (_selectedImage == null) return;
        var img = _selectedImage;
        _page.Images.Remove(img);
        _page.PushUndo(new RemoveImageAction(img));
        _selectedImage = null;
        RedrawContent();
        RedrawOverlay();
        DocumentChanged?.Invoke();
    }

    public void RotateSelectedImage(double deltaDegrees)
    {
        if (_selectedImage == null) return;
        _selectedImage.RotationDegrees = (_selectedImage.RotationDegrees + deltaDegrees) % 360.0;
        RedrawContent();
        RedrawOverlay();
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
            // Fit all strokes/images neatly into the 16:9 preview card (while keeping natural scale when content fits viewport)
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
        _activeLiveStrokes.Clear();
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
        RedrawLive();
    }

    #region Touch Input (Multi-touch ink + Smart 2-finger pan/zoom + Palm eraser)

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);

        // Purge any orphaned touch IDs whose TouchUp was lost (prevents permanent stuck pinch/palm mode on IR boards!)
        DateTime nowUtc = DateTime.UtcNow;
        if (_touches.Count > 0)
        {
            List<int>? staleIds = null;
            foreach (var kv in _touches)
            {
                if ((nowUtc - kv.Value.LastPointTime).TotalSeconds > 6.0)
                {
                    staleIds ??= new List<int>();
                    staleIds.Add(kv.Key);
                }
            }
            if (staleIds != null)
            {
                foreach (int sid in staleIds)
                {
                    CleanupTouchById(sid);
                }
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
            StartTime = DateTime.UtcNow,
            LastPointTime = DateTime.UtcNow,
            IsPalm = isPalm
        };
        _touches[touch.Id] = touch;

        // Dual-mode Palm Eraser:
        // Mode A: Large single touch contact area (capacitive / HID touch size)
        // Mode B: Tight cluster of >=3 touch points (infrared interactive flat panels often report a flat palm as 3-5 close points!)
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

        // Check if we should enter 2-finger pan/zoom:
        // - In PanSelect mode: any 2 fingers pan & zoom
        // - In Pen/Highlighter/Shape mode: 2 non-palm fingers within 360px of each other (single hand!) pan & zoom,
        //   while fingers > 360px apart allow 2 students to write simultaneously on a classroom interactive board!
        if (EnableTwoFingerPanZoom && _touches.Count == 2 && !isPalm)
        {
            var list = _touches.Values.ToList();
            if (!list[0].IsPalm && !list[1].IsPalm)
            {
                double dist = (list[0].LastScreen - list[1].LastScreen).Length;
                bool closeEnoughForOneHand = dist < 360.0 || CurrentTool == BoardTool.PanSelect;
                bool firstStillFresh = (DateTime.UtcNow - list[0].StartTime).TotalMilliseconds < 280
                                       || (list[0].LastScreen - list[0].StartScreen).Length < 24.0
                                       || CurrentTool == BoardTool.PanSelect;

                if (closeEnoughForOneHand && firstStillFresh)
                {
                    // Cancel any tiny accidental dot started by finger 1
                    foreach (var t in list)
                    {
                        if (t.ActiveStroke != null)
                        {
                            _activeLiveStrokes.Remove(t.ActiveStroke);
                            t.ActiveStroke = null;
                        }
                    }
                    _isTwoFingerNavigating = true;
                    _lastPinchCenter = MidPoint(list[0].LastScreen, list[1].LastScreen);
                    _lastPinchDistance = Math.Max(10.0, dist);
                    RedrawLive();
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
            _selectedImage = null;
            touch.ActiveStroke = CreateStrokeAt(ScreenToWorld(screenPt));
            _activeLiveStrokes.Add(touch.ActiveStroke);
            RedrawLive();
            RedrawOverlay();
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
        touch.LastPointTime = DateTime.UtcNow;

        if (_isPalmClusterErasing)
        {
            if (TryGetPalmCluster(out Point c, out double r) || _touches.Count > 0)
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
            var list = _touches.Values.Take(2).ToList();
            Point newCenter = MidPoint(list[0].LastScreen, list[1].LastScreen);
            double newDist = Math.Max(10.0, (list[0].LastScreen - list[1].LastScreen).Length);

            // Pan by center delta + zoom around new center
            double dx = newCenter.X - _lastPinchCenter.X;
            double dy = newCenter.Y - _lastPinchCenter.Y;
            _page.OffsetX += dx;
            _page.OffsetY += dy;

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
            RedrawAll();
            ViewportChanged?.Invoke();
            e.Handled = true;
            return;
        }

        // Dynamic palm detection mid-stroke (if palm widens after initial touch)
        if (!touch.IsPalm && (tp.Size.Width >= PalmEraserThresholdPx || tp.Size.Height >= PalmEraserThresholdPx))
        {
            if (touch.ActiveStroke != null)
            {
                if (touch.ActiveStroke.Points.Count < 8)
                {
                    _activeLiveStrokes.Remove(touch.ActiveStroke);
                    RedrawLive();
                }
                else
                {
                    FinalizeStroke(touch.ActiveStroke);
                }
                touch.ActiveStroke = null;
            }
            touch.IsPalm = true;
            touch.EraseSession = new EraseSession();
        }

        if (touch.IsPalm || CurrentTool == BoardTool.Eraser)
        {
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
            PushLaserPoint(screenPt);
        }
        else if (CurrentTool == BoardTool.PanSelect)
        {
            MoveSelectOrPan(screenPt, prevScreen);
        }
        else if (touch.ActiveStroke != null)
        {
            AppendStrokePoint(touch.ActiveStroke, ScreenToWorld(screenPt), screenPt, prevScreen, ref touch.LastPointTime);
            RedrawLive();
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
            _eraserIndicatorScreen = null;
            _eraserIndicatorIsPalm = false;
            RedrawOverlay();
        }
    }

    private bool TryGetPalmCluster(out Point center, out double radius)
    {
        center = default;
        radius = 52.0;
        if (_touches.Count < 3) return false;

        Point c = ComputeTouchCentroid();
        double maxDist = ComputeTouchSpread(c);
        // On 65"-86" classroom IR touchscreens, a flat palm spans roughly 60..210px across 3+ points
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

        // Cancel any tiny accidental strokes started right before the palm settled
        DateTime now = DateTime.UtcNow;
        foreach (var t in _touches.Values)
        {
            if (t.ActiveStroke != null)
            {
                if (t.ActiveStroke.Points.Count < 16 || (now - t.StartTime).TotalMilliseconds < 400)
                {
                    _activeLiveStrokes.Remove(t.ActiveStroke);
                }
                else
                {
                    FinalizeStroke(t.ActiveStroke);
                }
                t.ActiveStroke = null;
            }
        }
        RedrawLive();

        _eraserIndicatorScreen = center;
        _eraserIndicatorRadiusPx = radius;
        _eraserIndicatorIsPalm = true;
        EraseAtScreenPoint(center, radius, _palmClusterEraseSession);
        RedrawContent();
        RedrawOverlay();
    }

    #endregion

    #region Mouse Input (Desktop / Mouse testing + Wheel zoom)

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        // Ignore mouse events synthesized by WPF from touch input
        if (e.StylusDevice != null) return;
        base.OnMouseDown(e);
        Focus();
        CaptureMouse();

        Point screenPt = e.GetPosition(this);
        _mouseDown = true;
        _mouseLastScreen = screenPt;
        _mouseLastTime = DateTime.UtcNow;

        // Middle or right button always pans the infinite canvas!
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
            _selectedImage = null;
            _mouseStroke = CreateStrokeAt(ScreenToWorld(screenPt));
            _activeLiveStrokes.Add(_mouseStroke);
            RedrawLive();
            RedrawOverlay();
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
            RedrawAll();
            ViewportChanged?.Invoke();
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
            AppendStrokePoint(_mouseStroke, ScreenToWorld(screenPt), screenPt, _mouseLastScreen, ref _mouseLastTime);
            RedrawLive();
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

        _eraserIndicatorScreen = null;
        RedrawOverlay();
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
        var stroke = new StrokeItem
        {
            Color = isHi ? Color.FromArgb(115, PenColor.R, PenColor.G, PenColor.B) : PenColor,
            BaseThickness = Math.Clamp(thicknessWorld, 1.0, 120.0),
            IsHighlighter = isHi,
            ShapeKind = CurrentTool
        };
        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, 1.0f));
        return stroke;
    }

    private static void AppendStrokePoint(StrokeItem stroke, Point worldPt, Point screenPt, Point prevScreenPt, ref DateTime lastTime)
    {
        if (stroke.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse)
        {
            if (stroke.Points.Count == 1)
                stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, 1.0f));
            else
                stroke.Points[^1] = new StrokePoint(worldPt.X, worldPt.Y, 1.0f);
            stroke.CachedGeometry = null;
            return;
        }

        double distPx = (screenPt - prevScreenPt).Length;
        if (distPx < 2.2) return;

        DateTime now = DateTime.UtcNow;
        double dtMs = Math.Max(4.0, (now - lastTime).TotalMilliseconds);
        lastTime = now;

        // Subtle calligraphic velocity feel: faster strokes slightly thinner, slower slightly thicker
        double speed = distPx / dtMs; // px per ms
        float targetPressure = (float)Math.Clamp(1.18 - speed * 0.22, 0.65, 1.25);
        float prevPressure = stroke.Points.Count > 0 ? stroke.Points[^1].Pressure : 1.0f;
        float smoothPressure = prevPressure * 0.7f + targetPressure * 0.3f;

        stroke.Points.Add(new StrokePoint(worldPt.X, worldPt.Y, smoothPressure));
        stroke.CachedGeometry = null;
    }

    private void FinalizeStroke(StrokeItem stroke)
    {
        _activeLiveStrokes.Remove(stroke);
        stroke.RecomputeBounds();
        stroke.CachedGeometry = BuildStrokeGeometry(stroke);
        _page.Strokes.Add(stroke);
        _page.PushUndo(new AddStrokeAction(stroke));
        RedrawLive();
        RedrawContent();
        DocumentChanged?.Invoke();
    }

    /// <summary>
    /// True partial-area erasing: splits hit strokes (including shapes!) cleanly around the eraser circle
    /// so only the touched portion is erased while preserving crisp infinite-zoom vector geometry.
    /// </summary>
    private void EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session)
    {
        Point worldPt = ScreenToWorld(screenPt);
        double worldRadius = radiusPx / _page.Zoom;
        double sampleStep = Math.Max(2.0, worldRadius * 0.25);
        bool anyChanged = false;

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

            // Remove the hit stroke and replace in-place with surviving sub-stroke fragments
            _page.Strokes.RemoveAt(i);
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
                    ShapeKind = s.IsHighlighter ? BoardTool.Highlighter : BoardTool.Pen
                };
                frag.Points.AddRange(run);
                frag.RecomputeBounds();
                frag.CachedGeometry = BuildStrokeGeometry(frag);
                _page.Strokes.Insert(insertAt++, frag);
                session.CreatedFragments.Add(frag);
            }

            anyChanged = true;
        }

        if (anyChanged)
        {
            RedrawContent();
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
        else if (s.ShapeKind == BoardTool.Line && s.Points.Count >= 2)
        {
            raw.Add(s.Points[0]);
            raw.Add(s.Points[^1]);
        }
        else if (s.ShapeKind == BoardTool.Arrow && s.Points.Count >= 2)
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

        // Check handles of currently selected image first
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

        // Hit-test images top-down
        for (int i = _page.Images.Count - 1; i >= 0; i--)
        {
            var img = _page.Images[i];
            if (img.HitTest(worldPt))
            {
                _selectedImage = img;
                // Bring to front
                _page.Images.RemoveAt(i);
                _page.Images.Add(img);
                _imageDragMode = ImageDragMode.Move;
                _imageDragStartWorld = worldPt;
                _imgOrigX = img.X;
                _imgOrigY = img.Y;
                RedrawContent();
                RedrawOverlay();
                return;
            }
        }

        // Clicked empty space -> deselect image & pan infinite canvas!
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
            RedrawContent();
            RedrawOverlay();
            return;
        }
        if (_selectedImage != null && _imageDragMode == ImageDragMode.ResizeSE)
        {
            Point worldNow = ScreenToWorld(screenPt);
            double aspect = _imgOrigW / Math.Max(1.0, _imgOrigH);
            double newW = Math.Max(80.0 / _page.Zoom, _imgOrigW + (worldNow.X - _imageDragStartWorld.X));
            _selectedImage.Width = newW;
            _selectedImage.Height = newW / aspect;
            RedrawContent();
            RedrawOverlay();
            return;
        }

        // Infinite canvas pan
        _page.OffsetX += screenPt.X - prevScreenPt.X;
        _page.OffsetY += screenPt.Y - prevScreenPt.Y;
        RedrawAll();
        ViewportChanged?.Invoke();
    }

    private Rect GetImageScreenRect(BoardImageItem img)
    {
        Point tl = WorldToScreen(new Point(img.X, img.Y));
        return new Rect(tl.X, tl.Y, img.Width * _page.Zoom, img.Height * _page.Zoom);
    }

    private static Point MidPoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

    #endregion

    #region Hardware-Accelerated DrawingVisual Rendering

    public void RedrawAll()
    {
        _dirtyBg = true;
        _dirtyContent = true;
        _dirtyLive = true;
        _dirtyOverlay = true;
        ScheduleRender();
    }

    private void RedrawBackground() { _dirtyBg = true; ScheduleRender(); }
    private void RedrawContent() { _dirtyContent = true; ScheduleRender(); }
    private void RedrawLive() { _dirtyLive = true; ScheduleRender(); }
    private void RedrawOverlay() { _dirtyOverlay = true; ScheduleRender(); }

    private void DrawOverlayVisualNow()
    {
        using DrawingContext dc = _overlayVisual.RenderOpen();

        // Selected image manipulation frame & touch handles
        if (_selectedImage != null && CurrentTool == BoardTool.PanSelect)
        {
            Rect r = GetImageScreenRect(_selectedImage);
            var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(59, 130, 246)), 2.5)
            {
                DashStyle = DashStyles.Dash
            };
            dc.DrawRectangle(null, borderPen, r);

            // Resize handle (bottom-right)
            var blueBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            var whitePen = new Pen(Brushes.White, 2);
            dc.DrawEllipse(blueBrush, whitePen, r.BottomRight, 14, 14);

            // Delete handle (top-right, red X)
            var redBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            Point delPt = new Point(r.Right, r.Top);
            dc.DrawEllipse(redBrush, whitePen, delPt, 14, 14);
            dc.DrawLine(whitePen, new Point(delPt.X - 5, delPt.Y - 5), new Point(delPt.X + 5, delPt.Y + 5));
            dc.DrawLine(whitePen, new Point(delPt.X + 5, delPt.Y - 5), new Point(delPt.X - 5, delPt.Y + 5));

            // Rotate 90° handle (top-center)
            Point rotPt = new Point(r.Left + r.Width * 0.5, r.Top - 28);
            dc.DrawLine(new Pen(blueBrush, 2), new Point(rotPt.X, r.Top), rotPt);
            dc.DrawEllipse(blueBrush, whitePen, rotPt, 14, 14);
            var rotText = new FormattedText("↻", System.Globalization.CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight, new Typeface("Segoe UI"), 15, Brushes.White, 1.0);
            dc.DrawText(rotText, new Point(rotPt.X - rotText.Width * 0.5, rotPt.Y - rotText.Height * 0.5));
        }

        // Eraser / palm eraser visual ring
        if (_eraserIndicatorScreen.HasValue)
        {
            Point pt = _eraserIndicatorScreen.Value;
            var ringPen = new Pen(new SolidColorBrush(_eraserIndicatorIsPalm ? Color.FromArgb(230, 59, 130, 246) : Color.FromArgb(215, 255, 255, 255)), 2.2);
            var fill = new SolidColorBrush(_eraserIndicatorIsPalm ? Color.FromArgb(45, 59, 130, 246) : Color.FromArgb(45, 255, 100, 100));
            dc.DrawEllipse(fill, ringPen, pt, _eraserIndicatorRadiusPx, _eraserIndicatorRadiusPx);

            if (_eraserIndicatorIsPalm)
            {
                var label = new FormattedText("手掌擦", System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, new Typeface("Microsoft YaHei UI"), 12,
                    new SolidColorBrush(Color.FromArgb(220, 255, 255, 255)), 1.0);
                dc.DrawText(label, new Point(pt.X - label.Width * 0.5, pt.Y - label.Height * 0.5));
            }
        }

        // Glowing red Laser Pointer comet trail (auto-fades in ~0.85s)
        if (_laserTrail.Count > 0)
        {
            DateTime now = DateTime.UtcNow;
            for (int i = 1; i < _laserTrail.Count; i++)
            {
                double age = (now - _laserTrail[i].Time).TotalMilliseconds;
                double life = 1.0 - age / 850.0;
                if (life <= 0) continue;
                byte alpha = (byte)Math.Clamp((int)(life * 220), 0, 220);
                var glowPen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(alpha / 2), 239, 68, 68)), 9.0 * life + 2.0)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                var corePen = new Pen(new SolidColorBrush(Color.FromArgb(alpha, 255, 235, 235)), 3.2 * life + 0.8)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                dc.DrawLine(glowPen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
                dc.DrawLine(corePen, _laserTrail[i - 1].Pt, _laserTrail[i].Pt);
            }

            var head = _laserTrail[^1];
            double headAge = (now - head.Time).TotalMilliseconds;
            if (headAge < 350)
            {
                dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(90, 239, 68, 68)), null, head.Pt, 14, 14);
                dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(239, 68, 68)), null, head.Pt, 6.5, 6.5);
                dc.DrawEllipse(Brushes.White, null, head.Pt, 2.8, 2.8);
            }
        }
    }

    private void PushLaserPoint(Point screenPt)
    {
        DateTime now = DateTime.UtcNow;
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
                DateTime t = DateTime.UtcNow;
                _laserTrail.RemoveAll(p => (t - p.Time).TotalMilliseconds > 850);
                RedrawOverlay();
                if (_laserTrail.Count == 0) _laserFadeTimer.Stop();
            };
        }
        if (!_laserFadeTimer.IsEnabled) _laserFadeTimer.Start();
        RedrawOverlay();
    }

    private void DrawBackgroundInto(DrawingContext dc, double width, double height, double offsetX, double offsetY, double zoom)
        => DrawBackgroundForPage(dc, _page, width, height, offsetX, offsetY, zoom);

    private static void DrawBackgroundForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        dc.DrawRectangle(GetCachedBrush(page.BackgroundColor), null, new Rect(0, 0, width, height));

        if (page.Pattern == BackgroundPattern.None) return;

        // Adaptive pattern contrast based on background luminance
        double lum = 0.299 * page.BackgroundColor.R + 0.587 * page.BackgroundColor.G + 0.114 * page.BackgroundColor.B;
        Color lineColor = lum < 128 ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(42, 30, 41, 59);
        Color strongColor = lum < 128 ? Color.FromArgb(95, 255, 255, 255) : Color.FromArgb(90, 30, 41, 59);
        Color accentColor = lum < 128 ? Color.FromArgb(90, 248, 113, 113) : Color.FromArgb(90, 220, 38, 38);

        var linePen = new Pen(GetCachedBrush(lineColor), 1.0); linePen.Freeze();
        var strongPen = new Pen(GetCachedBrush(strongColor), 1.5); strongPen.Freeze();
        var dashedPen = new Pen(GetCachedBrush(lineColor), 1.0) { DashStyle = DashStyles.Dash }; dashedPen.Freeze();
        var accentPen = new Pen(GetCachedBrush(accentColor), 1.2); accentPen.Freeze();

        // Single-call GPU DrawingBrush tiling (1 GPU draw call across entire 4K screen instead of 4000 CPU draw calls!)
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

    private void DrawContentInto(DrawingContext dc, double width, double height, double offsetX, double offsetY, double zoom)
        => DrawContentForPage(dc, _page, width, height, offsetX, offsetY, zoom);

    private static void DrawContentForPage(DrawingContext dc, BoardPage page, double width, double height, double offsetX, double offsetY, double zoom)
    {
        if (width <= 0 || height <= 0) return;

        Rect visibleWorld = new Rect(
            -offsetX / zoom,
            -offsetY / zoom,
            width / zoom,
            height / zoom);

        var transform = new MatrixTransform(new Matrix(zoom, 0, 0, zoom, offsetX, offsetY));
        transform.Freeze();
        dc.PushTransform(transform);

        // 1. Draw pasted camera image cards (underneath ink so teachers can annotate right on top!)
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

        // 2. Draw all visible vector strokes (using cached frozen Brush/Pen + StreamGeometry)
        foreach (var s in page.Strokes)
        {
            if (s.Points.Count == 0) continue;
            if (!s.Bounds.IsEmpty && !s.Bounds.IntersectsWith(visibleWorld)) continue;
            DrawSingleStroke(dc, s);
        }

        dc.Pop();
    }

    private void DrawLiveStrokesInto(DrawingContext dc, double offsetX, double offsetY, double zoom)
    {
        if (_activeLiveStrokes.Count == 0) return;

        var transform = new MatrixTransform(new Matrix(zoom, 0, 0, zoom, offsetX, offsetY));
        transform.Freeze();
        dc.PushTransform(transform);

        foreach (var s in _activeLiveStrokes)
        {
            if (s.Points.Count > 0) DrawSingleStroke(dc, s);
        }

        dc.Pop();
    }

    private static SolidColorBrush GetCachedBrush(Color c)
    {
        uint key = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (!BrushCache.TryGetValue(key, out var b))
        {
            if (BrushCache.Count > 256) BrushCache.Clear();
            b = new SolidColorBrush(c);
            b.Freeze();
            BrushCache[key] = b;
        }
        return b;
    }

    private static Pen GetCachedPen(Color c, double thickness, bool isHighlighter)
    {
        uint colorKey = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        int thickQ = (int)Math.Round(thickness * 4.0);
        var key = (colorKey, thickQ, isHighlighter);
        if (!PenCache.TryGetValue(key, out var pen))
        {
            if (PenCache.Count > 512) PenCache.Clear();
            pen = new Pen(GetCachedBrush(c), thickness)
            {
                StartLineCap = isHighlighter ? PenLineCap.Flat : PenLineCap.Round,
                EndLineCap = isHighlighter ? PenLineCap.Flat : PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            PenCache[key] = pen;
        }
        return pen;
    }

    private static void DrawSingleStroke(DrawingContext dc, StrokeItem s)
    {
        if (s.ShapeKind == BoardTool.Rectangle && s.Points.Count >= 2)
        {
            var pen = GetCachedPen(s.Color, s.BaseThickness, false);
            var a = s.Points[0];
            var b = s.Points[^1];
            dc.DrawRectangle(null, pen, new Rect(new Point(a.X, a.Y), new Point(b.X, b.Y)));
            return;
        }
        if (s.ShapeKind == BoardTool.Ellipse && s.Points.Count >= 2)
        {
            var pen = GetCachedPen(s.Color, s.BaseThickness, false);
            var a = s.Points[0];
            var b = s.Points[^1];
            double cx = (a.X + b.X) * 0.5;
            double cy = (a.Y + b.Y) * 0.5;
            dc.DrawEllipse(null, pen, new Point(cx, cy), Math.Abs(b.X - a.X) * 0.5, Math.Abs(b.Y - a.Y) * 0.5);
            return;
        }

        if (s.Points.Count == 1)
        {
            double r = s.BaseThickness * 0.5;
            dc.DrawEllipse(GetCachedBrush(s.Color), null, new Point(s.Points[0].X, s.Points[0].Y), r, r);
            return;
        }

        StreamGeometry geom = s.CachedGeometry ?? BuildStrokeGeometry(s);
        var strokePen = GetCachedPen(s.Color, s.BaseThickness, s.IsHighlighter);
        dc.DrawGeometry(null, strokePen, geom);
    }

    private static StreamGeometry BuildStrokeGeometry(StrokeItem s)
    {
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
                // Quadratic midpoint smoothing for buttery-smooth handwriting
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

    private static Vector RotateVector(Vector v, double radians)
    {
        double c = Math.Cos(radians);
        double s = Math.Sin(radians);
        return new Vector(v.X * c - v.Y * s, v.X * s + v.Y * c);
    }

    #endregion
}
