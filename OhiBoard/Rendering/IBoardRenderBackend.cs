using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OhiBoard.Editing;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Rendering;

/// <summary>
/// Shared callbacks and read-only host accessors provided to the active render backend.
/// Kept internal so plugin public API remains untouched while isolating WPF/D2D (and future SwapChain).
/// </summary>
internal sealed class RenderBackendContext
{
    public required Func<BoardPage> GetPage { get; init; }
    public required Func<StrokeSpatialIndex> GetSpatialIndex { get; init; }
    public required Func<Size> GetViewportSizeDip { get; init; }
    public required Func<double> GetDpiScale { get; init; }
    public required Func<HardwareTuningPlan> GetTuning { get; init; }
    public required Dispatcher Dispatcher { get; init; }
    public required Action RequestFrameFlush { get; init; }
    public required Action RequestFullResync { get; init; }
    public required Action<StrokeItem, DrawingContext> DrawStroke { get; init; }
    public required Func<StrokeItem, StreamGeometry?> BuildStrokeGeometry { get; init; }
    public required Action RequestFallbackToWpf { get; init; }
}

/// <summary>
/// Optional handoff hint from live-stroke rendering into committed backend storage on normal pen-up.
/// </summary>
internal readonly struct LiveCommitHint
{
    public Visual? PromotedWpfVisual { get; init; }
    public int D2DStreamedEndIndex { get; init; }
    public bool D2DStreamedContinuous { get; init; }
    public bool SingleVisualOnly { get; init; }
    public double D2DStreamedOffsetX { get; init; }
    public double D2DStreamedOffsetY { get; init; }
    public double D2DStreamedZoom { get; init; }
    public int TaperStartIndex { get; init; }
}

/// <summary>
/// Minimal internal contract for committed-ink rendering backends (WPF 512px spatial tiles, Direct2D 1.1,
/// and future validated SwapChain). Only ONE backend is active on a canvas at any time.
/// </summary>
internal interface IBoardRenderBackend : IDisposable
{
    string BackendId { get; }
    string DisplayLabel { get; }
    bool IsReady { get; }
    bool IsGpuCacheActive { get; }
    int ActiveBucketCount { get; }
    double CacheScale { get; }
    bool SupportsLiveChunkStreaming { get; }
    /// <summary>
    /// True when the backend renders background, images, committed strokes, AND live strokes on its own native SwapChain surface
    /// (bypassing WPF DrawingVisuals completely while WPF paints a color-key cutout for overlay toolbars).
    /// </summary>
    bool OwnsFullCanvasPresentation => false;
    long Generation { get; }

    void Attach(ContainerVisual committedLayer, DrawingVisual d2dLayer);
    void Detach();
    void BindPage(BoardPage page);
    void OnViewportChanged(BoardPage page);
    void OnResize(double viewportWidthDip, double viewportHeightDip, double dpiScale);
    void ApplyHardwareTuning(HardwareTuningPlan plan);

    bool TryStreamLiveChunk(StrokeItem stroke, int startIndex, int endIndex, BoardPage page);
    void CancelStreamedLiveStroke(StrokeItem stroke, BoardPage page);

    void OnLiveStrokeStarted(StrokeItem stroke) { }
    void OnLiveStrokeUpdated(StrokeItem stroke) { }
    void OnLiveStrokeCancelled(StrokeItem stroke) { }
    void OnBackgroundChanged(BoardPage page) { }
    void OnImagesChanged(BoardPage page) { }

    bool ApplyEditDelta(BoardEditDelta delta, LiveCommitHint? liveHint = null);
    void SyncFullPage(BoardPage page);
    void ClearAll();
    void FlushPresent();
    double EstimateMemoryMb();
}
