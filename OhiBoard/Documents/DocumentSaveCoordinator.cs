using System.Diagnostics;
using System.IO;
using OhiBoard.Services;

namespace OhiBoard.Documents;

internal enum SaveKind
{
    ManualSave,
    SaveAs,
    AutoSave,
    ExitAutoSave
}

internal enum SaveStatus
{
    Succeeded,
    Skipped,
    Deferred,
    TimedOut,
    Failed,
    StaleSessionIgnored
}

internal sealed record SaveResult(
    SaveStatus Status,
    SaveKind Kind,
    Guid SessionId,
    long Revision,
    long RequestSeq,
    string? TargetPath,
    double UiBlockMs = 0,
    double BackgroundMs = 0,
    int PageCount = 0,
    int TotalStrokes = 0,
    Exception? Error = null)
{
    public bool IsOkOrNoOp => Status is SaveStatus.Succeeded or SaveStatus.Skipped or SaveStatus.StaleSessionIgnored;
}

internal interface IDocumentSaveStorage
{
    Task SaveSnapshotAsync(string filePath, OhibDocumentService.OhibDocumentSnapshot snapshot, CancellationToken ct = default);
    Task PruneAutoSavesAsync(string directory, int maxKeep, CancellationToken ct = default);
}

internal interface ISaveClock
{
    DateTime UtcNow { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken ct = default);
}

internal sealed class OhibDocumentSaveStorage : IDocumentSaveStorage
{
    public Task SaveSnapshotAsync(string filePath, OhibDocumentService.OhibDocumentSnapshot snapshot, CancellationToken ct = default)
        => OhibDocumentService.SaveSnapshotAsync(filePath, snapshot, ct);

    public Task PruneAutoSavesAsync(string directory, int maxKeep, CancellationToken ct = default)
        => Task.Run(() =>
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                var existing = Directory.GetFiles(directory, "*" + OhibDocumentService.FileExtension)
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(fi => fi.LastWriteTimeUtc)
                    .Skip(maxKeep);
                foreach (var old in existing)
                {
                    if (ct.IsCancellationRequested) break;
                    try { old.Delete(); } catch { }
                }
            }
            catch { }
        }, ct);
}

internal sealed class SystemSaveClock : ISaveClock
{
    public DateTime UtcNow => DateTime.UtcNow;
    public Task DelayAsync(TimeSpan delay, CancellationToken ct = default) => Task.Delay(delay, ct);
}

internal sealed record AutoSaveOptions(
    bool AutoSaveEnabled,
    string AutoSaveDirectory,
    string SessionAutoSaveFileName,
    int MaxKeep,
    bool IsActivelyWriting,
    Func<OhibDocumentService.OhibWorkspaceConfig?> WorkspaceConfigProvider,
    Action? ScheduleRetry = null);

/// <summary>
/// Single coordinator for manual saves, SaveAs, coalesced auto-saves, writing-aware deferral,
/// and non-deadlocking exit flushes.
///
/// Invariants:
/// - At most ONE background write runs at a time (single-flight pump).
/// - Every request carries (SessionId, Revision, RequestSeq, SaveKind, TargetPath).
/// - Stale session completions NEVER mutate the newly opened session's path or dirty flags.
/// - Auto-saves coalesce into at most one pending follow-up capturing the freshest revision;
///   explicit ManualSave / SaveAs targets are NEVER dropped or coalesced away.
/// - Exit flush waits asynchronously and reports TimedOut/Failed explicitly (never masks as success).
/// </summary>
internal sealed class DocumentSaveCoordinator
{
    public const double MaxWritingDeferralSeconds = 30.0;

    private readonly Func<BoardSession> _getActiveSession;
    private readonly IDocumentSaveStorage _storage;
    private readonly ISaveClock _clock;

    private readonly Queue<ManualSaveRequest> _manualQueue = new();
    private PendingAutoSaveBatch? _pendingAutoSave;
    private Task? _pumpTask;
    private bool _pumpRunning;

    private long _nextRequestSeq;
    private DateTime? _autoSaveDeferredSinceUtc;
    private bool _suspended;
    private bool _exitRequested;
    private Task<SaveResult>? _inFlightExitTask;

