using System.Diagnostics;
using System.IO;
using System.Text;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Services;

/// <summary>
/// Phase 0 zero-overhead-when-disabled performance telemetry monitor.
/// Records fixed-size ring buffers (zero heap allocation per sample) for:
/// - Input handling latency, live ink flush, pen-up commit, spatial eraser, frame times,
///   auto-save UI block & background I/O, and camera presentation.
/// - GC Gen0/Gen1/Gen2 counts, managed allocation rate, and max UI stall.
/// </summary>
public static class OhiBoardPerfMonitor
{
    public readonly struct MetricStats
    {
        public readonly int Count;
        public readonly double AvgMs;
        public readonly double P50Ms;
        public readonly double P95Ms;
        public readonly double P99Ms;
        public readonly double MaxMs;

        public MetricStats(int count, double avgMs, double p50Ms, double p95Ms, double p99Ms, double maxMs)
        {
            Count = count;
            AvgMs = avgMs;
            P50Ms = p50Ms;
            P95Ms = p95Ms;
            P99Ms = p99Ms;
            MaxMs = maxMs;
        }
    }

    private sealed class RingMetric
    {
        private readonly double[] _samples;
        private readonly object _sync = new();
        private int _writeIndex;
        private int _count;
        private double _allTimeMax;

        public RingMetric(int capacity = 1024)
        {
            _samples = new double[capacity];
        }

        public void Record(double ms)
        {
            if (ms < 0 || double.IsNaN(ms) || double.IsInfinity(ms)) return;
            lock (_sync)
            {
                _samples[_writeIndex] = ms;
                _writeIndex = (_writeIndex + 1) % _samples.Length;
                if (_count < _samples.Length) _count++;
                if (ms > _allTimeMax) _allTimeMax = ms;
            }
        }

        public MetricStats Snapshot()
        {
            double[] copy;
            double maxVal;
            lock (_sync)
            {
                if (_count == 0) return default;
                copy = new double[_count];
                Array.Copy(_samples, 0, copy, 0, _count);
                maxVal = _allTimeMax;
            }

            Array.Sort(copy);
            double sum = 0;
            for (int i = 0; i < copy.Length; i++) sum += copy[i];
            int n = copy.Length;
            return new MetricStats(
                count: n,
                avgMs: sum / n,
                p50Ms: copy[Math.Clamp((int)(n * 0.50), 0, n - 1)],
                p95Ms: copy[Math.Clamp((int)(n * 0.95), 0, n - 1)],
                p99Ms: copy[Math.Clamp((int)(n * 0.99), 0, n - 1)],
                maxMs: Math.Max(maxVal, copy[n - 1]));
        }

        public void Reset()
        {
            lock (_sync)
            {
                _writeIndex = 0;
                _count = 0;
                _allTimeMax = 0;
            }
        }
    }

    /// <summary>
    /// Layer 1 (default ON): ultra-lightweight active-window sampling powering RuntimePerformanceScheduler
    /// even when Debug HUD and Debug Logging are OFF. Zero idle CPU cost (only records during active writing/motion).
    /// </summary>
    public static volatile bool LightweightSamplingEnabled = true;

    /// <summary>
    /// Layer 2 (default OFF): full 8-metric ring buffers, GC/alloc rate, HUD &amp; report export.
    /// </summary>
    public static volatile bool Enabled;

    public readonly struct SchedulerWindowSnapshot
    {
        public readonly int FrameCount;
        public readonly double FrameP95Ms;
        public readonly double MaxFrameMs;
        public readonly double DroppedFrameRatio;
        public readonly int MaxConsecutiveMissedVsync;
        public readonly int LiveFlushCount;
        public readonly double LiveFlushP95Ms;

        public SchedulerWindowSnapshot(
            int frameCount,
            double frameP95Ms,
            double maxFrameMs,
            double droppedFrameRatio,
            int maxConsecutiveMissedVsync,
            int liveFlushCount,
            double liveFlushP95Ms)
        {
            FrameCount = frameCount;
            FrameP95Ms = frameP95Ms;
            MaxFrameMs = maxFrameMs;
            DroppedFrameRatio = droppedFrameRatio;
            MaxConsecutiveMissedVsync = maxConsecutiveMissedVsync;
            LiveFlushCount = liveFlushCount;
            LiveFlushP95Ms = liveFlushP95Ms;
        }
    }

