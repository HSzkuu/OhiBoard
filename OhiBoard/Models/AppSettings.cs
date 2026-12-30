using System.IO;
using System.Text.Json;

namespace OhiBoard.Models;

public sealed class AppSettings
{
    // Active session ink state (synced live between Whiteboard & Camera)
    public string DefaultBoardColor { get; set; } = "#1B4332"; // Classic eye-care blackboard green
    public BackgroundPattern DefaultPattern { get; set; } = BackgroundPattern.None;
    public string DefaultPenColor { get; set; } = "#FFFFFF";
    public string DefaultHighlighterColor { get; set; } = "#FACC15";
    public BrushStyle DefaultBrushStyle { get; set; } = BrushStyle.Monoline;
    public double DefaultPenThickness { get; set; } = 6.0;
    public double DefaultHighlighterThickness { get; set; } = 24.0;
    public double DefaultEraserRadius { get; set; } = 16.0;
    public List<string> RecentPenColors { get; set; } = ["#FFFFFF", "#EF4444", "#2563EB"];

    // User-configurable Startup Defaults (applied on fresh launch; .ohib files override per-document)
    public string StartupPenColor { get; set; } = "#FFFFFF";
    public string StartupHighlighterColor { get; set; } = "#FACC15";
    public BrushStyle StartupBrushStyle { get; set; } = BrushStyle.Monoline;
    public double StartupPenThickness { get; set; } = 6.0;
    public double StartupHighlighterThickness { get; set; } = 24.0;
    public double StartupEraserRadius { get; set; } = 16.0;
    public List<string> StartupRecentColors { get; set; } = ["#FFFFFF", "#EF4444", "#2563EB"];

    // Writing & Touch Input Tuning
    public double PalmEraserThresholdPx { get; set; } = 32.0;
    public bool EnableTwoFingerPanZoom { get; set; } = true;
    public bool EnablePinchPanPriority { get; set; } = true;
    /// <summary>0=关闭, 1=轻微, 2=标准(默认), 3=强力</summary>
    public int MicroStabilizerLevel { get; set; } = 2;

    // Camera & Hardware Startup Defaults (4:3 native aspect ratio for A4 document cameras!)
    public string PreferredCameraName { get; set; } = "";
    public bool AutoSelectCameraResolution { get; set; } = true;
    public int PreferredCameraWidth { get; set; } = 1600;
    public int PreferredCameraHeight { get; set; } = 1200;
    public bool AutoFitPaperOnCameraOpen { get; set; } = false;
    public double DefaultCameraRotation { get; set; } = 0.0;
    public bool CameraMirrorH { get; set; } = false;
    public bool CameraStartupAutoExposure { get; set; } = true;
    public bool CameraStartupAutoFocus { get; set; } = true;
    public bool CameraStartupApplyImageTuning { get; set; } = false;
    public int CameraStartupBrightness { get; set; } = 50; // 0..100 normalized percent
    public int CameraStartupContrast { get; set; } = 50;   // 0..100 normalized percent
    public bool EnableHardwareArmLift { get; set; } = true;
    public bool CloseCameraOnFold { get; set; } = true;
    public bool KeepCameraWarm { get; set; } = false;
    public bool CameraDockedMode { get; set; } = false;
    public bool EnableEdgeSwipeRight { get; set; } = true;
    public bool EnableEdgeSwipeBottom { get; set; } = true;

    // Visual Toolbar Layout & Scaling Customization
    public string MainDockPosition { get; set; } = "BottomCenter";   // BottomCenter | TopCenter | BottomLeft | BottomRight
    public double MainDockScale { get; set; } = 1.0;                 // 0.75..1.35
    public string PageBarPosition { get; set; } = "BottomLeft";      // BottomLeft | TopLeft | TopRight | BottomRight
    public double PageBarScale { get; set; } = 1.0;                  // 0.75..1.35
    public string UtilityHudPosition { get; set; } = "BottomRight";  // BottomRight | TopRight | BottomLeft | TopLeft
    public double UtilityHudScale { get; set; } = 1.0;               // 0.75..1.35
    public string SwitchBtnPosition { get; set; } = "RightCenter";   // RightCenter | LeftCenter | RightTop | RightBottom
    public double SwitchBtnScale { get; set; } = 1.0;                // 0.80..1.35
    public string TopHudPosition { get; set; } = "TopStandard";      // TopStandard | TopSwapped | BottomCorners
    public double TopHudScale { get; set; } = 1.0;                   // 0.75..1.35