    private sealed class ManualSaveRequest
    {
        public required long RequestSeq { get; init; }
        public required SaveKind Kind { get; init; }
        public required Guid SessionId { get; init; }
        public required long Revision { get; init; }
        public required string TargetPath { get; init; }
        public required OhibDocumentService.OhibDocumentSnapshot Snapshot { get; init; }
        public required double UiBlockMs { get; init; }
        public TaskCompletionSource<SaveResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class PendingAutoSaveBatch
    {
        public required AutoSaveOptions Options { get; set; }
        public required long RequestSeq { get; set; }
        public List<TaskCompletionSource<SaveResult>> Waiters { get; } = new();
    }

    public DocumentSaveCoordinator(
        Func<BoardSession> getActiveSession,
        IDocumentSaveStorage? storage = null,
        ISaveClock? clock = null)
    {
        _getActiveSession = getActiveSession ?? throw new ArgumentNullException(nameof(getActiveSession));
        _storage = storage ?? new OhibDocumentSaveStorage();
        _clock = clock ?? new SystemSaveClock();
    }

    public bool IsBusy => _pumpRunning || _manualQueue.Count > 0 || _pendingAutoSave != null;
    public bool IsSuspended => _suspended;
    public bool IsExitInProgress => _inFlightExitTask != null && !_inFlightExitTask.IsCompleted;

    public void SetSuspended(bool suspended)
    {
        _suspended = suspended;
        if (suspended)
        {
            _autoSaveDeferredSinceUtc = null;
            if (_pendingAutoSave != null)
            {
                var skipped = _pendingAutoSave;
                _pendingAutoSave = null;
                var active = _getActiveSession();
                var res = new SaveResult(SaveStatus.Skipped, SaveKind.AutoSave, active.SessionId, active.DocumentRevision, skipped.RequestSeq, null);
                foreach (var w in skipped.Waiters) w.TrySetResult(res);
            }
        }
    }

    /// <summary>
    /// Captures the document snapshot synchronously on the UI thread right when requested,
    /// then enqueues the explicit target path so back-to-back Save / SaveAs requests are never lost.
    /// </summary>
    public Task<SaveResult> SaveManualAsync(
        string targetPath,
        SaveKind kind,
        OhibDocumentService.OhibWorkspaceConfig? workspaceConfig)
    {
        if (kind is not (SaveKind.ManualSave or SaveKind.SaveAs))
            throw new ArgumentOutOfRangeException(nameof(kind), "Use TryAutoSaveAsync or FlushForExitAsync for auto/exit saves.");
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("Target path cannot be empty.", nameof(targetPath));

        var session = _getActiveSession();
        long reqSeq = Interlocked.Increment(ref _nextRequestSeq);
        long rev = session.DocumentRevision;

        long uiT0 = Stopwatch.GetTimestamp();
        var snapshot = OhibDocumentService.CaptureSnapshot(
            session.Pages,
            session.CurrentPageIndex,
            explicitPreviewThumbnail: null,
            workspaceConfig: workspaceConfig,
            documentRevision: rev);
        double uiBlockMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
        OhiBoardPerfMonitor.RecordAutoSaveUiBlock(uiBlockMs);

        var req = new ManualSaveRequest
        {
            RequestSeq = reqSeq,
            Kind = kind,
            SessionId = session.SessionId,
            Revision = rev,
            TargetPath = targetPath,
            Snapshot = snapshot,
            UiBlockMs = uiBlockMs
        };

        _manualQueue.Enqueue(req);
        EnsurePumpStarted();
        return req.Completion.Task;
    }

