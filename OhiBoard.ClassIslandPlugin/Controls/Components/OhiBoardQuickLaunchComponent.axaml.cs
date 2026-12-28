using Avalonia.Interactivity;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using OhiBoard.ClassIslandPlugin.Services;

namespace OhiBoard.ClassIslandPlugin.Controls.Components;

[ComponentInfo(
    "A7D9B41E-5C28-4F62-9A1D-3E8F6B204C51",
    "OhiBoard 白板与展台",
    "在 ClassIsland 顶栏一键打开 OhiBoard 无限白板或高拍展台。")]
public partial class OhiBoardQuickLaunchComponent : ComponentBase
{
    public OhiBoardQuickLaunchComponent()
    {
        InitializeComponent();
    }

    private void OpenBoard_Click(object? sender, RoutedEventArgs e)
    {
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: false);
    }

    private void OpenCamera_Click(object? sender, RoutedEventArgs e)
    {
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: true);
    }
}