    // ClassIsland IPC & Top HUD Overlay
    public bool EnableClassIslandSync { get; set; } = true;
    public int ClassIslandBridgePort { get; set; } = 41952;
    public bool ShowTopClock { get; set; } = true;
    public bool ShowClockSeconds { get; set; } = false;
    public bool ShowClockDate { get; set; } = true;
    public bool ShowTopCourse { get; set; } = true;
    public bool ShowCourseCountdown { get; set; } = true;
    public bool ShowNextCourse { get; set; } = true;
    public bool ShowCourseTeacher { get; set; } = false;
    public double TopHudOpacity { get; set; } = 0.88;

    // Window & Fullscreen Anti-Hijack (Huorong / ClassIsland) + Adaptive Hardware Performance & Real Benchmark Studio
    public bool StartInFullscreen { get; set; } = true;
    public bool AutoReassertFullscreen { get; set; } = true;
    /// <summary>Auto | UltraLight | Balanced | HighPerformance | Extreme | Custom</summary>
    public string PerformanceMode { get; set; } = "Auto";
    public string LastBenchmarkedHardwareId { get; set; } = "";
    public bool SuppressNewDeviceBenchmarkPrompt { get; set; } = false;
    public Hardware.BenchmarkResultRecord? LastBenchmarkResult { get; set; }

    // Granular Runtime Performance Controls (auto-configured by benchmark, freely customizable!)
    public bool EnableInkGpuCache { get; set; } = true;
    public string InkRenderBackend { get; set; } = "Auto"; // "Auto" (Direct2D 1.1 GPU优先) | "Direct2D" | "Wpf"
    public int InkCacheMaxTextureDim { get; set; } = 3072; // 1600 | 2048 | 2560 | 3072 | 3584 | 4096
    public int InkCacheMinStrokes { get; set; } = 8;       // 4 | 8 | 12 | 16 | 24
    public bool EnableLowLatencySyncInk { get; set; } = true;
    /// <summary>Fine (0.55px) | Standard (0.75px) | PowerSave (1.05px)</summary>
    public string InkSampleSpacingMode { get; set; } = "Standard";
    public bool EnableCameraStationaryPowerSave { get; set; } = true;
    /// <summary>Aggressive (1.5s->2fps) | Standard (2.2s->2fps) | Gentle (4.0s->5fps)</summary>
    public string CameraPowerSaveAggression { get; set; } = "Standard";
    /// <summary>Auto | LowQuality | Linear | Fant</summary>
    public string CameraScalingQuality { get; set; } = "Auto";
    public bool EnableCameraHardwareMft { get; set; } = true;
    public bool EnableTransitionAnimations { get; set; } = true;
    /// <summary>Fast (180px) | Standard (220px) | High (260px)</summary>
    public string PaperDetectorPrecision { get; set; } = "Standard";

    // Document Save, Photo Capture, Export & Auto-Save (defaults to Documents\OhiBoard)
    public string ExportDirectory { get; set; } = "";
    public string PhotoSaveDirectory { get; set; } = "";
    public bool AutoSaveEnabled { get; set; } = true;
    public int AutoSaveIntervalMinutes { get; set; } = 2;
    public int AutoSaveMaxKeep { get; set; } = 24;

    // Debug & Diagnostic Logging + Bottom-Left FPS Status HUD (lock-free async; Writing Smoothness remains Priority #1!)
    public bool EnableDebugLogging { get; set; } = false;
    public bool DebugLogInkEvents { get; set; } = true;
    public bool DebugLogCameraEvents { get; set; } = true;
    public bool DebugShowPerfHud { get; set; } = false;
    public double DebugPerfHudScale { get; set; } = 1.0; // 0.70 .. 1.60

    // Auto-Updater & China Mirror Acceleration
    public bool AutoCheckUpdates { get; set; } = true;
    /// <summary>Auto | ghfast | ghproxy_com | ghproxy_net | mirror_ghproxy | gh_llkk | direct | custom</summary>
    public string UpdateMirrorId { get; set; } = "Auto";
    public string CustomUpdateMirrorUrl { get; set; } = "";
    public string SkippedUpdateVersion { get; set; } = "";

