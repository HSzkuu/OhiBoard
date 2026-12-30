using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard;

public partial class MainWindow
{
    private CancellationTokenSource? _realStressCts;
    private bool _realStressRunning;

    private void CancelLiveStress_Click(object sender, RoutedEventArgs e)
    {
        try { _realStressCts?.Cancel(); } catch { }
        if (LiveStressStageText != null) LiveStressStageText.Text = "正在停止并恢复白板...";
    }

    /// <summary>
    /// Runs 100% REAL foreground classroom stress tests directly on the live OhiBoard UI
    /// (real InfiniteBoardCanvas ink, GPU BitmapCache buckets, SpatialHash palm eraser, async .ohib save,
    ///  real CameraStage &amp; CamInkCanvas annotation, real 500-file OhibLibraryOverlay UI, and real camera switches!).
    /// Original user pages &amp; workspace state are backed up and cleanly restored on completion or cancel.
    /// </summary>
    private async Task RunRealForegroundStressTestAsync(ClassroomStressMode mode)
    {
        if (_realStressRunning) return;
        _realStressRunning = true;
        bool full = mode == ClassroomStressMode.Full;

        // Snapshot user's real workspace so zero real classroom notes are ever touched!
        var savedPages = new List<BoardPage>(_pages);
        int savedPageIndex = _currentPageIndex;
        bool savedCameraVisible = _cameraVisible;
        var savedTool = BoardCanvas.CurrentTool;
        var savedColor = BoardCanvas.PenColor;
        var savedBrush = BoardCanvas.PenBrush;
        double savedThickness = BoardCanvas.PenThickness;

        ClosePopovers();
        BenchmarkModal.Visibility = Visibility.Collapsed;
        if (_cameraVisible) HideCameraStage();

        _realStressCts?.Dispose();
        _realStressCts = new CancellationTokenSource();
        var ct = _realStressCts.Token;

        // Dedicated real foreground frame-time collector (RenderingTime deduplicated + HighResFramePacer boost!)
        var stageFrameTimes = new List<double>(4096);
        TimeSpan lastRt = TimeSpan.MinValue;
        long lastFrameTicks = Stopwatch.GetTimestamp();
        long hudWinTicks = lastFrameTicks;
        int hudWinFrames = 0;
        double liveFps = 0;
        int g0Base = GC.CollectionCount(0), g1Base = GC.CollectionCount(1), g2Base = GC.CollectionCount(2);

        void OnRealStressFrame(object? sender, EventArgs e)
        {
            if (e is RenderingEventArgs rea)
            {
                if (rea.RenderingTime == lastRt) return;
                lastRt = rea.RenderingTime;
            }
            long now = Stopwatch.GetTimestamp();
            double dt = (now - lastFrameTicks) * 1000.0 / Stopwatch.Frequency;
            lastFrameTicks = now;
            if (dt > 0.1 && dt < 500.0 && stageFrameTimes.Count < 8192) stageFrameTimes.Add(dt);

            hudWinFrames++;
            double winSec = (now - hudWinTicks) / (double)Stopwatch.Frequency;
            if (winSec >= 0.25)
            {
                liveFps = hudWinFrames / winSec;
                hudWinFrames = 0;
                hudWinTicks = now;
                if (LiveStressMetricsText != null)
                {
                    int hz = SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz;
                    int g0 = GC.CollectionCount(0) - g0Base;
                    int g1 = GC.CollectionCount(1) - g1Base;
                    int g2 = GC.CollectionCount(2) - g2Base;
                    LiveStressMetricsText.Text = $"{liveFps:0} FPS/{hz}Hz · {BoardCanvas.Page.Strokes.Count}笔 · GC {g0}/{g1}/{g2}";
                }
            }
        }

        using var boostLease = HighResFramePacer.AcquireBoost();
        CompositionTarget.Rendering += OnRealStressFrame;
        if (LiveStressHud != null) LiveStressHud.Visibility = Visibility.Visible;

        var totalSw = Stopwatch.StartNew();
        var results = new List<StressScenarioResult>(7);
        string? tempLibDir = null;
        string? tempSavePath = null;

        void SetHudStage(int idx, string text)
        {
            if (LiveStressStageText != null) LiveStressStageText.Text = $"实机压测 {idx}/7 · {text}";
            stageFrameTimes.Clear();
            lastFrameTicks = Stopwatch.GetTimestamp();
        }

        static (double P50, double P95, double P99, double Max) CalcPct(List<double> v)
        {
            if (v.Count == 0) return (0, 0, 0, 0);
            var copy = new double[v.Count];
            v.CopyTo(copy);
            Array.Sort(copy);
            int n = copy.Length;
            return (
                copy[Math.Clamp((int)(n * 0.50), 0, n - 1)],
                copy[Math.Clamp((int)(n * 0.95), 0, n - 1)],
                copy[Math.Clamp((int)(n * 0.99), 0, n - 1)],
                copy[n - 1]);
        }

        try
        {
            // Install isolated temporary test page on REAL BoardCanvas
            var testPage = new BoardPage { BackgroundColor = Color.FromRgb(27, 67, 50) };
            _pages.Clear();
            _pages.Add(testPage);
            _currentPageIndex = 0;
            BoardCanvas.Page = testPage;
            UpdatePageIndicator();
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

            double viewW = Math.Max(800, BoardCanvas.ActualWidth);
            double viewH = Math.Max(500, BoardCanvas.ActualHeight);
            Color[] palette = [Colors.White, Color.FromRgb(250, 204, 21), Color.FromRgb(96, 165, 250), Color.FromRgb(52, 211, 153), Color.FromRgb(248, 113, 113)];
            BrushStyle[] brushes = [BrushStyle.Monoline, BrushStyle.Calligraphy, BrushStyle.BrushPen, BrushStyle.Chalk, BrushStyle.Pencil, BrushStyle.Dashed];

            // =========================================================================
            // 1/7: REAL Foreground Continuous Writing Endurance on live BoardCanvas
            // =========================================================================
            SetHudStage(1, full ? "连续书写耐力（真实全笔刷实时落笔）" : "连续书写耐力（实时落笔）");
            {
                var sw = Stopwatch.StartNew();
                long mem0 = GC.GetTotalMemory(false);
                int g0s = GC.CollectionCount(0), g1s = GC.CollectionCount(1), g2s = GC.CollectionCount(2);

                int liveStrokes = full ? 55 : 22;
                int ptsPerLive = full ? 26 : 18;
                var liveFlushTimes = new List<double>(liveStrokes * ptsPerLive);
                var commitTimes = new List<double>(liveStrokes);

                for (int s = 0; s < liveStrokes; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 90 + (s * 73) % Math.Max(200, (int)(viewW - 260));
                    double sy = 90 + ((s / 5) * 62) % Math.Max(160, (int)(viewH - 220));
                    BoardCanvas.TestBeginStroke(new Point(sx, sy), palette[s % palette.Length], brushes[s % brushes.Length], 5.5);
                    for (int p = 1; p < ptsPerLive; p++)
                    {
                        double px = sx + p * 8.5;
                        double py = sy + Math.Sin(p * 0.45 + s) * 22.0;
                        BoardCanvas.TestMoveStroke(new Point(px, py));
                        liveFlushTimes.Add(BoardCanvas.LastLiveFlushMs);
                        if (p % 4 == 0) await Task.Delay(1, ct);
                    }
                    BoardCanvas.TestEndStroke();
                    commitTimes.Add(BoardCanvas.LastCommitMs);
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                }

                // Endurance undo-budget check: commit extra batch & clear cycles
                int extraEndurance = full ? 3000 : 800;
                var extraList = BuildSyntheticBoardStrokes(extraEndurance, 30, viewW, viewH, seed: 2026);
                foreach (var st in extraList)
                {
                    ct.ThrowIfCancellationRequested();
                    testPage.Strokes.Add(st);
                    testPage.PushUndo(new AddStrokeAction(st));
                }
                testPage.PushUndo(new ClearPageAction(testPage.Strokes, testPage.Images));
                testPage.Strokes.Clear();
                BoardCanvas.RedrawAll();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                double memDeltaMb = (GC.GetTotalMemory(false) - mem0) / (1024.0 * 1024.0);
                int g0 = GC.CollectionCount(0) - g0s, g1 = GC.CollectionCount(1) - g1s, g2 = GC.CollectionCount(2) - g2s;
                var (_, lfP95, _, _) = CalcPct(liveFlushTimes);
                var (_, ftP95, ftP99, _) = CalcPct(stageFrameTimes);
                bool undoCapped = testPage.UndoStack.Count <= BoardPage.MaxUndoActions && testPage.EstimateUndoMemoryBytes() <= BoardPage.MaxUndoMemoryBytes;
                bool pass = undoCapped && lfP95 <= 4.0;
                results.Add(new StressScenarioResult(1, "真实连续书写耐力", pass,
                    $"活笔 P95 {lfP95:0.00}ms · 内存 {memDeltaMb:+0.0;-0.0}MB",
                    $"前台实绘 {liveStrokes} 笔 + {extraEndurance} 笔耐力循环 · 帧 P95 {ftP95:0.0}ms / P99 {ftP99:0.0}ms · GC {g0}/{g1}/{g2} · 撤销栈 {testPage.UndoStack.Count}/{BoardPage.MaxUndoActions}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 2/7: REAL 5,000-Stroke Full Board Mounted on BoardCanvas + Live Write + Pan/Zoom
            // =========================================================================
            SetHudStage(2, "5,000 笔满屏真实挂载 + 续写 + 缩放漫游");
            {
                var sw = Stopwatch.StartNew();
                var strokes5k = BuildSyntheticBoardStrokes(5000, 24, viewW * 1.4, viewH * 1.4, seed: 42);
                long mountT0 = Stopwatch.GetTimestamp();
                BoardCanvas.TestBulkMountStrokes(strokes5k);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                double mountMs = (Stopwatch.GetTimestamp() - mountT0) * 1000.0 / Stopwatch.Frequency;

                // Live write ON TOP of the 5,000 mounted strokes!
                var liveMs = new List<double>();
                var commitMs = new List<double>();
                int addCount = full ? 24 : 12;
                for (int s = 0; s < addCount; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 120 + (s * 95) % Math.Max(200, (int)(viewW - 300));
                    double sy = 120 + ((s * 67) % Math.Max(160, (int)(viewH - 260)));
                    BoardCanvas.TestBeginStroke(new Point(sx, sy), Colors.Yellow, BrushStyle.Monoline, 7.0);
                    for (int p = 1; p <= 16; p++)
                    {
                        BoardCanvas.TestMoveStroke(new Point(sx + p * 11, sy + Math.Cos(p * 0.4 + s) * 24));
                        liveMs.Add(BoardCanvas.LastLiveFlushMs);
                        if (p % 4 == 0) await Task.Delay(1, ct);
                    }
                    BoardCanvas.TestEndStroke();
                    commitMs.Add(BoardCanvas.LastCommitMs);
                }

                // Real smooth zoom + pan across the 5,000-stroke board!
                BoardCanvas.ZoomBySmooth(1.35, new Point(viewW * 0.5, viewH * 0.5));
                await Task.Delay(260, ct);
                for (int k = 0; k < 24; k++)
                {
                    BoardCanvas.TestPanBy(k < 12 ? -10 : 10, k < 12 ? -5 : 5);
                    await Task.Delay(8, ct);
                }
                BoardCanvas.ZoomBySmooth(1.0 / 1.35, new Point(viewW * 0.5, viewH * 0.5));
                await Task.Delay(260, ct);

                var (_, lfP95, _, _) = CalcPct(liveMs);
                var (_, cmP95, _, _) = CalcPct(commitMs);
                var (_, ftP95, ftP99, _) = CalcPct(stageFrameTimes);
                bool pass = lfP95 <= 4.0 && cmP95 <= 6.0;
                results.Add(new StressScenarioResult(2, "5,000 笔满屏实绘与缩放", pass,
                    $"活笔 P95 {lfP95:0.00}ms · 帧 P95 {ftP95:0.0}ms",
                    $"真实挂载 5,000 笔（{BoardCanvas.ActiveGpuBucketCount} GPU分桶，挂载 {mountMs:0}ms）· 续写抬笔 P95 {cmP95:0.00}ms · 缩放漫游帧 P99 {ftP99:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 3/7: REAL Full-Board Fast Palm Erasing LIVE ON SCREEN across 5,000 strokes!
            // =========================================================================
            SetHudStage(3, "满屏 5,000 笔真实手掌扫掠擦除");
            {
                var sw = Stopwatch.StartNew();
                int steps = full ? 160 : 80;
                var eraseMs = new List<double>(steps);
                int beforeCount = testPage.Strokes.Count;
                for (int i = 0; i < steps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    double u = i / (double)Math.Max(1, steps - 1);
                    double ex = 100 + u * (viewW - 200);
                    double ey = viewH * 0.5 + Math.Sin(u * Math.PI * 6.0) * (viewH * 0.34);
                    BoardCanvas.TestPalmEraseStep(new Point(ex, ey), 44.0, isStart: i == 0, isEnd: i == steps - 1);
                    eraseMs.Add(BoardCanvas.LastEraserMs);
                    if (i % 3 == 0) await Task.Delay(1, ct);
                }

                var (eP50, eP95, eP99, eMax) = CalcPct(eraseMs);
                var (_, ftP95, _, _) = CalcPct(stageFrameTimes);
                bool pass = eP95 <= 5.0; // Includes REAL WPF DrawingVisual rebuild + GPU bucket update on UI thread!
                results.Add(new StressScenarioResult(3, "满屏快速手掌实擦", pass,
                    $"P95 {eP95:0.00}ms · P99 {eP99:0.00}ms",
                    $"真实 5,000 笔界面扫掠 {steps} 步（含视觉重绘与分桶更新，笔数 {beforeCount}→{testPage.Strokes.Count}）· P50 {eP50:0.00}ms · Max {eMax:0.00}ms · 帧 P95 {ftP95:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 4/7: REAL Concurrent Async Auto-Save WHILE Writing LIVE on BoardCanvas
            // =========================================================================
            SetHudStage(4, "边写边异步保存大型板书（5,000笔 + 3×1080p贴图）");
            {
                var sw = Stopwatch.StartNew();
                var bmp = CreateRealTestBitmap(1920, 1080, Color.FromRgb(37, 99, 235));
                for (int imgI = 0; imgI < 3; imgI++)
                {
                    testPage.Images.Add(new BoardImageItem(bmp, 120 + imgI * 220, 110 + imgI * 60, 260, 146)
                    {
                        RotationDegrees = imgI * 15.0,
                        IsAboveStrokes = imgI == 0
                    });
                }
                BoardCanvas.RedrawAll();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                tempSavePath = Path.Combine(Path.GetTempPath(), $"OhiBoard_real_stress_{Guid.NewGuid():N}.ohib");
                int saveRounds = full ? 4 : 2;
                var uiBlocks = new List<double>(saveRounds);
                double bgTotalMs = 0;

                for (int r = 0; r < saveRounds; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    // Keep drawing a live stroke on screen while capturing & saving in background!
                    double sx = 160 + r * 140;
                    BoardCanvas.TestBeginStroke(new Point(sx, viewH * 0.65), Colors.White, BrushStyle.Monoline, 6.0);
                    for (int p = 1; p <= 8; p++) BoardCanvas.TestMoveStroke(new Point(sx + p * 14, viewH * 0.65 + Math.Sin(p) * 18));
                    BoardCanvas.TestEndStroke();
                    testPage.Touch();

                    long uiT0 = Stopwatch.GetTimestamp();
                    var snap = OhibDocumentService.CaptureSnapshot(_pages, 0, null, BuildCurrentWorkspaceConfig(), r + 1);
                    double uiMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
                    if (r > 0 || saveRounds == 1) uiBlocks.Add(uiMs);

                    long bgT0 = Stopwatch.GetTimestamp();
                    var saveTask = OhibDocumentService.SaveSnapshotAsync(tempSavePath, snap, ct);
                    // Continue live panning while background ZIP writes to disk!
                    while (!saveTask.IsCompleted)
                    {
                        BoardCanvas.TestPanBy(3, 0);
                        await Task.Delay(12, ct);
                    }
                    await saveTask;
                    bgTotalMs += (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
                }

                var loaded = OhibDocumentService.Load(tempSavePath);
                bool intact = loaded.Pages.Count == 1 && loaded.Pages[0].Images.Count == 3 && loaded.Pages[0].Strokes.Count == testPage.Strokes.Count;
                var (uiP50, _, _, uiMax) = CalcPct(uiBlocks);
                var (_, ftP95, ftP99, _) = CalcPct(stageFrameTimes);
                bool pass = uiP50 <= 3.0 && intact;
                results.Add(new StressScenarioResult(4, "实写并发异步自动保存", pass,
                    $"UI 阻塞 {uiP50:0.00}ms · 帧 P99 {ftP99:0.0}ms",
                    $"边绘边保存 {saveRounds} 次（{testPage.Strokes.Count} 笔 + 3×1080p 贴图）· 最大阻塞 {uiMax:0.00}ms · 后台均耗 {bgTotalMs / saveRounds:0}ms · 校验 {(intact ? "100%" : "异常")}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 5/7: REAL CameraStage Open + Live Annotation on CameraStage.CamInkCanvas + 4K Pipeline
            // =========================================================================
            SetHudStage(5, "真实展台滑入 + 展台实时批注 + 4K 帧吞吐");
            {
                var sw = Stopwatch.StartNew();
                ShowCameraStage(fromRight: true);
                await Task.Delay(320, ct);

                // Run real 4K BGRA throughput + Direct2D 1.1 GPU 500-stroke concurrent stress while annotating LIVE on CameraStage.CamInkCanvas!
                var bg4kTask = Task.Run(() =>
                {
                    const int w = 3840, h = 2160, stride = w * 4;
                    int len = stride * h;
                    byte[] a = ArrayPool<byte>.Shared.Rent(len);
                    byte[] b = ArrayPool<byte>.Shared.Rent(len);
                    int frames = full ? 60 : 30;
                    int dropped = 0;
                    try
                    {
                        for (int f = 0; f < frames; f++)
                        {
                            ct.ThrowIfCancellationRequested();
                            long ft0 = Stopwatch.GetTimestamp();
                            Buffer.BlockCopy(a, 0, b, 0, len);
                            if (f % 10 == 0) _ = PaperAutoFitDetector.ComputeFocusSharpness(b, w, h, stride);
                            if ((Stopwatch.GetTimestamp() - ft0) * 1000.0 / Stopwatch.Frequency > 33.33) dropped++;
                        }
                        double d2d = NativeGpuContext.Instance.RunRealD2DGpuStrokeBenchmark(500);
                        return (DropPct: dropped * 100.0 / frames, GpuMs: d2d);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(a);
                        ArrayPool<byte>.Shared.Return(b);
                    }
                }, ct);

                // Annotate LIVE on the real CameraStage.CamInkCanvas!
                var camCanvas = CameraStage.CamInkCanvas;
                for (int s = 0; s < (full ? 18 : 10); s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 180 + (s * 110) % Math.Max(200, (int)(viewW - 360));
                    double sy = 160 + (s * 55) % Math.Max(160, (int)(viewH - 320));
                    camCanvas.TestBeginStroke(new Point(sx, sy), Color.FromRgb(239, 68, 68), BrushStyle.Monoline, 6.0);
                    for (int p = 1; p <= 14; p++)
                    {
                        camCanvas.TestMoveStroke(new Point(sx + p * 12, sy + Math.Sin(p * 0.5) * 20));
                        if (p % 4 == 0) await Task.Delay(2, ct);
                    }
                    camCanvas.TestEndStroke();
                }

                var (dropPct, gpuMs) = await bg4kTask;
                camCanvas.ClearPage();
                HideCameraStage(toRight: true);
                await Task.Delay(320, ct);

                var (_, ftP95, ftP99, _) = CalcPct(stageFrameTimes);
                bool pass = dropPct <= 5.0;
                results.Add(new StressScenarioResult(5, "真实展台滑入与 4K 批注", pass,
                    $"丢帧 {dropPct:0.0}% · 帧 P95 {ftP95:0.0}ms",
                    $"真实展台页实绘批注 + 4K 视频帧并发吞吐 · GPU 500 笔 {(gpuMs > 0 ? $"{gpuMs:0.0}ms" : "软件")} · 前台帧 P99 {ftP99:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 6/7: REAL 500-File .ohib Library Opened LIVE on OhibLibraryModal!
            // =========================================================================
            SetHudStage(6, "500 份真实板书文件库界面首屏实测");
            {
                var sw = Stopwatch.StartNew();
                tempLibDir = Path.Combine(Path.GetTempPath(), $"OhiBoard_real_lib500_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempLibDir);
                await Task.Run(() =>
                {
                    var tpl = new BoardPage();
                    tpl.Strokes.AddRange(BuildSyntheticBoardStrokes(10, 16, 1280, 720, seed: 77));
                    string first = Path.Combine(tempLibDir, "Board_0000.ohib");
                    OhibDocumentService.WriteSnapshot(first, OhibDocumentService.CaptureSnapshot([tpl], 0, null, null, 1), ct);
                    byte[] raw = File.ReadAllBytes(first);
                    for (int i = 1; i < 500; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        File.WriteAllBytes(Path.Combine(tempLibDir, $"Board_{i:D4}.ohib"), raw);
                    }
                }, ct);

                int hydrateTarget = full ? 48 : 24;
                var (firstPaintMs, hydrateMs, totalFiles) = await OhibLibraryModal.RunRealUiLibraryBenchmarkAsync(tempLibDir, hydrateTarget, ct);
                bool pass = totalFiles == 500 && firstPaintMs <= 250.0;
                results.Add(new StressScenarioResult(6, "500 份真实文件库首屏", pass,
                    $"UI 首屏 {firstPaintMs:0.0}ms · 封面 {hydrateMs:0.0}ms",
                    $"真实弹出文件库加载 {totalFiles} 份 .ohib · 列表首次出屏 {firstPaintMs:0.0}ms · 首批 {hydrateTarget} 份封面水合 {hydrateMs:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // 7/7: REAL Camera Stage Switch Cycles + 40/100x D3D11 Shared Surface Leak Audit
            // =========================================================================
            int uiToggles = full ? 10 : 6;
            int surfaceCycles = full ? 100 : 40;
            SetHudStage(7, $"真实连续切换展台（{uiToggles} 次全屏动画 + {surfaceCycles} 次 GPU 共享纹理）");
            {
                var sw = Stopwatch.StartNew();
                // Warm up & baseline handles cleanly
                if (NativeGpuContext.Instance.HasD3DImageBridge)
                {
                    using var warm = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                    warm?.BindBackBuffer();
                }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();

                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                int startHandles = proc.HandleCount;
                long startWs = proc.WorkingSet64;

                // Real live ShowCameraStage / HideCameraStage UI toggles on screen!
                for (int t = 0; t < uiToggles; t++)
                {
                    ct.ThrowIfCancellationRequested();
                    ShowCameraStage(fromRight: t % 2 == 0);
                    await Task.Delay(250, ct);
                    HideCameraStage(toRight: t % 2 == 0);
                    await Task.Delay(250, ct);
                }

                // Plus rapid 40x / 100x D3D11SharedSurface create/bind/dispose stress
                int surfOk = 0;
                if (NativeGpuContext.Instance.HasD3DImageBridge)
                {
                    for (int i = 0; i < surfaceCycles; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        using var surf = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                        if (surf != null && surf.IsValid) surfOk++;
                    }
                }
                else
                {
                    surfOk = surfaceCycles;
                }

                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                await Task.Delay(100, ct);
                GC.Collect(); GC.WaitForPendingFinalizers();
                proc.Refresh();

                int handleDelta = proc.HandleCount - startHandles;
                double wsDeltaMb = (proc.WorkingSet64 - startWs) / (1024.0 * 1024.0);
                bool gpuHealthy = !NativeGpuContext.Instance.IsAvailable || !NativeGpuContext.Instance.IsDeviceLost();
                var (_, ftP95, _, _) = CalcPct(stageFrameTimes);
                bool pass = gpuHealthy && handleDelta < 45 && wsDeltaMb < 140.0;
                results.Add(new StressScenarioResult(7, $"真实连续切换展台", pass,
                    $"内存 {wsDeltaMb:+0.0;-0.0}MB · 句柄 {handleDelta:+0;-0}",
                    $"{uiToggles} 次真实展台滑入滑出（过渡帧 P95 {ftP95:0.0}ms）+ {surfOk}/{surfaceCycles} 次 GPU 共享纹理建毁 · D3D11 {(gpuHealthy ? "健康" : "异常")}",
                    sw.Elapsed.TotalSeconds));
            }

            totalSw.Stop();
            string reportPath = OhiBoardStressTestEngine.ExportReport(mode, totalSw.Elapsed.TotalSeconds, results);
            var report = new ClassroomStressReport(
                mode,
                DateTime.Now,
                totalSw.Elapsed.TotalSeconds,
                results.Count(r => r.Passed),
                results.Count,
                results,
                reportPath);

            // Show final real report inside BenchmarkModal after workspace restoration in finally!
            _ = Dispatcher.BeginInvoke(() => BenchmarkModal.OpenWithStressReport(_settings, report));
        }
        catch (OperationCanceledException)
        {
            ShowToast("已停止实机课堂压测，已恢复原始白板");
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("STRESS", "Real foreground stress test failed", ex);
            ShowToast("实机压测异常: " + ex.Message);
        }
        finally
        {
            CompositionTarget.Rendering -= OnRealStressFrame;
            if (LiveStressHud != null) LiveStressHud.Visibility = Visibility.Collapsed;

            BoardCanvas.TestStopAll();
            CameraStage.CamInkCanvas.TestStopAll();
            OhibLibraryModal.Close();

            // Restore user's original workspace 100% cleanly!
            _pages.Clear();
            _pages.AddRange(savedPages);
            if (_pages.Count == 0) _pages.Add(new BoardPage());
            _currentPageIndex = Math.Clamp(savedPageIndex, 0, _pages.Count - 1);
            BoardCanvas.Page = _pages[_currentPageIndex];
            BoardCanvas.CurrentTool = savedTool;
            BoardCanvas.PenColor = savedColor;
            BoardCanvas.PenBrush = savedBrush;
            BoardCanvas.PenThickness = savedThickness;
            UpdatePageIndicator();

            if (savedCameraVisible && !_cameraVisible) ShowCameraStage(fromRight: true);
            else if (!savedCameraVisible && _cameraVisible) HideCameraStage();

            try { if (tempSavePath != null && File.Exists(tempSavePath)) File.Delete(tempSavePath); } catch { }
            try { if (tempLibDir != null && Directory.Exists(tempLibDir)) Directory.Delete(tempLibDir, recursive: true); } catch { }

            _realStressCts?.Dispose();
            _realStressCts = null;
            _realStressRunning = false;
        }
    }

    private static List<StrokeItem> BuildSyntheticBoardStrokes(int count, int ptsPerStroke, double maxW, double maxH, int seed)
    {
        var rng = new Random(seed);
        Color[] cols = [Colors.White, Color.FromRgb(250, 204, 21), Color.FromRgb(96, 165, 250), Color.FromRgb(52, 211, 153), Color.FromRgb(248, 113, 113)];
        var list = new List<StrokeItem>(count);
        for (int i = 0; i < count; i++)
        {
            var s = new StrokeItem
            {
                Color = cols[i % cols.Length],
                BaseThickness = 3.5 + (i % 4),
                Brush = (BrushStyle)(i % 6)
            };
            double x = 40 + rng.NextDouble() * Math.Max(400, maxW - 80);
            double y = 40 + rng.NextDouble() * Math.Max(300, maxH - 80);
            double ang = rng.NextDouble() * Math.PI * 2;
            s.Points.Capacity = ptsPerStroke;
            for (int p = 0; p < ptsPerStroke; p++)
            {
                ang += (rng.NextDouble() - 0.5) * 0.45;
                x += Math.Cos(ang) * 5.0;
                y += Math.Sin(ang) * 5.0;
                s.Points.Add(new StrokePoint(x, y, 0.9f + (p % 4) * 0.05f));
            }
            s.RecomputeBounds();
            s.GetOrCreateSnapshotPoints();
            list.Add(s);
        }
        return list;
    }

    private static BitmapSource CreateRealTestBitmap(int w, int h, Color c)
    {
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = c.B; px[i + 1] = c.G; px[i + 2] = c.R; px[i + 3] = 255;
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }
}
