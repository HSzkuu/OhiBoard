using System.Collections.Concurrent;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OhiBoard.Hardware;

public sealed class CameraDeviceDescriptor
{
    public string FriendlyName { get; set; } = "";
    public string SymbolicLink { get; set; } = "";
    public override string ToString() => FriendlyName;
}

public sealed class CameraResolutionOption
{
    public int Width { get; set; }
    public int Height { get; set; }
    public double Fps { get; set; }
    public string NativeFormat { get; set; } = "";

    public string AspectTag
    {
        get
        {
            if (Height <= 0) return "";
            double r = (double)Width / Height;
            if (Math.Abs(r - 4.0 / 3.0) < 0.06) return "4:3";
            if (Math.Abs(r - 16.0 / 9.0) < 0.06) return "16:9";
            if (Math.Abs(r - 16.0 / 10.0) < 0.06) return "16:10";
            if (Math.Abs(r - 5.0 / 4.0) < 0.06) return "5:4";
            return $"{r:0.##}:1";
        }
    }

    public override string ToString() => string.IsNullOrEmpty(NativeFormat)
        ? $"{Width} × {Height} [{AspectTag}] ({Fps:0}fps)"
        : $"{Width} × {Height} [{AspectTag}] ({Fps:0}fps · {NativeFormat})";
}

public sealed class CameraPropRange
{
    public bool Supported { get; set; }
    public int Min { get; set; }
    public int Max { get; set; }
    public int Step { get; set; }
    public int Default { get; set; }
    public int Current { get; set; }
    public bool IsAuto { get; set; }
}

/// <summary>
/// High-performance native Windows Media Foundation camera capture (zero NuGet dependencies).
/// Properly negotiates native UVC media types first, then outputs opaque BGR32 (Alpha=0xFF)
/// with automatic fallback across RGB32, YUY2, NV12, RGB24, and MJPEG streams.
/// </summary>
public sealed class MediaFoundationCamera : IDisposable
{
    private static bool _mfStarted;
    private static readonly object _mfInitLock = new();

    private IMFMediaSource? _mediaSource;
    private IMFSourceReader? _reader;
    private Thread? _captureThread;
    private volatile bool _running;
    private readonly object _cacheLock = new();

    private List<CameraResolutionOption> _cachedResolutions = new();
    private readonly Dictionary<int, CameraPropRange> _cachedProcAmp = new();
    private readonly Dictionary<int, CameraPropRange> _cachedCamCtrl = new();
    private readonly ConcurrentQueue<Action> _mtaCommands = new();

    private byte[]? _frameBuffer;
    private Guid _activeSubtype;

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Stride { get; private set; }
    public string ActiveFormatName { get; private set; } = "";
    public bool UsingHardwareGpu { get; private set; }
    public bool IsRunning => _running;

    public event Action<byte[], int, int, int>? FrameReady;
    public event Action<string>? ErrorOccurred;

    private static void EnsureMfStarted()
    {
        lock (_mfInitLock)
        {
            if (!_mfStarted)
            {
                MFStartup(0x00020070, 0);
                _mfStarted = true;
            }
        }
    }

