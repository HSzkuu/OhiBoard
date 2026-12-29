using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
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
    TimeSpan NextEnd,
    double TimeOffsetSeconds = 0.0);

/// <summary>
/// Ultra-reliable tri-layer ClassIsland bridge:
/// 1. Primary: Local WebSocket (ws://127.0.0.1:41952/ws) from OhiBoard.ClassIslandPlugin -> instant push, immune to Admin/User pipe blocks!
/// 2. Secondary: Local HTTP JSON (http://127.0.0.1:41952/api/status) fallback if WS is interrupted.
/// 3. Tertiary: Direct IpcProvider (ClassIsland.IPC.v2.Server / v1 fallback) when running pure vanilla ClassIsland without the plugin!
/// </summary>
public sealed class ClassIslandBridge : IDisposable
{
    private const int DefaultBridgePort = 41952;
    public int PreferredPort { get; set; } = DefaultBridgePort;

    private static readonly HttpClient SharedHttp = new()
    {
        Timeout = TimeSpan.FromSeconds(2.5)
    };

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

    private int DiscoverBridgePort()
    {
        if (PreferredPort >= 1024 && PreferredPort <= 65535 && PreferredPort != DefaultBridgePort)
        {
            return PreferredPort;
        }
        try
        {
            string[] portFiles =
            [
                Path.Combine(Models.AppSettings.ConfigDir, "bridge_port.txt"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhiBoard", "config", "bridge_port.txt")
            ];
            foreach (string portFile in portFiles.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (File.Exists(portFile) && int.TryParse(File.ReadAllText(portFile).Trim(), out int p) && p >= 1024 && p <= 65535)
                {
                    return p;
                }
            }
        }
        catch { }
        return PreferredPort >= 1024 && PreferredPort <= 65535 ? PreferredPort : DefaultBridgePort;
    }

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
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!_enabled)
                {
                    if (Latest.IsConnected || Latest.ConnectionText != "已关闭互联")
                    {
                        Publish(Disconnected("已关闭互联"));
                    }
                    await Task.Delay(1200, ct);
                    continue;
                }

                _reconnectRequested = false;

                // ---------------------------------------------------------
                // LAYER 1: Local WebSocket push (OhiBoard.ClassIslandPlugin)
                // ---------------------------------------------------------
                int port = DiscoverBridgePort();
                if (await TryRunWebSocketSessionAsync(port, ct))
                {
                    if (_reconnectRequested) continue;
                    Publish(Disconnected("WebSocket 连接已断开，自动重连中..."));
                    await Task.Delay(1000, ct);
                    continue;
                }

                // ---------------------------------------------------------
                // LAYER 2: Local HTTP JSON polling (OhiBoard.ClassIslandPlugin)
                // ---------------------------------------------------------
                var httpSnap = await TryFetchHttpSnapshotAsync(port, ct);
                if (httpSnap != null)
                {
                    Publish(httpSnap);
                    await RunHttpPollSessionAsync(port, ct);
                    continue;
                }

                // ---------------------------------------------------------
                // LAYER 3: Direct IpcProvider fallback (Vanilla ClassIsland without plugin)
                // ---------------------------------------------------------
                string? targetPipe = FindAvailablePipeName();
                if (!string.IsNullOrEmpty(targetPipe))
                {
                    await RunIpcSessionAsync(targetPipe, port, ct);
                    continue;
                }

