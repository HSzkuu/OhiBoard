using System.Buffers;
using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Services;

namespace OhiBoard.Camera;

internal interface ICameraDeviceAdapter : IDisposable
{
    bool IsRunning { get; }
    int Width { get; }
    int Height { get; }
    string ActiveFormatName { get; }
    bool UsingHardwareGpu { get; }

    event Action<byte[], int, int, int>? FrameReady;
    event Action<string>? ErrorOccurred;

    List<CameraDeviceDescriptor> EnumerateDevices();
    bool Start(string symbolicLink, int reqWidth, int reqHeight, bool enableHardwareMft = true);
    void Stop();
    List<CameraResolutionOption> GetSupportedResolutions();
    CameraPropRange GetVideoProcAmp(int propId);
    void SetVideoProcAmp(int propId, int value);
    CameraPropRange GetCameraControl(int propId);
    void SetCameraControl(int propId, int value, bool auto);
}

internal sealed class MediaFoundationCameraAdapter : ICameraDeviceAdapter
{
    private readonly MediaFoundationCamera _camera = new();

    public bool IsRunning => _camera.IsRunning;
    public int Width => _camera.Width;
    public int Height => _camera.Height;
    public string ActiveFormatName => _camera.ActiveFormatName;
    public bool UsingHardwareGpu => _camera.UsingHardwareGpu;

    public event Action<byte[], int, int, int>? FrameReady
    {
        add => _camera.FrameReady += value;
        remove => _camera.FrameReady -= value;
    }

    public event Action<string>? ErrorOccurred
    {
        add => _camera.ErrorOccurred += value;
        remove => _camera.ErrorOccurred -= value;
    }

    public List<CameraDeviceDescriptor> EnumerateDevices() => MediaFoundationCamera.EnumerateDevices();
    public bool Start(string symbolicLink, int reqWidth, int reqHeight, bool enableHardwareMft = true)
        => _camera.Start(symbolicLink, reqWidth, reqHeight, enableHardwareMft);
    public void Stop() => _camera.Stop();
    public List<CameraResolutionOption> GetSupportedResolutions() => _camera.GetSupportedResolutions();
    public CameraPropRange GetVideoProcAmp(int propId) => _camera.GetVideoProcAmp(propId);
    public void SetVideoProcAmp(int propId, int value) => _camera.SetVideoProcAmp(propId, value);
    public CameraPropRange GetCameraControl(int propId) => _camera.GetCameraControl(propId);
    public void SetCameraControl(int propId, int value, bool auto) => _camera.SetCameraControl(propId, value, auto);
    public void Dispose() => _camera.Dispose();
}

internal sealed record CameraStartResult(
    bool Succeeded,
    bool SupersededOrCancelled,
    long Generation,
    int Width,
    int Height,
    string FormatName,
    bool UsingHardwareGpu,
    List<CameraResolutionOption> Resolutions);

internal sealed class RentedFrameCopy : IDisposable
{
    private byte[]? _buffer;
    public byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(RentedFrameCopy));
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public int ByteLength { get; }

    public RentedFrameCopy(byte[] rentedBuffer, int width, int height, int stride, int byteLength)
    {
        _buffer = rentedBuffer;
        Width = width;
        Height = height;
        Stride = stride;
        ByteLength = byteLength;
    }

    public void Dispose()
    {
        var buf = Interlocked.Exchange(ref _buffer, null);
        if (buf != null)
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }
}

/// <summary>
/// Single lifecycle &amp; frame-buffer owner for the document camera pipeline:
/// - Serializes Start / Stop / Device Switch / Full-Res Still Capture via one SemaphoreSlim.
/// - Monotonic DeviceGeneration rejects stale callbacks/frames from superseded or closed devices (e.g. A -&gt; B -&gt; A).
/// - Owns the race-free 3-buffer pool (_writeBuf / _readyBuf / _displayBuf) and adaptive motion power-save gating.
/// - Dispatches read-only cancellable PaperAutoFit tasks with generation guards so stale vision never overwrites new state.
/// </summary>
internal sealed class CameraSession : IDisposable
{
    private const int MotionGridW = 48;
    private const int MotionGridH = 36;

    private readonly ICameraDeviceAdapter _device;
    private readonly SemaphoreSlim _opLock = new(1, 1);
    private readonly object _frameLock = new();

