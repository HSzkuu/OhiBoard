using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Editing;
using OhiBoard.Models;
using OhiBoard.Services;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R3_BoardEditorTests
{
    private static StrokeItem MakeStroke(Random rng, double cx, double cy, int pts = 18, bool highlighter = false)
    {
        var s = new StrokeItem
        {
            Color = highlighter ? Color.FromArgb(115, 250, 204, 21) : Color.FromRgb((byte)rng.Next(80, 255), (byte)rng.Next(80, 255), (byte)rng.Next(80, 255)),
            BaseThickness = highlighter ? 22.0 : 4.0 + rng.NextDouble() * 6.0,
            IsHighlighter = highlighter,
            ShapeKind = highlighter ? BoardTool.Highlighter : BoardTool.Pen,
            Brush = highlighter ? BrushStyle.Monoline : (BrushStyle)(rng.Next(0, 6)),
            TextureSeed = rng.Next(1, 99999)
        };
        double x = cx, y = cy;
        double angle = rng.NextDouble() * Math.PI * 2.0;
        for (int i = 0; i < pts; i++)
        {
            angle += (rng.NextDouble() - 0.5) * 0.45;
            x += Math.Cos(angle) * 14.0;
            y += Math.Sin(angle) * 14.0;
            s.AddPoint(new StrokePoint(x, y, 0.7f + (float)rng.NextDouble() * 0.5f));
        }
        return s;
    }

    private static void AssertSpatialIndexMatchesBruteForce(BoardEditor editor, Point a, Point b, double radius)
    {
        var page = editor.Page;
        Assert.Equal(page.Strokes.Count, editor.SpatialIndex.Count);

        var indexed = new List<StrokeItem>();
        editor.SpatialIndex.QuerySegment(a, b, radius, indexed);
        var indexedHit = new HashSet<StrokeItem>(indexed.Where(s => s.HitTestSegment(a, b, radius)));

        var bruteHit = new HashSet<StrokeItem>();
        for (int i = 0; i < page.Strokes.Count; i++)
        {
            if (page.Strokes[i].HitTestSegment(a, b, radius))
            {
                bruteHit.Add(page.Strokes[i]);
            }
        }

        Assert.Equal(bruteHit.Count, indexedHit.Count);
        Assert.True(bruteHit.SetEquals(indexedHit));
    }

    [Fact]
    public void FixedSeed1000StepMixedFuzz_SpatialIndexAlwaysMatchesBruteForce_AndUndoRedoConsistent()
    {
        var page = new BoardPage();
        var editor = new BoardEditor(page);
        var rng = new Random(20261230);

        for (int step = 0; step < 1000; step++)
        {
            int op = rng.Next(100);
            if (op < 55 || page.Strokes.Count < 8)
            {
                // Add stroke (regular or translucent highlighter)
                var s = MakeStroke(rng, rng.NextDouble() * 1400 - 200, rng.NextDouble() * 900 - 150, pts: rng.Next(6, 26), highlighter: (step % 7 == 0));
                var delta = editor.CommitStroke(s);
                Assert.Equal(BoardEditKind.StrokeAdded, delta.Kind);
                Assert.Same(s, delta.SingleAddedStroke);
                Assert.True(s.RenderOrder > 0);
            }
            else if (op < 78)
            {
                // Partial swept-capsule erase session (3 steps)
                var session = new EraseSession();
                Point p0 = new(rng.NextDouble() * 1200 - 100, rng.NextDouble() * 800 - 100);
                for (int k = 0; k < 3; k++)
                {
                    Point p1 = new(p0.X + (rng.NextDouble() - 0.5) * 160, p0.Y + (rng.NextDouble() - 0.5) * 160);
                    editor.ApplyEraseStep(p0, p1, 34.0, session);
                    p0 = p1;
                }
                editor.CommitEraseSession(session);
            }
            else if (op < 88)
            {
                editor.Undo();
            }
            else if (op < 96)
            {
                editor.Redo();
            }
            else
            {
                // Clear page followed immediately by Undo in next steps
                editor.ClearPage();
            }

            // Spot-check spatial index parity against brute-force at EVERY step!
            Point qa = new(rng.NextDouble() * 1200 - 100, rng.NextDouble() * 800 - 100);
            Point qb = new(qa.X + 90, qa.Y + 60);
            AssertSpatialIndexMatchesBruteForce(editor, qa, qb, 42.0);
        }

        // Verify undo history cap matches BoardPage.MaxUndoActions (120) and memory budget (16 MB)
        Assert.True(page.UndoStack.Count <= BoardPage.MaxUndoActions);
        Assert.True(page.EstimateUndoMemoryBytes() <= BoardPage.MaxUndoMemoryBytes);
        int undoStepsAvailable = page.UndoStack.Count;
        var countsAfterUndo = new Stack<int>();
        countsAfterUndo.Push(page.Strokes.Count);
        for (int i = 0; i < undoStepsAvailable; i++)
        {
            editor.Undo();
            countsAfterUndo.Push(page.Strokes.Count);
            Assert.Equal(page.Strokes.Count, editor.SpatialIndex.Count);
        }
        // Redo all the way back -> exact stroke count restored!
        countsAfterUndo.Pop();
        for (int i = 0; i < undoStepsAvailable; i++)
        {
            editor.Redo();
            Assert.Equal(countsAfterUndo.Pop(), page.Strokes.Count);
            Assert.Equal(page.Strokes.Count, editor.SpatialIndex.Count);
        }
    }

    [Fact]
    public void SwapRemoveErase_PreservesRenderOrderForFragments_AndSurvivesSaveReloadOrder()
    {
        string tmpFile = Path.Combine(Path.GetTempPath(), $"OhiBoard_R3_Order_{Guid.NewGuid():N}.ohib");
        try
        {
            var page = new BoardPage();
            var editor = new BoardEditor(page);

            // Commit 3 overlapping horizontal strokes in order: Red (1) -> Yellow Highlighter (2) -> Blue (3)
            StrokeItem MakeHoriz(double y, Color color, bool hi = false)
            {
                var s = new StrokeItem { Color = color, BaseThickness = hi ? 24 : 6, IsHighlighter = hi };
                for (int x = 0; x <= 300; x += 15) s.AddPoint(new StrokePoint(x, y, 1.0f));
                return s;
            }

            var red = MakeHoriz(100, Colors.Red);
            var yellowHi = MakeHoriz(105, Color.FromArgb(115, 250, 204, 21), hi: true);
            var blue = MakeHoriz(110, Colors.Blue);

            editor.CommitStroke(red);
            editor.CommitStroke(yellowHi);
            editor.CommitStroke(blue);

            Assert.True(red.RenderOrder < yellowHi.RenderOrder);
            Assert.True(yellowHi.RenderOrder < blue.RenderOrder);

            // Erase middle of the RED stroke (index 0) -> swap-removes blue into index 0 and appends red fragments at tail!
            // Fragments MUST retain red.RenderOrder so they stay UNDER yellowHi & blue after save & reload!
            var erase = new EraseSession();
            var delta = editor.ApplyEraseStep(new Point(140, 100), new Point(160, 100), 12.0, erase);
            editor.CommitEraseSession(erase);

            Assert.Equal(BoardEditKind.EraseStep, delta.Kind);
            var redFrags = page.Strokes.Where(s => s.Color == Colors.Red).ToList();
            Assert.True(redFrags.Count >= 2);
            foreach (var f in redFrags)
            {
                Assert.Equal(red.RenderOrder, f.RenderOrder);
                Assert.True(f.RenderOrder < yellowHi.RenderOrder);
            }

            // Save to .ohib and reload -> verify manifest preserves RenderOrder stacking (Red fragments BEFORE Yellow BEFORE Blue)!
            OhibDocumentService.Save(tmpFile, [page], 0);
            var (loadedPages, _, _) = OhibDocumentService.Load(tmpFile);
            var loadedStrokes = loadedPages[0].Strokes;
            int lastRedIdx = loadedStrokes.FindLastIndex(s => s.Color == Colors.Red);
            int yellowIdx = loadedStrokes.FindIndex(s => s.IsHighlighter);
            int blueIdx = loadedStrokes.FindIndex(s => s.Color == Colors.Blue);
            Assert.True(lastRedIdx >= 0 && yellowIdx > lastRedIdx && blueIdx > yellowIdx);
        }
        finally
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
        }
    }

    [Fact]
    public void TenFingerCommits_FullPalmErase_ImageLayers_AndExternalMutationResync()
    {
        StaRunner.Run(() =>
        {
            var page = new BoardPage();
            var editor = new BoardEditor(page);
            var rng = new Random(77);

            // 1. 10-finger simultaneous commits
            for (int f = 0; f < 10; f++)
            {
                var s = MakeStroke(rng, 100 + f * 60, 200, pts: 20);
                var d = editor.CommitStroke(s);
                Assert.Equal(BoardEditKind.StrokeAdded, d.Kind);
            }
            Assert.Equal(10, page.Strokes.Count);
            Assert.Equal(10, editor.SpatialIndex.Count);

            // 2. Full-page palm erase sweep
            var palm = new EraseSession();
            for (int x = 50; x <= 800; x += 40)
            {
                editor.ApplyEraseStep(new Point(x, 200), new Point(x + 40, 200), 120.0, palm);
            }
            var commitPalm = editor.CommitEraseSession(palm);
            Assert.Equal(BoardEditKind.EraseCommitted, commitPalm.Kind);
            Assert.True(page.Strokes.Count < 10);
            Assert.Equal(page.Strokes.Count, editor.SpatialIndex.Count);

            // Undo full palm erase restores all 10 strokes
            editor.Undo();
            Assert.Equal(10, page.Strokes.Count);
            Assert.Equal(10, editor.SpatialIndex.Count);

            // 3. Image add, layer toggle, rotate, remove + undo/redo
            byte[] px = new byte[4 * 4 * 4];
            var bmp = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, px, 16);
            bmp.Freeze();
            var img = new BoardImageItem(bmp, 100, 100, 200, 150) { IsAboveStrokes = false };
            var addImg = editor.AddImage(img);
            Assert.Equal(BoardEditKind.ImageAdded, addImg.Kind);
            Assert.Single(page.Images);

            var toggleImg = editor.ToggleImageLayer(img);
            Assert.True(img.IsAboveStrokes);
            Assert.Equal(BoardEditKind.ImageMutated, toggleImg.Kind);

            var rotImg = editor.RotateImage(img, 90);
            Assert.Equal(90.0, img.RotationDegrees, 2);

            editor.RemoveImage(img);
            Assert.Empty(page.Images);
            editor.Undo();
            Assert.Single(page.Images);

            // 4. External plugin directly mutates public BoardPage.Strokes -> ResyncFromPage reconciles cleanly!
            var extStroke = MakeStroke(rng, 400, 400, pts: 8);
            page.Strokes.Add(extStroke);
            Assert.NotEqual(page.Strokes.Count, editor.SpatialIndex.Count);
            editor.ResyncFromPage();
            Assert.Equal(page.Strokes.Count, editor.SpatialIndex.Count);
            Assert.True(extStroke.RenderOrder > 0);
        });
    }
}
