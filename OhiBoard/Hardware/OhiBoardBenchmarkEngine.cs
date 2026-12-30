using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using OhiBoard.Models;

namespace OhiBoard.Hardware;

public sealed class BenchmarkResultRecord
{
    public string HardwareId { get; set; } = "";
    public string CpuName { get; set; } = "";
    public string GpuName { get; set; } = "";
    public string DisplaySummary { get; set; } = "";
    public double TotalRamGb { get; set; }
    public DateTime TestedAt { get; set; } = DateTime.Now;

    // 6-stage detailed scores (each 50..1200)
    public int TotalScore { get; set; }
    public int LiveInkScore { get; set; }
    public int VectorEngineScore { get; set; }
    public int GpuRenderScore { get; set; }
    public int VideoPipelineScore { get; set; }
    public int PaperVisionScore { get; set; }
    public int CpuComputeScore { get; set; }

    // Legacy compatibility alias
    public int InkRenderScore { get; set; }

    // Granular real-world metrics
    public double LiveStrokeMs { get; set; }
    public double VectorBuildMs { get; set; }
    public double EraserSweepMs { get; set; }
    public int GpuRenderTier { get; set; }
    public double GpuD2D500StrokeMs { get; set; }
    public double GpuCompositingFps { get; set; }
    public double GpuFrameMs { get; set; }
    public double InkFrameMs { get; set; }
    public double VideoBandwidthGbPerSec { get; set; }
    public double VideoMotionMs { get; set; }
    public double VideoFocusMs { get; set; }
    public double PaperDetectMs { get; set; }
    public double MultiCoreMs { get; set; }
    public double OhibSaveMs { get; set; }

    public string RecommendedTier { get; set; } = "Balanced"; // UltraLight | Balanced | HighPerformance | Extreme
    public string RecommendedTierLabel { get; set; } = "均衡";
}

public sealed record BenchmarkProgress(int StageIndex, int TotalStages, string StageTitle, double Percent);

/// <summary>
/// 6-stage real-workload benchmark using OhiBoard's actual production algorithms &amp; real DirectX GPU pipeline:
/// 1. Live Ink Hot Path (1-Euro filter + quadratic Bezier StreamGeometry for active strokes)
/// 2. Full-Board Vector Build &amp; Partial Eraser Sweep (500 strokes / 10,000 pts + spatial AABB hit/erase)
/// 3. Real Hardware GPU Compositing (WPF RenderCapability.Tier + live CompositionTarget DirectX GPU frames + DXGI VRAM)
///    (Note: intentionally avoids WPF RenderTargetBitmap which forces single-threaded CPU software rasterization!)
/// 4. Camera Video Frame Pipeline (1600x1200 BGRA32 memory copy + 48x36 tile motion + Laplacian focus)
/// 5. Document Paper Vision (full PaperAutoFitDetector closing + convex hull + minAreaRect + text direction)
/// 6. Multi-Core Parallel Compute + 500-Stroke .ohib JSON/ZIP Packaging
/// </summary>
public static class OhiBoardBenchmarkEngine
{
    public static string ComputeHardwareId()
    {
        var prof = SystemPerformanceProfiler.Current;
        string raw = $"{Environment.MachineName}|{prof.CpuName}|{prof.LogicalCores}|{(int)Math.Round(prof.TotalRamGb)}|{prof.PrimaryGpu.Name}|{prof.PrimaryGpu.DedicatedVramMb}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..12];
    }