    // Dedicated independent per-window buffers drained by RuntimePerformanceScheduler on each evaluation tick
    // so historical stalls from minutes ago NEVER keep re-triggering degradation!
    private static readonly object _schedSync = new();
    private static readonly double[] _schedFrameBuf = new double[512];
    private static int _schedFrameCount;
    private static int _schedDroppedFrames;
    private static int _schedConsecMissed;
    private static int _schedMaxConsecMissed;
    private static double _schedMaxFrameMs;
    private static readonly double[] _schedLiveBuf = new double[512];
    private static int _schedLiveCount;

    private static readonly RingMetric _inputMs = new(2048);
    private static readonly RingMetric _liveFlushMs = new(2048);
    private static readonly RingMetric _commitMs = new(1024);
    private static readonly RingMetric _eraserMs = new(1024);
    private static readonly RingMetric _frameTimeMs = new(2048);
    private static readonly RingMetric _autoSaveUiBlockMs = new(256);
    private static readonly RingMetric _autoSaveBgMs = new(256);
    private static readonly RingMetric _cameraPresentMs = new(1024);

    private static long _sessionStartTicks = Stopwatch.GetTimestamp();
    private static long _sessionStartAllocBytes = GC.GetTotalAllocatedBytes(false);
    private static int _baseGen0 = GC.CollectionCount(0);
    private static int _baseGen1 = GC.CollectionCount(1);
    private static int _baseGen2 = GC.CollectionCount(2);
    private static double _maxUiStallMs;
    private static readonly object _stallSync = new();

    public static void SetEnabled(bool enabled)
    {
        if (enabled && !Enabled)
        {
            _sessionStartTicks = Stopwatch.GetTimestamp();
            _sessionStartAllocBytes = GC.GetTotalAllocatedBytes(false);
            _baseGen0 = GC.CollectionCount(0);
            _baseGen1 = GC.CollectionCount(1);
            _baseGen2 = GC.CollectionCount(2);
        }
        Enabled = enabled;
    }

    public static void Reset()
    {
        _inputMs.Reset();
        _liveFlushMs.Reset();
        _commitMs.Reset();
        _eraserMs.Reset();
        _frameTimeMs.Reset();
        _autoSaveUiBlockMs.Reset();
        _autoSaveBgMs.Reset();
        _cameraPresentMs.Reset();
        lock (_schedSync)
        {
            _schedFrameCount = 0;
            _schedDroppedFrames = 0;
            _schedConsecMissed = 0;
            _schedMaxConsecMissed = 0;
            _schedMaxFrameMs = 0;
            _schedLiveCount = 0;
        }
        lock (_stallSync) _maxUiStallMs = 0;
        _sessionStartTicks = Stopwatch.GetTimestamp();
        _sessionStartAllocBytes = GC.GetTotalAllocatedBytes(false);
        _baseGen0 = GC.CollectionCount(0);
        _baseGen1 = GC.CollectionCount(1);
        _baseGen2 = GC.CollectionCount(2);
    }

    public static void RecordInput(double ms)
    {
        if (!Enabled) return;
        _inputMs.Record(ms);
        TrackUiStall(ms);
    }

    public static void RecordLiveFlush(double ms)
    {
        if (LightweightSamplingEnabled && ms >= 0 && !double.IsNaN(ms) && !double.IsInfinity(ms))
        {
            lock (_schedSync)
            {
                if (_schedLiveCount < _schedLiveBuf.Length)
                    _schedLiveBuf[_schedLiveCount++] = ms;
                else
                    _schedLiveBuf[_schedLiveCount % _schedLiveBuf.Length] = ms;
            }
        }
        if (!Enabled) return;
        _liveFlushMs.Record(ms);
        TrackUiStall(ms);
    }

    public static void RecordCommit(double ms)
    {
        if (!Enabled) return;
        _commitMs.Record(ms);
        TrackUiStall(ms);
    }

    public static void RecordEraser(double ms)
    {
        if (!Enabled) return;
        _eraserMs.Record(ms);
        TrackUiStall(ms);
    }

