using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Services;
using Microsoft.Extensions.Hosting;

namespace OhiBoard.ClassIslandPlugin.Services;

/// <summary>
/// Lightweight background monitor that notifies vanilla ClassIsland's IRulesetService
/// immediately whenever OhiBoard becomes visible, minimized, or closed.
/// Ensures the "ohiboard.isRunning" hide rule reacts reliably even without focus changes.
/// </summary>
public sealed class OhiBoardRuleMonitorService : BackgroundService
{
    private readonly IRulesetService _rulesetService;

    public OhiBoardRuleMonitorService(IRulesetService rulesetService)
    {
        _rulesetService = rulesetService;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        bool lastVisible = OhiBoardBridgeHelper.IsOhiBoardVisibleOnScreen();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(750, stoppingToken);
                bool nowVisible = OhiBoardBridgeHelper.IsOhiBoardVisibleOnScreen();
                if (nowVisible != lastVisible)
                {
                    lastVisible = nowVisible;
                    Dispatcher.UIThread.Post(() =>
                    {
                        try { _rulesetService.NotifyStatusChanged(); } catch { }
                    });
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(1500, stoppingToken); } catch { break; }
            }
        }
    }
}