    public static List<CameraDeviceDescriptor> EnumerateDevices()
    {
        EnsureMfStarted();
        var list = new List<CameraDeviceDescriptor>();
        IMFAttributes? attrs = null;
        IntPtr ppDevices = IntPtr.Zero;

        try
        {
            if (MFCreateAttributes(out attrs, 1) < 0 || attrs == null) return list;
            Guid srcType = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            Guid vidCap = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            attrs.SetGUID(ref srcType, ref vidCap);

            if (MFEnumDeviceSources(attrs, out ppDevices, out int count) < 0 || ppDevices == IntPtr.Zero) return list;

            int ptrSize = IntPtr.Size;
            for (int i = 0; i < count; i++)
            {
                IntPtr pAct = Marshal.ReadIntPtr(ppDevices, i * ptrSize);
                if (pAct == IntPtr.Zero) continue;
                try
                {
                    var act = (IMFActivate)Marshal.GetObjectForIUnknown(pAct);
                    string name = GetAttrString(act, MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME);
                    string sym = GetAttrString(act, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK);
                    list.Add(new CameraDeviceDescriptor
                    {
                        FriendlyName = string.IsNullOrWhiteSpace(name) ? $"Camera {i + 1}" : name,
                        SymbolicLink = sym
                    });
                    Marshal.ReleaseComObject(act);
                }
                finally
                {
                    Marshal.Release(pAct);
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (ppDevices != IntPtr.Zero) Marshal.FreeCoTaskMem(ppDevices);
            if (attrs != null) Marshal.ReleaseComObject(attrs);
        }

        return list;
    }

    public List<CameraResolutionOption> GetSupportedResolutions()
    {
        lock (_cacheLock)
        {
            return new List<CameraResolutionOption>(_cachedResolutions);
        }
    }

    private List<CameraResolutionOption> ReadNativeResolutionsOnMta()
    {
        var map = new Dictionary<(int, int), CameraResolutionOption>();
        if (_reader == null) return new List<CameraResolutionOption>();
        for (uint idx = 0; idx < 256; idx++)
        {
            int hr = _reader.GetNativeMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, idx, out IMFMediaType? mt);
            if (hr < 0 || mt == null) break;
            try
            {
                if (ReadTypeSizeAndFps(mt, out int w, out int h, out double fps) && w >= 320 && h >= 240)
                {
                    Guid subKey = MF_MT_SUBTYPE;
                    mt.GetGUID(ref subKey, out Guid sub);
                    string fmtName = SubtypeToName(sub);
                    if (!map.TryGetValue((w, h), out var existing) || fps > existing.Fps + 0.5)
                    {
                        map[(w, h)] = new CameraResolutionOption { Width = w, Height = h, Fps = fps, NativeFormat = fmtName };
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(mt);
            }
        }

        return map.Values
            .OrderByDescending(r => r.Width * r.Height)
            .ThenByDescending(r => r.Fps)
            .ToList();
    }

    public bool Start(string symbolicLink, int preferredWidth = 1600, int preferredHeight = 1200, bool? enableHardwareMftOverride = null)
    {
        Stop();

        while (_mtaCommands.TryDequeue(out _)) { }
        lock (_cacheLock)
        {
            _cachedResolutions.Clear();
            _cachedProcAmp.Clear();
            _cachedCamCtrl.Clear();
        }

        using var readyEvent = new ManualResetEventSlim(false);
        bool startedOk = false;

        _running = true;
        _captureThread = new Thread(() => CaptureThreadMain(symbolicLink, preferredWidth, preferredHeight, enableHardwareMftOverride, readyEvent, ok => startedOk = ok))
        {
            IsBackground = true,
            Name = "MF-CameraCapture",
            Priority = ThreadPriority.AboveNormal
        };
        // CRITICAL: All Media Foundation COM objects (IMFMediaSource / IMFSourceReader / IMFSample)
        // MUST be created, read, and released on the SAME MTA thread to avoid STA->MTA E_NOINTERFACE marshaling failures!
        _captureThread.SetApartmentState(ApartmentState.MTA);
        _captureThread.Start();

        if (!readyEvent.Wait(6000))
        {
            ErrorOccurred?.Invoke("打开摄像头超时，请重新扫描设备");
            Stop();
            return false;
        }

        return startedOk;
    }

    private void CaptureThreadMain(string symbolicLink, int preferredWidth, int preferredHeight, bool? enableHardwareMftOverride, ManualResetEventSlim readyEvent, Action<bool> setResult)
    {
        IMFAttributes? srcAttrs = null;
        IMFAttributes? readerAttrs = null;
        IntPtr pSource = IntPtr.Zero;
        bool signaled = false;
        UsingHardwareGpu = false;

        void Signal(bool ok)
        {
            if (!signaled)
            {
                signaled = true;
                setResult(ok);
                readyEvent.Set();
            }
        }

        try
        {
            EnsureMfStarted();

            if (MFCreateAttributes(out srcAttrs, 2) < 0 || srcAttrs == null)
            {
                Signal(false);
                return;
            }
            Guid kType = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE;
            Guid vVid = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID;
            srcAttrs.SetGUID(ref kType, ref vVid);

            Guid kSym = MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK;
            srcAttrs.SetString(ref kSym, symbolicLink);

            int hr = MFCreateDeviceSource(srcAttrs, out pSource);
            if (hr < 0 || pSource == IntPtr.Zero)
            {
                ErrorOccurred?.Invoke($"无法打开摄像头设备 (hr=0x{hr:X8})");
                Signal(false);
                return;
            }

            _mediaSource = (IMFMediaSource)Marshal.GetObjectForIUnknown(pSource);
            Marshal.Release(pSource);
            pSource = IntPtr.Zero;

            // Enable hardware MFT transforms (Intel QSV / AMD VCN / NVIDIA NVDEC) on real GPUs;
            // automatically bypass on Microsoft Basic Software Display Adapter or when disabled by user!
            bool enableHwMft = enableHardwareMftOverride ?? SystemPerformanceProfiler.Current.AutoTuning.EnableCameraHardwareMft;
            if (SystemPerformanceProfiler.Current.PrimaryGpu.IsSoftware) enableHwMft = false;
            if (MFCreateAttributes(out readerAttrs, 3) >= 0 && readerAttrs != null)
            {
                if (enableHwMft)
                {
                    Guid kHw = MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS;
                    readerAttrs.SetUINT32(ref kHw, 1);
                }
                Guid kProc = MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING;
                readerAttrs.SetUINT32(ref kProc, 1);
                Guid kLowLat = MF_LOW_LATENCY;
                readerAttrs.SetUINT32(ref kLowLat, 1);
            }

            hr = MFCreateSourceReaderFromMediaSource(_mediaSource, readerAttrs, out _reader);
            if (hr < 0 || _reader == null)
            {
                ErrorOccurred?.Invoke($"创建视频读取器失败 (hr=0x{hr:X8})");
                Signal(false);
                return;
            }
            UsingHardwareGpu = enableHwMft;

            _reader.SetStreamSelection(MF_SOURCE_READER_FIRST_VIDEO_STREAM, true);

            // Step 1: Enumerate native resolutions and apply highest-FPS native media type (e.g. MJPG 30fps over YUY2 5fps!)
            var resolutions = ReadNativeResolutionsOnMta();
            lock (_cacheLock) { _cachedResolutions = resolutions; }

            var chosen = PickBestResolution(resolutions, preferredWidth, preferredHeight);
            int targetW = chosen?.Width ?? preferredWidth;
            int targetH = chosen?.Height ?? preferredHeight;
            ulong chosenRate = 0;

            if (chosen != null)
            {
                TryApplyBestNativeMediaType(targetW, targetH, out chosenRate);
            }

            // Step 2: Request RGB32 output WITH explicit MF_MT_FRAME_SIZE & MF_MT_FRAME_RATE so MF NEVER resets resolution back to default!
            bool convertedOk = false;
            if (TrySetOutputSubtype(MFVideoFormat_RGB32, targetW, targetH, chosenRate))
            {
                ReadActiveFormat();
                if (Width == targetW && Height == targetH)
                {
                    convertedOk = true;
                }
            }

            if (!convertedOk)
            {
                // Re-apply exact native media type and try YUY2/NV12/RGB24 with locked size, or keep fast native type
                TryApplyBestNativeMediaType(targetW, targetH, out chosenRate);
                if (!TrySetOutputSubtype(MFVideoFormat_YUY2, targetW, targetH, chosenRate) &&
                    !TrySetOutputSubtype(MFVideoFormat_NV12, targetW, targetH, chosenRate) &&
                    !TrySetOutputSubtype(MFVideoFormat_RGB24, targetW, targetH, chosenRate))
                {
                    // Re-apply native type cleanly (e.g. MJPG)
                    TryApplyBestNativeMediaType(targetW, targetH, out _);
                }
                ReadActiveFormat();
            }

            if (Width <= 0 || Height <= 0)
            {
                ErrorOccurred?.Invoke("无法读取摄像头有效分辨率");
                Signal(false);
                return;
            }

            CacheHardwarePropsOnMta();
            Signal(true);

            // Step 3: Stay on this exact same MTA thread for the entire ReadSample loop!
            CaptureLoop();
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke("启动摄像头异常: " + ex.Message);
            Signal(false);
        }
        finally
        {
            Signal(false);
            _running = false;
            UsingHardwareGpu = false;
            if (pSource != IntPtr.Zero) Marshal.Release(pSource);
            if (readerAttrs != null) Marshal.ReleaseComObject(readerAttrs);
            if (srcAttrs != null) Marshal.ReleaseComObject(srcAttrs);
            if (_reader != null)
            {
                try { Marshal.ReleaseComObject(_reader); } catch { }
                _reader = null;
            }
            if (_mediaSource != null)
            {
                try { _mediaSource.Shutdown(); } catch { }
                try { Marshal.ReleaseComObject(_mediaSource); } catch { }
                _mediaSource = null;
            }
        }
    }

    public void Stop()
    {
        _running = false;
        if (_captureThread != null && _captureThread.IsAlive)
        {
            _captureThread.Join(2500);
            _captureThread = null;
        }
    }

    public void Dispose() => Stop();

    #region Camera Hardware Controls (Brightness / Contrast / Exposure / Focus)

    private void CacheHardwarePropsOnMta()
    {
        int[] procIds = [0, 1]; // Brightness, Contrast
        int[] ctrlIds = [4, 6]; // Exposure, Focus

        lock (_cacheLock)
        {
            _cachedProcAmp.Clear();
            _cachedCamCtrl.Clear();

            if (_mediaSource is IAMVideoProcAmp amp)
            {
                foreach (int id in procIds)
                {
                    var r = new CameraPropRange();
                    if (amp.GetRange(id, out int min, out int max, out int step, out int def, out _) >= 0 &&
                        amp.Get(id, out int val, out int flags) >= 0)
                    {
                        r.Supported = true;
                        r.Min = min;
                        r.Max = max;
                        r.Step = Math.Max(1, step);
                        r.Default = def;
                        r.Current = val;
                        r.IsAuto = (flags & 1) != 0;
                    }
                    _cachedProcAmp[id] = r;
                }
            }

            if (_mediaSource is IAMCameraControl ctrl)
            {
                foreach (int id in ctrlIds)
                {
                    var r = new CameraPropRange();
                    if (ctrl.GetRange(id, out int min, out int max, out int step, out int def, out _) >= 0 &&
                        ctrl.Get(id, out int val, out int flags) >= 0)
                    {
                        r.Supported = true;
                        r.Min = min;
                        r.Max = max;
                        r.Step = Math.Max(1, step);
                        r.Default = def;
                        r.Current = val;
                        r.IsAuto = (flags & 1) != 0;
                    }
                    _cachedCamCtrl[id] = r;
                }
            }
        }
    }

    public CameraPropRange GetVideoProcAmp(int propId)
    {
        lock (_cacheLock)
        {
            return _cachedProcAmp.TryGetValue(propId, out var r) ? r : new CameraPropRange();
        }
    }

    public void SetVideoProcAmp(int propId, int value, bool auto = false)
    {
        _mtaCommands.Enqueue(() =>
        {
            if (_mediaSource is IAMVideoProcAmp amp) amp.Set(propId, value, auto ? 1 : 2);
        });
    }

    public CameraPropRange GetCameraControl(int propId)
    {
        lock (_cacheLock)
        {
            return _cachedCamCtrl.TryGetValue(propId, out var r) ? r : new CameraPropRange();
        }
    }

    public void SetCameraControl(int propId, int value, bool auto = false)
    {
        _mtaCommands.Enqueue(() =>
        {
            if (_mediaSource is IAMCameraControl ctrl) ctrl.Set(propId, value, auto ? 1 : 2);
        });
    }

    #endregion

    private static CameraResolutionOption? PickBestResolution(List<CameraResolutionOption> list, int prefW, int prefH)
    {
        if (list.Count == 0) return null;
        var exact = list.FirstOrDefault(r => r.Width == prefW && r.Height == prefH);
        if (exact != null) return exact;

        // 1. Respect requested aspect ratio first (default 4:3 for A4 classroom document cameras!)
        //    so 4:3 sensors NEVER accidentally crop to 16:9 when their native 4:3 mode is available.
        double targetRatio = prefH > 0 ? (double)prefW / prefH : (4.0 / 3.0);
        long targetArea = Math.Max(1, (long)prefW * prefH);

        var sameRatioSmooth = list
            .Where(r => r.Height > 0 &&
                        Math.Abs((double)r.Width / r.Height - targetRatio) < 0.08 &&
                        r.Fps >= 20 &&
                        r.Width <= Math.Max(2592, prefW))
            .OrderBy(r => Math.Abs((long)r.Width * r.Height - targetArea))
            .ThenByDescending(r => r.Fps)
            .FirstOrDefault();
        if (sameRatioSmooth != null) return sameRatioSmooth;

        var sameRatioAny = list
            .Where(r => r.Height > 0 && Math.Abs((double)r.Width / r.Height - targetRatio) < 0.08)
            .OrderByDescending(r => r.Fps)
            .ThenBy(r => Math.Abs((long)r.Width * r.Height - targetArea))
            .FirstOrDefault();
        if (sameRatioAny != null) return sameRatioAny;

        // 2. Fallback for 16:9-only webcams: smooth >=24fps Full-HD
        var smoothHd = list.Where(r => r.Fps >= 24 && r.Width <= 1920)
            .OrderByDescending(r => r.Width * r.Height)
            .ThenByDescending(r => r.Fps)
            .FirstOrDefault();
        if (smoothHd != null) return smoothHd;

        var fastAny = list.OrderByDescending(r => r.Fps).ThenByDescending(r => r.Width * r.Height).FirstOrDefault();
        return fastAny ?? list[0];
    }

    private void TryApplyBestNativeMediaType(int targetW, int targetH, out ulong chosenFrameRate)
    {
        chosenFrameRate = 0;
        if (_reader == null) return;
        IMFMediaType? bestMt = null;
        double bestScore = -1;
        ulong bestRate = 0;

        for (uint idx = 0; idx < 256; idx++)
        {
            if (_reader.GetNativeMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, idx, out IMFMediaType? mt) < 0 || mt == null)
                break;

            if (ReadTypeSizeAndFps(mt, out int w, out int h, out double fps) && w == targetW && h == targetH)
            {
                Guid subKey = MF_MT_SUBTYPE;
                mt.GetGUID(ref subKey, out Guid sub);

                // FPS is king! (30fps MJPG crushes 5fps YUY2 on USB 2.0 document cameras!)
                double fmtBonus = sub == MFVideoFormat_MJPG ? 45 :
                                  sub == MFVideoFormat_NV12 ? 40 :
                                  sub == MFVideoFormat_RGB32 ? 35 :
                                  sub == MFVideoFormat_YUY2 ? 25 :
                                  sub == MFVideoFormat_RGB24 ? 15 : 5;
                double score = fps * 100.0 + fmtBonus;

                if (score > bestScore)
                {
                    if (bestMt != null) Marshal.ReleaseComObject(bestMt);
                    bestMt = mt;
                    bestScore = score;
                    Guid kRate = MF_MT_FRAME_RATE;
                    if (mt.GetUINT64(ref kRate, out ulong rateVal) >= 0) bestRate = rateVal;
                    continue;
                }
            }
            Marshal.ReleaseComObject(mt);
        }

        if (bestMt != null)
        {
            chosenFrameRate = bestRate;
            try
            {
                _reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, bestMt);
            }
            finally
            {
                Marshal.ReleaseComObject(bestMt);
            }
        }
    }

    private bool TrySetOutputSubtype(Guid subtype, int targetW, int targetH, ulong targetRate)
    {
        if (_reader == null) return false;

        // Always lock MF_MT_FRAME_SIZE (and try MF_MT_FRAME_RATE first) so IMFSourceReader NEVER resets back to default native type #0!
        for (int pass = 0; pass < (targetRate != 0 ? 2 : 1); pass++)
        {
            IMFMediaType? outType = null;
            try
            {
                if (MFCreateMediaType(out outType) < 0 || outType == null) return false;
                Guid kMajor = MF_MT_MAJOR_TYPE;
                Guid vVideo = MFMediaType_Video;
                outType.SetGUID(ref kMajor, ref vVideo);

                Guid kSub = MF_MT_SUBTYPE;
                outType.SetGUID(ref kSub, ref subtype);

                if (targetW > 0 && targetH > 0)
                {
                    Guid kSize = MF_MT_FRAME_SIZE;
                    ulong packedSize = ((ulong)(uint)targetW << 32) | (uint)targetH;
                    outType.SetUINT64(ref kSize, packedSize);
                }

                if (pass == 0 && targetRate != 0)
                {
                    Guid kRate = MF_MT_FRAME_RATE;
                    outType.SetUINT64(ref kRate, targetRate);
                }

                if (_reader.SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, IntPtr.Zero, outType) >= 0)
                {
                    return true;
                }
            }
            finally
            {
                if (outType != null) Marshal.ReleaseComObject(outType);
            }
        }

        return false;
    }

