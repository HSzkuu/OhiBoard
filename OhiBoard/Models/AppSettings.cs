using System.IO;
using System.Text.Json;

namespace OhiBoard.Models;

public sealed class AppSettings
{
    public string DefaultBoardColor { get; set; } = "#1B4332"; // Classic eye-care blackboard green
    public BackgroundPattern DefaultPattern { get; set; } = BackgroundPattern.None;
    public string DefaultPenColor { get; set; } = "#FFFFFF";
    public BrushStyle DefaultBrushStyle { get; set; } = BrushStyle.Monoline;
    public double DefaultPenThickness { get; set; } = 4.5;
    public double DefaultHighlighterThickness { get; set; } = 24.0;
    public double DefaultEraserRadius { get; set; } = 28.0;
    public List<string> RecentPenColors { get; set; } = ["#FFFFFF", "#EF4444", "#2563EB"];
    public double PalmEraserThresholdPx { get; set; } = 32.0;
    public bool EnableTwoFingerPanZoom { get; set; } = true;

    // Camera Annotation Preferences (persisted independently from whiteboard!)
    public string CameraPenColor { get; set; } = "#EF4444";
    public BrushStyle CameraBrushStyle { get; set; } = BrushStyle.Monoline;
    public double CameraPenThickness { get; set; } = 4.5;
    public double CameraHighlighterThickness { get; set; } = 24.0;
    public double CameraEraserRadius { get; set; } = 30.0;
    public List<string> RecentCameraColors { get; set; } = ["#FFFFFF", "#EF4444", "#2563EB"];

    // Camera & Hardware
    public string PreferredCameraName { get; set; } = "";
    public int PreferredCameraWidth { get; set; } = 1920;
    public int PreferredCameraHeight { get; set; } = 1080;
    public double DefaultCameraRotation { get; set; } = 0.0;
    public bool CameraMirrorH { get; set; } = false;
    public bool EnableHardwareArmLift { get; set; } = true;
    public bool CloseCameraOnFold { get; set; } = true;
    public bool KeepCameraWarm { get; set; } = false;
    public bool CameraDockedMode { get; set; } = false;
    public bool EnableEdgeSwipeRight { get; set; } = true;
    public bool EnableEdgeSwipeBottom { get; set; } = true;

    // ClassIsland IPC & Top HUD Overlay
    public bool EnableClassIslandSync { get; set; } = true;
    public bool ShowTopClock { get; set; } = true;
    public bool ShowClockSeconds { get; set; } = false;
    public bool ShowClockDate { get; set; } = true;
    public bool ShowTopCourse { get; set; } = true;
    public bool ShowCourseCountdown { get; set; } = true;
    public bool ShowNextCourse { get; set; } = true;
    public bool ShowCourseTeacher { get; set; } = false;
    public double TopHudOpacity { get; set; } = 0.88;

    // Window & Fullscreen Anti-Hijack (Huorong / ClassIsland)
    public bool StartInFullscreen { get; set; } = true;
    public bool AutoReassertFullscreen { get; set; } = true;

    public string ExportDirectory { get; set; } = "";

    public static string UserDataRoot
    {
        get
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OhiBoard");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    public static string ConfigDir
    {
        get
        {
            // Portable override: if a writable config\ folder exists next to OhiBoard.exe, use it
            string portableCfg = Path.Combine(AppContext.BaseDirectory, "config");
            if (Directory.Exists(portableCfg))
            {
                try
                {
                    string probe = Path.Combine(portableCfg, ".write_test");
                    File.WriteAllText(probe, "");
                    File.Delete(probe);
                    return portableCfg;
                }
                catch { }
            }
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

    public static string SettingsPath => Path.Combine(ConfigDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            string path = SettingsPath;
            if (!File.Exists(path))
            {
                string legacy = Path.Combine(AppContext.BaseDirectory, "settings.json");
                if (File.Exists(legacy)) path = legacy;
            }
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                if (loaded != null) return loaded;
            }
        }
        catch
        {
        }
        return new AppSettings();
    }

    private readonly object _saveLock = new();
    private int _saveGen;

    public void Save()
    {
        try
        {
            var opts = new JsonSerializerOptions { WriteIndented = true };
            string json = JsonSerializer.Serialize(this, opts);
            lock (_saveLock)
            {
                string target = SettingsPath;
                string tmp = target + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, target, overwrite: true);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Coalesced background auto-save (350ms debounce) so slider drags never spam disk,
    /// yet every brush/size/color/camera change survives sudden classroom power-off!
    /// </summary>
    public void SaveDebounced()
    {
        int gen = Interlocked.Increment(ref _saveGen);
        _ = Task.Run(async () =>
        {
            await Task.Delay(350);
            if (gen == Volatile.Read(ref _saveGen))
            {
                Save();
            }
        });
    }

    public string ResolveExportDirectory()
    {
        if (!string.IsNullOrWhiteSpace(ExportDirectory))
        {
            Directory.CreateDirectory(ExportDirectory);
            return ExportDirectory;
        }
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            "OhiBoard");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
