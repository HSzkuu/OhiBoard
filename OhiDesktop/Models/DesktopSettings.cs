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

    public static string ConfigDir
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OhiBoard", "config");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string LogsDir
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OhiBoard", "logs");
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
