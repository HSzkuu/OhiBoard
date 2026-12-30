using System.Runtime.InteropServices;
using System.Windows;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace OhiBoard.Rendering.Direct3D11;

internal enum NativePointerDeviceKind
{
    Mouse = 0,
    Touch = 1,
    Pen = 2
}

internal readonly struct NativePointerEvent
{
    public readonly int PointerId;
    public readonly NativePointerDeviceKind Kind;
    public readonly Point ClientDip;
    public readonly Size ContactSizeDip;
    public readonly float? Pressure;
    public readonly bool Inverted;
    public readonly bool IsPrimaryButton;
    public readonly bool IsPanButton;

    public NativePointerEvent(
        int pointerId,
        NativePointerDeviceKind kind,
        Point clientDip,
        Size contactSizeDip,
        float? pressure,
        bool inverted,
        bool isPrimaryButton,
        bool isPanButton)
    {
        PointerId = pointerId;
        Kind = kind;
        ClientDip = clientDip;
        ContactSizeDip = contactSizeDip;
        Pressure = pressure;
        Inverted = inverted;
        IsPrimaryButton = isPrimaryButton;
        IsPanButton = isPanButton;
    }
}

/// <summary>
/// Native Win32 borderless HWND + DXGI 1.3 FLIP_DISCARD Waitable SwapChain host.
/// - Glued pixel-accurately directly BEHIND MainWindow (never activates or steals keyboard focus).
/// - Receives direct Win32 WM_POINTER* (Pen pressure/inverted, Multi-Touch contact size, 240Hz GetPointerInfoHistory)
///   and WM_MOUSEWHEEL events with ZERO WPF input pipeline overhead!
/// - Zero D3D9Ex, zero D3DImage.Lock!
/// </summary>
internal sealed class SwapChainPresenter : IDisposable
{
    private const string WindowClassName = "OhiBoard_D3D11SwapChainHost_v2";
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOZORDER = 0x0004;
    private const int MA_NOACTIVATE = 3;

    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_POINTERUPDATE = 0x0245;
    private const uint WM_POINTERDOWN = 0x0246;
    private const uint WM_POINTERUP = 0x0247;
    private const uint WM_POINTERCAPTURECHANGED = 0x024C;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_CAPTURECHANGED = 0x0215;

    private const int PT_TOUCH = 2;
    private const int PT_PEN = 3;
    private const int PT_MOUSE = 4;
    private const uint PEN_FLAG_INVERTED = 0x00000002;
    private const uint PEN_MASK_PRESSURE = 0x00000001;
    private const uint POINTER_FLAG_FIRSTBUTTON = 0x00000010;
    private const uint POINTER_FLAG_SECONDBUTTON = 0x00000020;
    private const uint POINTER_FLAG_THIRDBUTTON = 0x00000040;

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static bool _classRegistered;
    private static readonly object ClassLock = new();
    private readonly WndProcDelegate _wndProcKeepAlive;
    private readonly IntPtr _hwnd;
    private bool _disposed;
    private double _dpiScale = 1.0;

    // SwapChain resources (owned & accessed exclusively on the render thread once bound!)
    private IDXGISwapChain2? _swapChain;
    private ID3D11RenderTargetView? _rtv;
    private ID3D11Texture2D? _depthTex;
    private ID3D11DepthStencilView? _dsv;
    private IntPtr _waitableObject;
    private int _pixelWidth;
    private int _pixelHeight;

    // Native Win32 pointer/mouse input callbacks (invoked on UI thread hosting this HWND)
    public event Action<NativePointerEvent>? PointerDown;
    public event Action<NativePointerEvent, NativePointerEvent[]?, int>? PointerMove;
    public event Action<NativePointerEvent>? PointerUp;
    public event Action<NativePointerEvent>? PointerCaptureLost;
    public event Action<Point, int>? MouseWheel;

    private NativePointerEvent[] _historyScratch = new NativePointerEvent[32];
    private POINTER_INFO[] _rawHistoryScratch = new POINTER_INFO[32];