    /// <summary>
    /// Requests a writing-aware, coalescing background auto-save for the active session.
    /// </summary>
    public Task<SaveResult> TryAutoSaveAsync(AutoSaveOptions options)
    {
        var session = _getActiveSession();
        long reqSeq = Interlocked.Increment(ref _nextRequestSeq);

        if (_suspended || _exitRequested)
        {
            return Task.FromResult(new SaveResult(SaveStatus.Skipped, SaveKind.AutoSave, session.SessionId, session.DocumentRevision, reqSeq, null));
        }

        if (!options.AutoSaveEnabled || session.PageCount == 0 || !session.NeedsAutoSave)
        {
            _autoSaveDeferredSinceUtc = null;
            return Task.FromResult(new SaveResult(SaveStatus.Skipped, SaveKind.AutoSave, session.SessionId, session.DocumentRevision, reqSeq, null));
        }

        if (options.IsActivelyWriting)
        {
            _autoSaveDeferredSinceUtc ??= _clock.UtcNow;
            if ((_clock.UtcNow - _autoSaveDeferredSinceUtc.Value).TotalSeconds < MaxWritingDeferralSeconds)
            {
                options.ScheduleRetry?.Invoke();
                return Task.FromResult(new SaveResult(SaveStatus.Deferred, SaveKind.AutoSave, session.SessionId, session.DocumentRevision, reqSeq, null));
            }
        }
        _autoSaveDeferredSinceUtc = null;

        var waiter = new TaskCompletionSource<SaveResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (_pendingAutoSave == null)
        {
            _pendingAutoSave = new PendingAutoSaveBatch
            {
                Options = options,
                RequestSeq = reqSeq
            };
        }
        else
        {
            // Coalesce into the single pending auto-save batch using latest options/seq
            _pendingAutoSave.Options = options;
            _pendingAutoSave.RequestSeq = reqSeq;
        }
        _pendingAutoSave.Waiters.Add(waiter);

        EnsurePumpStarted();
        return waiter.Task;
    }

    /// <summary>
    /// Waits asynchronously for any in-flight save + queued manual saves to drain (up to waitTimeout),
    /// then performs a final auto-save if enabled and the active session has unsaved changes.
    /// Concurrent/duplicate calls join the same in-flight exit task.
    /// Timeout or write failure returns explicit TimedOut/Failed and resets exit state so caller can offer recovery.
    /// </summary>
    public Task<SaveResult> FlushForExitAsync(AutoSaveOptions options, TimeSpan waitTimeout)
    {
        if (_inFlightExitTask != null)
        {
            return _inFlightExitTask;
        }

        _inFlightExitTask = FlushForExitCoreAsync(options, waitTimeout);
        return _inFlightExitTask;
    }

