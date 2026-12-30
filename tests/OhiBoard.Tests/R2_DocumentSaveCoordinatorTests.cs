using System.IO;
using System.Windows.Media;
using OhiBoard.Documents;
using OhiBoard.Models;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R2_DocumentSaveCoordinatorTests
{
    private sealed class ControllableSaveStorage : IDocumentSaveStorage
    {
        public sealed class WriteOp
        {
            public required string FilePath { get; init; }
            public required OhibDocumentService.OhibDocumentSnapshot Snapshot { get; init; }
            public TaskCompletionSource<bool> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public void CompleteSuccess() => Gate.TrySetResult(true);
            public void CompleteError(Exception ex) => Gate.TrySetException(ex);
        }

        private readonly bool _writeToRealDisk;
        private readonly bool _autoComplete;
        public List<WriteOp> Operations { get; } = new();
        public int PruneCount { get; private set; }

        public ControllableSaveStorage(bool writeToRealDisk = false, bool autoComplete = false)
        {
            _writeToRealDisk = writeToRealDisk;
            _autoComplete = autoComplete;
        }

        public async Task SaveSnapshotAsync(string filePath, OhibDocumentService.OhibDocumentSnapshot snapshot, CancellationToken ct = default)
        {
            var op = new WriteOp { FilePath = filePath, Snapshot = snapshot };
            Operations.Add(op);
            if (_autoComplete)
            {
                op.CompleteSuccess();
            }
            await op.Gate.Task;
            if (_writeToRealDisk)
            {
                OhibDocumentService.WriteSnapshot(filePath, snapshot, ct);
            }
        }

        public Task PruneAutoSavesAsync(string directory, int maxKeep, CancellationToken ct = default)
        {
            PruneCount++;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSaveClock : ISaveClock
    {
        public DateTime UtcNow { get; set; } = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        public List<TaskCompletionSource<bool>> PendingDelays { get; } = new();

        public Task DelayAsync(TimeSpan delay, CancellationToken ct = default)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => tcs.TrySetCanceled(ct));
            PendingDelays.Add(tcs);
            return tcs.Task;
        }

        public void TriggerAllDelays()
        {
            foreach (var d in PendingDelays.ToArray()) d.TrySetResult(true);
        }
    }

    private static void AddSimpleStroke(BoardSession session, double x0 = 10, double y0 = 10)
    {
        var s = new StrokeItem { Color = Colors.White, BaseThickness = 4.0 };
        s.AddPoint(new StrokePoint(x0, y0, 1.0f));
        s.AddPoint(new StrokePoint(x0 + 40, y0 + 20, 1.0f));
        session.CurrentPage.Strokes.Add(s);
        session.MarkContentChanged(touchCurrentPage: true);
    }

    private static AutoSaveOptions MakeAutoOpts(string dir, string fileName = "AutoSave_test.ohib", bool writing = false, Action? retry = null)
        => new(
            AutoSaveEnabled: true,
            AutoSaveDirectory: dir,
            SessionAutoSaveFileName: fileName,
            MaxKeep: 20,
            IsActivelyWriting: writing,
            WorkspaceConfigProvider: () => new OhibDocumentService.OhibWorkspaceConfig(),
            ScheduleRetry: retry);

    [Fact]
    public async Task OpenSessionB_WhileSessionASaving_DoesNotOverwriteBPathOrClearBDirty()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "OhiBoard_R2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var sessionA = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
            AddSimpleStroke(sessionA, 10, 10);
            var active = sessionA;

            var storage = new ControllableSaveStorage(writeToRealDisk: true, autoComplete: false);
            var coord = new DocumentSaveCoordinator(() => active, storage, new FakeSaveClock());

            string pathA = Path.Combine(tmpDir, "docA.ohib");
            var saveATask = coord.SaveManualAsync(pathA, SaveKind.SaveAs, null);
            Assert.Single(storage.Operations);

            // While A is mid-save, user opens document B and edits it
            string pathB = Path.Combine(tmpDir, "docB.ohib");
            var sessionB = BoardSession.FromLoadedDocument([new BoardPage()], 0, pathB);
            AddSimpleStroke(sessionB, 200, 200);
            active = sessionB;

            // Now A's disk write finishes
            storage.Operations[0].CompleteSuccess();
            var resultA = await saveATask;

            Assert.Equal(SaveStatus.StaleSessionIgnored, resultA.Status);
            Assert.True(File.Exists(pathA));
            // Session B's path and unsaved dirty state MUST be completely untouched!
            Assert.Equal(pathB, sessionB.CurrentDocumentPath);
            Assert.True(sessionB.HasUnsavedChanges);
            Assert.True(sessionB.NeedsAutoSave);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ConsecutiveSaveAs_PreservesBothExplicitTargetsAndSnapshots()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "OhiBoard_R2_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
            AddSimpleStroke(session, 10, 10); // 1 stroke

            var storage = new ControllableSaveStorage(writeToRealDisk: true, autoComplete: false);
            var coord = new DocumentSaveCoordinator(() => session, storage, new FakeSaveClock());

            string target1 = Path.Combine(tmpDir, "first.ohib");
            string target2 = Path.Combine(tmpDir, "second.ohib");

            var t1 = coord.SaveManualAsync(target1, SaveKind.SaveAs, null);
            // User immediately adds a 2nd stroke and invokes SaveAs to a second explicit file before first finishes!
            AddSimpleStroke(session, 100, 100); // 2 strokes
            var t2 = coord.SaveManualAsync(target2, SaveKind.SaveAs, null);

            Assert.Single(storage.Operations);
            storage.Operations[0].CompleteSuccess();
            var r1 = await t1;
            Assert.Equal(SaveStatus.Succeeded, r1.Status);

            Assert.Equal(2, storage.Operations.Count);
            storage.Operations[1].CompleteSuccess();
            var r2 = await t2;
            Assert.Equal(SaveStatus.Succeeded, r2.Status);

            // Verify BOTH files exist and have their exact captured snapshots (1 stroke vs 2 strokes)
            var (pages1, _, _) = OhibDocumentService.Load(target1);
            var (pages2, _, _) = OhibDocumentService.Load(target2);
            Assert.Single(pages1[0].Strokes);
            Assert.Equal(2, pages2[0].Strokes.Count);
            Assert.Equal(target2, session.CurrentDocumentPath);
            Assert.False(session.HasUnsavedChanges);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    public async Task EditingDuringInFlightSave_CoalescesAutoSaveAndPersistsLatestRevision()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(session, 10, 10);

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: false);
        var coord = new DocumentSaveCoordinator(() => session, storage, new FakeSaveClock());
        var opts = MakeAutoOpts("C:\\fake");

        // Start first auto-save (rev=1)
        var t1 = coord.TryAutoSaveAsync(opts);
        Assert.Single(storage.Operations);
        Assert.Equal(1, storage.Operations[0].Snapshot.TotalStrokes);

        // While saving, user writes 2 more strokes and multiple auto-save ticks fire -> must coalesce into 1 follow-up!
        AddSimpleStroke(session, 20, 20);
        var t2 = coord.TryAutoSaveAsync(opts);
        AddSimpleStroke(session, 30, 30);
        var t3 = coord.TryAutoSaveAsync(opts);

        // Complete first write -> triggers single coalesced follow-up capturing 3 strokes!
        storage.Operations[0].CompleteSuccess();
        var r1 = await t1;
        Assert.Equal(SaveStatus.Succeeded, r1.Status);

        Assert.Equal(2, storage.Operations.Count);
        Assert.Equal(3, storage.Operations[1].Snapshot.TotalStrokes);
        storage.Operations[1].CompleteSuccess();

        var r2 = await t2;
        var r3 = await t3;
        Assert.Equal(SaveStatus.Succeeded, r2.Status);
        Assert.Equal(SaveStatus.Succeeded, r3.Status);
        Assert.False(session.NeedsAutoSave);
    }

    [Fact]
    public async Task WritingDeferral_DefersWithRetry_ThenForcesAtStarvationDeadline()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(session, 10, 10);

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: true);
        var clock = new FakeSaveClock();
        var coord = new DocumentSaveCoordinator(() => session, storage, clock);

        int retries = 0;
        var r1 = await coord.TryAutoSaveAsync(MakeAutoOpts("C:\\fake", writing: true, retry: () => retries++));
        Assert.Equal(SaveStatus.Deferred, r1.Status);
        Assert.Equal(1, retries);
        Assert.Empty(storage.Operations);

        // Advance fake clock 20s (< 30s) -> still deferred
        clock.UtcNow = clock.UtcNow.AddSeconds(20);
        var r2 = await coord.TryAutoSaveAsync(MakeAutoOpts("C:\\fake", writing: true, retry: () => retries++));
        Assert.Equal(SaveStatus.Deferred, r2.Status);
        Assert.Equal(2, retries);
        Assert.Empty(storage.Operations);

        // Advance fake clock another 11s (>= 30s starvation deadline) -> must execute even while writing!
        clock.UtcNow = clock.UtcNow.AddSeconds(11);
        var r3 = await coord.TryAutoSaveAsync(MakeAutoOpts("C:\\fake", writing: true, retry: () => retries++));
        Assert.Equal(SaveStatus.Succeeded, r3.Status);
        Assert.Single(storage.Operations);
        Assert.False(session.NeedsAutoSave);
    }

    [Fact]
    public async Task ManualAndAutoSaveOverlap_SerializeCleanly()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(session, 10, 10);

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: false);
        var coord = new DocumentSaveCoordinator(() => session, storage, new FakeSaveClock());

        var autoTask = coord.TryAutoSaveAsync(MakeAutoOpts("C:\\fake"));
        AddSimpleStroke(session, 50, 50);
        var manualTask = coord.SaveManualAsync("C:\\fake\\manual.ohib", SaveKind.ManualSave, null);

        Assert.Single(storage.Operations);
        storage.Operations[0].CompleteSuccess();
        var autoRes = await autoTask;
        Assert.Equal(SaveStatus.Succeeded, autoRes.Status);

        Assert.Equal(2, storage.Operations.Count);
        Assert.Equal("C:\\fake\\manual.ohib", storage.Operations[1].FilePath);
        storage.Operations[1].CompleteSuccess();
        var manualRes = await manualTask;

        Assert.Equal(SaveStatus.Succeeded, manualRes.Status);
        Assert.Equal("C:\\fake\\manual.ohib", session.CurrentDocumentPath);
        Assert.False(session.HasUnsavedChanges);
    }

    [Fact]
    public async Task DiskFailure_ReturnsFailed_PreservesDirtyFlag_AndRecoversOnRetry()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(session, 10, 10);

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: false);
        var coord = new DocumentSaveCoordinator(() => session, storage, new FakeSaveClock());

        var failTask = coord.SaveManualAsync("C:\\fake\\diskfull.ohib", SaveKind.SaveAs, null);
        storage.Operations[0].CompleteError(new IOException("Disk full"));
        var failRes = await failTask;

        Assert.Equal(SaveStatus.Failed, failRes.Status);
        Assert.IsType<IOException>(failRes.Error);
        Assert.True(session.HasUnsavedChanges);
        Assert.Null(session.CurrentDocumentPath);

        // Next save succeeds cleanly!
        var retryTask = coord.SaveManualAsync("C:\\fake\\ok.ohib", SaveKind.SaveAs, null);
        storage.Operations[1].CompleteSuccess();
        var okRes = await retryTask;
        Assert.Equal(SaveStatus.Succeeded, okRes.Status);
        Assert.Equal("C:\\fake\\ok.ohib", session.CurrentDocumentPath);
        Assert.False(session.HasUnsavedChanges);
    }

    [Fact]
    public async Task ExitFlush_TimeoutDoesNotMaskAsSuccess_AndDoubleCloseJoinsSingleFlush()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(session, 10, 10);

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: false);
        var clock = new FakeSaveClock();
        var coord = new DocumentSaveCoordinator(() => session, storage, clock);

        // 1. Start an in-flight save that stalls
        var inFlight = coord.SaveManualAsync("C:\\fake\\slow.ohib", SaveKind.ManualSave, null);
        AddSimpleStroke(session, 20, 20); // newer unsaved edit

        // 2. Request exit flush -> triggers timeout via fake clock (ZERO real sleep!)
        var exit1 = coord.FlushForExitAsync(MakeAutoOpts("C:\\fake"), TimeSpan.FromSeconds(6));
        // Double close while exit is waiting -> joins the SAME exit task!
        var exit1Dup = coord.FlushForExitAsync(MakeAutoOpts("C:\\fake"), TimeSpan.FromSeconds(6));
        Assert.Same(exit1, exit1Dup);

        clock.TriggerAllDelays();
        var timedOutRes = await exit1;
        Assert.Equal(SaveStatus.TimedOut, timedOutRes.Status);
        Assert.False(timedOutRes.IsOkOrNoOp);
        Assert.True(session.NeedsAutoSave);

        // 3. Recovery: slow write finishes -> user closes again -> exit flush writes latest revision cleanly!
        storage.Operations[0].CompleteSuccess();
        await inFlight;

        var exit2 = coord.FlushForExitAsync(MakeAutoOpts("C:\\fake"), TimeSpan.FromSeconds(6));
        var exit2Dup = coord.FlushForExitAsync(MakeAutoOpts("C:\\fake"), TimeSpan.FromSeconds(6));
        Assert.Same(exit2, exit2Dup);
        Assert.Equal(2, storage.Operations.Count);
        Assert.Equal(2, storage.Operations[1].Snapshot.TotalStrokes);
        storage.Operations[1].CompleteSuccess();

        var okExit = await exit2;
        Assert.Equal(SaveStatus.Succeeded, okExit.Status);
        Assert.False(session.NeedsAutoSave);
    }

    [Fact]
    public async Task StressSuspension_PreventsStressDataInRealAutoSave_AndRestoresForExit()
    {
        var realSession = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        AddSimpleStroke(realSession, 10, 10); // 1 real stroke
        var active = realSession;

        var storage = new ControllableSaveStorage(writeToRealDisk: false, autoComplete: true);
        var coord = new DocumentSaveCoordinator(() => active, storage, new FakeSaveClock());
        var opts = MakeAutoOpts("C:\\fake");

        // Enter stress mode: suspend coordinator and swap to temporary stress session with 50 strokes
        coord.SetSuspended(true);
        var stressSession = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        for (int i = 0; i < 50; i++) AddSimpleStroke(stressSession, i * 5, i * 5);
        active = stressSession;

        var duringStress = await coord.TryAutoSaveAsync(opts);
        Assert.Equal(SaveStatus.Skipped, duringStress.Status);
        Assert.Empty(storage.Operations);

        // User closes window mid-stress: restore real session and unsuspend BEFORE exit flush
        active = realSession;
        coord.SetSuspended(false);

        var exitRes = await coord.FlushForExitAsync(opts, TimeSpan.FromSeconds(6));
        Assert.Equal(SaveStatus.Succeeded, exitRes.Status);
        Assert.Single(storage.Operations);
        Assert.Equal(1, storage.Operations[0].Snapshot.TotalStrokes); // ONLY real session stroke!
    }
}