    public IntPtr Hwnd => _hwnd;
    public int PixelWidth => _pixelWidth;
    public int PixelHeight => _pixelHeight;
    public double DpiScale
    {
        get => Volatile.Read(ref _dpiScale);
        set => Volatile.Write(ref _dpiScale, value > 0.25 ? value : 1.0);
    }
    public bool HasSwapChain => _swapChain != null;
    public ID3D11RenderTargetView? RenderTargetView => _rtv;
    public ID3D11DepthStencilView? DepthStencilView => _dsv;

    public SwapChainPresenter(int initialWidthPx = 1280, int initialHeightPx = 720)
    {
        _wndProcKeepAlive = WndProc;
        EnsureWindowClassRegistered();

        _hwnd = CreateWindowEx(
            WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
            WindowClassName,
            "OhiBoard D3D11 Surface",
            WS_POPUP | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            0, 0, Math.Max(64, initialWidthPx), Math.Max(64, initialHeightPx),
            IntPtr.Zero, IntPtr.Zero, GetModuleHandle(null), IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Failed to create native D3D11 surface window (err={Marshal.GetLastWin32Error()}).");
        }

        // Store per-instance GCHandle in GWLP_USERDATA so static WndProc routes cleanly
        var handle = GCHandle.Alloc(this);
        SetWindowLongPtr(_hwnd, -21 /* GWLP_USERDATA */, GCHandle.ToIntPtr(handle));
    }

    /// <summary>
    /// Creates the DXGI 1.3 FLIP_DISCARD Waitable SwapChain on the render thread.
    /// </summary>
    public bool InitializeSwapChain(D3D11DeviceHost host, int widthPx, int heightPx, int maxFrameLatency = 1)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return false;
        int w = Math.Max(64, widthPx);
        int h = Math.Max(64, heightPx);

        try
        {
            ReleaseSwapChainResources();

            var desc = new SwapChainDescription1
            {
                Width = (uint)w,
                Height = (uint)h,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.FrameLatencyWaitableObject
            };

            using var sc1 = host.Factory.CreateSwapChainForHwnd(host.Device, _hwnd, desc);
            host.Factory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);

            _swapChain = sc1.QueryInterface<IDXGISwapChain2>();
            _swapChain.MaximumFrameLatency = (uint)Math.Clamp(maxFrameLatency, 1, 2);
            _waitableObject = _swapChain.FrameLatencyWaitableObject;

