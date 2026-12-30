using OhiBoard.Camera;
using OhiBoard.Hardware;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R6_CameraSessionTests
{
    private sealed class FakeCameraDevice : ICameraDeviceAdapter
    {
        public bool IsRunning { get; private set; }
        public int Width { get; private set; }
        public int Height { get; private set; }
        public string ActiveFormatName => "NV12";
        public bool UsingHardwareGpu => true;
        public string? ActiveLink { get; private set; }
        public int StartCalls { get; private set; }
        public int StopCalls { get; private set; }
        public int DisposeCalls { get; private set; }

        public Func<string, int, int, bool>? OnStartHook { get; set; }
        public List<CameraDeviceDescriptor> Devices { get; } =
        [
            new CameraDeviceDescriptor { FriendlyName = "Cam A", SymbolicLink = "link://A" },
            new CameraDeviceDescriptor { FriendlyName = "Cam B", SymbolicLink = "link://B" }
        ];

        public event Action<byte[], int, int, int>? FrameReady;
        public event Action<string>? ErrorOccurred;
        public void RaiseError(string msg) => ErrorOccurred?.Invoke(msg);

        public List<CameraDeviceDescriptor> EnumerateDevices() => new(Devices);

        public bool Start(string symbolicLink, int reqWidth, int reqHeight, bool enableHardwareMft = true)
        {
            StartCalls++;
            if (OnStartHook != null && !OnStartHook(symbolicLink, reqWidth, reqHeight))
            {
                IsRunning = false;
                return false;
            }
            ActiveLink = symbolicLink;
            Width = reqWidth;
            Height = reqHeight;
            IsRunning = true;
            return true;
        }

        public void Stop()
        {
            StopCalls++;
            IsRunning = false;
        }

        public List<CameraResolutionOption> GetSupportedResolutions() =>
        [
            new CameraResolutionOption { Width = 1280, Height = 960, Fps = 30 },
            new CameraResolutionOption { Width = 2592, Height = 1944, Fps = 15 }
        ];

        public CameraPropRange GetVideoProcAmp(int propId) => new();
        public void SetVideoProcAmp(int propId, int value) { }
        public CameraPropRange GetCameraControl(int propId) => new();
        public void SetCameraControl(int propId, int value, bool auto) { }

        public void PushFrame(byte fillValue, int w = 160, int h = 120)
        {
            int stride = w * 4;
            byte[] buf = new byte[stride * h];
            Array.Fill(buf, fillValue);
            FrameReady?.Invoke(buf, w, h, stride);
        }

        public void Dispose()
        {
            DisposeCalls++;
            IsRunning = false;
        }
    }

    [Fact]
    public async Task CloseDuringStart_CancelsObsoleteStartAndStopsDeviceCleanly()
    {
        var dev = new FakeCameraDevice();
        var enteredStart = new ManualResetEventSlim(false);
        var releaseStart = new ManualResetEventSlim(false);

        dev.OnStartHook = (_, _, _) =>
        {
            enteredStart.Set();
            releaseStart.Wait(TimeSpan.FromSeconds(5));
            return true;
        };

        using var session = new CameraSession(dev);
        session.StageVisible = true;

        var startTask = session.StartAsync(dev.Devices[0], 1280, 960, true);
        Assert.True(enteredStart.Wait(TimeSpan.FromSeconds(5)));

        // Close / stop while Start() is still blocked inside driver!
        var stopTask = session.StopAsync();
        releaseStart.Set();

        var startRes = await startTask;
        await stopTask;

        Assert.True(startRes.SupersededOrCancelled);
        Assert.False(startRes.Succeeded);
        Assert.False(dev.IsRunning);
        Assert.True(dev.StopCalls >= 1);
    }

    [Fact]
    public async Task RapidSwitch_A_To_B_To_A_SerializesAndRejectsLateStaleFrames()
    {
        var dev = new FakeCameraDevice();
        using var session = new CameraSession(dev);
        session.StageVisible = true;

        int framesNotified = 0;
        session.LatestFrameAvailable += () => Interlocked.Increment(ref framesNotified);

        // Rapid overlapping A -> B -> A switch
        var tA1 = session.StartAsync(dev.Devices[0], 1280, 960, true);
        var tB = session.StartAsync(dev.Devices[1], 1280, 960, true);
        var tA2 = session.StartAsync(dev.Devices[0], 1600, 1200, true);

        var rA1 = await tA1;
        var rB = await tB;
        var rA2 = await tA2;

        // Only the final request (A2) survives as active; earlier ones are superseded!
        Assert.True(rA2.Succeeded);
        Assert.False(rA2.SupersededOrCancelled);
        Assert.Equal("link://A", dev.ActiveLink);
        Assert.Equal(1600, dev.Width);
        Assert.True(rA1.SupersededOrCancelled || rB.SupersededOrCancelled);

        // Push a valid frame for active A2 -> accepted
        dev.PushFrame(0x44, 160, 120);
        Assert.True(session.TryAcquireDisplayFrame(out var buf, out int w, out int h, out _));
        Assert.NotNull(buf);
        Assert.Equal(160, w);
        Assert.Equal(120, h);
        Assert.Equal(0x44, buf![0]);

        // Now Stop -> any late frame from driver MUST be rejected!
        await session.StopAsync();
        int before = framesNotified;
        dev.PushFrame(0x99, 160, 120);
        Assert.Equal(before, framesNotified);
        Assert.False(session.TryAcquireDisplayFrame(out _, out _, out _, out _));
    }

    [Fact]
    public async Task ParallelStillCaptureAndPaperFit_CancelsStalePaperFitAndRestoresPreview()
    {
        var dev = new FakeCameraDevice();
        using var session = new CameraSession(dev);
        session.StageVisible = true;

        var startRes = await session.StartAsync(dev.Devices[0], 1280, 960, true);
        Assert.True(startRes.Succeeded);
        dev.PushFrame(0x80, 320, 240);
        Assert.True(session.TryAcquireDisplayFrame(out _, out _, out _, out _));

        // Start a paper-fit task and immediately supersede/cancel it by calling RunPaperFitAsync again
        var pf1 = session.RunPaperFitAsync(1280, 720, 0, false, 160);
        var pf2 = session.RunPaperFitAsync(1280, 720, 0, false, 160);
        var r1 = await pf1;
        var r2 = await pf2;
        Assert.False(r1.ValidForCurrentSession);
        Assert.True(r2.ValidForCurrentSession);

        // Full-res still capture: push 3 frames asynchronously once switch to 2592x1944 starts
        dev.OnStartHook = (link, w, h) =>
        {
            if (w == 2592 && h == 1944)
            {
                Task.Run(async () =>
                {
                    await Task.Delay(15);
                    for (int i = 0; i < 4; i++) dev.PushFrame(0x55, 320, 240);
                });
            }
            return true;
        };

        var still = await session.CaptureFullResolutionStillAsync(dev.Devices[0], 2592, 1944, true, TimeSpan.FromSeconds(2), skipWarmupFrames: 2);
        Assert.NotNull(still);
        Assert.True(still!.IsFrozen);
        // Preview resolution restored to 1280x960!
        Assert.Equal(1280, dev.Width);
        Assert.Equal(960, dev.Height);
    }

    [Fact]
    public async Task RepeatedOpenClose100Cycles_CleanlyStopsWithoutLeaksOrStaleCallbacks()
    {
        var dev = new FakeCameraDevice();
        int notified = 0;
        using var session = new CameraSession(dev);
        session.LatestFrameAvailable += () => Interlocked.Increment(ref notified);

        for (int i = 0; i < 100; i++)
        {
            session.StageVisible = true;
            var res = await session.StartAsync(dev.Devices[i % 2], 1280, 960, true);
            Assert.True(res.Succeeded);
            dev.PushFrame((byte)(i & 0xFF), 160, 120);
            Assert.True(session.TryAcquireDisplayFrame(out _, out _, out _, out _));

            session.StageVisible = false;
            await session.StopAsync();
        }

        Assert.Equal(100, dev.StartCalls);
        Assert.Equal(100, dev.StopCalls);
        Assert.False(dev.IsRunning);

        // Dispose unsubscribes from device -> pushing frames afterwards triggers 0 notifications
        session.Dispose();
        int afterDispose = notified;
        dev.PushFrame(0xAA, 160, 120);
        Assert.Equal(afterDispose, notified);
        Assert.Equal(1, dev.DisposeCalls);
    }
}
