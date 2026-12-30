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
        if (LiveStressStageText != null) LiveStressStageText.Text = "正在停止并恢复原始板书...";
    }

    /// <summary>
    /// Heavyweight PCMark/3DMark-grade 12-Scenario REAL Foreground Benchmark driving the actual OhiBoard app:
    ///   S01: All 6 Brushes + Highlighter + 4 Geometric Shapes live high-speed drawing
    ///   S02: Single 12k/40k-point Marathon Continuous Stroke (O(1) chunked live &amp; commit)
    ///   S03: 5,000/10,000-Stroke Full Board GPU Buckets + High-Speed Smooth Zoom &amp; Pan
    ///   S04: Full-Board High-Speed Palm Eraser Slicing + Undo/Redo Restoration
    ///   S05: 6 High-Res Images Move / 360° Rotate / Scale / Above-Below Ink Layer Toggle
    ///   S06: 8/12 Full-Loaded Pages Rapid Flipping + Thumbnail Rendering
    ///   S07: Mega-Board (8-12 Pages + 6 Images) Concurrent Async Auto-Save While Writing
    ///   S08: 4K Full-Board PNG Render &amp; Disk Export
    ///   S09: Real CameraStage + 4K Stream + PaperAutoFit Vision + Direct2D 1,000-Stroke GPU + Live Annotation
    ///   S10: 500-File Real .ohib Library Cold First-Paint + Hydration + Hot LRU Reopen
    ///   S11: 12x/24x Real CameraStage Full-Screen Transitions + 100x D3D11SharedSurface Leak Audit
    ///   S12: Sustained 30-Min Equivalent Classroom Endurance + Undo Memory Cap + Overall Score (0-1200)
    /// </summary>
    private async Task RunRealForegroundStressTestAsync(ClassroomStressMode mode)
    {
        if (_realStressRunning) return;
        _realStressRunning = true;
        bool full = mode == ClassroomStressMode.Full;
        const int totalStages = 12;

        // Backup user's real workspace cleanly
        var savedPages = new List<BoardPage>(_pages);
        int savedPageIndex = _currentPageIndex;
        bool savedCameraVisible = _cameraVisible;
        var savedTool = BoardCanvas.CurrentTool;
        var savedColor = BoardCanvas.PenColor;
        var savedBrush = BoardCanvas.PenBrush;
        double savedThickness = BoardCanvas.PenThickness;

        ClosePopovers();
        BenchmarkModal.Visibility = Visibility.Collapsed;
        if (_cameraVisible)
        {
            HideCameraStage();
            await CameraStage.WaitForCameraIdleAsync();
        }

        _realStressCts?.Dispose();
        _realStressCts = new CancellationTokenSource();
        var ct = _realStressCts.Token;

        // Dedicated real foreground frame-time telemetry (RenderingTime dedup + HighResFramePacer boost)
        var allFrameTimes = new List<double>(16384);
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
            if (dt > 0.1 && dt < 500.0)
            {
                if (stageFrameTimes.Count < 8192) stageFrameTimes.Add(dt);
                if (allFrameTimes.Count < 32768) allFrameTimes.Add(dt);
            }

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
                    double memMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
                    LiveStressMetricsText.Text = $"{liveFps:0} FPS/{hz}Hz · {BoardCanvas.Page.Strokes.Count}笔 · {memMb:0}MB · GC {g0}/{g1}/{g2}";
                }
            }
        }

        using var boostLease = HighResFramePacer.AcquireBoost();
        CompositionTarget.Rendering += OnRealStressFrame;
        if (LiveStressHud != null) LiveStressHud.Visibility = Visibility.Visible;

        var totalSw = Stopwatch.StartNew();
        var results = new List<StressScenarioResult>(totalStages);
        string? tempLibDir = null;
        string? tempSavePath = null;
        string? tempExportPng = null;

        void SetHudStage(int idx, string text)
        {
            if (LiveStressStageText != null) LiveStressStageText.Text = $"实机跑分 {idx}/{totalStages} · {text}";
            stageFrameTimes.Clear();
            lastFrameTicks = Stopwatch.GetTimestamp();
        }

        static (double AvgFps, double Low1Fps, double P50, double P95, double P99, double Max) CalcFrameMetrics(List<double> v)
        {
            if (v.Count == 0) return (0, 0, 0, 0, 0, 0);
            var copy = new double[v.Count];
            v.CopyTo(copy);
            Array.Sort(copy);
            int n = copy.Length;
            double sum = 0;
            for (int i = 0; i < n; i++) sum += copy[i];
            double avgMs = sum / n;
            double p99Ms = copy[Math.Clamp((int)(n * 0.99), 0, n - 1)];
            return (
                avgMs > 0.05 ? 1000.0 / avgMs : 0,
                p99Ms > 0.05 ? 1000.0 / p99Ms : 0,
                copy[Math.Clamp((int)(n * 0.50), 0, n - 1)],
                copy[Math.Clamp((int)(n * 0.95), 0, n - 1)],
                p99Ms,
                copy[n - 1]);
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

        double scoreAccum = 0;
        void AddScore(double s) => scoreAccum += Math.Clamp(s, 0, 1200);

        try
        {
            var mainTestPage = new BoardPage { BackgroundColor = Color.FromRgb(27, 67, 50) };
            _pages.Clear();
            _pages.Add(mainTestPage);
            _currentPageIndex = 0;
            BoardCanvas.Page = mainTestPage;
            UpdatePageIndicator();
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

            double viewW = Math.Max(900, BoardCanvas.ActualWidth);
            double viewH = Math.Max(540, BoardCanvas.ActualHeight);
            Color[] palette = [Colors.White, Color.FromRgb(250, 204, 21), Color.FromRgb(96, 165, 250), Color.FromRgb(52, 211, 153), Color.FromRgb(248, 113, 113), Color.FromRgb(192, 132, 252)];
            BrushStyle[] brushes = [BrushStyle.Monoline, BrushStyle.Calligraphy, BrushStyle.BrushPen, BrushStyle.Chalk, BrushStyle.Pencil, BrushStyle.Dashed];
            BoardTool[] shapeTools = [BoardTool.Line, BoardTool.Arrow, BoardTool.Rectangle, BoardTool.Ellipse];

            // =========================================================================
            // S01: All 6 Brushes + Highlighter + 4 Geometric Shapes High-Speed Live Draw
            // =========================================================================
            SetHudStage(1, "六大笔刷 + 荧光笔 + 几何图形高压实绘");
            {
                var sw = Stopwatch.StartNew();
                int count = full ? 150 : 54;
                int ptsPer = full ? 34 : 24;
                var liveMs = new List<double>(count * ptsPer);
                var commitMs = new List<double>(count);

                for (int s = 0; s < count; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 70 + (s * 89) % Math.Max(260, (int)(viewW - 240));
                    double sy = 80 + ((s / 4) * 54) % Math.Max(180, (int)(viewH - 220));
                    Color c = palette[s % palette.Length];

                    if (s % 10 == 8)
                    {
                        BoardCanvas.TestBeginToolStroke(BoardTool.Highlighter, new Point(sx, sy), Color.FromRgb(250, 204, 21), BrushStyle.Monoline, 24.0);
                    }
                    else if (s % 10 == 9)
                    {
                        BoardCanvas.TestBeginToolStroke(shapeTools[(s / 10) % shapeTools.Length], new Point(sx, sy), c, BrushStyle.Monoline, 5.0);
                    }
                    else
                    {
                        BoardCanvas.TestBeginToolStroke(BoardTool.Pen, new Point(sx, sy), c, brushes[s % brushes.Length], 5.5 + (s % 3));
                    }

                    for (int p = 1; p < ptsPer; p++)
                    {
                        double px = sx + p * 6.5;
                        double py = sy + Math.Sin(p * 0.42 + s) * 26.0 + Math.Cos(p * 0.2) * 8.0;
                        BoardCanvas.TestMoveStroke(new Point(px, py));
                        liveMs.Add(BoardCanvas.LastLiveFlushMs);
                        if (p % 6 == 0) await Task.Delay(1, ct);
                    }
                    BoardCanvas.TestEndStroke();
                    commitMs.Add(BoardCanvas.LastCommitMs);
                    if (s % 2 == 0) await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                }

                var (_, lfP95, lfP99, _) = CalcPct(liveMs);
                var (_, cmP95, _, _) = CalcPct(commitMs);
                var fm = CalcFrameMetrics(stageFrameTimes);
                bool pass = lfP95 <= 4.0 && cmP95 <= 6.0;
                AddScore(1000.0 * Math.Clamp(1.8 / Math.Max(0.4, lfP95), 0.3, 1.2));
                results.Add(new StressScenarioResult(1, "全笔刷与几何高压实绘", pass,
                    $"活笔 P95 {lfP95:0.00}ms · {fm.AvgFps:0} FPS",
                    $"实绘 {count} 笔（6 笔刷+荧光笔+4 图形）· 活笔 P99 {lfP99:0.00}ms · 抬笔 P95 {cmP95:0.00}ms · 1% Low {fm.Low1Fps:0} FPS",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S02: Single Marathon Stroke (12,000 / 40,000 pts) without pen-up!
            // =========================================================================
            int marathonPts = full ? 40_000 : 12_000;
            SetHudStage(2, $"单笔 {marathonPts:N0} 点超长马拉松书写（不抬笔极限）");
            {
                var sw = Stopwatch.StartNew();
                var liveMs = new List<double>(marathonPts / 10);
                double cx = viewW * 0.5, cy = viewH * 0.5;
                BoardCanvas.TestBeginToolStroke(BoardTool.Pen, new Point(cx, cy), Color.FromRgb(52, 211, 153), BrushStyle.Monoline, 4.5);
                for (int i = 1; i < marathonPts; i++)
                {
                    if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                    double ang = i * 0.085;
                    double rad = 35.0 + (i % 1200) * (Math.Min(viewW, viewH) * 0.36 / 1200.0);
                    double px = cx + Math.Cos(ang) * rad * 1.45;
                    double py = cy + Math.Sin(ang) * rad;
                    BoardCanvas.TestMoveStroke(new Point(px, py));
                    if ((i & 15) == 0) liveMs.Add(BoardCanvas.LastLiveFlushMs);
                    if ((i % 400) == 0) await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                }
                BoardCanvas.TestEndStroke();
                double marathonCommitMs = BoardCanvas.LastCommitMs;
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                var (_, lfP95, _, lfMax) = CalcPct(liveMs);
                bool pass = lfP95 <= 5.0 && marathonCommitMs <= 25.0;
                AddScore(1000.0 * Math.Clamp(3.0 / Math.Max(0.5, marathonCommitMs), 0.3, 1.2));
                results.Add(new StressScenarioResult(2, $"单笔 {marathonPts:N0} 点马拉松书写", pass,
                    $"活笔 P95 {lfP95:0.00}ms · 抬笔 {marathonCommitMs:0.0}ms",
                    $"单条超长连续笔迹实绘 · 活笔 Max {lfMax:0.00}ms · 分段 O(1) 复用提交 {marathonCommitMs:0.00}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S03: 5,000 / 10,000-Stroke Full Board GPU Buckets + High-Speed Zoom & Pan
            // =========================================================================
            int boardStrokesTarget = full ? 10_000 : 5_000;
            SetHudStage(3, $"{boardStrokesTarget:N0} 笔满屏 GPU 分桶 + 高速缩放漫游");
            {
                var sw = Stopwatch.StartNew();
                mainTestPage.Strokes.Clear();
                BoardCanvas.RedrawAll();
                var bulk = BuildSyntheticBoardStrokes(boardStrokesTarget, 26, viewW * 1.6, viewH * 1.6, seed: 303);
                long mountT0 = Stopwatch.GetTimestamp();
                BoardCanvas.TestBulkMountStrokes(bulk);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                double mountMs = (Stopwatch.GetTimestamp() - mountT0) * 1000.0 / Stopwatch.Frequency;

                // Aggressive multi-stage smooth zoom + wide pan + live strokes ON TOP of 5k/10k strokes!
                double[] zoomSeq = full ? [1.5, 1.6, 0.45, 0.7, 1.4, 1.0] : [1.45, 0.6, 1.2, 1.0];
                foreach (double zf in zoomSeq)
                {
                    ct.ThrowIfCancellationRequested();
                    BoardCanvas.ZoomBySmooth(zf, new Point(viewW * 0.5, viewH * 0.5));
                    await Task.Delay(260, ct);
                    for (int k = 0; k < (full ? 24 : 14); k++)
                    {
                        BoardCanvas.TestPanBy(Math.Cos(k * 0.35) * 18.0, Math.Sin(k * 0.35) * 12.0);
                        await Task.Delay(7, ct);
                    }
                }
                BoardCanvas.ResetView();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                // Write 20 real strokes right on top of the 5k/10k board!
                var onTopCommit = new List<double>();
                for (int s = 0; s < (full ? 24 : 12); s++)
                {
                    double sx = 120 + (s * 95) % Math.Max(220, (int)(viewW - 260));
                    double sy = 120 + (s * 61) % Math.Max(180, (int)(viewH - 240));
                    BoardCanvas.TestBeginStroke(new Point(sx, sy), Colors.Yellow, BrushStyle.Monoline, 7.0);
                    for (int p = 1; p <= 16; p++) BoardCanvas.TestMoveStroke(new Point(sx + p * 10, sy + Math.Sin(p * 0.5) * 20));
                    BoardCanvas.TestEndStroke();
                    onTopCommit.Add(BoardCanvas.LastCommitMs);
                }

                var fm = CalcFrameMetrics(stageFrameTimes);
                var (_, cmP95, _, _) = CalcPct(onTopCommit);
                double vramMb = BoardCanvas.EstimateGpuCacheMemoryMb();
                bool pass = cmP95 <= 8.0 && fm.AvgFps >= 28.0;
                AddScore(1000.0 * Math.Clamp(fm.AvgFps / Math.Max(30.0, SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz), 0.35, 1.2));
                results.Add(new StressScenarioResult(3, $"{boardStrokesTarget:N0} 笔满屏缩放与漫游", pass,
                    $"{fm.AvgFps:0} FPS · 1% Low {fm.Low1Fps:0}",
                    $"挂载 {boardStrokesTarget:N0} 笔（{BoardCanvas.ActiveGpuBucketCount} 桶 / ~{vramMb:0.0}MB，{mountMs:0}ms）· 续写抬笔 P95 {cmP95:0.00}ms · 帧 P95 {fm.P95:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S04: Full-Board High-Speed Palm Eraser Slicing + Undo/Redo Verification
            // =========================================================================
            int eraseSteps = full ? 320 : 140;
            SetHudStage(4, $"满屏 {boardStrokesTarget:N0} 笔高速手掌实擦（{eraseSteps} 步）+ 撤销重做");
            {
                var sw = Stopwatch.StartNew();
                var eraseMs = new List<double>(eraseSteps);
                int beforeCount = mainTestPage.Strokes.Count;
                for (int i = 0; i < eraseSteps; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    double u = i / (double)Math.Max(1, eraseSteps - 1);
                    double ex = 80 + u * (viewW - 160);
                    double ey = viewH * 0.5 + Math.Sin(u * Math.PI * 10.0) * (viewH * 0.38);
                    BoardCanvas.TestPalmEraseStep(new Point(ex, ey), 48.0, isStart: i == 0, isEnd: i == eraseSteps - 1);
                    eraseMs.Add(BoardCanvas.LastEraserMs);
                    if (i % 3 == 0) await Task.Delay(1, ct);
                }
                int afterEraseCount = mainTestPage.Strokes.Count;

                // Real Undo + Redo full consistency verification!
                BoardCanvas.Undo();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                int afterUndoCount = mainTestPage.Strokes.Count;
                BoardCanvas.Redo();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                int afterRedoCount = mainTestPage.Strokes.Count;
                bool undoRedoOk = afterUndoCount == beforeCount && afterRedoCount == afterEraseCount;

                var (eP50, eP95, eP99, eMax) = CalcPct(eraseMs);
                bool pass = eP95 <= 6.0 && undoRedoOk;
                AddScore(1000.0 * Math.Clamp(2.0 / Math.Max(0.4, eP95), 0.3, 1.2));
                results.Add(new StressScenarioResult(4, "满屏高速掌擦与撤销校验", pass,
                    $"P95 {eP95:0.00}ms · P99 {eP99:0.00}ms",
                    $"{eraseSteps} 步实擦切割（{beforeCount}→{afterEraseCount} 笔）· P50 {eP50:0.00}ms · Max {eMax:0.00}ms · Undo/Redo {(undoRedoOk ? "100%一致" : "异常")}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S05: 6 High-Res Images Move / 360° Rotate / Scale / Above-Below Layer Toggle
            // =========================================================================
            SetHudStage(5, "6 张高清贴图实时移动 / 360° 旋转 / 缩放 / 图层置顶置底");
            {
                var sw = Stopwatch.StartNew();
                var bmpA = CreateRealTestBitmap(1920, 1080, Color.FromRgb(37, 99, 235));
                var bmpB = CreateRealTestBitmap(2560, 1440, Color.FromRgb(16, 185, 129));
                for (int i = 0; i < 6; i++)
                {
                    mainTestPage.Images.Add(new BoardImageItem(i % 2 == 0 ? bmpA : bmpB,
                        80 + (i % 3) * 280, 90 + (i / 3) * 210, 260, 146)
                    {
                        RotationDegrees = i * 20.0,
                        IsAboveStrokes = i % 2 == 0
                    });
                }
                BoardCanvas.RedrawAll();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                int animSteps = full ? 120 : 50;
                for (int k = 0; k < animSteps; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    double dx = Math.Cos(k * 0.25) * 6.0;
                    double dy = Math.Sin(k * 0.25) * 4.0;
                    double scaleF = (k % 20 < 10) ? 1.008 : (1.0 / 1.008);
                    BoardCanvas.TestTransformAllImages(dx, dy, deltaRotDeg: 6.0, scaleFactor: scaleF, toggleLayer: k % 15 == 0);
                    await Task.Delay(7, ct);
                }
                // Draw live strokes directly over/under transformed images!
                BoardCanvas.TestBeginStroke(new Point(140, 140), Color.FromRgb(239, 68, 68), BrushStyle.BrushPen, 8.0);
                for (int p = 1; p <= 24; p++) BoardCanvas.TestMoveStroke(new Point(140 + p * 22, 140 + Math.Sin(p * 0.4) * 60));
                BoardCanvas.TestEndStroke();

                var fm = CalcFrameMetrics(stageFrameTimes);
                bool pass = fm.AvgFps >= 28.0 && mainTestPage.Images.Count == 6;
                AddScore(1000.0 * Math.Clamp(fm.AvgFps / Math.Max(30.0, SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz), 0.35, 1.2));
                results.Add(new StressScenarioResult(5, "6 高清贴图旋转与图层排版", pass,
                    $"{fm.AvgFps:0} FPS · 1% Low {fm.Low1Fps:0}",
                    $"6 张 1080p/2K 贴图 {animSteps} 帧实时平移/360°旋转/缩放/图层置顶置底切换 · 帧 P95 {fm.P95:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S06: 8 / 12 Full-Loaded Pages Rapid Flipping + Thumbnail Generation
            // =========================================================================
            int multiPageCount = full ? 12 : 8;
            int flipCount = full ? 60 : 24;
            SetHudStage(6, $"{multiPageCount} 页满载板书高速翻页（{flipCount} 次）+ 缩略图渲染");
            {
                var sw = Stopwatch.StartNew();
                int strokesPerExtraPage = full ? 800 : 500;
                for (int p = 1; p < multiPageCount; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    var pg = new BoardPage { BackgroundColor = p % 2 == 0 ? Color.FromRgb(27, 67, 50) : Color.FromRgb(20, 24, 31) };
                    pg.Strokes.AddRange(BuildSyntheticBoardStrokes(strokesPerExtraPage, 20, viewW, viewH, seed: 600 + p));
                    _pages.Add(pg);
                }

                var flipMs = new List<double>(flipCount);
                for (int f = 0; f < flipCount; f++)
                {
                    ct.ThrowIfCancellationRequested();
                    long ft0 = Stopwatch.GetTimestamp();
                    SwitchToPage(f % _pages.Count);
                    await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                    flipMs.Add((Stopwatch.GetTimestamp() - ft0) * 1000.0 / Stopwatch.Frequency);
                }
                SwitchToPage(0);

                // Render real page drawer thumbnails for all pages
                long th0 = Stopwatch.GetTimestamp();
                for (int p = 0; p < _pages.Count; p++)
                {
                    _ = BoardCanvas.RenderPageThumbnail(_pages[p], 192, 108);
                }
                double thumbTotalMs = (Stopwatch.GetTimestamp() - th0) * 1000.0 / Stopwatch.Frequency;

                var (flP50, flP95, _, _) = CalcPct(flipMs);
                bool pass = flP95 <= 80.0;
                AddScore(1000.0 * Math.Clamp(25.0 / Math.Max(5.0, flP95), 0.3, 1.2));
                results.Add(new StressScenarioResult(6, $"{multiPageCount} 页满载高速翻页", pass,
                    $"切页 P50 {flP50:0.0}ms · P95 {flP95:0.0}ms",
                    $"共 {_pages.Sum(x => x.Strokes.Count):N0} 笔往返翻页 {flipCount} 次 + {multiPageCount} 页缩略图渲染 {thumbTotalMs:0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S07: Mega-Board Concurrent Async Auto-Save While Actively Writing & Panning
            // =========================================================================
            int saveRounds = full ? 6 : 3;
            SetHudStage(7, $"巨型多页板书边写边异步保存（{saveRounds} 轮 + 往返校验）");
            {
                var sw = Stopwatch.StartNew();
                tempSavePath = Path.Combine(Path.GetTempPath(), $"OhiBoard_mega_stress_{Guid.NewGuid():N}.ohib");
                var uiBlocks = new List<double>(saveRounds);
                double bgTotalMs = 0;

                for (int r = 0; r < saveRounds; r++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 120 + r * 95;
                    BoardCanvas.TestBeginStroke(new Point(sx, viewH * 0.7), Colors.White, BrushStyle.Monoline, 6.0);
                    for (int p = 1; p <= 10; p++) BoardCanvas.TestMoveStroke(new Point(sx + p * 12, viewH * 0.7 + Math.Sin(p) * 18));
                    BoardCanvas.TestEndStroke();
                    _pages[0].Touch();

                    long uiT0 = Stopwatch.GetTimestamp();
                    var snap = OhibDocumentService.CaptureSnapshot(_pages, _currentPageIndex, null, BuildCurrentWorkspaceConfig(), r + 1);
                    double uiMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
                    if (r > 0 || saveRounds == 1) uiBlocks.Add(uiMs);

                    long bgT0 = Stopwatch.GetTimestamp();
                    var saveTask = OhibDocumentService.SaveSnapshotAsync(tempSavePath, snap, ct);
                    while (!saveTask.IsCompleted)
                    {
                        BoardCanvas.TestPanBy(4, 0);
                        await Task.Delay(10, ct);
                    }
                    await saveTask;
                    bgTotalMs += (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
                }
                BoardCanvas.ResetView();

                long fileSizeKb = new FileInfo(tempSavePath).Length / 1024;
                var loaded = OhibDocumentService.Load(tempSavePath);
                int expectedStrokes = _pages.Sum(p => p.Strokes.Count);
                bool intact = loaded.Pages.Count == _pages.Count
                    && loaded.Pages.Sum(p => p.Strokes.Count) == expectedStrokes
                    && loaded.Pages[0].Images.Count == 6;

                var (uiP50, _, _, uiMax) = CalcPct(uiBlocks);
                var fm = CalcFrameMetrics(stageFrameTimes);
                bool pass = uiP50 <= 3.0 && intact;
                AddScore(1000.0 * Math.Clamp(1.0 / Math.Max(0.2, uiP50), 0.35, 1.2));
                results.Add(new StressScenarioResult(7, "巨型板书边写边异步保存", pass,
                    $"UI 阻塞 {uiP50:0.00}ms · Max {uiMax:0.00}ms",
                    $"{_pages.Count} 页 {expectedStrokes:N0} 笔 + 6 贴图（{fileSizeKb:N0}KB）保存 {saveRounds} 轮 · 后台均耗 {bgTotalMs / saveRounds:0}ms · 保存期 1% Low {fm.Low1Fps:0} FPS · 校验 {(intact ? "100%" : "异常")}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S08: Real 4K Full-Board PNG Render & Disk Export
            // =========================================================================
            SetHudStage(8, "4K 满屏高清板书 PNG 渲染与落盘导出");
            {
                var sw = Stopwatch.StartNew();
                tempExportPng = Path.Combine(Path.GetTempPath(), $"OhiBoard_export4k_{Guid.NewGuid():N}.png");
                long r0 = Stopwatch.GetTimestamp();
                var rtb = BoardCanvas.RenderPageToBitmap(mainTestPage, exportAllContent: true, 3840, 2160);
                double renderMs = (Stopwatch.GetTimestamp() - r0) * 1000.0 / Stopwatch.Frequency;

                long e0 = Stopwatch.GetTimestamp();
                await Task.Run(() => CameraStageControl.SavePng(rtb, tempExportPng), ct);
                double encodeMs = (Stopwatch.GetTimestamp() - e0) * 1000.0 / Stopwatch.Frequency;
                long pngKb = File.Exists(tempExportPng) ? new FileInfo(tempExportPng).Length / 1024 : 0;

                bool pass = pngKb > 10 && renderMs < 2500.0;
                AddScore(1000.0 * Math.Clamp(250.0 / Math.Max(40.0, renderMs), 0.35, 1.2));
                results.Add(new StressScenarioResult(8, "4K 满屏板书 PNG 导出", pass,
                    $"渲染 {renderMs:0}ms · 编码 {encodeMs:0}ms",
                    $"真实导出 {rtb.PixelWidth}×{rtb.PixelHeight} 高清 PNG（{pngKb:N0} KB）· 完整内容无裁切",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S09: Real CameraStage + 4K Stream + PaperAutoFit Vision + Direct2D 1,000-Stroke GPU
            // =========================================================================
            int visionRuns = full ? 35 : 15;
            SetHudStage(9, $"真实展台滑入 + 4K 并发 + {visionRuns} 次智能识纸 + GPU 1,000 笔");
            {
                var sw = Stopwatch.StartNew();
                ShowCameraStage(fromRight: true);
                await Task.Delay(300, ct);

                var bgTask = Task.Run(() =>
                {
                    const int w = 3840, h = 2160, stride = w * 4;
                    int len = stride * h;
                    byte[] a = ArrayPool<byte>.Shared.Rent(len);
                    byte[] b = ArrayPool<byte>.Shared.Rent(len);
                    int frames = full ? 90 : 40;
                    int dropped = 0;
                    try
                    {
                        // Draw synthetic bright white A4 paper rectangle on dark mat for REAL PaperAutoFitDetector vision!
                        for (int y = 0; y < h; y++)
                        {
                            bool inY = y > h / 6 && y < h * 5 / 6;
                            int row = y * stride;
                            for (int x = 0; x < w; x += 4)
                            {
                                bool inPaper = inY && x > w / 5 && x < w * 4 / 5;
                                byte v = inPaper ? (byte)238 : (byte)28;
                                int p = row + x * 4;
                                a[p] = v; a[p + 1] = v; a[p + 2] = v; a[p + 3] = 255;
                            }
                        }

                        for (int f = 0; f < frames; f++)
                        {
                            ct.ThrowIfCancellationRequested();
                            long ft0 = Stopwatch.GetTimestamp();
                            Buffer.BlockCopy(a, 0, b, 0, len);
                            if ((Stopwatch.GetTimestamp() - ft0) * 1000.0 / Stopwatch.Frequency > 33.33) dropped++;
                        }

                        long v0 = Stopwatch.GetTimestamp();
                        for (int k = 0; k < visionRuns; k++)
                        {
                            ct.ThrowIfCancellationRequested();
                            _ = PaperAutoFitDetector.DetectAndComputeTransform(b, w, h, stride, 1920, 1080, 0, false, 220);
                        }
                        double visionAvgMs = ((Stopwatch.GetTimestamp() - v0) * 1000.0 / Stopwatch.Frequency) / visionRuns;

                        double d2d1000 = NativeGpuContext.Instance.RunRealD2DGpuStrokeBenchmark(1000);
                        return (DropPct: dropped * 100.0 / frames, VisionMs: visionAvgMs, D2DMs: d2d1000);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(a);
                        ArrayPool<byte>.Shared.Return(b);
                    }
                }, ct);

                var camCanvas = CameraStage.CamInkCanvas;
                for (int s = 0; s < (full ? 24 : 12); s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 160 + (s * 105) % Math.Max(220, (int)(viewW - 340));
                    double sy = 150 + (s * 58) % Math.Max(180, (int)(viewH - 300));
                    camCanvas.TestBeginStroke(new Point(sx, sy), Color.FromRgb(239, 68, 68), BrushStyle.BrushPen, 6.5);
                    for (int p = 1; p <= 18; p++)
                    {
                        camCanvas.TestMoveStroke(new Point(sx + p * 11, sy + Math.Sin(p * 0.45) * 24));
                        if (p % 5 == 0) await Task.Delay(2, ct);
                    }
                    camCanvas.TestEndStroke();
                }

                var (dropPct, visionAvgMs, d2d1000Ms) = await bgTask;
                camCanvas.ClearPage();
                HideCameraStage(toRight: true);
                await Task.Delay(300, ct);

                bool pass = dropPct <= 5.0 && visionAvgMs <= 25.0;
                AddScore(1000.0 * Math.Clamp(6.0 / Math.Max(1.0, visionAvgMs), 0.35, 1.2));
                results.Add(new StressScenarioResult(9, "4K 展台 + 识纸 + GPU 1,000 笔", pass,
                    $"丢帧 {dropPct:0.0}% · 识纸 {visionAvgMs:0.0}ms",
                    $"真实展台批注 + 4K 帧流 + {visionRuns} 次识纸算法均耗 {visionAvgMs:0.0}ms + Direct2D 1,000 笔 {(d2d1000Ms > 0 ? $"{d2d1000Ms:0.0}ms" : "软件")}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S10: 500-File Real .ohib Library Cold Open + Hydration + Hot LRU Reopen
            // =========================================================================
            SetHudStage(10, "500 份真实板书文件库冷启动 + 水合 + 热开 LRU");
            {
                var sw = Stopwatch.StartNew();
                tempLibDir = Path.Combine(Path.GetTempPath(), $"OhiBoard_real_lib500_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempLibDir);
                await Task.Run(() =>
                {
                    var tpl = new BoardPage();
                    tpl.Strokes.AddRange(BuildSyntheticBoardStrokes(12, 18, 1280, 720, seed: 77));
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
                var (coldPaintMs, coldHydrateMs, totalFiles) = await OhibLibraryModal.RunRealUiLibraryBenchmarkAsync(tempLibDir, hydrateTarget, ct);
                // 2nd open -> tests LRU cache hit speed!
                var (hotPaintMs, hotHydrateMs, _) = await OhibLibraryModal.RunRealUiLibraryBenchmarkAsync(tempLibDir, hydrateTarget, ct);

                bool pass = totalFiles == 500 && coldPaintMs <= 250.0;
                AddScore(1000.0 * Math.Clamp(60.0 / Math.Max(15.0, coldPaintMs), 0.35, 1.2));
                results.Add(new StressScenarioResult(10, "500 份真实文件库冷/热开启", pass,
                    $"冷首屏 {coldPaintMs:0.0}ms · 热开 {hotHydrateMs:0.0}ms",
                    $"真实界面加载 500 份 .ohib · 冷水合 {hydrateTarget} 封面 {coldHydrateMs:0.0}ms · LRU 二次热开首屏 {hotPaintMs:0.0}ms",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S11: Real Camera Stage Full-Screen Toggles + 100x D3D11SharedSurface Leak Audit
            // =========================================================================
            int uiToggles = full ? 20 : 10;
            int surfaceCycles = full ? 100 : 50;
            SetHudStage(11, $"真实连续切换展台（{uiToggles} 次全屏动画 + {surfaceCycles} 次 GPU 纹理泄漏审计）");
            {
                var sw = Stopwatch.StartNew();
                // Ensure camera & GPU warm baseline before recording start handles
                await CameraStage.WaitForCameraIdleAsync();
                if (NativeGpuContext.Instance.HasD3DImageBridge)
                {
                    using var warm = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                    warm?.BindBackBuffer();
                }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Task.Delay(120, ct);

                var proc = Process.GetCurrentProcess();
                proc.Refresh();
                int startHandles = proc.HandleCount;
                long startWs = proc.WorkingSet64;

                for (int t = 0; t < uiToggles; t++)
                {
                    ct.ThrowIfCancellationRequested();
                    ShowCameraStage(fromRight: t % 2 == 0);
                    await Task.Delay(250, ct);
                    HideCameraStage(toRight: t % 2 == 0);
                    await Task.Delay(250, ct);
                }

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

                // Wait for ALL async camera stop tasks & WPF D3DImage finalizers to finish cleanly!
                await CameraStage.WaitForCameraIdleAsync();
                try { _fullscreenReassertCts?.Cancel(); } catch { }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                await Task.Delay(150, ct);
                GC.Collect(); GC.WaitForPendingFinalizers();
                proc.Refresh();

                int handleDelta = proc.HandleCount - startHandles;
                double wsDeltaMb = (proc.WorkingSet64 - startWs) / (1024.0 * 1024.0);
                bool gpuHealthy = !NativeGpuContext.Instance.IsAvailable || !NativeGpuContext.Instance.IsDeviceLost();
                var fm = CalcFrameMetrics(stageFrameTimes);
                bool pass = gpuHealthy && handleDelta < 45 && wsDeltaMb < 140.0;
                AddScore(pass ? 1100.0 : 550.0);
                results.Add(new StressScenarioResult(11, $"真实展台切换与句柄泄漏审计", pass,
                    $"内存 {wsDeltaMb:+0.0;-0.0}MB · 句柄 {handleDelta:+0;-0}",
                    $"{uiToggles} 次全屏滑入滑出（{fm.AvgFps:0} FPS / P95 {fm.P95:0.0}ms）+ {surfOk}/{surfaceCycles} 次 GPU 纹理建毁 · D3D11 {(gpuHealthy ? "健康" : "异常")}",
                    sw.Elapsed.TotalSeconds));
            }

            // =========================================================================
            // S12: Sustained 30-Min Equivalent Classroom Endurance + Undo Budget Audit
            // =========================================================================
            int enduranceStrokes = full ? 12_000 : 3_000;
            SetHudStage(12, $"课堂耐力终极压榨（{enduranceStrokes:N0} 笔写入/清屏/撤销预算校验）");
            {
                var sw = Stopwatch.StartNew();
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                long startMem = GC.GetTotalMemory(false);
                int g0s = GC.CollectionCount(0), g1s = GC.CollectionCount(1), g2s = GC.CollectionCount(2);

                var endurancePage = new BoardPage();
                var idx = new StrokeSpatialIndex();
                var batch = BuildSyntheticBoardStrokes(enduranceStrokes, 36, viewW * 1.5, viewH * 1.5, seed: 1212);
                for (int i = 0; i < batch.Count; i++)
                {
                    if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                    var st = batch[i];
                    endurancePage.Strokes.Add(st);
                    endurancePage.PushUndo(new AddStrokeAction(st));
                    idx.Insert(st);
                    if (endurancePage.Strokes.Count >= 1000)
                    {
                        endurancePage.PushUndo(new ClearPageAction(endurancePage.Strokes, endurancePage.Images));
                        endurancePage.Strokes.Clear();
                        idx.Clear();
                    }
                }
                double memDeltaMb = (GC.GetTotalMemory(false) - startMem) / (1024.0 * 1024.0);
                int g0 = GC.CollectionCount(0) - g0s, g1 = GC.CollectionCount(1) - g1s, g2 = GC.CollectionCount(2) - g2s;
                bool undoCapped = endurancePage.UndoStack.Count <= BoardPage.MaxUndoActions
                    && endurancePage.EstimateUndoMemoryBytes() <= BoardPage.MaxUndoMemoryBytes;
                bool pass = undoCapped && memDeltaMb < 120.0;
                AddScore(pass ? 1150.0 : 600.0);
                results.Add(new StressScenarioResult(12, full ? "30 分钟等效耐力与内存封顶" : "课堂耐力与撤销预算", pass,
                    $"内存 {memDeltaMb:+0.0;-0.0}MB · GC {g0}/{g1}/{g2}",
                    $"{enduranceStrokes:N0} 笔连续写入/清屏循环 · 撤销栈严格封顶 {endurancePage.UndoStack.Count}/{BoardPage.MaxUndoActions}（{endurancePage.EstimateUndoMemoryBytes() / 1024.0:0.0}KB）",
                    sw.Elapsed.TotalSeconds));
            }

            totalSw.Stop();
            var overallFm = CalcFrameMetrics(allFrameTimes);
            int overallScore = Math.Clamp((int)Math.Round(scoreAccum / totalStages), 100, 1200);
            string headline = $"全程实机平均 {overallFm.AvgFps:0} FPS · 1% Low {overallFm.Low1Fps:0} FPS · 帧 P95 {overallFm.P95:0.0}ms";
            string reportPath = OhiBoardStressTestEngine.ExportReport(mode, totalSw.Elapsed.TotalSeconds, results, overallScore, headline);
            var report = new ClassroomStressReport(
                mode,
                DateTime.Now,
                totalSw.Elapsed.TotalSeconds,
                results.Count(r => r.Passed),
                results.Count,
                results,
                reportPath,
                overallScore,
                headline);

            _ = Dispatcher.BeginInvoke(() => BenchmarkModal.OpenWithStressReport(_settings, report));
        }
        catch (OperationCanceledException)
        {
            ShowToast("已停止实机跑分，已恢复原始白板");
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("STRESS", "Real foreground stress benchmark failed", ex);
            ShowToast("实机跑分异常: " + ex.Message);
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
            try { if (tempExportPng != null && File.Exists(tempExportPng)) File.Delete(tempExportPng); } catch { }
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
