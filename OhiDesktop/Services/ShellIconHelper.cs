using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using OhiDesktop.Models;

namespace OhiDesktop.Services;

public static class ShellIconHelper
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, out SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly Dictionary<string, BitmapSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    public static BitmapSource? ExtractIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (IconCache.TryGetValue(path, out var cached)) return cached;

        BitmapSource? result = null;
        try
        {
            uint flags = SHGFI_ICON | SHGFI_LARGEICON;
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                flags |= SHGFI_USEFILEATTRIBUTES;
            }
            IntPtr res = SHGetFileInfo(path, FILE_ATTRIBUTE_NORMAL, out SHFILEINFO shinfo, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
            if (res != IntPtr.Zero && shinfo.hIcon != IntPtr.Zero)
            {
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHIcon(
                        shinfo.hIcon,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    src.Freeze();
                    result = src;
                }
                finally
                {
                    DestroyIcon(shinfo.hIcon);
                }
            }
        }
        catch { }

        IconCache[path] = result;
        return result;
    }

    public static void LaunchApp(string targetPath, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return;
        var psi = new ProcessStartInfo
        {
            FileName = targetPath,
            Arguments = arguments ?? "",
            UseShellExecute = true
        };
        try
        {
            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                psi.WorkingDirectory = dir;
            }
        }
        catch { }
        Process.Start(psi);
    }

    public static void OpenThisPc()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "shell:MyComputerFolder",
                UseShellExecute = true
            });
        }
        catch { }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            if (enable)
            {
                string? exe = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exe))
                {
                    key.SetValue("OhiDesktop", $"\"{exe}\"");
                }
            }
            else
            {
                key.DeleteValue("OhiDesktop", throwOnMissingValue: false);
            }
        }
        catch { }
    }

    public static List<PinnedAppItem> CreateDefaultClassroomApps()
    {
        var list = new List<PinnedAppItem>();
        void TryAdd(string name, params string[] paths)
        {
            foreach (string p in paths)
            {
                string expanded = Environment.ExpandEnvironmentVariables(p);
                if (File.Exists(expanded))
                {
                    list.Add(new PinnedAppItem { Name = name, TargetPath = expanded });
                    return;
                }
            }
        }

        TryAdd("浏览器",
            @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\Google\Chrome\Application\chrome.exe");

        TryAdd("WPS / PPT",
            @"%LocalAppData%\Kingsoft\WPS Office\ksolaunch.exe",
            @"%ProgramFiles%\Microsoft Office\root\Office16\POWERPNT.EXE",
            @"%ProgramFiles(x86)%\Microsoft Office\root\Office16\POWERPNT.EXE");

        TryAdd("记事本", @"%SystemRoot%\System32\notepad.exe");
        TryAdd("计算器", @"%SystemRoot%\System32\calc.exe");
        return list;
    }

    public static List<PinnedAppItem> DiscoverInstalledApps()
    {
        var found = new List<PinnedAppItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfExists(string name, string path)
        {
            string exp = Environment.ExpandEnvironmentVariables(path);
            if (File.Exists(exp) && seen.Add(exp))
            {
                found.Add(new PinnedAppItem { Name = name, TargetPath = exp });
            }
        }

        // Common classroom & Windows built-in apps
        AddIfExists("Microsoft Edge", @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe");
        AddIfExists("Microsoft Edge", @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe");
        AddIfExists("Chrome 浏览器", @"%ProgramFiles%\Google\Chrome\Application\chrome.exe");
        AddIfExists("WPS Office", @"%LocalAppData%\Kingsoft\WPS Office\ksolaunch.exe");
        AddIfExists("PowerPoint", @"%ProgramFiles%\Microsoft Office\root\Office16\POWERPNT.EXE");
        AddIfExists("PowerPoint", @"%ProgramFiles(x86)%\Microsoft Office\root\Office16\POWERPNT.EXE");
        AddIfExists("Word 文档", @"%ProgramFiles%\Microsoft Office\root\Office16\WINWORD.EXE");
        AddIfExists("Excel 表格", @"%ProgramFiles%\Microsoft Office\root\Office16\EXCEL.EXE");
        AddIfExists("记事本", @"%SystemRoot%\System32\notepad.exe");
        AddIfExists("计算器", @"%SystemRoot%\System32\calc.exe");
        AddIfExists("画图", @"%SystemRoot%\System32\mspaint.exe");
        AddIfExists("命令提示符", @"%SystemRoot%\System32\cmd.exe");

        // Scan Desktop & Start Menu shortcuts (.lnk)
        string[] dirs =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs")
        ];
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                foreach (string lnk in Directory.GetFiles(dir, "*.lnk", SearchOption.TopDirectoryOnly).Take(25))
                {
                    string name = Path.GetFileNameWithoutExtension(lnk);
                    if (name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("卸载", StringComparison.OrdinalIgnoreCase)) continue;
                    if (seen.Add(lnk))
                    {
                        found.Add(new PinnedAppItem { Name = name, TargetPath = lnk });
                    }
                }
            }
            catch { }
        }

        return found;
    }
}