    public static async Task<BenchmarkResultRecord> RunAsync(
        Action<BenchmarkProgress>? onProgress = null,
        CancellationToken ct = default)
    {
        var prof = SystemPerformanceProfiler.Current;
        string hwId = ComputeHardwareId();

        // Stage 1/6: Live Ink Hot Path (1-Euro micro-stabilizer + real-time Bezier StreamGeometry)
        onProgress?.Invoke(new BenchmarkProgress(1, 6, "1/6 实时书写响应...", 10));
        await Task.Delay(40, ct);
        double liveStrokeMs = await RunLiveInkHotPathBenchmarkAsync(ct);
        // ~0.12ms = 1050+, ~0.25ms = 820, ~0.55ms = 550, ~1.2ms = 310
        int liveInkScore = ClampScore(1000.0 * Math.Pow(0.16 / Math.Max(0.05, liveStrokeMs), 0.58));

        // Stage 2/6: Full-Board 500-Stroke Vector Build + Partial Eraser Spatial Hit Sweep
        onProgress?.Invoke(new BenchmarkProgress(2, 6, "2/6 满屏矢量与局部擦除...", 26));
        var (vectorBuildMs, eraserSweepMs) = await RunVectorAndEraserBenchmarkAsync(ct);
        // Build: ~6ms = 1000, ~15ms = 650, ~35ms = 360 | Sweep: ~0.18ms = 1000, ~0.6ms = 500
        double vecPart = 650.0 * Math.Pow(7.5 / Math.Max(2.0, vectorBuildMs), 0.65);
        double eraPart = 350.0 * Math.Pow(0.22 / Math.Max(0.05, eraserSweepMs), 0.55);
        int vectorScore = ClampScore(vecPart + eraPart);

        // Stage 3/6: REAL Direct2D 1.1 Hardware GPU 500-Stroke Rasterization (D3D11 Event Fence) + Live CompositionTarget GPU Pacing
        onProgress?.Invoke(new BenchmarkProgress(3, 6, "3/6 Direct2D GPU 500笔实测...", 44));
        var (gpuTier, d2d500Ms, gpuFps, gpuFrameMs, gpuScore) = await RunRealGpuCompositingBenchmarkAsync(prof, ct);

        // Stage 4/6: Camera 1600x1200 BGRA32 Throughput + Motion Detection + Focus Sharpness
        onProgress?.Invoke(new BenchmarkProgress(4, 6, "4/6 展台视频流与静止检测...", 62));
        var (videoGbSec, motionMs, focusMs) = await Task.Run(() => RunCameraPipelineBenchmark(ct), ct);
        double bwPart = Math.Min(650.0, videoGbSec * 56.0);
        double motPart = 350.0 * Math.Pow(0.22 / Math.Max(0.06, motionMs), 0.60);
        int videoScore = ClampScore(bwPart + Math.Min(420.0, motPart));

        // Stage 5/6: Real PaperAutoFitDetector
        onProgress?.Invoke(new BenchmarkProgress(5, 6, "5/6 智能识纸引擎...", 78));
        double paperMs = await Task.Run(() => RunPaperVisionBenchmark(ct), ct);
        int paperScore = ClampScore(1000.0 * Math.Pow(6.5 / Math.Max(2.2, paperMs), 0.72));

        // Stage 6/6: Multi-Core Compute + 500-Stroke .ohib ZIP Packaging
        onProgress?.Invoke(new BenchmarkProgress(6, 6, "6/6 多核并行与板书打包...", 92));
        var (multiCoreMs, ohibMs) = await Task.Run(() => RunCpuAndOhibBenchmark(ct), ct);
        double mcPart = 520.0 * Math.Pow(10.0 / Math.Max(2.5, multiCoreMs), 0.68);
        double zipPart = 480.0 * Math.Pow(12.0 / Math.Max(3.5, ohibMs), 0.68);
        int cpuScore = ClampScore(mcPart + zipPart);

        // Weighted total prioritizing Writing Smoothness (Live Ink + Vector + Real GPU = 58%!)
        int total = ClampScore(
            liveInkScore * 0.22 +
            vectorScore * 0.16 +
            gpuScore * 0.20 +
            videoScore * 0.18 +
            paperScore * 0.12 +
            cpuScore * 0.12);

        (string tier, string label) = total switch
        {
            >= 840 => ("Extreme", "旗舰"),
            >= 650 => ("HighPerformance", "高性能"),
            >= 380 => ("Balanced", "均衡"),
            _ => ("UltraLight", "节能流畅")
        };

        if (prof.PrimaryGpu.IsSoftware || gpuTier == 0)
        {
            tier = "UltraLight";
            label = "节能流畅";
        }

        onProgress?.Invoke(new BenchmarkProgress(6, 6, "检测完成", 100));

        return new BenchmarkResultRecord
        {
            HardwareId = hwId,
            CpuName = prof.CpuName,
            GpuName = prof.PrimaryGpu.Name,
            DisplaySummary = prof.Display.ShortLabel,
            TotalRamGb = Math.Round(prof.TotalRamGb, 1),
            TestedAt = DateTime.Now,
            TotalScore = total,
            LiveInkScore = liveInkScore,
            VectorEngineScore = vectorScore,
            GpuRenderScore = gpuScore,
            InkRenderScore = ClampScore((liveInkScore + vectorScore + gpuScore) / 3.0),
            VideoPipelineScore = videoScore,
            PaperVisionScore = paperScore,
            CpuComputeScore = cpuScore,
            LiveStrokeMs = Math.Round(liveStrokeMs, 2),
            VectorBuildMs = Math.Round(vectorBuildMs, 1),
            EraserSweepMs = Math.Round(eraserSweepMs, 2),
            GpuRenderTier = gpuTier,
            GpuD2D500StrokeMs = Math.Round(d2d500Ms, 2),
            GpuCompositingFps = Math.Round(gpuFps, 1),
            GpuFrameMs = Math.Round(gpuFrameMs, 2),
            InkFrameMs = Math.Round(vectorBuildMs, 1),
            VideoBandwidthGbPerSec = Math.Round(videoGbSec, 1),
            VideoMotionMs = Math.Round(motionMs, 2),
            VideoFocusMs = Math.Round(focusMs, 2),
            PaperDetectMs = Math.Round(paperMs, 1),
            MultiCoreMs = Math.Round(multiCoreMs, 1),
            OhibSaveMs = Math.Round(ohibMs, 1),
            RecommendedTier = tier,
            RecommendedTierLabel = label
        };
    }

