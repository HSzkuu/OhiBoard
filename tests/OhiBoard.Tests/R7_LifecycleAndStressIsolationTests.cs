using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using OhiBoard.Documents;
using OhiBoard.Models;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R7_LifecycleAndStressIsolationTests
{
    private static void AddStroke(BoardSession session, Color color)
    {
        var s = new StrokeItem { Color = color, BaseThickness = 5.0 };
        s.AddPoint(new StrokePoint(10, 10, 1.0f));
        s.AddPoint(new StrokePoint(80, 40, 1.0f));
        session.CurrentPage.Strokes.Add(s);
        session.MarkContentChanged(touchCurrentPage: true);
    }

    [Fact]
    public void FrameHudSampler_DetachesCleanlyOnHudOffAndIdle_ZeroDuplicateSubscriptions()
    {
        int subCount = 0;
        int unsubCount = 0;
        int refreshCount = 0;
        bool active = false;
        bool blocked = false;

        using var sampler = new FrameHudSampler(
            isActivelyRendering: () => active,
            isSamplingBlocked: () => blocked,
            onHudRefreshRequested: () => refreshCount++,
            subscribeRendering: _ => subCount++,
            unsubscribeRendering: _ => unsubCount++);

        // 1. Turning HUD ON attaches exactly once
        sampler.SetHudEnabled(true);
        sampler.SetHudEnabled(true);
        Assert.True(sampler.IsHookAttached);
        Assert.Equal(1, subCount);

        // 2. Active frame sampling updates FPS after >= 200ms window
        active = true;
        long t = Stopwatch.GetTimestamp();
        long step = Stopwatch.Frequency / 60;
        sampler.ProcessFrameSample(t, TimeSpan.FromMilliseconds(10));
        for (int i = 1; i <= 15; i++)
        {
            t += step;
            sampler.ProcessFrameSample(t, TimeSpan.FromMilliseconds(10 + i * 16));
        }
        Assert.False(sampler.IsShowingIdle);
        Assert.True(sampler.MeasuredRenderFps > 20.0);

        // 3. Turning HUD OFF while idle immediately unsubscribes -> ZERO idle spin!
        active = false;
        sampler.SetHudEnabled(false);
        Assert.False(sampler.IsHookAttached);
        Assert.Equal(1, unsubCount);

        // 4. Lightweight active sampling attaches on activity, then auto-detaches when idle!
        OhiBoardPerfMonitor.LightweightSamplingEnabled = true;
        active = true;
        sampler.EnsureActiveSamplingAttached();
        sampler.EnsureActiveSamplingAttached(); // idempotent, no duplicate sub
        Assert.True(sampler.IsHookAttached);
        Assert.Equal(2, subCount);

        active = false;
        sampler.ProcessFrameSample(t + step, TimeSpan.FromMilliseconds(999));
        Assert.False(sampler.IsHookAttached);
        Assert.Equal(2, unsubCount);

        // 5. Dispose never leaves dangling subscriptions
        sampler.SetHudEnabled(true);
        Assert.Equal(3, subCount);
        sampler.Dispose();
        Assert.False(sampler.IsHookAttached);
        Assert.Equal(3, unsubCount);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("cancel")]
    [InlineData("exception")]
    [InlineData("window_close")]
    public async Task StressRunSession_LeavesRealSessionAndRealBackupsUntouched_AcrossAllExitPaths(string exitMode)
    {
        string realBackupDir = Path.Combine(Path.GetTempPath(), $"OhiBoard_R7_RealBackup_{Guid.NewGuid():N}");
        Directory.CreateDirectory(realBackupDir);
        try
        {
            var realSession = BoardSession.CreateInitial(Color.FromRgb(27, 67, 50), BackgroundPattern.Grid);
            AddStroke(realSession, Colors.White);
            long realRevBefore = realSession.DocumentRevision;
            Guid realIdBefore = realSession.SessionId;

            BoardSession activeSession = realSession;
            SavedWorkspaceUiState? restoredUi = null;
            var uiBefore = new SavedWorkspaceUiState(
                CameraVisible: false,
                Tool: BoardTool.Pen,
                PenColor: Colors.Red,
                PenBrush: BrushStyle.BrushPen,
                PenThickness: 7.5);

            var coord = new DocumentSaveCoordinator(() => activeSession);
            var stress = StressRunSession.Begin(
                coord,
                realSession,
                uiBefore,
                applyActiveSession: s => activeSession = s,
                restoreUiState: ui => restoredUi = ui);

            string tempRoot = stress.TempRootDirectory;
            Assert.True(Directory.Exists(tempRoot));
            Assert.True(coord.IsSuspended);
            Assert.NotSame(realSession, activeSession);

            // Simulate heavy synthetic stress edits + temp files in isolated stress directory
            for (int i = 0; i < 200; i++) AddStroke(activeSession, Colors.Yellow);
            File.WriteAllText(stress.GetTempFilePath("synthetic.ohib"), "stress-temp");
            Assert.Equal(200, activeSession.CurrentPage.Strokes.Count);
            Assert.Single(realSession.CurrentPage.Strokes); // Real session completely untouched!

            // Trigger auto-save while stress is running -> MUST be skipped and real backup dir MUST stay empty!
            var autoRes = await coord.TryAutoSaveAsync(new AutoSaveOptions(
                AutoSaveEnabled: true,
                AutoSaveDirectory: realBackupDir,
                SessionAutoSaveFileName: "AutoSave_real.ohib",
                MaxKeep: 10,
                IsActivelyWriting: false,
                WorkspaceConfigProvider: () => new OhibDocumentService.OhibWorkspaceConfig()));
            Assert.Equal(SaveStatus.Skipped, autoRes.Status);
            Assert.Empty(Directory.GetFiles(realBackupDir));

            // Simulate the 4 exit paths: normal, cancel, exception, or mid-run window close (double restore!)
            switch (exitMode)
            {
                case "cancel":
                    stress.Cancel();
                    Assert.True(stress.Cts.IsCancellationRequested);
                    stress.RestoreAndDispose();
                    break;
                case "exception":
                    try { throw new InvalidOperationException("Simulated stress failure"); }
                    catch (InvalidOperationException) { stress.RestoreAndDispose(); }
                    break;
                case "window_close":
                    // Window_Closing calls RestoreAndDispose FIRST, then finally block calls RestoreAndDispose AGAIN!
                    stress.RestoreAndDispose();
                    stress.RestoreAndDispose();
                    break;
                default:
                    stress.RestoreAndDispose();
                    break;
            }

            // Assert 100% restoration & zero stress pollution!
            Assert.True(stress.IsRestored);
            Assert.Same(realSession, activeSession);
            Assert.Equal(realIdBefore, activeSession.SessionId);
            Assert.Equal(realRevBefore, activeSession.DocumentRevision);
            Assert.Single(activeSession.CurrentPage.Strokes);
            Assert.Equal(uiBefore, restoredUi);
            Assert.False(coord.IsSuspended);
            Assert.False(Directory.Exists(tempRoot));

            // Now an exit flush saves ONLY the real teacher's 1 stroke (zero synthetic strokes!)
            var exitRes = await coord.FlushForExitAsync(new AutoSaveOptions(
                AutoSaveEnabled: true,
                AutoSaveDirectory: realBackupDir,
                SessionAutoSaveFileName: "AutoSave_real.ohib",
                MaxKeep: 10,
                IsActivelyWriting: false,
                WorkspaceConfigProvider: () => new OhibDocumentService.OhibWorkspaceConfig()),
                TimeSpan.FromSeconds(5));
            Assert.Equal(SaveStatus.Succeeded, exitRes.Status);
            Assert.Equal(1, exitRes.TotalStrokes);
        }
        finally
        {
            try { Directory.Delete(realBackupDir, true); } catch { }
        }
    }
}
