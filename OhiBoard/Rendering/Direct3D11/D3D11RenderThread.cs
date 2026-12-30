using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Windows.Media;
using OhiBoard.Models;
using OhiBoard.Rendering.Ink;
using OhiBoard.Services;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Mathematics;

namespace OhiBoard.Rendering.Direct3D11;

internal enum D3D11CommandKind
{
    Resize,
    SetViewport,
    SetBackground,
    SetImages,
    SyncFullPage,
    AddCommittedMesh,
    RemoveCommittedStrokes,
    UpdateLiveMeshes,
    ClearAll,
    SetTileBudget,
    RequestRedraw,
    Shutdown
}

internal sealed class D3D11RenderCommand
{
    public D3D11CommandKind Kind { get; init; }
    public int WidthPx { get; init; }
    public int HeightPx { get; init; }
    public double DpiScale { get; init; }
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }
    public double Zoom { get; init; }
    public System.Windows.Media.Color BackgroundColor { get; init; }
    public BackgroundPattern Pattern { get; init; }
    public GpuStrokeMesh? SingleMesh { get; init; }
    public List<GpuStrokeMesh>? MeshList { get; init; }
    public IReadOnlyList<StrokeItem>? RemovedStrokes { get; init; }
    public List<D3D11ImageDrawItem>? Images { get; init; }
    public double TileBudgetMb { get; init; }
    public bool IsInteractiveZoom { get; init; }
}

/// <summary>
/// Dedicated high-priority Direct3D 11 render thread.
/// - Consumes commands via lock-free ConcurrentQueue and coalesces rapid viewport/live-stroke updates.
/// - Sleeps cleanly on an AutoResetEvent when idle (0% idle CPU &amp; GPU!).
/// - Waits on DXGI Flip Model FrameLatencyWaitableObject (MaximumFrameLatency=1) before drawing.
/// - Zero D3DImage.Lock, zero D3D9Ex, zero per-stroke Flush().
/// </summary>
internal sealed class D3D11RenderThread : IDisposable
{
    private readonly SwapChainPresenter _presenter;
    private readonly Action _onDeviceLost;
    private readonly ConcurrentQueue<D3D11RenderCommand> _queue = new();
    private readonly AutoResetEvent _wakeEvent = new(false);
    private readonly ManualResetEventSlim _initReady = new(false);
    private readonly Thread _thread;

    private volatile bool _running = true;
    private volatile bool _initializedOk;
    private volatile bool _disposed;
    private long _completedFrames;
    private double _lastFrameCpuMs;
    private double _lastGpuWorkMs;
    private double _estimatedVramMb;
    private int _bakedTileCount;
    private string _adapterName = "Direct3D 11";

    // Render-thread-only state (ZERO locks needed during frame draw!)
    private D3D11DeviceHost? _host;
    private GpuInkResources? _resources;
    private GpuTimestampProfiler? _profiler;

    private int _pixelW;
    private int _pixelH;
    private double _dpiScale = 1.0;
    private double _offsetX;
    private double _offsetY;
    private double _zoom = 1.0;
    private System.Windows.Media.Color _bgColor = System.Windows.Media.Color.FromRgb(27, 67, 50);
    private BackgroundPattern _pattern = BackgroundPattern.None;
    private List<D3D11ImageDrawItem> _images = new();
    private List<GpuStrokeMesh> _liveMeshes = new();
    private bool _isInteractiveZoom;
    private long _lastZoomChangeTicks;

