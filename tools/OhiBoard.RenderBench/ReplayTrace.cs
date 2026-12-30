using System.Windows;
using System.Windows.Media;
using OhiBoard.Models;

namespace OhiBoard.RenderBench;

public enum ReplayEventKind : byte
{
    StrokeDown = 1,
    StrokeMove = 2,
    StrokeUp = 3,
    StrokeCancel = 4,
    PanDelta = 5,
    ZoomAt = 6,
    PalmEraseDown = 7,
    PalmEraseMove = 8,
    PalmEraseUp = 9,
    Undo = 10,
    Redo = 11
}

public readonly record struct ReplayEvent(
    double TimeMs,
    ReplayEventKind Kind,
    int ContactId,
    double X,
    double Y,
    float Pressure,
    BoardTool Tool,
    BrushStyle Brush,
    Color Color,
    double ThicknessOrFactor);

public sealed record ReplayScenario(
    string Id,
    string Name,
    double TargetDurationMs,
    int PreloadStrokeCount,
    int PreloadImageCount,
    ReplayEvent[] Events,
    bool VerifyUndoRedoParity = false);

/// <summary>
/// Deterministic fixed-seed, fixed-timestamp input replay generator shared identically by
/// Backend A (WPF), Backend B (D2D + D3DImage), and Backend C (D2D + DXGI Flip SwapChain).
/// </summary>
public static class ReplayTraceGenerator
{
    public const int FixedSeed = 20261230;

    private static readonly Color[] Palette =
    [
        Color.FromRgb(255, 255, 255),
        Color.FromRgb(250, 204, 21),
        Color.FromRgb(56, 189, 248),
        Color.FromRgb(248, 113, 113),
        Color.FromRgb(74, 222, 128),
        Color.FromRgb(192, 132, 252)
    ];

    private static readonly BrushStyle[] Brushes6 =
    [
        BrushStyle.Monoline,
        BrushStyle.Calligraphy,
        BrushStyle.BrushPen,
        BrushStyle.Chalk,
        BrushStyle.Pencil,
        BrushStyle.Dashed
    ];

    public static List<StrokeItem> BuildPreloadBoardStrokes(int count, double viewW, double viewH, int seed = FixedSeed)
    {
        var rng = new Random(seed);
        var list = new List<StrokeItem>(count);
        double worldW = viewW * 2.4;
        double worldH = viewH * 2.0;
        double startX = -viewW * 0.7;
        double startY = -viewH * 0.5;

        for (int i = 0; i < count; i++)
        {
            var brush = Brushes6[i % Brushes6.Length];
            bool isHi = (i % 19) == 0;
            var col = isHi
                ? Color.FromArgb(115, 250, 204, 21)
                : Palette[i % Palette.Length];

            var s = new StrokeItem
            {
                Color = col,
                BaseThickness = isHi ? 22.0 : (3.5 + (i % 5) * 1.1),
                IsHighlighter = isHi,
                ShapeKind = isHi ? BoardTool.Highlighter : BoardTool.Pen,
                Brush = isHi ? BrushStyle.Monoline : brush
            };

            double bx = startX + rng.NextDouble() * worldW;
            double by = startY + rng.NextDouble() * worldH;
            double ang = rng.NextDouble() * Math.PI * 2.0;
            double step = 5.0 + rng.NextDouble() * 4.5;
            int pts = 16 + (i % 15);
            for (int p = 0; p < pts; p++)
            {
                double t = p / (double)Math.Max(1, pts - 1);
                double x = bx + Math.Cos(ang) * p * step + Math.Sin(t * Math.PI * 2.0) * 14.0;
                double y = by + Math.Sin(ang) * p * step + Math.Cos(t * Math.PI * 2.0) * 10.0;
                float pr = brush == BrushStyle.BrushPen ? (float)(0.65 + 0.65 * Math.Sin(t * Math.PI)) : 1.0f;
                s.AddPoint(new StrokePoint(x, y, pr));
            }
            s.EnsureBoundsReady();
            list.Add(s);
        }
        return list;
    }

