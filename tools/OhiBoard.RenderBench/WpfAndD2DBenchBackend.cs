using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.RenderBench;

/// <summary>
/// Wraps the real production InfiniteBoardCanvas inside a visible native HWND Window
/// for Backend A ("Wpf") and Backend B ("D2D" / Direct2D 1.1 + D3DImage).
/// Uses a real monotonic timeline and does NOT artificially wait for previous frames before dispatching inputs.
/// </summary>
public sealed class WpfOrD2DBenchBackend : IBoardBenchBackend
{
    private readonly string _mode; // "Wpf" or "Direct2D"
    private BenchOptions _options = null!;
    private Thread? _staThread;
    private Dispatcher? _dispatcher;
    private Window? _window;
    private InfiniteBoardCanvas? _canvas;
    private readonly ManualResetEventSlim _ready = new(false);
    private Exception? _initError;
    private bool _disposed;

    public string Name => _mode.Equals("Wpf", StringComparison.OrdinalIgnoreCase) ? "Wpf" : "D2D";
    public int InternalPixelWidth { get; private set; }
    public int InternalPixelHeight { get; private set; }
    public double EstimatedGpuMb { get; private set; }
    public int CurrentStrokeCount => _dispatcher?.Invoke(() => _canvas?.Page.Strokes.Count ?? 0) ?? 0;

    public WpfOrD2DBenchBackend(string mode)
    {
        _mode = mode;
    }

    public void Initialize(BenchOptions options)
    {
        _options = options;
        _staThread = new Thread(() =>
        {
            try
            {
                _dispatcher = Dispatcher.CurrentDispatcher;
                // Convert target output physical pixels to WPF DIPs based on primary monitor DPI
                double dpiScale = Math.Max(1.0, SystemPerformanceProfiler.Current.Display.DpiScale);
                double dipW = Math.Clamp(options.OutputWidth / dpiScale, 800, 3840);
                double dipH = Math.Clamp(options.OutputHeight / dpiScale, 600, 2160);

                _canvas = new InfiniteBoardCanvas
                {
                    Width = dipW,
                    Height = dipH,
                    MicroStabilizerLevel = 2
                };

                _window = new Window
                {
                    Title = $"OhiBoard.RenderBench [{Name}]",
                    Width = dipW,
                    Height = dipH,
                    Left = 0,
                    Top = 0,
                    WindowStyle = WindowStyle.None,
                    ResizeMode = ResizeMode.NoResize,
                    ShowInTaskbar = false,
                    Background = Brushes.Black,
                    Content = _canvas
                };
                _window.Show();
                _canvas.SetInkRenderBackend(_mode);
                if (Name == "D2D")
                {
                    _canvas.TestSetForcedD2DSurfaceSize(options.InternalWidth, options.InternalHeight);
                }
                _canvas.TestFlushRenderNow();
                InternalPixelWidth = options.InternalWidth;
                InternalPixelHeight = options.InternalHeight;
                _ready.Set();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                _initError = ex;
                _ready.Set();
            }
        });
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.IsBackground = true;
        _staThread.Start();
        _ready.Wait();
        if (_initError != null) throw new InvalidOperationException($"Failed to initialize {Name} backend", _initError);
    }

    public void ResetPage(IReadOnlyList<StrokeItem> preloadStrokes, int preloadImageCount)
    {
        _dispatcher!.Invoke(() =>
        {
            var page = new BoardPage
            {
                BackgroundColor = Color.FromRgb(22, 54, 42),
                Pattern = BackgroundPattern.None,
                Zoom = 1.0,
                OffsetX = 0,
                OffsetY = 0
            };

            if (preloadImageCount > 0)
            {
                var bmp = CreateSynthetic1080pBitmap();
                for (int i = 0; i < preloadImageCount; i++)
                {
                    double x = 80 + (i % 2) * 560;
                    double y = 60 + (i / 2) * 340;
                    page.Images.Add(new BoardImageItem(bmp, x, y, 480, 270) { IsAboveStrokes = (i % 2 == 1) });
                }
            }

            _canvas!.Page = page;
            if (preloadStrokes.Count > 0)
            {
                // Clone strokes cleanly so each backend gets pristine independent state
                var cloned = new List<StrokeItem>(preloadStrokes.Count);
                for (int i = 0; i < preloadStrokes.Count; i++)
                {
                    var src = preloadStrokes[i];
                    var dst = new StrokeItem
                    {
                        Color = src.Color,
                        BaseThickness = src.BaseThickness,
                        IsHighlighter = src.IsHighlighter,
                        ShapeKind = src.ShapeKind,
                        Brush = src.Brush
                    };
                    for (int p = 0; p < src.Points.Count; p++) dst.AddPoint(src.Points[p]);
                    dst.EnsureBoundsReady();
                    cloned.Add(dst);
                }
                _canvas.TestBulkMountStrokes(cloned);
            }
            _canvas.TestFlushRenderNow();
        });
    }

