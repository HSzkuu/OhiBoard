using System.IO;
using System.Text.Json;

namespace OhiDesktop.Models;

public sealed class PinnedAppItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string TargetPath { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed class DesktopSettings
{
    public int ConfigVersion { get; set; } = 2;
    public List<PinnedAppItem> Apps { get; set; } = new();
    public string OhiBoardPath { get; set; } = "";
    /// <summary>Horizontal | Vertical | SquareCard</summary>
    public string LayoutMode { get; set; } = "Horizontal";
    /// <summary>BottomCenter | TopCenter | LeftCenter | RightCenter | BottomRight | BottomLeft | TopRight | TopLeft | FreeDrag</summary>
    public string DockPosition { get; set; } = "BottomCenter";
    public bool LockPosition { get; set; } = false;
    public double DockScale { get; set; } = 1.0;               // 0.80..1.30
    public double FreeLeft { get; set; } = double.NaN;
    public double FreeTop { get; set; } = double.NaN;
    public bool DarkTheme { get; set; } = false;
    public bool Topmost { get; set; } = false; // Default false = Desktop-only widget layer (stays on desktop, never covers apps!)
    public bool ShowAppLabels { get; set; } = true;
    public bool ShowClock { get; set; } = true;
    public bool AutoPopupOnUsbInsert { get; set; } = true;
    public bool AutoStartWithWindows { get; set; } = false;

    private static string? _resolvedDataRoot;

    public static string InstallRootDir
    {
        get
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string leaf = Path.GetFileName(baseDir);
            if (leaf.Equals("core", StringComparison.OrdinalIgnoreCase) ||
                leaf.Equals("runtime", StringComparison.OrdinalIgnoreCase))
            {
                return Directory.GetParent(baseDir)?.FullName ?? baseDir;
            }
            return baseDir;
        }
    }

    public static string UserDataRoot
    {
        get
        {
            if (_resolvedDataRoot != null) return _resolvedDataRoot;
            string localData = Path.Combine(InstallRootDir, "data");
            try
            {
                Directory.CreateDirectory(localData);
                string probe = Path.Combine(localData, ".write_test_desktop");
                File.WriteAllText(probe, "");
                File.Delete(probe);
                // One-time migrate legacy ohidesktop.json from AppData if missing in local data\config\
                string newCfg = Path.Combine(localData, "config", "ohidesktop.json");
                string oldCfg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhiBoard", "config", "ohidesktop.json");
                if (!File.Exists(newCfg) && File.Exists(oldCfg))
                {
                    Directory.CreateDirectory(Path.Combine(localData, "config"));
                    File.Copy(oldCfg, newCfg, overwrite: false);
                }
                _resolvedDataRoot = localData;
                return _resolvedDataRoot;
            }
            catch
            {
                string fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OhiBoard");
                Directory.CreateDirectory(fallback);
                _resolvedDataRoot = fallback;
                return _resolvedDataRoot;
            }
        }
    }

    public static string ConfigDir
    {
        get
        {
            string dir = Path.Combine(UserDataRoot, "config");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LogsDir
    {
        get
        {
            string dir = Path.Combine(UserDataRoot, "logs");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string SettingsPath => Path.Combine(ConfigDir, "ohidesktop.json");

    public static DesktopSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<DesktopSettings>(File.ReadAllText(SettingsPath));
                if (loaded != null)
                {
                    loaded.Apps ??= new List<PinnedAppItem>();
                    // Migrate v1 (which defaulted Topmost=true) to desktop-only widget layer once
                    if (loaded.ConfigVersion < 2)
                    {
                        loaded.Topmost = false;
                        loaded.ConfigVersion = 2;
                        loaded.Save();
                    }
                    return loaded;
                }
            }
        }
        catch { }

        var fresh = new DesktopSettings();
        fresh.Apps = Services.ShellIconHelper.CreateDefaultClassroomApps();
        fresh.Save();
        return fresh;
    }

    private readonly object _saveLock = new();

    public void Save()
    {
        try
        {
            string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
            lock (_saveLock)
            {
                string tmp = SettingsPath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, SettingsPath, overwrite: true);
            }
        }
        catch { }
    }
}
