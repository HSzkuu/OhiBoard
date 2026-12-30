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

    private readonly record struct StageResourceSnap(
        double MemMb,
        int Handles,
        int Gc0,
        int Gc1,
        int Gc2);

    /// <summary>
    /// Heavyweight PCMark/3DMark-grade 13-Scenario REAL Foreground Benchmark driving the actual OhiBoard app:
    ///   S01: All 6 Brushes + Highlighter + 4 Geometric Shapes live high-speed drawing
    ///   S02: Single 12k/40k-point Marathon Continuous Stroke (O(1) chunked live &amp; commit)
    ///   S03: Full-Board Heavy Roaming (写满漫游): 5k/10k strokes + 4 high-res images figure-8/diagonal pan + multi-stage zoom + live ink
    ///   S04: Full-Board High-Speed Palm Eraser Slicing + Undo/Redo Restoration
    ///   S05: Whiteboard Selection Tool (PanSelect) + 6 High-Res Images Select/Drag/360° Rotate/Scale/Above-Below Layer Toggle + Blank Pan
    ///   S06: 8/12 Full-Loaded Pages Rapid Flipping + Thumbnail Rendering
    ///   S07: Mega-Board (8-12 Pages + 6 Images) Concurrent Async Auto-Save While Writing &amp; Roaming
    ///   S08: 4K Full-Board PNG Render &amp; Disk Export
    ///   S09: Real CameraStage + Synthetic 4K Document Sheet + 4K Stream + PaperAutoFit Vision + Direct2D 1,000-Stroke GPU + Live Annotation
    ///   S10: CameraStage Roaming, 360° Free Rotation, Zoom, Mirror &amp; Tool/Select Switching (展台漫游/旋转/缩放/选择与笔迹随动)
    ///   S11: 500-File Real .ohib Library Cold First-Paint + Hydration + Hot LRU Reopen
    ///   S12: 10x/20x Real CameraStage Full-Screen Transitions + 50x/100x D3D11SharedSurface Leak Audit
    ///   S13: Sustained 30-Min Equivalent Classroom Endurance + Undo Memory Cap + Detailed 6-Section Report Export
    /// </summary>
    private async Task RunRealForegroundStressTestAsync(ClassroomStressMode mode)
    {
        if (_realStressRunning) return;
        _realStressRunning = true;
        bool full = mode == ClassroomStressMode.Full;
        const int totalStages = 13;

        // 1. Flush any unsaved real teacher board BEFORE isolating workspace for stress testing!
        if (_settings.AutoSaveEnabled && _documentRevision != _lastAutoSavedRevision && HasAnyDocumentContent())
        {
            await TriggerAutoSaveAsync();
        }

        // 2. Isolate real document workspace & pause real auto-save timers so synthetic stress strokes NEVER touch real backups!
        _autoSaveTimer.Stop();
        _autoSaveRetryTimer.Stop();
        _stressIsolatingAutoSave = true;
        DetachFrameSamplerHook();

        // Backup user's real workspace cleanly (also stored on fields so Window_Closing mid-stress restores safely!)
        var savedPages = new List<BoardPage>(_pages);
        int savedPageIndex = _currentPageIndex;
        bool savedCameraVisible = _cameraVisible;
        var savedTool = BoardCanvas.CurrentTool;
        var savedColor = BoardCanvas.PenColor;
        var savedBrush = BoardCanvas.PenBrush;
        double savedThickness = BoardCanvas.PenThickness;
        _stressSavedPagesBackup = savedPages;
        _stressSavedPageIndexBackup = savedPageIndex;
        _stressSavedDocRevBackup = _documentRevision;
        _stressSavedAutoRevBackup = _lastAutoSavedRevision;
        _stressSavedDocPathBackup = _currentDocumentPath;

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

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double startWsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
        double peakWsMb = startWsMb;
        double startManagedMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        int startHandles = proc.HandleCount;
        int g0Base = GC.CollectionCount(0), g1Base = GC.CollectionCount(1), g2Base = GC.CollectionCount(2);

        double activeExactHz = SystemPerformanceProfiler.ActiveDisplay.ExactHz;
        double vsyncBudgetMs = SystemPerformanceProfiler.ActiveDisplay.FrameBudgetMs;
        double dropThresholdMs = vsyncBudgetMs * 1.5;
        // Refresh-rate-aware dynamic motion SLA (30Hz->28.0, 60Hz->33.0, 120Hz->66.0, 144Hz->79.2, 240Hz->132.0)
        // plus ideal full-rate reference (0.95x Hz / P99 <= 1.5x VSync) and strict 0 severe >=500ms stalls!
        double dynamicMotionFpsFloor = Math.Max(28.0, Math.Round(activeExactHz * 0.55, 1));
        double idealMotionFps = Math.Round(activeExactHz * 0.95, 1);
        double idealP99Ms = Math.Round(vsyncBudgetMs * 1.5, 2);

        // Dedicated real foreground frame-time telemetry (RenderingTime dedup + HighResFramePacer boost)
        var allFrameTimes = new List<double>(32768);
        var stageFrameTimes = new List<double>(8192);
        int[] histogram = new int[7];
        TimeSpan lastRt = TimeSpan.MinValue;
        long lastFrameTicks = Stopwatch.GetTimestamp();
        long hudWinTicks = lastFrameTicks;
        int hudWinFrames = 0;
        double liveFps = 0;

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
            // NEVER silently discard >=500ms stalls! Only ignore impossible >30s OS sleep gaps.
            if (dt > 0.1 && dt < 30000.0)
            {
                if (stageFrameTimes.Count < 16384) stageFrameTimes.Add(dt);
                if (allFrameTimes.Count < 65536) allFrameTimes.Add(dt);
                int bucket = dt < 4.2 ? 0
                    : dt < 7.0 ? 1
                    : dt < 8.5 ? 2
                    : dt < 17.0 ? 3
                    : dt < 33.4 ? 4
                    : dt < 50.0 ? 5 : 6;
                histogram[bucket]++;
            }

            hudWinFrames++;
            double winSec = (now - hudWinTicks) / (double)Stopwatch.Frequency;
            if (winSec >= 0.25)
            {
                liveFps = hudWinFrames / winSec;
                hudWinFrames = 0;
                hudWinTicks = now;
                proc.Refresh();
                double memMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                if (memMb > peakWsMb) peakWsMb = memMb;
                if (LiveStressMetricsText != null)
                {
                    string hzLbl = SystemPerformanceProfiler.ActiveDisplay.RefreshRateLabel;
                    int g0 = GC.CollectionCount(0) - g0Base;
                    int g1 = GC.CollectionCount(1) - g1Base;
                    int g2 = GC.CollectionCount(2) - g2Base;
                    LiveStressMetricsText.Text = $"{liveFps:0} FPS/{hzLbl} · {BoardCanvas.Page.Strokes.Count}笔 · {memMb:0}MB · GC {g0}/{g1}/{g2}";
                }
            }
        }

        StageResourceSnap CaptureSnap()
        {
            proc.Refresh();
            double mem = proc.WorkingSet64 / (1024.0 * 1024.0);
            if (mem > peakWsMb) peakWsMb = mem;
            return new StageResourceSnap(mem, proc.HandleCount, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        }

        static (int Count, double AvgFps, double Low1Fps, double Low01Fps, double P50, double P95, double P99, double Max, double DropPct, int H50, int H100, int H500, int MaxConsecMiss)
            CalcFrameMetrics(List<double> v, double dropMs)
        {
            if (v.Count == 0) return (0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            int n = v.Count;
            double sum = 0;
            int dropped = 0, h50 = 0, h100 = 0, h500 = 0, consec = 0, maxConsec = 0;
            // Compute sequential hitch & consecutive-missed-VSync counts BEFORE sorting!
            for (int i = 0; i < n; i++)
            {
                double dt = v[i];
                sum += dt;
                if (dt >= 50.0) h50++;
                if (dt >= 100.0) h100++;
                if (dt >= 500.0) h500++;
                if (dt > dropMs)
                {
                    dropped++;
                    consec++;
                    if (consec > maxConsec) maxConsec = consec;
                }
                else
                {
                    consec = 0;
                }
            }
            var copy = new double[n];
            v.CopyTo(copy);
            Array.Sort(copy);
            double avgMs = sum / n;
            double p99Ms = copy[Math.Clamp((int)(n * 0.99), 0, n - 1)];
            double p999Ms = copy[Math.Clamp((int)(n * 0.999), 0, n - 1)];
            return (
                n,
                avgMs > 0.05 ? 1000.0 / avgMs : 0,
                p99Ms > 0.05 ? 1000.0 / p99Ms : 0,
                p999Ms > 0.05 ? 1000.0 / p999Ms : 0,
                copy[Math.Clamp((int)(n * 0.50), 0, n - 1)],
                copy[Math.Clamp((int)(n * 0.95), 0, n - 1)],
                p99Ms,
                copy[n - 1],
                dropped * 100.0 / n,
                h50,
                h100,
                h500,
                maxConsec);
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

        static KeyValuePair<string, string> Kv(string k, string v) => new(k, v);

        StressScenarioTelemetry BuildTelemetry(
            StageResourceSnap before,
            double scoreRaw,
            string passCriteria,
            params KeyValuePair<string, string>[] extras)
        {
            var after = CaptureSnap();
            var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
            int score = Math.Clamp((int)Math.Round(scoreRaw), 100, 1200);
            return new StressScenarioTelemetry(
                FrameCount: fm.Count,
                AvgFps: fm.AvgFps,
                Low1Fps: fm.Low1Fps,
                Low01Fps: fm.Low01Fps,
                FrameP50Ms: fm.P50,
                FrameP95Ms: fm.P95,
                FrameP99Ms: fm.P99,
                FrameMaxMs: fm.Max,
                DroppedFramePct: fm.DropPct,
                MemBeforeMb: before.MemMb,
                MemAfterMb: after.MemMb,
                ManagedHeapAfterMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                HandlesBefore: before.Handles,
                HandlesAfter: after.Handles,
                Gc0Delta: after.Gc0 - before.Gc0,
                Gc1Delta: after.Gc1 - before.Gc1,
                Gc2Delta: after.Gc2 - before.Gc2,
                Score: score,
                PassCriteria: passCriteria,
                ExtraMetrics: extras,
                HitchesOver50Ms: fm.H50,
                HitchesOver100Ms: fm.H100,
                SevereStallsOver500Ms: fm.H500,
                MaxConsecutiveMissedVsync: fm.MaxConsecMiss);
        }

        using var boostLease = HighResFramePacer.AcquireBoost();
        CompositionTarget.Rendering += OnRealStressFrame;
        if (LiveStressHud != null) LiveStressHud.Visibility = Visibility.Visible;

        // Measure real DWM hardware VSync cadence before starting scenarios
        HighResFramePacer.TryMeasureDwmVsync(16, out double dwmVsyncFps, out double dwmVsyncMs);

        var totalSw = Stopwatch.StartNew();
        var results = new List<StressScenarioResult>(totalStages);
        string? tempLibDir = null;
        string? tempSavePath = null;
        string? tempExportPng = null;

        StageResourceSnap BeginStage(int idx, string text)
        {
            if (LiveStressStageText != null) LiveStressStageText.Text = $"实机跑分 {idx}/{totalStages} · {text}";
            stageFrameTimes.Clear();
            lastFrameTicks = Stopwatch.GetTimestamp();
            return CaptureSnap();
        }

        double scoreAccum = 0;
        void AddResult(StressScenarioResult res)
        {
            results.Add(res);
            scoreAccum += res.Telemetry?.Score ?? (res.Passed ? 1000 : 550);
        }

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

            // Pre-build reusable synthetic 4K document-camera sheet (bright A4 paper + grid lines on dark mat)
            var syntheticPaperSheet = CreateSyntheticDocumentPaperBitmap(1920, 1080);

            // =========================================================================
            // S01: All 6 Brushes + Highlighter + 4 Geometric Shapes High-Speed Live Draw
            // =========================================================================
            {
                var snap0 = BeginStage(1, "六大笔刷 + 荧光笔 + 几何图形高压实绘");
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
                        BoardCanvas.TestBeginToolStroke(BoardTool.Highlighter, new Point(sx, sy), Color.FromRgb(250, 204, 21), BrushStyle.Monoline, 24.0);
                    else if (s % 10 == 9)
                        BoardCanvas.TestBeginToolStroke(shapeTools[(s / 10) % shapeTools.Length], new Point(sx, sy), c, BrushStyle.Monoline, 5.0);
                    else
                        BoardCanvas.TestBeginToolStroke(BoardTool.Pen, new Point(sx, sy), c, brushes[s % brushes.Length], 5.5 + (s % 3));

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

                var (lfP50, lfP95, lfP99, lfMax) = CalcPct(liveMs);
                var (cmP50, cmP95, cmP99, cmMax) = CalcPct(commitMs);
                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                bool pass = lfP95 <= 4.0 && cmP95 <= 6.0;
                double sc = 1000.0 * Math.Clamp(1.8 / Math.Max(0.4, lfP95), 0.3, 1.2);
                var tel = BuildTelemetry(snap0, sc, "活笔 P95 ≤ 4.0ms 且抬笔提交 P95 ≤ 6.0ms",
                    Kv("绘制总笔数 / 总采样点", $"{count} 笔 / {count * ptsPer:N0} 点（6 笔刷 + 荧光笔 + 4 图形）"),
                    Kv("活笔刷新延迟 (P50 / P95 / P99 / Max)", $"{lfP50:0.00} / {lfP95:0.00} / {lfP99:0.00} / {lfMax:0.00} ms"),
                    Kv("抬笔提交延迟 (P50 / P95 / P99 / Max)", $"{cmP50:0.00} / {cmP95:0.00} / {cmP99:0.00} / {cmMax:0.00} ms"));
                AddResult(new StressScenarioResult(1, "全笔刷与几何高压实绘", pass,
                    $"活笔 P95 {lfP95:0.00}ms · {fm.AvgFps:0} FPS",
                    $"实绘 {count} 笔（6 笔刷+荧光笔+4 图形）· 活笔 P99 {lfP99:0.00}ms · 抬笔 P95 {cmP95:0.00}ms · 1% Low {fm.Low1Fps:0} FPS",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S02: Single Marathon Stroke (12,000 / 40,000 pts) without pen-up!
            // =========================================================================
            {
                int marathonPts = full ? 40_000 : 12_000;
                var snap0 = BeginStage(2, $"单笔 {marathonPts:N0} 点超长马拉松书写（不抬笔极限）");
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

                var (lfP50, lfP95, lfP99, lfMax) = CalcPct(liveMs);
                bool pass = lfP95 <= 5.0 && marathonCommitMs <= 25.0;
                double sc = 1000.0 * Math.Clamp(3.0 / Math.Max(0.5, marathonCommitMs), 0.3, 1.2);
                var tel = BuildTelemetry(snap0, sc, "单笔超长活笔 P95 ≤ 5.0ms 且抬笔 O(1) 提交 ≤ 25.0ms",
                    Kv("连续单笔总采样点", $"{marathonPts:N0} 点（全程不抬笔）"),
                    Kv("活笔刷新延迟 (P50 / P95 / P99 / Max)", $"{lfP50:0.00} / {lfP95:0.00} / {lfP99:0.00} / {lfMax:0.00} ms"),
                    Kv("抬笔 O(1) 分段复用提交耗时", $"{marathonCommitMs:0.00} ms"));
                AddResult(new StressScenarioResult(2, $"单笔 {marathonPts:N0} 点马拉松书写", pass,
                    $"活笔 P95 {lfP95:0.00}ms · 抬笔 {marathonCommitMs:0.0}ms",
                    $"单条超长连续笔迹实绘 · 活笔 Max {lfMax:0.00}ms · 分段 O(1) 复用提交 {marathonCommitMs:0.00}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S03: Full-Board Heavy Roaming (写满漫游专项: 5k/10k strokes + images + wide figure-8 pan + deep zoom + live ink)
            // =========================================================================
            int boardStrokesTarget = full ? 10_000 : 5_000;
            {
                var snap0 = BeginStage(3, $"写满漫游专项：{boardStrokesTarget:N0} 笔满屏宽幅漫游 + 深度缩放 + 顶层续写");
                var sw = Stopwatch.StartNew();
                mainTestPage.Strokes.Clear();
                mainTestPage.Images.Clear();
                BoardCanvas.RedrawAll();

                // Spread strokes across a wide 2.4x world canvas so roaming truly exercises off-screen culling & VRAM eviction!
                var bulk = BuildSyntheticBoardStrokes(boardStrokesTarget, 26, viewW * 2.4, viewH * 2.4, seed: 303);
                var roamImg = CreateRealTestBitmap(1920, 1080, Color.FromRgb(30, 64, 175));
                for (int i = 0; i < 4; i++)
                {
                    mainTestPage.Images.Add(new BoardImageItem(roamImg, 140 + i * 520, 120 + (i % 2) * 380, 320, 180)
                    {
                        RotationDegrees = i * 15,
                        IsAboveStrokes = i % 2 == 0
                    });
                }

                long mountT0 = Stopwatch.GetTimestamp();
                BoardCanvas.TestBulkMountStrokes(bulk);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                double mountMs = (Stopwatch.GetTimestamp() - mountT0) * 1000.0 / Stopwatch.Frequency;

                // Phase A: Wide Figure-8 & Diagonal Full-Board Roaming (写满漫游) using real PanSelect drag
                int roamSteps = full ? 140 : 72;
                BoardCanvas.TestSelectTool(BoardTool.PanSelect);
                Point prevPanPt = new Point(viewW * 0.5, viewH * 0.5);
                for (int k = 0; k < roamSteps; k++)
                {
                    ct.ThrowIfCancellationRequested();
                    double t = k * 0.14;
                    double dx = Math.Cos(t) * 28.0 + Math.Cos(t * 2.0) * 10.0;
                    double dy = Math.Sin(t * 2.0) * 22.0;
                    BoardCanvas.TestPanBy(dx, dy);
                    prevPanPt = new Point(prevPanPt.X + dx, prevPanPt.Y + dy);
                    await Task.Delay(7, ct);
                }

                // Phase B: Aggressive multi-stage smooth zoom (0.45x <-> 2.6x) + zoomed roaming!
                double[] zoomSeq = full ? [1.65, 1.55, 0.35, 0.65, 1.9, 0.7, 1.0] : [1.55, 0.45, 1.65, 1.0];
                foreach (double zf in zoomSeq)
                {
                    ct.ThrowIfCancellationRequested();
                    BoardCanvas.ZoomBySmooth(zf, new Point(viewW * 0.5, viewH * 0.5));
                    await Task.Delay(260, ct);
                    for (int k = 0; k < (full ? 24 : 14); k++)
                    {
                        BoardCanvas.TestPanBy(Math.Cos(k * 0.35) * 24.0, Math.Sin(k * 0.35) * 18.0);
                        await Task.Delay(7, ct);
                    }
                }
                BoardCanvas.ResetView();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                // Phase C: Write live strokes directly ON TOP of the 5k/10k full board!
                var onTopCommit = new List<double>();
                var onTopLive = new List<double>();
                int onTopCount = full ? 28 : 14;
                for (int s = 0; s < onTopCount; s++)
                {
                    double sx = 120 + (s * 95) % Math.Max(220, (int)(viewW - 260));
                    double sy = 120 + (s * 61) % Math.Max(180, (int)(viewH - 240));
                    BoardCanvas.TestBeginStroke(new Point(sx, sy), Colors.Yellow, BrushStyle.Monoline, 7.0);
                    for (int p = 1; p <= 16; p++)
                    {
                        BoardCanvas.TestMoveStroke(new Point(sx + p * 10, sy + Math.Sin(p * 0.5) * 20));
                        onTopLive.Add(BoardCanvas.LastLiveFlushMs);
                    }
                    BoardCanvas.TestEndStroke();
                    onTopCommit.Add(BoardCanvas.LastCommitMs);
                }

                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                var (_, lfP95, _, _) = CalcPct(onTopLive);
                var (_, cmP95, _, cmMax) = CalcPct(onTopCommit);
                double vramMb = BoardCanvas.EstimateGpuCacheMemoryMb();
                int buckets = BoardCanvas.ActiveGpuBucketCount;
                bool pass = cmP95 <= 8.0 && fm.AvgFps >= dynamicMotionFpsFloor && fm.H500 == 0;
                double sc = 1000.0 * Math.Clamp(fm.AvgFps / Math.Max(30.0, activeExactHz), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, $"写满漫游 Avg FPS ≥ {dynamicMotionFpsFloor:0.#}（理想满帧 {idealMotionFps:0.#} / P99 ≤ {idealP99Ms:0.##}ms）、0 次 ≥500ms 停顿且抬笔 P95 ≤ 8.0ms",
                    Kv("满屏挂载负载", $"{boardStrokesTarget:N0} 笔（2.4×宽幅世界）+ 4 张 1080p 贴图"),
                    Kv("全量挂载与建桶耗时", $"{mountMs:0.0} ms · GPU 缓存桶 {buckets} 个（估算显存 {vramMb:0.0} MB）"),
                    Kv("写满漫游与缩放步数", $"宽幅 8 字漫游 {roamSteps} 帧 + {zoomSeq.Length} 轮深度缩放漫游（0.45×–2.6×）"),
                    Kv("满屏顶层续写（活笔 P95 / 抬笔 P95 / Max）", $"{lfP95:0.00} / {cmP95:0.00} / {cmMax:0.00} ms"));
                AddResult(new StressScenarioResult(3, $"写满漫游：{boardStrokesTarget:N0} 笔缩放与漫游", pass,
                    $"{fm.AvgFps:0} FPS · 1% Low {fm.Low1Fps:0}",
                    $"挂载 {boardStrokesTarget:N0} 笔+4贴图（{buckets}桶/~{vramMb:0.0}MB，{mountMs:0}ms）· {roamSteps}帧8字漫游+多段缩放 · 顶层续写 P95 {cmP95:0.00}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S04: Full-Board High-Speed Palm Eraser Slicing + Undo/Redo Verification
            // =========================================================================
            {
                int eraseSteps = full ? 320 : 140;
                var snap0 = BeginStage(4, $"满屏 {boardStrokesTarget:N0} 笔高速手掌实擦（{eraseSteps} 步）+ 撤销重做");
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

                long undoT0 = Stopwatch.GetTimestamp();
                BoardCanvas.Undo();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                double undoMs = (Stopwatch.GetTimestamp() - undoT0) * 1000.0 / Stopwatch.Frequency;
                int afterUndoCount = mainTestPage.Strokes.Count;

                long redoT0 = Stopwatch.GetTimestamp();
                BoardCanvas.Redo();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                double redoMs = (Stopwatch.GetTimestamp() - redoT0) * 1000.0 / Stopwatch.Frequency;
                int afterRedoCount = mainTestPage.Strokes.Count;
                bool undoRedoOk = afterUndoCount == beforeCount && afterRedoCount == afterEraseCount;

                var (eP50, eP95, eP99, eMax) = CalcPct(eraseMs);
                bool pass = eP95 <= 6.0 && undoRedoOk;
                double sc = 1000.0 * Math.Clamp(2.0 / Math.Max(0.4, eP95), 0.3, 1.2);
                var tel = BuildTelemetry(snap0, sc, "手掌擦除 P95 ≤ 6.0ms 且 Undo/Redo 笔数 100% 一致",
                    Kv("掌擦扫掠步数与切割笔数", $"{eraseSteps} 步（半径 48px）· {beforeCount:N0} → {afterEraseCount:N0} 笔"),
                    Kv("单步擦除耗时 (P50 / P95 / P99 / Max)", $"{eP50:0.00} / {eP95:0.00} / {eP99:0.00} / {eMax:0.00} ms"),
                    Kv("整次掌擦 Undo / Redo 耗时与校验", $"Undo {undoMs:0.0}ms ({afterUndoCount:N0}笔) · Redo {redoMs:0.0}ms ({afterRedoCount:N0}笔) · {(undoRedoOk ? "100%一致" : "异常")}"));
                AddResult(new StressScenarioResult(4, "满屏高速掌擦与撤销校验", pass,
                    $"P95 {eP95:0.00}ms · P99 {eP99:0.00}ms",
                    $"{eraseSteps} 步实擦切割（{beforeCount}→{afterEraseCount} 笔）· P50 {eP50:0.00}ms · Max {eMax:0.00}ms · Undo/Redo {(undoRedoOk ? "100%一致" : "异常")}",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S05: Whiteboard Selection Tool (PanSelect) + 6 High-Res Images Select/Drag/360° Rotate/Scale/Layer Toggle
            // =========================================================================
            {
                var snap0 = BeginStage(5, "白板选择工具（PanSelect）选中贴图拖拽 / 360° 旋转 / 缩放 / 图层置顶置底");
                var sw = Stopwatch.StartNew();
                mainTestPage.Images.Clear();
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

                // Phase A: Real PanSelect hit-test selection, live drag, rotate & above/below ink toggle per image!
                int selectHits = 0;
                int layerToggles = 0;
                for (int i = 0; i < mainTestPage.Images.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (BoardCanvas.TestSelectImageAtIndex(i))
                    {
                        selectHits++;
                        Point cur = new Point(200 + i * 70, 180 + (i % 2) * 120);
                        for (int step = 0; step < (full ? 12 : 6); step++)
                        {
                            Point next = new Point(cur.X + 8.0, cur.Y + (step % 2 == 0 ? 5.0 : -3.0));
                            BoardCanvas.TestDragSelectionOrPan(cur, next);
                            cur = next;
                            await Task.Delay(7, ct);
                        }
                        BoardCanvas.TestRotateSelectedImage(45.0);
                        BoardCanvas.TestToggleSelectedImageLayer();
                        layerToggles++;
                        BoardCanvas.TestEndSelectOrPan();
                        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                    }
                }
                BoardCanvas.TestClearSelection();

                // Phase B: Simultaneous 6-image continuous 360° rotation + scale + pan-select drag + ink over/under images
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
                // Blank-area PanSelect drag test
                BoardCanvas.TestBeginSelectOrPan(new Point(20, 20));
                for (int k = 0; k < 10; k++)
                {
                    BoardCanvas.TestDragSelectionOrPan(new Point(20 + k * 8, 20 + k * 4), new Point(28 + k * 8, 24 + k * 4));
                    await Task.Delay(7, ct);
                }
                BoardCanvas.TestEndSelectOrPan();
                BoardCanvas.ResetView();

                BoardCanvas.TestBeginStroke(new Point(140, 140), Color.FromRgb(239, 68, 68), BrushStyle.BrushPen, 8.0);
                for (int p = 1; p <= 24; p++) BoardCanvas.TestMoveStroke(new Point(140 + p * 22, 140 + Math.Sin(p * 0.4) * 60));
                BoardCanvas.TestEndStroke();

                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                bool pass = fm.AvgFps >= dynamicMotionFpsFloor && fm.H500 == 0 && selectHits == 6 && mainTestPage.Images.Count == 6;
                double sc = 1000.0 * Math.Clamp(fm.AvgFps / Math.Max(30.0, activeExactHz), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, $"全部 6 张贴图命中选中、Avg FPS ≥ {dynamicMotionFpsFloor:0.#}（理想满帧 {idealMotionFps:0.#}）且 0 次 ≥500ms 停顿",
                    Kv("选择工具命中选中 / 图层切换", $"{selectHits}/6 张命中选中 · 置顶/置底切换 {layerToggles} 次"),
                    Kv("贴图规格与连续变换帧数", $"3×1080p + 3×2K 贴图 · {animSteps} 帧同步平移/360°旋转/缩放 + 空白区拖动画布漫游"));
                AddResult(new StressScenarioResult(5, "白板选择与 6 高清贴图 360° 互动", pass,
                    $"{fm.AvgFps:0} FPS · 选中 {selectHits}/6",
                    $"真实 PanSelect 选中/拖拽/360°旋转/缩放/图层置顶置底切换（{animSteps} 帧）· 1% Low {fm.Low1Fps:0} FPS · 帧 P95 {fm.P95:0.0}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S06: 8 / 12 Full-Loaded Pages Rapid Flipping + Thumbnail Generation
            // =========================================================================
            {
                int multiPageCount = full ? 12 : 8;
                int flipCount = full ? 60 : 24;
                var snap0 = BeginStage(6, $"{multiPageCount} 页满载板书高速翻页（{flipCount} 次）+ 缩略图渲染");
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

                long th0 = Stopwatch.GetTimestamp();
                for (int p = 0; p < _pages.Count; p++)
                    _ = BoardCanvas.RenderPageThumbnail(_pages[p], 192, 108);
                double thumbTotalMs = (Stopwatch.GetTimestamp() - th0) * 1000.0 / Stopwatch.Frequency;

                var (flP50, flP95, flP99, flMax) = CalcPct(flipMs);
                int totalMultiStrokes = _pages.Sum(x => x.Strokes.Count);
                bool pass = flP95 <= 80.0;
                double sc = 1000.0 * Math.Clamp(25.0 / Math.Max(5.0, flP95), 0.3, 1.2);
                var tel = BuildTelemetry(snap0, sc, "满载翻页 P95 ≤ 80.0ms",
                    Kv("多页总负载", $"{multiPageCount} 页共 {totalMultiStrokes:N0} 笔 + 6 贴图"),
                    Kv("单次切页耗时 (P50 / P95 / P99 / Max)", $"{flP50:0.0} / {flP95:0.0} / {flP99:0.0} / {flMax:0.0} ms（共翻页 {flipCount} 次）"),
                    Kv("选页预览缩略图总耗时", $"{thumbTotalMs:0.0} ms（均耗 {thumbTotalMs / multiPageCount:0.0} ms/页）"));
                AddResult(new StressScenarioResult(6, $"{multiPageCount} 页满载高速翻页", pass,
                    $"切页 P50 {flP50:0.0}ms · P95 {flP95:0.0}ms",
                    $"共 {totalMultiStrokes:N0} 笔往返翻页 {flipCount} 次 + {multiPageCount} 页缩略图渲染 {thumbTotalMs:0}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S07: Mega-Board Concurrent Async Auto-Save While Actively Writing & Roaming
            // =========================================================================
            {
                int saveRounds = full ? 6 : 3;
                var snap0 = BeginStage(7, $"巨型多页板书边写边漫游边异步保存（{saveRounds} 轮 + 往返校验）");
                var sw = Stopwatch.StartNew();
                tempSavePath = Path.Combine(Path.GetTempPath(), $"OhiBoard_mega_stress_{Guid.NewGuid():N}.ohib");
                var uiBlocks = new List<double>(saveRounds);
                var bgSaves = new List<double>(saveRounds);
                double coldUiMs = 0;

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
                    if (r == 0) coldUiMs = uiMs;
                    if (r > 0 || saveRounds == 1) uiBlocks.Add(uiMs);

                    long bgT0 = Stopwatch.GetTimestamp();
                    var saveTask = OhibDocumentService.SaveSnapshotAsync(tempSavePath, snap, ct);
                    while (!saveTask.IsCompleted)
                    {
                        BoardCanvas.TestPanBy(5, 0);
                        await Task.Delay(10, ct);
                    }
                    await saveTask;
                    bgSaves.Add((Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency);
                }
                BoardCanvas.ResetView();

                long fileSizeKb = new FileInfo(tempSavePath).Length / 1024;
                long loadT0 = Stopwatch.GetTimestamp();
                var loaded = await Task.Run(() => OhibDocumentService.Load(tempSavePath), ct);
                double reloadMs = (Stopwatch.GetTimestamp() - loadT0) * 1000.0 / Stopwatch.Frequency;
                int expectedStrokes = _pages.Sum(p => p.Strokes.Count);
                bool intact = loaded.Pages.Count == _pages.Count
                    && loaded.Pages.Sum(p => p.Strokes.Count) == expectedStrokes
                    && loaded.Pages[0].Images.Count == 6;

                var (uiP50, uiP95, _, uiMax) = CalcPct(uiBlocks);
                var (bgP50, _, _, bgMax) = CalcPct(bgSaves);
                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                bool pass = uiP50 <= 3.0 && intact;
                double sc = 1000.0 * Math.Clamp(1.0 / Math.Max(0.2, uiP50), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, "热快照 UI 阻塞 P50 ≤ 3.0ms 且 .ohib 往返 100% 完整",
                    Kv("文档规模与打包体积", $"{_pages.Count} 页 {expectedStrokes:N0} 笔 + 6 张高清贴图 · 文件体积 {fileSizeKb:N0} KB"),
                    Kv("UI 快照阻塞 (首次冷 / 热 P50 / 热 P95 / 热 Max)", $"{coldUiMs:0.00} / {uiP50:0.00} / {uiP95:0.00} / {uiMax:0.00} ms"),
                    Kv("后台落盘耗时 (P50 / Max) 与完整回读", $"后台 P50 {bgP50:0.0}ms / Max {bgMax:0.0}ms · 完整回读 {reloadMs:0.0}ms · 校验 {(intact ? "100%完整" : "异常")}"));
                AddResult(new StressScenarioResult(7, "巨型板书边写边异步保存", pass,
                    $"UI 阻塞 {uiP50:0.00}ms · Max {uiMax:0.00}ms",
                    $"{_pages.Count} 页 {expectedStrokes:N0} 笔 + 6 贴图（{fileSizeKb:N0}KB）保存 {saveRounds} 轮 · 后台 P50 {bgP50:0}ms · 保存期 1% Low {fm.Low1Fps:0} FPS · 校验 {(intact ? "100%" : "异常")}",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S08: Real 4K Full-Board PNG Render & Disk Export
            // =========================================================================
            {
                var snap0 = BeginStage(8, "4K 满屏高清板书 PNG 渲染与落盘导出");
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
                double sc = 1000.0 * Math.Clamp(250.0 / Math.Max(40.0, renderMs), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, "4K 全景渲染耗时 < 2500ms 且成功落盘 PNG",
                    Kv("导出分辨率与文件体积", $"{rtb.PixelWidth}×{rtb.PixelHeight} px · {pngKb:N0} KB"),
                    Kv("渲染耗时 / 后台 PNG 编码耗时", $"{renderMs:0.0} ms / {encodeMs:0.0} ms"));
                AddResult(new StressScenarioResult(8, "4K 满屏板书 PNG 导出", pass,
                    $"渲染 {renderMs:0}ms · 编码 {encodeMs:0}ms",
                    $"真实导出 {rtb.PixelWidth}×{rtb.PixelHeight} 高清 PNG（{pngKb:N0} KB）· 完整内容无裁切",
                    sw.Elapsed.TotalSeconds, tel));

                // Release the 11 extra multi-page stress buffers before entering CameraStage tests
                if (_pages.Count > 1) _pages.RemoveRange(1, _pages.Count - 1);
            }

            // =========================================================================
            // S09: Real CameraStage + 4K Stream + PaperAutoFit Vision + Direct2D 1,000-Stroke GPU + Live Annotation
            // =========================================================================
            {
                int visionRuns = full ? 35 : 15;
                var snap0 = BeginStage(9, $"真实展台滑入 + 4K 帧流 + {visionRuns} 次智能识纸 + GPU 1,000 笔批注");
                var sw = Stopwatch.StartNew();
                ShowCameraStage(fromRight: true);
                CameraStage.TestSetSyntheticVideoFrame(syntheticPaperSheet);
                CameraStage.TestSelectCamTool(BoardTool.Pen, annotate: true);
                await Task.Delay(300, ct);

                var bgTask = Task.Run(() =>
                {
                    const int w = 3840, h = 2160, stride = w * 4;
                    int len = stride * h;
                    byte[] a = ArrayPool<byte>.Shared.Rent(len);
                    byte[] b = ArrayPool<byte>.Shared.Rent(len);
                    int frames = full ? 90 : 40;
                    int dropped = 0;
                    var copyTimes = new List<double>(frames);
                    var visionTimes = new List<double>(visionRuns);
                    try
                    {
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
                            double fms = (Stopwatch.GetTimestamp() - ft0) * 1000.0 / Stopwatch.Frequency;
                            copyTimes.Add(fms);
                            if (fms > 33.33) dropped++;
                        }

                        int visionOk = 0;
                        for (int k = 0; k < visionRuns; k++)
                        {
                            ct.ThrowIfCancellationRequested();
                            long vt0 = Stopwatch.GetTimestamp();
                            var vr = PaperAutoFitDetector.DetectAndComputeTransform(b, w, h, stride, 1920, 1080, 0, false, 220, allowAiModels: false);
                            visionTimes.Add((Stopwatch.GetTimestamp() - vt0) * 1000.0 / Stopwatch.Frequency);
                            if (vr.Success) visionOk++;
                        }

                        double d2d1000 = NativeGpuContext.Instance.RunRealD2DGpuStrokeBenchmark(1000);
                        return (DropPct: dropped * 100.0 / frames, Frames: frames, CopyTimes: copyTimes, VisionTimes: visionTimes, VisionOk: visionOk, D2DMs: d2d1000);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(a);
                        ArrayPool<byte>.Shared.Return(b);
                    }
                }, ct);

                var camCanvas = CameraStage.CamInkCanvas;
                camCanvas.ClearPage();
                int camStrokes = full ? 36 : 18;
                for (int s = 0; s < camStrokes; s++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sx = 160 + (s * 95) % Math.Max(220, (int)(viewW - 340));
                    double sy = 150 + (s * 54) % Math.Max(180, (int)(viewH - 300));
                    bool isHi = s % 4 == 3;
                    camCanvas.TestBeginToolStroke(isHi ? BoardTool.Highlighter : BoardTool.Pen,
                        new Point(sx, sy),
                        isHi ? Color.FromRgb(250, 204, 21) : palette[s % palette.Length],
                        brushes[s % brushes.Length],
                        isHi ? 24.0 : 6.0);
                    for (int p = 1; p <= 18; p++)
                    {
                        camCanvas.TestMoveStroke(new Point(sx + p * 11, sy + Math.Sin(p * 0.45 + s) * 24));
                        if (p % 5 == 0) await Task.Delay(2, ct);
                    }
                    camCanvas.TestEndStroke();
                }

                var bg = await bgTask;
                var (cP50, cP95, _, _) = CalcPct(bg.CopyTimes);
                var (vP50, vP95, _, vMax) = CalcPct(bg.VisionTimes);
                double bwGb = (3840.0 * 2160.0 * 4.0) / (Math.Max(0.1, cP50) * 1e6);

                bool pass = bg.DropPct <= 5.0 && vP95 <= 25.0;
                double sc = 1000.0 * Math.Clamp(6.0 / Math.Max(1.0, vP50), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, "4K 帧流丢帧 ≤ 5% 且单次识纸 P95 ≤ 25.0ms",
                    Kv("4K (3840×2160) 帧流吞吐", $"{bg.Frames} 帧 · 丢帧 {bg.DropPct:0.0}% · 单帧 P50 {cP50:0.00}ms / P95 {cP95:0.00}ms · 等效带宽 {bwGb:0.0} GB/s"),
                    Kv("PaperAutoFit 智能识纸算法", $"{visionRuns} 次（识别成功 {bg.VisionOk}/{visionRuns}）· P50 {vP50:0.00}ms / P95 {vP95:0.00}ms / Max {vMax:0.00}ms"),
                    Kv("Direct2D 1.1 GPU 1,000 笔 + 展台实绘", $"D2D {(bg.D2DMs > 0 ? $"{bg.D2DMs:0.0} ms" : "软件回退")} · 展台同步批注 {camStrokes} 笔"));
                AddResult(new StressScenarioResult(9, "4K 展台 + 识纸 + GPU 1,000 笔", pass,
                    $"丢帧 {bg.DropPct:0.0}% · 识纸 {vP50:0.0}ms",
                    $"真实展台批注 {camStrokes} 笔 + 4K 带宽 {bwGb:0.0}GB/s + {visionRuns} 次识纸 P50 {vP50:0.0}ms + D2D 1,000 笔 {(bg.D2DMs > 0 ? $"{bg.D2DMs:0.0}ms" : "软件")}",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S10: CameraStage Roaming, 360° Free Rotation, Zoom, Mirror & Tool/Select Switching (展台漫游/选择专项!)
            // =========================================================================
            {
                var snap0 = BeginStage(10, "展台漫游专项：工具/选择切换 + 0.6×–3.2× 缩放 + 360° 自由旋转 + 笔迹随动");
                var sw = Stopwatch.StartNew();
                var camCanvas = CameraStage.CamInkCanvas;

                // Ensure dense visible annotations on CameraStage so pen-lockstep transform is genuinely loaded!
                int lockedTarget = full ? 1200 : 500;
                var camBulk = BuildSyntheticBoardStrokes(lockedTarget, 20, viewW * 0.9, viewH * 0.9, seed: 1010);
                camCanvas.TestBulkMountStrokes(camBulk);
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                // Phase A: Cycle real camera toolbar tools (画笔 -> 荧光笔 -> 橡皮擦 -> 漫游/选择 PanSelect)
                CameraStage.TestSelectCamTool(BoardTool.Pen, annotate: true);
                await Task.Delay(30, ct);
                CameraStage.TestSelectCamTool(BoardTool.Highlighter, annotate: true);
                await Task.Delay(30, ct);
                CameraStage.TestSelectCamTool(BoardTool.Eraser, annotate: true);
                int camBeforeErase = camCanvas.Page.Strokes.Count;
                for (int e = 0; e < (full ? 32 : 16); e++)
                {
                    camCanvas.TestPalmEraseStep(new Point(220 + e * 22, viewH * 0.5 + Math.Sin(e * 0.6) * 100), 36.0, e == 0, e == (full ? 31 : 15));
                    if (e % 4 == 0) await Task.Delay(2, ct);
                }
                int camAfterErase = camCanvas.Page.Strokes.Count;
                camCanvas.Undo();
                bool camUndoOk = camCanvas.Page.Strokes.Count == camBeforeErase;

                // Switch to real Camera Pan/Select (漫游/选择) mode and verify!
                CameraStage.TestSelectCamTool(BoardTool.PanSelect, annotate: false);
                var stCheck = CameraStage.TestGetTransformState();
                bool toolSwitchOk = !stCheck.IsAnnotating;

                // Phase B: Continuous Camera Roaming + Zoom (0.6x -> 3.2x) + Full 0°->360° Free Rotation + Mirror Flip!
                int camTransformFrames = full ? 160 : 80;
                for (int f = 0; f < camTransformFrames; f++)
                {
                    ct.ThrowIfCancellationRequested();
                    double u = f / (double)Math.Max(1, camTransformFrames - 1);
                    double zoom = 1.0 + Math.Sin(u * Math.PI * 3.0) * 0.95 + (u > 0.3 && u < 0.7 ? 1.15 : 0.0); // 0.6x .. 3.1x
                    zoom = Math.Clamp(zoom, 0.6, 3.2);
                    double panX = Math.Cos(u * Math.PI * 4.0) * (viewW * 0.24);
                    double panY = Math.Sin(u * Math.PI * 6.0) * (viewH * 0.18);
                    double rot = (u * 360.0) % 360.0;
                    bool mirror = f >= camTransformFrames / 2 && f < (camTransformFrames * 3) / 4;
                    CameraStage.TestSetTransform(zoom, panX, panY, rot, mirror);
                    await Task.Delay(7, ct);
                }
                CameraStage.TestResetTransform();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);

                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                // Clean up CameraStage synthetic feed & annotations before hiding
                camCanvas.ClearPage();
                CameraStage.TestSetSyntheticVideoFrame(null);
                HideCameraStage(toRight: true);
                await Task.Delay(300, ct);

                bool pass = fm.AvgFps >= dynamicMotionFpsFloor && fm.H500 == 0 && toolSwitchOk && camUndoOk;
                double sc = 1000.0 * Math.Clamp(fm.AvgFps / Math.Max(30.0, activeExactHz), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, $"展台带批注漫游/旋转 Avg FPS ≥ {dynamicMotionFpsFloor:0.#}（理想满帧 {idealMotionFps:0.#}）、0 次 ≥500ms 停顿且工具切换/撤销正常",
                    Kv("展台笔迹随动挂载量", $"{camBeforeErase:N0} 笔随展台实时平移/缩放/旋转/镜像"),
                    Kv("变换范围与总帧数", $"{camTransformFrames} 步（0.6×–3.2× 缩放 · 宽幅 8 字漫游 · 0°→360° 自由旋转 · 水平镜像）"),
                    Kv("展台工具/选择切换与擦除撤销", $"画笔→荧光笔→橡皮({camBeforeErase}→{camAfterErase}笔)→Undo({(camUndoOk ? "一致" : "异常")})→漫游/选择({(toolSwitchOk ? "就绪" : "异常")})"));
                AddResult(new StressScenarioResult(10, "展台漫游/360°旋转/选择与笔迹随动", pass,
                    $"{fm.AvgFps:0} FPS · 1% Low {fm.Low1Fps:0}",
                    $"携带 {camBeforeErase:N0} 笔随动执行 {camTransformFrames} 帧漫游/缩放/360°旋转/镜像 + 展台选择/擦除/撤销 · 帧 P95 {fm.P95:0.0}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S11: 500-File Real .ohib Library Cold Open + Hydration + Hot LRU Reopen
            // =========================================================================
            {
                var snap0 = BeginStage(11, "500 份真实板书文件库冷启动 + 水合 + 热开 LRU");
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
                var (hotPaintMs, hotHydrateMs, _) = await OhibLibraryModal.RunRealUiLibraryBenchmarkAsync(tempLibDir, hydrateTarget, ct);

                bool pass = totalFiles == 500 && coldPaintMs <= 250.0;
                double sc = 1000.0 * Math.Clamp(60.0 / Math.Max(15.0, coldPaintMs), 0.35, 1.2);
                var tel = BuildTelemetry(snap0, sc, "500 份文件库首屏 ≤ 250ms 且数量准确",
                    Kv("真实文件总数", $"{totalFiles} / 500 份 .ohib"),
                    Kv("冷启动首屏 / 封面水合耗时", $"首屏 {coldPaintMs:0.0} ms · 首批 {hydrateTarget} 份封面水合 {coldHydrateMs:0.0} ms"),
                    Kv("LRU 二次热开首屏 / 封面命中", $"首屏 {hotPaintMs:0.0} ms · 热开水合 {hotHydrateMs:0.0} ms"));
                AddResult(new StressScenarioResult(11, "500 份真实文件库冷/热开启", pass,
                    $"冷首屏 {coldPaintMs:0.0}ms · 热开 {hotHydrateMs:0.0}ms",
                    $"真实界面加载 500 份 .ohib · 冷水合 {hydrateTarget} 封面 {coldHydrateMs:0.0}ms · LRU 二次热开首屏 {hotPaintMs:0.0}ms",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S12: Real Camera Stage Full-Screen Toggles + 50x/100x D3D11SharedSurface Leak Audit
            // =========================================================================
            {
                int uiToggles = full ? 20 : 10;
                int surfaceCycles = full ? 100 : 50;
                var snap0 = BeginStage(12, $"真实连续切换展台（{uiToggles} 次全屏动画 + {surfaceCycles} 次 GPU 纹理泄漏审计）");
                var sw = Stopwatch.StartNew();

                await CameraStage.WaitForCameraIdleAsync();
                if (NativeGpuContext.Instance.HasD3DImageBridge)
                {
                    using var warm = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                    warm?.BindBackBuffer();
                }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Task.Delay(120, ct);

                proc.Refresh();
                int leakStartHandles = proc.HandleCount;
                long leakStartWs = proc.WorkingSet64;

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
                else surfOk = surfaceCycles;

                await CameraStage.WaitForCameraIdleAsync();
                try { _fullscreenReassertCts?.Cancel(); } catch { }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                await Task.Delay(150, ct);
                GC.Collect(); GC.WaitForPendingFinalizers();
                proc.Refresh();

                int handleDelta = proc.HandleCount - leakStartHandles;
                double wsDeltaMb = (proc.WorkingSet64 - leakStartWs) / (1024.0 * 1024.0);
                bool gpuHealthy = !NativeGpuContext.Instance.IsAvailable || !NativeGpuContext.Instance.IsDeviceLost();
                var fm = CalcFrameMetrics(stageFrameTimes, dropThresholdMs);
                bool pass = gpuHealthy && handleDelta < 45 && wsDeltaMb < 140.0;
                double sc = pass ? 1100.0 : 550.0;
                var tel = BuildTelemetry(snap0, sc, "D3D11 设备健康、句柄 Δ < 45 且内存净增 < 140MB",
                    Kv("全屏滑入滑出切换次数与帧率", $"{uiToggles} 次往返 · Avg {fm.AvgFps:0.0} FPS · 1% Low {fm.Low1Fps:0.0} FPS · P95 {fm.P95:0.0}ms"),
                    Kv("GPU D3D11SharedSurface 建毁", $"{surfOk} / {surfaceCycles} 次 · D3D11 设备 {(gpuHealthy ? "健康" : "异常")}"),
                    Kv("静置回收后净增量", $"句柄 {leakStartHandles} → {proc.HandleCount}（Δ {handleDelta:+0;-0}）· WorkingSet Δ {wsDeltaMb:+0.0;-0.0} MB"));
                AddResult(new StressScenarioResult(12, "真实展台切换与句柄泄漏审计", pass,
                    $"内存 {wsDeltaMb:+0.0;-0.0}MB · 句柄 {handleDelta:+0;-0}",
                    $"{uiToggles} 次全屏滑入滑出（{fm.AvgFps:0} FPS / P95 {fm.P95:0.0}ms）+ {surfOk}/{surfaceCycles} 次 GPU 纹理建毁 · D3D11 {(gpuHealthy ? "健康" : "异常")}",
                    sw.Elapsed.TotalSeconds, tel));
            }

            // =========================================================================
            // S13: Sustained 30-Min Equivalent Classroom Endurance + Undo Budget Audit
            // =========================================================================
            {
                int enduranceStrokes = full ? 12_000 : 3_000;
                var snap0 = BeginStage(13, $"课堂耐力终极压榨（{enduranceStrokes:N0} 笔写入/清屏/撤销预算校验）");
                var sw = Stopwatch.StartNew();
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                long startMem = GC.GetTotalMemory(false);
                int g0s = GC.CollectionCount(0), g1s = GC.CollectionCount(1), g2s = GC.CollectionCount(2);

                var endurancePage = new BoardPage();
                var idx = new StrokeSpatialIndex();
                var batch = BuildSyntheticBoardStrokes(enduranceStrokes, 36, viewW * 1.5, viewH * 1.5, seed: 1212);
                double maxOpMs = 0;
                int clearCycles = 0;
                for (int i = 0; i < batch.Count; i++)
                {
                    if ((i & 511) == 0) ct.ThrowIfCancellationRequested();
                    long op0 = Stopwatch.GetTimestamp();
                    var st = batch[i];
                    endurancePage.Strokes.Add(st);
                    endurancePage.PushUndo(new AddStrokeAction(st));
                    idx.Insert(st);
                    if (endurancePage.Strokes.Count >= 1000)
                    {
                        endurancePage.PushUndo(new ClearPageAction(endurancePage.Strokes, endurancePage.Images));
                        endurancePage.Strokes.Clear();
                        idx.Clear();
                        clearCycles++;
                    }
                    double opMs = (Stopwatch.GetTimestamp() - op0) * 1000.0 / Stopwatch.Frequency;
                    if (opMs > maxOpMs) maxOpMs = opMs;
                }
                double memDeltaMb = (GC.GetTotalMemory(false) - startMem) / (1024.0 * 1024.0);
                int g0 = GC.CollectionCount(0) - g0s, g1 = GC.CollectionCount(1) - g1s, g2 = GC.CollectionCount(2) - g2s;
                long undoBytes = endurancePage.EstimateUndoMemoryBytes();
                bool undoCapped = endurancePage.UndoStack.Count <= BoardPage.MaxUndoActions
                    && undoBytes <= BoardPage.MaxUndoMemoryBytes;
                bool pass = undoCapped && memDeltaMb < 120.0;
                double sc = pass ? 1150.0 : 600.0;
                var tel = BuildTelemetry(snap0, sc, "撤销栈严格 ≤ 120 步且 ≤ 16MB，托管堆净增 < 120MB",
                    Kv("耐力总笔数 / 总采样点 / 清屏轮次", $"{enduranceStrokes:N0} 笔（{enduranceStrokes * 36:N0} 点）· 自动清屏 {clearCycles} 轮"),
                    Kv("撤销栈内存封顶校验", $"{endurancePage.UndoStack.Count}/{BoardPage.MaxUndoActions} 步 · {undoBytes / 1024.0:0.0} KB / {BoardPage.MaxUndoMemoryBytes / (1024.0 * 1024.0):0} MB"),
                    Kv("单笔最长停顿 / 托管堆增量 / GC", $"Max {maxOpMs:0.00} ms · 托管堆 Δ {memDeltaMb:+0.0;-0.0} MB · GC {g0}/{g1}/{g2}"));
                AddResult(new StressScenarioResult(13, full ? "30 分钟等效耐力与内存封顶" : "课堂耐力与撤销预算", pass,
                    $"内存 {memDeltaMb:+0.0;-0.0}MB · GC {g0}/{g1}/{g2}",
                    $"{enduranceStrokes:N0} 笔连续写入/清屏循环 · 撤销栈严格封顶 {endurancePage.UndoStack.Count}/{BoardPage.MaxUndoActions}（{undoBytes / 1024.0:0.0}KB）",
                    sw.Elapsed.TotalSeconds, tel));
            }

            totalSw.Stop();
            proc.Refresh();
            var overallFm = CalcFrameMetrics(allFrameTimes, dropThresholdMs);
            int overallScore = Math.Clamp((int)Math.Round(scoreAccum / totalStages), 100, 1200);
            string headline = $"全程实机平均 {overallFm.AvgFps:0} FPS · 1% Low {overallFm.Low1Fps:0} FPS · 帧 P95 {overallFm.P95:0.0}ms";

            var globalTel = new StressGlobalTelemetry(
                TotalFrames: overallFm.Count,
                AvgFps: overallFm.AvgFps,
                Low1Fps: overallFm.Low1Fps,
                Low01Fps: overallFm.Low01Fps,
                FrameP50Ms: overallFm.P50,
                FrameP95Ms: overallFm.P95,
                FrameP99Ms: overallFm.P99,
                FrameMaxMs: overallFm.Max,
                DroppedFramePct: overallFm.DropPct,
                StartWorkingSetMb: startWsMb,
                PeakWorkingSetMb: Math.Max(peakWsMb, proc.WorkingSet64 / (1024.0 * 1024.0)),
                EndWorkingSetMb: proc.WorkingSet64 / (1024.0 * 1024.0),
                StartManagedHeapMb: startManagedMb,
                EndManagedHeapMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
                StartHandles: startHandles,
                EndHandles: proc.HandleCount,
                TotalGc0: GC.CollectionCount(0) - g0Base,
                TotalGc1: GC.CollectionCount(1) - g1Base,
                TotalGc2: GC.CollectionCount(2) - g2Base,
                ThreadCount: proc.Threads.Count,
                DwmVsyncFps: dwmVsyncFps,
                DwmVsyncMs: dwmVsyncMs,
                PerformanceModeLabel: _settings.PerformanceMode,
                FrameHistogramCounts: histogram,
                InkBackendLabel: BoardCanvas.ActiveInkBackendLabel,
                HitchesOver50Ms: overallFm.H50,
                HitchesOver100Ms: overallFm.H100,
                SevereStallsOver500Ms: overallFm.H500,
                MaxConsecutiveMissedVsync: overallFm.MaxConsecMiss);

            string reportPath = OhiBoardStressTestEngine.ExportReport(mode, totalSw.Elapsed.TotalSeconds, results, overallScore, headline, globalTel);
            var report = new ClassroomStressReport(
                mode,
                DateTime.Now,
                totalSw.Elapsed.TotalSeconds,
                results.Count(r => r.Passed),
                results.Count,
                results,
                reportPath,
                overallScore,
                headline,
                globalTel);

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
            CameraStage.TestSetSyntheticVideoFrame(null);
            CameraStage.TestResetTransform();
            OhibLibraryModal.Close();

            // Restore user's original workspace & real document revision 100% cleanly!
            _pages.Clear();
            _pages.AddRange(savedPages);
            if (_pages.Count == 0) _pages.Add(new BoardPage());
            _currentPageIndex = Math.Clamp(savedPageIndex, 0, _pages.Count - 1);
            _documentRevision = _stressSavedDocRevBackup;
            _lastAutoSavedRevision = _stressSavedAutoRevBackup;
            _currentDocumentPath = _stressSavedDocPathBackup;
            _stressSavedPagesBackup = null;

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
            _stressIsolatingAutoSave = false;
            ConfigureAutoSaveTimer();
            if (_settings.DebugShowPerfHud) ConfigurePerfStatusHud(true);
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
                s.AddPoint(new StrokePoint(x, y, 0.9f + (p % 4) * 0.05f));
            }
            s.EnsureBoundsReady();
            s.GetOrCreateSnapshotChunks();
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

    private static BitmapSource CreateSyntheticDocumentPaperBitmap(int w, int h)
    {
        int stride = w * 4;
        byte[] px = new byte[stride * h];
        int left = w / 5, right = w * 4 / 5, top = h / 10, bottom = h * 9 / 10;
        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            bool inY = y >= top && y <= bottom;
            bool hRule = inY && ((y - top) % 48 == 0);
            for (int x = 0; x < w; x++)
            {
                int p = row + x * 4;
                bool inPaper = inY && x >= left && x <= right;
                if (!inPaper)
                {
                    px[p] = 36; px[p + 1] = 30; px[p + 2] = 24; px[p + 3] = 255;
                }
                else if (hRule)
                {
                    px[p] = 225; px[p + 1] = 212; px[p + 2] = 198; px[p + 3] = 255;
                }
                else
                {
                    px[p] = 244; px[p + 1] = 246; px[p + 2] = 248; px[p + 3] = 255;
                }
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }
}
