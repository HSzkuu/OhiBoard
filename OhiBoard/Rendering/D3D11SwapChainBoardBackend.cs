using System.Windows;
using System.Windows.Media;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Rendering.Direct3D11;
using OhiBoard.Rendering.Ink;
using OhiBoard.Services;

namespace OhiBoard.Rendering;

/// <summary>
/// Third-generation OhiBoard GPU ink backend:
/// - Vortice.Windows Direct3D 11 + DXGI 1.3 FLIP_DISCARD Waitable SwapChain (MaximumFrameLatency=1)
/// - Dedicated high-priority render thread + lock-free command queue + 0% idle sleep
/// - Incremental GPU triangle-strip meshes (InkVertex) + O(1) pen-up seal + 6-brush HLSL shaders
/// - Pure GPU ViewProjection matrix pan/zoom + L0/L1/L2 512x512 tile LRU cache (96 MiB default budget)
/// - Zero D3D9Ex, zero D3DImage.Lock, zero per-stroke GPU Flush!
/// </summary>
internal sealed class D3D11SwapChainBoardBackend : IBoardRenderBackend
{
    public static readonly Color ChromaKeyColor = Color.FromRgb(4, 5, 6); // #040506 -> COLORREF 0x00060504 (near-black, zero magenta edge fringe)
    public const uint ChromaKeyColorRef = 0x00060504u;

    private readonly RenderBackendContext _ctx;
    private readonly SwapChainPresenter _presenter;
    private readonly D3D11RenderThread _renderThread;
    private readonly Dictionary<StrokeItem, StrokeTessellator.LiveStrokeMeshBuilder> _liveBuilders = new();

    private bool _attached;
    private bool _disposed;
    private long _generation;

    public SwapChainPresenter Presenter => _presenter;
    public D3D11RenderThread RenderThread => _renderThread;

    public D3D11SwapChainBoardBackend(RenderBackendContext ctx, int initialWidthPx = 1280, int initialHeightPx = 720, double dpiScale = 1.0)
    {
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _presenter = new SwapChainPresenter(initialWidthPx, initialHeightPx) { DpiScale = dpiScale };
        _renderThread = new D3D11RenderThread(
            _presenter,
            initialWidthPx,
            initialHeightPx,
            dpiScale,
            onDeviceLost: () => _ctx.Dispatcher.BeginInvoke(() => _ctx.RequestFallbackToWpf()));

        if (!_renderThread.IsReady)
        {
            Dispose();
            throw new InvalidOperationException("Direct3D 11 Flip SwapChain initialization failed.");
        }

        ApplyHardwareTuning(ctx.GetTuning());
        OhiBoardDebugLogger.Log("D3D11", $"D3D11SwapChainBoardBackend READY adapter='{_renderThread.AdapterName}' {initialWidthPx}x{initialHeightPx}px");
    }

    public string BackendId => "Direct3D11";
    public string DisplayLabel => IsReady
        ? $"Direct3D 11 SwapChain ({_renderThread.PixelWidth}×{_renderThread.PixelHeight}px · GPU {_renderThread.LastGpuWorkMs:0.0}ms / ~{_renderThread.EstimatedVramMb:0.0}MB)"
        : "Direct3D 11 SwapChain (未就绪)";
    public bool IsReady => _attached && !_disposed && _renderThread.IsReady;
    public bool IsGpuCacheActive => IsReady;
    public int ActiveBucketCount => IsReady ? Math.Max(1, _renderThread.BakedTileCount) : 0;
    public double CacheScale => 1.0;
    public bool SupportsLiveChunkStreaming => false; // Uses native L0 GPU vertex buffer directly!
    public bool OwnsFullCanvasPresentation => true;
    public long Generation => _generation;

    public void Attach(ContainerVisual committedLayer, DrawingVisual d2dLayer)
    {
        if (_disposed) return;
        _attached = true;
        _generation++;
        // Clear WPF & D2D layers completely so ONLY D3D11 draws the board
        committedLayer.Children.Clear();
        using (DrawingContext dc = d2dLayer.RenderOpen()) { }
    }

    public void Detach()
    {
        _generation++;
        _attached = false;
        _liveBuilders.Clear();
        _presenter.SetVisible(false);
    }

    public void BindPage(BoardPage page)
    {
        _generation++;
        _liveBuilders.Clear();
        SyncFullPage(page);
    }

