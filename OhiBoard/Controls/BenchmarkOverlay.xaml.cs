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
    private AppSettings? _settings;
    private BenchmarkResultRecord? _latestResult;
    private ClassroomStressReport? _latestStressReport;
    private bool _running;

    public event Action? BenchmarkApplied;
    public event Action<string>? ToastMessage;
    public event Action<ClassroomStressMode>? RunRealForegroundStressRequested;

    public BenchmarkOverlay()
    {
        InitializeComponent();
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

    public void OpenWithStressReport(AppSettings settings, ClassroomStressReport report)
    {
        _settings = settings;
        _latestStressReport = report;
        TxtHwSummary.Text = SystemPerformanceProfiler.Current.DetailedSummaryText;
        HeaderTitle.Text = report.Mode == ClassroomStressMode.Full ? "真实课堂完整压测报告" : "真实课堂短压测报告";
        HeaderSub.Text = "基于真实白板、展台与文件库前台实机运行";
        CloseTopBtn.IsEnabled = true;
        Visibility = Visibility.Visible;
        ShowStressReport(report);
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
            _running = false;
            CloseTopBtn.IsEnabled = true;
        }
    }

    private void ShowResult(BenchmarkResultRecord rec)
    {
        RunningPanel.Visibility = Visibility.Collapsed;
        PromptPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Collapsed;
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

    private void StartShortStress_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        Visibility = Visibility.Collapsed;
        RunRealForegroundStressRequested?.Invoke(ClassroomStressMode.Short);
    }

    private void StartFullStress_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        Visibility = Visibility.Collapsed;
        RunRealForegroundStressRequested?.Invoke(ClassroomStressMode.Full);
    }

    private void ShowStressReport(ClassroomStressReport report)
    {
        RunningPanel.Visibility = Visibility.Collapsed;
        ResultPanel.Visibility = Visibility.Collapsed;
        PromptPanel.Visibility = Visibility.Collapsed;
        StressResultPanel.Visibility = Visibility.Visible;

        bool allPass = report.PassedCount == report.TotalCount;
        string scoreSuffix = report.OverallScore > 0 ? $" · 综合实机跑分 {report.OverallScore} 分" : "";
        TxtStressBannerTitle.Text = (report.Mode == ClassroomStressMode.Full ? "极限全面实机跑分完成" : "标准实机高压压测完成") + scoreSuffix;
        TxtStressBannerSub.Text = string.IsNullOrWhiteSpace(report.SummaryHeadline)
            ? $"总耗时 {report.TotalDurationSec:0.0}s · 报告：data\\logs\\{Path.GetFileName(report.ReportFilePath)}"
            : $"{report.SummaryHeadline} · 耗时 {report.TotalDurationSec:0.0}s";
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

            if (s.Telemetry is { } tel)
            {
                string fpsPart = tel.FrameCount > 0
                    ? $"帧率 {tel.AvgFps:0} FPS（1% Low {tel.Low1Fps:0} · P95 {tel.FrameP95Ms:0.0}ms · Max {tel.FrameMaxMs:0.0}ms）"
                    : "后台核心算法";
                string resPart = $"内存 {tel.MemAfterMb:0}MB ({tel.MemAfterMb - tel.MemBeforeMb:+0.0;-0.0}) · 句柄 {tel.HandlesAfter - tel.HandlesBefore:+0;-0} · GC {tel.Gc0Delta}/{tel.Gc1Delta}/{tel.Gc2Delta}";
                stack.Children.Add(new TextBlock
                {
                    Text = $"{(tel.Score > 0 ? $"[{tel.Score}分] " : "")}{fpsPart} · {resPart}",
                    Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                    FontSize = 9.5,
                    Margin = new Thickness(0, 2, 0, 0),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            row.Child = stack;
            StressRowsHost.Children.Add(row);
        }
    }

    private void BackToScore_Click(object sender, RoutedEventArgs e)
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

    private void RevealStressReport_Click(object sender, RoutedEventArgs e)
    {
        if (_latestStressReport == null || !File.Exists(_latestStressReport.ReportFilePath)) return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{_latestStressReport.ReportFilePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ToastMessage?.Invoke("打开报告目录失败: " + ex.Message);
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
