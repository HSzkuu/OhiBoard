using System.Windows;
using System.Windows.Media.Imaging;

namespace OhiBoard.Plugins;

/// <summary>
/// Entry point interface implemented by every OhiBoard plugin.
/// Reference OhiBoard.dll (with Private=false / ExcludeAssets=runtime) in your .NET 10 WPF class library,
/// implement IOhiBoardPlugin, and drop the compiled DLL (or folder with plugin.json) into OhiBoard's plugins\ directory.
/// </summary>
public interface IOhiBoardPlugin
{
    /// <summary>Globally unique reverse-DNS plugin identifier, e.g. "com.example.quick-stamp".</summary>
    string Id { get; }

    /// <summary>Human-readable plugin display name shown in Settings.</summary>
    string Name { get; }

    /// <summary>Semantic version string, e.g. "1.0.0".</summary>
    string Version { get; }

    /// <summary>Plugin author or organization.</summary>
    string Author { get; }

    /// <summary>Concise one-line description shown in the Plugin Manager.</summary>
    string Description { get; }

    /// <summary>Called on the UI thread when OhiBoard loads and activates this plugin.</summary>
    void OnLoad(IOhiBoardPluginContext context);

    /// <summary>Called on the UI thread when the plugin is disabled, reloaded, or OhiBoard exits.</summary>
    void OnUnload();
}

/// <summary>
/// Describes a tool tile registered by a plugin inside OhiBoard's "课堂百宝箱 (更多)" popover.
/// </summary>
public sealed class PluginToolRegistration
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "插件工具";
    public string Description { get; init; } = "";
    /// <summary>Any LucideIcon kind supported by OhiBoard (e.g. "Sparkles", "Pencil", "ImagePlus", "Timer", "LayoutGrid").</summary>
    public string IconKind { get; init; } = "Sparkles";
    /// <summary>Accent hex color for the icon (e.g. "#2563EB").</summary>
    public string AccentHex { get; init; } = "#2563EB";
    /// <summary>Soft pastel background hex for the icon badge (e.g. "#EFF6FF").</summary>
    public string BadgeBackgroundHex { get; init; } = "#EFF6FF";
    /// <summary>Callback invoked on the UI thread when the user taps this tool tile.</summary>
    public required Action OnClick { get; init; }
}

/// <summary>
/// Read-only snapshot of the current whiteboard state exposed to plugins.
/// </summary>
public sealed class PluginBoardInfo
{
    public int CurrentPageIndex { get; init; }
    public int PageCount { get; init; }
    public int CurrentPageStrokeCount { get; init; }
    public int CurrentPageImageCount { get; init; }
    public bool IsCameraVisible { get; init; }
}

/// <summary>
/// Optional plugin.json manifest placed alongside a plugin's DLL inside plugins\&lt;PluginFolder&gt;\.
/// </summary>
public sealed class PluginManifest
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Author { get; set; }
    public string? Description { get; set; }
    public string? EntryAssembly { get; set; }
}

/// <summary>
/// Host API surface provided to each loaded OhiBoard plugin.
/// All methods are safe to call from the WPF UI thread.
/// </summary>
public interface IOhiBoardPluginContext
{
    string AppVersion { get; }
    string PluginDirectory { get; }
    string ConfigDirectory { get; }

    /// <summary>Registers a clickable tile inside the "课堂百宝箱 (更多)" popover.</summary>
    void RegisterToolTile(PluginToolRegistration tile);

    /// <summary>Shows a non-blocking OhiBoard toast banner at the top of the screen.</summary>
    void ShowToast(string message);

    /// <summary>Mounts a custom WPF UIElement (e.g. a floating draggable classroom widget) on top of both Whiteboard and Camera.</summary>
    void AddOverlayWidget(UIElement element);

    /// <summary>Removes a previously mounted overlay widget.</summary>
    void RemoveOverlayWidget(UIElement element);

    /// <summary>Pastes a BitmapSource into the center of the current infinite whiteboard page.</summary>
    void PasteImageToBoard(BitmapSource image);

    /// <summary>Switches between Whiteboard and Document Camera mode.</summary>
    void SetCameraVisible(bool visible);

    /// <summary>Triggers a silent save of the current board to the user's configured default save directory.</summary>
    void SaveCurrentBoard();

    /// <summary>Returns a snapshot of the active board and page counts.</summary>
    PluginBoardInfo GetBoardInfo();

    /// <summary>Raised whenever the active whiteboard page changes.</summary>
    event Action<int>? PageChanged;

    /// <summary>Raised whenever the document camera stage opens or closes.</summary>
    event Action<bool>? CameraVisibilityChanged;
}
