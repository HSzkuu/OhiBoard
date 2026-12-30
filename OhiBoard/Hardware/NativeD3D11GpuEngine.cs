using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using OhiBoard.Services;

namespace OhiBoard.Hardware;

/// <summary>
/// Zero-dependency native Windows Direct3D 11 + Direct2D 1.1 + Direct3D 9Ex (D3DImage) GPU Engine.
/// Uses ONLY built-in OS libraries (d3d11.dll, d2d1.dll, d3d9.dll, dxgi.dll) — ZERO extra NuGet DLLs.
/// Provides:
/// 1. Shared VRAM D3D11->D3D9Ex->WPF D3DImage bridge for GPU-direct camera presentation (zero WriteableBitmap CPU double-copy).
/// 2. True hardware Direct2D 1.1 GPU vector rendering + D3D11 Event Query GPU fence benchmarking.
/// 3. Automatic safe degradation on Tier-0/software/headless adapters with zero exceptions leaking to callers.
/// </summary>
public sealed unsafe class NativeGpuContext : IDisposable
{
    private static readonly Lazy<NativeGpuContext> Singleton = new(() => new NativeGpuContext());
    public static NativeGpuContext Instance => Singleton.Value;

    private readonly object _sync = new();
    private IntPtr _d3d11Device;
    private IntPtr _d3d11Context;
    private IntPtr _dxgiDevice;
    private IntPtr _d2dFactory;
    private IntPtr _d2dDevice;
    private IntPtr _d3d9Ex;
    private IntPtr _d3d9DeviceEx;
    private bool _disposed;

    public bool IsAvailable { get; private set; }
    public bool HasDirect2D => IsAvailable && _d2dDevice != IntPtr.Zero && _d2dFactory != IntPtr.Zero;
    public bool HasD3DImageBridge => IsAvailable && _d3d9DeviceEx != IntPtr.Zero;
    public string StatusReason { get; private set; } = "Uninitialized";

    internal IntPtr D2DFactoryPtr => _d2dFactory;
    internal IntPtr D2DDevicePtr => _d2dDevice;
    internal IntPtr D3D11DevicePtr => _d3d11Device;
    internal IntPtr D3D11ContextPtr => _d3d11Context;
    internal object SyncRoot => _sync;

    private NativeGpuContext()
    {
        try
        {
            InitializeCore();
        }
        catch (Exception ex)
        {
            StatusReason = "InitException: " + ex.Message;
            IsAvailable = false;
            CleanupResources();
        }
    }

    private void InitializeCore()
    {
        if (SystemPerformanceProfiler.Current.PrimaryGpu.IsSoftware)
        {
            StatusReason = "SoftwareAdapterFallback";
            return;
        }

        // 1. Create Hardware Direct3D 11 Device with BGRA support (Win7/Win10 1809/1903+/Win11 compatible!)
        uint[] featureLevels = [0xB100, 0xB000, 0xA100, 0xA000, 0x9300]; // 11.1, 11.0, 10.1, 10.0, 9.3
        uint flags = 0x20; // D3D11_CREATE_DEVICE_BGRA_SUPPORT
        int hr;
        fixed (uint* pLevels = featureLevels)
        {
            hr = D3D11CreateDevice(
                IntPtr.Zero,
                1, // D3D_DRIVER_TYPE_HARDWARE
                IntPtr.Zero,
                flags,
                pLevels,
                (uint)featureLevels.Length,
                7, // D3D11_SDK_VERSION
                out _d3d11Device,
                out _,
                out _d3d11Context);
        }
        if (hr < 0 || _d3d11Device == IntPtr.Zero || _d3d11Context == IntPtr.Zero)
        {
            StatusReason = $"D3D11CreateDevice failed 0x{hr:X8}";
            return;
        }

        // 2. Query IDXGIDevice from ID3D11Device for Direct2D 1.1 binding
        Guid iidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
        hr = ComQueryInterface(_d3d11Device, ref iidDxgiDevice, out _dxgiDevice);
        if (hr >= 0 && _dxgiDevice != IntPtr.Zero)
        {
            // 3. Create Direct2D 1.1 Factory + Hardware ID2D1Device
            Guid iidD2dFactory1 = new("bb12d362-daee-4b9a-aa1d-14ba401cfa1f");
            var opts = new D2D1_FACTORY_OPTIONS { debugLevel = 0 };
            hr = D2D1CreateFactory(1 /* MULTI_THREADED */, ref iidD2dFactory1, ref opts, out _d2dFactory);
            if (hr >= 0 && _d2dFactory != IntPtr.Zero)
            {
                // ID2D1Factory1::CreateDevice = vtable slot 17
                var createDevice = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, out IntPtr, int>)GetVtbl(_d2dFactory, 17);
                createDevice(_d2dFactory, _dxgiDevice, out _d2dDevice);
            }
        }

