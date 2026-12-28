using Avalonia.Interactivity;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using OhiBoard.ClassIslandPlugin.Services;

namespace OhiBoard.ClassIslandPlugin.Views.SettingsPages;

[SettingsPageInfo("hszkuu.ohiboard.settings", "OhiBoard 互联")]
public partial class OhiBoardSettingsPage : SettingsPageBase
{
    public OhiBoardSettingsPage()
    {
        InitializeComponent();
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var cfg = OhiBoardBridgeHelper.LoadConfig();
        ExePathBox.Text = cfg.CustomExePath;
        string? resolved = OhiBoardBridgeHelper.ResolveOhiBoardExePath();
        DetectedPathText.Text = string.IsNullOrEmpty(resolved)
            ? "状态：未自动检测到 OhiBoard，请先安装 OhiBoard 或手动填写路径。"
            : $"当前生效路径：{resolved}";
        if (BridgeStatusText != null)
        {
            BridgeStatusText.Text = OhiBoardLocalBridgeServer.IsListening
                ? $"运行中：ws://127.0.0.1:{OhiBoardLocalBridgeServer.ActivePort}/ws · http://127.0.0.1:{OhiBoardLocalBridgeServer.ActivePort}/api/status"
                : "状态：正在启动本地 WebSocket / HTTP 服务...";
        }
    }

    private void SavePath_Click(object? sender, RoutedEventArgs e)
    {
        var cfg = OhiBoardBridgeHelper.LoadConfig();
        cfg.CustomExePath = (ExePathBox.Text ?? "").Trim().Trim('"');
        OhiBoardBridgeHelper.SaveConfig(cfg);
        RefreshStatus();
    }

    private void TestBoard_Click(object? sender, RoutedEventArgs e)
    {
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: false);
    }

    private void TestCamera_Click(object? sender, RoutedEventArgs e)
    {
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: true);
    }
}