    public void DispatchEvent(in ReplayEvent ev, long inputTimestampTicks)
    {
        var copy = ev;
        _dispatcher!.Invoke(() => DispatchOnUi(in copy));
    }

    private void DispatchOnUi(in ReplayEvent ev)
    {
        var c = _canvas!;
        switch (ev.Kind)
        {
            case ReplayEventKind.StrokeDown:
                c.TestBeginToolStroke(ev.Tool, new Point(ev.X, ev.Y), ev.Color, ev.Brush, ev.ThicknessOrFactor);
                break;
            case ReplayEventKind.StrokeMove:
                c.TestMoveStroke(new Point(ev.X, ev.Y));
                break;
            case ReplayEventKind.StrokeUp:
                c.TestEndStroke();
                break;
            case ReplayEventKind.StrokeCancel:
                c.TestCancelStroke();
                break;
            case ReplayEventKind.PanDelta:
                c.TestPanBy(ev.X, ev.Y);
                break;
            case ReplayEventKind.ZoomAt:
                c.ZoomBy(ev.ThicknessOrFactor, new Point(ev.X, ev.Y));
                break;
            case ReplayEventKind.PalmEraseDown:
                c.TestPalmEraseStep(new Point(ev.X, ev.Y), ev.ThicknessOrFactor, isStart: true, isEnd: false);
                break;
            case ReplayEventKind.PalmEraseMove:
                c.TestPalmEraseStep(new Point(ev.X, ev.Y), ev.ThicknessOrFactor, isStart: false, isEnd: false);
                break;
            case ReplayEventKind.PalmEraseUp:
                c.TestPalmEraseStep(new Point(ev.X, ev.Y), ev.ThicknessOrFactor, isStart: false, isEnd: true);
                break;
            case ReplayEventKind.Undo:
                c.Undo();
                break;
            case ReplayEventKind.Redo:
                c.Redo();
                break;
        }
    }

    public void FlushPendingWork()
    {
        _dispatcher!.Invoke(() => _canvas!.TestFlushRenderNow());
    }

    public void Undo() => _dispatcher!.Invoke(() => _canvas!.Undo());
    public void Redo() => _dispatcher!.Invoke(() => _canvas!.Redo());

