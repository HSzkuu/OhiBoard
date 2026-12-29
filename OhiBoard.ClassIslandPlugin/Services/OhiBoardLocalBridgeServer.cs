using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Shared.Enums;
using Microsoft.Extensions.Hosting;

namespace OhiBoard.ClassIslandPlugin.Services;

/// <summary>
/// Ultra-stable, zero-dependency loopback HTTP + RFC-6455 WebSocket server inside ClassIsland.
/// - Binds ONLY to 127.0.0.1 (never triggers Windows Firewall, never requires Admin/urlacl)
/// - Works across Admin / Standard-User privilege boundaries (unlike Windows Named Pipes!)
/// - Endpoints:
///     GET /api/status  -> UTF-8 JSON snapshot of current/next lesson &amp; countdown
///     GET /api/ping    -> {"ok":true,"port":...}
///     GET /ws          -> WebSocket push stream (instant push on state change + 1s heartbeat)
/// </summary>
public sealed class OhiBoardLocalBridgeServer : BackgroundService
{
    public const int DefaultPort = 41952;
    private const string WsMagicGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly ILessonsService _lessons;
    private readonly IExactTimeService _exactTime;
    private readonly ConcurrentDictionary<Guid, WsClient> _wsClients = new();
    private TcpListener? _listener;

    public static int ActivePort { get; private set; }
    public static bool IsListening { get; private set; }

    private sealed class WsClient : IDisposable
    {
        public readonly TcpClient Tcp;
        public readonly NetworkStream Stream;
        public readonly SemaphoreSlim SendLock = new(1, 1);

        public WsClient(TcpClient tcp, NetworkStream stream)
        {
            Tcp = tcp;
            Stream = stream;
        }

        public void Dispose()
        {
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            try { SendLock.Dispose(); } catch { }
        }
    }

