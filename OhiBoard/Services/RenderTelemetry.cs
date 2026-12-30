using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace OhiBoard.Services;

public enum RenderTelemetryKind : byte
{
    InputMove = 1,
    LiveFlush = 2,
    StrokeCommit = 3,
    D2DPresent = 4,
    FullRebuild = 5,
    ProgressiveSlice = 6,
    PanOrZoom = 7,
    EraseStep = 8,
    FrameTick = 9,
    GpuTimestamp = 10
}

public struct RenderTelemetryEvent
{
    public long TimestampTicks;
    public RenderTelemetryKind Kind;
    public int InputId;
    public int StrokeId;
    public int FrameId;
    public double InputQueueMs;
    public double FilterAlgoMs;
    public double GeomUpdateMs;
    public double CommitMs;
    public double GpuLockWaitMs;
    public double EndDrawMs;
    public double CopyMs;
    public double FlushMs;
    public double D3DImageLockMs;
    public double PresentMs;
    public double DisplayIntervalMs;
    public double GpuWorkMs;
    public int DrawnStrokes;
    public long UpdatedPixels;
    public int InputBacklog;

    public static RenderTelemetryEvent Create(RenderTelemetryKind kind, int inputId = 0, int strokeId = 0, int frameId = 0) => new()
    {
        TimestampTicks = Stopwatch.GetTimestamp(),
        Kind = kind,
        InputId = inputId,
        StrokeId = strokeId,
        FrameId = frameId,
        InputQueueMs = double.NaN,
        FilterAlgoMs = double.NaN,
        GeomUpdateMs = double.NaN,
        CommitMs = double.NaN,
        GpuLockWaitMs = double.NaN,
        EndDrawMs = double.NaN,
        CopyMs = double.NaN,
        FlushMs = double.NaN,
        D3DImageLockMs = double.NaN,
        PresentMs = double.NaN,
        DisplayIntervalMs = double.NaN,
        GpuWorkMs = double.NaN
    };
}

public sealed record RenderTelemetrySummary(
    int RecordedEvents,
    long FullRebuildCount,
    long CancelledRebuildCount,
    long PresentCount,
    long DrawnStrokeTotal,
    long UpdatedPixelAreaTotal,
    int MaxSubmitsPerFrame,
    int MaxInputBacklog,
    double GpuLockWaitP50Ms,
    double GpuLockWaitP95Ms,
    double EndDrawP50Ms,
    double EndDrawP95Ms,
    double CopyP50Ms,
    double CopyP95Ms,
    double FlushP50Ms,
    double FlushP95Ms,
    double D3DImageLockP50Ms,
    double D3DImageLockP95Ms,
    double PresentP50Ms,
    double PresentP95Ms,
    double GpuWorkP50Ms,
    double GpuWorkP95Ms);

/// <summary>
/// Phase 0 zero-overhead-when-disabled correlated telemetry ring buffer.
/// When Enabled == false: single volatile bool check, 0 allocations, 0 disk I/O.
/// When Enabled == true: pre-allocated struct ring buffer, exported after run.
/// </summary>
public static class RenderTelemetry
{
    private const int DefaultCapacity = 32768;
    private static readonly double InvFreqMs = 1000.0 / Stopwatch.Frequency;

    public static volatile bool Enabled;

    private static readonly object _sync = new();
    private static RenderTelemetryEvent[] _ring = new RenderTelemetryEvent[DefaultCapacity];
    private static int _writeIdx;
    private static int _count;

    private static int _nextInputId;
    private static int _nextStrokeId;
    private static int _nextFrameId;

    private static long _fullRebuildCount;
    private static long _cancelledRebuildCount;
    private static long _presentCount;
    private static long _drawnStrokeTotal;
    private static long _updatedPixelAreaTotal;
    private static int _submitsInCurrentFrame;
    private static int _maxSubmitsPerFrame;
    private static int _maxInputBacklog;

    public static double TicksToMs(long deltaTicks) => deltaTicks * InvFreqMs;

    public static int NextInputId() => Interlocked.Increment(ref _nextInputId);
    public static int NextStrokeId() => Interlocked.Increment(ref _nextStrokeId);
    public static int NextFrameId() => Interlocked.Increment(ref _nextFrameId);
    public static int CurrentFrameId => Volatile.Read(ref _nextFrameId);

