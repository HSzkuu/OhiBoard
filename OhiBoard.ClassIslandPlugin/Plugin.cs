using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OhiBoard.ClassIslandPlugin.Actions;
using OhiBoard.ClassIslandPlugin.Controls.Components;
using OhiBoard.ClassIslandPlugin.Services;
using OhiBoard.ClassIslandPlugin.Views.SettingsPages;

namespace OhiBoard.ClassIslandPlugin;

[PluginEntrance]
public class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        // 1. Register ClassIsland main-bar quick-launch component ("白板 / 展台")
        services.AddComponent<OhiBoardQuickLaunchComponent>();

        // 2. Register native automation actions ("打开 OhiBoard 白板" / "打开 OhiBoard 展台")
        services.AddAction<OpenOhiBoardWhiteboardAction>();
        services.AddAction<OpenOhiBoardCameraAction>();

        // 3. Register native ruleset rule ("OhiBoard 正在前台运行") + background status notifier for rock-solid auto-hide
        services.AddRule("ohiboard.isRunning", "OhiBoard 正在前台运行", "\ue637", _ =>
            OhiBoardBridgeHelper.IsOhiBoardVisibleOnScreen());
        services.AddHostedService<OhiBoardRuleMonitorService>();

        // 4. Start ultra-stable loopback WebSocket + HTTP bridge server (127.0.0.1:41952) for OhiBoard
        services.AddHostedService<OhiBoardLocalBridgeServer>();

        // 5. Register native ClassIsland settings page
        services.AddSettingsPage<OhiBoardSettingsPage>();
    }
}