    private async Task<SaveResult> FlushForExitCoreAsync(AutoSaveOptions options, TimeSpan waitTimeout)
    {
        _exitRequested = true;
        _autoSaveDeferredSinceUtc = null;

        // Cancel any pending (not-yet-started) coalesced auto-save because exit flush will do the authoritative final save
        if (_pendingAutoSave != null)
        {
            var dropped = _pendingAutoSave;
            _pendingAutoSave = null;
            var cur = _getActiveSession();
            var skip = new SaveResult(SaveStatus.Skipped, SaveKind.AutoSave, cur.SessionId, cur.DocumentRevision, dropped.RequestSeq, null);
            foreach (var w in dropped.Waiters) w.TrySetResult(skip);
        }

        long reqSeq = Interlocked.Increment(ref _nextRequestSeq);

        // 1. Wait asynchronously for any in-flight save / queued manual saves to finish
        var activePump = _pumpTask;
        if (activePump != null && !activePump.IsCompleted)
        {
            using var timeoutCts = new CancellationTokenSource();
            var delayTask = _clock.DelayAsync(waitTimeout, timeoutCts.Token);
            var completed = await Task.WhenAny(activePump, delayTask);
            if (completed != activePump)
            {
                // Timed out — NEVER treat as success; allow caller to offer recovery or retry!
                _exitRequested = false;
                _inFlightExitTask = null;
                var cur = _getActiveSession();
                return new SaveResult(
                    SaveStatus.TimedOut,
                    SaveKind.ExitAutoSave,
                    cur.SessionId,
                    cur.DocumentRevision,
                    reqSeq,
                    null,
                    Error: new TimeoutException($"Timed out waiting {waitTimeout.TotalSeconds:0.#}s for in-flight save to finish before exit."));
            }
            timeoutCts.Cancel();
            try { await activePump; } catch { /* per-request completion already captured errors */ }
        }

        // 2. Check latest revision of the active session AFTER in-flight work finished
        var session = _getActiveSession();
        if (_suspended || !options.AutoSaveEnabled || session.PageCount == 0 || !session.NeedsAutoSave)
        {
            return new SaveResult(SaveStatus.Skipped, SaveKind.ExitAutoSave, session.SessionId, session.DocumentRevision, reqSeq, null);
        }

        string targetPath = Path.Combine(options.AutoSaveDirectory, options.SessionAutoSaveFileName);
        int maxKeep = Math.Clamp(options.MaxKeep, 5, 200);
        long rev = session.DocumentRevision;

        try
        {
            long uiT0 = Stopwatch.GetTimestamp();
            var snapshot = OhibDocumentService.CaptureSnapshot(
                session.Pages,
                session.CurrentPageIndex,
                explicitPreviewThumbnail: null,
                workspaceConfig: options.WorkspaceConfigProvider(),
                documentRevision: rev);
            double uiBlockMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;

            long bgT0 = Stopwatch.GetTimestamp();
            await _storage.SaveSnapshotAsync(targetPath, snapshot);
            await _storage.PruneAutoSavesAsync(options.AutoSaveDirectory, maxKeep);
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;

            if (_getActiveSession().SessionId == session.SessionId)
            {
                session.MarkAutoSaveCompleted(rev);
                return new SaveResult(
                    SaveStatus.Succeeded,
                    SaveKind.ExitAutoSave,
                    session.SessionId,
                    rev,
                    reqSeq,
                    targetPath,
                    uiBlockMs,
                    bgMs,
                    snapshot.Pages.Count,
                    snapshot.TotalStrokes);
            }

            return new SaveResult(
                SaveStatus.StaleSessionIgnored,
                SaveKind.ExitAutoSave,
                session.SessionId,
                rev,
                reqSeq,
                targetPath,
                uiBlockMs,
                bgMs,
                snapshot.Pages.Count,
                snapshot.TotalStrokes);
        }
        catch (Exception ex)
        {
            // Write failed — NEVER mark saved and reset exit flag so caller can offer recovery!
            _exitRequested = false;
            _inFlightExitTask = null;
            return new SaveResult(
                SaveStatus.Failed,
                SaveKind.ExitAutoSave,
                session.SessionId,
                rev,
                reqSeq,
                targetPath,
                Error: ex);
        }
    }

    private void EnsurePumpStarted()
    {
        if (_pumpRunning) return;
        _pumpRunning = true;
        _pumpTask = DrainQueueAsync();
    }

    private async Task DrainQueueAsync()
    {
        try
        {
            while (true)
            {
                if (_manualQueue.Count > 0)
                {
                    var req = _manualQueue.Dequeue();
                    var result = await ExecuteManualSaveAsync(req);
                    req.Completion.TrySetResult(result);
                    continue;
                }

                if (_pendingAutoSave != null)
                {
                    var batch = _pendingAutoSave;
                    _pendingAutoSave = null;
                    var result = await ExecuteAutoSaveBatchAsync(batch);
                    foreach (var w in batch.Waiters) w.TrySetResult(result);
                    continue;
                }

                break;
            }
        }
        finally
        {
            _pumpRunning = false;
            // Re-check in case work was queued right on the boundary
            if (_manualQueue.Count > 0 || _pendingAutoSave != null)
            {
                EnsurePumpStarted();
            }
        }
    }