    private byte[]? _writeBuf;
    private byte[]? _readyBuf;
    private byte[]? _displayBuf;
    private int _readyW, _readyH, _readyStride;
    private int _displayW, _displayH, _displayStride;
    private volatile bool _frameDirty;
    private volatile bool _acceptingFrames;
    private volatile bool _isFrozen;
    private volatile bool _stageVisible;
    private volatile bool _focusWatcherActive;
    private volatile bool _forceNextFramePresent = true;
    private volatile bool _isStationaryPowerSave;
    private volatile bool _disposed;

    private readonly byte[] _prevMotionGrid = new byte[MotionGridW * MotionGridH];
    private readonly byte[] _currMotionGrid = new byte[MotionGridW * MotionGridH];
    private bool _motionGridValid;
    private long _lastMotionTicks;
    private long _lastPresentTicks;

    private long _deviceGeneration;
    private long _activeStreamingGeneration;
    private int _enumGeneration;
    private Task? _activeEnumTask;

    private TaskCompletionSource<BitmapSource?>? _stillCaptureTcs;
    private int _stillCaptureSkipFrames;

    private CancellationTokenSource? _paperFitCts;
    private long _paperFitRequestSeq;

    private HardwareTuningPlan _tuning = SystemPerformanceProfiler.Current.AutoTuning;
    private Func<bool>? _isActivelyAnnotating;

    public event Action? LatestFrameAvailable;
    public event Action<string>? ErrorOccurred;
    public event Action<bool, bool>? StreamingStateChanged;

    public CameraSession(ICameraDeviceAdapter? device = null, Func<bool>? isActivelyAnnotating = null)
    {
        _device = device ?? new MediaFoundationCameraAdapter();
        _isActivelyAnnotating = isActivelyAnnotating;
        _device.FrameReady += OnDeviceFrameReady;
        _device.ErrorOccurred += OnDeviceErrorOccurred;
    }

    public bool IsRunning => !_disposed && _device.IsRunning;
    public int Width => _device.Width;
    public int Height => _device.Height;
    public string ActiveFormatName => _device.ActiveFormatName;
    public bool UsingHardwareGpu => _device.UsingHardwareGpu;
    public bool IsStationaryPowerSaveActive => _isStationaryPowerSave;
    public long CurrentGeneration => Volatile.Read(ref _deviceGeneration);
    public long LastMotionTicks => Volatile.Read(ref _lastMotionTicks);
    public bool HasDisplayFrame
    {
        get
        {
            lock (_frameLock)
            {
                return _displayBuf != null && _displayW > 0 && _displayH > 0;
            }
        }
    }

    public bool StageVisible
    {
        get => _stageVisible;
        set
        {
            _stageVisible = value;
            if (!value)
            {
                _frameDirty = false;
                CancelPendingPaperFit();
            }
            else
            {
                _forceNextFramePresent = true;
                _motionGridValid = false;
                Volatile.Write(ref _lastMotionTicks, Stopwatch.GetTimestamp());
            }
        }
    }

    public bool IsFrozen
    {
        get => _isFrozen;
        set => _isFrozen = value;
    }

    public bool FocusWatcherActive
    {
        get => _focusWatcherActive;
        set
        {
            _focusWatcherActive = value;
            if (value) _forceNextFramePresent = true;
        }
    }

    public void SetTuning(HardwareTuningPlan plan)
    {
        if (plan != null) _tuning = plan;
    }

    public void ResetMotionAndForceNextFrame()
    {
        _motionGridValid = false;
        _forceNextFramePresent = true;
        Volatile.Write(ref _lastMotionTicks, Stopwatch.GetTimestamp());
    }

    public async Task<(bool IsLatest, List<CameraDeviceDescriptor> Devices)> EnumerateDevicesAsync()
    {
        if (_disposed) return (false, new List<CameraDeviceDescriptor>());
        int gen = Interlocked.Increment(ref _enumGeneration);
        var task = Task.Run(() => _device.EnumerateDevices());
        _activeEnumTask = task;
        var list = await task;
        bool isLatest = !_disposed && gen == Volatile.Read(ref _enumGeneration);
        return (isLatest, list);
    }