    // Plugin System
    public List<string> DisabledPluginIds { get; set; } = new();

    private static string? _resolvedUserDataRoot;
    private static readonly object DataRootLock = new();

    /// <summary>
    /// All runtime data (config, logs, user plugins, plugin-configs) lives in &lt;InstallRoot&gt;\data\
    /// right alongside core\, libs\, plugins\, runtime\ — zero AppData clutter!
    /// Falls back gracefully to %LOCALAPPDATA%\OhiBoard ONLY if the program folder is read-only.
    /// </summary>
    public static string UserDataRoot
    {
        get
        {
            if (_resolvedUserDataRoot != null) return _resolvedUserDataRoot;
            lock (DataRootLock)
            {
                if (_resolvedUserDataRoot != null) return _resolvedUserDataRoot;

                string localDataDir = Path.Combine(InstallRootDir, "data");
                if (TryEnsureWritableDirectory(localDataDir))
                {
                    MigrateLegacyAppDataIfEmpty(localDataDir);
                    _resolvedUserDataRoot = localDataDir;
                    return _resolvedUserDataRoot;
                }

                string fallback = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "OhiBoard");
                Directory.CreateDirectory(fallback);
                _resolvedUserDataRoot = fallback;
                return _resolvedUserDataRoot;
            }
        }
    }

    private static bool TryEnsureWritableDirectory(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write_test");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void MigrateLegacyAppDataIfEmpty(string localDataDir)
    {
        try
        {
            string localSettings = Path.Combine(localDataDir, "config", "settings.json");
            if (File.Exists(localSettings)) return;

            // Check legacy portable root config\ first, then legacy %LOCALAPPDATA%\OhiBoard
            string legacyPortableSettings = Path.Combine(InstallRootDir, "config", "settings.json");
            if (File.Exists(legacyPortableSettings))
            {
                Directory.CreateDirectory(Path.Combine(localDataDir, "config"));
                CopyDirIfMissing(Path.Combine(InstallRootDir, "config"), Path.Combine(localDataDir, "config"));
                return;
            }

            string legacyAppData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OhiBoard");
            if (Directory.Exists(legacyAppData) &&
                !legacyAppData.Equals(localDataDir, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string sub in new[] { "config", "plugins", "plugin-configs" })
                {
                    string src = Path.Combine(legacyAppData, sub);
                    if (Directory.Exists(src))
                    {
                        CopyDirIfMissing(src, Path.Combine(localDataDir, sub));
                    }
                }
            }
        }
        catch { }
    }

    private static void CopyDirIfMissing(string src, string dst)
    {
        try
        {
            Directory.CreateDirectory(dst);
            foreach (string f in Directory.GetFiles(src))
            {
                string target = Path.Combine(dst, Path.GetFileName(f));
                if (!File.Exists(target)) File.Copy(f, target, overwrite: false);
            }
            foreach (string d in Directory.GetDirectories(src))
            {
                CopyDirIfMissing(d, Path.Combine(dst, Path.GetFileName(d)));
            }
        }
        catch { }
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

    public static string BuiltinPluginsDir => Path.Combine(InstallRootDir, "plugins");

    public static string UserPluginsDir
    {
        get
        {
            string dir = Path.Combine(UserDataRoot, "plugins");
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

    public string ResolveSaveDirectory()
    {
        if (!string.IsNullOrWhiteSpace(ExportDirectory))
        {
            Directory.CreateDirectory(ExportDirectory);
            return ExportDirectory;
        }
        string dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "OhiBoard");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string ResolveAutoSaveDirectory()
    {
        string dir = Path.Combine(ResolveSaveDirectory(), "AutoSave");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string ResolveExportDirectory() => ResolveSaveDirectory();

    public string ResolvePhotoDirectory()
    {
        if (!string.IsNullOrWhiteSpace(PhotoSaveDirectory))
        {
            Directory.CreateDirectory(PhotoSaveDirectory);
            return PhotoSaveDirectory;
        }
        string dir = Path.Combine(ResolveSaveDirectory(), "Photos");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