                Publish(Disconnected("等待 ClassIsland 启动..."));
                await Task.Delay(2500, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogBridgeError(ex);
                Publish(Disconnected("等待 ClassIsland 连接..."));
                try { await Task.Delay(2500, ct); } catch { break; }
            }
        }
    }

    private async Task<bool> TryRunWebSocketSessionAsync(int port, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        try
        {
            using var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connCts.CancelAfter(1200);
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), connCts.Token);
        }
        catch
        {
            return false;
        }

        byte[] buffer = new byte[4096];
        using var ms = new MemoryStream(4096);

        while (!ct.IsCancellationRequested && !_reconnectRequested && ws.State == WebSocketState.Open && _enabled)
        {
            ms.SetLength(0);
            WebSocketReceiveResult res;
            try
            {
                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recvCts.CancelAfter(4500);
                do
                {
                    res = await ws.ReceiveAsync(buffer, recvCts.Token);
                    if (res.MessageType == WebSocketMessageType.Close) return true;
                    if (res.Count > 0) ms.Write(buffer, 0, res.Count);
                }
                while (!res.EndOfMessage);
            }
            catch
            {
                return true;
            }

            if (res.MessageType == WebSocketMessageType.Text && ms.Length > 0)
            {
                string json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                var snap = ParseJsonSnapshot(json, $"WebSocket :{port}");
                if (snap != null) Publish(snap);
            }
        }

        try
        {
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch { }
        return true;
    }

    private async Task RunHttpPollSessionAsync(int port, CancellationToken ct)
    {
        int failures = 0;
        int ticks = 0;
        while (!ct.IsCancellationRequested && !_reconnectRequested && _enabled)
        {
            await Task.Delay(1000, ct);
            ticks++;

            // Periodically upgrade back to WebSocket if available
            if (ticks >= 10) return;

            var snap = await TryFetchHttpSnapshotAsync(port, ct);
            if (snap != null)
            {
                failures = 0;
                Publish(snap);
            }
            else
            {
                failures++;
                if (failures >= 2) return;
            }
        }
    }

    private static async Task<ClassIslandSnapshot?> TryFetchHttpSnapshotAsync(int port, CancellationToken ct)
    {
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(1200);
            string json = await SharedHttp.GetStringAsync($"http://127.0.0.1:{port}/api/status", reqCts.Token);
            return ParseJsonSnapshot(json, $"HTTP :{port}");
        }
        catch
        {
            return null;
        }
    }

    private static ClassIslandSnapshot? ParseJsonSnapshot(string json, string transportTag)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("ok", out var okProp) && !okProp.GetBoolean()) return null;

            bool loaded = root.TryGetProperty("isClassPlanLoaded", out var lProp) && lProp.GetBoolean();
            int stateInt = root.TryGetProperty("state", out var sProp) ? sProp.GetInt32() : 0;
            TimeState state = Enum.IsDefined(typeof(TimeState), stateInt) ? (TimeState)stateInt : TimeState.None;

            string curSub = root.TryGetProperty("currentSubject", out var cs) ? (cs.GetString() ?? "") : "";
            string curTeacher = root.TryGetProperty("currentTeacher", out var ctch) ? (ctch.GetString() ?? "") : "";
            string nextSub = root.TryGetProperty("nextSubject", out var ns) ? (ns.GetString() ?? "") : "";
            int leftSec = root.TryGetProperty("leftSeconds", out var ls) ? Math.Max(0, ls.GetInt32()) : 0;

            TimeSpan.TryParse(root.TryGetProperty("currentStart", out var cStart) ? cStart.GetString() : null, out TimeSpan curStart);
            TimeSpan.TryParse(root.TryGetProperty("currentEnd", out var cEnd) ? cEnd.GetString() : null, out TimeSpan curEnd);
            TimeSpan.TryParse(root.TryGetProperty("nextStart", out var nStart) ? nStart.GetString() : null, out TimeSpan nextStart);
            TimeSpan.TryParse(root.TryGetProperty("nextEnd", out var nEnd) ? nEnd.GetString() : null, out TimeSpan nextEnd);

            double timeOffsetSec = 0.0;
            if (root.TryGetProperty("timeOffsetSeconds", out var offProp) && offProp.TryGetDouble(out double parsedOff))
            {
                timeOffsetSec = Math.Clamp(parsedOff, -43200.0, 43200.0);
            }

            string statusText = loaded
                ? $"已连接 ClassIsland ({transportTag})"
                : $"已连接 ClassIsland ({transportTag} · 今日无课表)";

            return new ClassIslandSnapshot(
                true,
                statusText,
                state,
                curSub,
                curTeacher,
                nextSub,
                TimeSpan.FromSeconds(leftSec),
                curStart,
                curEnd,
                nextStart,
                nextEnd,
                timeOffsetSec);
        }
        catch
        {
            return null;
        }
    }

    private async Task RunIpcSessionAsync(string targetPipe, int wsPort, CancellationToken ct)
    {
        Publish(Disconnected("正在连接 ClassIsland IPC..."));

        string localName = "OhiBoard.IPC." + Guid.NewGuid().ToString("N")[..8];
        var provider = new IpcProvider(localName);
        provider.StartServer();

        var connectTask = provider.GetAndConnectToPeerAsync(targetPipe);
        var done = await Task.WhenAny(connectTask, Task.Delay(2500, ct));
        if (done != connectTask)
        {
            string hint = IsRunningElevated()
                ? "连接失败（请安装 OhiBoard 插件启用 WS/HTTP，或勿以管理员运行）"
                : "连接 ClassIsland 超时，稍后重试...";
            Publish(Disconnected(hint));
            await Task.Delay(2500, ct);
            return;
        }

        var peer = await connectTask;
        if (peer == null)
        {
            await Task.Delay(2500, ct);
            return;
        }

        var lessons = provider.CreateIpcProxy<IPublicLessonsService>(peer);
        int failures = 0;
        int ticks = 0;

        while (!ct.IsCancellationRequested && !_reconnectRequested && _enabled)
        {
            var readTask = Task.Run(() => ReadSnapshotFromProxy(lessons), ct);
            var readDone = await Task.WhenAny(readTask, Task.Delay(2500, ct));
            ClassIslandSnapshot? snap = (readDone == readTask) ? await readTask : null;

            if (snap != null)
            {
                failures = 0;
                Publish(snap);
            }
            else
            {
                failures++;
                if (failures >= 2)
                {
                    string hint = IsRunningElevated()
                        ? "IPC 跨权限受限（推荐安装插件启用 WS/HTTP 互联）"
                        : "ClassIsland 连接已断开，自动重连中...";
                    Publish(Disconnected(hint));
                    return;
                }
            }

            await Task.Delay(1000, ct);
            ticks++;

            // Every 12s check if the faster WS/HTTP plugin bridge came online
            if (ticks % 12 == 0)
            {
                var ping = await TryFetchHttpSnapshotAsync(wsPort, ct);
                if (ping != null) return;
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

                if (left <= TimeSpan.Zero)
                {
                    TimeSpan nowTod = DateTime.Now.TimeOfDay;
                    if (state == TimeState.OnClass && curEnd > nowTod)
                        left = curEnd - nowTod;
                    else if (state is TimeState.Breaking or TimeState.PrepareOnClass && nextStart > nowTod)
                        left = nextStart - nowTod;
                }
            }

            // Infer ClassIsland's time offset even on pure vanilla IPC (without plugin) whenever a live countdown is running
            double inferredOffsetSec = 0.0;
            if (loaded && left > TimeSpan.Zero)
            {
                TimeSpan nowTod = DateTime.Now.TimeOfDay;
                if (state == TimeState.OnClass && curEnd > TimeSpan.Zero)
                {
                    double diff = (curEnd - left - nowTod).TotalSeconds;
                    if (Math.Abs(diff) >= 2.0 && Math.Abs(diff) <= 43200.0)
                        inferredOffsetSec = Math.Round(diff);
                }
                else if (state is TimeState.Breaking or TimeState.PrepareOnClass && nextStart > TimeSpan.Zero)
                {
                    double diff = (nextStart - left - nowTod).TotalSeconds;
                    if (Math.Abs(diff) >= 2.0 && Math.Abs(diff) <= 43200.0)
                        inferredOffsetSec = Math.Round(diff);
                }
            }

            return new ClassIslandSnapshot(
                true,
                loaded ? "已连接 ClassIsland (IPC 原版直连)" : "已连接 ClassIsland (IPC · 今日无课表)",
                state,
                curSub,
                curTeacher,
                nextSub,
                left < TimeSpan.Zero ? TimeSpan.Zero : left,
                curStart,
                curEnd,
                nextStart,
                nextEnd,
                inferredOffsetSec);
        }
        catch (Exception ex)
        {
            LogBridgeError(ex);
            return null;
        }
    }

    private static ClassIslandSnapshot Disconnected(string msg) => new(
        false, msg, TimeState.None, "", "", "", TimeSpan.Zero,
        TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    private static void LogBridgeError(Exception ex)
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