        // 4. Create Direct3D 9Ex Device solely for DXGI Shared Surface -> WPF D3DImage zero-copy interop
        if (Direct3DCreate9Ex(32 /* D3D_SDK_VERSION */, out _d3d9Ex) >= 0 && _d3d9Ex != IntPtr.Zero)
        {
            IntPtr desktopHwnd = GetDesktopWindow();
            var pp = new D3DPRESENT_PARAMETERS
            {
                Windowed = 1,
                SwapEffect = 1, // D3DSWAPEFFECT_DISCARD
                hDeviceWindow = desktopHwnd,
                PresentationInterval = unchecked((int)0x80000000), // D3DPRESENT_INTERVAL_IMMEDIATE
                BackBufferFormat = 21, // D3DFMT_A8R8G8B8
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                BackBufferCount = 1
            };
            // IDirect3D9Ex::CreateDeviceEx = vtable slot 20
            var createDev9 = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, uint, D3DPRESENT_PARAMETERS*, IntPtr, out IntPtr, int>)GetVtbl(_d3d9Ex, 20);
            // D3DCREATE_HARDWARE_VERTEXPROCESSING (0x40) | D3DCREATE_MULTITHREADED (0x04) | D3DCREATE_FPU_PRESERVE (0x02)
            createDev9(_d3d9Ex, 0, 1 /* D3DDEVTYPE_HAL */, desktopHwnd, 0x46, &pp, IntPtr.Zero, out _d3d9DeviceEx);
        }

        IsAvailable = _d3d11Device != IntPtr.Zero && _d3d11Context != IntPtr.Zero;
        StatusReason = IsAvailable
            ? $"D3D11 OK (D2D1={HasDirect2D}, D3DImage={HasD3DImageBridge})"
            : "Unavailable";
    }

    public D3D11SharedSurface? CreateSharedSurface(int width, int height)
    {
        if (!HasD3DImageBridge || width <= 0 || height <= 0) return null;
        lock (_sync)
        {
            if (_disposed || !HasD3DImageBridge) return null;
            return D3D11SharedSurface.TryCreate(_d3d11Device, _d3d11Context, _d3d9DeviceEx, width, height);
        }
    }

    internal void ExecuteUnderLock(Action<IntPtr, IntPtr> action)
    {
        lock (_sync)
        {
            if (!_disposed && _d3d11Device != IntPtr.Zero && _d3d11Context != IntPtr.Zero)
            {
                action(_d3d11Device, _d3d11Context);
            }
        }
    }

    /// <summary>
    /// Runs a REAL hardware Direct2D 1.1 GPU 500-stroke (10,000-pt) antialiased Bezier rendering benchmark
    /// onto a 1920x1080 VRAM D3D11 texture, synchronized with a real D3D11 Event Query GPU fence!
    /// Returns true GPU render time in milliseconds, or -1 if hardware D2D1 is unavailable.
    /// </summary>
    public double RunRealD2DGpuStrokeBenchmark(int strokeCount = 500)
    {
        if (!HasDirect2D) return -1.0;

        lock (_sync)
        {
            if (_disposed || !HasDirect2D) return -1.0;

            IntPtr tex = IntPtr.Zero;
            IntPtr dxgiSurface = IntPtr.Zero;
            IntPtr d2dCtx = IntPtr.Zero;
            IntPtr d2dTarget = IntPtr.Zero;
            IntPtr brushMain = IntPtr.Zero;
            IntPtr brushHalo = IntPtr.Zero;
            IntPtr strokeStyle = IntPtr.Zero;
            IntPtr eventQuery = IntPtr.Zero;
            var geoms = new IntPtr[strokeCount];

            try
            {
                // 1. Allocate real 1920x1080 GPU VRAM RenderTarget texture
                var desc = new D3D11_TEXTURE2D_DESC
                {
                    Width = 1920,
                    Height = 1080,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                    SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                    Usage = 0, // D3D11_USAGE_DEFAULT (pure GPU VRAM)
                    BindFlags = 0x20 | 0x08, // RENDER_TARGET | SHADER_RESOURCE
                    CPUAccessFlags = 0,
                    MiscFlags = 0
                };
                var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_TEXTURE2D_DESC*, IntPtr, out IntPtr, int>)GetVtbl(_d3d11Device, 5);
                if (createTex2D(_d3d11Device, &desc, IntPtr.Zero, out tex) < 0 || tex == IntPtr.Zero) return -1.0;

                // 2. Bind Direct2D 1.1 hardware DeviceContext to VRAM IDXGISurface
                Guid iidDxgiSurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
                if (ComQueryInterface(tex, ref iidDxgiSurface, out dxgiSurface) < 0) return -1.0;

                var createD2DCtx = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)GetVtbl(_d2dDevice, 4);
                if (createD2DCtx(_d2dDevice, 0, out d2dCtx) < 0 || d2dCtx == IntPtr.Zero) return -1.0;

                var bmpProps = new D2D1_BITMAP_PROPERTIES1
                {
                    pixelFormat = new D2D1_PIXEL_FORMAT { format = 87, alphaMode = 1 /* PREMULTIPLIED */ },
                    dpiX = 96f,
                    dpiY = 96f,
                    bitmapOptions = 0x01 | 0x02, // TARGET | CANNOT_DRAW
                    colorContext = IntPtr.Zero
                };
                var createBmpFromDxgi = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, D2D1_BITMAP_PROPERTIES1*, out IntPtr, int>)GetVtbl(d2dCtx, 62);
                if (createBmpFromDxgi(d2dCtx, dxgiSurface, &bmpProps, out d2dTarget) < 0 || d2dTarget == IntPtr.Zero) return -1.0;

                var setTarget = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)GetVtbl(d2dCtx, 74);
                setTarget(d2dCtx, d2dTarget);

                // 3. Create GPU brushes & round stroke style
                var cMain = new D2D1_COLOR_F { r = 1f, g = 1f, b = 1f, a = 1f };
                var cHalo = new D2D1_COLOR_F { r = 1f, g = 1f, b = 1f, a = 0.25f };
                var createBrush = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, IntPtr, out IntPtr, int>)GetVtbl(d2dCtx, 8);
                if (createBrush(d2dCtx, &cMain, IntPtr.Zero, out brushMain) < 0) return -1.0;
                if (createBrush(d2dCtx, &cHalo, IntPtr.Zero, out brushHalo) < 0) return -1.0;

                var styleProps = new D2D1_STROKE_STYLE_PROPERTIES
                {
                    startCap = 2, // ROUND
                    endCap = 2,   // ROUND
                    dashCap = 2,
                    lineJoin = 2, // ROUND
                    miterLimit = 10f,
                    dashStyle = 0, // SOLID
                    dashOffset = 0f
                };
                var createStyle = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_STROKE_STYLE_PROPERTIES*, IntPtr, uint, out IntPtr, int>)GetVtbl(_d2dFactory, 11);
                createStyle(_d2dFactory, &styleProps, IntPtr.Zero, 0, out strokeStyle);

                // 4. Build 500 Direct2D PathGeometries (each 20 quadratic Bezier segments = 10,000 points)
                var createPath = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(_d2dFactory, 10);
                for (int s = 0; s < strokeCount; s++)
                {
                    if (createPath(_d2dFactory, out IntPtr pg) < 0 || pg == IntPtr.Zero) continue;
                    geoms[s] = pg;
                    var openSink = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)GetVtbl(pg, 17);
                    if (openSink(pg, out IntPtr sink) >= 0 && sink != IntPtr.Zero)
                    {
                        try
                        {
                            float bx = (s % 25) * 74f + 24f;
                            float by = (s / 25) * 52f + 24f;
                            var beginFig = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_POINT_2F, uint, void>)GetVtbl(sink, 5);
                            var addQuad = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_QUADRATIC_BEZIER_SEGMENT*, void>)GetVtbl(sink, 12);
                            var endFig = (delegate* unmanaged[Stdcall]<IntPtr, uint, void>)GetVtbl(sink, 8);
                            var closeSink = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtbl(sink, 9);

                            beginFig(sink, new D2D1_POINT_2F { x = bx, y = by }, 1 /* HOLLOW */);
                            for (int p = 1; p <= 20; p++)
                            {
                                float x = bx + p * 3.1f;
                                float y = by + MathF.Sin(p * 0.35f + s * 0.2f) * 12.0f;
                                var seg = new D2D1_QUADRATIC_BEZIER_SEGMENT
                                {
                                    point1 = new D2D1_POINT_2F { x = x - 1.5f, y = y + 3.0f },
                                    point2 = new D2D1_POINT_2F { x = x, y = y }
                                };
                                addQuad(sink, &seg);
                            }
                            endFig(sink, 0 /* OPEN */);
                            closeSink(sink);
                        }
                        finally
                        {
                            ComRelease(sink);
                        }
                    }
                }

                // 5. Create D3D11 Event Query Fence to wait for true GPU rasterization completion
                var qDesc = new D3D11_QUERY_DESC { Query = 0 /* D3D11_QUERY_EVENT */, MiscFlags = 0 };
                var createQuery = (delegate* unmanaged[Stdcall]<IntPtr, D3D11_QUERY_DESC*, out IntPtr, int>)GetVtbl(_d3d11Device, 24);
                createQuery(_d3d11Device, &qDesc, out eventQuery);

                var beginDraw = (delegate* unmanaged[Stdcall]<IntPtr, void>)GetVtbl(d2dCtx, 48);
                var clearFn = (delegate* unmanaged[Stdcall]<IntPtr, D2D1_COLOR_F*, void>)GetVtbl(d2dCtx, 47);
                var drawGeom = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, float, IntPtr, void>)GetVtbl(d2dCtx, 22);
                var endDraw = (delegate* unmanaged[Stdcall]<IntPtr, out ulong, out ulong, int>)GetVtbl(d2dCtx, 49);
                var ctxEnd = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void>)GetVtbl(_d3d11Context, 28);
                var ctxGetData = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void*, uint, uint, int>)GetVtbl(_d3d11Context, 29);
                var ctxFlush = (delegate* unmanaged[Stdcall]<IntPtr, void>)GetVtbl(_d3d11Context, 111);

                void ExecuteOneGpuPass()
                {
                    var clearCol = new D2D1_COLOR_F { r = 0.106f, g = 0.263f, b = 0.196f, a = 1f };
                    beginDraw(d2dCtx);
                    clearFn(d2dCtx, &clearCol);
                    for (int s = 0; s < strokeCount; s++)
                    {
                        if (geoms[s] == IntPtr.Zero) continue;
                        drawGeom(d2dCtx, geoms[s], brushHalo, 7.2f, strokeStyle);
                        drawGeom(d2dCtx, geoms[s], brushMain, 5.5f, strokeStyle);
                    }
                    endDraw(d2dCtx, out _, out _);
                    if (eventQuery != IntPtr.Zero)
                    {
                        ctxEnd(_d3d11Context, eventQuery);
                        ctxFlush(_d3d11Context);
                        int finished = 0;
                        int guard = 0;
                        while (ctxGetData(_d3d11Context, eventQuery, &finished, 4, 0) == 1 /* S_FALSE */ && guard++ < 200000)
                        {
                            Thread.SpinWait(40);
                        }
                    }
                    else
                    {
                        ctxFlush(_d3d11Context);
                    }
                }

                // Warmup 1 pass on GPU (compiles driver shaders/caches), then average 4 real GPU passes!
                ExecuteOneGpuPass();
                const int passes = 4;
                var sw = Stopwatch.StartNew();
                for (int i = 0; i < passes; i++)
                {
                    ExecuteOneGpuPass();
                }
                sw.Stop();
                return Math.Max(0.4, sw.Elapsed.TotalMilliseconds / passes);
            }
            catch
            {
                return -1.0;
            }
            finally
            {
                for (int i = 0; i < geoms.Length; i++) ComRelease(geoms[i]);
                ComRelease(eventQuery);
                ComRelease(strokeStyle);
                ComRelease(brushHalo);
                ComRelease(brushMain);
                ComRelease(d2dTarget);
                ComRelease(d2dCtx);
                ComRelease(dxgiSurface);
                ComRelease(tex);
            }
        }
    }

    /// <summary>
    /// Checks ID3D11Device::GetDeviceRemovedReason (vtable slot 39) to detect GPU TDR / driver resets cleanly.
    /// </summary>
    public bool IsDeviceLost()
    {
        if (!IsAvailable || _d3d11Device == IntPtr.Zero) return true;
        try
        {
            lock (_sync)
            {
                if (_disposed || _d3d11Device == IntPtr.Zero) return true;
                var getReason = (delegate* unmanaged[Stdcall]<IntPtr, int>)GetVtbl(_d3d11Device, 39);
                return getReason(_d3d11Device) != 0;
            }
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            IsAvailable = false;
            CleanupResources();
        }
    }

    private void CleanupResources()
    {
        ComRelease(_d3d9DeviceEx); _d3d9DeviceEx = IntPtr.Zero;
        ComRelease(_d3d9Ex); _d3d9Ex = IntPtr.Zero;
        ComRelease(_d2dDevice); _d2dDevice = IntPtr.Zero;
        ComRelease(_d2dFactory); _d2dFactory = IntPtr.Zero;
        ComRelease(_dxgiDevice); _dxgiDevice = IntPtr.Zero;
        ComRelease(_d3d11Context); _d3d11Context = IntPtr.Zero;
        ComRelease(_d3d11Device); _d3d11Device = IntPtr.Zero;
    }

    #region Native COM & P/Invoke Helpers

    internal static IntPtr GetVtbl(IntPtr comObj, int slot)
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comObj);
        return Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
    }

    internal static int ComQueryInterface(IntPtr comObj, ref Guid iid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (comObj == IntPtr.Zero) return unchecked((int)0x80004003);
        var qi = (delegate* unmanaged[Stdcall]<IntPtr, Guid*, out IntPtr, int>)GetVtbl(comObj, 0);
        fixed (Guid* pIid = &iid)
        {
            return qi(comObj, pIid, out result);
        }
    }

    internal static void ComRelease(IntPtr comObj)
    {
        if (comObj == IntPtr.Zero) return;
        try
        {
            var rel = (delegate* unmanaged[Stdcall]<IntPtr, uint>)GetVtbl(comObj, 2);
            rel(comObj);
        }
        catch { }
    }

    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(
        IntPtr pAdapter,
        uint driverType,
        IntPtr software,
        uint flags,
        uint* pFeatureLevels,
        uint featureLevels,
        uint sdkVersion,
        out IntPtr ppDevice,
        out uint pFeatureLevel,
        out IntPtr ppImmediateContext);

    [DllImport("d2d1.dll", ExactSpelling = true)]
    private static extern int D2D1CreateFactory(
        uint factoryType,
        ref Guid riid,
        ref D2D1_FACTORY_OPTIONS pFactoryOptions,
        out IntPtr ppIFactory);

    [DllImport("d3d9.dll", ExactSpelling = true)]
    private static extern int Direct3DCreate9Ex(uint sdkVersion, out IntPtr ppD3D);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDesktopWindow();

    [StructLayout(LayoutKind.Sequential)]
    internal struct DXGI_SAMPLE_DESC { public uint Count; public uint Quality; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_TEXTURE2D_DESC
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public DXGI_SAMPLE_DESC SampleDesc;
        public uint Usage, BindFlags, CPUAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct D3D11_QUERY_DESC { public uint Query; public uint MiscFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_FACTORY_OPTIONS { public uint debugLevel; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_PIXEL_FORMAT { public uint format; public uint alphaMode; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_BITMAP_PROPERTIES1
    {
        public D2D1_PIXEL_FORMAT pixelFormat;
        public float dpiX, dpiY;
        public uint bitmapOptions;
        public IntPtr colorContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_COLOR_F { public float r, g, b, a; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_POINT_2F { public float x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_QUADRATIC_BEZIER_SEGMENT { public D2D1_POINT_2F point1, point2; }

    [StructLayout(LayoutKind.Sequential)]
    private struct D2D1_STROKE_STYLE_PROPERTIES
    {
        public uint startCap, endCap, dashCap, lineJoin;
        public float miterLimit;
        public uint dashStyle;
        public float dashOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct D3DPRESENT_PARAMETERS
    {
        public uint BackBufferWidth, BackBufferHeight, BackBufferFormat, BackBufferCount;
        public uint MultiSampleType, MultiSampleQuality, SwapEffect;
        public IntPtr hDeviceWindow;
        public int Windowed, EnableAutoDepthStencil;
        public uint AutoDepthStencilFormat, Flags, FullScreen_RefreshRateInHz;
        public int PresentationInterval;
    }

    #endregion
}

/// <summary>
/// Shared GPU VRAM surface bridging Direct3D 11 texture directly into WPF D3DImage via DXGI shared handle.
/// Eliminates WPF CPU WriteableBitmap double-copy and dirty-region software staging!
/// </summary>
public sealed unsafe class D3D11SharedSurface : IDisposable
{
    private IntPtr _d3d11Tex;
    private IntPtr _d3d9Tex;
    private IntPtr _d3d9Surface;
    private bool _disposed;

    public int Width { get; }
    public int Height { get; }
    public D3DImage ImageSource { get; }
    public bool IsValid => !_disposed && _d3d11Tex != IntPtr.Zero && _d3d9Surface != IntPtr.Zero;
    internal IntPtr D3D11TexturePtr => _d3d11Tex;

    public bool PresentDirtyRect(Int32Rect dirtyRect)
    {
        if (!IsValid) return false;
        // During initial window creation / lock screen, DWM front buffer may transiently be unavailable:
        // GPU VRAM backing surface is still intact; IsFrontBufferAvailableChanged will present automatically!
        if (!ImageSource.IsFrontBufferAvailable) return true;
        int x = Math.Clamp(dirtyRect.X, 0, Width);
        int y = Math.Clamp(dirtyRect.Y, 0, Height);
        int w = Math.Clamp(dirtyRect.Width, 0, Width - x);
        int h = Math.Clamp(dirtyRect.Height, 0, Height - y);
        if (w <= 0 || h <= 0) return true;
        try
        {
            long t0 = RenderTelemetry.Enabled ? Stopwatch.GetTimestamp() : 0;
            ImageSource.Lock();
            try
            {
                ImageSource.AddDirtyRect(new Int32Rect(x, y, w, h));
            }
            finally
            {
                ImageSource.Unlock();
            }
            RenderTelemetry.NotifySubmit();
            if (RenderTelemetry.Enabled)
            {
                double lockMs = RenderTelemetry.TicksToMs(Stopwatch.GetTimestamp() - t0);
                var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.D2DPresent, frameId: RenderTelemetry.CurrentFrameId);
                ev.D3DImageLockMs = lockMs;
                ev.PresentMs = lockMs;
                ev.UpdatedPixels = (long)w * h;
                RenderTelemetry.Record(in ev);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private D3D11SharedSurface(int width, int height, IntPtr d3d11Tex, IntPtr d3d9Tex, IntPtr d3d9Surface)
    {
        Width = width;
        Height = height;
        _d3d11Tex = d3d11Tex;
        _d3d9Tex = d3d9Tex;
        _d3d9Surface = d3d9Surface;

        ImageSource = new D3DImage();
        ImageSource.IsFrontBufferAvailableChanged += (_, _) =>
        {
            if (!_disposed && ImageSource.IsFrontBufferAvailable)
            {
                BindBackBuffer();
                PresentDirtyRect(new Int32Rect(0, 0, Width, Height));
            }
        };
        BindBackBuffer();
    }

    internal static D3D11SharedSurface? TryCreate(IntPtr d3d11Device, IntPtr d3d11Ctx, IntPtr d3d9DeviceEx, int width, int height)
    {
        IntPtr tex11 = IntPtr.Zero;
        IntPtr dxgiRes = IntPtr.Zero;
        IntPtr tex9 = IntPtr.Zero;
        IntPtr surf9 = IntPtr.Zero;
        bool created = false;

        try
        {
            var desc = new NativeGpuContext.D3D11_TEXTURE2D_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = 87, // DXGI_FORMAT_B8G8R8A8_UNORM
                SampleDesc = new NativeGpuContext.DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
                Usage = 0, // D3D11_USAGE_DEFAULT
                BindFlags = 0x20 | 0x08, // RENDER_TARGET | SHADER_RESOURCE
                CPUAccessFlags = 0,
                MiscFlags = 0x02 // D3D11_RESOURCE_MISC_SHARED
            };

            var createTex2D = (delegate* unmanaged[Stdcall]<IntPtr, NativeGpuContext.D3D11_TEXTURE2D_DESC*, IntPtr, out IntPtr, int>)NativeGpuContext.GetVtbl(d3d11Device, 5);
            if (createTex2D(d3d11Device, &desc, IntPtr.Zero, out tex11) < 0 || tex11 == IntPtr.Zero)
                return null;

            // IDXGIResource::GetSharedHandle = vtable slot 8
            Guid iidDxgiRes = new("035f3ab4-482e-4e50-b41f-8a7f8bd8960b");
            if (NativeGpuContext.ComQueryInterface(tex11, ref iidDxgiRes, out dxgiRes) < 0 || dxgiRes == IntPtr.Zero)
                return null;

            var getShared = (delegate* unmanaged[Stdcall]<IntPtr, out IntPtr, int>)NativeGpuContext.GetVtbl(dxgiRes, 8);
            if (getShared(dxgiRes, out IntPtr sharedHandle) < 0 || sharedHandle == IntPtr.Zero)
                return null;

            // Open the exact same VRAM texture on D3D9Ex -> IDirect3DDevice9Ex::CreateTexture (slot 23)
            var createTex9 = (delegate* unmanaged[Stdcall]<IntPtr, uint, uint, uint, uint, uint, uint, out IntPtr, ref IntPtr, int>)NativeGpuContext.GetVtbl(d3d9DeviceEx, 23);
            // Usage = D3DUSAGE_RENDERTARGET (1), Format = D3DFMT_A8R8G8B8 (21), Pool = D3DPOOL_DEFAULT (0)
            if (createTex9(d3d9DeviceEx, (uint)width, (uint)height, 1, 1, 21, 0, out tex9, ref sharedHandle) < 0 || tex9 == IntPtr.Zero)
                return null;

            // IDirect3DTexture9::GetSurfaceLevel (slot 18)
            var getSurf = (delegate* unmanaged[Stdcall]<IntPtr, uint, out IntPtr, int>)NativeGpuContext.GetVtbl(tex9, 18);
            if (getSurf(tex9, 0, out surf9) < 0 || surf9 == IntPtr.Zero)
                return null;

            created = true;
            return new D3D11SharedSurface(width, height, tex11, tex9, surf9);
        }
        catch
        {
            return null;
        }
        finally
        {
            NativeGpuContext.ComRelease(dxgiRes);
            if (!created)
            {
                NativeGpuContext.ComRelease(surf9);
                NativeGpuContext.ComRelease(tex9);
                NativeGpuContext.ComRelease(tex11);
            }
        }
    }

    public void BindBackBuffer()
    {
        if (!IsValid) return;
        ImageSource.Lock();
        try
        {
            ImageSource.SetBackBuffer(D3DResourceType.IDirect3DSurface9, _d3d9Surface, enableSoftwareFallback: true);
        }
        finally
        {
            ImageSource.Unlock();
        }
    }

    /// <summary>
    /// Uploads BGRA32 camera frame directly to D3D11 GPU VRAM texture and notifies WPF D3DImage with zero CPU backbuffer double-copy.
    /// </summary>
    public bool UploadBgraFrameAndPresent(byte[] bgraPixels, int rowStride)
    {
        if (!IsValid || !ImageSource.IsFrontBufferAvailable || NativeGpuContext.Instance.IsDeviceLost()) return false;
        try
        {
            NativeGpuContext.Instance.ExecuteUnderLock((_, ctx) =>
            {
                fixed (byte* pData = bgraPixels)
                {
                    // ID3D11DeviceContext::UpdateSubresource (slot 48)
                    var updateSub = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, IntPtr, void*, uint, uint, void>)NativeGpuContext.GetVtbl(ctx, 48);
                    updateSub(ctx, _d3d11Tex, 0, IntPtr.Zero, pData, (uint)rowStride, 0);
                    // ID3D11DeviceContext::Flush (slot 111) so D3D9Ex/DWM reads the completed VRAM update immediately
                    var flush = (delegate* unmanaged[Stdcall]<IntPtr, void>)NativeGpuContext.GetVtbl(ctx, 111);
                    flush(ctx);
                }
            });

            ImageSource.Lock();
            try
            {
                ImageSource.AddDirtyRect(new Int32Rect(0, 0, Width, Height));
            }
            finally
            {
                ImageSource.Unlock();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            ImageSource.Lock();
            try { ImageSource.SetBackBuffer(D3DResourceType.IDirect3DSurface9, IntPtr.Zero); }
            finally { ImageSource.Unlock(); }
        }
        catch { }

        NativeGpuContext.ComRelease(_d3d9Surface); _d3d9Surface = IntPtr.Zero;
        NativeGpuContext.ComRelease(_d3d9Tex); _d3d9Tex = IntPtr.Zero;
        NativeGpuContext.ComRelease(_d3d11Tex); _d3d11Tex = IntPtr.Zero;
        // Flush deferred GPU destruction so DXGI shared-resource kernel handles release promptly
        try
        {
            NativeGpuContext.Instance.ExecuteUnderLock((_, ctx) =>
            {
                var flush = (delegate* unmanaged[Stdcall]<IntPtr, void>)NativeGpuContext.GetVtbl(ctx, 111);
                flush(ctx);
            });
        }
        catch { }
    }
}
