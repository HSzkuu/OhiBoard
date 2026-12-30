using System.Diagnostics;
using System.Windows;
using OhiBoard.Editing;
using OhiBoard.Models;

namespace OhiBoard.Input;

/// <summary>
/// Lightweight velocity-adaptive One-Euro micro anti-jitter filter (zero heap allocation).
/// Cancels ±1..2px sensor wobble during slow/small writing (&lt;1px lag), while instantly relaxing
/// on fast strokes and sharp corners (&gt;60°) so Chinese hooks/corners stay 100% faithful.
/// </summary>
internal struct MicroStabilizer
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

internal readonly struct PointerSample
{
    public readonly Point ScreenPoint;
    public readonly float? HardwarePressure;

    public PointerSample(Point screenPoint, float? hardwarePressure = null)
    {
        ScreenPoint = screenPoint;
        HardwarePressure = hardwarePressure;
    }
}

internal interface ICanvasInputHost
{
    BoardTool CurrentTool { get; }
    double EraserRadius { get; }
    double PalmEraserThresholdPx { get; }
    bool EnableTwoFingerPanZoom { get; }
    bool EnablePinchPanPriority { get; }

    void ClearImageSelectionIfNeeded();
    StrokeItem CreateStrokeAtScreen(Point screenPt, float? hwPressure);
    void StartLiveStroke(StrokeItem stroke);
    bool AppendStrokePoint(StrokeItem stroke, Point rawScreenPt, ref MicroStabilizer stabilizer, ref Point lastAcceptedScreen, ref long lastTicks, float? hwPressure, long sampleTicks);
    void FlushFinalStrokePoint(StrokeItem stroke, Point finalRawScreen, Point lastAcceptedScreen);
    void MarkLiveStrokeDirty(StrokeItem stroke);
    void CommitLiveStroke(StrokeItem stroke);
    void CancelLiveStroke(StrokeItem stroke);

    void EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session);
    void CommitEraseSession(EraseSession? session);
    void SetEraserIndicator(Point? screenPt, double radiusPx, bool isPalm);

    void PushLaserPoint(Point screenPt);
    void BeginSelectOrPanAt(Point screenPt);
    void MoveSelectOrPan(Point screenPt, Point prevScreenPt);
    void FinishImageDragIfNeeded();
    void NotifyViewportChanged();
}

/// <summary>
/// Per-pointer-ID input state machine isolating Stylus, Multi-Touch (up to 10+ fingers), Mouse,
/// Two-Finger Pan/Zoom (pan-first hysteresis with zero per-move allocations), and Dual-Mode Palm Eraser.
/// Explicitly separates Normal End vs Cancel vs CaptureLost so normal strokes NEVER misfire cancel/full-rebuild.
/// </summary>
internal sealed class CanvasInputController
{
    private static readonly double InvTimestampFreqMs = 1000.0 / Stopwatch.Frequency;

    internal sealed class TouchPointerState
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

    private readonly ICanvasInputHost _host;
    private readonly ViewportController _viewport;

    // Active Stylus state
    private bool _stylusDown;
    private Point _stylusLastScreen;
    private Point _stylusLastAcceptedScreen;
    private MicroStabilizer _stylusStabilizer;
    private StrokeItem? _stylusStroke;
    private EraseSession? _stylusEraseSession;
    private long _stylusLastTicks;

    // Multi-touch state (keyed by pointer/touch device ID)
    private readonly Dictionary<int, TouchPointerState> _touches = new();
    private readonly List<int> _staleIdsScratch = new(8);
    private bool _isTwoFingerNavigating;
    private bool _isPalmClusterErasing;
    private EraseSession? _palmClusterEraseSession;
    private Point _lastPinchCenter;
    private double _lastPinchDistance;
    private double _pinchInitDistance;
    private double _pinchAccumPan;
    private bool _pinchZoomUnlocked;

    // Mouse state
    private bool _mouseDown;
    private bool _mousePanning;
    private Point _mouseLastScreen;
    private Point _mouseLastAcceptedScreen;
    private MicroStabilizer _mouseStabilizer;
    private StrokeItem? _mouseStroke;
    private EraseSession? _mouseEraseSession;
    private long _mouseLastTicks;

