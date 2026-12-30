using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using OhiBoard.Editing;
using OhiBoard.Input;
using OhiBoard.Models;
using OhiBoard.Rendering.Direct3D11;

namespace OhiBoard.Controls;

public sealed partial class InfiniteBoardCanvas
{
    // Reusable zero-alloc buffers for intermediate Stylus/Touch packets (avoids heap allocs at 240Hz!)
    private PointerSample[] _stylusSampleScratch = new PointerSample[32];
    private Point[] _touchSampleScratch = new Point[32];

    #region ICanvasInputHost Explicit Implementation

    void ICanvasInputHost.ClearImageSelectionIfNeeded()
    {
        if (_selectedImage != null)
        {
            _selectedImage = null;
            RedrawOverlay();
        }
    }

    StrokeItem ICanvasInputHost.CreateStrokeAtScreen(Point screenPt, float? hwPressure)
        => CreateStrokeAt(ScreenToWorld(screenPt), hwPressure);

    void ICanvasInputHost.StartLiveStroke(StrokeItem stroke) => StartLiveStroke(stroke);

    bool ICanvasInputHost.AppendStrokePoint(
        StrokeItem stroke,
        Point rawScreenPt,
        ref MicroStabilizer stabilizer,
        ref Point lastAcceptedScreen,
        ref long lastTicks,
        float? hwPressure,
        long sampleTicks)
        => AppendStrokePoint(stroke, rawScreenPt, ref stabilizer, ref lastAcceptedScreen, ref lastTicks, hwPressure, sampleTicks);

    void ICanvasInputHost.FlushFinalStrokePoint(StrokeItem stroke, Point finalRawScreen, Point lastAcceptedScreen)
        => FlushFinalStrokePoint(stroke, finalRawScreen, lastAcceptedScreen);

    void ICanvasInputHost.MarkLiveStrokeDirty(StrokeItem stroke) => MarkLiveStrokeDirty(stroke);
    void ICanvasInputHost.CommitLiveStroke(StrokeItem stroke) => FinalizeStroke(stroke);
    void ICanvasInputHost.CancelLiveStroke(StrokeItem stroke) => CancelLiveStroke(stroke);