    public static long FullRebuildCount => Interlocked.Read(ref _fullRebuildCount);
    public static long CancelledRebuildCount => Interlocked.Read(ref _cancelledRebuildCount);
    public static long PresentCount => Interlocked.Read(ref _presentCount);
    public static long DrawnStrokeTotal => Interlocked.Read(ref _drawnStrokeTotal);
    public static long UpdatedPixelAreaTotal => Interlocked.Read(ref _updatedPixelAreaTotal);

    public static void Reset(int capacity = DefaultCapacity)
    {
        lock (_sync)
        {
            if (_ring.Length != capacity && capacity >= 1024)
            {
                _ring = new RenderTelemetryEvent[capacity];
            }
            _writeIdx = 0;
            _count = 0;
            _submitsInCurrentFrame = 0;
            _maxSubmitsPerFrame = 0;
            _maxInputBacklog = 0;
        }
        Interlocked.Exchange(ref _nextInputId, 0);
        Interlocked.Exchange(ref _nextStrokeId, 0);
        Interlocked.Exchange(ref _nextFrameId, 0);
        Interlocked.Exchange(ref _fullRebuildCount, 0);
        Interlocked.Exchange(ref _cancelledRebuildCount, 0);
        Interlocked.Exchange(ref _presentCount, 0);
        Interlocked.Exchange(ref _drawnStrokeTotal, 0);
        Interlocked.Exchange(ref _updatedPixelAreaTotal, 0);
    }

    public static void SetEnabled(bool enabled, bool resetOnEnable = false)
    {
        if (enabled && resetOnEnable) Reset();
        Enabled = enabled;
    }

    public static void Record(in RenderTelemetryEvent ev)
    {
        if (!Enabled) return;
        lock (_sync)
        {
            _ring[_writeIdx] = ev;
            _writeIdx = (_writeIdx + 1) % _ring.Length;
            if (_count < _ring.Length) _count++;
            if (ev.InputBacklog > _maxInputBacklog) _maxInputBacklog = ev.InputBacklog;
        }
        if (ev.DrawnStrokes > 0) Interlocked.Add(ref _drawnStrokeTotal, ev.DrawnStrokes);
        if (ev.UpdatedPixels > 0) Interlocked.Add(ref _updatedPixelAreaTotal, ev.UpdatedPixels);
    }

