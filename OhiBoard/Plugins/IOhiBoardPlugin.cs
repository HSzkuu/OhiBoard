using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Plugins;

/// <summary>
/// Optional attribute (inspired by ClassIsland's [PluginEntrance]) allowing plugins to declare
/// metadata declaratively when inheriting from <see cref="OhiBoardPluginBase"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OhiBoardPluginAttribute : Attribute
{
    public string Id { get; }
    public string Name { get; }
    public string Version { get; }
    public string Author { get; }
    public string Description { get; }

    public OhiBoardPluginAttribute(
        string id,
        string name,
        string version = "1.0.0",
        string author = "社区开发者",
        string description = "")
    {
        Id = id;
        Name = name;
        Version = version;
        Author = author;
        Description = description;
    }
}

/// <summary>
/// Entry point interface implemented by every OhiBoard plugin.
/// Reference OhiBoard.dll (with Private=false / ExcludeAssets=runtime) in your .NET 10 WPF class library,
/// implement <see cref="IOhiBoardPlugin"/> (or inherit <see cref="OhiBoardPluginBase"/>),
/// and drop the compiled DLL, folder with plugin.json, or .ohip package into OhiBoard's plugins\ directory.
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
/// Convenient ClassIsland-style base class for OhiBoard plugins.
/// Supports <see cref="OhiBoardPluginAttribute"/> metadata and stores <see cref="Context"/> automatically.
/// </summary>
public abstract class OhiBoardPluginBase : IOhiBoardPlugin
{
    private readonly OhiBoardPluginAttribute? _attr;

    protected OhiBoardPluginBase()
    {
        _attr = (OhiBoardPluginAttribute?)Attribute.GetCustomAttribute(GetType(), typeof(OhiBoardPluginAttribute));
    }

    protected IOhiBoardPluginContext Context { get; private set; } = null!;

    public virtual string Id => _attr?.Id ?? GetType().FullName ?? GetType().Name;
    public virtual string Name => _attr?.Name ?? GetType().Name;
    public virtual string Version => _attr?.Version ?? "1.0.0";
    public virtual string Author => _attr?.Author ?? "社区开发者";
    public virtual string Description => _attr?.Description ?? "";

    void IOhiBoardPlugin.OnLoad(IOhiBoardPluginContext context)
    {
        Context = context;
        OnLoad(context);
    }

    public abstract void OnLoad(IOhiBoardPluginContext context);
    public virtual void OnUnload() { }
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
    public string AccentHex { get; init; } = "#2563EB";
    public string BadgeBackgroundHex { get; init; } = "#EFF6FF";
    public required Action OnClick { get; init; }
}

/// <summary>
/// Describes a quick-access button injected directly onto OhiBoard's main whiteboard bottom dock.
/// </summary>
public sealed class PluginDockButtonRegistration
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "插件";
    public string ToolTip { get; init; } = "";
    public string IconKind { get; init; } = "Sparkles";
    public string AccentHex { get; init; } = "#2563EB";
    public required Action OnClick { get; init; }
}

/// <summary>
/// Describes a lightweight HUD component mounted in OhiBoard's top information bar (similar to ClassIsland components).
/// Visible across both Whiteboard and Document Camera; set IsInteractive=false for ink-click-through HUD badges.
/// </summary>
public sealed class PluginHudRegistration
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public bool IsInteractive { get; init; } = false;
    public int Order { get; init; } = 0;
    public required Func<UIElement> CreateView { get; init; }
}

/// <summary>
/// Describes a dedicated plugin settings page mounted directly inside OhiBoard's Settings sidebar
/// (inspired by ClassIsland's SettingsPageBase).
/// </summary>
public sealed class PluginSettingsPageRegistration
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "插件设置";
    public string Description { get; init; } = "";
    public string IconKind { get; init; } = "Puzzle";
    public required Func<UIElement> CreatePage { get; init; }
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
    public BoardTool CurrentTool { get; init; }
}

/// <summary>
/// Optional plugin.json manifest placed alongside a plugin's DLL inside plugins\&lt;PluginFolder&gt;\ or inside a .ohip ZIP package.
/// </summary>
public sealed class PluginManifest
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public string? Author { get; set; }
    public string? Description { get; set; }
    public string? EntryAssembly { get; set; }
    public string? MinApiVersion { get; set; }
    public string? RepositoryUrl { get; set; }
}