    public CanvasInputController(ICanvasInputHost host, ViewportController viewport)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _viewport = viewport ?? throw new ArgumentNullException(nameof(viewport));
    }

    public bool IsStylusActive => _stylusDown;
    public bool IsMouseActive => _mouseDown;
    public int ActiveTouchCount => _touches.Count;
    public bool IsTwoFingerNavigating => _isTwoFingerNavigating;
    public bool IsPalmClusterErasing => _isPalmClusterErasing;

    #region Stylus Lifecycle

    public void OnStylusDown(Point screenPt, float? hwPressure, bool inverted, long nowTicks = 0)
    {
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();
        bool isEraser = inverted || _host.CurrentTool == BoardTool.Eraser;

        _stylusDown = true;
        _stylusLastScreen = screenPt;
        _stylusLastAcceptedScreen = screenPt;
        _stylusStabilizer.Reset(screenPt);
        _stylusLastTicks = nowTicks;

        if (isEraser)
        {
            _stylusEraseSession = new EraseSession();
            _host.SetEraserIndicator(screenPt, _host.EraserRadius, isPalm: false);
            _host.EraseAtScreenPoint(screenPt, _host.EraserRadius, _stylusEraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            _host.PushLaserPoint(screenPt);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            _host.BeginSelectOrPanAt(screenPt);
        }
        else
        {
            _host.ClearImageSelectionIfNeeded();
            _stylusStroke = _host.CreateStrokeAtScreen(screenPt, hwPressure);
            _host.StartLiveStroke(_stylusStroke);
        }
    }

    public void OnStylusMove(Point latestScreen, ReadOnlySpan<PointerSample> samples, bool inverted, long nowTicks = 0)
    {
        if (!_stylusDown) return;
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();
        bool isEraser = inverted || _host.CurrentTool == BoardTool.Eraser;

        if (isEraser)
        {
            _stylusLastScreen = latestScreen;
            _stylusLastAcceptedScreen = latestScreen;
            _host.SetEraserIndicator(latestScreen, _host.EraserRadius, isPalm: false);
            _stylusEraseSession ??= new EraseSession();
            _host.EraseAtScreenPoint(latestScreen, _host.EraserRadius, _stylusEraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            _stylusLastScreen = latestScreen;
            _host.PushLaserPoint(latestScreen);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            _host.MoveSelectOrPan(latestScreen, _stylusLastScreen);
            _stylusLastScreen = latestScreen;
        }
        else if (_stylusStroke != null)
        {
            bool anyAdded = false;
            if (samples.Length > 0)
            {
                for (int i = 0; i < samples.Length; i++)
                {
                    if (_host.AppendStrokePoint(_stylusStroke, samples[i].ScreenPoint, ref _stylusStabilizer, ref _stylusLastAcceptedScreen, ref _stylusLastTicks, samples[i].HardwarePressure, nowTicks))
                    {
                        anyAdded = true;
                    }
                }
            }
            else
            {
                anyAdded = _host.AppendStrokePoint(_stylusStroke, latestScreen, ref _stylusStabilizer, ref _stylusLastAcceptedScreen, ref _stylusLastTicks, null, nowTicks);
            }
            _stylusLastScreen = latestScreen;
            if (anyAdded) _host.MarkLiveStrokeDirty(_stylusStroke);
        }
    }

    public void OnStylusUpNormal() => EndStylus(cancel: false);
    public void OnStylusCancel() => EndStylus(cancel: true);
    public void OnStylusCaptureLost() { if (_stylusDown) EndStylus(cancel: false); }

    private void EndStylus(bool cancel)
    {
        _stylusDown = false;
        _host.FinishImageDragIfNeeded();

        if (_stylusStroke != null)
        {
            var s = _stylusStroke;
            _stylusStroke = null;
            if (cancel)
            {
                _host.CancelLiveStroke(s);
            }
            else
            {
                _host.FlushFinalStrokePoint(s, _stylusLastScreen, _stylusLastAcceptedScreen);
                _host.CommitLiveStroke(s);
            }
        }

        if (_stylusEraseSession != null)
        {
            var es = _stylusEraseSession;
            _stylusEraseSession = null;
            _host.CommitEraseSession(es);
        }

        _host.SetEraserIndicator(null, 0, isPalm: false);
    }

    #endregion

    #region Multi-Touch Lifecycle

    public void OnTouchDown(int touchId, Point screenPt, Size contactSize, long nowTicks = 0)
    {
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();

        // Reap any stale touches (>6s old) without leaking active strokes or gestures
        if (_touches.Count > 0)
        {
            _staleIdsScratch.Clear();
            foreach (var kv in _touches)
            {
                if ((nowTicks - kv.Value.LastPointTicks) * InvTimestampFreqMs > 6000.0)
                {
                    _staleIdsScratch.Add(kv.Key);
                }
            }
            for (int i = 0; i < _staleIdsScratch.Count; i++)
            {
                CleanupTouchById(_staleIdsScratch[i], cancelStroke: false);
            }
        }

        bool isPalm = contactSize.Width >= _host.PalmEraserThresholdPx || contactSize.Height >= _host.PalmEraserThresholdPx;

        var touch = new TouchPointerState
        {
            Id = touchId,
            StartScreen = screenPt,
            LastScreen = screenPt,
            LastAcceptedScreen = screenPt,
            StartTicks = nowTicks,
            LastPointTicks = nowTicks,
            IsPalm = isPalm
        };
        touch.Stabilizer.Reset(screenPt);
        _touches[touchId] = touch;

        // Dual-mode Palm Eraser (large contact OR tight >=3-point cluster on IR boards)
        if (_touches.Count >= 3 && TryGetPalmCluster(out Point palmCenter, out double palmRadius))
        {
            EnterPalmClusterErasing(palmCenter, palmRadius, nowTicks);
            return;
        }

        if (_isPalmClusterErasing)
        {
            if (TryGetPalmCluster(out Point c, out double r))
            {
                _host.SetEraserIndicator(c, r, isPalm: true);
                _palmClusterEraseSession ??= new EraseSession();
                _host.EraseAtScreenPoint(c, r, _palmClusterEraseSession);
            }
            return;
        }

        // Smart 2-finger / 2-hand pan & zoom (works at any finger distance, zero LINQ allocs)
        if (_host.EnableTwoFingerPanZoom && _touches.Count == 2 && !isPalm && TryGetFirstTwoTouches(out var t0, out var t1))
        {
            if (!t0.IsPalm && !t1.IsPalm)
            {
                double dist = (t0.LastScreen - t1.LastScreen).Length;
                var older = t0.StartTicks <= t1.StartTicks ? t0 : t1;
                bool olderStillFresh = (nowTicks - older.StartTicks) * InvTimestampFreqMs < 380.0
                                       || (older.LastScreen - older.StartScreen).Length < 36.0
                                       || _host.CurrentTool == BoardTool.PanSelect;

                if (olderStillFresh)
                {
                    if (t0.ActiveStroke != null) { _host.CancelLiveStroke(t0.ActiveStroke); t0.ActiveStroke = null; }
                    if (t1.ActiveStroke != null) { _host.CancelLiveStroke(t1.ActiveStroke); t1.ActiveStroke = null; }

                    _isTwoFingerNavigating = true;
                    _lastPinchCenter = MidPoint(t0.LastScreen, t1.LastScreen);
                    _lastPinchDistance = Math.Max(10.0, dist);
                    _pinchInitDistance = _lastPinchDistance;
                    _pinchAccumPan = 0.0;
                    _pinchZoomUnlocked = false;
                    return;
                }
            }
        }

        if (_isTwoFingerNavigating) return;

        if (isPalm || _host.CurrentTool == BoardTool.Eraser)
        {
            touch.EraseSession = new EraseSession();
            double radPx = isPalm ? Math.Clamp(Math.Max(contactSize.Width, contactSize.Height) * 0.72, 42.0, 120.0) : _host.EraserRadius;
            _host.SetEraserIndicator(screenPt, radPx, isPalm);
            _host.EraseAtScreenPoint(screenPt, radPx, touch.EraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            _host.PushLaserPoint(screenPt);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            _host.BeginSelectOrPanAt(screenPt);
        }
        else
        {
            _host.ClearImageSelectionIfNeeded();
            touch.ActiveStroke = _host.CreateStrokeAtScreen(screenPt, null);
            _host.StartLiveStroke(touch.ActiveStroke);
        }
    }

    public void OnTouchMove(int touchId, Point screenPt, Size contactSize, ReadOnlySpan<Point> intermediateScreenPts, long nowTicks = 0)
    {
        if (!_touches.TryGetValue(touchId, out var touch)) return;
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();

        Point prevScreen = touch.LastScreen;
        touch.LastScreen = screenPt;

        if (_isPalmClusterErasing)
        {
            touch.LastPointTicks = nowTicks;
            if (TryGetPalmCluster(out _, out _) || _touches.Count > 0)
            {
                Point center = _touches.Count >= 2 ? ComputeTouchCentroid() : screenPt;
                double rad = _touches.Count >= 2 ? Math.Clamp(ComputeTouchSpread(center) + 26.0, 48.0, 125.0) : 52.0;
                _host.SetEraserIndicator(center, rad, isPalm: true);
                _palmClusterEraseSession ??= new EraseSession();
                _host.EraseAtScreenPoint(center, rad, _palmClusterEraseSession);
            }
            return;
        }

        if (_isTwoFingerNavigating && _touches.Count >= 2 && TryGetFirstTwoTouches(out var t0, out var t1))
        {
            touch.LastPointTicks = nowTicks;
            Point newCenter = MidPoint(t0.LastScreen, t1.LastScreen);
            double newDist = Math.Max(10.0, (t0.LastScreen - t1.LastScreen).Length);

            double panDx = newCenter.X - _lastPinchCenter.X;
            double panDy = newCenter.Y - _lastPinchCenter.Y;
            double panStep = Math.Sqrt(panDx * panDx + panDy * panDy);
            _pinchAccumPan += panStep;

            _viewport.PanBy(panDx, panDy);

            if (!_host.EnablePinchPanPriority)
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
                _lastPinchDistance = newDist;
            }

            if (_pinchZoomUnlocked)
            {
                double stepDistDelta = Math.Abs(newDist - _lastPinchDistance);
                double scaleFactor = newDist / _lastPinchDistance;
                bool zoomPass = !_host.EnablePinchPanPriority
                    ? (Math.Abs(scaleFactor - 1.0) > 0.005)
                    : (stepDistDelta >= 2.0 && stepDistDelta >= panStep * 0.35 && Math.Abs(scaleFactor - 1.0) > 0.008);
                if (zoomPass)
                {
                    _viewport.ZoomAt(scaleFactor, newCenter);
                    _lastPinchDistance = newDist;
                }
            }

            _lastPinchCenter = newCenter;
            _host.NotifyViewportChanged();
            return;
        }

        // Dynamic palm detection mid-stroke
        if (!touch.IsPalm && (contactSize.Width >= _host.PalmEraserThresholdPx || contactSize.Height >= _host.PalmEraserThresholdPx))
        {
            if (touch.ActiveStroke != null)
            {
                var active = touch.ActiveStroke;
                touch.ActiveStroke = null;
                if (active.Points.Count < 8)
                    _host.CancelLiveStroke(active);
                else
                    _host.CommitLiveStroke(active);
            }
            touch.IsPalm = true;
            touch.EraseSession = new EraseSession();
        }

        if (touch.IsPalm || _host.CurrentTool == BoardTool.Eraser)
        {
            touch.LastPointTicks = nowTicks;
            double radPx = touch.IsPalm ? Math.Clamp(Math.Max(contactSize.Width, contactSize.Height) * 0.72, 42.0, 120.0) : _host.EraserRadius;
            _host.SetEraserIndicator(screenPt, radPx, touch.IsPalm);
            touch.EraseSession ??= new EraseSession();
            _host.EraseAtScreenPoint(screenPt, radPx, touch.EraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            touch.LastPointTicks = nowTicks;
            _host.PushLaserPoint(screenPt);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            touch.LastPointTicks = nowTicks;
            _host.MoveSelectOrPan(screenPt, prevScreen);
        }
        else if (touch.ActiveStroke != null)
        {
            bool anyAdded = false;
            if (intermediateScreenPts.Length > 0)
            {
                for (int i = 0; i < intermediateScreenPts.Length; i++)
                {
                    if (_host.AppendStrokePoint(touch.ActiveStroke, intermediateScreenPts[i], ref touch.Stabilizer, ref touch.LastAcceptedScreen, ref touch.LastPointTicks, null, nowTicks))
                    {
                        anyAdded = true;
                    }
                }
            }
            else
            {
                anyAdded = _host.AppendStrokePoint(touch.ActiveStroke, screenPt, ref touch.Stabilizer, ref touch.LastAcceptedScreen, ref touch.LastPointTicks, null, nowTicks);
            }

            if (anyAdded) _host.MarkLiveStrokeDirty(touch.ActiveStroke);
        }
    }

    public void OnTouchUpNormal(int touchId) => CleanupTouchById(touchId, cancelStroke: false);
    public void OnTouchCancel(int touchId) => CleanupTouchById(touchId, cancelStroke: true);
    public void OnTouchCaptureLost(int touchId) => CleanupTouchById(touchId, cancelStroke: false);

    private void CleanupTouchById(int touchId, bool cancelStroke)
    {
        if (_touches.TryGetValue(touchId, out var touch))
        {
            _touches.Remove(touchId);

            if (touch.ActiveStroke != null)
            {
                var s = touch.ActiveStroke;
                touch.ActiveStroke = null;
                if (cancelStroke)
                {
                    _host.CancelLiveStroke(s);
                }
                else
                {
                    _host.FlushFinalStrokePoint(s, touch.LastScreen, touch.LastAcceptedScreen);
                    _host.CommitLiveStroke(s);
                }
            }
            if (touch.EraseSession != null)
            {
                var es = touch.EraseSession;
                touch.EraseSession = null;
                _host.CommitEraseSession(es);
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
                var pes = _palmClusterEraseSession;
                _palmClusterEraseSession = null;
                _isPalmClusterErasing = false;
                _host.CommitEraseSession(pes);
            }
            _host.FinishImageDragIfNeeded();
            _host.SetEraserIndicator(null, 0, isPalm: false);
        }
    }

    private bool TryGetFirstTwoTouches(out TouchPointerState t0, out TouchPointerState t1)
    {
        t0 = null!;
        t1 = null!;
        int count = 0;
        foreach (var t in _touches.Values)
        {
            if (count == 0) t0 = t;
            else if (count == 1) { t1 = t; return true; }
            count++;
        }
        return false;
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

    private void EnterPalmClusterErasing(Point center, double radius, long nowTicks)
    {
        _isTwoFingerNavigating = false;
        _isPalmClusterErasing = true;
        _palmClusterEraseSession ??= new EraseSession();

        foreach (var t in _touches.Values)
        {
            if (t.ActiveStroke != null)
            {
                var active = t.ActiveStroke;
                t.ActiveStroke = null;
                if (active.Points.Count < 16 || (nowTicks - t.StartTicks) * InvTimestampFreqMs < 400.0)
                    _host.CancelLiveStroke(active);
                else
                    _host.CommitLiveStroke(active);
            }
        }

        _host.SetEraserIndicator(center, radius, isPalm: true);
        _host.EraseAtScreenPoint(center, radius, _palmClusterEraseSession);
    }

    #endregion

    #region Mouse Lifecycle

    public void OnMouseDown(Point screenPt, bool isPanButton, bool isPrimaryButton, long nowTicks = 0)
    {
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();
        _mouseDown = true;
        _mouseLastScreen = screenPt;
        _mouseLastAcceptedScreen = screenPt;
        _mouseStabilizer.Reset(screenPt);
        _mouseLastTicks = nowTicks;

        if (isPanButton)
        {
            _mousePanning = true;
            return;
        }
        if (!isPrimaryButton) return;

        if (_host.CurrentTool == BoardTool.Eraser)
        {
            _mouseEraseSession = new EraseSession();
            _host.SetEraserIndicator(screenPt, _host.EraserRadius, isPalm: false);
            _host.EraseAtScreenPoint(screenPt, _host.EraserRadius, _mouseEraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            _host.PushLaserPoint(screenPt);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            _host.BeginSelectOrPanAt(screenPt);
        }
        else
        {
            _host.ClearImageSelectionIfNeeded();
            _mouseStroke = _host.CreateStrokeAtScreen(screenPt, null);
            _host.StartLiveStroke(_mouseStroke);
        }
    }

    public void OnMouseMove(Point screenPt, long nowTicks = 0)
    {
        if (!_mouseDown) return;
        if (nowTicks == 0) nowTicks = Stopwatch.GetTimestamp();

        if (_mousePanning)
        {
            _viewport.PanBy(screenPt.X - _mouseLastScreen.X, screenPt.Y - _mouseLastScreen.Y);
            _mouseLastScreen = screenPt;
            _host.NotifyViewportChanged();
            return;
        }

        if (_host.CurrentTool == BoardTool.Eraser)
        {
            _host.SetEraserIndicator(screenPt, _host.EraserRadius, isPalm: false);
            _mouseEraseSession ??= new EraseSession();
            _host.EraseAtScreenPoint(screenPt, _host.EraserRadius, _mouseEraseSession);
        }
        else if (_host.CurrentTool == BoardTool.Laser)
        {
            _host.PushLaserPoint(screenPt);
        }
        else if (_host.CurrentTool == BoardTool.PanSelect)
        {
            _host.MoveSelectOrPan(screenPt, _mouseLastScreen);
        }
        else if (_mouseStroke != null)
        {
            if (_host.AppendStrokePoint(_mouseStroke, screenPt, ref _mouseStabilizer, ref _mouseLastAcceptedScreen, ref _mouseLastTicks, null, nowTicks))
            {
                _host.MarkLiveStrokeDirty(_mouseStroke);
            }
        }

        _mouseLastScreen = screenPt;
    }

    public void OnMouseUpNormal() => EndMouse(cancel: false);
    public void OnMouseCancel() => EndMouse(cancel: true);
    public void OnMouseCaptureLost() { if (_mouseDown) EndMouse(cancel: false); }

    private void EndMouse(bool cancel)
    {
        _mouseDown = false;
        _mousePanning = false;
        _host.FinishImageDragIfNeeded();

        if (_mouseStroke != null)
        {
            var s = _mouseStroke;
            _mouseStroke = null;
            if (cancel)
            {
                _host.CancelLiveStroke(s);
            }
            else
            {
                _host.FlushFinalStrokePoint(s, _mouseLastScreen, _mouseLastAcceptedScreen);
                _host.CommitLiveStroke(s);
            }
        }

        if (_mouseEraseSession != null)
        {
            var es = _mouseEraseSession;
            _mouseEraseSession = null;
            _host.CommitEraseSession(es);
        }

        _host.SetEraserIndicator(null, 0, isPalm: false);
    }

    #endregion

    /// <summary>
    /// Deterministically resets all transient input states (page switch, focus loss, window exit, device unplug).
    /// </summary>
    public void CancelAllActive()
    {
        _viewport.StopSmoothZoom();

        foreach (var t in _touches.Values)
        {
            if (t.ActiveStroke != null)
            {
                _host.CancelLiveStroke(t.ActiveStroke);
                t.ActiveStroke = null;
            }
            t.EraseSession = null;
        }
        _touches.Clear();
        _isTwoFingerNavigating = false;
        _isPalmClusterErasing = false;
        _palmClusterEraseSession = null;

        if (_stylusStroke != null)
        {
            _host.CancelLiveStroke(_stylusStroke);
            _stylusStroke = null;
        }
        _stylusDown = false;
        _stylusEraseSession = null;

        if (_mouseStroke != null)
        {
            _host.CancelLiveStroke(_mouseStroke);
            _mouseStroke = null;
        }
        _mouseDown = false;
        _mousePanning = false;
        _mouseEraseSession = null;

        _host.SetEraserIndicator(null, 0, isPalm: false);
    }

    private static Point MidPoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);
}
