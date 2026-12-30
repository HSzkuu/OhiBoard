using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using OhiBoard.Controls;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Input;
using OhiBoard.Models;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R4_InputAndViewportTests
{
    [Theory]
    [InlineData(29.97, 1.0)]
    [InlineData(30.0, 1.5)]
    [InlineData(60.0, 3.0)]
    [InlineData(120.0, 1.0)]
    [InlineData(144.0, 1.75)]
    [InlineData(240.0, 2.0)]
    public void ViewportController_CoordinateRoundTrip_AnchorInvariance_AndRefreshBudgets(double hz, double dpiScale)
    {
        var page = new BoardPage { Zoom = 1.25, OffsetX = -140.5, OffsetY = 88.25 };
        var vp = new ViewportController(() => page);

        // 1. DIP <-> World <-> Physical Pixel exact round-trip across 100% / 150% / 175% / 200% / 300% DPI
        Point world = new(432.75, -198.5);
        Point dip = vp.WorldToScreen(world);
        Point backWorld = vp.ScreenToWorld(dip);
        Assert.Equal(world.X, backWorld.X, 6);
        Assert.Equal(world.Y, backWorld.Y, 6);

        Point phys = vp.WorldToPhysicalPixels(world, dpiScale);
        Point fromPhys = vp.PhysicalPixelsToWorld(phys, dpiScale);
        Assert.Equal(world.X, fromPhys.X, 6);
        Assert.Equal(world.Y, fromPhys.Y, 6);

        // 2. Zoom anchor invariance: world coordinate under cursor MUST remain identical after ZoomAt!
        Point anchor = new(640.0, 360.0);
        Point anchorWorldBefore = vp.ScreenToWorld(anchor);
        Assert.True(vp.ZoomAt(1.85, anchor));
        Point anchorWorldAfter = vp.ScreenToWorld(anchor);
        Assert.Equal(anchorWorldBefore.X, anchorWorldAfter.X, 6);
        Assert.Equal(anchorWorldBefore.Y, anchorWorldAfter.Y, 6);

        // 3. Time-driven smooth zoom converges to exact target across 29.97..240Hz without locking to 60fps
        long t = 1_000_000;
        long ticksPerFrame = (long)Math.Round(Stopwatch.Frequency / hz);
        Assert.True(vp.BeginSmoothZoom(0.6, anchor, t));
        double expectedTarget = vp.SmoothZoomTarget;
        int steps = 0;
        while (vp.IsSmoothZoomActive && steps < 400)
        {
            t += ticksPerFrame;
            vp.StepSmoothZoom(t, Stopwatch.Frequency);
            steps++;
        }
        Assert.False(vp.IsSmoothZoomActive);
        Assert.Equal(expectedTarget, page.Zoom, 3);
        // Anchor STILL invariant after multi-frame smooth zoom!
        Point anchorWorldAfterSmooth = vp.ScreenToWorld(anchor);
        Assert.Equal(anchorWorldBefore.X, anchorWorldAfterSmooth.X, 4);
        Assert.Equal(anchorWorldBefore.Y, anchorWorldAfterSmooth.Y, 4);

        // 4. Refresh-rate-adaptive live flush interval stays strictly bounded & monotonic (never forces 30Hz -> 60Hz!)
        double flushBalanced = ViewportController.ComputeLiveFlushIntervalMs(hz, PerformanceTier.Balanced, 8, isSoftwareGpu: false);
        double flushLow = ViewportController.ComputeLiveFlushIntervalMs(hz, PerformanceTier.UltraLight, 4, isSoftwareGpu: false);
        Assert.InRange(flushBalanced, 1.0, 6.0);
        Assert.InRange(flushLow, 1.0, 6.5);
    }

    [Fact]
    public void ViewportController_CoalescesRapidPresentRequests()
    {
        var page = new BoardPage();
        var vp = new ViewportController(() => page);

        vp.PanBy(10, 5);
        vp.PanBy(12, 8);
        vp.ZoomAt(1.2, new Point(200, 200));

        Assert.True(vp.HasPendingViewportPresent);
        Assert.True(vp.TryConsumePendingViewport(out long rev1));
        Assert.Equal(3, rev1);
        Assert.False(vp.HasPendingViewportPresent);
        Assert.False(vp.TryConsumePendingViewport(out _));
    }

    [Fact]
    public void InputController_TenFingerInterleaved_CancelThenRewrite_AndPalmTransitionCleanups()
    {
        StaRunner.Run(() =>
        {
            var page = new BoardPage();
            var editor = new BoardEditor(page);
            var vp = new ViewportController(() => page);
            var host = new FakeInputHost(editor, vp);
            var ctrl = new CanvasInputController(host, vp);

            long t = Stopwatch.GetTimestamp();
            long step = Stopwatch.Frequency / 240; // 240Hz digitizer independent of display Hz

            // 1. 10-finger interleaved drawing spread across a wide board (avoids tight <210px 3-point palm cluster)
            for (int f = 0; f < 10; f++)
            {
                ctrl.OnTouchDown(100 + f, new Point(80 + f * 260, 120), new Size(10, 10), t);
                if (f == 0)
                {
                    for (int k = 1; k <= 8; k++)
                    {
                        t += Stopwatch.Frequency / 15; // ~66ms per step -> >500ms & >64px traveled
                        ctrl.OnTouchMove(100, new Point(80 + k * 8, 120 + k * 2), new Size(10, 10), ReadOnlySpan<Point>.Empty, t);
                    }
                }
            }
            Assert.Equal(10, ctrl.ActiveTouchCount);
            Assert.False(ctrl.IsTwoFingerNavigating);
            Assert.False(ctrl.IsPalmClusterErasing);

            // Interleave 10 moves across all 10 fingers
            for (int m = 1; m <= 10; m++)
            {
                t += step;
                for (int f = 0; f < 10; f++)
                {
                    ctrl.OnTouchMove(100 + f, new Point(80 + f * 260 + m * 4, 120 + m * 5), new Size(10, 10), ReadOnlySpan<Point>.Empty, t);
                }
            }

            // Normal pen-up for 9 fingers, explicit cancel for 1 finger (id=109)
            for (int f = 0; f < 9; f++) ctrl.OnTouchUpNormal(100 + f);
            ctrl.OnTouchCancel(109);

            Assert.Equal(0, ctrl.ActiveTouchCount);
            Assert.Equal(9, host.CommitCount);
            Assert.Equal(1, host.CancelCount);
            Assert.Equal(9, page.Strokes.Count);

            // 2. Cancel-then-rewrite with stylus: cancelled stroke must NOT pollute next normal stroke
            ctrl.OnStylusDown(new Point(300, 300), 0.7f, inverted: false, t);
            ctrl.OnStylusMove(new Point(320, 320), ReadOnlySpan<PointerSample>.Empty, inverted: false, t + step);
            ctrl.OnStylusCancel();
            Assert.False(ctrl.IsStylusActive);
            Assert.Equal(2, host.CancelCount);

            ctrl.OnStylusDown(new Point(350, 350), 0.8f, inverted: false, t + step * 2);
            ctrl.OnStylusMove(new Point(390, 380), ReadOnlySpan<PointerSample>.Empty, inverted: false, t + step * 3);
            ctrl.OnStylusUpNormal();
            Assert.False(ctrl.IsStylusActive);
            Assert.Equal(10, host.CommitCount);
            Assert.Equal(10, page.Strokes.Count);

            // 3. Touch -> Dynamic Palm transition mid-stroke (<8 pts -> cancels tiny dot, enters palm erase, cleans up on up!)
            ctrl.OnTouchDown(500, new Point(100, 140), new Size(10, 10), t + step * 4);
            ctrl.OnTouchMove(500, new Point(110, 140), new Size(95, 95), ReadOnlySpan<Point>.Empty, t + step * 5);
            ctrl.OnTouchUpNormal(500);
            Assert.Equal(0, ctrl.ActiveTouchCount);
            Assert.Equal(3, host.CancelCount); // tiny pre-palm stroke cancelled cleanly!
            Assert.Null(host.LastIndicator);

            // 4. Focus loss / page switch (CancelAllActive) cleans up mid-stroke mouse + touches
            ctrl.OnMouseDown(new Point(200, 200), isPanButton: false, isPrimaryButton: true, t + step * 6);
            ctrl.OnMouseMove(new Point(220, 220), t + step * 7);
            Assert.True(ctrl.IsMouseActive);
            ctrl.CancelAllActive();
            Assert.False(ctrl.IsMouseActive);
            Assert.Equal(0, ctrl.ActiveTouchCount);
            Assert.Equal(4, host.CancelCount);
        });
    }

    [Fact]
    public void CanvasIntegration_BoundaryPointCounts_And40kMarathon_ZeroFullRebuilds()
    {
        StaRunner.Run(() =>
        {
            var canvas = new InfiniteBoardCanvas { Width = 1280, Height = 720, MicroStabilizerLevel = 0 };
            canvas.Measure(new Size(1280, 720));
            canvas.Arrange(new Rect(0, 0, 1280, 720));
            canvas.SetInkRenderBackend("Wpf");
            canvas.TestFlushRenderNow();

            int[] boundaryCounts = [44, 45, 64, 128, 256, 257];
            RenderTelemetry.SetEnabled(true, resetOnEnable: true);
            try
            {
                foreach (int target in boundaryCounts)
                {
                    int before = canvas.Page.Strokes.Count;
                    double x = 40, y = 60;
                    canvas.TestBeginToolStroke(BoardTool.Pen, new Point(x, y), Colors.White, BrushStyle.BrushPen, 6.0);
                    int guard = 0;
                    while (canvas.TestCurrentLivePointCount < target && guard++ < target * 3)
                    {
                        x += 4.0;
                        if (x > 1200) { x = 40; y += 16; }
                        canvas.TestMoveStroke(new Point(x, y));
                        if (canvas.TestCurrentLivePointCount % 45 == 0) canvas.TestForceLiveFlushNow();
                    }
                    canvas.TestForceLiveFlushNow();
                    Assert.Equal(target, canvas.TestCurrentLivePointCount);
                    canvas.TestEndStroke();
                    canvas.TestFlushRenderNow();
                    Assert.Equal(before + 1, canvas.Page.Strokes.Count);
                }

                // 40,000-point marathon stroke commits cleanly with 0 full rebuilds!
                int beforeMarathon = canvas.Page.Strokes.Count;
                double mx = 50, my = 100;
                canvas.TestBeginToolStroke(BoardTool.Pen, new Point(mx, my), Colors.White, BrushStyle.Monoline, 4.0);
                for (int i = 1; i < 40_000; i++)
                {
                    mx += 2.2;
                    if (mx > 1220) { mx = 50; my += 4.0; if (my > 680) my = 100; }
                    canvas.TestMoveStroke(new Point(mx, my));
                    if (i % 5000 == 0) canvas.TestForceLiveFlushNow();
                }
                canvas.TestEndStroke();
                canvas.TestFlushRenderNow();

                Assert.Equal(beforeMarathon + 1, canvas.Page.Strokes.Count);
                Assert.True(canvas.Page.Strokes[^1].Points.Count >= 39_000);
                Assert.Equal(0, RenderTelemetry.FullRebuildCount);
            }
            finally
            {
                RenderTelemetry.SetEnabled(false);
            }
        });
    }

    private sealed class FakeInputHost : ICanvasInputHost
    {
        private readonly BoardEditor _editor;
        private readonly ViewportController _vp;

        public int CommitCount { get; private set; }
        public int CancelCount { get; private set; }
        public Point? LastIndicator { get; private set; }

        public FakeInputHost(BoardEditor editor, ViewportController vp)
        {
            _editor = editor;
            _vp = vp;
        }

        public BoardTool CurrentTool => BoardTool.Pen;
        public double EraserRadius => 24.0;
        public double PalmEraserThresholdPx => 48.0;
        public bool EnableTwoFingerPanZoom => true;
        public bool EnablePinchPanPriority => true;

        public void ClearImageSelectionIfNeeded() { }

        public StrokeItem CreateStrokeAtScreen(Point screenPt, float? hwPressure)
        {
            Point w = _vp.ScreenToWorld(screenPt);
            var s = new StrokeItem { Color = Colors.White, BaseThickness = 5.0 };
            s.AddPoint(new StrokePoint(w.X, w.Y, hwPressure ?? 1.0f));
            return s;
        }

        public void StartLiveStroke(StrokeItem stroke) { }

        public bool AppendStrokePoint(StrokeItem stroke, Point rawScreenPt, ref MicroStabilizer stabilizer, ref Point lastAcceptedScreen, ref long lastTicks, float? hwPressure, long sampleTicks)
        {
            if ((rawScreenPt - lastAcceptedScreen).Length < 0.75) return false;
            lastAcceptedScreen = rawScreenPt;
            lastTicks = sampleTicks;
            Point w = _vp.ScreenToWorld(rawScreenPt);
            stroke.AddPoint(new StrokePoint(w.X, w.Y, hwPressure ?? 1.0f));
            return true;
        }

        public void FlushFinalStrokePoint(StrokeItem stroke, Point finalRawScreen, Point lastAcceptedScreen) { }
        public void MarkLiveStrokeDirty(StrokeItem stroke) { }
        public void CommitLiveStroke(StrokeItem stroke) { CommitCount++; _editor.CommitStroke(stroke); }
        public void CancelLiveStroke(StrokeItem stroke) { CancelCount++; }
        public void EraseAtScreenPoint(Point screenPt, double radiusPx, EraseSession session)
        {
            Point w = _vp.ScreenToWorld(screenPt);
            Point prev = session.LastWorldPoint ?? w;
            session.LastWorldPoint = w;
            _editor.ApplyEraseStep(prev, w, radiusPx / Math.Max(0.05, _editor.Page.Zoom), session);
        }
        public void CommitEraseSession(EraseSession? session) => _editor.CommitEraseSession(session);
        public void SetEraserIndicator(Point? screenPt, double radiusPx, bool isPalm) => LastIndicator = screenPt;
        public void PushLaserPoint(Point screenPt) { }
        public void BeginSelectOrPanAt(Point screenPt) { }
        public void MoveSelectOrPan(Point screenPt, Point prevScreenPt) { }
        public void FinishImageDragIfNeeded() { }
        public void NotifyViewportChanged() { }
    }
}
