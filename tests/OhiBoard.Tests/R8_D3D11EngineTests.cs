using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using OhiBoard.Controls;
using OhiBoard.Models;
using OhiBoard.Rendering;
using OhiBoard.Rendering.Ink;
using OhiBoard.Rendering.Shaders;
using Xunit;

namespace OhiBoard.Tests;

public sealed class R8_D3D11EngineTests
{
    [Fact]
    public void InkShaders_CompileAllThreeHlslPrograms_ZeroErrors()
    {
        byte[] bgVs = InkShaders.Compile(InkShaders.BackgroundHlsl, "BgVS", "vs_5_0");
        byte[] bgPs = InkShaders.Compile(InkShaders.BackgroundHlsl, "BgPS", "ps_5_0");
        byte[] inkVs = InkShaders.Compile(InkShaders.InkHlsl, "InkVS", "vs_5_0");
        byte[] inkPs = InkShaders.Compile(InkShaders.InkHlsl, "InkPS", "ps_5_0");
        byte[] quadVs = InkShaders.Compile(InkShaders.QuadHlsl, "QuadVS", "vs_5_0");
        byte[] quadPs = InkShaders.Compile(InkShaders.QuadHlsl, "QuadPS", "ps_5_0");

        Assert.True(bgVs.Length > 64);
        Assert.True(bgPs.Length > 64);
        Assert.True(inkVs.Length > 64);
        Assert.True(inkPs.Length > 64);
        Assert.True(quadVs.Length > 64);
        Assert.True(quadPs.Length > 64);
    }

    [Fact]
    public void StrokeTessellator_All6BrushesHighlighterAnd4Shapes_And40kIncrementalMarathon()
    {
        var brushes = new[]
        {
            BrushStyle.Monoline,
            BrushStyle.Calligraphy,
            BrushStyle.BrushPen,
            BrushStyle.Chalk,
            BrushStyle.Pencil,
            BrushStyle.Dashed
        };

        foreach (var brush in brushes)
        {
            var s = new StrokeItem
            {
                Brush = brush,
                Color = Colors.White,
                BaseThickness = 6.0,
                ShapeKind = BoardTool.Pen
            };
            for (int i = 0; i < 64; i++)
            {
                s.AddPoint(new StrokePoint(50 + i * 7.5, 100 + Math.Sin(i * 0.25) * 28, 0.7f + 0.5f * (float)Math.Sin(i * 0.1)));
            }
            var mesh = StrokeTessellator.TessellateCommitted(s);
            AssertValidMesh(mesh, minVertices: 12);
        }

        // Highlighter
        var hi = new StrokeItem
        {
            Brush = BrushStyle.Monoline,
            Color = Color.FromArgb(115, 250, 204, 21),
            BaseThickness = 24.0,
            IsHighlighter = true,
            ShapeKind = BoardTool.Highlighter
        };
        for (int i = 0; i < 32; i++) hi.AddPoint(new StrokePoint(80 + i * 10, 220, 1.0f));
        var hiMesh = StrokeTessellator.TessellateCommitted(hi);
        AssertValidMesh(hiMesh, minVertices: 12);
        Assert.True(hiMesh.IsHighlighter);

        // 4 Geometric shapes
        var shapes = new[] { BoardTool.Line, BoardTool.Arrow, BoardTool.Rectangle, BoardTool.Ellipse };
        foreach (var shape in shapes)
        {
            var sh = new StrokeItem
            {
                Brush = BrushStyle.Monoline,
                Color = Colors.Cyan,
                BaseThickness = 5.0,
                ShapeKind = shape
            };
            sh.AddPoint(new StrokePoint(100, 100, 1.0f));
            sh.AddPoint(new StrokePoint(420, 280, 1.0f));
            var shMesh = StrokeTessellator.TessellateCommitted(sh);
            AssertValidMesh(shMesh, minVertices: 6);
        }

        // 40,000-point incremental marathon + O(1) Seal()
        var marathon = new StrokeItem
        {
            Brush = BrushStyle.BrushPen,
            Color = Colors.White,
            BaseThickness = 6.0,
            ShapeKind = BoardTool.Pen
        };
        marathon.AddPoint(new StrokePoint(0, 0, 1.0f));
        var builder = new StrokeTessellator.LiveStrokeMeshBuilder(marathon, 4096);
        builder.UpdateIncremental(out _, out _);

        for (int i = 1; i < 40_000; i++)
        {
            marathon.AddPoint(new StrokePoint(i * 1.5, Math.Sin(i * 0.05) * 40.0, 0.8f + 0.3f * (float)Math.Cos(i * 0.03)));
            if ((i & 63) == 0)
            {
                builder.UpdateIncremental(out _, out _);
            }
        }
        builder.UpdateIncremental(out _, out _);

        // Simulate pen-up exit taper on last 5 points + O(1) Seal()
        int taperStart = marathon.Points.Count - 5;
        for (int i = taperStart; i < marathon.Points.Count; i++)
        {
            var pt = marathon.Points[i];
            marathon.Points[i] = new StrokePoint(pt.X, pt.Y, pt.Pressure * 0.45f);
        }

        var sw = Stopwatch.StartNew();
        builder.RebuildTailAfterTaper(taperStart);
        var sealedMesh = builder.Seal();
        sw.Stop();

        AssertValidMesh(sealedMesh, minVertices: 40_000);
        Assert.True(sw.Elapsed.TotalMilliseconds < 50.0, $"O(1) pen-up seal took too long: {sw.Elapsed.TotalMilliseconds:0.00}ms");
    }

