using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OhiBoard.Hardware;
using OhiBoard.Models;
using OhiBoard.Services;

namespace OhiBoard.Plugins;

public sealed class LoadedPluginDescriptor
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "1.0.0";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public string RepositoryUrl { get; init; } = "";
    public string AssemblyPath { get; init; } = "";
    public string PluginDirectory { get; init; } = "";
    public bool IsEnabled { get; set; }
    public bool IsLoaded { get; set; }
    public string? ErrorMessage { get; set; }
    public bool HasSettingsPages => RegisteredSettingsPages.Count > 0;

    internal IOhiBoardPlugin? Instance { get; set; }
    internal PluginLoadContext? LoadContext { get; set; }
    internal List<PluginToolRegistration> RegisteredTools { get; } = new();
    internal List<PluginDockButtonRegistration> RegisteredDockButtons { get; } = new();
    internal List<PluginHudRegistration> RegisteredHudWidgets { get; } = new();
    internal List<PluginSettingsPageRegistration> RegisteredSettingsPages { get; } = new();
    internal List<(Key Key, ModifierKeys Modifiers, Action Handler)> RegisteredShortcuts { get; } = new();
    internal List<string> RegisteredCommandIds { get; } = new();
    internal List<UIElement> RegisteredWidgets { get; } = new();
}

internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string pluginAssemblyPath)
        : base(Path.GetFileNameWithoutExtension(pluginAssemblyPath), isCollectible: true)
    {
        _resolver = new AssemblyDependencyResolver(pluginAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Always share host OhiBoard & WPF/framework assemblies with Default context so interfaces match!
        if (string.Equals(assemblyName.Name, "OhiBoard", StringComparison.OrdinalIgnoreCase))
        {
            return typeof(IOhiBoardPlugin).Assembly;
        }

        string? path = _resolver.ResolveAssemblyToPath(assemblyName);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            return LoadFromAssemblyPath(path);
        }
        return null;
    }
}

public sealed class PluginHostCallbacks
{
    // Board control
    public required Func<int> GetCurrentPageIndex { get; init; }
    public required Func<int> GetPageCount { get; init; }
    public required Func<BoardPage> GetCurrentPage { get; init; }
    public required Func<BoardTool> GetCurrentTool { get; init; }
    public required Action<BoardTool> SetCurrentTool { get; init; }
    public required Func<Color> GetPenColor { get; init; }
    public required Action<Color> SetPenColor { get; init; }
    public required Func<Color> GetHighlighterColor { get; init; }
    public required Action<Color> SetHighlighterColor { get; init; }
    public required Func<BrushStyle> GetPenBrush { get; init; }
    public required Action<BrushStyle> SetPenBrush { get; init; }
    public required Func<double> GetPenThickness { get; init; }
    public required Action<double> SetPenThickness { get; init; }
    public required Func<double> GetHighlighterThickness { get; init; }
    public required Action<double> SetHighlighterThickness { get; init; }
    public required Func<double> GetEraserRadius { get; init; }
    public required Action<double> SetEraserRadius { get; init; }
    public required Action<int> SwitchToPage { get; init; }
    public required Action AddPage { get; init; }
    public required Action ClearCurrentPage { get; init; }
    public required Action Undo { get; init; }
    public required Action Redo { get; init; }
    public required Action ResetView { get; init; }
    public required Action<Color, BackgroundPattern?> SetBackground { get; init; }
    public required Action<StrokeItem> AddStroke { get; init; }
    public required Action<BitmapSource> PasteImageToBoard { get; init; }
    public required Func<bool, RenderTargetBitmap> RenderCurrentPage { get; init; }
    public required Action SaveCurrentBoard { get; init; }
    public required Func<PluginBoardInfo> GetBoardInfo { get; init; }

    // Camera control
    public required Func<bool> IsCameraVisible { get; init; }
    public required Func<bool> IsCameraDocked { get; init; }
    public required Action<bool> SetCameraVisible { get; init; }
    public required Action ToggleCameraDockMode { get; init; }
    public required Func<BitmapSource?> GetCameraFrame { get; init; }
    public required Action TriggerCameraAutoFitPaper { get; init; }
    public required Action TriggerCameraRotate90 { get; init; }
    public required Action TriggerCameraSnapshot { get; init; }

