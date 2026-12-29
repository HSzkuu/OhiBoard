using System.Windows;
using System.Windows.Controls;
using OhiBoard.Hardware;
using OhiBoard.Models;

namespace OhiBoard.Controls;

public partial class BenchmarkOverlay : UserControl
{
    private AppSettings? _settings;
    private BenchmarkResultRecord? _latestResult;
    private bool _running;

    public event Action? BenchmarkApplied;
    public event Action<string>? ToastMessage;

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