    public void OnViewportChanged(BoardPage page)
    {
        if (!_attached || _disposed) return;
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.SetViewport,
            OffsetX = page.OffsetX,
            OffsetY = page.OffsetY,
            Zoom = page.Zoom,
            DpiScale = _ctx.GetDpiScale()
        });
    }

    public void OnResize(double viewportWidthDip, double viewportHeightDip, double dpiScale)
    {
        if (!_attached || _disposed) return;
        double s = dpiScale > 0.25 ? dpiScale : 1.0;
        _presenter.DpiScale = s;
        int pw = Math.Max(64, (int)Math.Round(viewportWidthDip * s));
        int ph = Math.Max(64, (int)Math.Round(viewportHeightDip * s));
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.Resize,
            WidthPx = pw,
            HeightPx = ph,
            DpiScale = s
        });
    }

    public void ApplyHardwareTuning(HardwareTuningPlan plan)
    {
        if (_disposed || plan == null) return;
        double tileBudgetMb = plan.EffectiveTier switch
        {
            PerformanceTier.UltraLight => 64.0,
            PerformanceTier.Balanced => 96.0,
            _ => 192.0
        };
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.SetTileBudget,
            TileBudgetMb = tileBudgetMb
        });
    }

    public bool TryStreamLiveChunk(StrokeItem stroke, int startIndex, int endIndex, BoardPage page) => false;
    public void CancelStreamedLiveStroke(StrokeItem stroke, BoardPage page) => OnLiveStrokeCancelled(stroke);

    public void OnLiveStrokeStarted(StrokeItem stroke)
    {
        if (!_attached || _disposed) return;
        var builder = new StrokeTessellator.LiveStrokeMeshBuilder(stroke, 256);
        builder.UpdateIncremental(out _, out _);
        _liveBuilders[stroke] = builder;
        PublishLiveMeshesToRenderThread();
    }

    public void OnLiveStrokeUpdated(StrokeItem stroke)
    {
        if (!_attached || _disposed) return;
        if (!_liveBuilders.TryGetValue(stroke, out var builder))
        {
            builder = new StrokeTessellator.LiveStrokeMeshBuilder(stroke, Math.Max(256, stroke.Points.Count * 2));
            _liveBuilders[stroke] = builder;
        }
        if (builder.UpdateIncremental(out _, out _))
        {
            PublishLiveMeshesToRenderThread();
        }
    }

    public void OnLiveStrokeCancelled(StrokeItem stroke)
    {
        if (_liveBuilders.Remove(stroke) && _attached && !_disposed)
        {
            PublishLiveMeshesToRenderThread();
        }
    }

    public void OnBackgroundChanged(BoardPage page)
    {
        if (!_attached || _disposed) return;
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.SetBackground,
            BackgroundColor = page.BackgroundColor,
            Pattern = page.Pattern
        });
    }

    public void OnImagesChanged(BoardPage page)
    {
        if (!_attached || _disposed) return;
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.SetImages,
            Images = SnapshotImages(page)
        });
    }

    public bool ApplyEditDelta(BoardEditDelta delta, LiveCommitHint? liveHint = null)
    {
        if (!_attached || _disposed) return false;
        if (delta.RequiresFullStrokeResync) return false;

        // 1. O(1) Pen-Up Seal: reuses the ALREADY tessellated LiveStrokeMeshBuilder directly with ZERO re-tessellation!
        if (delta.Kind == BoardEditKind.StrokeAdded && delta.SingleAddedStroke != null)
        {
            var stroke = delta.SingleAddedStroke;
            GpuStrokeMesh mesh;
            if (_liveBuilders.Remove(stroke, out var liveBuilder))
            {
                if (liveHint.HasValue && liveHint.Value.TaperStartIndex < stroke.Points.Count)
                {
                    liveBuilder.RebuildTailAfterTaper(liveHint.Value.TaperStartIndex);
                }
                else
                {
                    liveBuilder.UpdateIncremental(out _, out _);
                }
                mesh = liveBuilder.Seal();
                // Push updated (empty/remaining) live list + sealed committed mesh atomically
                PublishLiveMeshesToRenderThread();
            }
            else
            {
                mesh = StrokeTessellator.TessellateCommitted(stroke);
            }

            _renderThread.Enqueue(new D3D11RenderCommand
            {
                Kind = D3D11CommandKind.AddCommittedMesh,
                SingleMesh = mesh
            });
            return true;
        }

        // 2. Incremental Erase Step / Undo / Redo: remove deleted strokes + tessellate only added fragments!
        if (delta.Kind is BoardEditKind.EraseStep or BoardEditKind.Undo or BoardEditKind.Redo)
        {
            if (delta.RemovedStrokes is { Count: > 0 })
            {
                // Copy snapshot list because BoardEditor reuses scratch lists across rapid erase steps!
                var removedCopy = new List<StrokeItem>(delta.RemovedStrokes);
                _renderThread.Enqueue(new D3D11RenderCommand
                {
                    Kind = D3D11CommandKind.RemoveCommittedStrokes,
                    RemovedStrokes = removedCopy
                });
            }

            if (delta.AddedStrokes is { Count: > 0 })
            {
                var addedMeshes = new List<GpuStrokeMesh>(delta.AddedStrokes.Count);
                for (int i = 0; i < delta.AddedStrokes.Count; i++)
                {
                    addedMeshes.Add(StrokeTessellator.TessellateCommitted(delta.AddedStrokes[i]));
                }
                _renderThread.Enqueue(new D3D11RenderCommand
                {
                    Kind = D3D11CommandKind.AddCommittedMesh,
                    MeshList = addedMeshes
                });
            }
            return true;
        }

        return true;
    }

    public void SyncFullPage(BoardPage page)
    {
        if (!_attached || _disposed) return;
        int n = page.Strokes.Count;
        var meshes = new List<GpuStrokeMesh>(n);

        if (n >= 32)
        {
            var arr = new GpuStrokeMesh[n];
            Parallel.For(0, n, i =>
            {
                arr[i] = StrokeTessellator.TessellateCommitted(page.Strokes[i]);
            });
            meshes.AddRange(arr);
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                meshes.Add(StrokeTessellator.TessellateCommitted(page.Strokes[i]));
            }
        }

        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.SyncFullPage,
            MeshList = meshes,
            Images = SnapshotImages(page),
            BackgroundColor = page.BackgroundColor,
            Pattern = page.Pattern,
            OffsetX = page.OffsetX,
            OffsetY = page.OffsetY,
            Zoom = page.Zoom
        });
    }

    public void ClearAll()
    {
        _generation++;
        _liveBuilders.Clear();
        if (_attached && !_disposed)
        {
            _renderThread.Enqueue(new D3D11RenderCommand { Kind = D3D11CommandKind.ClearAll });
        }
    }

    public void FlushPresent()
    {
        // Render thread autonomously paces & presents on DXGI Flip Model WaitableObject — zero UI-thread stall!
    }

    public double EstimateMemoryMb() => IsReady ? _renderThread.EstimatedVramMb : 0;

    public void SyncNativeBoundsBehind(IntPtr mainHwnd, int screenX, int screenY, int widthPx, int heightPx, double dpiScale, bool visible)
    {
        if (_disposed) return;
        _presenter.DpiScale = dpiScale > 0.25 ? dpiScale : 1.0;
        _presenter.SyncBoundsBehind(mainHwnd, screenX, screenY, widthPx, heightPx, visible && _attached);
        if (visible && _attached && widthPx >= 16 && heightPx >= 16)
        {
            _renderThread.Enqueue(new D3D11RenderCommand
            {
                Kind = D3D11CommandKind.Resize,
                WidthPx = widthPx,
                HeightPx = heightPx,
                DpiScale = _presenter.DpiScale
            });
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
        _renderThread.Dispose();
        _presenter.Dispose();
    }

    private void PublishLiveMeshesToRenderThread()
    {
        var list = new List<GpuStrokeMesh>(_liveBuilders.Count);
        foreach (var b in _liveBuilders.Values)
        {
            if (b.VertexCount == 0 || b.IndexCount == 0) continue;
            // Lightweight snapshot of active live arrays for lock-free render-thread read
            var vCopy = new InkVertex[b.VertexCount];
            var iCopy = new uint[b.IndexCount];
            Array.Copy(b.Vertices, vCopy, b.VertexCount);
            Array.Copy(b.Indices, iCopy, b.IndexCount);
            list.Add(new GpuStrokeMesh
            {
                Owner = b.Stroke,
                Vertices = vCopy,
                VertexCount = b.VertexCount,
                Indices = iCopy,
                IndexCount = b.IndexCount,
                IsHighlighter = b.Stroke.IsHighlighter,
                RenderOrder = long.MaxValue,
                WorldBounds = b.Stroke.Bounds
            });
        }
        _renderThread.Enqueue(new D3D11RenderCommand
        {
            Kind = D3D11CommandKind.UpdateLiveMeshes,
            MeshList = list
        });
    }

    private static List<D3D11ImageDrawItem> SnapshotImages(BoardPage page)
    {
        var list = new List<D3D11ImageDrawItem>(page.Images.Count);
        for (int i = 0; i < page.Images.Count; i++)
        {
            var img = page.Images[i];
            var bmp = img.Image;
            if (!bmp.IsFrozen && bmp.CanFreeze) bmp.Freeze();
            list.Add(new D3D11ImageDrawItem
            {
                Bitmap = bmp,
                X = img.X,
                Y = img.Y,
                Width = img.Width,
                Height = img.Height,
                RotationDegrees = img.RotationDegrees,
                IsAboveStrokes = img.IsAboveStrokes
            });
        }
        return list;
    }
}