    public ScenarioMetrics RunScenario(ReplayScenario scenario, string? rawCsvPath)
    {
        double viewW = _dispatcher!.Invoke(() => _canvas!.ActualWidth > 10 ? _canvas.ActualWidth : _canvas.Width);
        double viewH = _dispatcher!.Invoke(() => _canvas!.ActualHeight > 10 ? _canvas.ActualHeight : _canvas.Height);
        var preload = scenario.PreloadStrokeCount > 0
            ? ReplayTraceGenerator.BuildPreloadBoardStrokes(scenario.PreloadStrokeCount, viewW, viewH)
            : new List<StrokeItem>();

        ResetPage(preload, scenario.PreloadImageCount);
        Thread.Sleep(80); // settle preload before recording

        var frameIntervals = new List<double>(4096);
        var liveSamples = new List<double>(4096);
        var commitSamples = new List<double>(2048);
        var eraseSamples = new List<double>(2048);
        var inputToPresentSamples = new List<double>(4096);

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double wsStart = proc.WorkingSet64 / (1024.0 * 1024.0);
        double wsPeak = wsStart;
        TimeSpan cpuStart = proc.TotalProcessorTime;
        int g0Start = GC.CollectionCount(0), g1Start = GC.CollectionCount(1), g2Start = GC.CollectionCount(2);

        RenderTelemetry.SetEnabled(true, resetOnEnable: true);
        OhiBoardPerfMonitor.SetEnabled(true);

        long lastFrameTicks = 0;
        long latestPendingInputTicks = 0;
        double invFreqMs = 1000.0 / Stopwatch.Frequency;
        EventHandler onRendering = (_, _) =>
        {
            long now = Stopwatch.GetTimestamp();
            if (lastFrameTicks > 0)
            {
                double dtMs = (now - lastFrameTicks) * invFreqMs;
                if (dtMs > 0.1 && dtMs < 30000.0)
                {
                    frameIntervals.Add(dtMs);
                    RenderTelemetry.NotifyDisplayFrame(dtMs);
                }
            }
            lastFrameTicks = now;
            long pending = Interlocked.Exchange(ref latestPendingInputTicks, 0);
            if (pending > 0)
            {
                double latMs = (now - pending) * invFreqMs;
                if (latMs >= 0 && latMs < 10000.0) inputToPresentSamples.Add(latMs);
            }
        };

        _dispatcher.Invoke(() => CompositionTarget.Rendering += onRendering);

        var sw = Stopwatch.StartNew();
        int idx = 0;
        var events = scenario.Events;
        double endMs = scenario.TargetDurationMs;

        // Drive events on the fixed monotonic timeline without blocking on frame completion!
        while (sw.Elapsed.TotalMilliseconds < endMs || idx < events.Length)
        {
            double nowMs = sw.Elapsed.TotalMilliseconds;
            int batchStart = idx;
            while (idx < events.Length && events[idx].TimeMs <= nowMs)
            {
                idx++;
            }

            if (idx > batchStart)
            {
                int bStart = batchStart;
                int bEnd = idx;
                long batchInputTicks = Stopwatch.GetTimestamp();
                Interlocked.CompareExchange(ref latestPendingInputTicks, batchInputTicks, 0);

                _dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    for (int k = bStart; k < bEnd; k++)
                    {
                        ref readonly var ev = ref events[k];
                        DispatchOnUi(in ev);
                        if (ev.Kind == ReplayEventKind.StrokeMove && _canvas!.LastLiveFlushMs > 0)
                            liveSamples.Add(_canvas.LastLiveFlushMs);
                        else if (ev.Kind == ReplayEventKind.StrokeUp)
                            commitSamples.Add(_canvas!.LastCommitMs);
                        else if (ev.Kind is ReplayEventKind.PalmEraseMove or ReplayEventKind.PalmEraseDown)
                            eraseSamples.Add(_canvas!.LastEraserMs);
                    }
                });
            }

            if ((idx & 63) == 0)
            {
                proc.Refresh();
                double ws = proc.WorkingSet64 / (1024.0 * 1024.0);
                if (ws > wsPeak) wsPeak = ws;
            }

