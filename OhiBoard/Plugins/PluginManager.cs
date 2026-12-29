using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Media.Imaging;
using OhiBoard.Models;

namespace OhiBoard.Plugins;

public sealed class LoadedPluginDescriptor
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Version { get; init; } = "1.0.0";
    public string Author { get; init; } = "";
    public string Description { get; init; } = "";
    public string AssemblyPath { get; init; } = "";
    public string PluginDirectory { get; init; } = "";
    public bool IsEnabled { get; set; }
    public bool IsLoaded { get; set; }
    public string? ErrorMessage { get; set; }
    internal IOhiBoardPlugin? Instance { get; set; }
    internal PluginLoadContext? LoadContext { get; set; }
    internal List<PluginToolRegistration> RegisteredTools { get; } = new();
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
    public required Action<string> ShowToast { get; init; }
    public required Action<UIElement> AddOverlayWidget { get; init; }
    public required Action<UIElement> RemoveOverlayWidget { get; init; }
    public required Action<BitmapSource> PasteImageToBoard { get; init; }
    public required Action<bool> SetCameraVisible { get; init; }
    public required Action SaveCurrentBoard { get; init; }
    public required Func<PluginBoardInfo> GetBoardInfo { get; init; }
}

/// <summary>
/// Discovers, isolates, loads, enables/disables, and unloads third-party OhiBoard plugins
/// from both &lt;InstallDir&gt;\plugins\ and %LOCALAPPDATA%\OhiBoard\plugins\.
/// </summary>
public sealed class PluginManager : IDisposable
{
    private readonly AppSettings _settings;
    private readonly PluginHostCallbacks _callbacks;
    private readonly List<LoadedPluginDescriptor> _plugins = new();
    private readonly List<PluginContextImpl> _contexts = new();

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
            {
                yield return (p, t);
            }
        }
    }

    public void NotifyPageChanged(int pageIndex)
    {
        foreach (var ctx in _contexts)
        {
            try { ctx.RaisePageChanged(pageIndex); } catch { }
        }
    }

    public void NotifyCameraVisibilityChanged(bool visible)
    {
        foreach (var ctx in _contexts)
        {
            try { ctx.RaiseCameraVisibilityChanged(visible); } catch { }
        }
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
        desc.RegisteredWidgets.Clear();
        desc.RegisteredTools.Clear();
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
                    AssemblyPath = dllPath,
                    PluginDirectory = dir,
                    IsEnabled = !disabled,
                    LoadContext = alc
                };

                if (!disabled)
                {
                    try
                    {
                        var ctx = new PluginContextImpl(desc, _callbacks);
                        _contexts.Add(ctx);
                        instance.OnLoad(ctx);
                        desc.Instance = instance;
                        desc.IsLoaded = true;
                    }
                    catch (Exception ex)
                    {
                        desc.ErrorMessage = ex.Message;
                        desc.IsLoaded = false;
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

    public void Dispose() => UnloadAll();

    private sealed class PluginContextImpl : IOhiBoardPluginContext
    {
        private readonly LoadedPluginDescriptor _desc;
        private readonly PluginHostCallbacks _cb;

        public PluginContextImpl(LoadedPluginDescriptor desc, PluginHostCallbacks cb)
        {
            _desc = desc;
            _cb = cb;
        }

        public string AppVersion => "1.8.0";
        public string PluginDirectory => _desc.PluginDirectory;
        public string ConfigDirectory => AppSettings.ConfigDir;

        public event Action<int>? PageChanged;
        public event Action<bool>? CameraVisibilityChanged;

        public void RegisterToolTile(PluginToolRegistration tile)
        {
            if (tile != null) _desc.RegisteredTools.Add(tile);
        }

        public void ShowToast(string message) => _cb.ShowToast(message);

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

        public void PasteImageToBoard(BitmapSource image) => _cb.PasteImageToBoard(image);
        public void SetCameraVisible(bool visible) => _cb.SetCameraVisible(visible);
        public void SaveCurrentBoard() => _cb.SaveCurrentBoard();
        public PluginBoardInfo GetBoardInfo() => _cb.GetBoardInfo();

        internal void RaisePageChanged(int idx) => PageChanged?.Invoke(idx);
        internal void RaiseCameraVisibilityChanged(bool vis) => CameraVisibilityChanged?.Invoke(vis);
    }
}
