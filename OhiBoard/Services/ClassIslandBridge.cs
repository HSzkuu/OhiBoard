using System.Diagnostics;
using ClassIsland.Shared.Enums;
using ClassIsland.Shared.IPC;
using ClassIsland.Shared.IPC.Abstractions.Services;
using dotnetCampus.Ipc.CompilerServices.GeneratedProxies;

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
/// Real-time non-blocking IPC bridge to ClassIsland (named pipe ClassIsland.IPC.v2.Server -> IPublicLessonsService).
/// Auto-connects when ClassIsland is running, auto-reconnects if ClassIsland restarts, zero UI blocking.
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

    private static bool IsClassIslandProcessRunning()
    {
        try
        {
            return Process.GetProcessesByName("ClassIsland").Length > 0 ||
                   Process.GetProcessesByName("ClassIsland.Desktop").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        IpcClient? client = null;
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
                        client = null;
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
                    client = null;
                }

                if (!connected || client == null || lessons == null)
                {
                    if (!IsClassIslandProcessRunning())
                    {
                        Publish(new ClassIslandSnapshot(false, "等待 ClassIsland 启动...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                        await Task.Delay(5000, ct);
                        continue;
                    }

                    Publish(new ClassIslandSnapshot(false, "正在连接 ClassIsland IPC...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));

                    var newClient = new IpcClient();
                    var connectTask = ConnectWithFallbackAsync(newClient, ct);
                    var peer = await connectTask;
                    if (peer == null)
                    {
                        Publish(new ClassIslandSnapshot(false, "连接 ClassIsland 超时，稍后重试...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                        await Task.Delay(3000, ct);
                        continue;
                    }

                    client = newClient;
                    lessons = client.Provider.CreateIpcProxy<IPublicLessonsService>(peer);
                    connected = true;
                    consecutiveFailures = 0;
                }

                // Poll live schedule state over local named pipe (<1ms)
                var snap = ReadSnapshotFromProxy(lessons);
                if (snap != null)
                {
                    consecutiveFailures = 0;
                    Publish(snap);
                }
                else
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 3)
                    {
                        connected = false;
                        lessons = null;
                        client = null;
                        Publish(new ClassIslandSnapshot(false, "ClassIsland 连接已断开，自动重连中...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                    }
                }

                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                connected = false;
                lessons = null;
                client = null;
                Publish(new ClassIslandSnapshot(false, "等待 ClassIsland 连接...", TimeState.None, "", "", "", TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero));
                try { await Task.Delay(3000, ct); } catch { break; }
            }
        }
    }

    private static async Task<dotnetCampus.Ipc.Pipes.PeerProxy?> ConnectWithFallbackAsync(IpcClient client, CancellationToken ct)
    {
        // Primary: official ClassIsland 2.0 / 2.1 (and 1.7+) IPC pipe "ClassIsland.IPC.v2.Server"
        try
        {
            var connectTask = client.Connect();
            var done = await Task.WhenAny(connectTask, Task.Delay(2500, ct));
            if (done == connectTask)
            {
                await connectTask;
                if (client.PeerProxy != null) return client.PeerProxy;
            }
        }
        catch { }

        // Fallback: legacy ClassIsland 1.x pipe name "ClassIsland.IPC.Server"
        try
        {
            var legacyTask = client.Provider.GetAndConnectToPeerAsync("ClassIsland.IPC.Server");
            var done = await Task.WhenAny(legacyTask, Task.Delay(1500, ct));
            if (done == legacyTask)
            {
                return await legacyTask;
            }
        }
        catch { }

        return null;
    }

    private static ClassIslandSnapshot? ReadSnapshotFromProxy(IPublicLessonsService svc)
    {
        try
        {
            // Do NOT call Process.GetProcessesByName() every second (kernel snapshot causes periodic micro-hitches during writing!)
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
        catch
        {
            return null;
        }
    }

    private void Publish(ClassIslandSnapshot snap)
    {
        Latest = snap;
        SnapshotUpdated?.Invoke(snap);
    }
}
