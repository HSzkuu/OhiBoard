using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.RenderBench;

public sealed record BenchOptions(
    string BackendName,
    int InternalWidth,
    int InternalHeight,
    int OutputWidth,
    int OutputHeight,
    int MaxFrameLatency,
    double DurationSec,
    string OutputDir,
    int RunIndex);

public sealed record ScenarioMetrics(
    string Backend,
    string ScenarioId,
    string ScenarioName,
    int InternalWidth,
    int InternalHeight,
    int OutputWidth,
    int OutputHeight,
    int MaxFrameLatency,
    double ElapsedMs,
    int DisplayFrames,
    double AvgFps,
    double FrameP50Ms,
    double FrameP95Ms,
    double FrameP99Ms,
    double FrameMaxMs,
    double OverBudget25Pct,
    double LiveFlushP50Ms,
    double LiveFlushP95Ms,
    double CommitP50Ms,
    double CommitP95Ms,
    double CommitP99Ms,
    double EraseP50Ms,
    double EraseP95Ms,
    double InputToPresentP50Ms,
    double InputToPresentP95Ms,
    double InputToPresentMaxMs,
    double GpuWorkP50Ms,
    double GpuWorkP95Ms,
    double WorkingSetStartMb,
    double WorkingSetPeakMb,
    double WorkingSetEndMb,
    double ManagedHeapMb,
    double EstimatedGpuMb,
    int HandleCount,
    int GcGen0,
    int GcGen1,
    int GcGen2,
    double CpuUsagePct,
    long FullRebuildCount,
    long CancelledRebuildCount,
    long PresentCount,
    int MaxSubmitsPerFrame,
    int FinalStrokeCount,
    bool UndoRedoParityOk,
    string Notes);

/// <summary>
/// Minimal shared whiteboard rendering benchmark interface so Backend A (WPF),
/// Backend B (D2D + D3DImage), and Backend C (D2D + DXGI Flip SwapChain)
/// execute the EXACT same replay timeline, brushes, images, and viewport operations.
/// </summary>
public interface IBoardBenchBackend : IDisposable
{
    string Name { get; }
    int InternalPixelWidth { get; }
    int InternalPixelHeight { get; }
    double EstimatedGpuMb { get; }
    int CurrentStrokeCount { get; }

    void Initialize(BenchOptions options);
    void ResetPage(IReadOnlyList<StrokeItem> preloadStrokes, int preloadImageCount);
    void DispatchEvent(in ReplayEvent ev, long inputTimestampTicks);
    void FlushPendingWork();
    void Undo();
    void Redo();

    /// <summary>
    /// Runs one deterministic replay scenario on a real visible HWND using a monotonic fixed timeline
    /// (does NOT artificially stall input waiting for the previous frame!).
    /// </summary>
    ScenarioMetrics RunScenario(ReplayScenario scenario, string? rawCsvPath);
}