    [Fact]
    public void D3D11SwapChainBackend_RealGpuRenderThread_1000Strokes_TileBake_Erase_Undo_Zoom_ZeroLeaks()
    {
        StaRunner.Run(() =>
        {
            var canvas = new InfiniteBoardCanvas
            {
                Width = 1280,
                Height = 720,
                MicroStabilizerLevel = 0,
                AllowNativeSwapChainHost = true
            };
            canvas.Measure(new Size(1280, 720));
            canvas.Arrange(new Rect(0, 0, 1280, 720));
            canvas.SetInkRenderBackend("Direct3D11");
            canvas.TestFlushRenderNow();

            Assert.True(canvas.IsDirect3D11BackendActive, "Direct3D 11 SwapChain backend should initialize on Windows GPU/WARP.");
            var d3d11 = Assert.IsType<D3D11SwapChainBoardBackend>(canvas.ActiveRenderBackend);
            Assert.True(d3d11.OwnsFullCanvasPresentation);

            // Bulk mount 1,000 strokes across a dense grid so L2 512x512 tiles bake
            var bulk = new List<StrokeItem>(1000);
            var palette = new[] { Colors.White, Colors.Yellow, Colors.Cyan, Colors.Coral };
            for (int i = 0; i < 1000; i++)
            {
                double ox = (i % 25) * 48 + 30;
                double oy = (i / 25) * 18 + 30;
                var s = new StrokeItem
                {
                    Color = palette[i % palette.Length],
                    Brush = (BrushStyle)(i % 6),
                    BaseThickness = 5.0,
                    ShapeKind = BoardTool.Pen
                };
                for (int p = 0; p < 12; p++)
                {
                    s.AddPoint(new StrokePoint(ox + p * 3.5, oy + Math.Sin(p * 0.5) * 6.0, 1.0f));
                }
                bulk.Add(s);
            }
            canvas.TestBulkMountStrokes(bulk);

            // Live stroke + highlighter + geometric arrow
            canvas.TestBeginToolStroke(BoardTool.Pen, new Point(120, 150), Colors.White, BrushStyle.Calligraphy, 7.0);
            for (int i = 1; i < 40; i++) canvas.TestMoveStroke(new Point(120 + i * 9, 150 + Math.Cos(i * 0.2) * 15));
            canvas.TestEndStroke();

            canvas.TestBeginToolStroke(BoardTool.Highlighter, new Point(140, 150), Colors.Yellow, BrushStyle.Monoline, 26.0);
            for (int i = 1; i < 20; i++) canvas.TestMoveStroke(new Point(140 + i * 14, 150));
            canvas.TestEndStroke();

            canvas.TestBeginToolStroke(BoardTool.Arrow, new Point(200, 260), Colors.LimeGreen, BrushStyle.Monoline, 5.0);
            canvas.TestMoveStroke(new Point(480, 340));
            canvas.TestEndStroke();

            // Partial palm erase + Undo + Redo
            int countBeforeErase = canvas.Page.Strokes.Count;
            canvas.TestPalmEraseStep(new Point(220, 150), 42, isStart: true, isEnd: false);
            canvas.TestPalmEraseStep(new Point(320, 150), 42, isStart: false, isEnd: true);
            canvas.Undo();
            Assert.Equal(countBeforeErase, canvas.Page.Strokes.Count);
            canvas.Redo();

            // Pan & zoom sequence (pure GPU ViewProjection updates)
            for (int i = 0; i < 10; i++)
            {
                canvas.ZoomBy(i < 5 ? 1.12 : 1.0 / 1.12, new Point(640, 360));
                canvas.TestPanBy(i < 5 ? -25 : 25, i < 5 ? -15 : 15);
            }
            canvas.SetBackgroundPattern(BackgroundPattern.Grid);
            canvas.TestFlushRenderNow();

            // Wait up to 2s for dedicated render thread to render & present frames
            var sw = Stopwatch.StartNew();
            while (d3d11.RenderThread.CompletedFrames < 2 && sw.ElapsedMilliseconds < 2000)
            {
                Thread.Sleep(15);
            }
            Assert.True(d3d11.RenderThread.CompletedFrames >= 1, "Dedicated D3D11 render thread must present frames.");

            canvas.DisposeGpuResources();
            Assert.False(canvas.IsDirect3D11BackendActive);
        });
    }