    private void ReadActiveFormat()
    {
        if (_reader == null) return;
        if (_reader.GetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, out IMFMediaType? mt) >= 0 && mt != null)
        {
            try
            {
                ReadTypeSizeAndFps(mt, out int w, out int h, out _);
                Width = w;
                Height = h;

                Guid kSub = MF_MT_SUBTYPE;
                mt.GetGUID(ref kSub, out _activeSubtype);
                ActiveFormatName = SubtypeToName(_activeSubtype);

                Guid kStride = MF_MT_DEFAULT_STRIDE;
                if (mt.GetUINT32(ref kStride, out uint rawStride) >= 0 && rawStride != 0)
                {
                    Stride = unchecked((int)rawStride);
                }
                else
                {
                    Stride = _activeSubtype == MFVideoFormat_RGB32 ? Width * 4 :
                             _activeSubtype == MFVideoFormat_RGB24 ? Width * 3 :
                             _activeSubtype == MFVideoFormat_YUY2 ? Width * 2 :
                             _activeSubtype == MFVideoFormat_NV12 ? Width : Width * 4;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(mt);
            }
        }
    }

    private static bool ReadTypeSizeAndFps(IMFMediaType mt, out int w, out int h, out double fps)
    {
        w = 0; h = 0; fps = 30;
        Guid kSize = MF_MT_FRAME_SIZE;
        if (mt.GetUINT64(ref kSize, out ulong sizeVal) < 0) return false;
        w = (int)(sizeVal >> 32);
        h = (int)(sizeVal & 0xFFFFFFFF);
        Guid kRate = MF_MT_FRAME_RATE;
        if (mt.GetUINT64(ref kRate, out ulong rateVal) >= 0)
        {
            uint num = (uint)(rateVal >> 32);
            uint den = (uint)(rateVal & 0xFFFFFFFF);
            if (den > 0) fps = (double)num / den;
        }
        return true;
    }

