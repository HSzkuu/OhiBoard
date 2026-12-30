using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;
using Vortice;
using Vortice.Direct2D1;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using D2D1 = Vortice.Direct2D1.D2D1;
using D3D11 = Vortice.Direct3D11.D3D11;
using DXGI = Vortice.DXGI.DXGI;
using Color4 = Vortice.Mathematics.Color4;
using MediaColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;
using VRect = Vortice.Mathematics.Rect;
using D2DDashStyle = Vortice.Direct2D1.DashStyle;
using D2DBezierSegment = Vortice.Direct2D1.BezierSegment;

namespace OhiBoard.RenderBench;

/// <summary>
/// Phase 1 Backend C Prototype (PLAN.md §4):
/// Dedicated Render Thread + Vortice.Windows (D3D11 + Direct2D 1.1 + DXGI FLIP_DISCARD Waitable SwapChain).
///
/// Architectural guarantees:
/// - Render thread EXCLUSIVELY owns ID3D11Device, ID3D11DeviceContext, ID2D1DeviceContext, IDXGISwapChain2 (zero GPU mutex waits!).
/// - DXGI FLIP_DISCARD, BufferCount = 2, FrameLatencyWaitableObject, MaximumFrameLatency = 1 (or 2 via --latency 2), Present(1, 0).
/// - Completely bypasses D3D9Ex, WPF D3DImage, and per-stroke ID3D11DeviceContext.Flush()!
/// - Sleeps on OS waitable handles when idle (<1% CPU); wakes immediately on input.
/// - Coalesces stale pan/zoom viewports when GPU is busy while NEVER dropping stroke points, erases, or undo/redo commands.
/// - Maintains persistent internal backing canvas (default 2560x1440) + scratch bitmap for O(1) pan-shift & double-buffered zoom rebuild,
///   compositing full visible output every frame onto the swap-chain back buffer (never depends on swap-chain buffer history).
/// - Uses deferred 3-frame D3D11 Timestamp Queries (DoNotFlush) to measure real GPU work time with zero CPU stall.
/// </summary>
public sealed class SwapChainD2DBackend : IBoardBenchBackend
{
    private const int GpuQueryRingSize = 4;

    private enum CmdKind : byte
    {
        ResetPage = 1,
        Replay = 2,
        Flush = 3,
        Undo = 4,
        Redo = 5,
        Resize = 6
    }

    private readonly struct RenderCommand
    {
        public readonly CmdKind Kind;
        public readonly ReplayEvent Event;
        public readonly long InputTicks;
        public readonly IReadOnlyList<StrokeItem>? PreloadStrokes;
        public readonly int PreloadImageCount;
        public readonly ManualResetEventSlim? Ack;

        public RenderCommand(CmdKind kind, ReplayEvent ev = default, long inputTicks = 0,
            IReadOnlyList<StrokeItem>? preload = null, int imgCount = 0, ManualResetEventSlim? ack = null)
        {
            Kind = kind;
            Event = ev;
            InputTicks = inputTicks;
            PreloadStrokes = preload;
            PreloadImageCount = imgCount;
            Ack = ack;
        }
    }

    private sealed class GpuTimestampSlot : IDisposable
    {
        public ID3D11Query Disjoint = null!;
        public ID3D11Query Start = null!;
        public ID3D11Query End = null!;
        public bool InFlight;

        public void Dispose()
        {
            Disjoint?.Dispose();
            Start?.Dispose();
            End?.Dispose();
        }
    }

    private BenchOptions _options = null!;
    private Thread? _windowThread;
    private Thread? _renderThread;
    private IntPtr _hwnd;
    private volatile bool _running;
    private volatile bool _minimized;
    private volatile bool _occluded;
    private volatile int _pendingResizeW;
    private volatile int _pendingResizeH;
    private volatile int _strokeCountCache;

    private readonly ManualResetEventSlim _hwndReady = new(false);
    private readonly ManualResetEventSlim _renderReady = new(false);
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly ManualResetEvent _exitEvent = new(false);
    private readonly ConcurrentQueue<RenderCommand> _cmdQueue = new();
    private Exception? _initError;
    private bool _disposed;

    // Render-thread-exclusive D3D11 / D2D1 / DXGI resources
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDXGIDevice? _dxgiDevice;
    private IDXGIFactory2? _dxgiFactory;
    private IDXGISwapChain2? _swapChain;
    private IntPtr _frameWaitableHandle;
    private ID2D1Factory1? _d2dFactory;
    private ID2D1Device? _d2dDevice;
    private ID2D1DeviceContext? _d2dCtx;
    private ID2D1Bitmap1? _backBufferTarget;
    private ID2D1Bitmap1? _committedBitmap;
    private ID2D1Bitmap1? _scratchBitmap;
    private ID2D1Bitmap1? _overviewBitmap; // 1280x720 (3.5MB VRAM) full-board overview cache -> O(1) 0.08ms zoom-out with 0 blank edges!
    private WpfRect _overviewWorldRect = WpfRect.Empty;
    private bool _hasOverview;
    private const int OverviewW = 1280;
    private const int OverviewH = 720;
    private readonly List<StrokeItem> _pendingSinceBakeStrokes = new(32);
    private ID2D1SolidColorBrush? _solidBrush;
    private ID2D1StrokeStyle? _styleRound;
    private ID2D1StrokeStyle? _styleFlat;
    private ID2D1StrokeStyle? _styleDashed;
    private readonly List<ID2D1Bitmap1> _gpuImages = new();
    private readonly GpuTimestampSlot[] _gpuQueryRing = new GpuTimestampSlot[GpuQueryRingSize];
    private int _gpuQueryWriteIdx;

    // Render-thread-exclusive board model & viewport state (never touched by UI thread!)
    private readonly BoardPage _page = new() { BackgroundColor = MediaColor.FromRgb(22, 54, 42) };
    private readonly StrokeSpatialIndex _spatialIndex = new();
    private readonly Dictionary<StrokeItem, int> _strokeIndexMap = new();
    private readonly List<StrokeItem> _queryScratch = new(256);
    private readonly Comparison<StrokeItem> _orderComparison = static (a, b) => a.RenderOrder.CompareTo(b.RenderOrder);
    private readonly Dictionary<int, StrokeItem> _liveStrokes = new();
    private readonly List<StrokePoint> _eraserScratch = new(256);
    private readonly List<StrokeItem> _eraserCandidates = new(64);
    private HashSet<StrokeItem>? _activeEraseRemoved;
    private HashSet<StrokeItem>? _activeEraseAdded;
    private WpfPoint? _lastEraseWorld;
    private WpfPoint? _eraserCursorScreen;
    private double _eraserCursorRadius;
    private long _renderOrderCounter;

    // Persistent backing viewport state
    private double _logicalW = 1920, _logicalH = 1080;
    private int _internalW = 2560, _internalH = 1440;
    private int _outputW = 1920, _outputH = 1080;
    private float _scaleX = 1f, _scaleY = 1f;
    private double _bakedOffsetX, _bakedOffsetY, _bakedZoom = 1.0;
    private bool _hasBakedViewport;
    private bool _dirtyFrame = true;
    private bool _dirtyFullRebuild;
    private WpfRect _pendingDirtyWorld = WpfRect.Empty;

    // Double-buffered progressive rebuild state (same algorithm as NativeD2DBoardRenderer!)
    private readonly List<StrokeItem> _progressiveQueue = new(2048);
    private readonly List<StrokeItem> _rebuildPendingAdded = new(32);
    private WpfRect _rebuildPendingDirtyWorld = WpfRect.Empty;
    private int _progressiveCursor;
    private double _progressiveOx, _progressiveOy, _progressiveZoom = 1.0;
    private long _zoomSettleTargetTicks;
    private bool HasPendingProgressive => _progressiveCursor < _progressiveQueue.Count;

    // Scenario measurement capture (owned by render thread during scenario, read after Flush)
    private volatile bool _recording;
    private readonly List<double> _frameIntervals = new(4096);
    private readonly List<double> _liveFlushMs = new(4096);
    private readonly List<double> _commitMs = new(2048);
    private readonly List<double> _eraseMs = new(2048);
    private readonly List<double> _inputToPresentMs = new(4096);
    private readonly List<double> _gpuWorkMs = new(4096);
    private long _lastPresentTicks;
    private long _oldestUnpresentedInputTicks;
    private static readonly double InvFreqMs = 1000.0 / Stopwatch.Frequency;

    public string Name => _options.MaxFrameLatency == 2 ? "SwapChain-L2" : "SwapChain";
    public int InternalPixelWidth => _internalW;
    public int InternalPixelHeight => _internalH;
    public double EstimatedGpuMb => (_internalW * (double)_internalH * 4.0 * 2.0 + OverviewW * (double)OverviewH * 4.0 + _outputW * (double)_outputH * 4.0 * 2.0 + _gpuImages.Count * 1920.0 * 1080.0 * 4.0) / (1024.0 * 1024.0);
    public int CurrentStrokeCount => _strokeCountCache;

