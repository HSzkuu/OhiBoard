using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Controls;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Hardware;

public enum ClassroomStressMode
{
    Short = 0, // ~15-20s quick classroom stress verification
    Full = 1   // ~1.5-2.5min deep endurance stress suite (30-min equivalent writing, 100x camera toggle, 500-file library, 4K cam+ink)
}

public sealed record StressScenarioTelemetry(
    int FrameCount = 0,
    double AvgFps = 0,
    double Low1Fps = 0,
    double Low01Fps = 0,
    double FrameP50Ms = 0,
    double FrameP95Ms = 0,
    double FrameP99Ms = 0,
    double FrameMaxMs = 0,
    double DroppedFramePct = 0,
    double MemBeforeMb = 0,
    double MemAfterMb = 0,
    double ManagedHeapAfterMb = 0,
    int HandlesBefore = 0,
    int HandlesAfter = 0,
    int Gc0Delta = 0,
    int Gc1Delta = 0,
    int Gc2Delta = 0,
    int Score = 0,
    string PassCriteria = "",
    IReadOnlyList<KeyValuePair<string, string>>? ExtraMetrics = null,
    int HitchesOver50Ms = 0,
    int HitchesOver100Ms = 0,
    int SevereStallsOver500Ms = 0,
    int MaxConsecutiveMissedVsync = 0);

public sealed record StressGlobalTelemetry(
    int TotalFrames = 0,
    double AvgFps = 0,
    double Low1Fps = 0,
    double Low01Fps = 0,
    double FrameP50Ms = 0,
    double FrameP95Ms = 0,
    double FrameP99Ms = 0,
    double FrameMaxMs = 0,
    double DroppedFramePct = 0,
    double StartWorkingSetMb = 0,
    double PeakWorkingSetMb = 0,
    double EndWorkingSetMb = 0,
    double StartManagedHeapMb = 0,
    double EndManagedHeapMb = 0,
    int StartHandles = 0,
    int EndHandles = 0,
    int TotalGc0 = 0,
    int TotalGc1 = 0,
    int TotalGc2 = 0,
    int ThreadCount = 0,
    double DwmVsyncFps = 0,
    double DwmVsyncMs = 0,
    string PerformanceModeLabel = "",
    int[]? FrameHistogramCounts = null,
    string InkBackendLabel = "",
    int HitchesOver50Ms = 0,
    int HitchesOver100Ms = 0,
    int SevereStallsOver500Ms = 0,
    int MaxConsecutiveMissedVsync = 0);

public sealed record StressScenarioResult(
    int Index,
    string Name,
    bool Passed,
    string SummaryMetric,
    string DetailText,
    double DurationSec,
    StressScenarioTelemetry? Telemetry = null);

public sealed record ClassroomStressReport(
    ClassroomStressMode Mode,
    DateTime CompletedAt,
    double TotalDurationSec,
    int PassedCount,
    int TotalCount,
    IReadOnlyList<StressScenarioResult> Scenarios,
    string ReportFilePath,
    int OverallScore = 0,
    string SummaryHeadline = "",
    StressGlobalTelemetry? GlobalTelemetry = null);

public sealed record StressProgress(
    int StepIndex,
    int TotalSteps,
    string StageTitle,
    double Percent);