    public static void RecordFrameTime(double ms, double vsyncBudgetMs = 0.0)
    {
        if (LightweightSamplingEnabled && ms > 0.1 && !double.IsNaN(ms) && !double.IsInfinity(ms))
        {
            double budget = vsyncBudgetMs > 0.5 ? vsyncBudgetMs : SystemPerformanceProfiler.ActiveDisplay.FrameBudgetMs;
            lock (_schedSync)
            {
                if (_schedFrameCount < _schedFrameBuf.Length)
                    _schedFrameBuf[_schedFrameCount++] = ms;
                if (ms > _schedMaxFrameMs) _schedMaxFrameMs = ms;
                if (ms > budget * 1.40)
                {
                    _schedDroppedFrames++;
                    _schedConsecMissed++;
                    if (_schedConsecMissed > _schedMaxConsecMissed) _schedMaxConsecMissed = _schedConsecMissed;
                }
                else
                {
                    _schedConsecMissed = 0;
                }
            }
        }
        if (!Enabled) return;
        _frameTimeMs.Record(ms);
        if (ms > 35.0) TrackUiStall(ms);
    }

    /// <summary>
    /// Atomically drains the current independent sampling window for RuntimePerformanceScheduler.
    /// Guarantees every scheduler tick evaluates ONLY fresh activity since the previous tick.
    /// </summary>
    public static SchedulerWindowSnapshot ConsumeSchedulerWindow()
    {
        int fc, lc, dropped, maxConsec;
        double maxFrame;
        double[]? fCopy = null;
        double[]? lCopy = null;

        lock (_schedSync)
        {
            fc = _schedFrameCount;
            lc = _schedLiveCount;
            dropped = _schedDroppedFrames;
            maxConsec = _schedMaxConsecMissed;
            maxFrame = _schedMaxFrameMs;

            if (fc > 0)
            {
                fCopy = new double[fc];
                Array.Copy(_schedFrameBuf, 0, fCopy, 0, fc);
            }
            if (lc > 0)
            {
                lCopy = new double[lc];
                Array.Copy(_schedLiveBuf, 0, lCopy, 0, lc);
            }

            _schedFrameCount = 0;
            _schedDroppedFrames = 0;
            _schedConsecMissed = 0;
            _schedMaxConsecMissed = 0;
            _schedMaxFrameMs = 0;
            _schedLiveCount = 0;
        }

        double fP95 = 0;
        if (fCopy != null)
        {
            Array.Sort(fCopy);
            fP95 = fCopy[Math.Clamp((int)(fCopy.Length * 0.95), 0, fCopy.Length - 1)];
        }
        double lP95 = 0;
        if (lCopy != null)
        {
            Array.Sort(lCopy);
            lP95 = lCopy[Math.Clamp((int)(lCopy.Length * 0.95), 0, lCopy.Length - 1)];
        }
        double dropRatio = fc > 0 ? (double)dropped / fc : 0.0;
        return new SchedulerWindowSnapshot(fc, fP95, maxFrame, dropRatio, maxConsec, lc, lP95);
    }

    public static void RecordAutoSaveUiBlock(double ms)
    {
        // Always record auto-save UI block (low frequency, critical SLA <= 3ms)
        _autoSaveUiBlockMs.Record(ms);
        TrackUiStall(ms);
    }

    public static void RecordAutoSaveBackground(double ms)
    {
        _autoSaveBgMs.Record(ms);
    }

    public static void RecordCameraPresent(double ms)
    {
        if (!Enabled) return;
        _cameraPresentMs.Record(ms);
    }

    private static void TrackUiStall(double ms)
    {
        if (ms <= _maxUiStallMs) return;
        lock (_stallSync)
        {
            if (ms > _maxUiStallMs) _maxUiStallMs = ms;
        }
    }

    public static MetricStats GetInputStats() => _inputMs.Snapshot();
    public static MetricStats GetLiveFlushStats() => _liveFlushMs.Snapshot();
    public static MetricStats GetCommitStats() => _commitMs.Snapshot();
    public static MetricStats GetEraserStats() => _eraserMs.Snapshot();
    public static MetricStats GetFrameTimeStats() => _frameTimeMs.Snapshot();
    public static MetricStats GetAutoSaveUiBlockStats() => _autoSaveUiBlockMs.Snapshot();
    public static MetricStats GetAutoSaveBgStats() => _autoSaveBgMs.Snapshot();
    public static MetricStats GetCameraPresentStats() => _cameraPresentMs.Snapshot();

    public static double GetMaxUiStallMs()
    {
        lock (_stallSync) return _maxUiStallMs;
    }