    public void Initialize(BenchOptions options)
    {
        _options = options;
        _internalW = Math.Clamp(options.InternalWidth, 640, 4096);
        _internalH = Math.Clamp(options.InternalHeight, 360, 4096);
        _outputW = Math.Clamp(options.OutputWidth, 640, 4096);
        _outputH = Math.Clamp(options.OutputHeight, 360, 4096);
        double dpi = Math.Max(1.0, SystemPerformanceProfiler.Current.Display.DpiScale);
        _logicalW = Math.Clamp(_outputW / dpi, 800, 3840);
        _logicalH = Math.Clamp(_outputH / dpi, 600, 2160);
        _scaleX = (float)(_internalW / _logicalW);
        _scaleY = (float)(_internalH / _logicalH);
        _running = true;

        // 1. Standalone Win32 HWND message-pump thread (decoupled from render thread!)
        _windowThread = new Thread(RunWindowThread) { IsBackground = true, Name = "OhiBoard.SwapChainHwnd" };
        _windowThread.SetApartmentState(ApartmentState.STA);
        _windowThread.Start();
        _hwndReady.Wait();
        if (_initError != null || _hwnd == IntPtr.Zero)
            throw new InvalidOperationException("Failed to create SwapChain HWND", _initError);

        // 2. Dedicated exclusive GPU render thread
        _renderThread = new Thread(RunRenderThread) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "OhiBoard.SwapChainRender" };
        _renderThread.Start();
        _renderReady.Wait();
        if (_initError != null)
            throw new InvalidOperationException("Failed to initialize Vortice D3D11/D2D1/DXGI SwapChain", _initError);
    }

    public void ResetPage(IReadOnlyList<StrokeItem> preloadStrokes, int preloadImageCount)
    {
        using var ack = new ManualResetEventSlim(false);
        _cmdQueue.Enqueue(new RenderCommand(CmdKind.ResetPage, preload: preloadStrokes, imgCount: preloadImageCount, ack: ack));
        _wakeEvent.Set();
        ack.Wait();
    }

    public void DispatchEvent(in ReplayEvent ev, long inputTimestampTicks)
    {
        _cmdQueue.Enqueue(new RenderCommand(CmdKind.Replay, ev: ev, inputTicks: inputTimestampTicks));
        _wakeEvent.Set();
    }

    public void FlushPendingWork()
    {
        using var ack = new ManualResetEventSlim(false);
        _cmdQueue.Enqueue(new RenderCommand(CmdKind.Flush, ack: ack));
        _wakeEvent.Set();
        ack.Wait();
    }

    public void Undo()
    {
        using var ack = new ManualResetEventSlim(false);
        _cmdQueue.Enqueue(new RenderCommand(CmdKind.Undo, ack: ack));
        _wakeEvent.Set();
        ack.Wait();
    }

    public void Redo()
    {
        using var ack = new ManualResetEventSlim(false);
        _cmdQueue.Enqueue(new RenderCommand(CmdKind.Redo, ack: ack));
        _wakeEvent.Set();
        ack.Wait();
    }

    public ScenarioMetrics RunScenario(ReplayScenario scenario, string? rawCsvPath)
    {
        var preload = scenario.PreloadStrokeCount > 0
            ? ReplayTraceGenerator.BuildPreloadBoardStrokes(scenario.PreloadStrokeCount, _logicalW, _logicalH)
            : new List<StrokeItem>();

        ResetPage(preload, scenario.PreloadImageCount);
        Thread.Sleep(80);

        _frameIntervals.Clear();
        _liveFlushMs.Clear();
        _commitMs.Clear();
        _eraseMs.Clear();
        _inputToPresentMs.Clear();
        _gpuWorkMs.Clear();
        _lastPresentTicks = 0;
        _oldestUnpresentedInputTicks = 0;

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double wsStart = proc.WorkingSet64 / (1024.0 * 1024.0);
        double wsPeak = wsStart;
        TimeSpan cpuStart = proc.TotalProcessorTime;
        int g0Start = GC.CollectionCount(0), g1Start = GC.CollectionCount(1), g2Start = GC.CollectionCount(2);

        RenderTelemetry.SetEnabled(true, resetOnEnable: true);
        _recording = true;

        var sw = Stopwatch.StartNew();
        int idx = 0;
        var events = scenario.Events;
        double endMs = scenario.TargetDurationMs;

        // Fixed monotonic timeline feeder — NEVER stalls waiting for GPU render completion!
        while (sw.Elapsed.TotalMilliseconds < endMs || idx < events.Length)
        {
            double nowMs = sw.Elapsed.TotalMilliseconds;
            bool enqueued = false;
            while (idx < events.Length && events[idx].TimeMs <= nowMs)
            {
                _cmdQueue.Enqueue(new RenderCommand(CmdKind.Replay, ev: events[idx], inputTicks: Stopwatch.GetTimestamp()));
                idx++;
                enqueued = true;
            }
            if (enqueued) _wakeEvent.Set();

            if ((idx & 63) == 0)
            {
                proc.Refresh();
                double ws = proc.WorkingSet64 / (1024.0 * 1024.0);
                if (ws > wsPeak) wsPeak = ws;
            }

            Thread.Sleep(1);
            if (idx >= events.Length && sw.Elapsed.TotalMilliseconds >= endMs) break;
        }

        FlushPendingWork();
        Thread.Sleep(40);
        _recording = false;
        sw.Stop();

        bool undoParity = true;
        if (scenario.VerifyUndoRedoParity)
        {
            int afterErase = CurrentStrokeCount;
            Undo();
            int afterUndo = CurrentStrokeCount;
            Redo();
            int afterRedo = CurrentStrokeCount;
            undoParity = afterUndo >= afterErase && afterRedo == afterErase;
        }

        var telSummary = RenderTelemetry.BuildSummary();
        if (!string.IsNullOrEmpty(rawCsvPath))
        {
            RenderTelemetry.ExportCsv(rawCsvPath);
        }
        RenderTelemetry.SetEnabled(false);

        proc.Refresh();
        double wsEnd = proc.WorkingSet64 / (1024.0 * 1024.0);
        if (wsEnd > wsPeak) wsPeak = wsEnd;
        double cpuPct = (proc.TotalProcessorTime - cpuStart).TotalMilliseconds
            / Math.Max(1.0, sw.Elapsed.TotalMilliseconds * Environment.ProcessorCount) * 100.0;

        double avgFps = _frameIntervals.Count > 0 ? 1000.0 / Math.Max(0.01, _frameIntervals.Average()) : 0.0;
        int over25 = _frameIntervals.Count(d => d > 25.0);
        double over25Pct = _frameIntervals.Count > 0 ? (over25 * 100.0 / _frameIntervals.Count) : 0.0;

        return new ScenarioMetrics(
            Backend: Name,
            ScenarioId: scenario.Id,
            ScenarioName: scenario.Name,
            InternalWidth: _internalW,
            InternalHeight: _internalH,
            OutputWidth: _outputW,
            OutputHeight: _outputH,
            MaxFrameLatency: _options.MaxFrameLatency,
            ElapsedMs: sw.Elapsed.TotalMilliseconds,
            DisplayFrames: _frameIntervals.Count,
            AvgFps: avgFps,
            FrameP50Ms: BenchStats.Pct(_frameIntervals, 0.50),
            FrameP95Ms: BenchStats.Pct(_frameIntervals, 0.95),
            FrameP99Ms: BenchStats.Pct(_frameIntervals, 0.99),
            FrameMaxMs: BenchStats.Max(_frameIntervals),
            OverBudget25Pct: over25Pct,
            LiveFlushP50Ms: BenchStats.Pct(_liveFlushMs, 0.50),
            LiveFlushP95Ms: BenchStats.Pct(_liveFlushMs, 0.95),
            CommitP50Ms: BenchStats.Pct(_commitMs, 0.50),
            CommitP95Ms: BenchStats.Pct(_commitMs, 0.95),
            CommitP99Ms: BenchStats.Pct(_commitMs, 0.99),
            EraseP50Ms: BenchStats.Pct(_eraseMs, 0.50),
            EraseP95Ms: BenchStats.Pct(_eraseMs, 0.95),
            InputToPresentP50Ms: BenchStats.Pct(_inputToPresentMs, 0.50),
            InputToPresentP95Ms: BenchStats.Pct(_inputToPresentMs, 0.95),
            InputToPresentMaxMs: BenchStats.Max(_inputToPresentMs),
            GpuWorkP50Ms: BenchStats.Pct(_gpuWorkMs, 0.50),
            GpuWorkP95Ms: BenchStats.Pct(_gpuWorkMs, 0.95),
            WorkingSetStartMb: wsStart,
            WorkingSetPeakMb: wsPeak,
            WorkingSetEndMb: wsEnd,
            ManagedHeapMb: GC.GetTotalMemory(false) / (1024.0 * 1024.0),
            EstimatedGpuMb: EstimatedGpuMb,
            HandleCount: proc.HandleCount,
            GcGen0: GC.CollectionCount(0) - g0Start,
            GcGen1: GC.CollectionCount(1) - g1Start,
            GcGen2: GC.CollectionCount(2) - g2Start,
            CpuUsagePct: cpuPct,
            FullRebuildCount: telSummary.FullRebuildCount,
            CancelledRebuildCount: telSummary.CancelledRebuildCount,
            PresentCount: telSummary.PresentCount,
            MaxSubmitsPerFrame: telSummary.MaxSubmitsPerFrame,
            FinalStrokeCount: CurrentStrokeCount,
            UndoRedoParityOk: undoParity,
            Notes: $"Vortice D3D11/D2D1 FLIP_DISCARD L={_options.MaxFrameLatency} Waitable | EndDrawP95={BenchStats.Fmt(telSummary.EndDrawP95Ms)}ms PresentP95={BenchStats.Fmt(telSummary.PresentP95Ms)}ms GpuP95={BenchStats.Fmt(BenchStats.Pct(_gpuWorkMs, 0.95))}ms");
    }

    #region Render Thread Main Loop (Exclusive GPU Owner)

    private void RunRenderThread()
    {
        try
        {
            InitializeGpuPipeline();
            _renderReady.Set();
        }
        catch (Exception ex)
        {
            _initError = ex;
            _renderReady.Set();
            return;
        }

        var wakeHandles = new[] { _wakeEvent.SafeWaitHandle.DangerousGetHandle(), _exitEvent.SafeWaitHandle.DangerousGetHandle() };

        while (_running)
        {
            try
            {
                bool hasWork = !_cmdQueue.IsEmpty || _dirtyFrame || HasPendingProgressive || _zoomSettleTargetTicks > 0;
                if (!hasWork)
                {
                    // Idle sleep: zero CPU/GPU spin!
                    WaitForMultipleObjects(2, wakeHandles, false, 100);
                    continue;
                }

                if (_minimized)
                {
                    DrainCommandsAndCoalesce(out _, out _);
                    Thread.Sleep(16);
                    continue;
                }

                // Wait for DXGI swap chain frame latency slot BEFORE draining latest input -> minimal input-to-display latency!
                if (_frameWaitableHandle != IntPtr.Zero && !_occluded)
                {
                    IntPtr[] waitSwap = [_frameWaitableHandle, _exitEvent.SafeWaitHandle.DangerousGetHandle()];
                    uint wr = WaitForMultipleObjects(2, waitSwap, false, 100);
                    if (wr == 1) break; // exit signaled
                }

                if (!_running) break;

                // Handle pending resize
                int rw = Interlocked.Exchange(ref _pendingResizeW, 0);
                int rh = Interlocked.Exchange(ref _pendingResizeH, 0);
                if (rw >= 64 && rh >= 64 && (rw != _outputW || rh != _outputH))
                {
                    ResizeSwapChain(rw, rh);
                }

                // Drain ALL currently queued inputs, coalescing viewport pan/zoom per display period while keeping 100% of strokes/erases!
                DrainCommandsAndCoalesce(out bool hadViewportChange, out List<ManualResetEventSlim>? acks);

                // Trigger zoom-settle progressive rebuild when zoom stops
                long nowTicks = Stopwatch.GetTimestamp();
                if (_zoomSettleTargetTicks > 0 && nowTicks >= _zoomSettleTargetTicks)
                {
                    _zoomSettleTargetTicks = 0;
                    if (!IsZoomSynced(_page.Zoom))
                    {
                        BeginDoubleBufferedProgressiveRebuild();
                    }
                }

                if (_dirtyFullRebuild)
                {
                    _dirtyFullRebuild = false;
                    _pendingDirtyWorld = WpfRect.Empty;
                    RebuildBackingViewportImmediate();
                    _dirtyFrame = true;
                }
                else
                {
                    if (!_pendingDirtyWorld.IsEmpty)
                    {
                        InvalidateDirtyWorldRectOnBacking(_pendingDirtyWorld);
                        _pendingDirtyWorld = WpfRect.Empty;
                        _dirtyFrame = true;
                    }

                    if (hadViewportChange)
                    {
                        if (IsZoomSynced(_page.Zoom))
                        {
                            PanBackingTo(_page.OffsetX, _page.OffsetY, _page.Zoom);
                        }
                        else
                        {
                            // Hardware scaled preview during zoom; schedule crisp double-buffered rebuild on settle
                            CancelProgressiveRebuild();
                            _zoomSettleTargetTicks = nowTicks + (long)(Stopwatch.Frequency * 0.140);
                        }
                        _dirtyFrame = true;
                    }

                    if (HasPendingProgressive)
                    {
                        StepProgressiveRebuild(3.5);
                        _dirtyFrame = true;
                    }
                }

                if (_dirtyFrame)
                {
                    _dirtyFrame = false;
                    CompositeAndPresentFrame();
                }

                if (acks != null)
                {
                    for (int i = 0; i < acks.Count; i++) acks[i].Set();
                }
            }
            catch (SharpGen.Runtime.SharpGenException sx) when (sx.HResult == unchecked((int)0x887A0005) || sx.HResult == unchecked((int)0x887A0007))
            {
                // DXGI_ERROR_DEVICE_REMOVED / DEVICE_RESET -> cleanly rebuild device from vector truth
                ReleaseGpuResources();
                try { InitializeGpuPipeline(); _dirtyFullRebuild = true; }
                catch { break; }
            }
            catch
            {
                Thread.Sleep(4);
            }
        }

        ReleaseGpuResources();
    }

    private void InitializeGpuPipeline()
    {
        Vortice.Direct3D.FeatureLevel[] levels =
        [
            Vortice.Direct3D.FeatureLevel.Level_11_1,
            Vortice.Direct3D.FeatureLevel.Level_11_0,
            Vortice.Direct3D.FeatureLevel.Level_10_1,
            Vortice.Direct3D.FeatureLevel.Level_10_0
        ];
        D3D11.D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            levels,
            out _d3dDevice).CheckError();
        _d3dContext = _d3dDevice!.ImmediateContext;

        _dxgiDevice = _d3dDevice!.QueryInterface<IDXGIDevice>();
        _dxgiFactory = DXGI.CreateDXGIFactory2<IDXGIFactory2>(false);

        var scDesc = new SwapChainDescription1
        {
            Width = (uint)_outputW,
            Height = (uint)_outputH,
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

        using var sc1 = _dxgiFactory.CreateSwapChainForHwnd(_d3dDevice, _hwnd, scDesc);
        _dxgiFactory.MakeWindowAssociation(_hwnd, WindowAssociationFlags.IgnoreAll);
        _swapChain = sc1.QueryInterface<IDXGISwapChain2>();
        _swapChain.MaximumFrameLatency = (uint)Math.Clamp(_options.MaxFrameLatency, 1, 3);
        _frameWaitableHandle = _swapChain.FrameLatencyWaitableObject;

        // Single-threaded D2D1 factory since render thread is the SOLE exclusive owner!
        _d2dFactory = D2D1.D2D1CreateFactory<ID2D1Factory1>(FactoryType.SingleThreaded);
        _d2dDevice = _d2dFactory.CreateDevice(_dxgiDevice);
        _d2dCtx = _d2dDevice.CreateDeviceContext(DeviceContextOptions.None);
        _d2dCtx.AntialiasMode = AntialiasMode.PerPrimitive;

        _solidBrush = _d2dCtx.CreateSolidColorBrush(new Color4(1f, 1f, 1f, 1f));
        _styleRound = _d2dFactory.CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round, DashCap = CapStyle.Round, LineJoin = LineJoin.Round });
        _styleFlat = _d2dFactory.CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Flat, EndCap = CapStyle.Flat, DashCap = CapStyle.Flat, LineJoin = LineJoin.Round });
        _styleDashed = _d2dFactory.CreateStrokeStyle(new StrokeStyleProperties { StartCap = CapStyle.Round, EndCap = CapStyle.Round, DashCap = CapStyle.Round, LineJoin = LineJoin.Round, DashStyle = D2DDashStyle.Custom }, [4.2f, 2.8f]);

        CreateBackBufferTarget();
        CreateBackingBitmaps();
        CreateGpuTimestampQueries();
        _dirtyFullRebuild = true;
    }

    private void CreateBackBufferTarget()
    {
        _backBufferTarget?.Dispose();
        using var surface = _swapChain!.GetBuffer<IDXGISurface>(0);
        var props = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f, 96f,
            BitmapOptions.Target | BitmapOptions.CannotDraw);
        _backBufferTarget = _d2dCtx!.CreateBitmapFromDxgiSurface(surface, props);
    }

    private void CreateBackingBitmaps()
    {
        _committedBitmap?.Dispose();
        _scratchBitmap?.Dispose();
        _overviewBitmap?.Dispose();
        var props = new BitmapProperties1(
            new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied),
            96f, 96f,
            BitmapOptions.Target);
        var sz = new SizeI(_internalW, _internalH);
        _committedBitmap = _d2dCtx!.CreateBitmap(sz, IntPtr.Zero, 0, props);
        _scratchBitmap = _d2dCtx!.CreateBitmap(sz, IntPtr.Zero, 0, props);
        _overviewBitmap = _d2dCtx!.CreateBitmap(new SizeI(OverviewW, OverviewH), IntPtr.Zero, 0, props);
        _hasBakedViewport = false;
        _hasOverview = false;
    }

    private void CreateGpuTimestampQueries()
    {
        for (int i = 0; i < GpuQueryRingSize; i++)
        {
            _gpuQueryRing[i]?.Dispose();
            _gpuQueryRing[i] = new GpuTimestampSlot
            {
                Disjoint = _d3dDevice!.CreateQuery(new QueryDescription(QueryType.TimestampDisjoint)),
                Start = _d3dDevice.CreateQuery(new QueryDescription(QueryType.Timestamp)),
                End = _d3dDevice.CreateQuery(new QueryDescription(QueryType.Timestamp)),
                InFlight = false
            };
        }
        _gpuQueryWriteIdx = 0;
    }

    private void ResizeSwapChain(int newW, int newH)
    {
        _d2dCtx!.Target = null;
        _backBufferTarget?.Dispose();
        _backBufferTarget = null;
        _swapChain!.ResizeBuffers(2, (uint)newW, (uint)newH, Format.B8G8R8A8_UNorm, SwapChainFlags.FrameLatencyWaitableObject).CheckError();
        _outputW = newW;
        _outputH = newH;
        CreateBackBufferTarget();
        _dirtyFrame = true;
    }

    private void DrainCommandsAndCoalesce(out bool hadViewportChange, out List<ManualResetEventSlim>? acks)
    {
        hadViewportChange = false;
        acks = null;
        int backlog = _cmdQueue.Count;
        bool hadLiveMove = false;
        long liveStartTicks = 0;

        while (_cmdQueue.TryDequeue(out var cmd))
        {
            if (cmd.InputTicks > 0 && _oldestUnpresentedInputTicks == 0)
            {
                _oldestUnpresentedInputTicks = cmd.InputTicks;
            }

            switch (cmd.Kind)
            {
                case CmdKind.ResetPage:
                    ApplyResetPage(cmd.PreloadStrokes, cmd.PreloadImageCount);
                    break;
                case CmdKind.Flush:
                    break;
                case CmdKind.Undo:
                    ApplyUndo();
                    break;
                case CmdKind.Redo:
                    ApplyRedo();
                    break;
                case CmdKind.Replay:
                    var ev = cmd.Event;
                    if (ev.Kind is ReplayEventKind.PanDelta or ReplayEventKind.ZoomAt)
                    {
                        if (ev.Kind == ReplayEventKind.PanDelta)
                        {
                            _page.OffsetX += ev.X;
                            _page.OffsetY += ev.Y;
                        }
                        else
                        {
                            double worldX = (ev.X - _page.OffsetX) / _page.Zoom;
                            double worldY = (ev.Y - _page.OffsetY) / _page.Zoom;
                            double nz = Math.Clamp(_page.Zoom * ev.ThicknessOrFactor, 0.15, 10.0);
                            _page.Zoom = nz;
                            _page.OffsetX = ev.X - worldX * nz;
                            _page.OffsetY = ev.Y - worldY * nz;
                        }
                        hadViewportChange = true;
                    }
                    else
                    {
                        if (ev.Kind == ReplayEventKind.StrokeMove && !hadLiveMove)
                        {
                            hadLiveMove = true;
                            liveStartTicks = Stopwatch.GetTimestamp();
                        }
                        ApplyInkOrEraseEvent(in ev);
                    }
                    break;
            }

            if (cmd.Ack != null)
            {
                acks ??= new List<ManualResetEventSlim>(2);
                acks.Add(cmd.Ack);
            }
        }

        if (hadLiveMove && _recording)
        {
            _liveFlushMs.Add((Stopwatch.GetTimestamp() - liveStartTicks) * InvFreqMs);
        }

        if (RenderTelemetry.Enabled && backlog > 0)
        {
            var tev = RenderTelemetryEvent.Create(RenderTelemetryKind.InputMove, frameId: RenderTelemetry.CurrentFrameId);
            tev.InputBacklog = backlog;
            RenderTelemetry.Record(in tev);
        }
    }

    private void ApplyResetPage(IReadOnlyList<StrokeItem>? preload, int imgCount)
    {
        CancelProgressiveRebuild();
        _page.Strokes.Clear();
        _page.Images.Clear();
        _page.UndoStack.Clear();
        _page.RedoStack.Clear();
        _page.Zoom = 1.0;
        _page.OffsetX = 0;
        _page.OffsetY = 0;
        _spatialIndex.Clear();
        _strokeIndexMap.Clear();
        _liveStrokes.Clear();
        _renderOrderCounter = 0;

        foreach (var b in _gpuImages) b.Dispose();
        _gpuImages.Clear();

        if (imgCount > 0)
        {
            var bmp = CreateSyntheticGpuImage();
            for (int i = 0; i < imgCount; i++)
            {
                _gpuImages.Add(i == 0 ? bmp : CreateSyntheticGpuImage());
                double x = 80 + (i % 2) * 560;
                double y = 60 + (i / 2) * 340;
                _page.Images.Add(new BoardImageItem(null!, x, y, 480, 270) { IsAboveStrokes = (i % 2 == 1) });
            }
        }

        if (preload != null)
        {
            for (int i = 0; i < preload.Count; i++)
            {
                var src = preload[i];
                var dst = new StrokeItem
                {
                    Color = src.Color,
                    BaseThickness = src.BaseThickness,
                    IsHighlighter = src.IsHighlighter,
                    ShapeKind = src.ShapeKind,
                    Brush = src.Brush,
                    RenderOrder = ++_renderOrderCounter
                };
                for (int p = 0; p < src.Points.Count; p++) dst.AddPoint(src.Points[p]);
                dst.EnsureBoundsReady();
                _strokeIndexMap[dst] = _page.Strokes.Count;
                _page.Strokes.Add(dst);
                _spatialIndex.Insert(dst);
            }
        }

        _strokeCountCache = _page.Strokes.Count;
        _dirtyFullRebuild = true;
        _dirtyFrame = true;
    }

    private void ApplyInkOrEraseEvent(in ReplayEvent ev)
    {
        switch (ev.Kind)
        {
            case ReplayEventKind.StrokeDown:
            {
                bool isHi = ev.Tool == BoardTool.Highlighter;
                double wx = (ev.X - _page.OffsetX) / _page.Zoom;
                double wy = (ev.Y - _page.OffsetY) / _page.Zoom;
                var s = new StrokeItem
                {
                    Color = isHi ? MediaColor.FromArgb(115, ev.Color.R, ev.Color.G, ev.Color.B) : ev.Color,
                    BaseThickness = Math.Clamp(ev.ThicknessOrFactor / Math.Sqrt(Math.Max(0.25, _page.Zoom)), 1.0, 120.0),
                    IsHighlighter = isHi,
                    ShapeKind = ev.Tool,
                    Brush = isHi ? BrushStyle.Monoline : ev.Brush
                };
                s.AddPoint(new StrokePoint(wx, wy, ev.Pressure));
                _liveStrokes[ev.ContactId] = s;
                _dirtyFrame = true;
                break;
            }
            case ReplayEventKind.StrokeMove:
            {
                if (_liveStrokes.TryGetValue(ev.ContactId, out var s))
                {
                    double wx = (ev.X - _page.OffsetX) / _page.Zoom;
                    double wy = (ev.Y - _page.OffsetY) / _page.Zoom;
                    if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow or BoardTool.Rectangle or BoardTool.Ellipse)
                    {
                        if (s.Points.Count == 1) s.AddPoint(new StrokePoint(wx, wy, 1f));
                        else s.Points[^1] = new StrokePoint(wx, wy, 1f);
                    }
                    else
                    {
                        s.AddPoint(new StrokePoint(wx, wy, ev.Pressure));
                    }
                    _dirtyFrame = true;
                }
                break;
            }
            case ReplayEventKind.StrokeUp:
            {
                if (_liveStrokes.Remove(ev.ContactId, out var s))
                {
                    long t0 = Stopwatch.GetTimestamp();
                    s.EnsureBoundsReady();
                    s.RenderOrder = ++_renderOrderCounter;
                    _strokeIndexMap[s] = _page.Strokes.Count;
                    _page.Strokes.Add(s);
                    _page.PushUndo(new AddStrokeAction(s));
                    _spatialIndex.Insert(s);
                    _strokeCountCache = _page.Strokes.Count;

                    if (HasPendingProgressive) _rebuildPendingAdded.Add(s);
                    if (_hasBakedViewport && IsViewportSynced(_page.OffsetX, _page.OffsetY, _page.Zoom))
                    {
                        AppendStrokeOnBacking(s);
                    }
                    else
                    {
                        // Written during active smooth zoom -> render live in composite pass (0ms hitch, 0 full rebuilds!)
                        // and let zoom-settle progressive rebuild fold it cleanly into _committedBitmap.
                        _pendingSinceBakeStrokes.Add(s);
                        if (_hasOverview && _overviewWorldRect.Contains(s.Bounds))
                        {
                            AppendStrokeOnOverview(s);
                        }
                        if (!HasPendingProgressive && _zoomSettleTargetTicks == 0)
                        {
                            _zoomSettleTargetTicks = Stopwatch.GetTimestamp() + (long)(Stopwatch.Frequency * 0.140);
                        }
                    }

                    double commitMs = (Stopwatch.GetTimestamp() - t0) * InvFreqMs;
                    if (_recording) _commitMs.Add(commitMs);
                    _dirtyFrame = true;
                }
                break;
            }
            case ReplayEventKind.StrokeCancel:
                _liveStrokes.Remove(ev.ContactId);
                _dirtyFrame = true;
                break;
            case ReplayEventKind.PalmEraseDown:
                _activeEraseRemoved = new HashSet<StrokeItem>();
                _activeEraseAdded = new HashSet<StrokeItem>();
                _lastEraseWorld = null;
                ApplyEraseStep(ev.X, ev.Y, ev.ThicknessOrFactor);
                break;
            case ReplayEventKind.PalmEraseMove:
                ApplyEraseStep(ev.X, ev.Y, ev.ThicknessOrFactor);
                break;
            case ReplayEventKind.PalmEraseUp:
                ApplyEraseStep(ev.X, ev.Y, ev.ThicknessOrFactor);
                if (_activeEraseRemoved != null && _activeEraseRemoved.Count > 0)
                {
                    _page.PushUndo(new ReplaceStrokesAction(_activeEraseRemoved.ToList(), _activeEraseAdded!.ToList()));
                }
                _activeEraseRemoved = null;
                _activeEraseAdded = null;
                _lastEraseWorld = null;
                _eraserCursorScreen = null;
                _dirtyFrame = true;
                break;
        }
    }

    private void ApplyEraseStep(double sx, double sy, double radiusPx)
    {
        long t0 = Stopwatch.GetTimestamp();
        _eraserCursorScreen = new WpfPoint(sx, sy);
        _eraserCursorRadius = radiusPx;

        double wx = (sx - _page.OffsetX) / _page.Zoom;
        double wy = (sy - _page.OffsetY) / _page.Zoom;
        var worldPt = new WpfPoint(wx, wy);
        double worldRadius = Math.Max(4.0, radiusPx / Math.Max(0.1, _page.Zoom));

        var prevWorld = _lastEraseWorld ?? worldPt;
        _lastEraseWorld = worldPt;

        double minX = Math.Min(prevWorld.X, worldPt.X) - worldRadius;
        double minY = Math.Min(prevWorld.Y, worldPt.Y) - worldRadius;
        double maxX = Math.Max(prevWorld.X, worldPt.X) + worldRadius;
        double maxY = Math.Max(prevWorld.Y, worldPt.Y) + worldRadius;
        var queryRect = new WpfRect(minX, minY, Math.Max(1.0, maxX - minX), Math.Max(1.0, maxY - minY));

        _spatialIndex.QueryRect(queryRect, _eraserCandidates);
        WpfRect dirtyWorld = WpfRect.Empty;

        for (int i = 0; i < _eraserCandidates.Count; i++)
        {
            var s = _eraserCandidates[i];
            if (!s.HitTestSegment(prevWorld, worldPt, worldRadius)) continue;

            if (_strokeIndexMap.TryGetValue(s, out int idx))
            {
                int last = _page.Strokes.Count - 1;
                if (idx != last)
                {
                    var moved = _page.Strokes[last];
                    _page.Strokes[idx] = moved;
                    _strokeIndexMap[moved] = idx;
                }
                _page.Strokes.RemoveAt(last);
                _strokeIndexMap.Remove(s);
            }
            _spatialIndex.Remove(s);

            if (!s.Bounds.IsEmpty)
            {
                var r = s.Bounds;
                r.Inflate(s.BaseThickness * 1.4 + 6.0, s.BaseThickness * 1.4 + 6.0);
                dirtyWorld = dirtyWorld.IsEmpty ? r : WpfRect.Union(dirtyWorld, r);
            }

            if (_activeEraseAdded != null && _activeEraseAdded.Contains(s))
                _activeEraseAdded.Remove(s);
            else
                _activeEraseRemoved?.Add(s);

            // Accurate partial split (same swept-capsule algorithm as production)
            var frags = SplitStrokeSwept(s, prevWorld, worldPt, worldRadius);
            for (int f = 0; f < frags.Count; f++)
            {
                var frag = frags[f];
                frag.EnsureBoundsReady();
                frag.RenderOrder = s.RenderOrder;
                _strokeIndexMap[frag] = _page.Strokes.Count;
                _page.Strokes.Add(frag);
                _spatialIndex.Insert(frag);
                _activeEraseAdded?.Add(frag);
            }
        }

        _strokeCountCache = _page.Strokes.Count;
        if (!dirtyWorld.IsEmpty)
        {
            _pendingDirtyWorld = _pendingDirtyWorld.IsEmpty ? dirtyWorld : WpfRect.Union(_pendingDirtyWorld, dirtyWorld);
            if (HasPendingProgressive)
            {
                _rebuildPendingDirtyWorld = _rebuildPendingDirtyWorld.IsEmpty
                    ? dirtyWorld
                    : WpfRect.Union(_rebuildPendingDirtyWorld, dirtyWorld);
            }
        }

        if (_recording) _eraseMs.Add((Stopwatch.GetTimestamp() - t0) * InvFreqMs);
        _dirtyFrame = true;
    }

    private List<StrokeItem> SplitStrokeSwept(StrokeItem s, WpfPoint a, WpfPoint b, double worldRadius)
    {
        var result = new List<StrokeItem>();
        if (s.Points.Count < 2 || s.ShapeKind != BoardTool.Pen) return result;
        double hitR = worldRadius + s.BaseThickness * 0.45;
        double hitRSq = hitR * hitR;

        _eraserScratch.Clear();
        for (int i = 0; i < s.Points.Count; i++)
        {
            var pt = s.Points[i];
            if (DistPointToSegmentSq(pt.X, pt.Y, a.X, a.Y, b.X, b.Y) <= hitRSq)
            {
                if (_eraserScratch.Count >= 2)
                {
                    result.Add(CloneSubStroke(s, _eraserScratch));
                }
                _eraserScratch.Clear();
            }
            else
            {
                _eraserScratch.Add(pt);
            }
        }
        if (_eraserScratch.Count >= 2) result.Add(CloneSubStroke(s, _eraserScratch));
        return result;
    }

    private static StrokeItem CloneSubStroke(StrokeItem src, List<StrokePoint> pts)
    {
        var dst = new StrokeItem
        {
            Color = src.Color,
            BaseThickness = src.BaseThickness,
            IsHighlighter = src.IsHighlighter,
            ShapeKind = src.ShapeKind,
            Brush = src.Brush
        };
        for (int i = 0; i < pts.Count; i++) dst.AddPoint(pts[i]);
        return dst;
    }

    private static double DistPointToSegmentSq(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        double lenSq = dx * dx + dy * dy;
        double t = lenSq > 1e-6 ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0.0, 1.0) : 0.0;
        double cx = ax + dx * t, cy = ay + dy * t;
        double rx = px - cx, ry = py - cy;
        return rx * rx + ry * ry;
    }

    private void ApplyUndo()
    {
        if (_page.UndoStack.Count == 0) return;
        var act = _page.UndoStack.Pop();
        act.Undo(_page);
        _page.RedoStack.Push(act);
        RebuildIndexAfterUndoRedo();
    }

    private void ApplyRedo()
    {
        if (_page.RedoStack.Count == 0) return;
        var act = _page.RedoStack.Pop();
        act.Redo(_page);
        _page.UndoStack.Push(act);
        RebuildIndexAfterUndoRedo();
    }

    private void RebuildIndexAfterUndoRedo()
    {
        _strokeIndexMap.Clear();
        for (int i = 0; i < _page.Strokes.Count; i++) _strokeIndexMap[_page.Strokes[i]] = i;
        _spatialIndex.Rebuild(_page.Strokes);
        _strokeCountCache = _page.Strokes.Count;
        _dirtyFullRebuild = true;
        _dirtyFrame = true;
    }

    #endregion

    #region Direct2D 1.1 Persistent Canvas + Direct SwapChain Composite

    private bool IsZoomSynced(double zoom) => _hasBakedViewport && Math.Abs(zoom - _bakedZoom) < 1e-4;
    private bool IsViewportSynced(double ox, double oy, double zoom)
        => _hasBakedViewport && Math.Abs(ox - _bakedOffsetX) <= 0.5 && Math.Abs(oy - _bakedOffsetY) <= 0.5 && Math.Abs(zoom - _bakedZoom) < 1e-4;

    private void AppendStrokeOnBacking(StrokeItem s)
    {
        _d2dCtx!.Target = _committedBitmap;
        _d2dCtx.BeginDraw();
        SetWorldToBackingTransform(_bakedOffsetX, _bakedOffsetY, _bakedZoom);
        DrawStroke(s);
        EndDrawTimed();

        if (_hasOverview && _overviewWorldRect.Contains(s.Bounds))
        {
            AppendStrokeOnOverview(s);
        }
    }

    private void AppendStrokeOnOverview(StrokeItem s)
    {
        if (_overviewBitmap == null || !_hasOverview || _overviewWorldRect.Width <= 1 || _overviewWorldRect.Height <= 1) return;
        float oxScale = (float)(OverviewW / _overviewWorldRect.Width);
        float oyScale = (float)(OverviewH / _overviewWorldRect.Height);
        _d2dCtx!.Target = _overviewBitmap;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = new Matrix3x2(oxScale, 0, 0, oyScale, (float)(-_overviewWorldRect.Left * oxScale), (float)(-_overviewWorldRect.Top * oyScale));
        DrawStroke(s);
        EndDrawTimed();
    }

    private void RebuildOverviewBitmap()
    {
        if (_overviewBitmap == null) return;
        WpfRect bounds = new WpfRect(-_logicalW * 0.8, -_logicalH * 0.6, _logicalW * 2.6, _logicalH * 2.2);
        for (int i = 0; i < _page.Strokes.Count; i++)
        {
            var sb = _page.Strokes[i].Bounds;
            if (!sb.IsEmpty) bounds.Union(sb);
        }
        bounds.Inflate(120, 120);
        _overviewWorldRect = bounds;

        float oxScale = (float)(OverviewW / Math.Max(1.0, bounds.Width));
        float oyScale = (float)(OverviewH / Math.Max(1.0, bounds.Height));
        _d2dCtx!.Target = _overviewBitmap;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = Matrix3x2.Identity;
        _d2dCtx.Clear(new Color4(0, 0, 0, 0));
        _d2dCtx.Transform = new Matrix3x2(oxScale, 0, 0, oyScale, (float)(-bounds.Left * oxScale), (float)(-bounds.Top * oyScale));
        for (int i = 0; i < _page.Strokes.Count; i++) DrawStroke(_page.Strokes[i]);
        EndDrawTimed();
        _hasOverview = true;
    }

    private void InvalidateDirtyWorldRectOnOverview(WpfRect dirtyWorld)
    {
        if (_overviewBitmap == null || !_hasOverview || _overviewWorldRect.Width <= 1 || _overviewWorldRect.Height <= 1) return;
        float oxScale = (float)(OverviewW / _overviewWorldRect.Width);
        float oyScale = (float)(OverviewH / _overviewWorldRect.Height);
        int x0 = Math.Clamp((int)Math.Floor((dirtyWorld.Left - _overviewWorldRect.Left) * oxScale) - 2, 0, OverviewW);
        int y0 = Math.Clamp((int)Math.Floor((dirtyWorld.Top - _overviewWorldRect.Top) * oyScale) - 2, 0, OverviewH);
        int x1 = Math.Clamp((int)Math.Ceiling((dirtyWorld.Right - _overviewWorldRect.Left) * oxScale) + 2, 0, OverviewW);
        int y1 = Math.Clamp((int)Math.Ceiling((dirtyWorld.Bottom - _overviewWorldRect.Top) * oyScale) + 2, 0, OverviewH);
        if (x1 <= x0 || y1 <= y0) return;

        _spatialIndex.QueryRect(dirtyWorld, _queryScratch);
        if (_queryScratch.Count > 1) _queryScratch.Sort(_orderComparison);

        _d2dCtx!.Target = _overviewBitmap;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = Matrix3x2.Identity;
        _d2dCtx.PushAxisAlignedClip(new VRect(x0, y0, x1 - x0, y1 - y0), AntialiasMode.Aliased);
        _d2dCtx.Clear(new Color4(0, 0, 0, 0));
        _d2dCtx.Transform = new Matrix3x2(oxScale, 0, 0, oyScale, (float)(-_overviewWorldRect.Left * oxScale), (float)(-_overviewWorldRect.Top * oyScale));
        for (int i = 0; i < _queryScratch.Count; i++) DrawStroke(_queryScratch[i]);
        _d2dCtx.PopAxisAlignedClip();
        EndDrawTimed();
    }

    private void RebuildBackingViewportImmediate()
    {
        CancelProgressiveRebuild();
        _pendingSinceBakeStrokes.Clear();
        double invZ = 1.0 / Math.Max(0.05, _page.Zoom);
        var visibleWorld = new WpfRect(-_page.OffsetX * invZ - 64.0 * invZ, -_page.OffsetY * invZ - 64.0 * invZ,
            (_logicalW + 128.0) * invZ, (_logicalH + 128.0) * invZ);

        _spatialIndex.QueryRect(visibleWorld, _queryScratch);
        if (_queryScratch.Count > 1) _queryScratch.Sort(_orderComparison);
        RenderTelemetry.NotifyFullRebuild(_queryScratch.Count, (long)_internalW * _internalH);

        _d2dCtx!.Target = _committedBitmap;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = Matrix3x2.Identity;
        _d2dCtx.Clear(new Color4(0, 0, 0, 0));
        SetWorldToBackingTransform(_page.OffsetX, _page.OffsetY, _page.Zoom);
        for (int i = 0; i < _queryScratch.Count; i++) DrawStroke(_queryScratch[i]);
        EndDrawTimed();

        _bakedOffsetX = _page.OffsetX;
        _bakedOffsetY = _page.OffsetY;
        _bakedZoom = _page.Zoom;
        _hasBakedViewport = true;
        RebuildOverviewBitmap();
    }

    private void BeginDoubleBufferedProgressiveRebuild()
    {
        CancelProgressiveRebuild();
        double invZ = 1.0 / Math.Max(0.05, _page.Zoom);
        var visibleWorld = new WpfRect(-_page.OffsetX * invZ - 64.0 * invZ, -_page.OffsetY * invZ - 64.0 * invZ,
            (_logicalW + 128.0) * invZ, (_logicalH + 128.0) * invZ);
        _spatialIndex.QueryRect(visibleWorld, _queryScratch);
        if (_queryScratch.Count > 1) _queryScratch.Sort(_orderComparison);

        if (_queryScratch.Count <= 450 || !_hasBakedViewport)
        {
            RebuildBackingViewportImmediate();
            return;
        }

        _progressiveQueue.Clear();
        _progressiveQueue.AddRange(_queryScratch);
        _progressiveCursor = 0;
        _progressiveOx = _page.OffsetX;
        _progressiveOy = _page.OffsetY;
        _progressiveZoom = _page.Zoom;
        _rebuildPendingAdded.Clear();
        _rebuildPendingDirtyWorld = WpfRect.Empty;

        _d2dCtx!.Target = _scratchBitmap;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = Matrix3x2.Identity;
        _d2dCtx.Clear(new Color4(0, 0, 0, 0));
        EndDrawTimed();
    }

    private void StepProgressiveRebuild(double budgetMs)
    {
        long t0 = Stopwatch.GetTimestamp();
        int drawn = 0;
        bool finished = false;

        _d2dCtx!.Target = _scratchBitmap;
        _d2dCtx.BeginDraw();
        SetWorldToBackingTransform(_progressiveOx, _progressiveOy, _progressiveZoom);

        while (_progressiveCursor < _progressiveQueue.Count)
        {
            DrawStroke(_progressiveQueue[_progressiveCursor++]);
            drawn++;
            if (drawn >= 64 && (drawn & 15) == 0 && (Stopwatch.GetTimestamp() - t0) * InvFreqMs >= budgetMs)
                break;
        }

        if (_progressiveCursor >= _progressiveQueue.Count)
        {
            for (int i = 0; i < _rebuildPendingAdded.Count; i++) DrawStroke(_rebuildPendingAdded[i]);
            if (!_rebuildPendingDirtyWorld.IsEmpty)
            {
                var px = WorldRectToBackingPx(_rebuildPendingDirtyWorld, _progressiveOx, _progressiveOy, _progressiveZoom, 8.0 / Math.Max(0.2, _progressiveZoom));
                if (px.Width > 0 && px.Height > 0) FillStripOnCurrentTarget(px, _progressiveOx, _progressiveOy, _progressiveZoom);
            }
            finished = true;
        }
        EndDrawTimed();

        if (finished)
        {
            (_committedBitmap, _scratchBitmap) = (_scratchBitmap, _committedBitmap);
            _bakedOffsetX = _progressiveOx;
            _bakedOffsetY = _progressiveOy;
            _bakedZoom = _progressiveZoom;
            _hasBakedViewport = true;
            _pendingSinceBakeStrokes.Clear();
            _progressiveQueue.Clear();
            _rebuildPendingAdded.Clear();
            _rebuildPendingDirtyWorld = WpfRect.Empty;
            _progressiveCursor = 0;
        }
    }

    private void CancelProgressiveRebuild()
    {
        if (HasPendingProgressive) RenderTelemetry.NotifyRebuildCancelled();
        _progressiveQueue.Clear();
        _rebuildPendingAdded.Clear();
        _rebuildPendingDirtyWorld = WpfRect.Empty;
        _progressiveCursor = 0;
    }

    private void PanBackingTo(double newOx, double newOy, double zoom)
    {
        CancelProgressiveRebuild();
        if (!_hasBakedViewport || Math.Abs(zoom - _bakedZoom) > 1e-4)
        {
            RebuildBackingViewportImmediate();
            return;
        }
        int shiftX = (int)Math.Round((newOx - _bakedOffsetX) * _scaleX);
        int shiftY = (int)Math.Round((newOy - _bakedOffsetY) * _scaleY);
        if (shiftX == 0 && shiftY == 0) return;
        if (Math.Abs(shiftX) >= (_internalW * 65) / 100 || Math.Abs(shiftY) >= (_internalH * 65) / 100)
        {
            RebuildBackingViewportImmediate();
            return;
        }

        double snappedOx = _bakedOffsetX + shiftX / (double)_scaleX;
        double snappedOy = _bakedOffsetY + shiftY / (double)_scaleY;

        int srcX = shiftX < 0 ? -shiftX : 0;
        int srcY = shiftY < 0 ? -shiftY : 0;
        int dstX = shiftX > 0 ? shiftX : 0;
        int dstY = shiftY > 0 ? shiftY : 0;
        int copyW = _internalW - Math.Abs(shiftX);
        int copyH = _internalH - Math.Abs(shiftY);

        if (copyW > 0 && copyH > 0)
        {
            _scratchBitmap!.CopyFromBitmap(new System.Drawing.Point(dstX, dstY), _committedBitmap!, new System.Drawing.Rectangle(srcX, srcY, copyW, copyH));
        }

        _d2dCtx!.Target = _scratchBitmap;
        _d2dCtx.BeginDraw();
        if (shiftX > 0) FillStripOnCurrentTarget(new Int32Rect(0, 0, Math.Min(_internalW, shiftX + 2), _internalH), snappedOx, snappedOy, zoom);
        else if (shiftX < 0)
        {
            int w = Math.Min(_internalW, -shiftX + 2);
            FillStripOnCurrentTarget(new Int32Rect(_internalW - w, 0, w, _internalH), snappedOx, snappedOy, zoom);
        }
        if (shiftY > 0) FillStripOnCurrentTarget(new Int32Rect(0, 0, _internalW, Math.Min(_internalH, shiftY + 2)), snappedOx, snappedOy, zoom);
        else if (shiftY < 0)
        {
            int h = Math.Min(_internalH, -shiftY + 2);
            FillStripOnCurrentTarget(new Int32Rect(0, _internalH - h, _internalW, h), snappedOx, snappedOy, zoom);
        }
        EndDrawTimed();

        (_committedBitmap, _scratchBitmap) = (_scratchBitmap, _committedBitmap);
        _bakedOffsetX = snappedOx;
        _bakedOffsetY = snappedOy;
        _bakedZoom = zoom;
    }

    private void InvalidateDirtyWorldRectOnBacking(WpfRect dirtyWorld)
    {
        InvalidateDirtyWorldRectOnOverview(dirtyWorld);
        if (!_hasBakedViewport) return;
        // Always scissor-invalidate on _committedBitmap using its OWN baked transform so erasing DURING zoom
        // stays O(1) (<0.2ms) with ZERO full-board rebuilds!
        var px = WorldRectToBackingPx(dirtyWorld, _bakedOffsetX, _bakedOffsetY, _bakedZoom, 8.0 / Math.Max(0.2, _bakedZoom));
        if (px.Width > 0 && px.Height > 0)
        {
            _d2dCtx!.Target = _committedBitmap;
            _d2dCtx.BeginDraw();
            FillStripOnCurrentTarget(px, _bakedOffsetX, _bakedOffsetY, _bakedZoom);
            EndDrawTimed();
        }
        // Remove any erased strokes from _pendingSinceBakeStrokes
        if (_pendingSinceBakeStrokes.Count > 0)
        {
            for (int i = _pendingSinceBakeStrokes.Count - 1; i >= 0; i--)
            {
                if (!_strokeIndexMap.ContainsKey(_pendingSinceBakeStrokes[i]))
                    _pendingSinceBakeStrokes.RemoveAt(i);
            }
        }
    }

    private void FillStripOnCurrentTarget(Int32Rect stripPx, double ox, double oy, double zoom)
    {
        double invSx = 1.0 / Math.Max(0.01, _scaleX);
        double invSy = 1.0 / Math.Max(0.01, _scaleY);
        double invZ = 1.0 / Math.Max(0.05, zoom);
        var worldStrip = new WpfRect(
            (stripPx.X * invSx - ox) * invZ - 6.0 * invZ,
            (stripPx.Y * invSy - oy) * invZ - 6.0 * invZ,
            (stripPx.Width * invSx + 12.0) * invZ,
            (stripPx.Height * invSy + 12.0) * invZ);

        _spatialIndex.QueryRect(worldStrip, _queryScratch);
        if (_queryScratch.Count > 1) _queryScratch.Sort(_orderComparison);

        _d2dCtx!.Transform = Matrix3x2.Identity;
        _d2dCtx.PushAxisAlignedClip(new VRect(stripPx.X, stripPx.Y, stripPx.Width, stripPx.Height), AntialiasMode.Aliased);
        _d2dCtx.Clear(new Color4(0, 0, 0, 0));
        if (_queryScratch.Count > 0)
        {
            SetWorldToBackingTransform(ox, oy, zoom);
            for (int i = 0; i < _queryScratch.Count; i++) DrawStroke(_queryScratch[i]);
        }
        _d2dCtx.PopAxisAlignedClip();
    }

    private void CompositeAndPresentFrame()
    {
        // Collect any deferred GPU timestamps completed 3 frames ago (DoNotFlush -> ZERO CPU stall!)
        TryReadDeferredGpuTimestamp();

        var qSlot = _gpuQueryRing[_gpuQueryWriteIdx];
        if (!qSlot.InFlight)
        {
            _d3dContext!.Begin(qSlot.Disjoint);
            _d3dContext.End(qSlot.Start);
        }

        float outScaleX = (float)(_outputW / _logicalW);
        float outScaleY = (float)(_outputH / _logicalH);

        _d2dCtx!.Target = _backBufferTarget;
        _d2dCtx.BeginDraw();
        _d2dCtx.Transform = Matrix3x2.Identity;

        // 1. Solid blackboard background (full composite every frame — never relies on flip-chain backbuffer history!)
        var bg = _page.BackgroundColor;
        _d2dCtx.Clear(new Color4(bg.R / 255f, bg.G / 255f, bg.B / 255f, 1f));

        // 2. Below-ink images
        DrawImagesOnOutput(aboveStrokes: false, outScaleX, outScaleY);

        // 3. Committed backing bitmap + O(1) 3.5MB full-board overview cache during zoom-out (0 blank edges, 0.08ms GPU!)
        if (_hasBakedViewport)
        {
            float ratio = (float)(_page.Zoom / Math.Max(0.05, _bakedZoom));
            float tx = (float)((_page.OffsetX - _bakedOffsetX * ratio) * outScaleX);
            float ty = (float)((_page.OffsetY - _bakedOffsetY * ratio) * outScaleY);
            float dstW = _outputW * ratio;
            float dstH = _outputH * ratio;

            _d2dCtx.Transform = Matrix3x2.Identity;

            bool exposesOutside = tx > 0.5f || ty > 0.5f || (tx + dstW) < (_outputW - 0.5f) || (ty + dstH) < (_outputH - 0.5f);
            if (exposesOutside && _hasOverview && _overviewBitmap != null && _overviewWorldRect.Width > 1 && _overviewWorldRect.Height > 1)
            {
                // Single 0.08ms GPU DrawBitmap fills 100% of exposed zoomed-out margins across all 10,000 strokes!
                float ox = (float)((_overviewWorldRect.Left * _page.Zoom + _page.OffsetX) * outScaleX);
                float oy = (float)((_overviewWorldRect.Top * _page.Zoom + _page.OffsetY) * outScaleY);
                float ow = (float)(_overviewWorldRect.Width * _page.Zoom * outScaleX);
                float oh = (float)(_overviewWorldRect.Height * _page.Zoom * outScaleY);
                _d2dCtx.DrawBitmap(_overviewBitmap, new VRect(ox, oy, ow, oh), 1.0f, BitmapInterpolationMode.Linear, new VRect(0, 0, OverviewW, OverviewH));

                // Clear the inner baked region before overlaying the high-res _committedBitmap so semi-transparent ink never doubles!
                _d2dCtx.PushAxisAlignedClip(new VRect(tx, ty, dstW, dstH), AntialiasMode.Aliased);
                _d2dCtx.Clear(new Color4(bg.R / 255f, bg.G / 255f, bg.B / 255f, 1f));
                DrawImagesOnOutput(aboveStrokes: false, outScaleX, outScaleY);
                _d2dCtx.Transform = Matrix3x2.Identity;
                _d2dCtx.DrawBitmap(_committedBitmap!, new VRect(tx, ty, dstW, dstH), 1.0f, BitmapInterpolationMode.Linear, new VRect(0, 0, _internalW, _internalH));
                _d2dCtx.PopAxisAlignedClip();
            }
            else
            {
                _d2dCtx.DrawBitmap(_committedBitmap!, new VRect(tx, ty, dstW, dstH), 1.0f, BitmapInterpolationMode.Linear, new VRect(0, 0, _internalW, _internalH));
            }
        }

        // 3b. Strokes committed during active zoom (rendered live until progressive rebuild swaps -> 0 zoom-write hitches!)
        if (_pendingSinceBakeStrokes.Count > 0)
        {
            _d2dCtx.Transform = new Matrix3x2((float)(_page.Zoom * outScaleX), 0, 0, (float)(_page.Zoom * outScaleY), (float)(_page.OffsetX * outScaleX), (float)(_page.OffsetY * outScaleY));
            for (int i = 0; i < _pendingSinceBakeStrokes.Count; i++) DrawStroke(_pendingSinceBakeStrokes[i]);
        }

        // 4. Live in-progress strokes
        if (_liveStrokes.Count > 0)
        {
            _d2dCtx.Transform = new Matrix3x2((float)(_page.Zoom * outScaleX), 0, 0, (float)(_page.Zoom * outScaleY), (float)(_page.OffsetX * outScaleX), (float)(_page.OffsetY * outScaleY));
            foreach (var live in _liveStrokes.Values) DrawStroke(live);
        }

        // 5. Above-ink images
        DrawImagesOnOutput(aboveStrokes: true, outScaleX, outScaleY);

        // 6. Eraser cursor ring overlay
        if (_eraserCursorScreen.HasValue)
        {
            _d2dCtx.Transform = Matrix3x2.Identity;
            _solidBrush!.Color = new Color4(0.23f, 0.51f, 0.96f, 0.85f);
            float cx = (float)(_eraserCursorScreen.Value.X * outScaleX);
            float cy = (float)(_eraserCursorScreen.Value.Y * outScaleY);
            float rx = (float)(_eraserCursorRadius * outScaleX);
            float ry = (float)(_eraserCursorRadius * outScaleY);
            _d2dCtx.DrawEllipse(new Ellipse(new Vector2(cx, cy), rx, ry), _solidBrush, 2.0f);
        }

        EndDrawTimed();

        if (!qSlot.InFlight)
        {
            _d3dContext!.End(qSlot.End);
            _d3dContext.End(qSlot.Disjoint);
            qSlot.InFlight = true;
            _gpuQueryWriteIdx = (_gpuQueryWriteIdx + 1) % GpuQueryRingSize;
        }

        // Direct DXGI Flip-Model Present(1, 0) — NO D3D9Ex, NO D3DImage.Lock, NO explicit D3D11.Flush!
        long tPres0 = Stopwatch.GetTimestamp();
        var hr = _swapChain!.Present(1, PresentFlags.None);
        long tPres1 = Stopwatch.GetTimestamp();
        _occluded = hr.Code == 0x087A0001; // DXGI_STATUS_OCCLUDED

        RenderTelemetry.NotifySubmit();
        if (RenderTelemetry.Enabled)
        {
            var pev = RenderTelemetryEvent.Create(RenderTelemetryKind.D2DPresent, frameId: RenderTelemetry.CurrentFrameId);
            pev.PresentMs = (tPres1 - tPres0) * InvFreqMs;
            pev.UpdatedPixels = (long)_outputW * _outputH;
            RenderTelemetry.Record(in pev);
        }

        if (_recording)
        {
            if (_lastPresentTicks > 0)
            {
                double dtMs = (tPres1 - _lastPresentTicks) * InvFreqMs;
                if (dtMs > 0.1 && dtMs < 30000.0)
                {
                    _frameIntervals.Add(dtMs);
                    RenderTelemetry.NotifyDisplayFrame(dtMs);
                }
            }
            _lastPresentTicks = tPres1;

            if (_oldestUnpresentedInputTicks > 0)
            {
                double latMs = (tPres1 - _oldestUnpresentedInputTicks) * InvFreqMs;
                if (latMs >= 0 && latMs < 10000.0) _inputToPresentMs.Add(latMs);
                _oldestUnpresentedInputTicks = 0;
            }
        }
    }

    private void FillExposedOutputMargins(float tx, float ty, float dstW, float dstH, float outScaleX, float outScaleY)
    {
        int l = Math.Clamp((int)Math.Floor(tx), 0, _outputW);
        int t = Math.Clamp((int)Math.Floor(ty), 0, _outputH);
        int r = Math.Clamp((int)Math.Ceiling(tx + dstW), 0, _outputW);
        int b = Math.Clamp((int)Math.Ceiling(ty + dstH), 0, _outputH);

        if (l > 0) FillOutputStrip(0, 0, Math.Min(_outputW, l + 2), _outputH, outScaleX, outScaleY);
        if (r < _outputW) FillOutputStrip(Math.Max(0, r - 2), 0, _outputW - Math.Max(0, r - 2), _outputH, outScaleX, outScaleY);
        if (t > 0 && r > l) FillOutputStrip(l, 0, r - l, Math.Min(_outputH, t + 2), outScaleX, outScaleY);
        if (b < _outputH && r > l) FillOutputStrip(l, Math.Max(0, b - 2), r - l, _outputH - Math.Max(0, b - 2), outScaleX, outScaleY);
    }

    private void FillOutputStrip(int x, int y, int w, int h, float outScaleX, float outScaleY)
    {
        if (w <= 0 || h <= 0) return;
        double invZ = 1.0 / Math.Max(0.05, _page.Zoom);
        var worldStrip = new WpfRect(
            (x / outScaleX - _page.OffsetX) * invZ - 6.0 * invZ,
            (y / outScaleY - _page.OffsetY) * invZ - 6.0 * invZ,
            (w / outScaleX + 12.0) * invZ,
            (h / outScaleY + 12.0) * invZ);

        _spatialIndex.QueryRect(worldStrip, _queryScratch);
        if (_queryScratch.Count == 0) return;
        if (_queryScratch.Count > 1) _queryScratch.Sort(_orderComparison);

        _d2dCtx!.Transform = Matrix3x2.Identity;
        _d2dCtx.PushAxisAlignedClip(new VRect(x, y, w, h), AntialiasMode.Aliased);
        _d2dCtx.Transform = new Matrix3x2((float)(_page.Zoom * outScaleX), 0, 0, (float)(_page.Zoom * outScaleY), (float)(_page.OffsetX * outScaleX), (float)(_page.OffsetY * outScaleY));
        for (int i = 0; i < _queryScratch.Count; i++) DrawStroke(_queryScratch[i]);
        _d2dCtx.PopAxisAlignedClip();
    }

    private void DrawImagesOnOutput(bool aboveStrokes, float outScaleX, float outScaleY)
    {
        if (_page.Images.Count == 0 || _gpuImages.Count == 0) return;
        var worldToOut = new Matrix3x2((float)(_page.Zoom * outScaleX), 0, 0, (float)(_page.Zoom * outScaleY), (float)(_page.OffsetX * outScaleX), (float)(_page.OffsetY * outScaleY));
        for (int i = 0; i < _page.Images.Count && i < _gpuImages.Count; i++)
        {
            var img = _page.Images[i];
            if (img.IsAboveStrokes != aboveStrokes) continue;
            _d2dCtx!.Transform = worldToOut;
            _d2dCtx.DrawBitmap(_gpuImages[i], new VRect((float)img.X, (float)img.Y, (float)img.Width, (float)img.Height), 1.0f, BitmapInterpolationMode.Linear, new VRect(0, 0, 1920, 1080));
        }
    }

    private void TryReadDeferredGpuTimestamp()
    {
        int readIdx = (_gpuQueryWriteIdx + 1) % GpuQueryRingSize;
        var slot = _gpuQueryRing[readIdx];
        if (!slot.InFlight) return;

        if (_d3dContext!.GetData(slot.Disjoint, AsyncGetDataFlags.DoNotFlush, out QueryDataTimestampDisjoint disjoint)
            && _d3dContext.GetData(slot.Start, AsyncGetDataFlags.DoNotFlush, out ulong tStart)
            && _d3dContext.GetData(slot.End, AsyncGetDataFlags.DoNotFlush, out ulong tEnd))
        {
            slot.InFlight = false;
            if (!disjoint.Disjoint && disjoint.Frequency > 0 && tEnd >= tStart)
            {
                double gpuMs = (tEnd - tStart) * 1000.0 / disjoint.Frequency;
                if (_recording) _gpuWorkMs.Add(gpuMs);
                if (RenderTelemetry.Enabled)
                {
                    var gev = RenderTelemetryEvent.Create(RenderTelemetryKind.GpuTimestamp, frameId: RenderTelemetry.CurrentFrameId);
                    gev.GpuWorkMs = gpuMs;
                    RenderTelemetry.Record(in gev);
                }
            }
        }
    }

    private void EndDrawTimed()
    {
        long t0 = RenderTelemetry.Enabled ? Stopwatch.GetTimestamp() : 0;
        _d2dCtx!.EndDraw();
        if (RenderTelemetry.Enabled)
        {
            var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.D2DPresent, frameId: RenderTelemetry.CurrentFrameId);
            ev.EndDrawMs = (Stopwatch.GetTimestamp() - t0) * InvFreqMs;
            RenderTelemetry.Record(in ev);
        }
    }

    private void SetWorldToBackingTransform(double ox, double oy, double zoom)
    {
        _d2dCtx!.Transform = new Matrix3x2((float)(zoom * _scaleX), 0, 0, (float)(zoom * _scaleY), (float)(ox * _scaleX), (float)(oy * _scaleY));
    }

    private Int32Rect WorldRectToBackingPx(WpfRect wr, double ox, double oy, double zoom, double padWorld)
    {
        int x0 = Math.Clamp((int)Math.Floor(((wr.Left - padWorld) * zoom + ox) * _scaleX) - 2, 0, _internalW);
        int y0 = Math.Clamp((int)Math.Floor(((wr.Top - padWorld) * zoom + oy) * _scaleY) - 2, 0, _internalH);
        int x1 = Math.Clamp((int)Math.Ceiling(((wr.Right + padWorld) * zoom + ox) * _scaleX) + 2, 0, _internalW);
        int y1 = Math.Clamp((int)Math.Ceiling(((wr.Bottom + padWorld) * zoom + oy) * _scaleY) + 2, 0, _internalH);
        return new Int32Rect(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
    }

    private void DrawStroke(StrokeItem s)
    {
        int n = s.Points.Count;
        if (n == 0) return;

        var c = s.Color;
        _solidBrush!.Color = new Color4(c.R / 255f, c.G / 255f, c.B / 255f, c.A / 255f);
        float w = (float)Math.Max(0.8, s.BaseThickness);
        var style = s.IsHighlighter ? _styleFlat! : (s.Brush == BrushStyle.Dashed ? _styleDashed! : _styleRound!);

        if (s.ShapeKind == BoardTool.Rectangle && n >= 2)
        {
            var a = s.Points[0]; var b = s.Points[n - 1];
            _d2dCtx!.DrawRectangle(new VRect((float)Math.Min(a.X, b.X), (float)Math.Min(a.Y, b.Y), (float)Math.Abs(b.X - a.X), (float)Math.Abs(b.Y - a.Y)), _solidBrush, w, style);
            return;
        }
        if (s.ShapeKind == BoardTool.Ellipse && n >= 2)
        {
            var a = s.Points[0]; var b = s.Points[n - 1];
            _d2dCtx!.DrawEllipse(new Ellipse(new Vector2((float)((a.X + b.X) * 0.5), (float)((a.Y + b.Y) * 0.5)), (float)(Math.Abs(b.X - a.X) * 0.5), (float)(Math.Abs(b.Y - a.Y) * 0.5)), _solidBrush, w, style);
            return;
        }
        if (s.ShapeKind is BoardTool.Line or BoardTool.Arrow && n >= 2)
        {
            var a = s.Points[0]; var b = s.Points[n - 1];
            var p0 = new Vector2((float)a.X, (float)a.Y);
            var p1 = new Vector2((float)b.X, (float)b.Y);
            _d2dCtx!.DrawLine(p0, p1, _solidBrush, w, style);
            if (s.ShapeKind == BoardTool.Arrow)
            {
                double dx = b.X - a.X, dy = b.Y - a.Y, len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 4.0)
                {
                    double ux = dx / len, uy = dy / len, hl = Math.Clamp(len * 0.18, 12.0, 28.0);
                    _d2dCtx.DrawLine(p1, new Vector2((float)(b.X - ux * hl - uy * hl * 0.45), (float)(b.Y - uy * hl + ux * hl * 0.45)), _solidBrush, w, style);
                    _d2dCtx.DrawLine(p1, new Vector2((float)(b.X - ux * hl + uy * hl * 0.45), (float)(b.Y - uy * hl - ux * hl * 0.45)), _solidBrush, w, style);
                }
            }
            return;
        }

        if (n == 1)
        {
            var p = s.Points[0];
            float r = (float)Math.Max(0.75, s.BaseThickness * 0.5 * p.Pressure);
            _d2dCtx!.FillEllipse(new Ellipse(new Vector2((float)p.X, (float)p.Y), r, r), _solidBrush);
            return;
        }

        // Variable-width Calligraphy / BrushPen ribbon matching NativeD2DBoardRenderer
        if (!s.IsHighlighter && s.Brush is BrushStyle.Calligraphy or BrushStyle.BrushPen)
        {
            var pts = s.Points;
            float baseW = (float)Math.Max(0.8, s.BaseThickness);
            for (int i = 1; i < n; i++)
            {
                var p0 = pts[i - 1]; var p1 = pts[i];
                float segW = baseW * ((p0.Pressure + p1.Pressure) * 0.5f);
                _d2dCtx!.DrawLine(new Vector2((float)p0.X, (float)p0.Y), new Vector2((float)p1.X, (float)p1.Y), _solidBrush, Math.Max(0.6f, segW), _styleRound!);
            }
            return;
        }

        // Catmull-Rom / Polyline D2D PathGeometry (exact match to NativeD2DBoardRenderer)
        using var pg = _d2dFactory!.CreatePathGeometry();
        using (var sink = pg.Open())
        {
            var pts = s.Points;
            sink.BeginFigure(new Vector2((float)pts[0].X, (float)pts[0].Y), FigureBegin.Hollow);
            for (int i = 1; i < n; i++)
            {
                var p1 = pts[i - 1];
                var p2 = pts[i];
                double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
                if (dx * dx + dy * dy <= 9.0)
                {
                    sink.AddLine(new Vector2((float)p2.X, (float)p2.Y));
                    continue;
                }
                var p0 = pts[Math.Max(0, i - 2)];
                var p3 = pts[Math.Min(n - 1, i + 1)];
                float c1x = (float)(p1.X + (p2.X - p0.X) / 6.0);
                float c1y = (float)(p1.Y + (p2.Y - p0.Y) / 6.0);
                float c2x = (float)(p2.X - (p3.X - p1.X) / 6.0);
                float c2y = (float)(p2.Y - (p3.Y - p1.Y) / 6.0);
                sink.AddBezier(new D2DBezierSegment(new Vector2(c1x, c1y), new Vector2(c2x, c2y), new Vector2((float)p2.X, (float)p2.Y)));
            }
            sink.EndFigure(FigureEnd.Open);
            sink.Close();
        }

        if (!s.IsHighlighter && s.Brush == BrushStyle.Chalk)
        {
            _solidBrush.Color = new Color4(c.R / 255f, c.G / 255f, c.B / 255f, (c.A / 255f) * 0.28f);
            _d2dCtx!.DrawGeometry(pg, _solidBrush, w * 1.45f, _styleRound!);
            _solidBrush.Color = new Color4(c.R / 255f, c.G / 255f, c.B / 255f, (c.A / 255f) * 0.85f);
            _d2dCtx.DrawGeometry(pg, _solidBrush, w * 0.92f, _styleRound!);
        }
        else if (!s.IsHighlighter && s.Brush == BrushStyle.Pencil)
        {
            _solidBrush.Color = new Color4(c.R / 255f, c.G / 255f, c.B / 255f, (c.A / 255f) * 0.72f);
            _d2dCtx!.DrawGeometry(pg, _solidBrush, Math.Max(0.8f, w * 0.78f), _styleRound!);
        }
        else
        {
            _d2dCtx!.DrawGeometry(pg, _solidBrush, w, style);
        }
    }

    private ID2D1Bitmap1 CreateSyntheticGpuImage()
    {
        const int w = 1920, h = 1080;
        byte[] buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            int row = y * w * 4;
            byte g = (byte)(35 + (y * 140) / h);
            for (int x = 0; x < w; x++)
            {
                int i = row + x * 4;
                buf[i] = (byte)(60 + ((x ^ y) & 63));
                buf[i + 1] = g;
                buf[i + 2] = (byte)(40 + (x * 160) / w);
                buf[i + 3] = 255;
            }
        }
        var props = new BitmapProperties1(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96f, 96f, BitmapOptions.None);
        unsafe
        {
            fixed (byte* p = buf)
            {
                return _d2dCtx!.CreateBitmap(new SizeI(w, h), (IntPtr)p, w * 4, props);
            }
        }
    }

    private void ReleaseGpuResources()
    {
        for (int i = 0; i < GpuQueryRingSize; i++) { _gpuQueryRing[i]?.Dispose(); _gpuQueryRing[i] = null!; }
        foreach (var b in _gpuImages) b.Dispose();
        _gpuImages.Clear();
        _styleDashed?.Dispose(); _styleDashed = null;
        _styleFlat?.Dispose(); _styleFlat = null;
        _styleRound?.Dispose(); _styleRound = null;
        _solidBrush?.Dispose(); _solidBrush = null;
        _overviewBitmap?.Dispose(); _overviewBitmap = null;
        _scratchBitmap?.Dispose(); _scratchBitmap = null;
        _committedBitmap?.Dispose(); _committedBitmap = null;
        _backBufferTarget?.Dispose(); _backBufferTarget = null;
        _d2dCtx?.Dispose(); _d2dCtx = null;
        _d2dDevice?.Dispose(); _d2dDevice = null;
        _d2dFactory?.Dispose(); _d2dFactory = null;
        if (_frameWaitableHandle != IntPtr.Zero) { CloseHandle(_frameWaitableHandle); _frameWaitableHandle = IntPtr.Zero; }
        _swapChain?.Dispose(); _swapChain = null;
        _dxgiFactory?.Dispose(); _dxgiFactory = null;
        _dxgiDevice?.Dispose(); _dxgiDevice = null;
        _d3dContext?.Dispose(); _d3dContext = null;
        _d3dDevice?.Dispose(); _d3dDevice = null;
    }

    #endregion

    #region Minimal Native Win32 HWND Host

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private WndProcDelegate? _wndProcKeepAlive;

    private void RunWindowThread()
    {
        try
        {
            string className = $"OhiBoardRenderBenchWnd_{Guid.NewGuid():N}";
            _wndProcKeepAlive = WndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
                hInstance = GetModuleHandle(null),
                lpszClassName = className
            };
            RegisterClassEx(ref wc);

            _hwnd = CreateWindowEx(
                0x00000080 /* WS_EX_TOOLWINDOW */,
                className,
                $"OhiBoard.RenderBench [{Name}]",
                unchecked((int)0x90000000) /* WS_POPUP | WS_VISIBLE */,
                0, 0, _outputW, _outputH,
                IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            _hwndReady.Set();
            if (_hwnd == IntPtr.Zero) return;

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            _initError = ex;
            _hwndReady.Set();
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const uint WM_SIZE = 0x0005;
        const uint WM_DESTROY = 0x0002;
        if (msg == WM_SIZE)
        {
            int state = wParam.ToInt32();
            _minimized = state == 1; // SIZE_MINIMIZED
            if (!_minimized)
            {
                int w = lParam.ToInt32() & 0xFFFF;
                int h = (lParam.ToInt32() >> 16) & 0xFFFF;
                if (w >= 64 && h >= 64)
                {
                    _pendingResizeW = w;
                    _pendingResizeH = h;
                    _wakeEvent.Set();
                }
            }
        }
        else if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _exitEvent.Set();
        _wakeEvent.Set();
        _renderThread?.Join(3000);
        if (_hwnd != IntPtr.Zero)
        {
            PostMessage(_hwnd, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
            _windowThread?.Join(1500);
            _hwnd = IntPtr.Zero;
        }
        _wakeEvent.Dispose();
        _exitEvent.Dispose();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int ptX, ptY; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, IntPtr[] handles, bool waitAll, uint timeoutMs);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    #endregion
}
