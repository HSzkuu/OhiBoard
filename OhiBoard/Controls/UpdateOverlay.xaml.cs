using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Controls;

public partial class UpdateOverlay : UserControl
{
    private AppSettings? _settings;
    private UpdateCheckResult? _checkResult;
    private CancellationTokenSource? _downloadCts;
    private bool _downloading;
    private bool _suppressMirrorSync;

    public event Action? RequestAppShutdownForUpdate;
    public event Action<string>? ToastMessage;
    public event Action? MirrorSettingChanged;

    public UpdateOverlay()
    {
        InitializeComponent();
    }

    public void ShowUpdate(AppSettings settings, UpdateCheckResult result)
    {
        _settings = settings;
        _checkResult = result;
        var edition = UpdateService.DetectCurrentEdition();

        TxtTitle.Text = $"发现 OhiBoard v{result.LatestVersion} 新版本";
        string pubDate = string.IsNullOrWhiteSpace(result.Manifest?.PublishedAt) ? "" : $" · 发布于 {result.Manifest!.PublishedAt[..Math.Min(10, result.Manifest.PublishedAt.Length)]}";
        TxtSub.Text = $"来源：{result.SourceMirrorName}{pubDate}（支持国内镜像加速与 SHA-256 校验）";
        TxtCurVer.Text = $"当前 v{result.CurrentVersion}";
        TxtNewVer.Text = $"最新 v{result.LatestVersion}";
        TxtEdition.Text = UpdateService.GetEditionDisplayName(edition);

        var asset = result.TargetAsset;
        TxtAssetSize.Text = asset is { SizeBytes: > 0 }
            ? $"{asset.FileName} · {asset.SizeBytes / (1024.0 * 1024.0):0.1} MB"
            : (asset?.FileName ?? "");

        string notes = string.IsNullOrWhiteSpace(result.Manifest?.Notes)
            ? "• 性能优化与体验改进\n• 建议更新以获得更流畅的书写与展台体验"
            : result.Manifest!.Notes.Trim();
        TxtReleaseNotes.Text = notes;

        _suppressMirrorSync = true;
        SelectMirrorTag(settings.UpdateMirrorId);
        _suppressMirrorSync = false;

        ProgressPanel.Visibility = Visibility.Collapsed;
        TxtError.Visibility = Visibility.Collapsed;
        DownloadBar.Value = 0;
        BtnDownload.IsEnabled = asset != null;
        BtnDownload.Content = "立即下载并更新";
        BtnLater.Content = "稍后提醒";
        BtnSkip.Visibility = Visibility.Visible;
        BtnCloseTop.IsEnabled = true;
        CmbModalMirror.IsEnabled = true;

        Visibility = Visibility.Visible;
    }

    private void SelectMirrorTag(string? tag)
    {
        for (int i = 0; i < CmbModalMirror.Items.Count; i++)
        {
            if (CmbModalMirror.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                CmbModalMirror.SelectedIndex = i;
                return;
            }
        }
        CmbModalMirror.SelectedIndex = 0;
    }

    private void MirrorCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressMirrorSync || _settings == null) return;
        if (CmbModalMirror.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            _settings.UpdateMirrorId = tag;
            _settings.SaveDebounced();
            MirrorSettingChanged?.Invoke();
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading || _settings == null || _checkResult?.TargetAsset == null) return;
        _downloading = true;
        _downloadCts = new CancellationTokenSource();

        TxtError.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadBar.Value = 0;
        DownloadBar.IsIndeterminate = true;
        TxtDownloadStage.Text = "正在选择最优国内镜像...";
        TxtDownloadStats.Text = "";
        BtnDownload.IsEnabled = false;
        BtnSkip.Visibility = Visibility.Collapsed;
        BtnLater.Content = "取消下载";
        BtnCloseTop.IsEnabled = false;
        CmbModalMirror.IsEnabled = false;

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            TxtDownloadStage.Text = p.StageText;
            if (p.TotalBytes > 0)
            {
                DownloadBar.IsIndeterminate = false;
                double pct = Math.Clamp(100.0 * p.BytesReceived / p.TotalBytes, 0, 100);
                DownloadBar.Value = pct;
                string speedStr = p.BytesPerSecond >= 1024 * 1024
                    ? $"{p.BytesPerSecond / (1024.0 * 1024.0):0.1} MB/s"
                    : (p.BytesPerSecond >= 1024 ? $"{p.BytesPerSecond / 1024.0:0} KB/s" : "");
                TxtDownloadStats.Text = $"{p.BytesReceived / (1024.0 * 1024.0):0.1} / {p.TotalBytes / (1024.0 * 1024.0):0.1} MB" +
                                        (string.IsNullOrEmpty(speedStr) ? "" : $" · {speedStr}");
            }
            else
            {
                DownloadBar.IsIndeterminate = true;
                TxtDownloadStats.Text = p.BytesReceived > 0 ? $"{p.BytesReceived / (1024.0 * 1024.0):0.1} MB" : "";
            }
        });

        try
        {
            var (ok, localPath, usedMirror, err) = await UpdateService.DownloadUpdateAsync(
                _checkResult.TargetAsset, _settings, progress, _downloadCts.Token);

            if (ok && !string.IsNullOrEmpty(localPath))
            {
                DownloadBar.IsIndeterminate = false;
                DownloadBar.Value = 100;
                TxtDownloadStage.Text = $"已通过 {usedMirror} 下载并校验完成，正在启动更新...";

                var edition = UpdateService.DetectCurrentEdition();
                if (UpdateService.LaunchUpdateHandoff(localPath, edition, out string? launchErr))
                {
                    ToastMessage?.Invoke("正在应用新版本，OhiBoard 将自动重启...");
                    await Task.Delay(500);
                    RequestAppShutdownForUpdate?.Invoke();
                    return;
                }
                else
                {
                    ShowError("启动更新失败：" + launchErr);
                }
            }
            else
            {
                ShowError(err ?? "下载失败，请尝试切换其他国内镜像线路或浏览器手动下载");
            }
        }
        catch (Exception ex)
        {
            ShowError("更新过程异常：" + ex.Message);
        }
        finally
        {
            _downloading = false;
            _downloadCts?.Dispose();
            _downloadCts = null;
            DownloadBar.IsIndeterminate = false;
            BtnDownload.IsEnabled = true;
            BtnDownload.Content = "重试下载";
            BtnLater.Content = "关闭";
            BtnSkip.Visibility = Visibility.Visible;
            BtnCloseTop.IsEnabled = true;
            CmbModalMirror.IsEnabled = true;
        }
    }

    private void ShowError(string msg)
    {
        TxtError.Text = msg;
        TxtError.Visibility = Visibility.Visible;
        TxtDownloadStage.Text = "下载未完成";
    }

    private void Later_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading)
        {
            _downloadCts?.Cancel();
            return;
        }
        Visibility = Visibility.Collapsed;
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (_settings != null && _checkResult != null)
        {
            _settings.SkippedUpdateVersion = _checkResult.LatestVersion;
            _settings.Save();
            ToastMessage?.Invoke($"已跳过 v{_checkResult.LatestVersion}，后续有更新的版本时仍会提醒");
        }
        Visibility = Visibility.Collapsed;
    }

    private void OpenReleasePage_Click(object sender, RoutedEventArgs e)
    {
        string url = string.IsNullOrWhiteSpace(_checkResult?.Manifest?.ReleasePageUrl)
            ? UpdateService.RepoReleasesUrl
            : _checkResult!.Manifest!.ReleasePageUrl;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_downloading) return;
        Visibility = Visibility.Collapsed;
    }
}