    private async Task<SaveResult> ExecuteManualSaveAsync(ManualSaveRequest req)
    {
        long bgT0 = Stopwatch.GetTimestamp();
        try
        {
            await _storage.SaveSnapshotAsync(req.TargetPath, req.Snapshot);
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;

            var active = _getActiveSession();
            if (active.SessionId == req.SessionId)
            {
                active.MarkManualSaveCompleted(req.Revision, req.TargetPath);
                return new SaveResult(
                    SaveStatus.Succeeded,
                    req.Kind,
                    req.SessionId,
                    req.Revision,
                    req.RequestSeq,
                    req.TargetPath,
                    req.UiBlockMs,
                    bgMs,
                    req.Snapshot.Pages.Count,
                    req.Snapshot.TotalStrokes);
            }

            // Old session completed after user already switched to a new document -> never pollute new session!
            return new SaveResult(
                SaveStatus.StaleSessionIgnored,
                req.Kind,
                req.SessionId,
                req.Revision,
                req.RequestSeq,
                req.TargetPath,
                req.UiBlockMs,
                bgMs,
                req.Snapshot.Pages.Count,
                req.Snapshot.TotalStrokes);
        }
        catch (Exception ex)
        {
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
            return new SaveResult(
                SaveStatus.Failed,
                req.Kind,
                req.SessionId,
                req.Revision,
                req.RequestSeq,
                req.TargetPath,
                req.UiBlockMs,
                bgMs,
                req.Snapshot.Pages.Count,
                req.Snapshot.TotalStrokes,
                Error: ex);
        }
    }

    private async Task<SaveResult> ExecuteAutoSaveBatchAsync(PendingAutoSaveBatch batch)
    {
        var opts = batch.Options;
        var session = _getActiveSession();

        if (_suspended || _exitRequested || !opts.AutoSaveEnabled || session.PageCount == 0 || !session.NeedsAutoSave)
        {
            return new SaveResult(SaveStatus.Skipped, SaveKind.AutoSave, session.SessionId, session.DocumentRevision, batch.RequestSeq, null);
        }

        long revToSave = session.DocumentRevision;
        string targetPath = Path.Combine(opts.AutoSaveDirectory, opts.SessionAutoSaveFileName);
        int maxKeep = Math.Clamp(opts.MaxKeep, 5, 200);

        long uiT0 = Stopwatch.GetTimestamp();
        OhibDocumentService.OhibDocumentSnapshot snapshot;
        try
        {
            snapshot = OhibDocumentService.CaptureSnapshot(
                session.Pages,
                session.CurrentPageIndex,
                explicitPreviewThumbnail: null,
                workspaceConfig: opts.WorkspaceConfigProvider(),
                documentRevision: revToSave);
        }
        catch (Exception ex)
        {
            return new SaveResult(SaveStatus.Failed, SaveKind.AutoSave, session.SessionId, revToSave, batch.RequestSeq, targetPath, Error: ex);
        }

        double uiBlockMs = (Stopwatch.GetTimestamp() - uiT0) * 1000.0 / Stopwatch.Frequency;
        OhiBoardPerfMonitor.RecordAutoSaveUiBlock(uiBlockMs);

        long bgT0 = Stopwatch.GetTimestamp();
        try
        {
            await _storage.SaveSnapshotAsync(targetPath, snapshot);
            await _storage.PruneAutoSavesAsync(opts.AutoSaveDirectory, maxKeep);
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
            OhiBoardPerfMonitor.RecordAutoSaveBackground(bgMs);

            var active = _getActiveSession();
            if (active.SessionId == session.SessionId)
            {
                active.MarkAutoSaveCompleted(revToSave);
                return new SaveResult(
                    SaveStatus.Succeeded,
                    SaveKind.AutoSave,
                    session.SessionId,
                    revToSave,
                    batch.RequestSeq,
                    targetPath,
                    uiBlockMs,
                    bgMs,
                    snapshot.Pages.Count,
                    snapshot.TotalStrokes);
            }

            return new SaveResult(
                SaveStatus.StaleSessionIgnored,
                SaveKind.AutoSave,
                session.SessionId,
                revToSave,
                batch.RequestSeq,
                targetPath,
                uiBlockMs,
                bgMs,
                snapshot.Pages.Count,
                snapshot.TotalStrokes);
        }
        catch (Exception ex)
        {
            double bgMs = (Stopwatch.GetTimestamp() - bgT0) * 1000.0 / Stopwatch.Frequency;
            return new SaveResult(
                SaveStatus.Failed,
                SaveKind.AutoSave,
                session.SessionId,
                revToSave,
                batch.RequestSeq,
                targetPath,
                uiBlockMs,
                bgMs,
                snapshot.Pages.Count,
                snapshot.TotalStrokes,
                Error: ex);
        }
    }
}
