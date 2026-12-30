using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class BenchmarkOverlay : UserControl
{
    private sealed class LiveVisualCanvasHost : FrameworkElement
    {
        private readonly DrawingVisual _visual = new();
        public DrawingVisual Visual => _visual;

        public LiveVisualCanvasHost()
        {
            AddVisualChild(_visual);
            IsHitTestVisible = false;
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => _visual;
    }

    private static readonly SolidColorBrush BgBoardBrush = MakeBrush(Color.FromRgb(27, 67, 50));
    private static readonly SolidColorBrush BgCamBrush = MakeBrush(Color.FromRgb(15, 23, 42));
    private static readonly SolidColorBrush PaperBrush = MakeBrush(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush TextLineBrush = MakeBrush(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush PalmFillBrush = MakeBrush(Color.FromArgb(65, 59, 130, 246));
    private static readonly SolidColorBrush CardFillBrush = MakeBrush(Color.FromRgb(30, 41, 59));
    private static readonly SolidColorBrush CardReadyBrush = MakeBrush(Color.FromRgb(16, 185, 129));
    private static readonly SolidColorBrush SavePillBrush = MakeBrush(Color.FromArgb(210, 5, 150, 105));
    private static readonly Pen GridPen = MakePen(Color.FromArgb(26, 255, 255, 255), 1.0);
    private static readonly Pen PalmRingPen = MakePen(Color.FromArgb(230, 96, 165, 250), 2.2);
    private static readonly Pen RedInkPen = MakePen(Color.FromRgb(239, 68, 68), 3.0);
    private static readonly Pen[] DemoInkPens =
    [
        MakePen(Color.FromRgb(255, 255, 255), 2.8),
        MakePen(Color.FromRgb(250, 204, 21), 2.8),
        MakePen(Color.FromRgb(96, 165, 250), 2.8),
        MakePen(Color.FromRgb(52, 211, 153), 2.8),
        MakePen(Color.FromRgb(248, 113, 113), 2.8)
    ];

    private static SolidColorBrush MakeBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Pen MakePen(Color c, double w)
    {
        var p = new Pen(MakeBrush(c), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        p.Freeze();
        return p;
    }

    private AppSettings? _settings;
    private BenchmarkResultRecord? _latestResult;
    private ClassroomStressReport? _latestStressReport;
    private CancellationTokenSource? _runCts;
    private bool _running;

    // Live foreground visual stress state (runs at native 30–240Hz+ VSync while stress suite runs!)
    private readonly LiveVisualCanvasHost _liveHost = new();
    private IDisposable? _liveBoostLease;
    private bool _liveStageRunning;
    private int _liveStepIndex = 1;
    private long _liveStartTicks;
    private long _liveFpsWinTicks;
    private long _liveLastFrameTicks;
    private int _liveWinFrames;
    private TimeSpan _liveLastRt = TimeSpan.MinValue;
    private readonly List<double> _liveFrameDeltas = new(2048);

    public event Action? BenchmarkApplied;
    public event Action<string>? ToastMessage;

    public BenchmarkOverlay()
    {
        InitializeComponent();
        LiveVisualHostContainer.Child = _liveHost;
    }

    public void OpenNewDevicePrompt(AppSettings settings)
    {
        _settings = settings;
        _latestResult = null;
        TxtHwSummary.Text = SystemPerformanceProfiler.Current.DetailedSummaryText;
        HeaderTitle.Text = "新设备性能检测";
        HeaderSub.Text = "6 项实测评分 · 自动匹配最佳档位";
        PromptPanel.Visibility = Visibility.Visible;
        RunningPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Collapsed;
        CloseTopBtn.IsEnabled = true;
        Visibility = Visibility.Visible;
    }

    public void OpenAndRunImmediately(AppSettings settings)
    {
        _settings = settings;
        _latestResult = null;
        TxtHwSummary.Text = SystemPerformanceProfiler.Current.DetailedSummaryText;
        HeaderTitle.Text = "设备性能检测";
        HeaderSub.Text = "6 项实测评分 · 自动匹配最佳档位";
        Visibility = Visibility.Visible;
        _ = RunBenchmarkAsync();
    }

    private async Task RunBenchmarkAsync()
    {
        if (_running) return;
        _running = true;
        CloseTopBtn.IsEnabled = false;
        PromptPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Collapsed;
        RunningPanel.Visibility = Visibility.Visible;
        BtnCancelRun.Visibility = Visibility.Collapsed;
        StartLiveVisualStage(stepIndex: 1, tag: "前台实时渲染验证");
        BenchProgressBar.Value = 4;
        TxtProgressPct.Text = "4%";
        TxtProgressStage.Text = "准备检测...";

        try
        {
            var rec = await OhiBoardBenchmarkEngine.RunAsync(p =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    TxtProgressStage.Text = p.StageTitle;
                    BenchProgressBar.Value = p.Percent;
                    TxtProgressPct.Text = $"{p.Percent:0}%";
                });
            });

            _latestResult = rec;
            if (_settings != null)
            {
                _settings.LastBenchmarkedHardwareId = rec.HardwareId;
                _settings.LastBenchmarkResult = rec;
                _settings.Save();
            }

            ShowResult(rec);
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("性能检测异常: " + ex.Message);
            Visibility = Visibility.Collapsed;
        }
        finally
        {
            StopLiveVisualStage();
            _running = false;
            CloseTopBtn.IsEnabled = true;
        }
    }

    private void ShowResult(BenchmarkResultRecord rec)
    {
        RunningPanel.Visibility = Visibility.Collapsed;
        PromptPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Visible;

        var prof = SystemPerformanceProfiler.Current;
        bool isHighRes = prof.Display.PhysicalHeight >= 1400;
        bool isLowRes = prof.Display.PhysicalHeight <= 900;

        TxtTotalScore.Text = rec.TotalScore.ToString();
        TxtRecTier.Text = rec.RecommendedTierLabel;
        TxtRecDesc.Text = rec.RecommendedTier switch
        {
            "Extreme" => $"推荐：{(isHighRes ? "2592×1944" : "2048×1536")} 展台 · {(isHighRes ? "4096" : "3584")}px 缓存",
            "HighPerformance" => $"推荐：{(isLowRes ? "1600×1200" : "2048×1536")} 展台 · {(isHighRes ? "3584" : "3072")}px 缓存",
            "UltraLight" => $"推荐：1280×960 展台 · {(isLowRes ? "1600" : "2048")}px 缓存",
            _ => $"推荐：{(isLowRes ? "1280×960" : "1600×1200")} 展台 · {(isHighRes ? "3072" : "2560")}px 缓存"
        };

        TxtLiveInkScore.Text = $"{rec.LiveInkScore} 分";
        BarLiveInk.Value = Math.Min(1000, rec.LiveInkScore);
        TxtLiveInkDetail.Text = $"单笔构图 {rec.LiveStrokeMs:0.00} ms · 活笔实时响应";

        TxtVectorScore.Text = $"{rec.VectorEngineScore} 分";
        BarVector.Value = Math.Min(1000, rec.VectorEngineScore);
        TxtVectorDetail.Text = $"500笔建图 {rec.VectorBuildMs:0.0} ms · 擦除 {rec.EraserSweepMs:0.00} ms";

        TxtGpuScore.Text = $"{rec.GpuRenderScore} 分";
        BarGpu.Value = Math.Min(1000, rec.GpuRenderScore);
        string tierTag = rec.GpuRenderTier >= 2 ? "硬件加速" : (rec.GpuRenderTier == 1 ? "部分加速" : "软件渲染");
        TxtGpuDetail.Text = rec.GpuD2D500StrokeMs > 0
            ? $"GPU 500笔 {rec.GpuD2D500StrokeMs:0.0} ms · {rec.GpuCompositingFps:0} FPS"
            : $"{tierTag} · {rec.GpuCompositingFps:0} FPS ({rec.GpuFrameMs:0.0} ms)";

        TxtVideoScore.Text = $"{rec.VideoPipelineScore} 分";
        BarVideo.Value = Math.Min(1000, rec.VideoPipelineScore);
        TxtVideoDetail.Text = $"带宽 {rec.VideoBandwidthGbPerSec:0.0} GB/s · 移动 {rec.VideoMotionMs:0.00} ms · 对焦 {rec.VideoFocusMs:0.0} ms";

        TxtPaperScore.Text = $"{rec.PaperVisionScore} 分";
        BarPaper.Value = Math.Min(1000, rec.PaperVisionScore);
        TxtPaperDetail.Text = $"单次识纸 {rec.PaperDetectMs:0.0} ms";

        TxtCpuScore.Text = $"{rec.CpuComputeScore} 分";
        BarCpu.Value = Math.Min(1000, rec.CpuComputeScore);
        TxtCpuDetail.Text = $"多核 {rec.MultiCoreMs:0.0} ms · 打包 {rec.OhibSaveMs:0.0} ms";
    }

    private void StartBenchmark_Click(object sender, RoutedEventArgs e) => _ = RunBenchmarkAsync();
    private void StartShortStress_Click(object sender, RoutedEventArgs e) => _ = RunStressSuiteAsync(ClassroomStressMode.Short);
    private void StartFullStress_Click(object sender, RoutedEventArgs e) => _ = RunStressSuiteAsync(ClassroomStressMode.Full);

    private void CancelStress_Click(object sender, RoutedEventArgs e)
    {
        try { _runCts?.Cancel(); } catch { }
        TxtProgressStage.Text = "正在取消并清理临时文件...";
    }

    private async Task RunStressSuiteAsync(ClassroomStressMode mode)
    {
        if (_running) return;
        _running = true;
        CloseTopBtn.IsEnabled = false;
        PromptPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Collapsed;
        RunningPanel.Visibility = Visibility.Visible;
        BtnCancelRun.Visibility = Visibility.Visible;
        HeaderTitle.Text = mode == ClassroomStressMode.Full ? "真实课堂完整压测" : "真实课堂短压测";
        HeaderSub.Text = mode == ClassroomStressMode.Full
            ? "7 项极限课堂耐力场景 · 约 1–2 分钟（可随时取消）"
            : "7 项真实课堂压力场景 · 约 15 秒";
        BenchProgressBar.Value = 3;
        TxtProgressPct.Text = "3%";
        TxtProgressStage.Text = "准备课堂压力测试...";

        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        var ct = _runCts.Token;
        StartLiveVisualStage(stepIndex: 1, tag: "1/7 连续书写耐力 · 实时渲染");

        try
        {
            var report = await OhiBoardStressTestEngine.RunAsync(mode, p =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    TxtProgressStage.Text = p.StageTitle;
                    BenchProgressBar.Value = p.Percent;
                    TxtProgressPct.Text = $"{p.Percent:0}%";
                    _liveStepIndex = p.StepIndex;
                    TxtLiveStageTag.Text = p.StepIndex switch
                    {
                        1 => "1/7 连续书写耐力 · 实时多色笔迹",
                        2 => "2/7 5,000 笔满屏 · 实时平移缩放",
                        3 => "3/7 满屏手掌擦除 · 扫掠切割演示",
                        4 => "4/7 书写中异步自动保存 · 零卡顿验证",
                        5 => "5/7 4K 展台并发批注 · 纸张旋转叠加",
                        6 => "6/7 500 份板书文件库 · 渐进水合",
                        _ => "7/7 连续切换展台 · GPU 过渡动画"
                    };
                });
            }, ct);

            _latestStressReport = report;
            ShowStressReport(report);
        }
        catch (OperationCanceledException)
        {
            ToastMessage?.Invoke("已取消课堂压测");
            BackToScoreOrClose();
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("课堂压测异常: " + ex.Message);
            BackToScoreOrClose();
        }
        finally
        {
            StopLiveVisualStage();
            _running = false;
            CloseTopBtn.IsEnabled = true;
            BtnCancelRun.Visibility = Visibility.Collapsed;
            _runCts?.Dispose();
            _runCts = null;
        }
    }

    private void StartLiveVisualStage(int stepIndex, string tag)
    {
        StopLiveVisualStage();
        _liveStepIndex = stepIndex;
        _liveStartTicks = Stopwatch.GetTimestamp();
        _liveFpsWinTicks = _liveStartTicks;
        _liveLastFrameTicks = _liveStartTicks;
        _liveWinFrames = 0;
        _liveLastRt = TimeSpan.MinValue;
        _liveFrameDeltas.Clear();
        TxtLiveStageTag.Text = tag;
        TxtLiveStageFps.Text = $"-- FPS/{SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz}Hz";
        LiveStressStageBorder.Visibility = Visibility.Visible;
        _liveBoostLease = HighResFramePacer.AcquireBoost();
        _liveStageRunning = true;
        CompositionTarget.Rendering += OnLiveVisualStageRendering;
    }

    private void StopLiveVisualStage()
    {
        if (_liveStageRunning)
        {
            _liveStageRunning = false;
            CompositionTarget.Rendering -= OnLiveVisualStageRendering;
        }
        try { _liveBoostLease?.Dispose(); } catch { }
        _liveBoostLease = null;
        LiveStressStageBorder.Visibility = Visibility.Collapsed;
    }

    private void OnLiveVisualStageRendering(object? sender, EventArgs e)
    {
        if (!_liveStageRunning) return;
        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _liveLastRt) return;
            _liveLastRt = rea.RenderingTime;
        }

        long now = Stopwatch.GetTimestamp();
        double dtMs = (now - _liveLastFrameTicks) * 1000.0 / Stopwatch.Frequency;
        _liveLastFrameTicks = now;
        if (dtMs > 0.1 && dtMs < 500.0 && _liveFrameDeltas.Count < 4096)
        {
            _liveFrameDeltas.Add(dtMs);
        }

        _liveWinFrames++;
        double winSec = (now - _liveFpsWinTicks) / (double)Stopwatch.Frequency;
        if (winSec >= 0.25)
        {
            double fps = _liveWinFrames / winSec;
            double avgMs = fps > 0.1 ? 1000.0 / fps : 0;
            int hz = SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz;
            TxtLiveStageFps.Text = $"{fps:0} FPS/{hz}Hz · {avgMs:0.0}ms";
            _liveWinFrames = 0;
            _liveFpsWinTicks = now;
        }

        double t = (now - _liveStartTicks) / (double)Stopwatch.Frequency;
        double w = Math.Max(300, LiveStressStageBorder.ActualWidth);
        double h = Math.Max(140, LiveStressStageBorder.ActualHeight);

        using DrawingContext dc = _liveHost.Visual.RenderOpen();
        RenderLiveStageFrame(dc, w, h, t, _liveStepIndex);
    }

    private static void RenderLiveStageFrame(DrawingContext dc, double w, double h, double t, int step)
    {
        // Background + subtle coordinate grid
        dc.DrawRectangle(step == 5 || step == 6 ? BgCamBrush : BgBoardBrush, null, new Rect(0, 0, w, h));
        double gridOffset = (t * 36.0) % 28.0;
        for (double x = gridOffset; x < w; x += 28.0) dc.DrawLine(GridPen, new Point(x, 0), new Point(x, h));
        for (double y = 28.0; y < h; y += 28.0) dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));

        switch (step)
        {
            case 1:
            case 2:
            case 4:
            {
                // Live multi-color strokes + smooth zoom/pan breathing (plus async save indicator on step 4)
                double zoom = step == 2 ? (1.0 + 0.14 * Math.Sin(t * 2.8)) : 1.0;
                double panX = step == 2 ? Math.Sin(t * 1.9) * 26.0 : 0.0;
                dc.PushTransform(new TranslateTransform(w * 0.5 + panX, h * 0.5));
                dc.PushTransform(new ScaleTransform(zoom, zoom));
                dc.PushTransform(new TranslateTransform(-w * 0.5, -h * 0.5));

                for (int s = 0; s < 5; s++)
                {
                    var pen = DemoInkPens[s];
                    double phase = t * (2.6 + s * 0.35) + s * 1.1;
                    double baseY = 44.0 + s * 28.0;
                    int segs = 36;
                    Point prev = new Point(24, baseY + Math.Sin(phase) * 12.0);
                    for (int k = 1; k <= segs; k++)
                    {
                        double u = k / (double)segs;
                        double px = 24.0 + u * (w - 48.0);
                        double py = baseY + Math.Sin(phase + u * 7.5) * 13.0 + Math.Cos(phase * 0.7 + u * 4.0) * 5.0;
                        var cur = new Point(px, py);
                        dc.DrawLine(pen, prev, cur);
                        prev = cur;
                    }
                }
                dc.Pop(); dc.Pop(); dc.Pop();

                if (step == 4)
                {
                    double pulse = 0.75 + 0.25 * Math.Sin(t * 8.0);
                    dc.PushOpacity(pulse);
                    dc.DrawRoundedRectangle(SavePillBrush, null, new Rect(w - 128, h - 30, 118, 22), 11, 11);
                    dc.Pop();
                }
                break;
            }
            case 3:
            {
                // Live fast palm eraser sweeping across board strokes, slicing strokes in its path!
                double ex = 50.0 + (0.5 + 0.5 * Math.Sin(t * 4.2)) * (w - 100.0);
                double ey = 54.0 + (0.5 + 0.5 * Math.Cos(t * 3.1)) * (h - 92.0);
                double er = 26.0;
                double erSq = er * er;

                for (int row = 0; row < 5; row++)
                {
                    var pen = DemoInkPens[row];
                    double y0 = 46.0 + row * 27.0;
                    Point? prev = null;
                    for (int k = 0; k <= 44; k++)
                    {
                        double x = 22.0 + k * (w - 44.0) / 44.0;
                        double y = y0 + Math.Sin(k * 0.35 + row) * 7.0;
                        double dx = x - ex, dy = y - ey;
                        if (dx * dx + dy * dy <= erSq)
                        {
                            prev = null;
                            continue;
                        }
                        var pt = new Point(x, y);
                        if (prev.HasValue) dc.DrawLine(pen, prev.Value, pt);
                        prev = pt;
                    }
                }
                dc.DrawEllipse(PalmFillBrush, PalmRingPen, new Point(ex, ey), er, er);
                break;
            }
            case 5:
            {
                // Live 4K document camera paper rotating & scaling with real-time red teacher annotation ink!
                double ang = Math.Sin(t * 2.1) * 14.0;
                double sc = 0.96 + 0.08 * Math.Sin(t * 2.8);
                dc.PushTransform(new TranslateTransform(w * 0.5, h * 0.54));
                dc.PushTransform(new RotateTransform(ang));
                dc.PushTransform(new ScaleTransform(sc, sc));
                var paperRect = new Rect(-95, -62, 190, 124);
                dc.DrawRoundedRectangle(PaperBrush, null, paperRect, 4, 4);
                for (int ln = 0; ln < 5; ln++)
                {
                    double ly = -44 + ln * 21;
                    dc.DrawRectangle(TextLineBrush, null, new Rect(-76, ly, 120 + (ln % 2) * 30, 5));
                }
                // Live red teacher annotation stroke over the paper
                double prog = (t * 0.9) % 1.0;
                int redPts = Math.Max(2, (int)(prog * 24));
                Point pPrev = new Point(-65, -20);
                for (int k = 1; k < redPts; k++)
                {
                    double u = k / 24.0;
                    var pCur = new Point(-65 + u * 135.0, -20 + Math.Sin(u * 10.0) * 18.0 + u * 42.0);
                    dc.DrawLine(RedInkPen, pPrev, pCur);
                    pPrev = pCur;
                }
                dc.Pop(); dc.Pop(); dc.Pop();
                break;
            }
            case 6:
            {
                // Live 500-file library progressive waterfall grid
                int cols = 8, rows = 3;
                double cw = (w - 48) / cols - 6;
                double ch = (h - 54) / rows - 6;
                int lit = (int)((t * 26.0) % (cols * rows + 4));
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < cols; c++)
                    {
                        int idx = r * cols + c;
                        double x = 24 + c * (cw + 6);
                        double y = 36 + r * (ch + 6);
                        dc.DrawRoundedRectangle(CardFillBrush, null, new Rect(x, y, cw, ch), 5, 5);
                        if (idx <= lit)
                        {
                            dc.DrawRoundedRectangle(CardReadyBrush, null, new Rect(x + 4, y + 4, cw - 8, ch * 0.55), 3, 3);
                        }
                    }
                }
                break;
            }
            default:
            {
                // Live 100x Camera Stage slide-in / slide-out transition
                double slide = 0.5 + 0.5 * Math.Sin(t * 9.0);
                double camX = (1.0 - slide) * w;
                dc.DrawRectangle(BgCamBrush, null, new Rect(camX, 0, w, h));
                dc.DrawLine(PalmRingPen, new Point(camX, 0), new Point(camX, h));
                break;
            }
        }
    }

    private void ShowStressReport(ClassroomStressReport report)
    {
        RunningPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        PromptPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Visible;

        bool allPass = report.PassedCount == report.TotalCount;
        TxtStressBannerTitle.Text = report.Mode == ClassroomStressMode.Full ? "完整课堂压测完成" : "短时间课堂压测完成";
        TxtStressBannerSub.Text = $"总耗时 {report.TotalDurationSec:0.0}s · 报告已导出至 data\\logs\\{Path.GetFileName(report.ReportFilePath)}";
        TxtStressPassCount.Text = $"{report.PassedCount} / {report.TotalCount} 通过";
        StressPassBadge.Background = new SolidColorBrush(allPass ? Color.FromRgb(5, 150, 105) : Color.FromRgb(217, 119, 6));

        StressRowsHost.Children.Clear();
        foreach (var s in report.Scenarios)
        {
            var row = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(248, 250, 252)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 6)
            };

            var stack = new StackPanel();
            var top = new Grid();
            top.Children.Add(new TextBlock
            {
                Text = $"{s.Index}. {s.Name}",
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });

            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            right.Children.Add(new TextBlock
            {
                Text = s.SummaryMetric,
                Foreground = new SolidColorBrush(s.Passed ? Color.FromRgb(5, 150, 105) : Color.FromRgb(180, 83, 9)),
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            right.Children.Add(new Border
            {
                Background = new SolidColorBrush(s.Passed ? Color.FromRgb(220, 252, 231) : Color.FromRgb(254, 243, 199)),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 1, 6, 1),
                Child = new TextBlock
                {
                    Text = s.Passed ? "PASS" : "WARN",
                    Foreground = new SolidColorBrush(s.Passed ? Color.FromRgb(21, 128, 61) : Color.FromRgb(180, 83, 9)),
                    FontSize = 9.5,
                    FontWeight = FontWeights.Bold
                }
            });
            top.Children.Add(right);
            stack.Children.Add(top);

            stack.Children.Add(new TextBlock
            {
                Text = $"{s.DetailText}（{s.DurationSec:0.0}s）",
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                FontSize = 10,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });

            row.Child = stack;
            StressRowsHost.Children.Add(row);
        }
    }

    private void BackToScore_Click(object sender, RoutedEventArgs e) => BackToScoreOrClose();

    private void BackToScoreOrClose()
    {
        HeaderTitle.Text = "设备性能检测";
        HeaderSub.Text = "6 项实测评分 · 自动匹配最佳档位";
        StressResultPanel.Visibility = Visibility.Collapsed;
        RunningPanel.Visibility = Visibility.Collapsed;
        if (_latestResult != null) ResultPanel.Visibility = Visibility.Visible;
        else Visibility = Visibility.Collapsed;
    }

    private void OpenStressReport_Click(object sender, RoutedEventArgs e)
    {
        if (_latestStressReport == null || !File.Exists(_latestStressReport.ReportFilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _latestStressReport.ReportFilePath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("打开压测报告失败: " + ex.Message);
        }
    }

    private void ApplyRecommended_Click(object sender, RoutedEventArgs e)
    {
        if (_settings != null && _latestResult != null)
        {
            OhiBoardBenchmarkEngine.ApplyRecommendedSettings(_settings, _latestResult);
            _settings.Save();
            Visibility = Visibility.Collapsed;
            BenchmarkApplied?.Invoke();
            ToastMessage?.Invoke($"已应用推荐配置（{_latestResult.TotalScore} 分 · {_latestResult.RecommendedTierLabel}）");
        }
        else
        {
            Visibility = Visibility.Collapsed;
        }
    }

    private void SaveScoreOnly_Click(object sender, RoutedEventArgs e)
    {
        Visibility = Visibility.Collapsed;
        BenchmarkApplied?.Invoke();
        if (_latestResult != null)
            ToastMessage?.Invoke($"已保存检测分数（{_latestResult.TotalScore} 分）");
    }

    private void DontAskAgain_Click(object sender, RoutedEventArgs e)
    {
        if (_settings != null)
        {
            _settings.LastBenchmarkedHardwareId = OhiBoardBenchmarkEngine.ComputeHardwareId();
            _settings.SuppressNewDeviceBenchmarkPrompt = true;
            _settings.Save();
        }
        Visibility = Visibility.Collapsed;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        Visibility = Visibility.Collapsed;
    }
}