            CreateRenderTargets(host, w, h);
            return true;
        }
        catch
        {
            ReleaseSwapChainResources();
            return false;
        }
    }

    public bool ResizeSwapChain(D3D11DeviceHost host, int widthPx, int heightPx)
    {
        if (_disposed || _swapChain == null) return false;
        int w = Math.Max(64, widthPx);
        int h = Math.Max(64, heightPx);
        if (w == _pixelWidth && h == _pixelHeight && _rtv != null) return true;

        try
        {
            host.Context.OMSetRenderTargets(Array.Empty<ID3D11RenderTargetView>());
            _rtv?.Dispose(); _rtv = null;
            _dsv?.Dispose(); _dsv = null;
            _depthTex?.Dispose(); _depthTex = null;

            _swapChain.ResizeBuffers(2, (uint)w, (uint)h, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject);
            CreateRenderTargets(host, w, h);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void WaitForFrameSlot(uint timeoutMs = 40)
    {
        if (_waitableObject != IntPtr.Zero)
        {
            WaitForSingleObjectEx(_waitableObject, timeoutMs, true);
        }
    }

    public bool Present(uint syncInterval = 1)
    {
        if (_swapChain == null) return false;
        var hr = _swapChain.Present(syncInterval, PresentFlags.None);
        return hr.Success;
    }

    /// <summary>
    /// Repositions the native D3D11 HWND immediately BEHIND mainHwnd at the exact physical screen rect of BoardCanvas.
    /// Safe to call from the UI thread.
    /// </summary>
    public void SyncBoundsBehind(IntPtr mainHwnd, int screenX, int screenY, int widthPx, int heightPx, bool visible)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        uint flags = SWP_NOACTIVATE | (visible ? SWP_SHOWWINDOW : SWP_HIDEWINDOW);
        IntPtr insertAfter = mainHwnd != IntPtr.Zero ? mainHwnd : IntPtr.Zero;
        if (insertAfter == IntPtr.Zero) flags |= SWP_NOZORDER;
        SetWindowPos(_hwnd, insertAfter, screenX, screenY, Math.Max(1, widthPx), Math.Max(1, heightPx), flags);
    }

    public void SetVisible(bool visible)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        ShowWindow(_hwnd, visible ? 4 /* SW_SHOWNOACTIVATE */ : 0 /* SW_HIDE */);
    }

    private void CreateRenderTargets(D3D11DeviceHost host, int w, int h)
    {
        using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
        _rtv = host.Device.CreateRenderTargetView(backBuffer);

        var dsDesc = new Texture2DDescription(
            Format.D24_UNorm_S8_UInt,
            (uint)w,
            (uint)h,
            mipLevels: 1,
            arraySize: 1,
            bindFlags: BindFlags.DepthStencil);
        _depthTex = host.Device.CreateTexture2D(dsDesc);
        _dsv = host.Device.CreateDepthStencilView(_depthTex);
        _pixelWidth = w;
        _pixelHeight = h;
    }

    private void ReleaseSwapChainResources()
    {
        _rtv?.Dispose(); _rtv = null;
        _dsv?.Dispose(); _dsv = null;
        _depthTex?.Dispose(); _depthTex = null;
        if (_waitableObject != IntPtr.Zero)
        {
            CloseHandle(_waitableObject);
            _waitableObject = IntPtr.Zero;
        }
        _swapChain?.Dispose(); _swapChain = null;
        _pixelWidth = 0;
        _pixelHeight = 0;
    }

    public void ReleaseGpuOnRenderThread() => ReleaseSwapChainResources();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseSwapChainResources();

        if (_hwnd != IntPtr.Zero)
        {
            IntPtr ptr = GetWindowLongPtr(_hwnd, -21);
            if (ptr != IntPtr.Zero)
            {
                SetWindowLongPtr(_hwnd, -21, IntPtr.Zero);
                try { GCHandle.FromIntPtr(ptr).Free(); } catch { }
            }
            DestroyWindow(_hwnd);
        }
    }

    private static void EnsureWindowClassRegistered()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                style = 0,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProcRef),
                hInstance = GetModuleHandle(null),
                lpszClassName = WindowClassName
            };
            RegisterClassEx(ref wc);
            _classRegistered = true;
        }
    }

    private static readonly WndProcDelegate StaticWndProcRef = StaticWndProc;

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        IntPtr ptr = GetWindowLongPtr(hwnd, -21);
        if (ptr != IntPtr.Zero)
        {
            var handle = GCHandle.FromIntPtr(ptr);
            if (handle.IsAllocated && handle.Target is SwapChainPresenter self)
            {
                return self.WndProc(hwnd, msg, wParam, lParam);
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return (IntPtr)MA_NOACTIVATE;

            case WM_ERASEBKGND:
                return (IntPtr)1;

            case WM_POINTERDOWN:
            {
                uint pid = (uint)(wParam.ToInt64() & 0xFFFF);
                if (TryBuildPointerEvent(hwnd, pid, out var ev))
                {
                    PointerDown?.Invoke(ev);
                    return IntPtr.Zero;
                }
                break;
            }
            case WM_POINTERUPDATE:
            {
                uint pid = (uint)(wParam.ToInt64() & 0xFFFF);
                if (TryBuildPointerEvent(hwnd, pid, out var ev))
                {
                    int histCount = TryReadPointerHistory(hwnd, pid, ev.Kind, out var histArr);
                    PointerMove?.Invoke(ev, histArr, histCount);
                    return IntPtr.Zero;
                }
                break;
            }
            case WM_POINTERUP:
            {
                uint pid = (uint)(wParam.ToInt64() & 0xFFFF);
                if (TryBuildPointerEvent(hwnd, pid, out var ev))
                {
                    PointerUp?.Invoke(ev);
                    return IntPtr.Zero;
                }
                break;
            }
            case WM_POINTERCAPTURECHANGED:
            {
                uint pid = (uint)(wParam.ToInt64() & 0xFFFF);
                if (TryBuildPointerEvent(hwnd, pid, out var ev))
                {
                    PointerCaptureLost?.Invoke(ev);
                    return IntPtr.Zero;
                }
                break;
            }
            case WM_LBUTTONDOWN:
            case WM_RBUTTONDOWN:
            case WM_MBUTTONDOWN:
            {
                SetCapture(hwnd);
                Point dip = LParamToClientDip(lParam);
                bool pan = msg is WM_RBUTTONDOWN or WM_MBUTTONDOWN;
                PointerDown?.Invoke(new NativePointerEvent(0, NativePointerDeviceKind.Mouse, dip, default, null, false, msg == WM_LBUTTONDOWN, pan));
                return IntPtr.Zero;
            }
            case WM_MOUSEMOVE:
            {
                Point dip = LParamToClientDip(lParam);
                PointerMove?.Invoke(new NativePointerEvent(0, NativePointerDeviceKind.Mouse, dip, default, null, false, true, false), null, 0);
                return IntPtr.Zero;
            }
            case WM_LBUTTONUP:
            case WM_RBUTTONUP:
            case WM_MBUTTONUP:
            {
                ReleaseCapture();
                Point dip = LParamToClientDip(lParam);
                PointerUp?.Invoke(new NativePointerEvent(0, NativePointerDeviceKind.Mouse, dip, default, null, false, msg == WM_LBUTTONUP, msg != WM_LBUTTONUP));
                return IntPtr.Zero;
            }
            case WM_CAPTURECHANGED:
            {
                PointerCaptureLost?.Invoke(new NativePointerEvent(0, NativePointerDeviceKind.Mouse, default, default, null, false, false, false));
                return IntPtr.Zero;
            }
            case WM_MOUSEWHEEL:
            {
                int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                POINT pt = new() { X = (short)(lParam.ToInt64() & 0xFFFF), Y = (short)((lParam.ToInt64() >> 16) & 0xFFFF) };
                ScreenToClient(hwnd, ref pt);
                double invDpi = 1.0 / Volatile.Read(ref _dpiScale);
                MouseWheel?.Invoke(new Point(pt.X * invDpi, pt.Y * invDpi), delta);
                return IntPtr.Zero;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private Point LParamToClientDip(IntPtr lParam)
    {
        int x = (short)(lParam.ToInt64() & 0xFFFF);
        int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        double invDpi = 1.0 / Volatile.Read(ref _dpiScale);
        return new Point(x * invDpi, y * invDpi);
    }

    private bool TryBuildPointerEvent(IntPtr hwnd, uint pointerId, out NativePointerEvent ev)
    {
        ev = default;
        if (!GetPointerType(pointerId, out int pType)) return false;

        double invDpi = 1.0 / Volatile.Read(ref _dpiScale);
        if (pType == PT_PEN && GetPointerPenInfo(pointerId, out var penInfo))
        {
            POINT pt = penInfo.pointerInfo.ptPixelLocation;
            ScreenToClient(hwnd, ref pt);
            float? pressure = (penInfo.penMask & PEN_MASK_PRESSURE) != 0
                ? Math.Clamp(penInfo.pressure / 1024.0f, 0.05f, 1.0f)
                : null;
            bool inverted = (penInfo.penFlags & PEN_FLAG_INVERTED) != 0;
            ev = new NativePointerEvent(
                (int)pointerId,
                NativePointerDeviceKind.Pen,
                new Point(pt.X * invDpi, pt.Y * invDpi),
                default,
                pressure,
                inverted,
                isPrimaryButton: true,
                isPanButton: false);
            return true;
        }

        if (pType == PT_TOUCH && GetPointerTouchInfo(pointerId, out var touchInfo))
        {
            POINT pt = touchInfo.pointerInfo.ptPixelLocation;
            ScreenToClient(hwnd, ref pt);
            double cw = Math.Max(0, touchInfo.rcContact.Right - touchInfo.rcContact.Left) * invDpi;
            double ch = Math.Max(0, touchInfo.rcContact.Bottom - touchInfo.rcContact.Top) * invDpi;
            ev = new NativePointerEvent(
                (int)pointerId,
                NativePointerDeviceKind.Touch,
                new Point(pt.X * invDpi, pt.Y * invDpi),
                new Size(cw, ch),
                null,
                false,
                isPrimaryButton: true,
                isPanButton: false);
            return true;
        }

        if (pType == PT_MOUSE && GetPointerInfo(pointerId, out var info))
        {
            POINT pt = info.ptPixelLocation;
            ScreenToClient(hwnd, ref pt);
            bool primary = (info.pointerFlags & POINTER_FLAG_FIRSTBUTTON) != 0;
            bool pan = (info.pointerFlags & (POINTER_FLAG_SECONDBUTTON | POINTER_FLAG_THIRDBUTTON)) != 0;
            ev = new NativePointerEvent(
                (int)pointerId,
                NativePointerDeviceKind.Mouse,
                new Point(pt.X * invDpi, pt.Y * invDpi),
                default,
                null,
                false,
                primary,
                pan);
            return true;
        }

        return false;
    }

    private int TryReadPointerHistory(IntPtr hwnd, uint pointerId, NativePointerDeviceKind kind, out NativePointerEvent[]? history)
    {
        history = null;
        if (kind == NativePointerDeviceKind.Mouse) return 0;

        uint count = (uint)_rawHistoryScratch.Length;
        if (!GetPointerInfoHistory(pointerId, ref count, _rawHistoryScratch) || count <= 1)
            return 0;

        int n = (int)Math.Min(count, (uint)_historyScratch.Length);
        double invDpi = 1.0 / Volatile.Read(ref _dpiScale);
        // Win32 GetPointerInfoHistory returns newest-first -> reverse to chronological order!
        for (int i = 0; i < n; i++)
        {
            var raw = _rawHistoryScratch[n - 1 - i];
            POINT pt = raw.ptPixelLocation;
            ScreenToClient(hwnd, ref pt);
            _historyScratch[i] = new NativePointerEvent(
                (int)pointerId,
                kind,
                new Point(pt.X * invDpi, pt.Y * invDpi),
                default,
                null,
                false,
                true,
                false);
        }
        history = _historyScratch;
        return n;
    }

    #region Win32 P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_INFO
    {
        public int pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int InputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_TOUCH_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint touchFlags;
        public uint touchMask;
        public RECT rcContact;
        public RECT rcContactRaw;
        public uint orientation;
        public uint pressure;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(IntPtr hWnd, ref POINT lpPoint);
    [DllImport("user32.dll")] private static extern IntPtr SetCapture(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? lpModuleName);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObjectEx(IntPtr hHandle, uint dwMilliseconds, bool bAlertable);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("user32.dll")] private static extern bool GetPointerType(uint pointerId, out int pointerType);
    [DllImport("user32.dll")] private static extern bool GetPointerInfo(uint pointerId, out POINTER_INFO pointerInfo);
    [DllImport("user32.dll")] private static extern bool GetPointerTouchInfo(uint pointerId, out POINTER_TOUCH_INFO touchInfo);
    [DllImport("user32.dll")] private static extern bool GetPointerPenInfo(uint pointerId, out POINTER_PEN_INFO penInfo);
    [DllImport("user32.dll")] private static extern bool GetPointerInfoHistory(uint pointerId, ref uint entriesCount, [Out] POINTER_INFO[] pointerInfo);

    #endregion
}