    public static void NotifyFullRebuild(int drawnStrokes = 0, long updatedPixels = 0)
    {
        Interlocked.Increment(ref _fullRebuildCount);
        if (!Enabled) return;
        var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.FullRebuild, frameId: CurrentFrameId);
        ev.DrawnStrokes = drawnStrokes;
        ev.UpdatedPixels = updatedPixels;
        Record(in ev);
    }

    public static void NotifyRebuildCancelled()
    {
        Interlocked.Increment(ref _cancelledRebuildCount);
    }

    public static void NotifySubmit()
    {
        Interlocked.Increment(ref _presentCount);
        if (!Enabled) return;
        lock (_sync)
        {
            _submitsInCurrentFrame++;
            if (_submitsInCurrentFrame > _maxSubmitsPerFrame) _maxSubmitsPerFrame = _submitsInCurrentFrame;
        }
    }

    public static void NotifyDisplayFrame(double intervalMs)
    {
        int fid = NextFrameId();
        if (!Enabled) return;
        lock (_sync)
        {
            _submitsInCurrentFrame = 0;
        }
        var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.FrameTick, frameId: fid);
        ev.DisplayIntervalMs = intervalMs;
        Record(in ev);
    }

    public static RenderTelemetryEvent[] SnapshotEvents()
    {
        lock (_sync)
        {
            var result = new RenderTelemetryEvent[_count];
            if (_count == 0) return result;
            int start = _count == _ring.Length ? _writeIdx : 0;
            for (int i = 0; i < _count; i++)
            {
                result[i] = _ring[(start + i) % _ring.Length];
            }
            return result;
        }
    }

    public static RenderTelemetrySummary BuildSummary()
    {
        var events = SnapshotEvents();
        var lockWaits = new List<double>();
        var endDraws = new List<double>();
        var copies = new List<double>();
        var flushes = new List<double>();
        var d3dLocks = new List<double>();
        var presents = new List<double>();
        var gpuWorks = new List<double>();

        for (int i = 0; i < events.Length; i++)
        {
            ref readonly var e = ref events[i];
            if (!double.IsNaN(e.GpuLockWaitMs)) lockWaits.Add(e.GpuLockWaitMs);
            if (!double.IsNaN(e.EndDrawMs)) endDraws.Add(e.EndDrawMs);
            if (!double.IsNaN(e.CopyMs)) copies.Add(e.CopyMs);
            if (!double.IsNaN(e.FlushMs)) flushes.Add(e.FlushMs);
            if (!double.IsNaN(e.D3DImageLockMs)) d3dLocks.Add(e.D3DImageLockMs);
            if (!double.IsNaN(e.PresentMs)) presents.Add(e.PresentMs);
            if (!double.IsNaN(e.GpuWorkMs)) gpuWorks.Add(e.GpuWorkMs);
        }

        int maxSub, maxBack;
        lock (_sync)
        {
            maxSub = _maxSubmitsPerFrame;
            maxBack = _maxInputBacklog;
        }

        return new RenderTelemetrySummary(
            RecordedEvents: events.Length,
            FullRebuildCount: FullRebuildCount,
            CancelledRebuildCount: CancelledRebuildCount,
            PresentCount: PresentCount,
            DrawnStrokeTotal: DrawnStrokeTotal,
            UpdatedPixelAreaTotal: UpdatedPixelAreaTotal,
            MaxSubmitsPerFrame: maxSub,
            MaxInputBacklog: maxBack,
            GpuLockWaitP50Ms: Percentile(lockWaits, 0.50),
            GpuLockWaitP95Ms: Percentile(lockWaits, 0.95),
            EndDrawP50Ms: Percentile(endDraws, 0.50),
            EndDrawP95Ms: Percentile(endDraws, 0.95),
            CopyP50Ms: Percentile(copies, 0.50),
            CopyP95Ms: Percentile(copies, 0.95),
            FlushP50Ms: Percentile(flushes, 0.50),
            FlushP95Ms: Percentile(flushes, 0.95),
            D3DImageLockP50Ms: Percentile(d3dLocks, 0.50),
            D3DImageLockP95Ms: Percentile(d3dLocks, 0.95),
            PresentP50Ms: Percentile(presents, 0.50),
            PresentP95Ms: Percentile(presents, 0.95),
            GpuWorkP50Ms: Percentile(gpuWorks, 0.50),
            GpuWorkP95Ms: Percentile(gpuWorks, 0.95));
    }

    public static void ExportCsv(string path)
    {
        var events = SnapshotEvents();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var sb = new StringBuilder(Math.Max(1024, events.Length * 96));
        sb.AppendLine("t_ms,kind,input_id,stroke_id,frame_id,input_queue_ms,filter_algo_ms,geom_update_ms,commit_ms,gpu_lock_wait_ms,end_draw_ms,copy_ms,flush_ms,d3dimage_lock_ms,present_ms,display_interval_ms,gpu_work_ms,drawn_strokes,updated_pixels,input_backlog");
        long t0 = events.Length > 0 ? events[0].TimestampTicks : 0;
        var inv = CultureInfo.InvariantCulture;
        static string Fmt(double v) => double.IsNaN(v) ? "" : v.ToString("0.000", CultureInfo.InvariantCulture);

        for (int i = 0; i < events.Length; i++)
        {
            ref readonly var e = ref events[i];
            double tMs = (e.TimestampTicks - t0) * InvFreqMs;
            sb.Append(tMs.ToString("0.000", inv)).Append(',')
              .Append(e.Kind).Append(',')
              .Append(e.InputId).Append(',')
              .Append(e.StrokeId).Append(',')
              .Append(e.FrameId).Append(',')
              .Append(Fmt(e.InputQueueMs)).Append(',')
              .Append(Fmt(e.FilterAlgoMs)).Append(',')
              .Append(Fmt(e.GeomUpdateMs)).Append(',')
              .Append(Fmt(e.CommitMs)).Append(',')
              .Append(Fmt(e.GpuLockWaitMs)).Append(',')
              .Append(Fmt(e.EndDrawMs)).Append(',')
              .Append(Fmt(e.CopyMs)).Append(',')
              .Append(Fmt(e.FlushMs)).Append(',')
              .Append(Fmt(e.D3DImageLockMs)).Append(',')
              .Append(Fmt(e.PresentMs)).Append(',')
              .Append(Fmt(e.DisplayIntervalMs)).Append(',')
              .Append(Fmt(e.GpuWorkMs)).Append(',')
              .Append(e.DrawnStrokes).Append(',')
              .Append(e.UpdatedPixels).Append(',')
              .Append(e.InputBacklog).AppendLine();
        }
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static double Percentile(List<double> list, double p)
    {
        if (list.Count == 0) return double.NaN;
        list.Sort();
        return list[Math.Clamp((int)(list.Count * p), 0, list.Count - 1)];
    }
}
