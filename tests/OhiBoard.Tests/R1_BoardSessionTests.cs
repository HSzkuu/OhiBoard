using System.IO;
using System.Windows;
using System.Windows.Media;
using OhiBoard.Controls;
using OhiBoard.Documents;
using OhiBoard.Models;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R1_BoardSessionTests
{
    [Fact]
    public void SwitchToPage_DoesNotBumpRevisionOrTouchPage_AndIgnoresDuplicateOrInvalidIndex()
    {
        var session = BoardSession.CreateInitial(Color.FromRgb(27, 67, 50), BackgroundPattern.Grid);
        var p1 = session.CurrentPage;
        var p2 = session.AddPage();
        long revAfterAdd = session.DocumentRevision;
        long p1Mut = p1.Revision;
        long p2Mut = p2.Revision;

        int selectionEvents = 0;
        int contentEvents = 0;
        session.PageSelectionChanged += _ => selectionEvents++;
        session.ContentChanged += _ => contentEvents++;

        // Invalid indices ignored
        Assert.False(session.SwitchToPage(-1));
        Assert.False(session.SwitchToPage(2));
        // Duplicate switch to already-active page is a no-op
        Assert.False(session.SwitchToPage(1));
        Assert.Equal(0, selectionEvents);

        // Real switch to page 0 fires ONLY PageSelectionChanged, NOT ContentChanged or Touch()!
        Assert.True(session.SwitchToPage(0));
        Assert.Equal(0, session.CurrentPageIndex);
        Assert.Same(p1, session.CurrentPage);
        Assert.Equal(1, selectionEvents);
        Assert.Equal(0, contentEvents);
        Assert.Equal(revAfterAdd, session.DocumentRevision);
        Assert.Equal(p1Mut, p1.Revision);
        Assert.Equal(p2Mut, p2.Revision);
    }

    [Fact]
    public void InfiniteBoardCanvas_PageSetter_DoesNotFireDocumentChanged()
    {
        StaRunner.Run(() =>
        {
            var canvas = new InfiniteBoardCanvas { Width = 800, Height = 600 };
            canvas.SetInkRenderBackend("Wpf");
            int docChangedCount = 0;
            int viewportChangedCount = 0;
            canvas.DocumentChanged += () => docChangedCount++;
            canvas.ViewportChanged += () => viewportChangedCount++;

            var p1 = new BoardPage();
            var p2 = new BoardPage();
            canvas.Page = p1;
            canvas.Page = p2;

            Assert.Equal(0, docChangedCount);
            Assert.Equal(2, viewportChangedCount);
        });
    }

    [Fact]
    public void DuplicatePage_AllocatesIndependentModels_PreservesRenderOrder_AndSharesFrozenImage()
    {
        StaRunner.Run(() =>
        {
            var sample = SyntheticFixtureFactory.CreateMultiPageSample();
            var session = BoardSession.FromLoadedDocument(sample, activePageIndex: 0, filePath: null);
            var orig = session.CurrentPage;

            var dup = session.DuplicatePage(0);
            Assert.NotNull(dup);
            Assert.NotSame(orig, dup);
            Assert.Equal(4, session.PageCount);
            Assert.Equal(1, session.CurrentPageIndex);
            Assert.Same(dup, session.CurrentPage);

            // Strokes must be cloned in ascending RenderOrder (5, 10, 15, 20), independent of original
            Assert.Equal(orig.Strokes.Count, dup!.Strokes.Count);
            Assert.Equal(5, dup.Strokes[0].RenderOrder);
            Assert.Equal(10, dup.Strokes[1].RenderOrder);
            Assert.Equal(15, dup.Strokes[2].RenderOrder);
            Assert.Equal(20, dup.Strokes[3].RenderOrder);
            Assert.NotSame(orig.Strokes[0], dup.Strokes[0]);

            // Editing duplicate stroke points does NOT mutate original
            dup.Strokes[0].AddPoint(new StrokePoint(999, 888, 1f));
            Assert.NotEqual(orig.Strokes.Single(s => s.RenderOrder == 5).Points.Count, dup.Strokes[0].Points.Count);

            // Images are independent transform objects safely sharing frozen BitmapSource
            Assert.Equal(orig.Images.Count, dup.Images.Count);
            Assert.NotSame(orig.Images[0], dup.Images[0]);
            Assert.Same(orig.Images[0].Image, dup.Images[0].Image);
            Assert.True(dup.Images[0].Image.IsFrozen);
            dup.Images[0].X += 100;
            Assert.NotEqual(orig.Images[0].X, dup.Images[0].X);
        });
    }

    [Fact]
    public void DeletePage_PreservesSelectionByIdentity_AndAlwaysKeepsAtLeastOnePage()
    {
        var session = BoardSession.CreateInitial(Colors.Black, BackgroundPattern.None);
        var p0 = session.CurrentPage;
        var p1 = session.AddPage();
        var p2 = session.AddPage();
        Assert.Equal(2, session.CurrentPageIndex);
        Assert.Same(p2, session.CurrentPage);

        // Delete page BEFORE current selection -> current selection MUST remain p2 (now index 1)!
        Assert.True(session.DeletePage(0));
        Assert.Equal(2, session.PageCount);
        Assert.Equal(1, session.CurrentPageIndex);
        Assert.Same(p2, session.CurrentPage);

        // Delete current page (index 1 = p2) -> falls back cleanly to p1 (index 0)
        Assert.True(session.DeletePage(1));
        Assert.Equal(1, session.PageCount);
        Assert.Equal(0, session.CurrentPageIndex);
        Assert.Same(p1, session.CurrentPage);

        // Deleting last remaining page MUST be refused
        Assert.False(session.DeletePage(0));
        Assert.Equal(1, session.PageCount);
        Assert.Same(p1, session.CurrentPage);
    }

    [Fact]
    public void FirstEndToEndRefactorPath_AddSwitchEditSaveAndReloadBaselineFixture()
    {
        StaRunner.Run(() =>
        {
            // Path: Add page -> Switch page -> Update canvas -> Record revision -> Save -> Reload -> Also read baseline_61dea89.ohib
            var session = BoardSession.CreateInitial(Color.FromRgb(27, 67, 50), BackgroundPattern.Grid);
            var canvas = new InfiniteBoardCanvas { Width = 1280, Height = 720 };
            canvas.SetInkRenderBackend("Wpf");
            canvas.Page = session.CurrentPage;
            session.PageSelectionChanged += args => canvas.Page = args.CurrentPage;
            canvas.DocumentChanged += () => session.MarkContentChanged();

            // Add stroke on page 0
            var s0 = new StrokeItem { Color = Colors.White, BaseThickness = 6 };
            s0.AddPoint(new StrokePoint(50, 50, 1f));
            s0.AddPoint(new StrokePoint(150, 90, 1f));
            canvas.AddStrokeProgrammatically(s0);
            Assert.Equal(1, session.DocumentRevision);

            // Add page 1 (same path used by button, keyboard, and plugin IBoardService.AddPage)
            var p1 = session.AddPage();
            Assert.Same(p1, canvas.Page);
            Assert.Equal(2, session.PageCount);
            Assert.Equal(1, session.CurrentPageIndex);
            Assert.Equal(2, session.DocumentRevision);

            var s1 = new StrokeItem { Color = Colors.Yellow, BaseThickness = 8 };
            s1.AddPoint(new StrokePoint(200, 120, 1f));
            s1.AddPoint(new StrokePoint(320, 180, 1f));
            canvas.AddStrokeProgrammatically(s1);
            Assert.Equal(3, session.DocumentRevision);

            // Switch back to page 0 -> revision MUST stay 3!
            session.SwitchToPage(0);
            Assert.Equal(3, session.DocumentRevision);
            Assert.Same(session.Pages[0], canvas.Page);

            // Save and reload via OhibDocumentService
            string tempDir = SyntheticFixtureFactory.CreateTempDirectory("r1_path");
            try
            {
                string outFile = Path.Combine(tempDir, "r1_roundtrip.ohib");
                var snap = OhibDocumentService.CaptureSnapshot(session.Pages, session.CurrentPageIndex, null, SyntheticFixtureFactory.CreateSampleWorkspaceConfig(), session.DocumentRevision);
                OhibDocumentService.SaveSnapshotAsync(outFile, snap).GetAwaiter().GetResult();
                session.MarkManualSaveCompleted(session.DocumentRevision, outFile);
                Assert.False(session.HasUnsavedChanges);

                var loaded = OhibDocumentService.Load(outFile);
                var reloadedSession = BoardSession.FromLoadedDocument(loaded.Pages, loaded.CurrentPageIndex, outFile);
                Assert.NotEqual(session.SessionId, reloadedSession.SessionId);
                Assert.Equal(2, reloadedSession.PageCount);
                Assert.Equal(0, reloadedSession.CurrentPageIndex);
                Assert.Single(reloadedSession.Pages[0].Strokes);
                Assert.Single(reloadedSession.Pages[1].Strokes);

                // Also verify loading baseline_61dea89.ohib works cleanly
                string baselineFixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "baseline_61dea89.ohib");
                if (File.Exists(baselineFixture))
                {
                    var oldLoaded = OhibDocumentService.Load(baselineFixture);
                    var oldSession = BoardSession.FromLoadedDocument(oldLoaded.Pages, oldLoaded.CurrentPageIndex, baselineFixture);
                    Assert.Equal(3, oldSession.PageCount);
                    Assert.Equal(1, oldSession.CurrentPageIndex);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        });
    }
}
