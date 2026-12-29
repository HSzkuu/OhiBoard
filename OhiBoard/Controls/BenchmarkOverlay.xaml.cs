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
        HeaderTitle.Text = "检测到新设备 · 性能实测向导";
        HeaderSub.Text = "使用 OhiBoard 真实算法实测打分，自动为您调优白板、展台与识纸性能";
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
        HeaderTitle.Text = "OhiBoard 硬件实测性能检测";
        HeaderSub.Text = "正在使用真实白板与展台算法评估本机综合性能";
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
        TxtProgressStage.Text = "正在初始化 OhiBoard 性能实测引擎...";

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

        TxtTotalScore.Text = rec.TotalScore.ToString();
        TxtRecTier.Text = rec.RecommendedTierLabel;
        TxtRecDesc.Text = rec.RecommendedTier switch
        {
            "Extreme" => "推荐：2592×1944 展台 · 4096px 显存缓存 · 超清缩放",
            "HighPerformance" => "推荐：2048×1536 展台 · 3584px 显存缓存 · 精细采样",
            "UltraLight" => "推荐：1280×960 展台 · 2048px 缓存 · 激进静止节能",
            _ => "推荐：1600×1200 展台 · 3072px 缓存 · 均衡静止节能"
        };

        TxtInkScore.Text = $"{rec.InkRenderScore} 分";
        BarInk.Value = Math.Min(1000, rec.InkRenderScore);
        TxtInkDetail.Text = $"500 笔 1080p 渲染：{rec.InkFrameMs:0.0} ms";

        TxtVideoScore.Text = $"{rec.VideoPipelineScore} 分";
        BarVideo.Value = Math.Min(1000, rec.VideoPipelineScore);
        TxtVideoDetail.Text = $"带宽 {rec.VideoBandwidthGbPerSec:0.0} GB/s · 移动检测 {rec.VideoMotionMs:0.00} ms";

        TxtPaperScore.Text = $"{rec.PaperVisionScore} 分";
        BarPaper.Value = Math.Min(1000, rec.PaperVisionScore);
        TxtPaperDetail.Text = $"单次完整识纸：{rec.PaperDetectMs:0.0} ms";

        TxtCpuScore.Text = $"{rec.CpuComputeScore} 分";
        BarCpu.Value = Math.Min(1000, rec.CpuComputeScore);
        TxtCpuDetail.Text = $"多核 + 500 笔压缩：{rec.OhibSaveMs:0.0} ms";
    }

    private void StartBenchmark_Click(object sender, RoutedEventArgs e)
    {
        _ = RunBenchmarkAsync();
    }

    private void ApplyRecommended_Click(object sender, RoutedEventArgs e)
    {
        if (_settings != null && _latestResult != null)
        {
            OhiBoardBenchmarkEngine.ApplyRecommendedSettings(_settings, _latestResult);
            _settings.Save();
            Visibility = Visibility.Collapsed;
            BenchmarkApplied?.Invoke();
            ToastMessage?.Invoke($"已应用实测推荐配置（{_latestResult.TotalScore} 分 · {_latestResult.RecommendedTierLabel}）");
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
            ToastMessage?.Invoke($"已保存本机性能检测结果（{_latestResult.TotalScore} 分）");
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
