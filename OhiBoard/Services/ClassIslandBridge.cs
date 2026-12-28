using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.IPC;
using ClassIsland.Shared.IPC.Abstractions.Services;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;
using dotnetCampus.Ipc.Pipes;

namespace OhiBoard.Services;

public sealed record ClassIslandSnapshot(
    bool IsConnected,
    string ConnectionText,
    TimeState State,
    string CurrentSubjectName,
    string CurrentTeacherName,
    string NextSubjectName,
    TimeSpan LeftTime,
    TimeSpan CurrentStart,
    TimeSpan CurrentEnd,
    TimeSpan NextStart,
    TimeSpan NextEnd);

/// <summary>
/// Real-time non-blocking IPC bridge to vanilla &amp; custom ClassIsland 2.x (and 1.x fallback).
/// Uses direct IpcProvider (avoiding JsonIpcDirectRoutedProvider handshake deadlocks) with strict per-call timeouts,
/// named-pipe auto-discovery, and zero UI thread blocking.
/// </summary>
public sealed class ClassIslandBridge : IDisposable
{
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private volatile bool _enabled = true;
    private volatile bool _reconnectRequested;

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public ClassIslandSnapshot Latest { get; private set; } = new(
        false, "未连接 ClassIsland", TimeState.None, "", "", "", TimeSpan.Zero,
        TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    public event Action<ClassIslandSnapshot>? SnapshotUpdated;

    public void Start()
    {
        if (_workerTask != null && !_workerTask.IsCompleted) return;
        _cts = new CancellationTokenSource();
        _workerTask = Task.Run(() => WorkerLoopAsync(_cts.Token));
    }

    public void ForceReconnect()
    {
        _reconnectRequested = true;
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _workerTask?.Wait(800); } catch { }
        _cts?.Dispose();
        _cts = null;
        _workerTask = null;
    }

    public void Dispose() => Stop();