    public OhiBoardLocalBridgeServer(ILessonsService lessons, IExactTimeService exactTime)
    {
        _lessons = lessons;
        _exactTime = exactTime;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int preferred = OhiBoardBridgeHelper.LoadConfig().BridgePort;
        if (preferred < 1024 || preferred > 65535) preferred = DefaultPort;

        for (int offset = 0; offset < 12; offset++)
        {
            int port = preferred + offset;
            if (port > 65535) break;
            try
            {
                var l = new TcpListener(IPAddress.Loopback, port);
                l.Start();
                _listener = l;
                ActivePort = port;
                IsListening = true;
                WriteActivePortFile(port);
                break;
            }
            catch
            {
                // Port in use, try next port
            }
        }

        if (_listener == null)
        {
            IsListening = false;
            return;
        }

        EventHandler onLessonEvent = (_, _) => _ = BroadcastSnapshotAsync();
        _lessons.CurrentTimeStateChanged += onLessonEvent;
        _lessons.OnClass += onLessonEvent;
        _lessons.OnBreakingTime += onLessonEvent;
        _lessons.OnAfterSchool += onLessonEvent;

        var heartbeatTask = RunHeartbeatLoopAsync(stoppingToken);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync(stoppingToken);
                _ = Task.Run(() => HandleConnectionAsync(tcp, stoppingToken), stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
        finally
        {
            _lessons.CurrentTimeStateChanged -= onLessonEvent;
            _lessons.OnClass -= onLessonEvent;
            _lessons.OnBreakingTime -= onLessonEvent;
            _lessons.OnAfterSchool -= onLessonEvent;

            IsListening = false;
            try { _listener.Stop(); } catch { }
            foreach (var kv in _wsClients)
            {
                if (_wsClients.TryRemove(kv.Key, out var c)) c.Dispose();
            }
            try { await heartbeatTask; } catch { }
        }
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(1000, ct);
                if (!_wsClients.IsEmpty)
                {
                    await BroadcastSnapshotAsync();
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch { }
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        tcp.NoDelay = true;
        NetworkStream? stream = null;
        try
        {
            stream = tcp.GetStream();
            string headerText = await ReadHttpHeadersAsync(stream, ct);
            if (string.IsNullOrEmpty(headerText))
            {
                tcp.Dispose();
                return;
            }

            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
            {
                tcp.Dispose();
                return;
            }

            string[] reqParts = lines[0].Split(' ');
            string path = reqParts.Length >= 2 ? reqParts[1] : "/";

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string k = lines[i][..colon].Trim();
                    string v = lines[i][(colon + 1)..].Trim();
                    headers[k] = v;
                }
            }

            // RFC-6455 WebSocket upgrade on /ws
            if (path.StartsWith("/ws", StringComparison.OrdinalIgnoreCase) &&
                headers.TryGetValue("Upgrade", out var upg) &&
                upg.Equals("websocket", StringComparison.OrdinalIgnoreCase) &&
                headers.TryGetValue("Sec-WebSocket-Key", out var wsKey))
            {
                await UpgradeAndRunWebSocketAsync(tcp, stream, wsKey, ct);
                return;
            }

            // Plain HTTP JSON API
            string body;
            if (path.StartsWith("/api/ping", StringComparison.OrdinalIgnoreCase))
            {
                body = JsonSerializer.Serialize(new { ok = true, port = ActivePort, version = "1.2.0" });
            }
            else
            {
                body = BuildSnapshotJson();
            }

            byte[] payload = Encoding.UTF8.GetBytes(body);
            string respHeaders =
                "HTTP/1.1 200 OK\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {payload.Length}\r\n" +
                "Cache-Control: no-store\r\n" +
                "Access-Control-Allow-Origin: *\r\n" +
                "Connection: close\r\n\r\n";

            byte[] headerBytes = Encoding.ASCII.GetBytes(respHeaders);
            await stream.WriteAsync(headerBytes, ct);
            await stream.WriteAsync(payload, ct);
            await stream.FlushAsync(ct);
            tcp.Dispose();
        }
        catch
        {
            try { stream?.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
        }
    }

    private async Task UpgradeAndRunWebSocketAsync(TcpClient tcp, NetworkStream stream, string wsKey, CancellationToken ct)
    {
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(wsKey + WsMagicGuid)));
        string resp =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {accept}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp), ct);
        await stream.FlushAsync(ct);

        Guid id = Guid.NewGuid();
        var client = new WsClient(tcp, stream);
        _wsClients[id] = client;

        try
        {
            // Push initial state immediately upon connect
            await SendWsTextAsync(client, BuildSnapshotJson(), ct);

            // Read loop to handle client Ping / Close frames cleanly
            byte[] buf = new byte[256];
            while (!ct.IsCancellationRequested && tcp.Connected)
            {
                int n = await stream.ReadAsync(buf, ct);
                if (n <= 0) break;

                byte opcode = (byte)(buf[0] & 0x0F);
                if (opcode == 0x8) // Close frame
                {
                    break;
                }
                if (opcode == 0x9) // Ping -> reply Pong
                {
                    await SendWsControlAsync(client, 0xA, ct);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (_wsClients.TryRemove(id, out var removed))
            {
                removed.Dispose();
            }
        }
    }

    private async Task BroadcastSnapshotAsync()
    {
        if (_wsClients.IsEmpty) return;
        string json = BuildSnapshotJson();
        byte[] frame = BuildWsTextFrame(json);

        foreach (var kv in _wsClients)
        {
            var c = kv.Value;
            try
            {
                await c.SendLock.WaitAsync();
                try
                {
                    await c.Stream.WriteAsync(frame);
                    await c.Stream.FlushAsync();
                }
                finally
                {
                    c.SendLock.Release();
                }
            }
            catch
            {
                if (_wsClients.TryRemove(kv.Key, out var dead)) dead.Dispose();
            }
        }
    }

    private static async Task SendWsTextAsync(WsClient client, string text, CancellationToken ct)
    {
        byte[] frame = BuildWsTextFrame(text);
        await client.SendLock.WaitAsync(ct);
        try
        {
            await client.Stream.WriteAsync(frame, ct);
            await client.Stream.FlushAsync(ct);
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    private static async Task SendWsControlAsync(WsClient client, byte opcode, CancellationToken ct)
    {
        byte[] frame = [(byte)(0x80 | opcode), 0x00];
        await client.SendLock.WaitAsync(ct);
        try
        {
            await client.Stream.WriteAsync(frame, ct);
            await client.Stream.FlushAsync(ct);
        }
        finally
        {
            client.SendLock.Release();
        }
    }

    private static byte[] BuildWsTextFrame(string text)
    {
        byte[] payload = Encoding.UTF8.GetBytes(text);
        int len = payload.Length;
        byte[] frame;
        if (len < 126)
        {
            frame = new byte[2 + len];
            frame[0] = 0x81; // FIN + Text
            frame[1] = (byte)len;
            Buffer.BlockCopy(payload, 0, frame, 2, len);
        }
        else
        {
            frame = new byte[4 + len];
            frame[0] = 0x81;
            frame[1] = 126;
            frame[2] = (byte)((len >> 8) & 0xFF);
            frame[3] = (byte)(len & 0xFF);
            Buffer.BlockCopy(payload, 0, frame, 4, len);
        }
        return frame;
    }

    private static async Task<string> ReadHttpHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var sb = new StringBuilder(512);
        byte[] buf = new byte[1024];
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(3000);

        while (sb.Length < 8192)
        {
            int n = await stream.ReadAsync(buf, timeoutCts.Token);
            if (n <= 0) break;
            sb.Append(Encoding.ASCII.GetString(buf, 0, n));
            string cur = sb.ToString();
            int endIdx = cur.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (endIdx >= 0) return cur[..endIdx];
        }
        return sb.ToString();
    }

    private string BuildSnapshotJson()
    {
        try
        {
            DateTime systemNow = DateTime.Now;
            DateTime exactNow = systemNow;
            try { exactNow = _exactTime.GetCurrentLocalDateTime(); } catch { }
            double timeOffsetSeconds = Math.Round((exactNow - systemNow).TotalSeconds, 3);

            bool loaded = _lessons.IsClassPlanLoaded;
            TimeState state = _lessons.CurrentState;

            string curSub = "";
            string curTeacher = "";
            string nextSub = "";
            TimeSpan left = TimeSpan.Zero;
            TimeSpan curStart = TimeSpan.Zero, curEnd = TimeSpan.Zero;
            TimeSpan nextStart = TimeSpan.Zero, nextEnd = TimeSpan.Zero;

            if (loaded)
            {
                var sub = _lessons.CurrentSubject;
                if (sub != null && !string.IsNullOrWhiteSpace(sub.Name) && sub.Name != "???")
                {
                    curSub = sub.Name;
                    curTeacher = sub.TeacherName ?? "";
                }

                var curItem = _lessons.CurrentTimeLayoutItem;
                if (curItem != null)
                {
                    curStart = curItem.StartTime;
                    curEnd = curItem.EndTime;
                    if (state == TimeState.Breaking && string.IsNullOrWhiteSpace(curSub))
                    {
                        curSub = curItem.BreakNameText;
                    }
                }

                var nextObj = _lessons.NextClassSubject;
                if (nextObj != null && !string.IsNullOrWhiteSpace(nextObj.Name) && nextObj.Name != "???")
                {
                    nextSub = nextObj.Name;
                }

                var nextItem = _lessons.NextClassTimeLayoutItem;
                if (nextItem != null)
                {
                    nextStart = nextItem.StartTime;
                    nextEnd = nextItem.EndTime;
                }

                left = state == TimeState.OnClass
                    ? _lessons.OnBreakingTimeLeftTime
                    : _lessons.OnClassLeftTime;

                if (left <= TimeSpan.Zero)
                {
                    TimeSpan nowTod = exactNow.TimeOfDay;
                    if (state == TimeState.OnClass && curEnd > nowTod)
                        left = curEnd - nowTod;
                    else if (state is TimeState.Breaking or TimeState.PrepareOnClass && nextStart > nowTod)
                        left = nextStart - nowTod;
                }
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                source = "OhiBoard.ClassIslandPlugin",
                isClassPlanLoaded = loaded,
                state = (int)state,
                currentSubject = curSub,
                currentTeacher = curTeacher,
                nextSubject = nextSub,
                leftSeconds = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds)),
                currentStart = curStart.ToString(),
                currentEnd = curEnd.ToString(),
                nextStart = nextStart.ToString(),
                nextEnd = nextEnd.ToString(),
                timeOffsetSeconds = timeOffsetSeconds,
                exactLocalTimeIso = exactNow.ToString("O")
            });
        }
        catch
        {
            return "{\"ok\":false,\"isClassPlanLoaded\":false,\"state\":0}";
        }
    }

    private static void WriteActivePortFile(int port)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OhiBoard", "config");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "bridge_port.txt"), port.ToString());
        }
        catch { }
    }
}
