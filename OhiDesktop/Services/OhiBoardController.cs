using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace OhiDesktop.Services;

/// <summary>
/// Locates OhiBoard.exe and provides true one-tap Toggle (Launch / Bring to Front / Minimize to Desktop)
/// as well as instant Document Camera launch (--camera).
/// </summary>
public static class OhiBoardController
{
    public static string? ResolveOhiBoardPath(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "OhiBoard.exe"),
            Path.Combine(baseDir, "..", "OhiBoard.exe"),
            Path.Combine(baseDir, "..", "OhiBoard", "dist-clean", "OhiBoard.exe"),
            Path.Combine(baseDir, "..", "..", "..", "..", "OhiBoard", "dist-clean", "OhiBoard.exe"),
            @"C:\Program Files\OhiBoard\OhiBoard.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OhiBoard", "OhiBoard.exe"),
            @"D:\tic_dump\OhiBoard\dist-clean\OhiBoard.exe"
        ];

        foreach (string c in candidates)
        {
            try
            {
                string full = Path.GetFullPath(c);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    public static bool IsOhiBoardRunning(out IntPtr mainHwnd)
    {
        mainHwnd = IntPtr.Zero;
        try
        {
            foreach (var p in Process.GetProcessesByName("OhiBoard"))
            {
                if (p.MainWindowHandle != IntPtr.Zero)
                {
                    mainHwnd = p.MainWindowHandle;
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    public static bool IsOhiBoardForeground(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        return !IsIconic(hwnd) && GetForegroundWindow() == hwnd;
    }

    /// <summary>
    /// True whiteboard switch:
    /// - Not running -> launches OhiBoard
    /// - Running & minimized / behind other windows -> restores & activates foreground
    /// - Running & already on screen -> minimizes OhiBoard back to desktop!
    /// </summary>
    public static (bool Ok, string Status) ToggleWhiteboard(string? configuredPath)
    {
        if (IsOhiBoardRunning(out IntPtr hwnd))
        {
            if (IsIconic(hwnd) || GetForegroundWindow() != hwnd)
            {
                ShowWindow(hwnd, SW_RESTORE);
                SetForegroundWindow(hwnd);
                return (true, "已切换到 OhiBoard 白板");
            }
            else
            {
                ShowWindow(hwnd, SW_MINIMIZE);
                return (true, "已收起 OhiBoard 白板至桌面");
            }
        }

        string? exe = ResolveOhiBoardPath(configuredPath);
        if (string.IsNullOrEmpty(exe))
        {
            return (false, "未找到 OhiBoard.exe，请在设置中指定路径");
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            return (true, "正在启动 OhiBoard 无限白板...");
        }
        catch (Exception ex)
        {
            return (false, "启动 OhiBoard 失败: " + ex.Message);
        }
    }

    public static (bool Ok, string Status) OpenCameraMode(string? configuredPath)
    {
        string? exe = ResolveOhiBoardPath(configuredPath);
        if (string.IsNullOrEmpty(exe))
        {
            return (false, "未找到 OhiBoard.exe，请在设置中指定路径");
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = "--camera",
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
                UseShellExecute = true
            });
            return (true, "正在唤出 OhiBoard 高拍展台...");
        }
        catch (Exception ex)
        {
            return (false, "唤出展台失败: " + ex.Message);
        }
    }

    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
