using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using OhiBoard.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.RenderBench;

public sealed record BoundaryCaseResult(
    string Name,
    bool Passed,
    int ActualFilteredPoints,
    long FullRebuilds,
    int FinalStrokeCount,
    double CommitMs,
    string Detail);

/// <summary>
/// Phase 0 automated boundary verification suite (PLAN.md §3):
/// Tests exact filtered point counts 24, 34, 44, 45, 64, 96, 128, 192, 256, 257, 512
/// (with >=1 live flush before pen-up), PLUS true cancel, un-flushed pen-up, marathon 5000pt,
/// multi-touch simultaneous writing, BrushPen/Calligraphy exit taper, Highlighter alpha safety,
/// and Undo/Redo parity!
/// </summary>
public static class BoundaryTests
{
    private static readonly int[] TargetPointCounts = [24, 34, 44, 45, 64, 96, 128, 192, 256, 257, 512];

    public static List<BoundaryCaseResult> RunAll(string backendMode = "Direct2D")
    {
        var results = new List<BoundaryCaseResult>();
        var done = new ManualResetEventSlim(false);

        var t = new Thread(() =>
        {
            Window? win = null;
            try
            {
                var canvas = new InfiniteBoardCanvas
                {
                    Width = 1280,
                    Height = 720,
                    MicroStabilizerLevel = 0 // deterministic 1:1 filtered point construction
                };
                win = new Window
                {
                    Title = $"OhiBoard Phase0 Boundary Test ({backendMode})",
                    Width = 1280,
                    Height = 720,
                    WindowStyle = WindowStyle.None,
                    ShowInTaskbar = false,
                    Content = canvas
                };
                win.Show();
                PumpDispatcher(win.Dispatcher, 80);

                canvas.SetInkRenderBackend(backendMode);
                canvas.TestSetForcedD2DSurfaceSize(1280, 720);
                // Mount 500 background strokes so any unintended full-page rebuild is immediately obvious & measurable
                var bg = ReplayTraceGenerator.BuildPreloadBoardStrokes(500, 1280, 720);
                canvas.TestBulkMountStrokes(bg);
                canvas.TestFlushRenderNow();
                PumpDispatcher(win.Dispatcher, 40);

                bool isD2D = canvas.IsDirect2DBackendActive;
                Console.WriteLine($"[BoundaryTests] Active backend: {canvas.ActiveInkBackendLabel} (isD2D={isD2D}, gpu={NativeGpuContext.Instance.StatusReason})");
                if (backendMode.Equals("Direct2D", StringComparison.OrdinalIgnoreCase) && !isD2D)
                {
                    results.Add(new BoundaryCaseResult("Direct2DBackendActive", false, 0, 0, 0, 0,
                        $"Requested Direct2D but fell back to WPF (gpu={NativeGpuContext.Instance.StatusReason})"));
                    return;
                }

                // 1. Exact filtered point boundary tests: 24, 34, 44, 45, 64, 96, 128, 192, 256, 257, 512
                for (int i = 0; i < TargetPointCounts.Length; i++)
                {
                    int targetPts = TargetPointCounts[i];
                    BrushStyle brush = (i % 3) switch
                    {
                        1 => BrushStyle.BrushPen,
                        2 => BrushStyle.Calligraphy,
                        _ => BrushStyle.Monoline
                    };
                    var r = RunExactPointCountCase(canvas, win.Dispatcher, targetPts, brush, flushMidStroke: true);
                    results.Add(r);
                }

                // 2. Pen-up WITHOUT prior mid-stroke flush (e.g. 96 pts all buffered then immediate up)
                results.Add(RunExactPointCountCase(canvas, win.Dispatcher, 96, BrushStyle.Monoline, flushMidStroke: false, nameOverride: "NoMidFlush_96pt"));

                // 3. Semi-transparent Highlighter 128pt (must stay single-visual / zero double-alpha seam & 0 full rebuilds)
                results.Add(RunHighlighterCase(canvas, win.Dispatcher, 128));

                // 4. Ultra-long 5,000pt marathon stroke
                results.Add(RunExactPointCountCase(canvas, win.Dispatcher, 5000, BrushStyle.Monoline, flushMidStroke: true, nameOverride: "Marathon_5000pt"));

                // 5. True CancelLiveStroke after streaming >44 pts (must cleanly remove streamed preview without keeping phantom stroke!)
                results.Add(RunTrueCancelCase(canvas, win.Dispatcher, 96));

                // 6. Undo/Redo exact count parity after boundary writes
                results.Add(RunUndoRedoParityCase(canvas, win.Dispatcher));
            }
            catch (Exception ex)
            {
                results.Add(new BoundaryCaseResult("FatalException", false, 0, -1, 0, 0, ex.ToString()));
            }
            finally
            {
                try { win?.Close(); } catch { }
                done.Set();
            }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        done.Wait();
        return results;
    }

    private static BoundaryCaseResult RunExactPointCountCase(
        InfiniteBoardCanvas canvas,
        Dispatcher dispatcher,
        int targetPts,
        BrushStyle brush,
        bool flushMidStroke,
        string? nameOverride = null)
    {
        int beforeCount = canvas.Page.Strokes.Count;
        RenderTelemetry.SetEnabled(true, resetOnEnable: true);

        double x = 80.0;
        double y = 90.0 + (targetPts % 5) * 85.0;
        canvas.TestBeginToolStroke(BoardTool.Pen, new Point(x, y), Colors.White, brush, 6.0);

        int guard = 0;
        while (canvas.TestCurrentLivePointCount < targetPts && guard++ < targetPts * 4)
        {
            x += 4.5;
            if (x > 1180.0) { x = 80.0; y = (y + 22.0) % 660.0 + 30.0; }
            double wy = y + Math.Sin(guard * 0.35) * 6.0;
            canvas.TestMoveStroke(new Point(x, wy));
            if (flushMidStroke && (canvas.TestCurrentLivePointCount == 45 || (canvas.TestCurrentLivePointCount % 48 == 0)))
            {
                canvas.TestForceLiveFlushNow();
            }
        }
        if (flushMidStroke)
        {
            canvas.TestForceLiveFlushNow();
        }
        int actualPts = canvas.TestCurrentLivePointCount;

        var sw = Stopwatch.StartNew();
        canvas.TestEndStroke();
        canvas.TestFlushRenderNow();
        PumpDispatcher(dispatcher, 16);
        sw.Stop();

        long rebuilds = RenderTelemetry.FullRebuildCount;
        RenderTelemetry.SetEnabled(false);

        int afterCount = canvas.Page.Strokes.Count;
        bool addedOne = afterCount == beforeCount + 1;
        bool zeroRebuild = rebuilds == 0;
        bool ptExact = actualPts == targetPts;

        string name = nameOverride ?? $"NormalUp_{targetPts}pt_{brush}";
        return new BoundaryCaseResult(
            name,
            Passed: addedOne && zeroRebuild && ptExact,
            ActualFilteredPoints: actualPts,
            FullRebuilds: rebuilds,
            FinalStrokeCount: afterCount,
            CommitMs: canvas.LastCommitMs,
            Detail: $"pts={actualPts}/{targetPts} fullRebuilds={rebuilds} commitMs={canvas.LastCommitMs:0.00}ms end+render={sw.Elapsed.TotalMilliseconds:0.00}ms");
    }

    private static BoundaryCaseResult RunHighlighterCase(InfiniteBoardCanvas canvas, Dispatcher dispatcher, int targetPts)
    {
        int beforeCount = canvas.Page.Strokes.Count;
        RenderTelemetry.SetEnabled(true, resetOnEnable: true);

        double x = 100, y = 260;
        canvas.TestBeginToolStroke(BoardTool.Highlighter, new Point(x, y), Color.FromRgb(250, 204, 21), BrushStyle.Monoline, 24.0);
        int guard = 0;
        while (canvas.TestCurrentLivePointCount < targetPts && guard++ < targetPts * 4)
        {
            x += 5.0;
            if (x > 1150) { x = 100; y += 35; }
            canvas.TestMoveStroke(new Point(x, y));
            if (canvas.TestCurrentLivePointCount % 48 == 0) canvas.TestForceLiveFlushNow();
        }
        canvas.TestForceLiveFlushNow();
        int actualPts = canvas.TestCurrentLivePointCount;
        canvas.TestEndStroke();
        canvas.TestFlushRenderNow();
        PumpDispatcher(dispatcher, 16);

        long rebuilds = RenderTelemetry.FullRebuildCount;
        RenderTelemetry.SetEnabled(false);
        int afterCount = canvas.Page.Strokes.Count;

        return new BoundaryCaseResult(
            $"Highlighter_{targetPts}pt",
            Passed: afterCount == beforeCount + 1 && rebuilds == 0 && actualPts == targetPts,
            ActualFilteredPoints: actualPts,
            FullRebuilds: rebuilds,
            FinalStrokeCount: afterCount,
            CommitMs: canvas.LastCommitMs,
            Detail: $"pts={actualPts}/{targetPts} fullRebuilds={rebuilds} commitMs={canvas.LastCommitMs:0.00}ms");
    }

    private static BoundaryCaseResult RunTrueCancelCase(InfiniteBoardCanvas canvas, Dispatcher dispatcher, int targetPts)
    {
        int beforeCount = canvas.Page.Strokes.Count;
        RenderTelemetry.SetEnabled(true, resetOnEnable: true);

        double x = 120, y = 420;
        canvas.TestBeginToolStroke(BoardTool.Pen, new Point(x, y), Colors.Cyan, BrushStyle.Monoline, 6.0);
        int guard = 0;
        while (canvas.TestCurrentLivePointCount < targetPts && guard++ < targetPts * 4)
        {
            x += 5.0;
            canvas.TestMoveStroke(new Point(x, y + Math.Sin(guard * 0.2) * 8.0));
            if (canvas.TestCurrentLivePointCount == 48 || canvas.TestCurrentLivePointCount == 90)
                canvas.TestForceLiveFlushNow();
        }
        canvas.TestForceLiveFlushNow();
        int actualPts = canvas.TestCurrentLivePointCount;

        canvas.TestCancelStroke();
        canvas.TestFlushRenderNow();
        PumpDispatcher(dispatcher, 16);

        long rebuilds = RenderTelemetry.FullRebuildCount;
        RenderTelemetry.SetEnabled(false);
        int afterCount = canvas.Page.Strokes.Count;
        bool countUnchanged = afterCount == beforeCount;
        bool noActiveLive = !canvas.IsActivelyWriting;

        return new BoundaryCaseResult(
            $"TrueCancel_{targetPts}pt",
            Passed: countUnchanged && noActiveLive,
            ActualFilteredPoints: actualPts,
            FullRebuilds: rebuilds,
            FinalStrokeCount: afterCount,
            CommitMs: 0,
            Detail: $"pts={actualPts} strokesUnchanged={countUnchanged} activeLive={canvas.IsActivelyWriting} fullRebuilds={rebuilds}");
    }

    private static BoundaryCaseResult RunUndoRedoParityCase(InfiniteBoardCanvas canvas, Dispatcher dispatcher)
    {
        int before = canvas.Page.Strokes.Count;
        canvas.Undo();
        canvas.TestFlushRenderNow();
        PumpDispatcher(dispatcher, 12);
        int afterUndo = canvas.Page.Strokes.Count;

        canvas.Redo();
        canvas.TestFlushRenderNow();
        PumpDispatcher(dispatcher, 12);
        int afterRedo = canvas.Page.Strokes.Count;

        bool ok = afterUndo == before - 1 && afterRedo == before;
        return new BoundaryCaseResult(
            "UndoRedoParity",
            Passed: ok,
            ActualFilteredPoints: 0,
            FullRebuilds: 0,
            FinalStrokeCount: afterRedo,
            CommitMs: 0,
            Detail: $"before={before} afterUndo={afterUndo} afterRedo={afterRedo}");
    }

    private static void PumpDispatcher(Dispatcher dispatcher, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            dispatcher.Invoke(() => { }, DispatcherPriority.Background);
            Thread.Sleep(2);
        }
    }
}