    private static string SubtypeToName(Guid g)
    {
        if (g == MFVideoFormat_RGB32) return "RGB32";
        if (g == MFVideoFormat_YUY2) return "YUY2";
        if (g == MFVideoFormat_NV12) return "NV12";
        if (g == MFVideoFormat_RGB24) return "RGB24";
        if (g == MFVideoFormat_MJPG) return "MJPG";
        return g.ToString("N")[..8];
    }

    private void CaptureLoop()
    {
        int consecutiveErrors = 0;

        while (_running)
        {
            while (_mtaCommands.TryDequeue(out var cmd))
            {
                try { cmd(); } catch { }
            }

            IMFSourceReader? reader = _reader;
            if (reader == null) break;

            IMFSample? sample = null;
            IMFMediaBuffer? buffer = null;
            IMF2DBuffer? buffer2D = null;
            bool locked = false;
            bool locked2D = false;

            try
            {
                int hr = reader.ReadSample(
                    MF_SOURCE_READER_FIRST_VIDEO_STREAM,
                    0,
                    out _,
                    out uint flags,
                    out _,
                    out sample);

                if (hr < 0)
                {
                    consecutiveErrors++;
                    if (consecutiveErrors > 15)
                    {
                        ErrorOccurred?.Invoke($"摄像头采集流中断 (hr=0x{hr:X8})");
                        break;
                    }
                    Thread.Sleep(25);
                    continue;
                }

                consecutiveErrors = 0;

                if ((flags & 0x10) != 0) // MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED
                {
                    ReadActiveFormat();
                }

                if (sample == null)
                {
                    Thread.Sleep(5);
                    continue;
                }

                // Prefer direct GetBufferByIndex(0) + IMF2DBuffer.Lock2D for zero-copy Intel iGPU surface reads!
                int bufHr = sample.GetBufferByIndex(0, out buffer);
                if (bufHr < 0 || buffer == null)
                {
                    bufHr = sample.ConvertToContiguousBuffer(out buffer);
                }

                if (bufHr >= 0 && buffer != null)
                {
                    IntPtr srcPtr = IntPtr.Zero;
                    int curLen = 0;
                    int effectiveStride = Stride;

                    if (buffer is IMF2DBuffer b2d && b2d.Lock2D(out IntPtr scan0, out int pitch) >= 0 && scan0 != IntPtr.Zero)
                    {
                        buffer2D = b2d;
                        locked2D = true;
                        srcPtr = scan0;
                        effectiveStride = pitch;
                        curLen = Math.Abs(pitch) * Height * 2; // 2D surface guarantees full plane pitch
                    }
                    else if (buffer.Lock(out IntPtr flatPtr, out _, out int flatLen) >= 0 && flatPtr != IntPtr.Zero)
                    {
                        locked = true;
                        srcPtr = flatPtr;
                        curLen = flatLen;
                    }

                    if (srcPtr != IntPtr.Zero)
                    {
                        int w = Width;
                        int h = Height;
                        if (w > 0 && h > 0 && curLen > 0)
                        {
                            int outStride = w * 4;
                            int requiredBytes = outStride * h;
                            if (_frameBuffer == null || _frameBuffer.Length != requiredBytes)
                            {
                                _frameBuffer = new byte[requiredBytes];
                            }

                            if (ConvertSampleToOpaqueBgr32(srcPtr, curLen, _activeSubtype, w, h, effectiveStride, _frameBuffer))
                            {
                                FrameReady?.Invoke(_frameBuffer, w, h, outStride);
                            }
                            else
                            {
                                consecutiveErrors++;
                                if (consecutiveErrors == 10)
                                {
                                    ErrorOccurred?.Invoke($"暂不支持的画面格式: {ActiveFormatName} ({w}×{h}, len={curLen}, stride={effectiveStride})");
                                }
                            }
                        }
                    }
                }
                else
                {
                    consecutiveErrors++;
                    if (consecutiveErrors == 10)
                    {
                        ErrorOccurred?.Invoke($"读取视频缓冲区失败 (hr=0x{bufHr:X8})");
                    }
                }
            }
            catch (Exception ex)
            {
                consecutiveErrors++;
                if (consecutiveErrors == 10)
                {
                    ErrorOccurred?.Invoke($"视频帧解码异常: {ex.Message}");
                }
                Thread.Sleep(15);
            }
            finally
            {
                if (locked2D && buffer2D != null)
                {
                    try { buffer2D.Unlock2D(); } catch { }
                }
                if (locked && buffer != null)
                {
                    try { buffer.Unlock(); } catch { }
                }
                if (buffer != null) Marshal.ReleaseComObject(buffer);
                if (sample != null) Marshal.ReleaseComObject(sample);
            }
        }
    }

