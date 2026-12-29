using System.Collections.Concurrent;
using System.IO;
using System.Text;
using OhiBoard.Models;

namespace OhiBoard.Services;

/// <summary>
/// Lock-free, zero-UI-blocking asynchronous debug logger for OhiBoard.
/// Priority #1 Rule (Writing Smoothness First):
/// - When disabled: single volatile bool check (0 allocations, 0ns overhead on ink hot path).
/// - When enabled: enqueues timestamped lines into a bounded ConcurrentQueue flushed in 250ms batches
///   on a BelowNormal-priority background thread into &lt;InstallRoot&gt;\data\logs\OhiBoard_debug_yyyyMMdd.log
///   so writing/touch/stylus threads NEVER block on disk I/O!
/// </summary>
public static class OhiBoardDebugLogger
{
    private const int MaxQueueDepth = 20000;
    private const long MaxSingleLogBytes = 20L * 1024 * 1024; // 20 MB soft rotation

    private static readonly ConcurrentQueue<string> Queue = new();
    private static readonly AutoResetEvent WakeSignal = new(false);
    private static readonly object InitLock = new();
    private static Thread? _writerThread;
    private static volatile bool _stopping;
    private static int _queuedCount;
    private static long _droppedCount;

    public static volatile bool Enabled;
    public static volatile bool LogInkEvents;
    public static volatile bool LogCameraEvents;

    public static string CurrentLogFilePath =>
        Path.Combine(AppSettings.LogsDir, $"OhiBoard_debug_{DateTime.Now:yyyyMMdd}.log");

    public static void Configure(AppSettings settings)
    {
        bool wasEnabled = Enabled;
        Enabled = settings.EnableDebugLogging;
        LogInkEvents = settings.DebugLogInkEvents;
        LogCameraEvents = settings.DebugLogCameraEvents;

        if (Enabled)
        {
            EnsureWriterStarted();
            if (!wasEnabled)
            {
                Log("SYSTEM", $"Debug logging ENABLED | DataRoot={AppSettings.UserDataRoot} | LogInk={LogInkEvents} | LogCam={LogCameraEvents} | PerfMode={settings.PerformanceMode}");
            }
        }
        else if (wasEnabled)
        {
            EnqueueDirect("SYSTEM", "Debug logging DISABLED by user.");
            WakeSignal.Set();
        }
    }

    public static void Log(string category, string message)
    {
        if (!Enabled) return;
        EnqueueDirect(category, message);
    }

    public static void LogInk(string message)
    {
        if (!Enabled || !LogInkEvents) return;
        EnqueueDirect("INK", message);
    }

    public static void LogCamera(string message)
    {
        if (!Enabled || !LogCameraEvents) return;
        EnqueueDirect("CAMERA", message);
    }

    public static void LogError(string category, string message, Exception? ex = null)
    {
        if (!Enabled) return;
        string full = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        EnqueueDirect("ERR/" + category, full);
    }

    public static int ClearAllLogs()
    {
        int deleted = 0;
        try
        {
            string dir = AppSettings.LogsDir;
            if (!Directory.Exists(dir)) return 0;
            foreach (string f in Directory.GetFiles(dir, "*.log"))
            {
                try { File.Delete(f); deleted++; } catch { }
            }
        }
        catch { }
        return deleted;
    }

    public static void FlushAndStop()
    {
        _stopping = true;
        WakeSignal.Set();
        try { _writerThread?.Join(600); } catch { }
    }

    private static void EnqueueDirect(string category, string message)
    {
        EnsureWriterStarted();
        if (Volatile.Read(ref _queuedCount) >= MaxQueueDepth)
        {
            Interlocked.Increment(ref _droppedCount);
            return;
        }
        string line = $"[{DateTime.Now:HH:mm:ss.fff}] [{category}] {message}";
        Queue.Enqueue(line);
        if (Interlocked.Increment(ref _queuedCount) >= 32)
        {
            WakeSignal.Set();
        }
    }

    private static void EnsureWriterStarted()
    {
        if (_writerThread != null && _writerThread.IsAlive) return;
        lock (InitLock)
        {
            if (_writerThread != null && _writerThread.IsAlive) return;
            _stopping = false;
            _writerThread = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "OhiBoard-AsyncDebugLogger",
                Priority = ThreadPriority.BelowNormal
            };
            _writerThread.Start();
        }
    }

    private static void WriterLoop()
    {
        var sb = new StringBuilder(8192);
        while (true)
        {
            WakeSignal.WaitOne(250);
            sb.Clear();

            int batch = 0;
            while (batch < 2048 && Queue.TryDequeue(out string? line))
            {
                Interlocked.Decrement(ref _queuedCount);
                sb.AppendLine(line);
                batch++;
            }

            long dropped = Interlocked.Exchange(ref _droppedCount, 0);
            if (dropped > 0)
            {
                sb.AppendLine($"[{DateTime.Now:HH:mm:ss.fff}] [LOGGER] Dropped {dropped} overflow lines to protect writing smoothness.");
            }

            if (sb.Length > 0)
            {
                try
                {
                    string path = CurrentLogFilePath;
                    if (File.Exists(path) && new FileInfo(path).Length > MaxSingleLogBytes)
                    {
                        string bak = path + ".old";
                        try { if (File.Exists(bak)) File.Delete(bak); File.Move(path, bak); } catch { }
                    }
                    File.AppendAllText(path, sb.ToString(), Encoding.UTF8);
                }
                catch { }
            }

            if (_stopping && Queue.IsEmpty) break;
        }
    }
}