    public D3D11RenderThread(SwapChainPresenter presenter, int initialWidthPx, int initialHeightPx, double dpiScale, Action onDeviceLost)
    {
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _onDeviceLost = onDeviceLost;
        _pixelW = Math.Max(64, initialWidthPx);
        _pixelH = Math.Max(64, initialHeightPx);
        _dpiScale = dpiScale > 0.25 ? dpiScale : 1.0;

        _thread = new Thread(RenderLoop)
        {
            Name = "OhiBoard.D3D11RenderThread",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _thread.Start();
        _initReady.Wait(TimeSpan.FromSeconds(5));
    }

    public bool IsReady => _initializedOk && !_disposed && _running;
    public string AdapterName => _adapterName;
    public long CompletedFrames => Volatile.Read(ref _completedFrames);
    public double LastFrameCpuMs => _lastFrameCpuMs;
    public double LastGpuWorkMs => _lastGpuWorkMs;
    public double EstimatedVramMb => _estimatedVramMb;
    public int BakedTileCount => _bakedTileCount;
    public int PixelWidth => _pixelW;
    public int PixelHeight => _pixelH;

    public void Enqueue(D3D11RenderCommand cmd)
    {
        if (_disposed || !_running) return;
        _queue.Enqueue(cmd);
        _wakeEvent.Set();
    }

    private void RenderLoop()
    {
        try
        {
            _host = D3D11DeviceHost.TryCreate();
            if (_host == null)
            {
                _initializedOk = false;
                _initReady.Set();
                return;
            }
            _adapterName = _host.AdapterName;

            if (!_presenter.InitializeSwapChain(_host, _pixelW, _pixelH, maxFrameLatency: 1))
            {
                _initializedOk = false;
                _initReady.Set();
                return;
            }

            _resources = new GpuInkResources(_host);
            _profiler = new GpuTimestampProfiler(_host.Device);
            _initializedOk = true;
            _initReady.Set();

            // Render initial clear frame immediately
            RenderOneFrame();

            while (_running)
            {
                // Idle sleep when queue is empty -> 0% idle CPU & 0% idle GPU!
                if (_queue.IsEmpty)
                {
                    _wakeEvent.WaitOne(250);
                    if (!_running) break;
                    if (_queue.IsEmpty) continue;
                }

                bool needRender = DrainCommands();
                if (!_running) break;
                if (!needRender) continue;

                if (_host.IsDeviceRemoved())
                {
                    _running = false;
                    _onDeviceLost();
                    break;
                }

                // Wait on DXGI Flip Model waitable object (MaximumFrameLatency=1) so we NEVER queue stale frames!
                _presenter.WaitForFrameSlot(40);
                // Re-drain any newer pointer/viewport packets that arrived during VSync wait for minimum end-to-end latency!
                DrainCommands();
                if (!_running) break;

                RenderOneFrame();
            }
        }
        catch (Exception ex)
        {
            OhiBoardDebugLogger.LogError("D3D11", "RenderThread crashed -> fallback", ex);
            _initializedOk = false;
            _initReady.Set();
            if (!_disposed) _onDeviceLost();
        }
        finally
        {
            try { _profiler?.Dispose(); } catch { }
            try { _resources?.Dispose(); } catch { }
            try { _presenter.ReleaseGpuOnRenderThread(); } catch { }
            try { _host?.Dispose(); } catch { }
            _profiler = null;
            _resources = null;
            _host = null;
        }
    }

    private bool DrainCommands()
    {
        bool dirty = false;
        while (_queue.TryDequeue(out var cmd))
        {
            switch (cmd.Kind)
            {
                case D3D11CommandKind.Shutdown:
                    _running = false;
                    return false;

                case D3D11CommandKind.Resize:
                {
                    int w = Math.Max(64, cmd.WidthPx);
                    int h = Math.Max(64, cmd.HeightPx);
                    if (cmd.DpiScale > 0.25) _dpiScale = cmd.DpiScale;
                    if (w != _pixelW || h != _pixelH)
                    {
                        _pixelW = w;
                        _pixelH = h;
                        _presenter.ResizeSwapChain(_host!, w, h);
                        dirty = true;
                    }
                    break;
                }

                case D3D11CommandKind.SetViewport:
                {
                    if (Math.Abs(cmd.Zoom - _zoom) > 1e-4)
                    {
                        _lastZoomChangeTicks = Stopwatch.GetTimestamp();
                        _isInteractiveZoom = true;
                    }
                    _offsetX = cmd.OffsetX;
                    _offsetY = cmd.OffsetY;
                    _zoom = cmd.Zoom;
                    if (cmd.DpiScale > 0.25) _dpiScale = cmd.DpiScale;
                    dirty = true;
                    break;
                }

                case D3D11CommandKind.SetBackground:
                    _bgColor = cmd.BackgroundColor;
                    _pattern = cmd.Pattern;
                    dirty = true;
                    break;

                case D3D11CommandKind.SetImages:
                    _images = cmd.Images ?? new List<D3D11ImageDrawItem>();
                    dirty = true;
                    break;

                case D3D11CommandKind.SyncFullPage:
                    _resources!.ClearAllCommitted();
                    if (cmd.MeshList != null)
                    {
                        for (int i = 0; i < cmd.MeshList.Count; i++)
                        {
                            _resources.AddCommittedMesh(cmd.MeshList[i]);
                        }
                    }
                    if (cmd.Images != null) _images = cmd.Images;
                    _bgColor = cmd.BackgroundColor;
                    _pattern = cmd.Pattern;
                    _offsetX = cmd.OffsetX;
                    _offsetY = cmd.OffsetY;
                    _zoom = cmd.Zoom;
                    dirty = true;
                    break;

                case D3D11CommandKind.AddCommittedMesh:
                    if (cmd.SingleMesh != null) _resources!.AddCommittedMesh(cmd.SingleMesh);
                    if (cmd.MeshList != null)
                    {
                        for (int i = 0; i < cmd.MeshList.Count; i++) _resources!.AddCommittedMesh(cmd.MeshList[i]);
                    }
                    dirty = true;
                    break;

                case D3D11CommandKind.RemoveCommittedStrokes:
                    if (cmd.RemovedStrokes != null)
                    {
                        for (int i = 0; i < cmd.RemovedStrokes.Count; i++)
                        {
                            _resources!.RemoveCommittedStroke(cmd.RemovedStrokes[i]);
                        }
                    }
                    dirty = true;
                    break;

                case D3D11CommandKind.UpdateLiveMeshes:
                    _liveMeshes = cmd.MeshList ?? new List<GpuStrokeMesh>();
                    dirty = true;
                    break;

                case D3D11CommandKind.ClearAll:
                    _resources!.ClearAllCommitted();
                    _liveMeshes.Clear();
                    _images.Clear();
                    dirty = true;
                    break;

                case D3D11CommandKind.SetTileBudget:
                    _resources!.SetTileBudgetMb(cmd.TileBudgetMb);
                    break;

                case D3D11CommandKind.RequestRedraw:
                    dirty = true;
                    break;
            }
        }
        return dirty;
    }

    private void RenderOneFrame()
    {
        if (_host == null || _resources == null || _presenter.RenderTargetView == null) return;

        long t0 = Stopwatch.GetTimestamp();
        if (_isInteractiveZoom && (t0 - _lastZoomChangeTicks) * 1000.0 / Stopwatch.Frequency > 160.0)
        {
            _isInteractiveZoom = false;
        }

        _resources.NextFrame();
        var ctx = _host.Context;
        var rtv = _presenter.RenderTargetView;
        var dsv = _presenter.DepthStencilView;

        _profiler?.BeginFrame(ctx);

        // 1. Background + Infinite Pattern Shader (1 full-screen triangle, 0 CPU loops!)
        ctx.OMSetRenderTargets(rtv, dsv);
        ctx.RSSetViewport(new Viewport(0, 0, _pixelW, _pixelH));
        ctx.RSSetState(_host.NoCullRasterizer);
        ctx.OMSetDepthStencilState(_host.DepthDisabledState);
        ctx.OMSetBlendState(null);

        DrawBackground();

        // Update world -> NDC ViewProjection matrix ONCE for all world-space passes!
        _host.UpdateFrameConstants(_offsetX, _offsetY, _zoom, _dpiScale, _pixelW, _pixelH);

        // 2. Below-Ink BoardImageItems (360° rotated GPU quads)
        if (_images.Count > 0)
        {
            _resources.RenderImages(_images, aboveStrokes: false);
        }

        // 3. Committed Ink (L2 512x512 GPU Tiles + L1 Batched Visible Strokes)
        _resources.RenderCommittedVisible(rtv, dsv, _offsetX, _offsetY, _zoom, _dpiScale, _pixelW, _pixelH, _isInteractiveZoom);

        // 4. Active L0 Live Strokes (drawn on top with 0ms commit latency!)
        if (_liveMeshes.Count > 0)
        {
            _resources.RenderLiveMeshes(_liveMeshes, dsv);
        }

        // 5. Above-Ink BoardImageItems
        if (_images.Count > 0)
        {
            _resources.RenderImages(_images, aboveStrokes: true);
        }

        _profiler?.EndFrame(ctx);

        long tPresent0 = Stopwatch.GetTimestamp();
        bool presentOk = _presenter.Present(syncInterval: 1);
        long tEnd = Stopwatch.GetTimestamp();

        if (!presentOk && _host.IsDeviceRemoved())
        {
            _running = false;
            _onDeviceLost();
            return;
        }

        double invMs = 1000.0 / Stopwatch.Frequency;
        _lastFrameCpuMs = (tEnd - t0) * invMs;
        _lastGpuWorkMs = _profiler?.LastGpuWorkMs ?? 0;
        _estimatedVramMb = _resources.EstimatedVramMb + (_pixelW * _pixelH * 4.0 * 3.0) / (1024.0 * 1024.0);
        _bakedTileCount = _resources.BakedTileCount;
        long frameNum = Interlocked.Increment(ref _completedFrames);

        if ((frameNum & 63) == 0)
        {
            _resources.PruneUnusedImageTextures();
        }

        if (RenderTelemetry.Enabled)
        {
            var ev = RenderTelemetryEvent.Create(RenderTelemetryKind.GpuTimestamp, frameId: (int)frameNum);
            ev.PresentMs = (tEnd - tPresent0) * invMs;
            ev.GpuWorkMs = _lastGpuWorkMs;
            RenderTelemetry.Record(in ev);
        }
    }

    private void DrawBackground()
    {
        var ctx = _host!.Context;
        bool isDark = (0.299 * _bgColor.R + 0.587 * _bgColor.G + 0.114 * _bgColor.B) < 128.0;
        Vector4 lineCol = isDark
            ? new Vector4(1f, 1f, 1f, 0.11f)
            : new Vector4(0.06f, 0.09f, 0.16f, 0.12f);

        _host.UpdateBgConstants(new BgConstants
        {
            BgColor = new Vector4(_bgColor.R / 255f, _bgColor.G / 255f, _bgColor.B / 255f, 1f),
            LineColor = lineCol,
            ViewportParams = new Vector4(
                (float)(_offsetX * _dpiScale),
                (float)(_offsetY * _dpiScale),
                (float)(_zoom * _dpiScale),
                (float)(int)_pattern),
            ScreenSize = new Vector4(_pixelW, _pixelH, (float)_dpiScale, 0f)
        });

        ctx.IASetInputLayout(null);
        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.VSSetShader(_host.BgVs);
        ctx.PSSetShader(_host.BgPs);
        ctx.PSSetConstantBuffer(0, _host.BgConstantBuffer);
        ctx.Draw(3, 0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _running = false;
        _queue.Enqueue(new D3D11RenderCommand { Kind = D3D11CommandKind.Shutdown });
        _wakeEvent.Set();
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
        {
            _thread.Join(TimeSpan.FromSeconds(2));
        }
        _wakeEvent.Dispose();
        _initReady.Dispose();
    }
}