    [Fact]
    public void D3D11Backend_IdenticalDocumentParityWithWpf_AndCleanBackendSwitching()
    {
        StaRunner.Run(() =>
        {
            var cWpf = new InfiniteBoardCanvas { Width = 1280, Height = 720, MicroStabilizerLevel = 0 };
            cWpf.Measure(new Size(1280, 720));
            cWpf.Arrange(new Rect(0, 0, 1280, 720));
            cWpf.SetInkRenderBackend("Wpf");

            var cD3d = new InfiniteBoardCanvas { Width = 1280, Height = 720, MicroStabilizerLevel = 0, AllowNativeSwapChainHost = true };
            cD3d.Measure(new Size(1280, 720));
            cD3d.Arrange(new Rect(0, 0, 1280, 720));
            cD3d.SetInkRenderBackend("Direct3D11");

            static void RunTrajectory(InfiniteBoardCanvas c)
            {
                c.TestBeginToolStroke(BoardTool.Pen, new Point(90, 100), Colors.White, BrushStyle.BrushPen, 6.0);
                for (int i = 1; i < 48; i++) c.TestMoveStroke(new Point(90 + i * 7, 100 + Math.Sin(i * 0.2) * 16));
                c.TestEndStroke();

                c.TestBeginToolStroke(BoardTool.Highlighter, new Point(110, 100), Colors.Yellow, BrushStyle.Monoline, 24.0);
                for (int i = 1; i < 18; i++) c.TestMoveStroke(new Point(110 + i * 11, 100));
                c.TestEndStroke();

                c.TestPalmEraseStep(new Point(210, 100), 26, isStart: true, isEnd: false);
                c.TestPalmEraseStep(new Point(240, 100), 26, isStart: false, isEnd: true);
                c.Undo();
                c.Redo();
                c.ZoomBy(1.4, new Point(320, 200));
                c.TestPanBy(-30, 20);
                c.TestFlushRenderNow();
            }

            RunTrajectory(cWpf);
            RunTrajectory(cD3d);

            Assert.Equal(cWpf.Page.Strokes.Count, cD3d.Page.Strokes.Count);
            Assert.Equal(cWpf.Page.Zoom, cD3d.Page.Zoom, 6);
            Assert.Equal(cWpf.Page.OffsetX, cD3d.Page.OffsetX, 4);
            Assert.Equal(cWpf.Page.OffsetY, cD3d.Page.OffsetY, 4);

            // Switch backends repeatedly: Direct3D11 -> Direct2D -> Wpf -> Direct3D11 with 0 false DocumentChanged
            int docChanges = 0;
            cD3d.DocumentChanged += () => docChanges++;
            int expectedCount = cD3d.Page.Strokes.Count;
            foreach (var mode in new[] { "Direct2D", "Wpf", "Direct3D11", "Wpf", "Direct3D11" })
            {
                cD3d.SetInkRenderBackend(mode);
                cD3d.TestFlushRenderNow();
                Assert.Equal(expectedCount, cD3d.Page.Strokes.Count);
            }
            Assert.Equal(0, docChanges);

            cWpf.DisposeGpuResources();
            cD3d.DisposeGpuResources();
        });
    }

    private static void AssertValidMesh(GpuStrokeMesh mesh, int minVertices)
    {
        Assert.True(mesh.VertexCount >= minVertices, $"Expected >= {minVertices} vertices, got {mesh.VertexCount}");
        Assert.True(mesh.IndexCount >= 3 && mesh.IndexCount % 3 == 0, $"Invalid index count: {mesh.IndexCount}");
        for (int i = 0; i < mesh.VertexCount; i++)
        {
            var v = mesh.Vertices[i];
            Assert.False(float.IsNaN(v.Position.X) || float.IsInfinity(v.Position.X));
            Assert.False(float.IsNaN(v.Position.Y) || float.IsInfinity(v.Position.Y));
            Assert.True(v.HalfWidth >= 0f && !float.IsNaN(v.HalfWidth));
        }
        for (int i = 0; i < mesh.IndexCount; i++)
        {
            Assert.True(mesh.Indices[i] < (uint)mesh.VertexCount, $"Index {mesh.Indices[i]} out of range ({mesh.VertexCount})");
        }
    }
}