    void ICanvasInputHost.EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session)
        => EraseAtScreenPoint(screenPt, radiusPx, session);

    void ICanvasInputHost.CommitEraseSession(EraseSession? session)
    {
        if (_editor.CommitEraseSession(session).DocumentDirty)
        {
            DocumentChanged?.Invoke();
        }
    }

    void ICanvasInputHost.SetEraserIndicator(Point? screenPt, double radiusPx, bool isPalm)
    {
        bool changed = _eraserIndicatorScreen != screenPt
                       || Math.Abs(_eraserIndicatorRadiusPx - radiusPx) > 0.25
                       || _eraserIndicatorIsPalm != isPalm;
        _eraserIndicatorScreen = screenPt;
        _eraserIndicatorRadiusPx = radiusPx;
        _eraserIndicatorIsPalm = isPalm;
        if (changed || screenPt.HasValue)
        {
            RedrawOverlay();
        }
    }

    void ICanvasInputHost.PushLaserPoint(Point screenPt) => PushLaserPoint(screenPt);
    void ICanvasInputHost.BeginSelectOrPanAt(Point screenPt) => BeginSelectOrPanAt(screenPt);
    void ICanvasInputHost.MoveSelectOrPan(Point screenPt, Point prevScreenPt) => MoveSelectOrPan(screenPt, prevScreenPt);
    void ICanvasInputHost.FinishImageDragIfNeeded() => FinishImageDragIfNeeded();
    void ICanvasInputHost.NotifyViewportChanged() => OnViewportTransformChanged();

    #endregion

    #region Native Active Stylus / Pen Input Adapter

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
        _inputController.OnStylusDown(screenPt, hwPressure, e.Inverted, Stopwatch.GetTimestamp());
        e.Handled = true;
    }

    protected override void OnStylusMove(StylusEventArgs e)
    {
        if (!IsActiveStylus(e))
        {
            base.OnStylusMove(e);
            return;
        }
        if (!_inputController.IsStylusActive) { e.Handled = true; return; }

        var rawPts = e.GetStylusPoints(this);
        Point latestScreen = e.GetPosition(this);
        int count = rawPts.Count;
        if (count > _stylusSampleScratch.Length)
        {
            _stylusSampleScratch = new PointerSample[Math.Max(count, _stylusSampleScratch.Length * 2)];
        }
        for (int i = 0; i < count; i++)
        {
            _stylusSampleScratch[i] = new PointerSample(new Point(rawPts[i].X, rawPts[i].Y), ExtractHardwarePressure(rawPts[i]));
        }

        _inputController.OnStylusMove(latestScreen, _stylusSampleScratch.AsSpan(0, count), e.Inverted, Stopwatch.GetTimestamp());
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
        _inputController.OnStylusUpNormal();
        e.Handled = true;
    }

    protected override void OnLostStylusCapture(StylusEventArgs e)
    {
        base.OnLostStylusCapture(e);
        _inputController.OnStylusCaptureLost();
    }

    private static float? ExtractHardwarePressure(StylusPoint sp)
    {
        // Digitizers without pressure always report constant 0.5f; real pens report dynamic 0.01..1.0
        float p = sp.PressureFactor;
        if (Math.Abs(p - 0.5f) < 0.005f) return null;
        return Math.Clamp(p, 0.05f, 1.0f);
    }

    #endregion

    #region Multi-Touch Input Adapter

    protected override void OnTouchDown(TouchEventArgs e)
    {
        base.OnTouchDown(e);
        CaptureTouch(e.TouchDevice);
        TouchPoint tp = e.GetTouchPoint(this);
        _inputController.OnTouchDown(e.TouchDevice.Id, tp.Position, tp.Size, Stopwatch.GetTimestamp());
        e.Handled = true;
    }

    protected override void OnTouchMove(TouchEventArgs e)
    {
        base.OnTouchMove(e);
        TouchPoint tp = e.GetTouchPoint(this);
        var intermediates = e.GetIntermediateTouchPoints(this);
        int count = intermediates?.Count ?? 0;
        if (count > _touchSampleScratch.Length)
        {
            _touchSampleScratch = new Point[Math.Max(count, _touchSampleScratch.Length * 2)];
        }
        for (int i = 0; i < count; i++)
        {
            _touchSampleScratch[i] = intermediates![i].Position;
        }

        _inputController.OnTouchMove(e.TouchDevice.Id, tp.Position, tp.Size, _touchSampleScratch.AsSpan(0, count), Stopwatch.GetTimestamp());
        e.Handled = true;
    }

    protected override void OnTouchUp(TouchEventArgs e)
    {
        base.OnTouchUp(e);
        ReleaseTouchCapture(e.TouchDevice);
        _inputController.OnTouchUpNormal(e.TouchDevice.Id);
        e.Handled = true;
    }

    protected override void OnLostTouchCapture(TouchEventArgs e)
    {
        base.OnLostTouchCapture(e);
        _inputController.OnTouchCaptureLost(e.TouchDevice.Id);
    }

    #endregion

    #region Mouse & Wheel Input Adapter

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseDown(e);
        Focus();
        CaptureMouse();

        bool isPan = e.ChangedButton is MouseButton.Middle or MouseButton.Right;
        bool isPrimary = e.ChangedButton == MouseButton.Left;
        _inputController.OnMouseDown(e.GetPosition(this), isPan, isPrimary, Stopwatch.GetTimestamp());
        if (isPan || isPrimary) e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseMove(e);
        if (!_inputController.IsMouseActive) return;
        _inputController.OnMouseMove(e.GetPosition(this), Stopwatch.GetTimestamp());
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (e.StylusDevice != null) return;
        base.OnMouseUp(e);
        ReleaseMouseCapture();
        _inputController.OnMouseUpNormal();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _inputController.OnMouseCaptureLost();
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        double factor = e.Delta > 0 ? 1.14 : 1.0 / 1.14;
        ZoomBySmooth(factor, e.GetPosition(this));
        e.Handled = true;
    }

    #endregion

    #region Native Win32 SwapChain Pointer & Wheel Input Adapter (Direct3D 11 Backend)

    internal void HookNativeSwapChainInput(SwapChainPresenter presenter)
    {
        presenter.PointerDown += OnNativePointerDown;
        presenter.PointerMove += OnNativePointerMove;
        presenter.PointerUp += OnNativePointerUp;
        presenter.PointerCaptureLost += OnNativePointerCaptureLost;
        presenter.MouseWheel += OnNativeMouseWheel;
    }

    internal void UnhookNativeSwapChainInput(SwapChainPresenter presenter)
    {
        presenter.PointerDown -= OnNativePointerDown;
        presenter.PointerMove -= OnNativePointerMove;
        presenter.PointerUp -= OnNativePointerUp;
        presenter.PointerCaptureLost -= OnNativePointerCaptureLost;
        presenter.MouseWheel -= OnNativeMouseWheel;
    }

    private void OnNativePointerDown(NativePointerEvent ev)
    {
        NativeCanvasPointerDown?.Invoke();
        long now = Stopwatch.GetTimestamp();
        switch (ev.Kind)
        {
            case NativePointerDeviceKind.Pen:
                _inputController.OnStylusDown(ev.ClientDip, ev.Pressure, ev.Inverted, now);
                break;
            case NativePointerDeviceKind.Touch:
                _inputController.OnTouchDown(ev.PointerId, ev.ClientDip, ev.ContactSizeDip, now);
                break;
            default:
                _inputController.OnMouseDown(ev.ClientDip, ev.IsPanButton, ev.IsPrimaryButton, now);
                break;
        }
    }

    private void OnNativePointerMove(NativePointerEvent ev, NativePointerEvent[]? history, int historyCount)
    {
        long now = Stopwatch.GetTimestamp();
        switch (ev.Kind)
        {
            case NativePointerDeviceKind.Pen:
                if (!_inputController.IsStylusActive) return;
                if (history != null && historyCount > 0)
                {
                    if (historyCount > _stylusSampleScratch.Length)
                        _stylusSampleScratch = new PointerSample[Math.Max(historyCount, _stylusSampleScratch.Length * 2)];
                    for (int i = 0; i < historyCount; i++)
                    {
                        float? p = (i == historyCount - 1) ? ev.Pressure : history[i].Pressure ?? ev.Pressure;
                        _stylusSampleScratch[i] = new PointerSample(history[i].ClientDip, p);
                    }
                    _inputController.OnStylusMove(ev.ClientDip, _stylusSampleScratch.AsSpan(0, historyCount), ev.Inverted, now);
                }
                else
                {
                    _stylusSampleScratch[0] = new PointerSample(ev.ClientDip, ev.Pressure);
                    _inputController.OnStylusMove(ev.ClientDip, _stylusSampleScratch.AsSpan(0, 1), ev.Inverted, now);
                }
                break;

            case NativePointerDeviceKind.Touch:
                if (history != null && historyCount > 0)
                {
                    if (historyCount > _touchSampleScratch.Length)
                        _touchSampleScratch = new Point[Math.Max(historyCount, _touchSampleScratch.Length * 2)];
                    for (int i = 0; i < historyCount; i++)
                    {
                        _touchSampleScratch[i] = history[i].ClientDip;
                    }
                    _inputController.OnTouchMove(ev.PointerId, ev.ClientDip, ev.ContactSizeDip, _touchSampleScratch.AsSpan(0, historyCount), now);
                }
                else
                {
                    _touchSampleScratch[0] = ev.ClientDip;
                    _inputController.OnTouchMove(ev.PointerId, ev.ClientDip, ev.ContactSizeDip, _touchSampleScratch.AsSpan(0, 1), now);
                }
                break;

            default:
                if (!_inputController.IsMouseActive) return;
                _inputController.OnMouseMove(ev.ClientDip, now);
                break;
        }
    }

    private void OnNativePointerUp(NativePointerEvent ev)
    {
        switch (ev.Kind)
        {
            case NativePointerDeviceKind.Pen:
                _inputController.OnStylusUpNormal();
                break;
            case NativePointerDeviceKind.Touch:
                _inputController.OnTouchUpNormal(ev.PointerId);
                break;
            default:
                _inputController.OnMouseUpNormal();
                break;
        }
    }

    private void OnNativePointerCaptureLost(NativePointerEvent ev)
    {
        switch (ev.Kind)
        {
            case NativePointerDeviceKind.Pen:
                _inputController.OnStylusCaptureLost();
                break;
            case NativePointerDeviceKind.Touch:
                _inputController.OnTouchCaptureLost(ev.PointerId);
                break;
            default:
                _inputController.OnMouseCaptureLost();
                break;
        }
    }

    private void OnNativeMouseWheel(Point clientDip, int delta)
    {
        double factor = delta > 0 ? 1.14 : 1.0 / 1.14;
        ZoomBySmooth(factor, clientDip);
    }

    #endregion
}