/// <summary>
/// Full whiteboard read/write control service exposed to plugins.
/// </summary>
public interface IBoardService
{
    int CurrentPageIndex { get; }
    int PageCount { get; }
    BoardPage CurrentPage { get; }

    BoardTool CurrentTool { get; set; }
    Color PenColor { get; set; }
    Color HighlighterColor { get; set; }
    BrushStyle PenBrush { get; set; }
    double PenThickness { get; set; }
    double HighlighterThickness { get; set; }
    double EraserRadius { get; set; }

    void SwitchToPage(int index);
    void AddPage();
    void ClearCurrentPage();
    void Undo();
    void Redo();
    void ResetView();
    void SetBackground(Color color, BackgroundPattern? pattern = null);
    void AddStroke(StrokeItem stroke);
    void PasteImage(BitmapSource image);
    RenderTargetBitmap RenderCurrentPage(bool exportAllContent = false);
    void SaveCurrentBoard();
}

/// <summary>
/// Document camera control &amp; live frame access service exposed to plugins.
/// </summary>
public interface ICameraService
{
    bool IsVisible { get; }
    bool IsDocked { get; }
    void SetVisible(bool visible);
    void ToggleDockMode();
    BitmapSource? GetCurrentFrame();
    void TriggerAutoFitPaper();
    void TriggerRotate90();
    void TriggerSnapshot();
}

/// <summary>
/// Multi-slot UI extension, keyboard shortcut, and inter-plugin command bus service (ClassIsland-style openness).
/// </summary>
public interface IUiExtensionService
{
    void RegisterToolTile(PluginToolRegistration tile);
    void RegisterDockButton(PluginDockButtonRegistration button);
    void RegisterHudWidget(PluginHudRegistration widget);
    void RegisterSettingsPage(PluginSettingsPageRegistration page);
    void AddOverlayWidget(UIElement element);
    void RemoveOverlayWidget(UIElement element);
    void RegisterShortcut(Key key, ModifierKeys modifiers, Action handler);
    void RegisterCommand(string commandId, Action<object?> handler);
    bool InvokeCommand(string commandId, object? parameter = null);
    void ShowToast(string message);
}

/// <summary>
/// Live ClassIsland timetable &amp; exact synced clock service exposed to plugins.
/// </summary>
public interface IClassIslandInfoService
{
    ClassIslandSnapshot LatestSnapshot { get; }
    DateTime GetExactLocalTime();
    event Action<ClassIslandSnapshot>? SnapshotUpdated;
}

/// <summary>
/// Universal cross-vendor CPU/GPU hardware profile and active performance tuning exposed to plugins.
/// </summary>
public interface IHardwareProfileService
{
    SystemHardwareProfile Profile { get; }
    HardwareTuningPlan ActiveTuning { get; }
}

/// <summary>
/// Isolated per-plugin JSON configuration storage &amp; structured logging service.
/// </summary>
public interface IPluginStorageService
{
    string DataDirectory { get; }
    T LoadConfig<T>(string fileName = "config.json") where T : new();
    void SaveConfig<T>(T data, string fileName = "config.json");
    void LogInfo(string message);
    void LogError(string message, Exception? ex = null);
}

/// <summary>
/// Host API surface provided to each loaded OhiBoard plugin.
/// All UI/board methods are safe to call from the WPF UI thread.
/// </summary>
public interface IOhiBoardPluginContext
{
    string AppVersion { get; }
    string ApiVersion { get; }
    string PluginDirectory { get; }
    string ConfigDirectory { get; }

    // First-class open modular services (ClassIsland-inspired)
    IBoardService Board { get; }
    ICameraService Camera { get; }
    IUiExtensionService Ui { get; }
    IClassIslandInfoService ClassIsland { get; }
    IHardwareProfileService Hardware { get; }
    IPluginStorageService Storage { get; }

    // Convenience & v1.8 backwards-compatible shortcuts
    void RegisterToolTile(PluginToolRegistration tile);
    void ShowToast(string message);
    void AddOverlayWidget(UIElement element);
    void RemoveOverlayWidget(UIElement element);
    void PasteImageToBoard(BitmapSource image);
    void SetCameraVisible(bool visible);
    void SaveCurrentBoard();
    PluginBoardInfo GetBoardInfo();

    // Rich lifecycle & state events
    event Action<int>? PageChanged;
    event Action<bool>? CameraVisibilityChanged;
    event Action<BoardTool>? ToolChanged;
    event Action? BoardContentChanged;
    event Action<ClassIslandSnapshot>? ClassIslandSnapshotChanged;
}