    public async Task<CameraStartResult> StartAsync(CameraDeviceDescriptor dev, int reqWidth, int reqHeight, bool enableHardwareMft)
    {
        if (_disposed)
            return new CameraStartResult(false, true, CurrentGeneration, 0, 0, "", false, new());

        long gen = Interlocked.Increment(ref _deviceGeneration);
        _acceptingFrames = false;
        CancelPendingPaperFit();
        CancelPendingStillCapture();
        StreamingStateChanged?.Invoke(false, true);

        bool lockHeld = false;
        try
        {
            await _opLock.WaitAsync();
            lockHeld = true;

            if (_disposed || gen != Volatile.Read(ref _deviceGeneration))
            {
                return new CameraStartResult(false, true, gen, 0, 0, "", false, new());
            }

            bool ok = await Task.Run(() => _device.Start(dev.SymbolicLink, reqWidth, reqHeight, enableHardwareMft));

            // If closed OR superseded by a newer Start/Stop while starting, immediately stop this obsolete device!
            if (_disposed || gen != Volatile.Read(ref _deviceGeneration))
            {
                if (ok)
                {
                    try { await Task.Run(() => _device.Stop()); } catch { }
                }
                return new CameraStartResult(false, true, gen, 0, 0, "", false, new());
            }

            if (!ok)
            {
                StreamingStateChanged?.Invoke(false, false);
                return new CameraStartResult(false, false, gen, 0, 0, "", false, new());
            }

            Volatile.Write(ref _activeStreamingGeneration, gen);
            _motionGridValid = false;
            _forceNextFramePresent = true;
            Volatile.Write(ref _lastMotionTicks, Stopwatch.GetTimestamp());
            _acceptingFrames = true;

            var resolutions = _device.GetSupportedResolutions();
            StreamingStateChanged?.Invoke(true, false);
            return new CameraStartResult(
                Succeeded: true,
                SupersededOrCancelled: false,
                Generation: gen,
                Width: _device.Width,
                Height: _device.Height,
                FormatName: _device.ActiveFormatName,
                UsingHardwareGpu: _device.UsingHardwareGpu,
                Resolutions: resolutions);
        }
        finally
        {
            if (lockHeld && !_disposed)
            {
                try { _opLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    public async Task StopAsync()
    {
        if (_disposed) return;

        long gen = Interlocked.Increment(ref _deviceGeneration);
        _acceptingFrames = false;
        _frameDirty = false;
        CancelPendingPaperFit();
        CancelPendingStillCapture();
        StreamingStateChanged?.Invoke(false, true);

        bool lockHeld = false;
        try
        {
            await _opLock.WaitAsync();
            lockHeld = true;
            if (!_disposed && gen == Volatile.Read(ref _deviceGeneration))
            {
                await Task.Run(() => _device.Stop());
            }
        }
        catch (ObjectDisposedException) { }
        finally
        {
            if (lockHeld && !_disposed)
            {
                try { _opLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (!_disposed)
            {
                StreamingStateChanged?.Invoke(_device.IsRunning, false);
            }
        }
    }

    public async Task WaitForIdleAsync()
    {
        if (_disposed) return;
        var enumTask = _activeEnumTask;
        if (enumTask != null)
        {
            try { await enumTask; } catch { }
        }
        if (_disposed) return;
        try
        {
            await _opLock.WaitAsync();
            _opLock.Release();
        }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Temporarily switches the camera to its highest native sensor resolution to capture one uncropped still frame,
    /// then restores preview resolution. Serialized with Start/Stop and rejects stale captures if closed/switched.
    /// </summary>
    public async Task<BitmapSource?> CaptureFullResolutionStillAsync(
        CameraDeviceDescriptor dev,
        int maxWidth,
        int maxHeight,
        bool enableHardwareMft,
        TimeSpan timeout,
        int skipWarmupFrames = 3)
    {
        if (_disposed) return null;
        long genAtCall = Volatile.Read(ref _deviceGeneration);
        int prevW = _device.Width;
        int prevH = _device.Height;
        BitmapSource? captured = null;

        bool lockHeld = false;
        try
        {
            await _opLock.WaitAsync();
            lockHeld = true;

            if (_disposed || genAtCall != Volatile.Read(ref _deviceGeneration)) return null;

            var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _stillCaptureSkipFrames = Math.Max(1, skipWarmupFrames);
            Volatile.Write(ref _stillCaptureTcs, tcs);

            bool switched = await Task.Run(() => _device.Start(dev.SymbolicLink, maxWidth, maxHeight, enableHardwareMft));
            if (switched && !_disposed && genAtCall == Volatile.Read(ref _deviceGeneration))
            {
                _acceptingFrames = true;
                var done = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
                if (done == tcs.Task)
                {
                    captured = await tcs.Task;
                }
            }
            Volatile.Write(ref _stillCaptureTcs, null);

            // Restore smooth preview resolution only if this session/generation is still active!
            if (!_disposed && genAtCall == Volatile.Read(ref _deviceGeneration) && prevW > 0 && prevH > 0)
            {
                await Task.Run(() => _device.Start(dev.SymbolicLink, prevW, prevH, enableHardwareMft));
                _forceNextFramePresent = true;
                _motionGridValid = false;
            }
        }
        catch
        {
            Volatile.Write(ref _stillCaptureTcs, null);
        }
        finally
        {
            if (lockHeld && !_disposed)
            {
                try { _opLock.Release(); } catch (ObjectDisposedException) { }
            }
        }

        return captured;
    }

    /// <summary>
    /// Runs PaperAutoFitDetector off-thread on an isolated read-only pooled copy of the latest frame.
    /// Automatically cancels prior overlapping requests and rejects results if the camera stopped or switched!
    /// </summary>
    public async Task<(bool ValidForCurrentSession, PaperAutoFitResult? Result)> RunPaperFitAsync(
        double viewportWidth,
        double viewportHeight,
        double currentRotationDeg,
        bool mirrorH,
        int gridWidth,
        CancellationToken externalCt = default)
    {
        if (_disposed || !TryRentReadOnlyFrameCopy(out var copy) || copy == null)
        {
            return (false, null);
        }

        long capturedDeviceGen = Volatile.Read(ref _deviceGeneration);
        long reqSeq = Interlocked.Increment(ref _paperFitRequestSeq);

        var nextCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        var prevCts = Interlocked.Exchange(ref _paperFitCts, nextCts);
        try { prevCts?.Cancel(); prevCts?.Dispose(); } catch { }

        var ct = nextCts.Token;
        try
        {
            using (copy)
            {
                PaperAutoFitResult? res = await Task.Run<PaperAutoFitResult?>(() =>
                {
                    if (ct.IsCancellationRequested) return null;
                    return PaperAutoFitDetector.DetectAndComputeTransform(
                        copy.Buffer, copy.Width, copy.Height, copy.Stride,
                        viewportWidth, viewportHeight, currentRotationDeg, mirrorH, gridWidth);
                }, ct);

                bool stillValid = !_disposed
                    && !ct.IsCancellationRequested
                    && res != null
                    && capturedDeviceGen == Volatile.Read(ref _deviceGeneration)
                    && reqSeq == Volatile.Read(ref _paperFitRequestSeq);
                return (stillValid, res);
            }
        }
        catch (OperationCanceledException)
        {
            return (false, null);
        }
    }

    public void CancelPendingPaperFit()
    {
        Interlocked.Increment(ref _paperFitRequestSeq);
        var prev = Interlocked.Exchange(ref _paperFitCts, null);
        try { prev?.Cancel(); prev?.Dispose(); } catch { }
    }

    private void CancelPendingStillCapture()
    {
        var tcs = Interlocked.Exchange(ref _stillCaptureTcs, null);
        tcs?.TrySetResult(null);
    }

    /// <summary>
    /// Swaps latest ready frame into the UI display buffer (zero copy).
    /// </summary>
    public bool TryAcquireDisplayFrame(out byte[]? buffer, out int width, out int height, out int stride)
    {
        buffer = null;
        width = height = stride = 0;
        if (!_frameDirty || _isFrozen || _disposed) return false;

        lock (_frameLock)
        {
            if (!_frameDirty || _readyBuf == null || _readyW <= 0 || _readyH <= 0) return false;
            (_displayBuf, _readyBuf) = (_readyBuf, _displayBuf);
            width = _readyW;
            height = _readyH;
            stride = _readyStride;
            _displayW = width;
            _displayH = height;
            _displayStride = stride;
            _frameDirty = false;
            buffer = _displayBuf;
            return buffer != null;
        }
    }

    /// <summary>
    /// Rents a read-only pooled copy of the current display frame for off-thread vision or snapshot reads.
    /// Caller MUST dispose the returned RentedFrameCopy.
    /// </summary>
    public bool TryRentReadOnlyFrameCopy(out RentedFrameCopy? copy)
    {
        copy = null;
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0 || _displayStride <= 0) return false;
            int len = _displayBuf.Length;
            byte[] rented = ArrayPool<byte>.Shared.Rent(len);
            Buffer.BlockCopy(_displayBuf, 0, rented, 0, len);
            copy = new RentedFrameCopy(rented, _displayW, _displayH, _displayStride, len);
            return true;
        }
    }

    public BitmapSource? GrabCurrentDisplayBitmapFrozen()
    {
        lock (_frameLock)
        {
            if (_displayBuf == null || _displayW <= 0 || _displayH <= 0 || _displayStride <= 0) return null;
            byte[] copy = new byte[_displayBuf.Length];
            Buffer.BlockCopy(_displayBuf, 0, copy, 0, _displayBuf.Length);
            var raw = BitmapSource.Create(_displayW, _displayH, 96, 96, PixelFormats.Bgr32, null, copy, _displayStride);
            raw.Freeze();
            return raw;
        }
    }

    // Hardware property pass-throughs (safe when device running)
    public CameraPropRange GetVideoProcAmp(int propId) => _disposed ? new CameraPropRange() : _device.GetVideoProcAmp(propId);
    public void SetVideoProcAmp(int propId, int value) { if (!_disposed) _device.SetVideoProcAmp(propId, value); }
    public CameraPropRange GetCameraControl(int propId) => _disposed ? new CameraPropRange() : _device.GetCameraControl(propId);
    public void SetCameraControl(int propId, int value, bool auto) { if (!_disposed) _device.SetCameraControl(propId, value, auto); }

    private void OnDeviceErrorOccurred(string message)
    {
        if (_disposed) return;
        ErrorOccurred?.Invoke(message);
    }

    private void OnDeviceFrameReady(byte[] bgra, int w, int h, int stride)
    {
        if (_disposed || !_acceptingFrames) return;

        // Reject late frames from a superseded device generation!
        if (Volatile.Read(ref _activeStreamingGeneration) != Volatile.Read(ref _deviceGeneration))
            return;

        // 1. One-shot full-res still capture interceptor
        var stillTcs = Volatile.Read(ref _stillCaptureTcs);
        if (stillTcs != null)
        {
            if (Interlocked.Decrement(ref _stillCaptureSkipFrames) <= 0)
            {
                if (Interlocked.CompareExchange(ref _stillCaptureTcs, null, stillTcs) == stillTcs)
                {
                    try
                    {
                        int byteLen = stride * h;
                        byte[] copy = new byte[byteLen];
                        Buffer.BlockCopy(bgra, 0, copy, 0, byteLen);
                        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, copy, stride);
                        bmp.Freeze();
                        stillTcs.TrySetResult(bmp);
                    }
                    catch
                    {
                        stillTcs.TrySetResult(null);
                    }
                }
            }
            return;
        }

        if (_isFrozen || !_stageVisible) return;

        long now = Stopwatch.GetTimestamp();
        if (_isActivelyAnnotating != null && _isActivelyAnnotating())
        {
            double sinceInkPresentMs = (now - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            if (sinceInkPresentMs < 50.0) return;
        }

        bool hasMotion = DetectFrameMotionFast(bgra, w, h, stride);
        var tuning = _tuning;

        if (hasMotion || _forceNextFramePresent || _focusWatcherActive || !tuning.EnableCameraStationaryPowerSave)
        {
            if (hasMotion) Volatile.Write(ref _lastMotionTicks, now);
            _forceNextFramePresent = false;
            if (_isStationaryPowerSave)
            {
                OhiBoardDebugLogger.LogCamera("MotionWakeup -> full FPS resumed (<33ms)");
            }
            _isStationaryPowerSave = false;
        }
        else
        {
            double stillSec = (now - Volatile.Read(ref _lastMotionTicks)) / (double)Stopwatch.Frequency;
            double sincePresentMs = (now - _lastPresentTicks) * 1000.0 / Stopwatch.Frequency;
            if (stillSec >= tuning.CameraPowerSaveDeepSec)
            {
                if (!_isStationaryPowerSave) OhiBoardDebugLogger.LogCamera($"StationaryPowerSave DEEP ({1000.0 / Math.Max(1, tuning.CameraPowerSaveDeepIntervalMs):0.#} FPS)");
                _isStationaryPowerSave = true;
                if (sincePresentMs < tuning.CameraPowerSaveDeepIntervalMs) return;
            }
            else if (stillSec >= tuning.CameraPowerSaveShortSec)
            {
                if (!_isStationaryPowerSave) OhiBoardDebugLogger.LogCamera("StationaryPowerSave SHORT (8 FPS)");
                _isStationaryPowerSave = true;
                if (sincePresentMs < 125.0) return;
            }
            else
            {
                _isStationaryPowerSave = false;
            }
        }

        _lastPresentTicks = now;
        int len = stride * h;
        if (_writeBuf == null || _writeBuf.Length != len)
        {
            _writeBuf = new byte[len];
        }
        Buffer.BlockCopy(bgra, 0, _writeBuf, 0, len);

        lock (_frameLock)
        {
            (_readyBuf, _writeBuf) = (_writeBuf, _readyBuf);
            _readyW = w;
            _readyH = h;
            _readyStride = stride;
            _frameDirty = true;
        }

        LatestFrameAvailable?.Invoke();
    }

    private bool DetectFrameMotionFast(byte[] bgra, int w, int h, int stride)
    {
        if (w < 64 || h < 64 || stride < w * 4) return true;

        unsafe
        {
            fixed (byte* src = bgra)
            {
                for (int gy = 0; gy < MotionGridH; gy++)
                {
                    int sy = (int)((long)gy * h / MotionGridH);
                    byte* row = src + sy * stride;
                    int dstRow = gy * MotionGridW;
                    for (int gx = 0; gx < MotionGridW; gx++)
                    {
                        int sx = (int)((long)gx * w / MotionGridW);
                        byte* p = row + sx * 4;
                        _currMotionGrid[dstRow + gx] = (byte)((p[2] + (p[1] << 1) + p[0]) >> 2);
                    }
                }
            }
        }

        if (!_motionGridValid)
        {
            Buffer.BlockCopy(_currMotionGrid, 0, _prevMotionGrid, 0, _currMotionGrid.Length);
            _motionGridValid = true;
            return true;
        }

        int totalDiff = 0;
        double maxTileMean = 0;
        const int tileW = 6;
        const int tileH = 6;
        const int tilesX = MotionGridW / tileW;
        const int tilesY = MotionGridH / tileH;

        for (int ty = 0; ty < tilesY; ty++)
        {
            int yStart = ty * tileH;
            for (int tx = 0; tx < tilesX; tx++)
            {
                int xStart = tx * tileW;
                int tileSum = 0;
                for (int dy = 0; dy < tileH; dy++)
                {
                    int row = (yStart + dy) * MotionGridW + xStart;
                    for (int dx = 0; dx < tileW; dx++)
                    {
                        int d = _currMotionGrid[row + dx] - _prevMotionGrid[row + dx];
                        if (d < 0) d = -d;
                        tileSum += d;
                    }
                }
                totalDiff += tileSum;
                double tileMean = tileSum / (double)(tileW * tileH);
                if (tileMean > maxTileMean) maxTileMean = tileMean;
            }
        }

        double globalMean = totalDiff / (double)_currMotionGrid.Length;
        bool moved = maxTileMean >= 10.0 || globalMean >= 2.8;
        if (moved)
        {
            Buffer.BlockCopy(_currMotionGrid, 0, _prevMotionGrid, 0, _currMotionGrid.Length);
        }
        return moved;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Interlocked.Increment(ref _deviceGeneration);
        _acceptingFrames = false;
        _frameDirty = false;
        CancelPendingPaperFit();
        CancelPendingStillCapture();
        _device.FrameReady -= OnDeviceFrameReady;
        _device.ErrorOccurred -= OnDeviceErrorOccurred;
        try { _device.Dispose(); } catch { }
        try { _opLock.Dispose(); } catch { }
    }
}