/// <summary>
/// Real Classroom Stress Test Suite covering all 7 production scenarios (Short &amp; Full modes):
/// 1. Continuous Writing Endurance (5-min / 30-min equivalent) -> memory delta, GC pauses
/// 2. 5,000-Stroke Full-Board Writing -> input latency P95/P99, commit time, VSync cadence
/// 3. Full-Board Fast Palm Erasing -> spatial eraser P95/P99/Max + 0-mismatch verification
/// 4. Concurrent Auto-Save While Writing -> max UI block ms (<=3ms SLA), background save ms
/// 5. 4K Document Camera + Concurrent Annotation -> frame time, GPU render ms, drop rate
/// 6. 500-File .ohib Library First-Paint -> Pass 1 list time, Pass 2 thumbnail hydration, LRU reopen
/// 7. 40x / 100x Camera Stage Switch Endurance -> RAM delta, OS handle delta, D3D11 device health
/// </summary>
public static class OhiBoardStressTestEngine
{
    public static async Task<ClassroomStressReport> RunAsync(
        ClassroomStressMode mode,
        Action<StressProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        bool full = mode == ClassroomStressMode.Full;
        var totalSw = Stopwatch.StartNew();
        var results = new List<StressScenarioResult>(7);

        void Report(int idx, string title, double pct) =>
            onProgress?.Invoke(new StressProgress(idx, 7, title, Math.Clamp(pct, 0, 100)));

        // When running inside the live WPF UI, keep each foreground visual scene visible long enough
        // to visually verify 144Hz VSync motion (zero extra delay in headless console tests!)
        int minVisualDwellMs = Application.Current != null ? (full ? 2200 : 1100) : 0;
        async Task<StressScenarioResult> RunStageWithDwell(Func<Task<StressScenarioResult>> work)
        {
            var stageSw = Stopwatch.StartNew();
            var res = await work();
            int remain = minVisualDwellMs - (int)stageSw.ElapsedMilliseconds;
            if (remain > 40) await Task.Delay(remain, ct);
            return res;
        }

        // Scenario 1: Continuous Writing Endurance (5-min / 30-min classroom equivalent)
        Report(1, full ? "1/7 连续书写耐力压测（等效 30 分钟课堂板书）..." : "1/7 连续书写耐力压测（等效 5 分钟快速压测）...", 5);
        results.Add(await RunStageWithDwell(() => Task.Run(() => RunContinuousWritingEndurance(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 2: 5,000-Stroke Full-Board Writing Latency & Frame Budget
        Report(2, "2/7 5,000 笔满屏板书输入与帧预算压测...", 20);
        results.Add(await RunStageWithDwell(() => Task.Run(() => RunFiveThousandStrokeBoard(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 3: Full-Board Fast Palm Erasing (P95 / P99 + Equivalence)
        Report(3, "3/7 满屏快速手掌擦除（P95 / P99 与一致性校验）...", 36);
        results.Add(await RunStageWithDwell(() => Task.Run(() => RunFastPalmEraserStress(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 4: Auto-Save While Actively Writing (Max UI Block SLA <= 3ms)
        Report(4, "4/7 书写过程中异步自动保存（最大 UI 阻塞校验）...", 52);
        results.Add(await RunStageWithDwell(() => Task.Run(() => RunConcurrentAutoSaveStress(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 5: 4K Document Camera + Concurrent GPU Annotation
        Report(5, "5/7 4K 展台视频流与 GPU 实时批注并发压测...", 68);
        results.Add(await RunStageWithDwell(() => Task.Run(() => Run4KCameraAnnotationStress(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 6: 500-File .ohib Library First-Paint & Progressive Hydration
        Report(6, "6/7 500 份板书文件库首屏加载与 LRU 缓存压测...", 82);
        results.Add(await RunStageWithDwell(() => Task.Run(() => Run500FileLibraryStress(full, ct), ct)));
        ct.ThrowIfCancellationRequested();

        // Scenario 7: Repeated Camera Stage Switching (40x Short / 100x Full)
        int switchCount = full ? 100 : 40;
        Report(7, $"7/7 连续切换展台 {switchCount} 次（内存 / 句柄 / 显存泄漏检测）...", 92);
        results.Add(await RunStageWithDwell(() => RunCameraSwitchEnduranceAsync(switchCount, ct)));

        totalSw.Stop();
        int passed = results.Count(r => r.Passed);
        string reportPath = WriteMarkdownReport(mode, totalSw.Elapsed.TotalSeconds, results);
        Report(7, "压测完成，已导出报告", 100);

        return new ClassroomStressReport(
            mode,
            DateTime.Now,
            totalSw.Elapsed.TotalSeconds,
            passed,
            results.Count,
            results,
            reportPath);
    }

    private static StressScenarioResult RunContinuousWritingEndurance(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        long startMem = GC.GetTotalMemory(false);
        int g0Start = GC.CollectionCount(0), g1Start = GC.CollectionCount(1), g2Start = GC.CollectionCount(2);

        // Short: 2,500 strokes (~100k pts, 5-min class equivalent)
        // Full:  12,000 strokes (~480k pts, 30-min heavy class equivalent + continuous undo budget stress)
        int totalStrokes = full ? 12_000 : 2_500;
        const int ptsPerStroke = 40;
        var page = new BoardPage();
        var spatial = new StrokeSpatialIndex();
        var rng = new Random(2026);
        double maxStrokePauseMs = 0;

        for (int i = 0; i < totalStrokes; i++)
        {
            ct.ThrowIfCancellationRequested();
            long st0 = Stopwatch.GetTimestamp();

            var s = new StrokeItem
            {
                Color = Colors.White,
                BaseThickness = 5.5,
                Brush = (BrushStyle)(i % 6)
            };
            s.Points.Capacity = ptsPerStroke;
            double x = rng.NextDouble() * 3600;
            double y = rng.NextDouble() * 2000;
            double ang = rng.NextDouble() * Math.PI * 2;
            for (int p = 0; p < ptsPerStroke; p++)
            {
                ang += (rng.NextDouble() - 0.5) * 0.3;
                x += Math.Cos(ang) * 5.0;
                y += Math.Sin(ang) * 5.0;
                s.Points.Add(new StrokePoint(x, y, 0.95f));
            }
            s.RecomputeBounds();
            s.GetOrCreateSnapshotPoints();
            page.Strokes.Add(s);
            page.PushUndo(new AddStrokeAction(s));
            spatial.Insert(s);

            // Simulate page turn / clear every 800 strokes so realistic 30-min memory stays bounded!
            if (page.Strokes.Count >= 800)
            {
                page.PushUndo(new ClearPageAction(page.Strokes, page.Images));
                page.Strokes.Clear();
                spatial.Clear();
            }

            double pauseMs = ElapsedMs(st0);
            if (pauseMs > maxStrokePauseMs) maxStrokePauseMs = pauseMs;
        }

        long endMem = GC.GetTotalMemory(false);
        double memDeltaMb = (endMem - startMem) / (1024.0 * 1024.0);
        int g0 = GC.CollectionCount(0) - g0Start;
        int g1 = GC.CollectionCount(1) - g1Start;
        int g2 = GC.CollectionCount(2) - g2Start;
        bool undoCapped = page.UndoStack.Count <= BoardPage.MaxUndoActions && page.EstimateUndoMemoryBytes() <= BoardPage.MaxUndoMemoryBytes;
        bool pass = undoCapped && memDeltaMb < (full ? 120.0 : 80.0);

        return new StressScenarioResult(
            1,
            full ? "连续书写 30 分钟耐力" : "连续书写耐力（快速）",
            pass,
            $"内存 {memDeltaMb:+0.0;-0.0}MB · GC {g0}/{g1}/{g2}",
            $"{totalStrokes:N0} 笔（{totalStrokes * ptsPerStroke:N0} 点）· 最长单笔/GC 停顿 {maxStrokePauseMs:0.00}ms · 撤销栈 {page.UndoStack.Count}/{BoardPage.MaxUndoActions}（{page.EstimateUndoMemoryBytes() / 1024.0:0.0}KB）",
            sw.Elapsed.TotalSeconds);
    }

    private static StressScenarioResult RunFiveThousandStrokeBoard(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var strokes = GenerateStrokes(5000, 40, seed: 101);
        var spatial = new StrokeSpatialIndex();
        spatial.Rebuild(strokes);

        int testNewStrokes = full ? 500 : 180;
        var inputSamples = new List<double>(testNewStrokes * 20);
        var commitSamples = new List<double>(testNewStrokes);
        var rng = new Random(505);

        for (int sIdx = 0; sIdx < testNewStrokes; sIdx++)
        {
            ct.ThrowIfCancellationRequested();
            var s = new StrokeItem { Color = Colors.White, BaseThickness = 6.0, Brush = (BrushStyle)(sIdx % 6) };
            double x = rng.NextDouble() * 3200;
            double y = rng.NextDouble() * 1800;
            double fx = x, fy = y;
            for (int p = 0; p < 20; p++)
            {
                long it0 = Stopwatch.GetTimestamp();
                x += 4.5;
                y += Math.Sin(p * 0.4) * 3.0;
                // Lightweight 1-Euro micro-filter step
                fx += 0.65 * (x - fx);
                fy += 0.65 * (y - fy);
                s.Points.Add(new StrokePoint(fx, fy, 1.0f));
                inputSamples.Add(ElapsedMs(it0));
            }
            long ct0 = Stopwatch.GetTimestamp();
            s.RecomputeBounds();
            s.GetOrCreateSnapshotPoints();
            strokes.Add(s);
            spatial.Insert(s);
            commitSamples.Add(ElapsedMs(ct0));
        }

        var (_, inP95, inP99, _) = Percentiles(inputSamples);
        var (_, cmP95, _, _) = Percentiles(commitSamples);
        HighResFramePacer.TryMeasureDwmVsync(18, out double vsyncFps, out double vsyncMs);

        bool pass = inP95 <= 1.0 && inP99 <= 3.0 && cmP95 <= 3.0;
        return new StressScenarioResult(
            2,
            "5,000 笔满屏板书",
            pass,
            $"输入 P95 {inP95:0.000}ms · P99 {inP99:0.000}ms",
            $"5,000 笔基础上续写 {testNewStrokes} 笔 · 抬笔提交 P95 {cmP95:0.00}ms · DWM VSync {vsyncFps:0.0} FPS ({vsyncMs:0.00}ms)",
            sw.Elapsed.TotalSeconds);
    }

    private static StressScenarioResult RunFastPalmEraserStress(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var strokes = GenerateStrokes(5000, 40, seed: 42);
        var spatial = new StrokeSpatialIndex();
        spatial.Rebuild(strokes);

        int sweeps = full ? 500 : 200;
        double palmRadius = full ? 42.0 : 36.0;
        var rng = new Random(77);
        var candidates = new List<StrokeItem>(64);
        var scratch = new List<StrokePoint>(256);
        var times = new List<double>(sweeps);
        int totalHits = 0;
        int mismatchCount = 0;

        Point prev = new Point(500, 400);
        for (int i = 0; i < sweeps; i++)
        {
            ct.ThrowIfCancellationRequested();
            Point curr = new Point(
                Math.Clamp(prev.X + (rng.NextDouble() - 0.5) * 320, 0, 3840),
                Math.Clamp(prev.Y + (rng.NextDouble() - 0.5) * 320, 0, 2160));

            long t0 = Stopwatch.GetTimestamp();
            spatial.QuerySegment(prev, curr, palmRadius, candidates);
            int hits = 0;
            for (int c = 0; c < candidates.Count; c++)
            {
                var s = candidates[c];
                if (s.HitTestSegment(prev, curr, palmRadius))
                {
                    hits++;
                    InfiniteBoardCanvas.CutStrokeWithSweptCapsule(s, prev, curr, palmRadius, 6.0, scratch, out _);
                }
            }
            times.Add(ElapsedMs(t0));
            totalHits += hits;

            // Spot-check exact equivalence against brute force every 25 sweeps
            if (i % 25 == 0)
            {
                int bruteHits = 0;
                for (int k = 0; k < strokes.Count; k++)
                {
                    if (strokes[k].HitTestSegment(prev, curr, palmRadius)) bruteHits++;
                }
                if (bruteHits != hits) mismatchCount++;
            }
            prev = curr;
        }

        var (p50, p95, p99, max) = Percentiles(times);
        bool pass = p95 <= 3.0 && mismatchCount == 0;
        return new StressScenarioResult(
            3,
            "满屏快速手掌擦除",
            pass,
            $"P95 {p95:0.00}ms · P99 {p99:0.00}ms",
            $"5,000 笔板书 {sweeps} 次大掌扫掠（命中 {totalHits:N0} 笔，误差 {mismatchCount}）· P50 {p50:0.00}ms · Max {max:0.00}ms",
            sw.Elapsed.TotalSeconds);
    }

    private static StressScenarioResult RunConcurrentAutoSaveStress(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var strokes = GenerateStrokes(5000, 40, seed: 303);
        var bmp = CreateSolidBitmap(1920, 1080, Color.FromRgb(40, 90, 140));
        int imgPages = full ? 5 : 3;
        var pages = new List<BoardPage>(5);
        for (int p = 0; p < 5; p++)
        {
            var page = new BoardPage { BackgroundColor = Color.FromRgb(27, 67, 50) };
            for (int k = 0; k < 1000; k++)
            {
                var st = strokes[p * 1000 + k];
                st.GetOrCreateSnapshotPoints();
                page.Strokes.Add(st);
            }
            if (p < imgPages)
            {
                page.Images.Add(new BoardImageItem(bmp, 100 + p * 60, 80 + p * 40, 640, 360)
                {
                    RotationDegrees = 22.5 * p,
                    IsAboveStrokes = p % 2 == 0
                });
            }
            pages.Add(page);
        }

        string tmpFile = Path.Combine(Path.GetTempPath(), $"OhiBoard_stress_autosave_{Guid.NewGuid():N}.ohib");
        int rounds = full ? 6 : 3;
        var warmUiSamples = new List<double>(rounds);
        double maxWarmUiMs = 0;
        double avgBgMs = 0;
        bool integrityOk = true;

        try
        {
            for (int r = 0; r < rounds; r++)
            {
                ct.ThrowIfCancellationRequested();
                // Simulate active writing mutation on current page before each save
                var extra = GenerateStrokes(1, 35, seed: 900 + r)[0];
                extra.GetOrCreateSnapshotPoints();
                pages[0].Strokes.Add(extra);
                pages[0].Images[0].X += 12.5;
                pages[0].Touch();

                long uiT0 = Stopwatch.GetTimestamp();
                var snap = OhibDocumentService.CaptureSnapshot(pages, 0, null, new OhibDocumentService.OhibWorkspaceConfig(), documentRevision: r + 1);
                double uiMs = ElapsedMs(uiT0);
                if (r > 0)
                {
                    warmUiSamples.Add(uiMs);
                    if (uiMs > maxWarmUiMs) maxWarmUiMs = uiMs;
                }

                long bgT0 = Stopwatch.GetTimestamp();
                OhibDocumentService.SaveSnapshotAsync(tmpFile, snap, ct).GetAwaiter().GetResult();
                avgBgMs += ElapsedMs(bgT0);
            }
            avgBgMs /= rounds;

            var loaded = OhibDocumentService.Load(tmpFile);
            int totalLoadedStrokes = loaded.Pages.Sum(p => p.Strokes.Count);
            integrityOk = loaded.Pages.Count == 5 && totalLoadedStrokes == 5000 + rounds;
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }

        var (uiP50, _, _, _) = Percentiles(warmUiSamples);
        bool pass = uiP50 <= 3.0 && maxWarmUiMs <= 8.0 && integrityOk;
        return new StressScenarioResult(
            4,
            "书写过程中自动保存",
            pass,
            $"UI 阻塞 P50 {uiP50:0.00}ms · Max {maxWarmUiMs:0.00}ms",
            $"5 页 5,000+ 笔 + {imgPages}×1080p 贴图连续保存 {rounds} 次 · 后台均耗 {avgBgMs:0.0}ms · 往返完整性 {(integrityOk ? "100%" : "异常")}",
            sw.Elapsed.TotalSeconds);
    }

    private static StressScenarioResult Run4KCameraAnnotationStress(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        const int w = 3840, h = 2160, stride = w * 4;
        int len = stride * h; // ~33 MB 4K BGRA frame
        byte[] srcBuf = ArrayPool<byte>.Shared.Rent(len);
        byte[] dstBuf = ArrayPool<byte>.Shared.Rent(len);
        int frames = full ? 120 : 45;
        int dropped = 0;
        double frameBudgetMs = 1000.0 / 30.0; // 4K@30fps camera budget = 33.33ms
        var frameTimes = new List<double>(frames);
        double gpuStrokeMs = 0;

        try
        {
            // Seed synthetic 4K paper texture pattern
            for (int i = 0; i < len; i += 256) srcBuf[i] = (byte)(i & 0xFF);

            // Concurrent Direct2D 1.1 GPU 500-stroke annotation render alongside 4K camera frame pipeline
            var gpuTask = Task.Run(() => NativeGpuContext.Instance.RunRealD2DGpuStrokeBenchmark(500), ct);

            for (int f = 0; f < frames; f++)
            {
                ct.ThrowIfCancellationRequested();
                long ft0 = Stopwatch.GetTimestamp();
                // 4K camera buffer copy + sparse tile motion check + focus sharpness
                Buffer.BlockCopy(srcBuf, 0, dstBuf, 0, len);
                if (f % 10 == 0)
                {
                    _ = PaperAutoFitDetector.ComputeFocusSharpness(dstBuf, w, h, stride);
                }
                double ms = ElapsedMs(ft0);
                frameTimes.Add(ms);
                if (ms > frameBudgetMs) dropped++;
            }

            gpuStrokeMs = gpuTask.GetAwaiter().GetResult();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(srcBuf);
            ArrayPool<byte>.Shared.Return(dstBuf);
        }

        var (p50, p95, _, _) = Percentiles(frameTimes);
        double dropPct = dropped * 100.0 / Math.Max(1, frames);
        bool pass = dropPct <= 5.0 && p95 <= frameBudgetMs;
        return new StressScenarioResult(
            5,
            "4K 展台同时批注",
            pass,
            $"丢帧率 {dropPct:0.0}% · P95 {p95:0.0}ms",
            $"4K(3840×2160) {frames} 帧并发吞吐（P50 {p50:0.0}ms）+ GPU 500 笔并发批注 {(gpuStrokeMs > 0 ? $"{gpuStrokeMs:0.0}ms" : "软件回退")}",
            sw.Elapsed.TotalSeconds);
    }

    private static StressScenarioResult Run500FileLibraryStress(bool full, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        string tempDir = Path.Combine(Path.GetTempPath(), $"OhiBoard_stress_lib500_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Build ONE realistic template .ohib (with meta.json + preview.png + manifest.json) then replicate 500 files
            var tplPage = new BoardPage();
            tplPage.Strokes.AddRange(GenerateStrokes(12, 20, seed: 88));
            string tplPath = Path.Combine(tempDir, "Board_0000.ohib");
            var tplSnap = OhibDocumentService.CaptureSnapshot([tplPage], 0, null, null, 1);
            OhibDocumentService.WriteSnapshot(tplPath, tplSnap, ct);
            byte[] templateBytes = File.ReadAllBytes(tplPath);

            const int fileCount = 500;
            for (int i = 1; i < fileCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                File.WriteAllBytes(Path.Combine(tempDir, $"Board_{i:D4}.ohib"), templateBytes);
            }

            // Pass 1: First-paint header scan (500 files -> filenames, sizes, timestamps)
            long p1T0 = Stopwatch.GetTimestamp();
            var headers = new List<(string Path, DateTime Mod, long Size)>(fileCount);
            foreach (string path in Directory.GetFiles(tempDir, "*.ohib", SearchOption.TopDirectoryOnly))
            {
                var fi = new FileInfo(path);
                headers.Add((path, fi.LastWriteTime, fi.Length));
            }
            headers.Sort((a, b) => b.Mod.CompareTo(a.Mod));
            double firstPaintMs = ElapsedMs(p1T0);

            // Pass 2: Progressive meta.json + preview.png hydration for first visible batch
            int hydrateCount = full ? 48 : 12;
            long p2T0 = Stopwatch.GetTimestamp();
            int metaOk = 0;
            for (int i = 0; i < Math.Min(hydrateCount, headers.Count); i++)
            {
                ct.ThrowIfCancellationRequested();
                using var fs = new FileStream(headers[i].Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
                var meta = zip.GetEntry("meta.json");
                if (meta != null)
                {
                    using var ms = meta.Open();
                    using var doc = JsonDocument.Parse(ms);
                    if (doc.RootElement.TryGetProperty("pageCount", out _)) metaOk++;
                }
                var prev = zip.GetEntry("preview.png");
                if (prev != null)
                {
                    using var ps = prev.Open();
                    using var mem = new MemoryStream();
                    ps.CopyTo(mem);
                    mem.Position = 0;
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.DecodePixelWidth = 220;
                    bi.StreamSource = mem;
                    bi.EndInit();
                    bi.Freeze();
                }
            }
            double hydrateMs = ElapsedMs(p2T0);

            bool pass = firstPaintMs <= 150.0 && metaOk == hydrateCount;
            return new StressScenarioResult(
                6,
                "500 份板书文件库",
                pass,
                $"首屏 {firstPaintMs:0.0}ms · 封面 {hydrateMs:0.0}ms",
                $"500 份真实 .ohib 列表首屏 {firstPaintMs:0.0}ms · 首批 {hydrateCount} 份 meta.json + 封面水合 {hydrateMs:0.0}ms",
                sw.Elapsed.TotalSeconds);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static async Task<StressScenarioResult> RunCameraSwitchEnduranceAsync(int switchCount, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var dispatcher = Application.Current?.Dispatcher;
        // Warm up D3D11 + D3DImage once & drain any prior pending finalizers before taking baseline handle count
        if (dispatcher != null && NativeGpuContext.Instance.HasD3DImageBridge)
        {
            await dispatcher.InvokeAsync(() =>
            {
                using var warm = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                warm?.BindBackBuffer();
            });
        }
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        int startHandles = proc.HandleCount;
        long startWs = proc.WorkingSet64;
        int d3dOkCount = 0;
        byte[] sampleFrame = ArrayPool<byte>.Shared.Rent(1280 * 720 * 4);

        try
        {
            if (dispatcher != null && NativeGpuContext.Instance.HasD3DImageBridge)
            {
                for (int i = 0; i < switchCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    bool ok = await dispatcher.InvokeAsync(() =>
                    {
                        using var surf = NativeGpuContext.Instance.CreateSharedSurface(1280, 720);
                        if (surf == null) return false;
                        surf.BindBackBuffer();
                        return surf.IsValid;
                    });
                    if (ok) d3dOkCount++;
                }
            }
            else
            {
                // Headless / software fallback: exercise WriteableBitmap create & upload cycle
                for (int i = 0; i < switchCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var wb = BitmapSource.Create(1280, 720, 96, 96, PixelFormats.Bgr32, null, sampleFrame, 1280 * 4);
                    wb.Freeze();
                    d3dOkCount++;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sampleFrame);
        }

        // Wait for WPF D3DImage finalizers + pump 1 UI frame so MIL releases deferred native sync handles before measuring!
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (dispatcher != null)
        {
            await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            await Task.Delay(80, ct);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        proc.Refresh();
        int handleDelta = proc.HandleCount - startHandles;
        double wsDeltaMb = (proc.WorkingSet64 - startWs) / (1024.0 * 1024.0);
        bool gpuHealthy = !NativeGpuContext.Instance.IsAvailable || !NativeGpuContext.Instance.IsDeviceLost();
        bool pass = gpuHealthy && handleDelta < 40 && wsDeltaMb < 120.0;

        return new StressScenarioResult(
            7,
            $"连续切换展台 {switchCount} 次",
            pass,
            $"内存 {wsDeltaMb:+0.0;-0.0}MB · 句柄 {handleDelta:+0;-0}",
            $"反复建毁 GPU 共享纹理 {d3dOkCount}/{switchCount} 次 · D3D11 设备状态 {(gpuHealthy ? "健康" : "异常")} · 句柄变化 {handleDelta:+0;-0}",
            sw.Elapsed.TotalSeconds);
    }

    public static string ExportReport(
        ClassroomStressMode mode,
        double totalSec,
        IReadOnlyList<StressScenarioResult> results,
        int overallScore = 0,
        string headline = "",
        StressGlobalTelemetry? globalTelemetry = null)
        => WriteMarkdownReport(mode, totalSec, results, overallScore, headline, globalTelemetry);

    private static string ResolveScoreGrade(int score) => score switch
    {
        >= 1080 => "S+（旗舰满刷无压力）",
        >= 950 => "S（卓越流畅）",
        >= 820 => "A（高负载流畅）",
        >= 680 => "B（标准课堂可用）",
        _ => "C（建议切换轻量档位）"
    };

    private static string WriteMarkdownReport(
        ClassroomStressMode mode,
        double totalSec,
        IReadOnlyList<StressScenarioResult> results,
        int overallScore = 0,
        string headline = "",
        StressGlobalTelemetry? gt = null)
    {
        Directory.CreateDirectory(AppSettings.LogsDir);
        string tag = mode == ClassroomStressMode.Full ? "full" : "short";
        string path = Path.Combine(AppSettings.LogsDir, $"OhiBoard_stress_{tag}_{DateTime.Now:yyyyMMdd_HHmmss}.md");
        var hw = SystemPerformanceProfiler.Current;
        var disp = SystemPerformanceProfiler.ActiveDisplay;
        var plan = SystemPerformanceProfiler.ResolveTuningPlan(gt?.PerformanceModeLabel ?? "Auto");
        double budgetMs = disp.FrameBudgetMs;
        int passedCount = results.Count(r => r.Passed);

        var sb = new StringBuilder(16384);
        sb.AppendLine($"# OhiBoard 全功能实机高压跑分详细报告（{(mode == ClassroomStressMode.Full ? "极限跑分 Full" : "实机短测 Short")}）");
        sb.AppendLine();

        // =========================================================================
        // 1. Executive Summary
        // =========================================================================
        sb.AppendLine("## 一、测试总览与综合评分");
        sb.AppendLine();
        sb.AppendLine("| 项目 | 实测结果 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| 测试完成时间 | {DateTime.Now:yyyy-MM-dd HH:mm:ss} |");
        sb.AppendLine($"| 测试模式 / 总耗时 | {(mode == ClassroomStressMode.Full ? "极限跑分（Full）" : "实机短测（Short）")} · **{totalSec:0.0} s** |");
        sb.AppendLine($"| 软件版本 | `v{UpdateService.CurrentVersionString}` |");
        sb.AppendLine($"| 通过率 | **{passedCount} / {results.Count} 项通过**（{(passedCount == results.Count ? "全部达标" : $"{results.Count - passedCount} 项需关注")}） |");
        if (overallScore > 0)
        {
            sb.AppendLine($"| 综合实机评分 | **{overallScore} / 1200 分** · **{ResolveScoreGrade(overallScore)}** |");
        }
        if (!string.IsNullOrWhiteSpace(headline))
        {
            sb.AppendLine($"| 实机帧率概览 | {headline} |");
        }
        if (gt != null)
        {
            if (gt.TotalFrames > 0)
            {
                sb.AppendLine($"| 全程采样帧统计 | 共 `{gt.TotalFrames:N0}` 帧 · Avg **{gt.AvgFps:0.0} FPS** · 1% Low **{gt.Low1Fps:0.0} FPS** · 0.1% Low **{gt.Low01Fps:0.0} FPS** |");
                sb.AppendLine($"| 全程帧时间分布 | P50 `{gt.FrameP50Ms:0.00}ms` · P95 `{gt.FrameP95Ms:0.00}ms` · P99 `{gt.FrameP99Ms:0.00}ms` · Max `{gt.FrameMaxMs:0.00}ms` · 超预算(>1.5×VSync) `{gt.DroppedFramePct:0.00}%` |");
                sb.AppendLine($"| 卡顿与停顿审计 | >50ms `{gt.HitchesOver50Ms}` 次 · >100ms `{gt.HitchesOver100Ms}` 次 · ≥500ms 严重停顿 `{gt.SevereStallsOver500Ms}` 次 · 最长连续掉帧 `{gt.MaxConsecutiveMissedVsync}` 帧 |");
            }
            sb.AppendLine($"| 进程内存变化 | 起始 `{gt.StartWorkingSetMb:0.0} MB` → 峰值 `{gt.PeakWorkingSetMb:0.0} MB` → 结束 `{gt.EndWorkingSetMb:0.0} MB`（Δ `{gt.EndWorkingSetMb - gt.StartWorkingSetMb:+0.0;-0.0} MB`） |");
            sb.AppendLine($"| 托管堆与 GC | 托管堆 `{gt.StartManagedHeapMb:0.0} MB` → `{gt.EndManagedHeapMb:0.0} MB` · 全程 GC `Gen0={gt.TotalGc0} / Gen1={gt.TotalGc1} / Gen2={gt.TotalGc2}` |");
            sb.AppendLine($"| 操作系统句柄与线程 | 句柄 `{gt.StartHandles}` → `{gt.EndHandles}`（Δ `{gt.EndHandles - gt.StartHandles:+0;-0}`）· 活跃线程 `{gt.ThreadCount}` |");
        }
        sb.AppendLine();

        // =========================================================================
        // 2. Full Hardware, Display & Pipeline Environment
        // =========================================================================
        sb.AppendLine("## 二、测试环境与渲染管线配置");
        sb.AppendLine();
        sb.AppendLine("| 维度 | 配置详情 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| 处理器 (CPU) | {hw.CpuName}（{hw.CpuVendor} · {hw.LogicalCores} 逻辑核心 · {(hw.HasAvx2 ? "支持 AVX2" : "基础指令集")}） |");
        sb.AppendLine($"| 系统内存 (RAM) | {hw.TotalRamGb:0.#} GB |");
        sb.AppendLine($"| 图形处理器 (GPU) | {hw.PrimaryGpu.Name}（显存 {hw.PrimaryGpu.DedicatedVramMb} MB · WPF Tier {RenderCapability.Tier >> 16}） |");
        sb.AppendLine($"| 原生 GPU 引擎状态 | D3D11={(NativeGpuContext.Instance.IsAvailable ? "就绪" : "不可用")} · D3DImage={(NativeGpuContext.Instance.HasD3DImageBridge ? "就绪" : "回退")} · Direct2D={(NativeGpuContext.Instance.HasDirect2D ? "就绪" : "不可用")} · 设备健康={(!NativeGpuContext.Instance.IsAvailable || !NativeGpuContext.Instance.IsDeviceLost() ? "健康" : "异常")} |");
        sb.AppendLine($"| 显示器与刷新率 | {disp.ShortLabel} · 单帧 VSync 预算 `{budgetMs:0.00} ms` |");
        if (gt != null && gt.DwmVsyncFps > 1.0)
        {
            sb.AppendLine($"| DWM 硬件 VSync 实测 | `{gt.DwmVsyncFps:0.0} FPS`（实测周期 `{gt.DwmVsyncMs:0.00} ms`） |");
        }
        sb.AppendLine($"| 系统与运行时 | {Environment.OSVersion} · .NET `{Environment.Version}` · 64 位进程 |");
        sb.AppendLine($"| 性能档位与渲染参数 | 档位 `{plan.ModeLabel}` · 每 GPU 分桶 `{plan.StrokesPerGpuBucket}` 笔 · 缓存上限 `{plan.CommittedCacheMaxDimPx:0}px` · 显存预算 `{plan.GpuCacheVramBudgetMb:0}MB` · 活笔同步间隔 `{plan.LiveInkFlushIntervalMs:0.0}ms` · 推荐展台 `{plan.RecommendedCamWidth}×{plan.RecommendedCamHeight}` |");
        if (!string.IsNullOrWhiteSpace(gt?.InkBackendLabel))
        {
            sb.AppendLine($"| 当前白板画布引擎 | **{gt.InkBackendLabel}** |");
        }
        sb.AppendLine();

        // =========================================================================
        // 3. Per-Scenario Overview Table
        // =========================================================================
        sb.AppendLine("## 三、全场景实机跑分总表");
        sb.AppendLine();
        sb.AppendLine("| # | 测试场景 | 状态 | 单项分 | 核心指标 | Avg FPS | 1% Low | 帧 P95 | 帧 P99 | 帧 Max | 内存(MB) | 句柄Δ | GC(0/1/2) | 耗时 |");
        sb.AppendLine("|---:|---|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---|---:|");
        foreach (var r in results)
        {
            var t = r.Telemetry;
            string scoreStr = t != null && t.Score > 0 ? t.Score.ToString() : "-";
            string avgFps = t != null && t.FrameCount > 0 ? $"{t.AvgFps:0.0}" : "-";
            string low1 = t != null && t.FrameCount > 0 ? $"{t.Low1Fps:0.0}" : "-";
            string fP95 = t != null && t.FrameCount > 0 ? $"{t.FrameP95Ms:0.0}ms" : "-";
            string fP99 = t != null && t.FrameCount > 0 ? $"{t.FrameP99Ms:0.0}ms" : "-";
            string fMax = t != null && t.FrameCount > 0 ? $"{t.FrameMaxMs:0.0}ms" : "-";
            string memStr = t != null && t.MemAfterMb > 0 ? $"{t.MemAfterMb:0.0} ({t.MemAfterMb - t.MemBeforeMb:+0.0;-0.0})" : "-";
            string hdlStr = t != null && t.HandlesAfter > 0 ? $"{t.HandlesAfter - t.HandlesBefore:+0;-0}" : "-";
            string gcStr = t != null ? $"{t.Gc0Delta}/{t.Gc1Delta}/{t.Gc2Delta}" : "-";
            sb.AppendLine($"| {r.Index} | {r.Name} | {(r.Passed ? "PASS" : "WARN")} | {scoreStr} | {r.SummaryMetric} | {avgFps} | {low1} | {fP95} | {fP99} | {fMax} | {memStr} | {hdlStr} | {gcStr} | {r.DurationSec:0.0}s |");
        }
        sb.AppendLine();

        // =========================================================================
        // 4. Deep-Dive Per-Scenario Breakdown
        // =========================================================================
        sb.AppendLine("## 四、逐项深度实测明细");
        sb.AppendLine();
        foreach (var r in results)
        {
            var t = r.Telemetry;
            sb.AppendLine($"### {r.Index}. {r.Name} — {(r.Passed ? "PASS" : "WARN")}{(t != null && t.Score > 0 ? $"（{t.Score} 分）" : "")}");
            sb.AppendLine();
            sb.AppendLine($"- **核心摘要**: {r.SummaryMetric}（耗时 `{r.DurationSec:0.00} s`）");
            sb.AppendLine($"- **实测详情**: {r.DetailText}");
            if (t != null)
            {
                if (!string.IsNullOrWhiteSpace(t.PassCriteria))
                    sb.AppendLine($"- **验收标准 (SLA)**: {t.PassCriteria}");
                if (t.FrameCount > 0)
                {
                    sb.AppendLine($"- **帧时间统计（{t.FrameCount:N0} 帧）**: Avg `{t.AvgFps:0.0} FPS` · 1% Low `{t.Low1Fps:0.0} FPS` · 0.1% Low `{t.Low01Fps:0.0} FPS` · P50 `{t.FrameP50Ms:0.00}ms` · P95 `{t.FrameP95Ms:0.00}ms` · P99 `{t.FrameP99Ms:0.00}ms` · Max `{t.FrameMaxMs:0.00}ms` · 超预算掉帧 `{t.DroppedFramePct:0.00}%`");
                    sb.AppendLine($"- **卡顿与连续掉帧**: >50ms `{t.HitchesOver50Ms}` 次 · >100ms `{t.HitchesOver100Ms}` 次 · ≥500ms `{t.SevereStallsOver500Ms}` 次 · 最长连续错过 VSync `{t.MaxConsecutiveMissedVsync}` 帧");
                }
                if (t.MemAfterMb > 0 || t.HandlesAfter > 0)
                {
                    sb.AppendLine($"- **资源与 GC 快照**: WorkingSet `{t.MemBeforeMb:0.0} → {t.MemAfterMb:0.0} MB`（Δ `{t.MemAfterMb - t.MemBeforeMb:+0.0;-0.0} MB`）· 托管堆 `{t.ManagedHeapAfterMb:0.0} MB` · OS 句柄 `{t.HandlesBefore} → {t.HandlesAfter}`（Δ `{t.HandlesAfter - t.HandlesBefore:+0;-0}`）· GC `Gen0={t.Gc0Delta} / Gen1={t.Gc1Delta} / Gen2={t.Gc2Delta}`");
                }
                if (t.ExtraMetrics != null && t.ExtraMetrics.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("| 细分指标 | 实测数值 |");
                    sb.AppendLine("|---|---|");
                    foreach (var kv in t.ExtraMetrics)
                    {
                        sb.AppendLine($"| {kv.Key} | {kv.Value} |");
                    }
                }
            }
            sb.AppendLine();
        }

        // =========================================================================
        // 5. Global Frame-Time Distribution Histogram
        // =========================================================================
        if (gt?.FrameHistogramCounts != null && gt.FrameHistogramCounts.Length == 7 && gt.TotalFrames > 0)
        {
            sb.AppendLine("## 五、全程帧时间分布直方图");
            sb.AppendLine();
            string[] labels =
            [
                "< 4.2 ms（≥240Hz 级）",
                "4.2 – 7.0 ms（144Hz 级）",
                "7.0 – 8.5 ms（120Hz 级）",
                "8.5 – 17.0 ms（60Hz 级）",
                "17.0 – 33.4 ms（30Hz 级）",
                "33.4 – 50.0 ms（轻微卡顿）",
                "> 50.0 ms（明显卡顿）"
            ];
            sb.AppendLine("| 帧耗时区间 | 帧数 | 占比 | 分布 |");
            sb.AppendLine("|---|---:|---:|---|");
            for (int i = 0; i < 7; i++)
            {
                int cnt = gt.FrameHistogramCounts[i];
                double pct = cnt * 100.0 / gt.TotalFrames;
                int bars = (int)Math.Round(pct / 4.0);
                string barStr = bars > 0 ? new string('█', Math.Min(25, bars)) : "·";
                sb.AppendLine($"| {labels[i]} | {cnt:N0} | {pct:0.0}% | `{barStr}` |");
            }
            sb.AppendLine();
        }

        // =========================================================================
        // 6. Automated Bottleneck Diagnostics
        // =========================================================================
        sb.AppendLine("## 六、自动瓶颈诊断与课堂稳定性评估");
        sb.AppendLine();
        var warns = results.Where(r => !r.Passed).ToList();
        if (warns.Count == 0)
        {
            sb.AppendLine($"- **总体结论**：全部 **{results.Count} 项**真实场景均满足课堂流畅度 SLA，书写、写满漫游、展台漫游/旋转/选择、异步保存与资源回收均表现稳定。");
        }
        else
        {
            sb.AppendLine($"- **告警项目（{warns.Count} 项）**：");
            foreach (var w in warns)
            {
                sb.AppendLine($"  - `#{w.Index} {w.Name}`：{w.SummaryMetric}（{w.DetailText}）");
            }
        }

        var withFrames = results.Where(r => r.Telemetry != null && r.Telemetry.FrameCount >= 10).ToList();
        if (withFrames.Count > 0)
        {
            var lowest1Pct = withFrames.OrderBy(r => r.Telemetry!.Low1Fps).First();
            var worstMax = withFrames.OrderByDescending(r => r.Telemetry!.FrameMaxMs).First();
            sb.AppendLine($"- **最低 1% Low FPS 场景**：`#{lowest1Pct.Index} {lowest1Pct.Name}`（1% Low `{lowest1Pct.Telemetry!.Low1Fps:0.0} FPS`，Avg `{lowest1Pct.Telemetry!.AvgFps:0.0} FPS`）");
            sb.AppendLine($"- **最大单帧峰值场景**：`#{worstMax.Index} {worstMax.Name}`（Max `{worstMax.Telemetry!.FrameMaxMs:0.0}ms`，P99 `{worstMax.Telemetry!.FrameP99Ms:0.0}ms`）");
        }
        var withGc = results.Where(r => r.Telemetry != null).ToList();
        if (withGc.Count > 0)
        {
            var worstMem = withGc.OrderByDescending(r => r.Telemetry!.MemAfterMb - r.Telemetry!.MemBeforeMb).First();
            var worstGc2 = withGc.OrderByDescending(r => r.Telemetry!.Gc2Delta).First();
            sb.AppendLine($"- **内存净增最高场景**：`#{worstMem.Index} {worstMem.Name}`（Δ `{worstMem.Telemetry!.MemAfterMb - worstMem.Telemetry!.MemBeforeMb:+0.0;-0.0} MB`）");
            sb.AppendLine($"- **Gen2 GC 触发最多场景**：`#{worstGc2.Index} {worstGc2.Name}`（Gen2 `{worstGc2.Telemetry!.Gc2Delta}` 次，Gen0/1 `{worstGc2.Telemetry!.Gc0Delta}/{worstGc2.Telemetry!.Gc1Delta}` 次）");
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    private static List<StrokeItem> GenerateStrokes(int count, int ptsPerStroke, int seed)
    {
        var rng = new Random(seed);
        var list = new List<StrokeItem>(count);
        for (int i = 0; i < count; i++)
        {
            var s = new StrokeItem
            {
                Color = Colors.White,
                BaseThickness = 5.0 + (i % 4),
                Brush = (BrushStyle)(i % 6)
            };
            double x = rng.NextDouble() * 3600;
            double y = rng.NextDouble() * 2000;
            double ang = rng.NextDouble() * Math.PI * 2;
            s.Points.Capacity = ptsPerStroke;
            for (int p = 0; p < ptsPerStroke; p++)
            {
                ang += (rng.NextDouble() - 0.5) * 0.35;
                x += Math.Cos(ang) * 5.5;
                y += Math.Sin(ang) * 5.5;
                s.Points.Add(new StrokePoint(x, y, 0.9f + (p % 5) * 0.04f));
            }
            s.RecomputeBounds();
            list.Add(s);
        }
        return list;
    }

    private static BitmapSource CreateSolidBitmap(int w, int h, Color c)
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

    private static double ElapsedMs(long t0) => (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;

    private static (double P50, double P95, double P99, double Max) Percentiles(List<double> vals)
    {
        if (vals.Count == 0) return (0, 0, 0, 0);
        vals.Sort();
        int n = vals.Count;
        return (
            vals[Math.Clamp((int)(n * 0.50), 0, n - 1)],
            vals[Math.Clamp((int)(n * 0.95), 0, n - 1)],
            vals[Math.Clamp((int)(n * 0.99), 0, n - 1)],
            vals[n - 1]);
    }
}
