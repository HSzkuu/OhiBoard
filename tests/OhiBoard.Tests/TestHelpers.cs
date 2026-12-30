using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Tests;

internal static class StaRunner
{
    public static void Run(Action action)
    {
        Exception? error = null;
        var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                try
                {
                    var d = Dispatcher.FromThread(Thread.CurrentThread);
                    d?.InvokeShutdown();
                }
                catch { }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait();
        if (error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    public static T Run<T>(Func<T> func)
    {
        T result = default!;
        Run(() => result = func());
        return result;
    }

    public static void Pump(Dispatcher dispatcher, int iterations = 6)
    {
        for (int i = 0; i < iterations; i++)
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        }
    }
}

internal static class SyntheticFixtureFactory
{
    public static BitmapSource CreateFrozenTestImage(int w = 64, int h = 48, byte rBias = 40, byte gBias = 120, byte bBias = 200)
    {
        byte[] pixels = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                pixels[i] = (byte)((bBias + x) & 0xFF);
                pixels[i + 1] = (byte)((gBias + y) & 0xFF);
                pixels[i + 2] = (byte)((rBias + x + y) & 0xFF);
                pixels[i + 3] = 255;
            }
        }
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Deterministic multi-page synthetic sample per REFACTOR_PLAN.md R0:
    /// - Pressure + explicit TextureSeed
    /// - Overlapping semi-transparent Highlighter
    /// - Rotated images above &amp; below ink
    /// - Non-zero viewport (Zoom, OffsetX, OffsetY)
    /// - Different background colors &amp; patterns
    /// - Simulated erased fragments &amp; explicit RenderOrder
    /// </summary>
    public static List<BoardPage> CreateMultiPageSample()
    {
        var pages = new List<BoardPage>();

        // Page 1: Dark green blackboard + Grid + non-zero viewport + varied brushes + highlighter + 2 rotated images (above & below)
        var p1 = new BoardPage
        {
            BackgroundColor = Color.FromRgb(27, 67, 50),
            Pattern = BackgroundPattern.Grid,
            Zoom = 1.35,
            OffsetX = -142.5,
            OffsetY = 88.25
        };

        var s1 = new StrokeItem
        {
            Color = Color.FromRgb(255, 255, 255),
            BaseThickness = 6.5,
            Brush = BrushStyle.BrushPen,
            ShapeKind = BoardTool.Pen,
            TextureSeed = 42421,
            RenderOrder = 10
        };
        for (int i = 0; i < 20; i++)
            s1.AddPoint(new StrokePoint(100 + i * 12.5, 140 + Math.Sin(i * 0.4) * 28.0, 0.45f + (i % 7) * 0.14f));
        s1.EnsureBoundsReady();

        var s2 = new StrokeItem
        {
            Color = Color.FromArgb(115, 250, 204, 21),
            BaseThickness = 24.0,
            IsHighlighter = true,
            Brush = BrushStyle.Monoline,
            ShapeKind = BoardTool.Highlighter,
            TextureSeed = 51515,
            RenderOrder = 20
        };
        for (int i = 0; i < 12; i++)
            s2.AddPoint(new StrokePoint(110 + i * 18.0, 150 + i * 3.0, 1.0f));
        s2.EnsureBoundsReady();

        // Simulate erased fragments with out-of-index-order RenderOrder (testing swap-remove order preservation!)
        var s3FragA = new StrokeItem
        {
            Color = Color.FromRgb(56, 189, 248),
            BaseThickness = 5.0,
            Brush = BrushStyle.Chalk,
            ShapeKind = BoardTool.Pen,
            TextureSeed = 77889,
            RenderOrder = 5
        };
        s3FragA.AddPoint(new StrokePoint(40, 260, 0.9f));
        s3FragA.AddPoint(new StrokePoint(90, 270, 1.0f));
        s3FragA.AddPoint(new StrokePoint(130, 285, 0.85f));
        s3FragA.EnsureBoundsReady();

        var s3FragB = new StrokeItem
        {
            Color = Color.FromRgb(248, 113, 113),
            BaseThickness = 4.5,
            Brush = BrushStyle.Pencil,
            ShapeKind = BoardTool.Pen,
            TextureSeed = 99123,
            RenderOrder = 15
        };
        s3FragB.AddPoint(new StrokePoint(220, 290, 0.8f));
        s3FragB.AddPoint(new StrokePoint(280, 310, 1.1f));
        s3FragB.EnsureBoundsReady();

        // Intentionally add in non-monotonic RenderOrder to verify save/load preserves RenderOrder
        p1.Strokes.Add(s1);
        p1.Strokes.Add(s2);
        p1.Strokes.Add(s3FragA);
        p1.Strokes.Add(s3FragB);

        var imgBelow = new BoardImageItem(CreateFrozenTestImage(64, 48, 30, 160, 90), 120, 80, 240, 180)
        {
            RotationDegrees = 23.5,
            IsAboveStrokes = false
        };
        var imgAbove = new BoardImageItem(CreateFrozenTestImage(64, 48, 200, 60, 80), 420, 160, 200, 150)
        {
            RotationDegrees = 197.25,
            IsAboveStrokes = true
        };
        p1.Images.Add(imgBelow);
        p1.Images.Add(imgAbove);
        pages.Add(p1);

        // Page 2: White paper + FourLine + Arrow & Dashed stroke
        var p2 = new BoardPage
        {
            BackgroundColor = Color.FromRgb(255, 255, 255),
            Pattern = BackgroundPattern.FourLine,
            Zoom = 0.82,
            OffsetX = 64.0,
            OffsetY = -32.0
        };
        var sArrow = new StrokeItem
        {
            Color = Color.FromRgb(17, 24, 39),
            BaseThickness = 4.0,
            Brush = BrushStyle.Monoline,
            ShapeKind = BoardTool.Arrow,
            TextureSeed = 11111,
            RenderOrder = 1
        };
        sArrow.AddPoint(new StrokePoint(50, 50, 1f));
        sArrow.AddPoint(new StrokePoint(310, 190, 1f));
        sArrow.EnsureBoundsReady();

        var sDash = new StrokeItem
        {
            Color = Color.FromRgb(37, 99, 235),
            BaseThickness = 5.0,
            Brush = BrushStyle.Dashed,
            ShapeKind = BoardTool.Pen,
            TextureSeed = 22222,
            RenderOrder = 2
        };
        for (int i = 0; i < 8; i++) sDash.AddPoint(new StrokePoint(60 + i * 25, 260 + i * 8, 1f));
        sDash.EnsureBoundsReady();
        p2.Strokes.Add(sArrow);
        p2.Strokes.Add(sDash);
        pages.Add(p2);

        // Page 3: Blank page with MiGrid
        var p3 = new BoardPage
        {
            BackgroundColor = Color.FromRgb(248, 246, 240),
            Pattern = BackgroundPattern.MiGrid,
            Zoom = 1.0,
            OffsetX = 0,
            OffsetY = 0
        };
        pages.Add(p3);

        return pages;
    }

    public static OhibDocumentService.OhibWorkspaceConfig CreateSampleWorkspaceConfig() => new()
    {
        PenColor = "#EF4444",
        HighlighterColor = "#FACC15",
        BrushStyle = (int)BrushStyle.Calligraphy,
        PenThickness = 7.5,
        HighlighterThickness = 26.0,
        EraserRadius = 22.0,
        RecentPenColors = ["#FFFFFF", "#EF4444", "#2563EB"]
    };

    public static string CreateTempDirectory(string prefix)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"OhiBoardTests_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
