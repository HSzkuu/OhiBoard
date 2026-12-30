using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OhiBoard.Controls;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Rendering;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R5_RenderBackendTests
{
    private static InfiniteBoardCanvas CreateSizedCanvas(string backendMode)
    {
        var canvas = new InfiniteBoardCanvas { Width = 1280, Height = 720, MicroStabilizerLevel = 0 };
        canvas.Measure(new Size(1280, 720));
        canvas.Arrange(new Rect(0, 0, 1280, 720));
        canvas.SetInkRenderBackend(backendMode);
        canvas.TestFlushRenderNow();
        return canvas;
    }

    private static void RunIdenticalTrajectory(InfiniteBoardCanvas canvas)
    {
        // 1. Opaque brush stroke (48 pts)
        canvas.TestBeginToolStroke(BoardTool.Pen, new Point(100, 120), Colors.White, BrushStyle.BrushPen, 6.0);
        for (int i = 1; i < 48; i++) canvas.TestMoveStroke(new Point(100 + i * 8, 120 + Math.Sin(i * 0.2) * 18));
        canvas.TestEndStroke();

        // 2. Translucent highlighter overlapping stroke 1
        canvas.TestBeginToolStroke(BoardTool.Highlighter, new Point(120, 120), Colors.Yellow, BrushStyle.Monoline, 24.0);
        for (int i = 1; i < 20; i++) canvas.TestMoveStroke(new Point(120 + i * 12, 120));
        canvas.TestEndStroke();

        // 3. Partial palm erase across the middle
        canvas.TestPalmEraseStep(new Point(220, 120), 28, isStart: true, isEnd: false);
        canvas.TestPalmEraseStep(new Point(250, 120), 28, isStart: false, isEnd: true);

        // 4. Undo then Redo
        canvas.Undo();
        canvas.Redo();

        // 5. Zoom + Pan
        canvas.ZoomBy(1.5, new Point(300, 200));
        canvas.TestPanBy(-40, 25);
        canvas.TestFlushRenderNow();
    }

    [Fact]
    public void IdenticalEditTrajectory_ProducesIdenticalDocumentStateAcrossBackends()
    {
        StaRunner.Run(() =>
        {
            var cWpf = CreateSizedCanvas("Wpf");
            var cAuto = CreateSizedCanvas("Auto");

            RunIdenticalTrajectory(cWpf);
            RunIdenticalTrajectory(cAuto);

            Assert.Equal(cWpf.Page.Strokes.Count, cAuto.Page.Strokes.Count);
            Assert.Equal(cWpf.Page.Zoom, cAuto.Page.Zoom, 6);
            Assert.Equal(cWpf.Page.OffsetX, cAuto.Page.OffsetX, 4);
            Assert.Equal(cWpf.Page.OffsetY, cAuto.Page.OffsetY, 4);

            var wpfOrdered = cWpf.Page.Strokes.OrderBy(s => s.RenderOrder).ToList();
            var autoOrdered = cAuto.Page.Strokes.OrderBy(s => s.RenderOrder).ToList();
            for (int i = 0; i < wpfOrdered.Count; i++)
            {
                Assert.Equal(wpfOrdered[i].Color, autoOrdered[i].Color);
                Assert.Equal(wpfOrdered[i].IsHighlighter, autoOrdered[i].IsHighlighter);
                Assert.Equal(wpfOrdered[i].Points.Count, autoOrdered[i].Points.Count);
                Assert.Equal(wpfOrdered[i].RenderOrder, autoOrdered[i].RenderOrder);
            }

            cWpf.DisposeGpuResources();
            cAuto.DisposeGpuResources();
        });
    }

    [Fact]
    public void RepeatedBackendSwitch50Times_PreservesDocumentAndHasNoDuplicateEvents()
    {
        StaRunner.Run(() =>
        {
            var canvas = CreateSizedCanvas("Wpf");
            int docChanges = 0;
            canvas.DocumentChanged += () => docChanges++;

            var sample = SyntheticFixtureFactory.CreateMultiPageSample()[0];
            canvas.Page = sample;
            int expectedStrokes = sample.Strokes.Count;
            int expectedImages = sample.Images.Count;
            canvas.TestFlushRenderNow();

            for (int i = 0; i < 50; i++)
            {
                string mode = (i % 2 == 0) ? "Auto" : "Wpf";
                canvas.SetInkRenderBackend(mode);
                canvas.TestFlushRenderNow();
                Assert.Equal(expectedStrokes, canvas.Page.Strokes.Count);
                Assert.Equal(expectedImages, canvas.Page.Images.Count);
            }

            // Switching backends must NEVER trigger false DocumentChanged notifications
            Assert.Equal(0, docChanges);
            canvas.DisposeGpuResources();
        });
    }

    [Fact]
    public void DeviceLostOrBackendFailure_FallsBackCleanlyToWpf_AndPreservesDocument()
    {
        StaRunner.Run(() =>
        {
            var canvas = CreateSizedCanvas("Wpf");
            var sample = SyntheticFixtureFactory.CreateMultiPageSample()[0];
            canvas.Page = sample;
            int strokeCount = sample.Strokes.Count;

            int fallbackDisposed = 0;
            var failing = new SimulatedDeviceLostBackend(() => canvas.SetInkRenderBackend("Wpf"), () => fallbackDisposed++);
            canvas.SwitchRenderBackend(failing);
            Assert.Same(failing, canvas.ActiveRenderBackend);

            // Trigger a render sync which simulates D3D11 device lost -> triggers fallback to WPF!
            canvas.TestFlushRenderNow();

            Assert.Equal(1, fallbackDisposed);
            Assert.IsType<WpfTileRenderBackend>(canvas.ActiveRenderBackend);
            Assert.Equal(strokeCount, canvas.Page.Strokes.Count);
            Assert.True(canvas.ActiveRenderBackend.IsReady);

            canvas.DisposeGpuResources();
        });
    }

    [Fact]
    public void StaleAsyncCallbacks_AfterPageSwitchOrDetach_DoNotThrowOrMutateNewPage()
    {
        StaRunner.Run(() =>
        {
            var canvas = CreateSizedCanvas("Wpf");
            var pageA = SyntheticFixtureFactory.CreateMultiPageSample()[0];
            var pageB = new BoardPage();

            canvas.Page = pageA;
            canvas.TestFlushRenderNow();
            long genBefore = canvas.ActiveRenderBackend.Generation;

            // Schedule zoom refresh on page A, then IMMEDIATELY switch to page B before timer/pump fires
            canvas.ZoomBy(2.0, new Point(400, 300));
            canvas.Page = pageB;
            long genAfter = canvas.ActiveRenderBackend.Generation;
            Assert.True(genAfter > genBefore);

            // Drain background dispatcher callbacks -> stale callbacks for pageA MUST safely no-op
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Assert.Empty(pageB.Strokes);
            Assert.Same(pageB, canvas.Page);

            canvas.DisposeGpuResources();
        });
    }

    private sealed class SimulatedDeviceLostBackend : IBoardRenderBackend
    {
        private readonly Action _onFail;
        private readonly Action _onDispose;
        private bool _disposed;

        public SimulatedDeviceLostBackend(Action onFail, Action onDispose)
        {
            _onFail = onFail;
            _onDispose = onDispose;
        }

        public string BackendId => "SimulatedFaulty";
        public string DisplayLabel => "Simulated";
        public bool IsReady => !_disposed;
        public bool IsGpuCacheActive => false;
        public int ActiveBucketCount => 0;
        public double CacheScale => 1.0;
        public bool SupportsLiveChunkStreaming => false;
        public long Generation => 1;

        public void Attach(ContainerVisual committedLayer, DrawingVisual d2dLayer) { }
        public void Detach() { }
        public void BindPage(BoardPage page) { }
        public void OnViewportChanged(BoardPage page) { }
        public void OnResize(double viewportWidthDip, double viewportHeightDip, double dpiScale) { }
        public void ApplyHardwareTuning(HardwareTuningPlan plan) { }
        public bool TryStreamLiveChunk(StrokeItem stroke, int startIndex, int endIndex, BoardPage page) => false;
        public void CancelStreamedLiveStroke(StrokeItem stroke, BoardPage page) { }
        public bool ApplyEditDelta(BoardEditDelta delta, LiveCommitHint? liveHint = null) => false;
        public void SyncFullPage(BoardPage page) => _onFail();
        public void ClearAll() { }
        public void FlushPresent() { }
        public double EstimateMemoryMb() => 0;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _onDispose();
        }
    }
}