    public static List<ReplayScenario> BuildStandardSuite(double viewW, double viewH, double durationSec = 5.0)
    {
        double durMs = Math.Max(1500.0, durationSec * 1000.0);
        return
        [
            BuildBlankIdle(Math.Min(3000.0, durMs)),
            BuildS01ShortStrokes(viewW, viewH, durMs),
            BuildS01bMediumBoundaryStrokes(viewW, viewH, durMs),
            BuildS03aPurePan(viewW, viewH, durMs),
            BuildS03bAnchoredZoom(viewW, viewH, durMs),
            BuildS03cPinchZoomPanReversal(viewW, viewH, durMs),
            BuildS03dZoomSettleAndImmediateInk(viewW, viewH, durMs),
            BuildS03eTenKContinueWriting(viewW, viewH, durMs),
            BuildS04PalmErase(viewW, viewH, durMs)
        ];
    }

    private static ReplayScenario BuildBlankIdle(double durMs)
        => new("S00_BlankIdle", "空白画布静止待机", durMs, 0, 0, []);

    private static ReplayScenario BuildS01ShortStrokes(double viewW, double viewH, double durMs)
    {
        var rng = new Random(FixedSeed + 1);
        var events = new List<ReplayEvent>(16384);
        double t = 0.0;
        int strokeIdx = 0;

        while (t < durMs)
        {
            BoardTool tool = (strokeIdx % 15) switch
            {
                11 => BoardTool.Line,
                12 => BoardTool.Arrow,
                13 => BoardTool.Rectangle,
                14 => BoardTool.Ellipse,
                10 => BoardTool.Highlighter,
                _ => BoardTool.Pen
            };
            var brush = tool == BoardTool.Highlighter ? BrushStyle.Monoline : Brushes6[strokeIdx % Brushes6.Length];
            var col = tool == BoardTool.Highlighter ? Color.FromRgb(250, 204, 21) : Palette[strokeIdx % Palette.Length];
            double thick = tool == BoardTool.Highlighter ? 22.0 : (4.0 + (strokeIdx % 4) * 1.5);
            // Preserves original S01 24/34-point mix
            int ptCount = (strokeIdx % 2 == 0) ? 24 : 34;

            double x0 = viewW * (0.10 + rng.NextDouble() * 0.72);
            double y0 = viewH * (0.12 + rng.NextDouble() * 0.70);
            double dir = (rng.NextDouble() - 0.5) * 1.2;

            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeDown, 1, x0, y0, 0.75f, tool, brush, col, thick));
            for (int p = 1; p < ptCount; p++)
            {
                t += 2.2;
                double frac = p / (double)(ptCount - 1);
                double x = x0 + p * 7.2 * Math.Cos(dir) + Math.Sin(frac * Math.PI * 2.0) * 16.0;
                double y = y0 + p * 7.2 * Math.Sin(dir) + Math.Cos(frac * Math.PI * 3.0) * 12.0;
                float pr = (float)(0.45 + 0.5 * Math.Sin(frac * Math.PI));
                events.Add(new ReplayEvent(t, ReplayEventKind.StrokeMove, 1, x, y, pr, tool, brush, col, thick));
            }
            t += 2.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeUp, 1, x0, y0, 0.5f, tool, brush, col, thick));
            t += 8.0;
            strokeIdx++;
        }

        return new ReplayScenario("S01_ShortStrokes", "全笔刷与几何连续短笔 (24/34pt)", durMs, 0, 0, events.ToArray());
    }

    private static ReplayScenario BuildS01bMediumBoundaryStrokes(double viewW, double viewH, double durMs)
    {
        int[] lengths = [24, 34, 44, 45, 64, 96, 128, 192, 256, 257, 512];
        var events = new List<ReplayEvent>(16384);
        double t = 0.0;
        int idx = 0;

        while (t < durMs)
        {
            int pts = lengths[idx % lengths.Length];
            var brush = Brushes6[idx % Brushes6.Length];
            var col = Palette[idx % Palette.Length];
            double x0 = viewW * 0.08 + ((idx * 137) % (int)(viewW * 0.55));
            double y0 = viewH * 0.14 + ((idx * 91) % (int)(viewH * 0.68));
            double dx = 4.2;

            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeDown, 1, x0, y0, 0.7f, BoardTool.Pen, brush, col, 6.0));
            double lx = x0, ly = y0;
            for (int p = 1; p < pts; p++)
            {
                t += 1.6;
                lx = x0 + (p % 180) * dx;
                ly = y0 + (p / 180) * 38.0 + Math.Sin(p * 0.18) * 14.0;
                events.Add(new ReplayEvent(t, ReplayEventKind.StrokeMove, 1, lx, ly, 0.75f, BoardTool.Pen, brush, col, 6.0));
            }
            t += 2.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeUp, 1, lx, ly, 0.5f, BoardTool.Pen, brush, col, 6.0));
            t += 10.0;
            idx++;
        }

        return new ReplayScenario("S01b_MediumStrokes", "普通中长笔迹连续抬笔 (24..512pt)", durMs, 0, 0, events.ToArray());
    }

    private static ReplayScenario BuildS03aPurePan(double viewW, double viewH, double durMs)
    {
        var events = new List<ReplayEvent>(4096);
        double dt = 8.33; // 120Hz touch/mouse stream
        for (double t = 0; t < durMs; t += dt)
        {
            double phase = (t / 1000.0) * 1.4;
            double dx = Math.Cos(phase) * 16.0;
            double dy = Math.Sin(phase * 2.0) * 11.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.PanDelta, 0, dx, dy, 1f, BoardTool.PanSelect, BrushStyle.Monoline, Colors.White, 1.0));
        }
        return new ReplayScenario("S03a_PurePan", "万笔+4贴图纯平移漫游 (120Hz输入)", durMs, 10000, 4, events.ToArray());
    }

    private static ReplayScenario BuildS03bAnchoredZoom(double viewW, double viewH, double durMs)
    {
        var events = new List<ReplayEvent>(2048);
        double dt = 16.0;
        double ax = viewW * 0.52, ay = viewH * 0.48;
        int step = 0;
        for (double t = 0; t < durMs; t += dt)
        {
            // Smooth continuous zoom out to 0.45x then zoom in to 2.2x
            int cycle = step % 160;
            double factor = cycle < 80 ? 0.990 : 1.0101;
            events.Add(new ReplayEvent(t, ReplayEventKind.ZoomAt, 0, ax, ay, 1f, BoardTool.PanSelect, BrushStyle.Monoline, Colors.White, factor));
            step++;
        }
        return new ReplayScenario("S03b_AnchoredZoom", "万笔+4贴图定点连续缩放 (0.45x-2.2x)", durMs, 10000, 4, events.ToArray());
    }

    private static ReplayScenario BuildS03cPinchZoomPanReversal(double viewW, double viewH, double durMs)
    {
        var events = new List<ReplayEvent>(4096);
        double dt = 8.33;
        int step = 0;
        for (double t = 0; t < durMs; t += dt)
        {
            // Rapid direction reversals every ~350ms + simultaneous pinch zoom
            int seg = (step / 42) % 4;
            double sx = (seg == 0 || seg == 2) ? 14.0 : -14.0;
            double sy = (seg == 0 || seg == 1) ? 9.0 : -9.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.PanDelta, 0, sx, sy, 1f, BoardTool.PanSelect, BrushStyle.Monoline, Colors.White, 1.0));
            if ((step & 1) == 0)
            {
                double factor = (seg % 2 == 0) ? 0.992 : 1.008;
                events.Add(new ReplayEvent(t + 1.0, ReplayEventKind.ZoomAt, 0, viewW * 0.5, viewH * 0.5, 1f, BoardTool.PanSelect, BrushStyle.Monoline, Colors.White, factor));
            }
            step++;
        }
        return new ReplayScenario("S03c_PinchZoomPan", "万笔双指缩放加平移与快速变向", durMs, 10000, 4, events.ToArray());
    }

    private static ReplayScenario BuildS03dZoomSettleAndImmediateInk(double viewW, double viewH, double durMs)
    {
        var events = new List<ReplayEvent>(4096);
        double t = 0.0;
        int round = 0;
        while (t < durMs)
        {
            double factor = (round % 2 == 0) ? 0.96 : 1.042;
            for (int z = 0; z < 16 && t < durMs; z++)
            {
                events.Add(new ReplayEvent(t, ReplayEventKind.ZoomAt, 0, viewW * 0.5, viewH * 0.5, 1f, BoardTool.PanSelect, BrushStyle.Monoline, Colors.White, factor));
                t += 16.0;
            }
            // Immediately write a 64pt stroke DURING zoom settle without waiting!
            double x0 = viewW * 0.25 + (round % 4) * 110.0;
            double y0 = viewH * 0.30 + (round % 3) * 100.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeDown, 1, x0, y0, 0.8f, BoardTool.Pen, BrushStyle.Monoline, Palette[round % Palette.Length], 6.0));
            for (int p = 1; p < 64 && t < durMs; p++)
            {
                t += 2.5;
                events.Add(new ReplayEvent(t, ReplayEventKind.StrokeMove, 1, x0 + p * 5.0, y0 + Math.Sin(p * 0.25) * 18.0, 0.8f, BoardTool.Pen, BrushStyle.Monoline, Palette[round % Palette.Length], 6.0));
            }
            events.Add(new ReplayEvent(t, ReplayEventKind.StrokeUp, 1, x0 + 320, y0, 0.5f, BoardTool.Pen, BrushStyle.Monoline, Palette[round % Palette.Length], 6.0));
            t += 30.0;
            // Immediate quick erase right after writing during settle
            events.Add(new ReplayEvent(t, ReplayEventKind.PalmEraseDown, 2, x0 + 40, y0, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 36.0));
            for (int e = 1; e < 12 && t < durMs; e++)
            {
                t += 8.0;
                events.Add(new ReplayEvent(t, ReplayEventKind.PalmEraseMove, 2, x0 + 40 + e * 22.0, y0, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 36.0));
            }
            events.Add(new ReplayEvent(t, ReplayEventKind.PalmEraseUp, 2, x0 + 300, y0, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 36.0));
            t += 180.0; // allow settle rebuild to fire
            round++;
        }
        return new ReplayScenario("S03d_ZoomSettleInk", "万笔缩放停稳补画+缩放期立即写字擦除", durMs, 10000, 4, events.ToArray());
    }

    private static ReplayScenario BuildS03eTenKContinueWriting(double viewW, double viewH, double durMs)
    {
        var baseS01 = BuildS01bMediumBoundaryStrokes(viewW, viewH, durMs);
        return new ReplayScenario("S03e_TenKContinueInk", "万笔背景上持续续写", durMs, 10000, 4, baseS01.Events);
    }

    private static ReplayScenario BuildS04PalmErase(double viewW, double viewH, double durMs)
    {
        var events = new List<ReplayEvent>(2048);
        double t = 0.0;
        double y = viewH * 0.16;
        events.Add(new ReplayEvent(t, ReplayEventKind.PalmEraseDown, 1, viewW * 0.12, y, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 48.0));
        double dt = 8.33;
        int step = 0;
        while (t < durMs - 150.0)
        {
            t += dt;
            double sweep = (step % 120) / 120.0;
            bool forward = ((step / 120) % 2) == 0;
            double x = viewW * (forward ? (0.10 + sweep * 0.80) : (0.90 - sweep * 0.80));
            y = viewH * (0.16 + ((step / 120) % 5) * 0.16) + Math.Sin(step * 0.25) * 26.0;
            events.Add(new ReplayEvent(t, ReplayEventKind.PalmEraseMove, 1, x, y, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 48.0));
            step++;
        }
        events.Add(new ReplayEvent(t + 8.0, ReplayEventKind.PalmEraseUp, 1, viewW * 0.5, y, 1f, BoardTool.Eraser, BrushStyle.Monoline, Colors.White, 48.0));
        return new ReplayScenario("S04_PalmErase", "万笔高速手掌擦除与撤销校验", durMs, 10000, 4, events.ToArray(), VerifyUndoRedoParity: true);
    }
}