    private static bool IsRunningElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    private static string? FindAvailablePipeName()
    {
        try
        {
            // Direct named-pipe probe works even if ClassIsland executable was renamed!
            string[] pipes = Directory.GetFiles(@"\\.\pipe\", "ClassIsland.IPC.*");
            foreach (string p in pipes)
            {
                if (p.EndsWith(IpcClient.PipeName, StringComparison.OrdinalIgnoreCase))
                    return IpcClient.PipeName;
            }
            foreach (string p in pipes)
            {
                if (p.EndsWith("ClassIsland.IPC.Server", StringComparison.OrdinalIgnoreCase))
                    return "ClassIsland.IPC.Server";
            }
        }
        catch { }

        // Secondary fallback: process check
        try
        {
            if (Process.GetProcessesByName("ClassIsland").Length > 0 ||
                Process.GetProcessesByName("ClassIsland.Desktop").Length > 0)
            {
                return IpcClient.PipeName;
            }
        }
        catch { }

        return null;
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        IpcProvider? provider = null;
        IPublicLessonsService? lessons = null;
        bool connected = false;
        int consecutiveFailures = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_enabled)
                {
                    if (connected)
                    {
                        connected = false;
                        lessons = null;
                        provider = null;
                        Publish(new ClassIslandSnapshot(false, "已关闭互联", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                    }
                    await Task.Delay(1200, ct);
                    continue;
                }

                if (_reconnectRequested)
                {
                    _reconnectRequested = false;
                    connected = false;
                    lessons = null;
                    provider = null;
                }

                if (!connected || provider == null || lessons == null)
                {
                    string? targetPipe = FindAvailablePipeName();
                    if (string.IsNullOrEmpty(targetPipe))
                    {
                        Publish(new ClassIslandSnapshot(false, "等待 ClassIsland 启动...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                        await Task.Delay(3500, ct);
                        continue;
                    }

                    Publish(new ClassIslandSnapshot(false, "正在连接 ClassIsland IPC...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

                    string localName = "OhiBoard.IPC." + Guid.NewGuid().ToString("N")[..8];
                    var newProvider = new IpcProvider(localName);
                    newProvider.StartServer();

                    var connectTask = newProvider.GetAndConnectToPeerAsync(targetPipe);
                    var done = await Task.WhenAny(connectTask, Task.Delay(3000, ct));
                    if (done != connectTask)
                    {
                        string hint = IsRunningElevated()
                            ? "连接超时（当前为管理员权限，请用普通权限重启 OhiBoard）"
                            : "连接 ClassIsland 超时，稍后重试...";
                        Publish(new ClassIslandSnapshot(false, hint, TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                        await Task.Delay(3000, ct);
                        continue;
                    }

                    var peer = await connectTask;
                    if (peer == null)
                    {
                        await Task.Delay(3000, ct);
                        continue;
                    }

                    provider = newProvider;
                    lessons = provider.CreateIpcProxy<IPublicLessonsService>(peer);
                    connected = true;
                    consecutiveFailures = 0;
                }

                // Poll live schedule state over local named pipe with strict 2.5s timeout guard
                var readTask = Task.Run(() => ReadSnapshotFromProxy(lessons), ct);
                var readDone = await Task.WhenAny(readTask, Task.Delay(2500, ct));
                ClassIslandSnapshot? snap = (readDone == readTask) ? await readTask : null;

                if (snap != null)
                {
                    consecutiveFailures = 0;
                    Publish(snap);
                }
                else
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 2)
                    {
                        connected = false;
                        lessons = null;
                        provider = null;
                        string hint = IsRunningElevated()
                            ? "IPC 响应超时（OhiBoard 以管理员运行，请关闭后双击桌面图标重开）"
                            : "ClassIsland 连接已断开，自动重连中...";
                        Publish(new ClassIslandSnapshot(false, hint, TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                    }
                }

                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogIpcError(ex);
                connected = false;
                lessons = null;
                provider = null;
                Publish(new ClassIslandSnapshot(false, $"等待 ClassIsland 连接 ({ex.GetType().Name})...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }
    }

    private static ClassIslandSnapshot? ReadSnapshotFromProxy(IPublicLessonsService svc)
    {
        try
        {
            bool loaded = svc.IsClassPlanLoaded;
            TimeState state = svc.CurrentState;

            string curSub = "";
            string curTeacher = "";
            string nextSub = "";
            TimeSpan left = TimeSpan.Zero;
            TimeSpan curStart = TimeSpan.Zero, curEnd = TimeSpan.Zero;
            TimeSpan nextStart = TimeSpan.Zero, nextEnd = TimeSpan.Zero;

            if (loaded)
            {
                var sub = svc.CurrentSubject;
                if (sub != null && !string.IsNullOrWhiteSpace(sub.Name) && sub.Name != "???")
                {
                    curSub = sub.Name;
                    curTeacher = sub.TeacherName ?? "";
                }

                var curItem = svc.CurrentTimeLayoutItem;
                if (curItem != null)
                {
                    curStart = curItem.StartTime;
                    curEnd = curItem.EndTime;
                    if (state == TimeState.Breaking && string.IsNullOrWhiteSpace(curSub))
                    {
                        curSub = curItem.BreakNameText;
                    }
                }

                var nextSubObj = svc.NextClassSubject;
                if (nextSubObj != null && !string.IsNullOrWhiteSpace(nextSubObj.Name) && nextSubObj.Name != "???")
                {
                    nextSub = nextSubObj.Name;
                }

                var nextItem = svc.NextClassTimeLayoutItem;
                if (nextItem != null)
                {
                    nextStart = nextItem.StartTime;
                    nextEnd = nextItem.EndTime;
                }

                left = state == TimeState.OnClass
                    ? svc.OnBreakingTimeLeftTime
                    : svc.OnClassLeftTime;

                // Fallback countdown calculation from layout timestamps if ClassIsland timer left-time is zero
                if (left <= TimeSpan.Zero)
                {
                    TimeSpan nowTod = DateTime.Now.TimeOfDay;
                    if (state == TimeState.OnClass && curEnd > nowTod)
                        left = curEnd - nowTod;
                    else if (state is TimeState.Breaking or TimeState.PrepareOnClass && nextStart > nowTod)
                        left = nextStart - nowTod;
                }
            }

            return new ClassIslandSnapshot(
                true,
                loaded ? "已连接 ClassIsland IPC" : "已连接 ClassIsland（今日无课表）",
                state,
                curSub,
                curTeacher,
                nextSub,
                left < TimeSpan.Zero ? TimeSpan.Zero : left,
                curStart,
                curEnd,
                nextStart,
                nextEnd);
        }
        catch (Exception ex)
        {
            LogIpcError(ex);
            return null;
        }
    }

    private static void LogIpcError(Exception ex)
    {
        try
        {
            string path = Path.Combine(Models.AppSettings.LogsDir, "classisland_ipc.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
    }

    private void Publish(ClassIslandSnapshot snap)
    {
        Latest = snap;
        SnapshotUpdated?.Invoke(snap);
    }
}
