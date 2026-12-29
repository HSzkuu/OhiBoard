using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace OhiBoard.ClassIslandPlugin.Services;

public sealed class PluginConfig
{
    public string CustomExePath { get; set; } = "";
    public int BridgePort { get; set; } = 41952;
}

public static class OhiBoardBridgeHelper
{
    public static string ResolveSharedConfigDir()
    {
        // Prefer OhiBoard's unified sibling data\config\ directory (no AppData clutter!)
        string? installRoot = TryFindInstalledRoot();
        if (!string.IsNullOrEmpty(installRoot))
        {
            string dataCfg = Path.Combine(installRoot, "data", "config");
            if (TryEnsureWritableDir(dataCfg)) return dataCfg;
        }

        // Next prefer plugin's own directory\data\config\
        try
        {
            string? pluginDir = Path.GetDirectoryName(typeof(OhiBoardBridgeHelper).Assembly.Location);
            if (!string.IsNullOrEmpty(pluginDir))
            {
                string localCfg = Path.Combine(pluginDir, "data", "config");
                if (TryEnsureWritableDir(localCfg)) return localCfg;
            }
        }
        catch { }

        // Fallback only when both are read-only
        string fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OhiBoard", "config");
        try { Directory.CreateDirectory(fallback); } catch { }
        return fallback;
    }

    private static string? TryFindInstalledRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OhiBoard");
                if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                {
                    return loc.TrimEnd('\\', '/');
                }
            }
            catch { }
        }
        string pfRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OhiBoard");
        if (Directory.Exists(pfRoot)) return pfRoot;
        return null;
    }

    private static bool TryEnsureWritableDir(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, $".ci_probe_{Environment.ProcessId}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ConfigPath => Path.Combine(ResolveSharedConfigDir(), "classisland_plugin.json");

    public static PluginConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<PluginConfig>(File.ReadAllText(ConfigPath));
                if (cfg != null) return cfg;
            }
        }
        catch { }
        return new PluginConfig();
    }

    public static void SaveConfig(PluginConfig cfg)
    {
        try
        {
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static string? ResolveOhiBoardExePath()
    {
        var cfg = LoadConfig();
        if (!string.IsNullOrWhiteSpace(cfg.CustomExePath) && File.Exists(cfg.CustomExePath))
        {
            return cfg.CustomExePath;
        }

        // 1. Check standard install locations
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] candidates =
        [
            Path.Combine(pf, "OhiBoard", "app", "OhiBoard.exe"),
            Path.Combine(pf, "OhiBoard", "OhiBoard.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OhiBoard", "OhiBoard.exe")
        ];
        foreach (string c in candidates)
        {
            if (File.Exists(c)) return c;
        }

        // 2. Check Uninstall registry InstallLocation (Windows)
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OhiBoard");
                if (key?.GetValue("InstallLocation") is string loc && !string.IsNullOrWhiteSpace(loc))
                {
                    string appExe = Path.Combine(loc, "app", "OhiBoard.exe");
                    if (File.Exists(appExe)) return appExe;
                    string rootExe = Path.Combine(loc, "OhiBoard.exe");
                    if (File.Exists(rootExe)) return rootExe;
                }
            }
            catch { }
        }

        return null;
    }

    public static bool LaunchOhiBoard(bool openCamera)
    {
        string? exe = ResolveOhiBoardExePath();
        if (string.IsNullOrEmpty(exe)) return false;

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = openCamera ? "--camera" : "",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Returns true if OhiBoard has a visible, non-minimized window on screen.
    /// Used by the native ClassIsland rule "ohiboard.isRunning" to reliably hide ClassIsland
    /// even when security software popups briefly steal foreground focus!
    /// </summary>
    public static bool IsOhiBoardVisibleOnScreen()
    {
        try
        {
            var procs = Process.GetProcessesByName("OhiBoard");
            if (procs.Length == 0) return false;

            if (!OperatingSystem.IsWindows()) return true;

            foreach (var p in procs)
            {
                try
                {
                    IntPtr h = p.MainWindowHandle;
                    if (h != IntPtr.Zero && IsWindowVisible(h) && !IsIconic(h))
                    {
                        return true;
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return false;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);
}