    public static (int Gen0, int Gen1, int Gen2, double AllocMbPerSec, double WorkingSetMb) GetMemoryAndGcSnapshot()
    {
        double elapsedSec = Math.Max(0.1, (Stopwatch.GetTimestamp() - _sessionStartTicks) / (double)Stopwatch.Frequency);
        long allocDelta = Math.Max(0, GC.GetTotalAllocatedBytes(false) - _sessionStartAllocBytes);
        double allocMbPerSec = (allocDelta / (1024.0 * 1024.0)) / elapsedSec;
        double wsMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
        return (
            Math.Max(0, GC.CollectionCount(0) - _baseGen0),
            Math.Max(0, GC.CollectionCount(1) - _baseGen1),
            Math.Max(0, GC.CollectionCount(2) - _baseGen2),
            allocMbPerSec,
            wsMb);
    }

    public static string ExportReportToLogs(
        int pageCount,
        int totalStrokes,
        int activeGpuBuckets,
        double gpuCacheScale,
        double estimatedGpuCacheMb,
        DisplayEnvironmentInfo? activeDisplay = null)
    {
        Directory.CreateDirectory(AppSettings.LogsDir);
        string path = Path.Combine(AppSettings.LogsDir, $"OhiBoard_perf_{DateTime.Now:yyyyMMdd_HHmmss}.md");

        var hw = SystemPerformanceProfiler.Current;
        var disp = activeDisplay ?? SystemPerformanceProfiler.ActiveDisplay;
        var mem = GetMemoryAndGcSnapshot();

        var sb = new StringBuilder(2048);
        sb.AppendLine($"# OhiBoard 性能基线报告 ({DateTime.Now:yyyy-MM-dd HH:mm:ss})");
        sb.AppendLine();
        sb.AppendLine($"- **版本**: `v{UpdateService.CurrentVersionString}`");
        sb.AppendLine($"- **CPU**: {hw.CpuName} ({hw.LogicalCores} 线程, RAM {hw.TotalRamGb:0.#} GB)");
        sb.AppendLine($"- **GPU**: {hw.PrimaryGpu.Name} (VRAM {hw.PrimaryGpu.DedicatedVramMb} MB)");
        sb.AppendLine($"- **当前屏幕**: {disp.ShortLabel} (单帧预算 {disp.FrameBudgetMs:0.00} ms)");
        sb.AppendLine($"- **当前画布**: {pageCount} 页 / {totalStrokes} 笔 / GPU分桶 {activeGpuBuckets} (缩放 {gpuCacheScale:0.00}x, 估算显存 ~{estimatedGpuCacheMb:0.0} MB)");
        sb.AppendLine($"- **内存与 GC**: 工作集 {mem.WorkingSetMb:0.0} MB · 分配速率 {mem.AllocMbPerSec:0.00} MB/s · Gen0={mem.Gen0} / Gen1={mem.Gen1} / Gen2={mem.Gen2}");
        sb.AppendLine($"- **最长 UI 阻塞**: {GetMaxUiStallMs():0.00} ms");
        sb.AppendLine();
        sb.AppendLine("| 指标 | 样本数 | 平均 (ms) | P50 (ms) | P95 (ms) | P99 (ms) | 最大 (ms) |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
        AppendRow(sb, "输入事件处理", _inputMs.Snapshot());
        AppendRow(sb, "实时笔迹绘制 (LiveFlush)", _liveFlushMs.Snapshot());
        AppendRow(sb, "笔迹提交 (Commit)", _commitMs.Snapshot());
        AppendRow(sb, "局部橡皮擦 (SpatialEraser)", _eraserMs.Snapshot());
        AppendRow(sb, "渲染帧时间 (FrameTime)", _frameTimeMs.Snapshot());
        AppendRow(sb, "自动保存 UI 阻塞", _autoSaveUiBlockMs.Snapshot());
        AppendRow(sb, "自动保存后台落盘", _autoSaveBgMs.Snapshot());
        AppendRow(sb, "展台画面呈现", _cameraPresentMs.Snapshot());

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    private static void AppendRow(StringBuilder sb, string label, MetricStats s)
    {
        if (s.Count == 0)
            sb.AppendLine($"| {label} | 0 | - | - | - | - | - |");
        else
            sb.AppendLine($"| {label} | {s.Count} | {s.AvgMs:0.00} | {s.P50Ms:0.00} | {s.P95Ms:0.00} | {s.P99Ms:0.00} | {s.MaxMs:0.00} |");
    }
}