    // UI & Overlay
    public required Action<string> ShowToast { get; init; }
    public required Action<UIElement> AddOverlayWidget { get; init; }
    public required Action<UIElement> RemoveOverlayWidget { get; init; }

    // ClassIsland & Hardware
    public required Func<ClassIslandSnapshot> GetLatestClassIslandSnapshot { get; init; }
    public required Func<DateTime> GetExactLocalTime { get; init; }
    public required Func<HardwareTuningPlan> GetActiveHardwareTuning { get; init; }
}

/// <summary>
/// Discovers, isolates, installs (.ohip/.zip/.dll), loads, enables/disables, and unloads third-party OhiBoard plugins
/// from both &lt;InstallDir&gt;\plugins\ and %LOCALAPPDATA%\OhiBoard\plugins\.
/// </summary>
public sealed class PluginManager : IDisposable
{
    public static string CurrentAppVersion => UpdateService.CurrentVersionString;
    public const string CurrentApiVersion = "2.0.0";

    private readonly AppSettings _settings;
    private readonly PluginHostCallbacks _callbacks;
    private readonly List<LoadedPluginDescriptor> _plugins = new();
    private readonly List<PluginContextImpl> _contexts = new();
    private readonly Dictionary<string, Action<object?>> _commands = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<LoadedPluginDescriptor> Plugins => _plugins;

    public event Action? PluginsChanged;

    public PluginManager(AppSettings settings, PluginHostCallbacks callbacks)
    {
        _settings = settings;
        _callbacks = callbacks;
    }

    public IEnumerable<(LoadedPluginDescriptor Plugin, PluginToolRegistration Tool)> GetAllActiveTools()
    {
        foreach (var p in _plugins)
        {
            if (!p.IsEnabled || !p.IsLoaded) continue;
            foreach (var t in p.RegisteredTools)
                yield return (p, t);
        }
    }

    public IEnumerable<(LoadedPluginDescriptor Plugin, PluginDockButtonRegistration Button)> GetAllActiveDockButtons()
    {
        foreach (var p in _plugins)
        {
            if (!p.IsEnabled || !p.IsLoaded) continue;
            foreach (var b in p.RegisteredDockButtons)
                yield return (p, b);
        }
    }

    public IEnumerable<(LoadedPluginDescriptor Plugin, PluginHudRegistration Widget)> GetAllActiveHudWidgets()
    {
        return _plugins
            .Where(p => p.IsEnabled && p.IsLoaded)
            .SelectMany(p => p.RegisteredHudWidgets.Select(w => (p, w)))
            .OrderBy(x => x.w.Order);
    }

    public IEnumerable<(LoadedPluginDescriptor Plugin, PluginSettingsPageRegistration Page)> GetAllActiveSettingsPages()
    {
        foreach (var p in _plugins)
        {
            if (!p.IsEnabled || !p.IsLoaded) continue;
            foreach (var page in p.RegisteredSettingsPages)
                yield return (p, page);
        }
    }

    public bool TryHandleShortcut(Key key, ModifierKeys modifiers)
    {
        foreach (var p in _plugins)
        {
            if (!p.IsEnabled || !p.IsLoaded) continue;
            foreach (var (k, m, handler) in p.RegisteredShortcuts)
            {
                if (k == key && m == modifiers)
                {
                    try { handler(); return true; }
                    catch (Exception ex) { LogPluginError(p.Id, "Shortcut handler error", ex); }
                }
            }
        }
        return false;
    }

    public bool InvokeCommand(string commandId, object? parameter = null)
    {
        if (string.IsNullOrWhiteSpace(commandId)) return false;
        if (_commands.TryGetValue(commandId, out var handler))
        {
            try { handler(parameter); return true; }
            catch (Exception ex) { LogPluginError("command:" + commandId, "Command handler error", ex); }
        }
        return false;
    }

