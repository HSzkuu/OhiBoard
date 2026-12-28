using ClassIsland.Core.Abstractions.Automation;
using ClassIsland.Core.Attributes;
using OhiBoard.ClassIslandPlugin.Services;

namespace OhiBoard.ClassIslandPlugin.Actions;

[ActionInfo("ohiboard.openWhiteboard", "打开 OhiBoard 白板", "\ue637", defaultGroupToMenu: "OhiBoard")]
public sealed class OpenOhiBoardWhiteboardAction : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: false);
    }
}

[ActionInfo("ohiboard.openCamera", "打开 OhiBoard 展台", "\ue36e", defaultGroupToMenu: "OhiBoard")]
public sealed class OpenOhiBoardCameraAction : ActionBase
{
    protected override async Task OnInvoke()
    {
        await base.OnInvoke();
        OhiBoardBridgeHelper.LaunchOhiBoard(openCamera: true);
    }
}