    public static void ApplyRecommendedSettings(AppSettings s, BenchmarkResultRecord rec)
    {
        var prof = SystemPerformanceProfiler.Current;
        bool hasRealGpu = !prof.PrimaryGpu.IsSoftware && rec.GpuRenderTier > 0;
        bool isLowRes = prof.Display.PhysicalHeight <= 900;
        bool isHighRes = prof.Display.PhysicalHeight >= 1400;

        s.LastBenchmarkedHardwareId = rec.HardwareId;
        s.LastBenchmarkResult = rec;
        s.PerformanceMode = rec.RecommendedTier;

        switch (rec.RecommendedTier)
        {
            case "UltraLight":
                s.AutoSelectCameraResolution = true;
                s.PreferredCameraWidth = 1280;
                s.PreferredCameraHeight = 960;
                s.EnableInkGpuCache = true;
                s.InkCacheMaxTextureDim = (prof.PrimaryGpu.IsSoftware || isLowRes) ? 1600 : 2048;
                s.InkCacheMinStrokes = 4;
                s.EnableLowLatencySyncInk = true;
                s.InkSampleSpacingMode = "PowerSave";
                s.EnableCameraStationaryPowerSave = true;
                s.CameraPowerSaveAggression = "Aggressive";
                s.CameraScalingQuality = "LowQuality";
                s.EnableCameraHardwareMft = hasRealGpu;
                s.EnableTransitionAnimations = hasRealGpu;
                s.PaperDetectorPrecision = "Fast";
                break;

            case "HighPerformance":
                s.AutoSelectCameraResolution = true;
                s.PreferredCameraWidth = isLowRes ? 1600 : 2048;
                s.PreferredCameraHeight = isLowRes ? 1200 : 1536;
                s.EnableInkGpuCache = true;
                s.InkCacheMaxTextureDim = isHighRes ? 3584 : 3072;
                s.InkCacheMinStrokes = 12;
                s.EnableLowLatencySyncInk = true;
                s.InkSampleSpacingMode = "Fine";
                s.EnableCameraStationaryPowerSave = true;
                s.CameraPowerSaveAggression = "Standard";
                s.CameraScalingQuality = prof.PrimaryGpu.IsDiscrete ? "Fant" : "Linear";
                s.EnableCameraHardwareMft = hasRealGpu;
                s.EnableTransitionAnimations = true;
                s.PaperDetectorPrecision = "Standard";
                break;

            case "Extreme":
                s.AutoSelectCameraResolution = true;
                s.PreferredCameraWidth = isHighRes ? 2592 : 2048;
                s.PreferredCameraHeight = isHighRes ? 1944 : 1536;
                s.EnableInkGpuCache = true;
                s.InkCacheMaxTextureDim = isHighRes ? 4096 : 3584;
                s.InkCacheMinStrokes = 16;
                s.EnableLowLatencySyncInk = true;
                s.InkSampleSpacingMode = "Fine";
                s.EnableCameraStationaryPowerSave = true;
                s.CameraPowerSaveAggression = "Gentle";
                s.CameraScalingQuality = "Fant";
                s.EnableCameraHardwareMft = hasRealGpu;
                s.EnableTransitionAnimations = true;
                s.PaperDetectorPrecision = "High";
                break;

            default: // Balanced
                s.AutoSelectCameraResolution = true;
                s.PreferredCameraWidth = isLowRes ? 1280 : 1600;
                s.PreferredCameraHeight = isLowRes ? 960 : 1200;
                s.EnableInkGpuCache = true;
                s.InkCacheMaxTextureDim = isLowRes ? 2048 : (isHighRes ? 3072 : 2560);
                s.InkCacheMinStrokes = 8;
                s.EnableLowLatencySyncInk = true;
                s.InkSampleSpacingMode = "Standard";
                s.EnableCameraStationaryPowerSave = true;
                s.CameraPowerSaveAggression = "Standard";
                s.CameraScalingQuality = "Linear";
                s.EnableCameraHardwareMft = hasRealGpu;
                s.EnableTransitionAnimations = true;
                s.PaperDetectorPrecision = "Standard";
                break;
        }
    }

