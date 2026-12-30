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
        double factor = e.Delta > 0 ? 1.14 : 1.0 / 1.14;
        ZoomBySmooth(factor, e.GetPosition(this));
        e.Handled = true;
    }

    #endregion

}