            Thread.Sleep(1);
            if (idx >= events.Length && sw.Elapsed.TotalMilliseconds >= endMs) break;
        }

        // Wait briefly for queued UI input to finish settling
        _dispatcher.Invoke(() => _canvas!.TestFlushRenderNow(), DispatcherPriority.Background);
        Thread.Sleep(40);
        sw.Stop();

        _dispatcher.Invoke(() => CompositionTarget.Rendering -= onRendering);

        bool undoParity = true;
        if (scenario.VerifyUndoRedoParity)
        {
            undoParity = _dispatcher.Invoke(() =>
            {
                int afterErase = _canvas!.Page.Strokes.Count;
                _canvas.Undo();
                _canvas.TestFlushRenderNow();
                int afterUndo = _canvas.Page.Strokes.Count;
                _canvas.Redo();
                _canvas.TestFlushRenderNow();
                int afterRedo = _canvas.Page.Strokes.Count;
                return afterUndo >= afterErase && afterRedo == afterErase;
            });
        }

        var telSummary = RenderTelemetry.BuildSummary();
        if (!string.IsNullOrEmpty(rawCsvPath))
        {
            RenderTelemetry.ExportCsv(rawCsvPath);
        }
        RenderTelemetry.SetEnabled(false);
        OhiBoardPerfMonitor.SetEnabled(false);

        proc.Refresh();
        double wsEnd = proc.WorkingSet64 / (1024.0 * 1024.0);
        if (wsEnd > wsPeak) wsPeak = wsEnd;
        double cpuPct = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds
            / Math.Max(1.0, sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;
        double estGpu = Name == "D2D"
            ? (_options.InternalWidth * (double)_options.InternalHeight * 4.0 * 3.0) / (1024.0 * 1024.0)
            : 0.0;
        EstimatedGpuMb = estGpu;

        double avgFps = frameIntervals.Count > 0 ? 1000.0 / Math.Max(0.01, frameIntervals.Average()) : 0.0;
        int over25 = frameIntervals.Count(d => d > 25.0);
        double over25Pct = frameIntervals.Count > 0 ? (over25 * 100.0 / frameIntervals.Count) : 0.0;

        return new ScenarioMetrics(
            Backend: Name,
            ScenarioId: scenario.Id,
            ScenarioName: scenario.Name,
            InternalWidth: _options.InternalWidth,
            InternalHeight: _options.InternalHeight,
            OutputWidth: _options.OutputWidth,
            OutputHeight: _options.OutputHeight,
            MaxFrameLatency: _options.MaxFrameLatency,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            DisplayFrames: frameIntervals.Count,
            AvgFps: avgFps,
            FrameP50Ms: BenchStats.Pct(frameIntervals, 0.50),
            FrameP95Ms: BenchStats.Pct(frameIntervals, 0.95),
            FrameP99Ms: BenchStats.Pct(frameIntervals, 0.99),
            FrameMaxMs: BenchStats.Max(frameIntervals),
            OverBudget25Pct: over25Pct,
            LiveFlushP50Ms: BenchStats.Pct(liveSamples, 0.50),
            LiveFlushP95Ms: BenchStats.Pct(liveSamples, 0.95),
            CommitP50Ms: BenchStats.Pct(commitSamples, 0.50),
            CommitP95Ms: BenchStats.Pct(commitSamples, 0.95),
            CommitP99Ms: BenchStats.Pct(commitSamples, 0.99),
            EraseP50Ms: BenchStats.Pct(eraseSamples, 0.50),
            EraseP95Ms: BenchStats.Pct(eraseSamples, 0.95),
            InputToPresentP50Ms: BenchStats.Pct(inputToPresentSamples, 0.50),
            InputToPresentP95Ms: BenchStats.Pct(inputToPresentSamples, 0.95),
            InputToPresentMaxMs: BenchStats.Max(inputToPresentSamples),
            GpuWorkP50Ms: telSummary.GpuWorkP50Ms,
            GpuWorkP95Ms: telSummary.GpuWorkP95Ms,
            WorkingSetStartMb: wsStart,
            WorkingSetPeakMb: wsPeak,
            WorkingSetEndMb: wsEnd,
            ManagedHeapMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
            EstimatedGpuMb: estGpu,
            HandleCount: proc.HandleCount,
            GcGen0: GC.CollectionCount(0) - g0Start,
            GcGen1: GC.CollectionCount(1) - g1Start,
            GcGen2: GC.CollectionCount(2) - g2Start,
            CpuUsagePct: cpuPct,
            FullRebuildCount: telSummary.FullRebuildCount,
            CancelledRebuildCount: telSummary.CancelledRebuildCount,
            PresentCount: telSummary.PresentCount,
            MaxSubmitsPerFrame: telSummary.MaxSubmitsPerFrame,
            FinalStrokeCount: CurrentStrokeCount,
            UndoRedoParityOk: undoParity,
            Notes: $"Active={_dispatcher.Invoke(() => _canvas!.ActiveInkBackendLabel)} | LockP95={BenchStats.Fmt(telSummary.GpuLockWaitP95Ms)}ms EndDrawP95={BenchStats.Fmt(telSummary.EndDrawP95Ms)}ms CopyP95={BenchStats.Fmt(telSummary.CopyP95Ms)}ms FlushP95={BenchStats.Fmt(telSummary.FlushP95Ms)}ms D3DImgLockP95={BenchStats.Fmt(telSummary.D3DImageLockP95Ms)}ms");
    }

    private static BitmapSource CreateSynthetic1080pBitmap()
    {
        const int w = 1920, h = 1080;
        byte[] buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            byte g = (byte)(35 + (y * 140) / h);
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                buf[i] = (byte)(60 + ((x ^ y) & 63));
                buf[i + 1] = g;
                buf[i + 2] = (byte)(40 + (x * 160) / w);
                buf[i + 3] = 255;
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
        bmp.Freeze();
        return bmp;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _dispatcher?.Invoke(() =>
            {
                _window?.Close();
                _dispatcher.InvokeShutdown();
            });
        }
        catch { }
    }
}

internal static class BenchStats
{
    public static double Pct(List<double> list, double p)
    {
        if (list.Count == 0) return double.NaN;
        var sorted = new double[list.Count];
        list.CopyTo(sorted);
        Array.Sort(sorted);
        return sorted[Math.Clamp((int)(sorted.Length * p), 0, sorted.Length - 1)];
    }

    public static double Max(List<double> list)
    {
        if (list.Count == 0) return double.NaN;
        double m = double.MinValue;
        for (int i = 0; i < list.Count; i++) if (list[i] > m) m = list[i];
        return m;
    }

    public static string Fmt(double v) => double.IsNaN(v) ? "-" : v.ToString("0.00", CultureInfo.InvariantCulture);
}