    public (bool Success, string Message) InstallPluginPackage(string packagePath)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath))
            return (false, "未找到选中的插件文件");

        try
        {
            string ext = Path.GetExtension(packagePath).ToLowerInvariant();
            string userPluginsDir = AppSettings.UserPluginsDir;
            Directory.CreateDirectory(userPluginsDir);

            if (ext is ".ohip" or ".zip")
            {
                string folderName = SanitizeFolderName(Path.GetFileNameWithoutExtension(packagePath));
                string targetDir = Path.Combine(userPluginsDir, folderName);
                if (Directory.Exists(targetDir))
                {
                    UnloadAll();
                    try { Directory.Delete(targetDir, recursive: true); } catch { }
                }
                Directory.CreateDirectory(targetDir);
                ZipFile.ExtractToDirectory(packagePath, targetDir, overwriteFiles: true);
                ReloadAll();
                return (true, $"已安装插件包「{Path.GetFileName(packagePath)}」并完成热重载");
            }
            else if (ext == ".dll")
            {
                string targetDll = Path.Combine(userPluginsDir, Path.GetFileName(packagePath));
                UnloadAll();
                File.Copy(packagePath, targetDll, overwrite: true);
                ReloadAll();
                return (true, $"已安装单文件插件「{Path.GetFileName(packagePath)}」并完成热重载");
            }
            else
            {
                return (false, "仅支持 .ohip / .zip 插件包或 .dll 插件文件");
            }
        }
        catch (Exception ex)
        {
            ReloadAll();
            return (false, "安装插件失败: " + ex.Message);
        }
    }

    private static string SanitizeFolderName(string raw)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) raw = raw.Replace(c, '_');
        return string.IsNullOrWhiteSpace(raw) ? "Plugin_" + DateTime.Now.ToString("yyyyMMddHHmmss") : raw.Trim();
    }

    public void NotifyPageChanged(int pageIndex)
    {
        foreach (var ctx in _contexts)
            try { ctx.RaisePageChanged(pageIndex); } catch { }
    }

    public void NotifyCameraVisibilityChanged(bool visible)
    {
        foreach (var ctx in _contexts)
            try { ctx.RaiseCameraVisibilityChanged(visible); } catch { }
    }

    public void NotifyToolChanged(BoardTool tool)
    {
        foreach (var ctx in _contexts)
            try { ctx.RaiseToolChanged(tool); } catch { }
    }

    public void NotifyBoardContentChanged()
    {
        foreach (var ctx in _contexts)
            try { ctx.RaiseBoardContentChanged(); } catch { }
    }

    public void NotifyClassIslandSnapshotChanged(ClassIslandSnapshot snap)
    {
        foreach (var ctx in _contexts)
            try { ctx.RaiseClassIslandSnapshotChanged(snap); } catch { }
    }

    public void ReloadAll()
    {
        UnloadAll();
        DiscoverAndLoad();
        PluginsChanged?.Invoke();
    }

    public void SetPluginEnabled(string pluginId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        _settings.DisabledPluginIds ??= new List<string>();
        _settings.DisabledPluginIds.RemoveAll(id => id.Equals(pluginId, StringComparison.OrdinalIgnoreCase));
        if (!enabled)
        {
            _settings.DisabledPluginIds.Add(pluginId);
        }
        _settings.Save();
        ReloadAll();
    }

    public void UnloadAll()
    {
        foreach (var p in _plugins)
        {
            UnloadSingle(p);
        }
        _plugins.Clear();
        _contexts.Clear();
        _commands.Clear();
    }

    private void UnloadSingle(LoadedPluginDescriptor desc)
    {
        if (desc.Instance != null)
        {
            try { desc.Instance.OnUnload(); } catch { }
            desc.Instance = null;
        }
        foreach (var w in desc.RegisteredWidgets)
        {
            try { _callbacks.RemoveOverlayWidget(w); } catch { }
        }
        foreach (var cmdId in desc.RegisteredCommandIds)
        {
            _commands.Remove(cmdId);
        }
        desc.RegisteredWidgets.Clear();
        desc.RegisteredTools.Clear();
        desc.RegisteredDockButtons.Clear();
        desc.RegisteredHudWidgets.Clear();
        desc.RegisteredSettingsPages.Clear();
        desc.RegisteredShortcuts.Clear();
        desc.RegisteredCommandIds.Clear();
        desc.IsLoaded = false;

        if (desc.LoadContext != null)
        {
            try { desc.LoadContext.Unload(); } catch { }
            desc.LoadContext = null;
        }
    }

    private void DiscoverAndLoad()
    {
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidateDlls = new List<(string DllPath, string Dir, PluginManifest? Manifest)>();

        string[] roots = [AppSettings.UserPluginsDir, AppSettings.BuiltinPluginsDir];
        foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root)) continue;

            // 1. Subfolder plugins: plugins\<MyPlugin>\plugin.json or *.dll
            foreach (string sub in Directory.GetDirectories(root))
            {
                PluginManifest? manifest = TryReadManifest(Path.Combine(sub, "plugin.json"));
                if (manifest != null && !string.IsNullOrWhiteSpace(manifest.EntryAssembly))
                {
                    string entry = Path.Combine(sub, manifest.EntryAssembly);
                    if (File.Exists(entry))
                    {
                        candidateDlls.Add((entry, sub, manifest));
                        continue;
                    }
                }

                foreach (string dll in Directory.GetFiles(sub, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    if (IsIgnoredFrameworkDll(dll)) continue;
                    candidateDlls.Add((dll, sub, manifest));
                }
            }

            // 2. Single-file drop-in DLLs directly inside plugins\
            foreach (string dll in Directory.GetFiles(root, "*.dll", SearchOption.TopDirectoryOnly))
            {
                if (IsIgnoredFrameworkDll(dll)) continue;
                candidateDlls.Add((dll, root, null));
            }
        }

        foreach (var (dllPath, dir, manifest) in candidateDlls)
        {
            TryLoadCandidate(dllPath, dir, manifest, seenIds);
        }
    }

    private void TryLoadCandidate(string dllPath, string dir, PluginManifest? manifest, HashSet<string> seenIds)
    {
        PluginLoadContext? alc = null;
        try
        {
            alc = new PluginLoadContext(dllPath);
            Assembly asm = alc.LoadFromAssemblyPath(Path.GetFullPath(dllPath));

            Type[] types;
            try
            {
                types = asm.GetTypes();
            }
            catch (ReflectionTypeLoadException rtle)
            {
                types = rtle.Types.Where(t => t != null).Cast<Type>().ToArray();
            }

            var pluginTypes = types.Where(t =>
                !t.IsAbstract && !t.IsInterface && typeof(IOhiBoardPlugin).IsAssignableFrom(t)).ToList();

            if (pluginTypes.Count == 0)
            {
                alc.Unload();
                return;
            }

            foreach (Type pt in pluginTypes)
            {
                if (Activator.CreateInstance(pt) is not IOhiBoardPlugin instance) continue;

                string id = !string.IsNullOrWhiteSpace(instance.Id) ? instance.Id : (manifest?.Id ?? pt.FullName ?? Path.GetFileNameWithoutExtension(dllPath));
                if (!seenIds.Add(id)) continue;

                bool disabled = _settings.DisabledPluginIds?.Any(d => d.Equals(id, StringComparison.OrdinalIgnoreCase)) == true;
                var desc = new LoadedPluginDescriptor
                {
                    Id = id,
                    Name = !string.IsNullOrWhiteSpace(instance.Name) ? instance.Name : (manifest?.Name ?? id),
                    Version = !string.IsNullOrWhiteSpace(instance.Version) ? instance.Version : (manifest?.Version ?? "1.0.0"),
                    Author = !string.IsNullOrWhiteSpace(instance.Author) ? instance.Author : (manifest?.Author ?? "社区开发者"),
                    Description = !string.IsNullOrWhiteSpace(instance.Description) ? instance.Description : (manifest?.Description ?? ""),
                    RepositoryUrl = manifest?.RepositoryUrl ?? "",
                    AssemblyPath = dllPath,
                    PluginDirectory = dir,
                    IsEnabled = !disabled,
                    LoadContext = alc
                };

                if (!disabled)
                {
                    try
                    {
                        var ctx = new PluginContextImpl(this, desc, _callbacks);
                        _contexts.Add(ctx);
                        instance.OnLoad(ctx);
                        desc.Instance = instance;
                        desc.IsLoaded = true;
                    }
                    catch (Exception ex)
                    {
                        desc.ErrorMessage = ex.Message;
                        desc.IsLoaded = false;
                        LogPluginError(id, "OnLoad failed", ex);
                        UnloadSingle(desc);
                    }
                }
                else
                {
                    alc.Unload();
                    desc.LoadContext = null;
                }

                _plugins.Add(desc);
            }
        }
        catch (Exception ex)
        {
            if (alc != null)
            {
                try { alc.Unload(); } catch { }
            }
            if (manifest != null)
            {
                _plugins.Add(new LoadedPluginDescriptor
                {
                    Id = manifest.Id ?? Path.GetFileNameWithoutExtension(dllPath),
                    Name = manifest.Name ?? Path.GetFileNameWithoutExtension(dllPath),
                    Version = manifest.Version ?? "1.0.0",
                    Author = manifest.Author ?? "",
                    Description = manifest.Description ?? "",
                    RepositoryUrl = manifest.RepositoryUrl ?? "",
                    AssemblyPath = dllPath,
                    PluginDirectory = dir,
                    IsEnabled = false,
                    IsLoaded = false,
                    ErrorMessage = "加载失败: " + ex.Message
                });
            }
        }
    }

    private static PluginManifest? TryReadManifest(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<PluginManifest>(
                File.ReadAllText(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch
        {
            return null;
        }
    }

    private static bool IsIgnoredFrameworkDll(string path)
    {
        string name = Path.GetFileName(path);
        return name.StartsWith("System.", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("OhiBoard.dll", StringComparison.OrdinalIgnoreCase);
    }

    internal static void LogPluginInfo(string pluginId, string msg)
    {
        try
        {
            string logPath = Path.Combine(AppSettings.LogsDir, "plugins.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [INFO] [{pluginId}] {msg}\n");
        }
        catch { }
    }

    internal static void LogPluginError(string pluginId, string msg, Exception? ex = null)
    {
        try
        {
            string logPath = Path.Combine(AppSettings.LogsDir, "plugins.log");
            string detail = ex != null ? $" | {ex}" : "";
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [ERROR] [{pluginId}] {msg}{detail}\n");
        }
        catch { }
    }

    public void Dispose() => UnloadAll();

    #region Modular Service Implementations Exposed to Plugins

    private sealed class BoardServiceImpl : IBoardService
    {
        private readonly PluginHostCallbacks _cb;
        public BoardServiceImpl(PluginHostCallbacks cb) => _cb = cb;

        public int CurrentPageIndex => _cb.GetCurrentPageIndex();
        public int PageCount => _cb.GetPageCount();
        public BoardPage CurrentPage => _cb.GetCurrentPage();

        public BoardTool CurrentTool { get => _cb.GetCurrentTool(); set => _cb.SetCurrentTool(value); }
        public Color PenColor { get => _cb.GetPenColor(); set => _cb.SetPenColor(value); }
        public Color HighlighterColor { get => _cb.GetHighlighterColor(); set => _cb.SetHighlighterColor(value); }
        public BrushStyle PenBrush { get => _cb.GetPenBrush(); set => _cb.SetPenBrush(value); }
        public double PenThickness { get => _cb.GetPenThickness(); set => _cb.SetPenThickness(value); }
        public double HighlighterThickness { get => _cb.GetHighlighterThickness(); set => _cb.SetHighlighterThickness(value); }
        public double EraserRadius { get => _cb.GetEraserRadius(); set => _cb.SetEraserRadius(value); }

        public void SwitchToPage(int index) => _cb.SwitchToPage(index);
        public void AddPage() => _cb.AddPage();
        public void ClearCurrentPage() => _cb.ClearCurrentPage();
        public void Undo() => _cb.Undo();
        public void Redo() => _cb.Redo();
        public void ResetView() => _cb.ResetView();
        public void SetBackground(Color color, BackgroundPattern? pattern = null) => _cb.SetBackground(color, pattern);
        public void AddStroke(StrokeItem stroke) => _cb.AddStroke(stroke);
        public void PasteImage(BitmapSource image) => _cb.PasteImageToBoard(image);
        public RenderTargetBitmap RenderCurrentPage(bool exportAllContent = false) => _cb.RenderCurrentPage(exportAllContent);
        public void SaveCurrentBoard() => _cb.SaveCurrentBoard();
    }

    private sealed class CameraServiceImpl : ICameraService
    {
        private readonly PluginHostCallbacks _cb;
        public CameraServiceImpl(PluginHostCallbacks cb) => _cb = cb;

        public bool IsVisible => _cb.IsCameraVisible();
        public bool IsDocked => _cb.IsCameraDocked();
        public void SetVisible(bool visible) => _cb.SetCameraVisible(visible);
        public void ToggleDockMode() => _cb.ToggleCameraDockMode();
        public BitmapSource? GetCurrentFrame() => _cb.GetCameraFrame();
        public void TriggerAutoFitPaper() => _cb.TriggerCameraAutoFitPaper();
        public void TriggerRotate90() => _cb.TriggerCameraRotate90();
        public void TriggerSnapshot() => _cb.TriggerCameraSnapshot();
    }

    private sealed class UiExtensionServiceImpl : IUiExtensionService
    {
        private readonly PluginManager _mgr;
        private readonly LoadedPluginDescriptor _desc;
        private readonly PluginHostCallbacks _cb;

        public UiExtensionServiceImpl(PluginManager mgr, LoadedPluginDescriptor desc, PluginHostCallbacks cb)
        {
            _mgr = mgr;
            _desc = desc;
            _cb = cb;
        }

        public void RegisterToolTile(PluginToolRegistration tile)
        {
            if (tile != null) _desc.RegisteredTools.Add(tile);
        }

        public void RegisterDockButton(PluginDockButtonRegistration button)
        {
            if (button != null) _desc.RegisteredDockButtons.Add(button);
        }

        public void RegisterHudWidget(PluginHudRegistration widget)
        {
            if (widget != null) _desc.RegisteredHudWidgets.Add(widget);
        }

        public void RegisterSettingsPage(PluginSettingsPageRegistration page)
        {
            if (page != null) _desc.RegisteredSettingsPages.Add(page);
        }

        public void AddOverlayWidget(UIElement element)
        {
            if (element == null) return;
            _desc.RegisteredWidgets.Add(element);
            _cb.AddOverlayWidget(element);
        }

        public void RemoveOverlayWidget(UIElement element)
        {
            if (element == null) return;
            _desc.RegisteredWidgets.Remove(element);
            _cb.RemoveOverlayWidget(element);
        }

        public void RegisterShortcut(Key key, ModifierKeys modifiers, Action handler)
        {
            if (handler != null) _desc.RegisteredShortcuts.Add((key, modifiers, handler));
        }

        public void RegisterCommand(string commandId, Action<object?> handler)
        {
            if (string.IsNullOrWhiteSpace(commandId) || handler == null) return;
            _mgr._commands[commandId] = handler;
            if (!_desc.RegisteredCommandIds.Contains(commandId, StringComparer.OrdinalIgnoreCase))
                _desc.RegisteredCommandIds.Add(commandId);
        }

        public bool InvokeCommand(string commandId, object? parameter = null) => _mgr.InvokeCommand(commandId, parameter);
        public void ShowToast(string message) => _cb.ShowToast(message);
    }

    private sealed class ClassIslandInfoServiceImpl : IClassIslandInfoService
    {
        private readonly PluginHostCallbacks _cb;
        public ClassIslandInfoServiceImpl(PluginHostCallbacks cb) => _cb = cb;

        public ClassIslandSnapshot LatestSnapshot => _cb.GetLatestClassIslandSnapshot();
        public DateTime GetExactLocalTime() => _cb.GetExactLocalTime();
        public event Action<ClassIslandSnapshot>? SnapshotUpdated;

        internal void RaiseSnapshotUpdated(ClassIslandSnapshot snap) => SnapshotUpdated?.Invoke(snap);
    }

    private sealed class HardwareProfileServiceImpl : IHardwareProfileService
    {
        private readonly PluginHostCallbacks _cb;
        public HardwareProfileServiceImpl(PluginHostCallbacks cb) => _cb = cb;

        public SystemHardwareProfile Profile => SystemPerformanceProfiler.Current;
        public HardwareTuningPlan ActiveTuning => _cb.GetActiveHardwareTuning();
    }

    private sealed class PluginStorageServiceImpl : IPluginStorageService
    {
        private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };
        private readonly string _pluginId;

        public string DataDirectory { get; }

        public PluginStorageServiceImpl(string pluginId)
        {
            _pluginId = pluginId;
            string safe = pluginId;
            foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
            DataDirectory = Path.Combine(AppSettings.UserDataRoot, "plugin-configs", safe);
            Directory.CreateDirectory(DataDirectory);
        }

        public T LoadConfig<T>(string fileName = "config.json") where T : new()
        {
            try
            {
                string path = Path.Combine(DataDirectory, Path.GetFileName(fileName));
                if (File.Exists(path))
                {
                    var obj = JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOpts);
                    if (obj != null) return obj;
                }
            }
            catch (Exception ex)
            {
                LogPluginError(_pluginId, $"LoadConfig({fileName}) failed", ex);
            }
            return new T();
        }

        public void SaveConfig<T>(T data, string fileName = "config.json")
        {
            try
            {
                Directory.CreateDirectory(DataDirectory);
                string path = Path.Combine(DataDirectory, Path.GetFileName(fileName));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(data, JsonOpts));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex)
            {
                LogPluginError(_pluginId, $"SaveConfig({fileName}) failed", ex);
            }
        }

        public void LogInfo(string message) => LogPluginInfo(_pluginId, message);
        public void LogError(string message, Exception? ex = null) => LogPluginError(_pluginId, message, ex);
    }

    private sealed class PluginContextImpl : IOhiBoardPluginContext
    {
        private readonly LoadedPluginDescriptor _desc;
        private readonly PluginHostCallbacks _cb;
        private readonly ClassIslandInfoServiceImpl _ciSvc;

        public PluginContextImpl(PluginManager mgr, LoadedPluginDescriptor desc, PluginHostCallbacks cb)
        {
            _desc = desc;
            _cb = cb;
            Board = new BoardServiceImpl(cb);
            Camera = new CameraServiceImpl(cb);
            Ui = new UiExtensionServiceImpl(mgr, desc, cb);
            _ciSvc = new ClassIslandInfoServiceImpl(cb);
            ClassIsland = _ciSvc;
            Hardware = new HardwareProfileServiceImpl(cb);
            Storage = new PluginStorageServiceImpl(desc.Id);
        }

        public string AppVersion => CurrentAppVersion;
        public string ApiVersion => CurrentApiVersion;
        public string PluginDirectory => _desc.PluginDirectory;
        public string ConfigDirectory => AppSettings.ConfigDir;

        public IBoardService Board { get; }
        public ICameraService Camera { get; }
        public IUiExtensionService Ui { get; }
        public IClassIslandInfoService ClassIsland { get; }
        public IHardwareProfileService Hardware { get; }
        public IPluginStorageService Storage { get; }

        public event Action<int>? PageChanged;
        public event Action<bool>? CameraVisibilityChanged;
        public event Action<BoardTool>? ToolChanged;
        public event Action? BoardContentChanged;
        public event Action<ClassIslandSnapshot>? ClassIslandSnapshotChanged;

        public void RegisterToolTile(PluginToolRegistration tile) => Ui.RegisterToolTile(tile);
        public void ShowToast(string message) => Ui.ShowToast(message);
        public void AddOverlayWidget(UIElement element) => Ui.AddOverlayWidget(element);
        public void RemoveOverlayWidget(UIElement element) => Ui.RemoveOverlayWidget(element);
        public void PasteImageToBoard(BitmapSource image) => Board.PasteImage(image);
        public void SetCameraVisible(bool visible) => Camera.SetVisible(visible);
        public void SaveCurrentBoard() => Board.SaveCurrentBoard();
        public PluginBoardInfo GetBoardInfo() => _cb.GetBoardInfo();

        internal void RaisePageChanged(int idx) => PageChanged?.Invoke(idx);
        internal void RaiseCameraVisibilityChanged(bool vis) => CameraVisibilityChanged?.Invoke(vis);
        internal void RaiseToolChanged(BoardTool tool) => ToolChanged?.Invoke(tool);
        internal void RaiseBoardContentChanged() => BoardContentChanged?.Invoke();
        internal void RaiseClassIslandSnapshotChanged(ClassIslandSnapshot snap)
        {
            _ciSvc.RaiseSnapshotUpdated(snap);
            ClassIslandSnapshotChanged?.Invoke(snap);
        }
    }

    #endregion
}