    private static bool ConvertSampleToOpaqueBgr32(IntPtr srcPtr, int curLen, Guid subtype, int w, int h, int srcStride, byte[] dstBgr32)
    {
        if (subtype == MFVideoFormat_RGB32 || subtype == MFVideoFormat_ARGB32)
        {
            int absStride = srcStride != 0 ? Math.Abs(srcStride) : w * 4;
            if (curLen < absStride * h)
            {
                if (curLen >= w * h * 4) absStride = w * 4;
                else return false;
            }
            bool bottomUp = srcStride < 0;
            int outStride = w * 4;

            unsafe
            {
                byte* srcBase = (byte*)srcPtr.ToPointer();
                fixed (byte* dstBase = dstBgr32)
                {
                    // Fast path: WPF PixelFormats.Bgr32 ignores byte 3 completely -> single bulk memcpy (<0.35ms for 1080p)!
                    if (!bottomUp && absStride == outStride)
                    {
                        long total = (long)outStride * h;
                        Buffer.MemoryCopy(srcBase, dstBase, total, total);
                    }
                    else
                    {
                        int vecLen = Vector<uint>.Count;
                        var alphaMask = new Vector<uint>(0xFF000000u);
                        for (int y = 0; y < h; y++)
                        {
                            int sy = bottomUp ? (h - 1 - y) : y;
                            uint* sRow = (uint*)(srcBase + (long)sy * absStride);
                            uint* dRow = (uint*)(dstBase + (long)y * outStride);
                            int x = 0;
                            for (; x <= w - vecLen; x += vecLen)
                            {
                                var v = Unsafe.ReadUnaligned<Vector<uint>>(sRow + x);
                                Unsafe.WriteUnaligned(dRow + x, v | alphaMask);
                            }
                            for (; x < w; x++)
                            {
                                dRow[x] = sRow[x] | 0xFF000000u;
                            }
                        }
                    }
                }
            }
            return true;
        }

        if (subtype == MFVideoFormat_YUY2)
        {
            int absStride = srcStride != 0 ? Math.Abs(srcStride) : w * 2;
            if (curLen < absStride * h)
            {
                if (curLen >= w * h * 2) absStride = w * 2;
                else return false;
            }
            int outStride = w * 4;

            unsafe
            {
                byte* srcBase = (byte*)srcPtr.ToPointer();
                fixed (byte* dstBase = dstBgr32)
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* s = srcBase + (long)y * absStride;
                        byte* d = dstBase + (long)y * outStride;
                        for (int x = 0; x < w - 1; x += 2)
                        {
                            int y0 = s[0] - 16;
                            int u = s[1] - 128;
                            int y1 = s[2] - 16;
                            int v = s[3] - 128;
                            s += 4;

                            int c0 = 298 * y0;
                            int c1 = 298 * y1;
                            int dB = 516 * u + 128;
                            int dG = -100 * u - 208 * v + 128;
                            int dR = 409 * v + 128;

                            d[0] = ClampByte((c0 + dB) >> 8);
                            d[1] = ClampByte((c0 + dG) >> 8);
                            d[2] = ClampByte((c0 + dR) >> 8);
                            d[3] = 255;

                            d[4] = ClampByte((c1 + dB) >> 8);
                            d[5] = ClampByte((c1 + dG) >> 8);
                            d[6] = ClampByte((c1 + dR) >> 8);
                            d[7] = 255;
                            d += 8;
                        }
                    }
                }
            }
            return true;
        }

        if (subtype == MFVideoFormat_NV12)
        {
            int yStride = srcStride != 0 ? Math.Abs(srcStride) : w;
            if (curLen < yStride * h * 3 / 2)
            {
                if (curLen >= w * h * 3 / 2) yStride = w;
                else return false;
            }
            int outStride = w * 4;

            unsafe
            {
                byte* yPlane = (byte*)srcPtr.ToPointer();
                byte* uvPlane = yPlane + (long)yStride * h;
                fixed (byte* dstBase = dstBgr32)
                {
                    for (int y = 0; y < h; y++)
                    {
                        byte* yRow = yPlane + (long)y * yStride;
                        byte* uvRow = uvPlane + (long)(y >> 1) * yStride;
                        byte* d = dstBase + (long)y * outStride;
                        for (int x = 0; x < w; x++)
                        {
                            int uvIdx = x & ~1;
                            int cy = 298 * (yRow[x] - 16);
                            int u = uvRow[uvIdx] - 128;
                            int v = uvRow[uvIdx + 1] - 128;

                            d[0] = ClampByte((cy + 516 * u + 128) >> 8);
                            d[1] = ClampByte((cy - 100 * u - 208 * v + 128) >> 8);
                            d[2] = ClampByte((cy + 409 * v + 128) >> 8);
                            d[3] = 255;
                            d += 4;
                        }
                    }
                }
            }
            return true;
        }

        if (subtype == MFVideoFormat_RGB24)
        {
            int absStride = srcStride != 0 ? Math.Abs(srcStride) : w * 3;
            if (curLen < absStride * h)
            {
                if (curLen >= w * h * 3) absStride = w * 3;
                else return false;
            }
            bool bottomUp = srcStride < 0;
            int outStride = w * 4;

            unsafe
            {
                byte* srcBase = (byte*)srcPtr.ToPointer();
                fixed (byte* dstBase = dstBgr32)
                {
                    for (int y = 0; y < h; y++)
                    {
                        int sy = bottomUp ? (h - 1 - y) : y;
                        byte* s = srcBase + (long)sy * absStride;
                        byte* d = dstBase + (long)y * outStride;
                        for (int x = 0; x < w; x++)
                        {
                            d[0] = s[0];
                            d[1] = s[1];
                            d[2] = s[2];
                            d[3] = 255;
                            s += 3;
                            d += 4;
                        }
                    }
                }
            }
            return true;
        }

        if (subtype == MFVideoFormat_MJPG)
        {
            try
            {
                byte[] jpegBytes = new byte[curLen];
                Marshal.Copy(srcPtr, jpegBytes, 0, curLen);
                using var ms = new MemoryStream(jpegBytes, writable: false);
                var decoder = new JpegBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0) return false;
                BitmapSource frame = decoder.Frames[0];
                if (frame.Format != PixelFormats.Bgr32)
                {
                    frame = new FormatConvertedBitmap(frame, PixelFormats.Bgr32, null, 0);
                }
                if (frame.PixelWidth == w && frame.PixelHeight == h)
                {
                    frame.CopyPixels(dstBgr32, w * 4, 0);
                    return true;
                }
            }
            catch
            {
            }
        }

        return false;
    }

    private static byte ClampByte(int v) => (byte)(v < 0 ? 0 : (v > 255 ? 255 : v));

    private static string GetAttrString(IMFAttributes attrs, Guid key)
    {
        if (attrs.GetAllocatedString(ref key, out IntPtr pStr, out _) >= 0 && pStr != IntPtr.Zero)
        {
            try { return Marshal.PtrToStringUni(pStr) ?? ""; }
            finally { Marshal.FreeCoTaskMem(pStr); }
        }
        return "";
    }

    #region Media Foundation P/Invoke & COM Definitions

    private const uint MF_SOURCE_READER_FIRST_VIDEO_STREAM = 0xFFFFFFFC;

    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE = new("C60AC5FE-252A-478F-A0EF-BC8FA5F7CAD3");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID = new("8AC3587A-4AE7-42D8-99E0-0A6013EEF90F");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME = new("60D0E559-52F8-4FA2-BBCE-ACDB34A8EC01");
    private static readonly Guid MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK = new("58F0AAD8-22BF-4F8A-BB3D-D2C4978C6E2F");

    private static readonly Guid MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING = new("FB394F3D-CCF1-42EE-BBB3-F9B845D5681D");
    private static readonly Guid MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING = new("0F1DA582-C536-4F1D-A73A-8C825F418193");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("A634A91C-822B-41B9-A494-4DE4643612B0");
    private static readonly Guid MF_SOURCE_READER_D3D_MANAGER = new("EC822DA2-E1E9-4B29-A0D8-563C719F5269");
    private static readonly Guid MF_LOW_LATENCY = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    private static readonly Guid MF_MT_MAJOR_TYPE = new("48EBA18E-F8C9-4687-BF11-0A74C9F96A8F");
    private static readonly Guid MF_MT_SUBTYPE = new("F7E34C9A-42E8-4714-B74B-CB29D72C35E5");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652C33D-D6B2-4012-B834-72030849A37D");
    private static readonly Guid MF_MT_FRAME_RATE = new("C459A2E8-3D2C-4E44-B132-FEE5156C7BB0");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");

    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_ARGB32 = new("00000015-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB24 = new("00000014-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_YUY2 = new("32595559-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_NV12 = new("3231564E-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_MJPG = new("47504A4D-0000-0010-8000-00AA00389B71");

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint dwFlags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes ppMFAttributes, uint cInitialSize);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType ppMFType);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateDXGIDeviceManager(out uint resetToken, out IMFDXGIDeviceManager ppDeviceManager);

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        [In] uint[]? pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("mf.dll", ExactSpelling = true)]
    private static extern int MFEnumDeviceSources(IMFAttributes pAttributes, out IntPtr pppSourceActivate, out int pcSourceActivate);

    [DllImport("mf.dll", ExactSpelling = true)]
    private static extern int MFCreateDeviceSource(IMFAttributes pAttributes, out IntPtr ppSource);

    [DllImport("mfreadwrite.dll", ExactSpelling = true)]
    private static extern int MFCreateSourceReaderFromMediaSource(IMFMediaSource pMediaSource, IMFAttributes? pAttributes, out IMFSourceReader ppSourceReader);

    [ComImport, Guid("2CD2D921-C447-44A7-A13C-4ADABFC247E3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
    }

    [ComImport, Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFActivate : IMFAttributes
    {
        #region IMFAttributes vtable slots (required in .NET COM interop!)
        [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(ref Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] new int DeleteItem(ref Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] new int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(ref Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        #endregion

        [PreserveSig] int ActivateObject(ref Guid riid, out IntPtr ppv);
        [PreserveSig] int ShutdownObject();
        [PreserveSig] int DetachObject();
    }

    [ComImport, Guid("44AE0FA8-EA31-4109-8D2E-4CAE4997C555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType : IMFAttributes
    {
        #region IMFAttributes vtable slots (required in .NET COM interop!)
        [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(ref Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] new int DeleteItem(ref Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] new int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(ref Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        #endregion

        [PreserveSig] int GetMajorType(out Guid pguidMajorType);
        [PreserveSig] int IsCompressedFormat(out bool pfCompressed);
        [PreserveSig] int IsEqual(IMFMediaType pIMediaType, out uint pdwFlags);
        [PreserveSig] int GetRepresentation(Guid guidRepresentation, out IntPtr ppvRepresentation);
        [PreserveSig] int FreeRepresentation(Guid guidRepresentation, IntPtr pvRepresentation);
    }

    [ComImport, Guid("279A808D-AEC7-40C8-9C6B-A6B492C78A66"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaSource
    {
        [PreserveSig] int GetEvent(uint dwFlags, out IntPtr ppEvent);
        [PreserveSig] int BeginGetEvent(IntPtr pCallback, IntPtr punkState);
        [PreserveSig] int EndGetEvent(IntPtr pResult, out IntPtr ppEvent);
        [PreserveSig] int QueueEvent(uint met, ref Guid guidExtendedType, int hrStatus, IntPtr pvValue);
        [PreserveSig] int GetCharacteristics(out uint pdwCharacteristics);
        [PreserveSig] int CreatePresentationDescriptor(out IntPtr ppPresentationDescriptor);
        [PreserveSig] int Start(IntPtr pPresentationDescriptor, IntPtr pguidTimeFormat, IntPtr pvarStartPosition);
        [PreserveSig] int Stop();
        [PreserveSig] int Pause();
        [PreserveSig] int Shutdown();
    }

    [ComImport, Guid("045FA593-8799-42B8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr ppbBuffer, out int pcbMaxLength, out int pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out int pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(int cbCurrentLength);
        [PreserveSig] int GetMaxLength(out int pcbMaxLength);
    }

    [ComImport, Guid("7DC9D5F9-9ED9-44EC-9BBF-0600BB589FBB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMF2DBuffer
    {
        [PreserveSig] int Lock2D(out IntPtr pbScanline0, out int plPitch);
        [PreserveSig] int Unlock2D();
        [PreserveSig] int GetScanline0AndPitch(out IntPtr pbScanline0, out int plPitch);
        [PreserveSig] int IsContiguousFormat(out bool pfIsContiguous);
        [PreserveSig] int GetContiguousLength(out uint pcbLength);
        [PreserveSig] int ContiguousCopyTo(IntPtr pbDestBuffer, uint cbDestBuffer);
        [PreserveSig] int ContiguousCopyFrom(IntPtr pbSrcBuffer, uint cbSrcBuffer);
    }

    [ComImport, Guid("EB533D5D-2DB6-40F8-97A9-494692014F07"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFDXGIDeviceManager
    {
        [PreserveSig] int CloseDeviceHandle(IntPtr hDevice);
        [PreserveSig] int GetVideoService(IntPtr hDevice, ref Guid riid, out IntPtr ppService);
        [PreserveSig] int LockDevice(IntPtr hDevice, ref Guid riid, out IntPtr ppUnkDevice, bool fBlock);
        [PreserveSig] int OpenDeviceHandle(out IntPtr phDevice);
        [PreserveSig] int ResetDevice(IntPtr pUnkDevice, uint resetToken);
        [PreserveSig] int TestDevice(IntPtr hDevice);
        [PreserveSig] int UnlockDevice(IntPtr hDevice, bool fSaveState);
    }

    [ComImport, Guid("9B7E4E00-342C-4106-A19F-4F2704F689F0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ID3D10Multithread
    {
        void Enter();
        void Leave();
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool SetMultithreadProtected([MarshalAs(UnmanagedType.Bool)] bool bMTProtect);
        [PreserveSig] [return: MarshalAs(UnmanagedType.Bool)] bool GetMultithreadProtected();
    }

    [ComImport, Guid("C40A00F2-B93A-4D80-AE8C-5A1C634F58E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample : IMFAttributes
    {
        #region IMFAttributes vtable slots (required in .NET COM interop!)
        [PreserveSig] new int GetItem(ref Guid guidKey, IntPtr pValue);
        [PreserveSig] new int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] new int CompareItem(ref Guid guidKey, IntPtr Value, out bool pbResult);
        [PreserveSig] new int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] new int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] new int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] new int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] new int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] new int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] new int GetString(ref Guid guidKey, [Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] new int GetAllocatedString(ref Guid guidKey, out IntPtr ppwszValue, out uint pcchLength);
        [PreserveSig] new int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] new int GetBlob(ref Guid guidKey, [Out] byte[] pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] new int GetAllocatedBlob(ref Guid guidKey, out IntPtr ppBuf, out uint pcbSize);
        [PreserveSig] new int GetUnknown(ref Guid guidKey, ref Guid riid, out IntPtr ppv);
        [PreserveSig] new int SetItem(ref Guid guidKey, IntPtr Value);
        [PreserveSig] new int DeleteItem(ref Guid guidKey);
        [PreserveSig] new int DeleteAllItems();
        [PreserveSig] new int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] new int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] new int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] new int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] new int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] new int SetBlob(ref Guid guidKey, [In] byte[] pBuf, uint cbBufSize);
        [PreserveSig] new int SetUnknown(ref Guid guidKey, [MarshalAs(UnmanagedType.IUnknown)] object pUnknown);
        [PreserveSig] new int LockStore();
        [PreserveSig] new int UnlockStore();
        [PreserveSig] new int GetCount(out uint pcItems);
        [PreserveSig] new int GetItemByIndex(uint unIndex, out Guid pguidKey, IntPtr pValue);
        [PreserveSig] new int CopyAllItems(IMFAttributes pDest);
        #endregion

        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
        [PreserveSig] int RemoveBufferByIndex(uint dwIndex);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint pcbTotalLength);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("70AE66F2-C809-4E4F-8915-BDCB406B7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        [PreserveSig] int GetStreamSelection(uint dwStreamIndex, out bool pfSelected);
        [PreserveSig] int SetStreamSelection(uint dwStreamIndex, bool fSelected);
        [PreserveSig] int GetNativeMediaType(uint dwStreamIndex, uint dwMediaTypeIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int GetCurrentMediaType(uint dwStreamIndex, out IMFMediaType ppMediaType);
        [PreserveSig] int SetCurrentMediaType(uint dwStreamIndex, IntPtr pdwReserved, IMFMediaType pMediaType);
        [PreserveSig] int SetCurrentPosition(ref Guid guidTimeFormat, IntPtr varPosition);
        [PreserveSig] int ReadSample(uint dwStreamIndex, uint dwControlFlags, out uint pdwActualStreamIndex, out uint pdwStreamFlags, out long pllTimestamp, out IMFSample ppSample);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int GetServiceForStream(uint dwStreamIndex, ref Guid guidService, ref Guid riid, out IntPtr ppvObject);
    }

    [ComImport, Guid("C6E13360-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMVideoProcAmp
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    [ComImport, Guid("C6E13370-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAMCameraControl
    {
        [PreserveSig] int GetRange(int Property, out int pMin, out int pMax, out int pSteppingDelta, out int pDefault, out int pCapsFlags);
        [PreserveSig] int Set(int Property, int lValue, int Flags);
        [PreserveSig] int Get(int Property, out int lValue, out int Flags);
    }

    #endregion
}
