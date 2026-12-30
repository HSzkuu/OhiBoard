using System.IO;
using System.Windows.Media;
using OhiBoard.Documents;
using OhiBoard.Models;

namespace OhiBoard.Services;

internal readonly record struct SavedWorkspaceUiState(
    bool CameraVisible,
    BoardTool Tool,
    Color PenColor,
    BrushStyle PenBrush,
    double PenThickness);

/// <summary>
/// Isolated transaction scope for foreground classroom stress tests:
/// - Suspends DocumentSaveCoordinator so synthetic stress strokes NEVER touch real auto-saves or user files.
/// - Allocates an independent temporary BoardSession and dedicated temporary directory under %TEMP%.
/// - Provides an idempotent RestoreAndDispose() guaranteed to restore the exact original BoardSession,
///   tool/camera UI state, coordinator suspension, and delete all temporary stress artifacts whether the run
///   finishes normally, cancels, throws, or is interrupted by window closing!
/// </summary>
internal sealed class StressRunSession : IDisposable
{
    private readonly DocumentSaveCoordinator _saveCoordinator;
    private readonly Action<BoardSession> _applyActiveSession;
    private readonly Action<SavedWorkspaceUiState>? _restoreUiState;
    private int _restored;

    public BoardSession RealSessionBackup { get; }
    public BoardSession TemporarySession { get; }
    public SavedWorkspaceUiState SavedUiState { get; }
    public string TempRootDirectory { get; }
    public CancellationTokenSource Cts { get; } = new();
    public bool IsRestored => Volatile.Read(ref _restored) != 0;

    private StressRunSession(
        DocumentSaveCoordinator saveCoordinator,
        BoardSession realSession,
        BoardSession tempSession,
        SavedWorkspaceUiState savedUiState,
        string tempRootDir,
        Action<BoardSession> applyActiveSession,
        Action<SavedWorkspaceUiState>? restoreUiState)
    {
        _saveCoordinator = saveCoordinator;
        RealSessionBackup = realSession;
        TemporarySession = tempSession;
        SavedUiState = savedUiState;
        TempRootDirectory = tempRootDir;
        _applyActiveSession = applyActiveSession;
        _restoreUiState = restoreUiState;
    }

    public static StressRunSession Begin(
        DocumentSaveCoordinator saveCoordinator,
        BoardSession realSession,
        SavedWorkspaceUiState savedUiState,
        Action<BoardSession> applyActiveSession,
        Action<SavedWorkspaceUiState>? restoreUiState = null,
        BoardPage? initialTempPage = null)
    {
        if (saveCoordinator == null) throw new ArgumentNullException(nameof(saveCoordinator));
        if (realSession == null) throw new ArgumentNullException(nameof(realSession));
        if (applyActiveSession == null) throw new ArgumentNullException(nameof(applyActiveSession));

        string tempDir = Path.Combine(Path.GetTempPath(), $"OhiBoard_StressRun_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        // 1. Suspend real auto-saves BEFORE swapping sessions so zero synthetic mutations can ever trigger a real backup
        saveCoordinator.SetSuspended(true);

        // 2. Create completely isolated temporary BoardSession
        var tempPage = initialTempPage ?? new BoardPage
        {
            BackgroundColor = Color.FromRgb(27, 67, 50),
            Pattern = BackgroundPattern.None
        };
        var tempSession = new BoardSession(tempPage);
        applyActiveSession(tempSession);

        return new StressRunSession(
            saveCoordinator,
            realSession,
            tempSession,
            savedUiState,
            tempDir,
            applyActiveSession,
            restoreUiState);
    }

    public string GetTempFilePath(string fileName) => Path.Combine(TempRootDirectory, fileName);

    public string CreateTempSubDirectory(string name)
    {
        string sub = Path.Combine(TempRootDirectory, name);
        Directory.CreateDirectory(sub);
        return sub;
    }

    public void Cancel()
    {
        try { Cts.Cancel(); } catch { }
    }

    /// <summary>
    /// Idempotently cancels the stress run, restores the untouched real BoardSession and UI state,
    /// re-enables DocumentSaveCoordinator, and deletes all temporary stress files.
    /// Safe to call from both Window_Closing and the stress runner's finally block!
    /// </summary>
    public void RestoreAndDispose()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0) return;

        try { Cts.Cancel(); } catch { }
        try { _applyActiveSession(RealSessionBackup); } catch { }
        try { _restoreUiState?.Invoke(SavedUiState); } catch { }
        _saveCoordinator.SetSuspended(false);

        try
        {
            if (Directory.Exists(TempRootDirectory))
                Directory.Delete(TempRootDirectory, recursive: true);
        }
        catch { }

        try { Cts.Dispose(); } catch { }
    }

    public void Dispose() => RestoreAndDispose();
}