    /// <summary>
    /// Stage 1: Real 1-Euro stabilizer + live StreamGeometry build for 120-pt strokes (direct proxy for pen-to-photon latency).
    /// </summary>
    private static Task<double> RunLiveInkHotPathBenchmarkAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            const int iters = 45;
            const int pts = 120;
            var rawPts = new Point[pts];
            for (int i = 0; i < pts; i++)
                rawPts[i] = new Point(40 + i * 3.8, 120 + Math.Sin(i * 0.22) * 32 + Math.Cos(i * 0.07) * 14);

            // Warmup
            BuildSingleLiveStrokeGeometry(rawPts);

            var sw = Stopwatch.StartNew();
            for (int k = 0; k < iters; k++)
            {
                ct.ThrowIfCancellationRequested();
                BuildSingleLiveStrokeGeometry(rawPts);
            }
            sw.Stop();
            return Math.Max(0.04, sw.Elapsed.TotalMilliseconds / iters);
        }, ct);
    }

    private static StreamGeometry BuildSingleLiveStrokeGeometry(Point[] rawPts)
    {
        // Realistic 1-Euro adaptive low-pass filtering + quadratic Bezier spline construction
        double fx = rawPts[0].X, fy = rawPts[0].Y;
        double dxPrev = 0, dyPrev = 0;
        const double dt = 1.0 / 120.0;
        const double minCutoff = 12.0;
        const double beta = 0.04;

        var geom = new StreamGeometry();
        using (var ctx = geom.Open())
        {
            ctx.BeginFigure(rawPts[0], false, false);
            Point prev = rawPts[0];
            for (int i = 1; i < rawPts.Length; i++)
            {
                double vx = (rawPts[i].X - fx) / dt;
                double vy = (rawPts[i].Y - fy) / dt;
                dxPrev = dxPrev * 0.65 + vx * 0.35;
                dyPrev = dyPrev * 0.65 + vy * 0.35;
                double speed = Math.Sqrt(dxPrev * dxPrev + dyPrev * dyPrev);
                double cutoff = minCutoff + beta * speed;
                double tau = 1.0 / (2.0 * Math.PI * cutoff);
                double alpha = 1.0 / (1.0 + tau / dt);
                fx += alpha * (rawPts[i].X - fx);
                fy += alpha * (rawPts[i].Y - fy);

                var cur = new Point(fx, fy);
                var mid = new Point((prev.X + cur.X) * 0.5, (prev.Y + cur.Y) * 0.5);
                ctx.QuadraticBezierTo(prev, mid, true, true);
                prev = cur;
            }
            ctx.LineTo(prev, true, true);
        }
        geom.Freeze();
        return geom;
    }

    /// <summary>
    /// Stage 2: Full-board 500-stroke (10,000-pt) frozen vector construction + 120-step spatial AABB &amp; segment partial-eraser sweep.
    /// </summary>
    private static Task<(double BuildMs, double SweepMs)> RunVectorAndEraserBenchmarkAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            const int strokeCount = 500;
            const int ptsPerStroke = 20;
            var strokesPts = new Point[strokeCount][];
            var bounds = new Rect[strokeCount];

            var swBuild = Stopwatch.StartNew();
            for (int s = 0; s < strokeCount; s++)
            {
                ct.ThrowIfCancellationRequested();
                double bx = (s % 25) * 74 + 24;
                double by = (s / 25) * 52 + 24;
                var arr = new Point[ptsPerStroke];
                double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;

                var geom = new StreamGeometry();
                using (var ctx = geom.Open())
                {
                    var p0 = new Point(bx, by);
                    arr[0] = p0;
                    minX = maxX = bx;
                    minY = maxY = by;
                    ctx.BeginFigure(p0, false, false);
                    for (int p = 1; p < ptsPerStroke; p++)
                    {
                        double x = bx + p * 3.1;
                        double y = by + Math.Sin(p * 0.35 + s * 0.2) * 12.0;
                        var pt = new Point(x, y);
                        arr[p] = pt;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        ctx.QuadraticBezierTo(new Point(x - 1.5, y + 3.0), pt, true, true);
                    }
                }
                geom.Freeze();
                strokesPts[s] = arr;
                bounds[s] = new Rect(minX - 6, minY - 6, maxX - minX + 12, maxY - minY + 12);
            }
            swBuild.Stop();

            // Simulate 120 partial-eraser steps sweeping diagonally across the full 500-stroke board
            const int steps = 120;
            const double radiusSq = 28.0 * 28.0;
            int hits = 0;
            var swErase = Stopwatch.StartNew();
            for (int step = 0; step < steps; step++)
            {
                double ex = 40 + step * 15.0;
                double ey = 40 + step * 8.2;
                for (int s = 0; s < strokeCount; s++)
                {
                    var r = bounds[s];
                    if (ex < r.Left - 28 || ex > r.Right + 28 || ey < r.Top - 28 || ey > r.Bottom + 28)
                        continue;
                    var pts = strokesPts[s];
                    for (int p = 0; p < pts.Length; p++)
                    {
                        double dx = pts[p].X - ex;
                        double dy = pts[p].Y - ey;
                        if (dx * dx + dy * dy <= radiusSq) { hits++; break; }
                    }
                }
            }
            swErase.Stop();
            if (hits < 0) return (999.0, 99.0);
            return (Math.Max(1.0, swBuild.Elapsed.TotalMilliseconds), Math.Max(0.02, swErase.Elapsed.TotalMilliseconds / steps));
        }, ct);
    }

    /// <summary>
    /// Stage 3: REAL Direct3D 11 + Direct2D 1.1 Hardware GPU 500-stroke rendering (measured with D3D11 Event Query GPU fence)
    /// + WPF RenderCapability.Tier + live CompositionTarget frame pacing!
    /// </summary>
    private static async Task<(int RenderTier, double D2D500Ms, double Fps, double FrameMs, int Score)> RunRealGpuCompositingBenchmarkAsync(
        SystemHardwareProfile prof,
        CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return (0, -1, 60.0, 16.7, 200);

        int renderTier = await dispatcher.InvokeAsync(() => RenderCapability.Tier >> 16);

        // 1. REAL Direct2D 1.1 hardware GPU 500-stroke (10,000-pt) rasterization directly in VRAM!
        double d2d500Ms = await Task.Run(() => NativeGpuContext.Instance.RunRealD2DGpuStrokeBenchmark(500), ct);

        // 2. Measure true Windows DWM hardware VSync cadence via DwmFlush() (zero tearing, native 30Hz–240Hz+ rate!)
        // Falls back to high-res CompositionTarget.Rendering (with timeBeginPeriod(1) & RenderingTime dedup) if DWM is unavailable.
        var activeDisp = SystemPerformanceProfiler.ActiveDisplay;
        double nativeHz = Math.Clamp(activeDisp.RefreshRateHz, 24, 360);
        double fps = nativeHz;
        double frameMs = 1000.0 / nativeHz;

        bool gotDwm = await Task.Run(() => HighResFramePacer.TryMeasureDwmVsync(24, out double dwmFps, out double dwmMs)
            ? (true, dwmFps, dwmMs)
            : (false, 0.0, 0.0), ct) is (true, var mFps, var mMs)
            && (fps = mFps) > 0 && (frameMs = mMs) > 0;

        if (!gotDwm)
        {
            using var _boost = HighResFramePacer.AcquireBoost();
            var tcs = new TaskCompletionSource<(double Fps, double AvgMs)>(TaskCreationOptions.RunContinuationsAsynchronously);
            await dispatcher.InvokeAsync(() =>
            {
                const int targetFrames = 18;
                int count = 0;
                long startTicks = 0;
                TimeSpan lastRenderTime = TimeSpan.MinValue;
                EventHandler? handler = null;
                handler = (_, args) =>
                {
                    if (ct.IsCancellationRequested)
                    {
                        CompositionTarget.Rendering -= handler;
                        tcs.TrySetCanceled(ct);
                        return;
                    }
                    if (args is RenderingEventArgs rea)
                    {
                        if (rea.RenderingTime == lastRenderTime) return;
                        lastRenderTime = rea.RenderingTime;
                    }
                    if (count == 0)
                    {
                        startTicks = Stopwatch.GetTimestamp();
                        count = 1;
                        return;
                    }
                    count++;
                    if (count >= targetFrames)
                    {
                        long endTicks = Stopwatch.GetTimestamp();
                        CompositionTarget.Rendering -= handler;
                        double elapsedMs = (endTicks - startTicks) * 1000.0 / Stopwatch.Frequency;
                        double avgMs = elapsedMs / Math.Max(1, targetFrames - 1);
                        double rFps = avgMs > 0.1 ? 1000.0 / avgMs : nativeHz;
                        tcs.TrySetResult((rFps, avgMs));
                    }
                };
                CompositionTarget.Rendering += handler;
            });

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(1200, ct));
            if (completed == tcs.Task && tcs.Task.IsCompletedSuccessfully)
            {
                (fps, frameMs) = tcs.Task.Result;
            }
        }

        var gpu = prof.PrimaryGpu;
        double pacingRatio = Math.Clamp(fps / nativeHz, 0.2, 1.15);

        int score;
        if (d2d500Ms > 0 && !gpu.IsSoftware && renderTier > 0)
        {
            // Real measured D2D1 1000-path (500-stroke dual-pass) 1080p GPU fence time:
            // ~35-45ms (Arc A770/RTX dGPU) -> 1050+, ~75-100ms (modern iGPU) -> 700+, ~160ms+ (weak iGPU) -> 450
            double d2dPart = 880.0 * Math.Pow(44.0 / Math.Max(10.0, d2d500Ms), 0.62);
            double pacingPart = pacingRatio * 140.0;
            double highHzBonus = (renderTier >= 2 && fps >= 100.0) ? Math.Min(120.0, (fps - 60.0) * 1.1) : 0.0;
            score = ClampScore(d2dPart + pacingPart + highHzBonus);
        }
        else
        {
            double baseGpuPoints = (gpu.IsSoftware || renderTier == 0) ? 150.0 : (gpu.IsDiscrete ? 680.0 : 420.0);
            double tierBonus = renderTier >= 2 ? 180.0 : (renderTier == 1 ? 80.0 : 0.0);
            score = ClampScore(baseGpuPoints + tierBonus + pacingRatio * 140.0);
        }

        return (renderTier, d2d500Ms, fps, frameMs, score);
    }

    private static (double BandwidthGbPerSec, double MotionMs, double FocusMs) RunCameraPipelineBenchmark(CancellationToken ct)
    {
        const int w = 1600;
        const int h = 1200;
        const int stride = w * 4;
        int len = stride * h;
        byte[] src = new byte[len];
        byte[] dst = new byte[len];
        Random.Shared.NextBytes(src.AsSpan(0, Math.Min(len, 65536)));

        const int copyIters = 32;
        var swCopy = Stopwatch.StartNew();
        for (int i = 0; i < copyIters; i++)
        {
            ct.ThrowIfCancellationRequested();
            Buffer.BlockCopy(src, 0, dst, 0, len);
        }
        swCopy.Stop();
        double totalGb = (double)len * copyIters / (1024.0 * 1024.0 * 1024.0);
        double gbPerSec = totalGb / Math.Max(0.001, swCopy.Elapsed.TotalSeconds);

        byte[] g1 = new byte[48 * 36];
        byte[] g2 = new byte[48 * 36];
        var swMot = Stopwatch.StartNew();
        const int motIters = 60;
        for (int k = 0; k < motIters; k++)
        {
            ct.ThrowIfCancellationRequested();
            unsafe
            {
                fixed (byte* pSrc = src)
                {
                    for (int gy = 0; gy < 36; gy++)
                    {
                        int sy = gy * h / 36;
                        byte* row = pSrc + sy * stride;
                        int dRow = gy * 48;
                        for (int gx = 0; gx < 48; gx++)
                        {
                            byte* p = row + (gx * w / 48) * 4;
                            g1[dRow + gx] = (byte)((p[2] + (p[1] << 1) + p[0]) >> 2);
                        }
                    }
                }
            }
            int acc = 0;
            for (int i = 0; i < g1.Length; i++) acc += Math.Abs(g1[i] - g2[i]);
            if (acc < 0) g2[0] = 1;
            Buffer.BlockCopy(g1, 0, g2, 0, g1.Length);
        }
        swMot.Stop();
        double avgMotMs = swMot.Elapsed.TotalMilliseconds / motIters;

        var swFocus = Stopwatch.StartNew();
        const int focusIters = 20;
        double sink = 0;
        for (int k = 0; k < focusIters; k++)
            sink += PaperAutoFitDetector.ComputeFocusSharpness(src, w, h, stride);
        swFocus.Stop();
        double avgFocusMs = sink < -1 ? 99 : swFocus.Elapsed.TotalMilliseconds / focusIters;

        return (gbPerSec, avgMotMs, avgFocusMs);
    }

    private static double RunPaperVisionBenchmark(CancellationToken ct)
    {
        const int w = 1600;
        const int h = 1200;
        const int stride = w * 4;
        byte[] frame = new byte[stride * h];

        double cos = Math.Cos(8.0 * Math.PI / 180.0);
        double sin = Math.Sin(8.0 * Math.PI / 180.0);
        unsafe
        {
            fixed (byte* ptr = frame)
            {
                for (int y = 0; y < h; y++)
                {
                    byte* row = ptr + y * stride;
                    double dy = y - 600.0;
                    for (int x = 0; x < w; x++)
                    {
                        double dx = x - 800.0;
                        double u = dx * cos + dy * sin;
                        double v = -dx * sin + dy * cos;
                        bool inPaper = Math.Abs(u) < 420 && Math.Abs(v) < 300;
                        bool inText = inPaper && Math.Abs(u) < 360 && (((int)(v + 300) % 28) < 8);
                        byte b, g, r;
                        if (inText) { b = 45; g = 45; r = 48; }
                        else if (inPaper) { b = 232; g = 235; r = 238; }
                        else { b = 34; g = 48; r = 42; }
                        byte* p = row + x * 4;
                        p[0] = b; p[1] = g; p[2] = r; p[3] = 255;
                    }
                }
            }
        }

        PaperAutoFitDetector.DetectAndComputeTransform(frame, w, h, stride, 1920, 1080, 0, false, 220, allowAiModels: false);
        var sw = Stopwatch.StartNew();
        const int runs = 6;
        for (int i = 0; i < runs; i++)
        {
            ct.ThrowIfCancellationRequested();
            PaperAutoFitDetector.DetectAndComputeTransform(frame, w, h, stride, 1920, 1080, 0, false, 220, allowAiModels: false);
        }
        sw.Stop();
        return sw.Elapsed.TotalMilliseconds / runs;
    }

    private static (double MultiCoreMs, double OhibSaveMs) RunCpuAndOhibBenchmark(CancellationToken ct)
    {
        var swMc = Stopwatch.StartNew();
        double[] sink = new double[Environment.ProcessorCount];
        Parallel.For(0, Environment.ProcessorCount, core =>
        {
            double acc = 0;
            for (int i = 1; i < 65000; i++)
            {
                double x = i * 0.0013 + core;
                acc += Math.Sqrt(x * x + 1.25) * 0.16;
            }
            sink[core] = acc;
        });
        swMc.Stop();

        var payload = new List<double[]>(500);
        for (int s = 0; s < 500; s++)
        {
            var pts = new double[60];
            for (int i = 0; i < 60; i++) pts[i] = Math.Round(s * 1.3 + i * 0.7, 2);
            payload.Add(pts);
        }

        ct.ThrowIfCancellationRequested();
        var swZip = Stopwatch.StartNew();
        using (var ms = new MemoryStream(65536))
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using var es = entry.Open();
            JsonSerializer.Serialize(es, payload);
        }
        swZip.Stop();

        if (sink[0] < 0) return (999, 999);
        return (Math.Max(1.0, swMc.Elapsed.TotalMilliseconds), Math.Max(2.0, swZip.Elapsed.TotalMilliseconds));
    }

    private static int ClampScore(double raw) => Math.Clamp((int)Math.Round(raw), 50, 1200);
}
