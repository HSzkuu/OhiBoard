using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace OhiDesktop.Services;

public sealed class UsbQuickFile
{
    public string FullPath { get; init; } = "";
    public string Name { get; init; } = "";
    public string Extension { get; init; } = "";
}

public sealed class UsbDriveInfoItem
{
    public string RootPath { get; init; } = "";       // e.g. "E:\"
    public string DriveLetter { get; init; } = "";    // e.g. "E:"
    public string VolumeLabel { get; init; } = "";    // e.g. "教学U盘"
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public double UsedPercent => TotalBytes > 0 ? Math.Clamp((double)(TotalBytes - FreeBytes) / TotalBytes * 100.0, 0, 100) : 0;
    public string DisplayTitle => string.IsNullOrWhiteSpace(VolumeLabel) ? $"可移动磁盘 ({DriveLetter})" : $"{VolumeLabel} ({DriveLetter})";
    public string SpaceSummary => $"可用 {FormatGb(FreeBytes)} / 共 {FormatGb(TotalBytes)}";
    public List<UsbQuickFile> QuickFiles { get; init; } = new();

    private static string FormatGb(long bytes)
    {
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):0.#} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.#} GB";
    }
}

/// <summary>
/// Real-time removable USB drive detector + native Win32 safe eject engine.
/// </summary>
public static class UsbDriveService
{
    private static readonly HashSet<string> ClassroomDocExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ppt", ".pptx", ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ohib", ".mp4", ".png", ".jpg"
    };

    public static List<UsbDriveInfoItem> GetRemovableDrives()
    {
        var result = new List<UsbDriveInfoItem>();
        string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Removable && d.DriveType != DriveType.Fixed) continue;
                if (!d.IsReady) continue;

                // Many modern USB flash drives (SanDisk/Kingston/Samsung/Ventoy) and ALL portable USB SSDs
                // report DriveType.Fixed instead of Removable! Query actual hardware BusType via IOCTL_STORAGE_QUERY_PROPERTY!
                bool isUsb = d.DriveType == DriveType.Removable;
                if (!isUsb)
                {
                    if (string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    isUsb = IsExternalUsbOrCardBus(d.Name);
                }
                if (!isUsb) continue;

                string letter = d.Name.TrimEnd('\\');
                var quickFiles = new List<UsbQuickFile>();
                try
                {
                    foreach (string f in Directory.EnumerateFiles(d.RootDirectory.FullName, "*.*", SearchOption.TopDirectoryOnly))
                    {
                        string ext = Path.GetExtension(f);
                        if (!ClassroomDocExts.Contains(ext)) continue;
                        string fn = Path.GetFileName(f);
                        if (fn.StartsWith("~$") || fn.StartsWith('.')) continue;
                        quickFiles.Add(new UsbQuickFile
                        {
                            FullPath = f,
                            Name = fn,
                            Extension = ext.TrimStart('.').ToUpperInvariant()
                        });
                        if (quickFiles.Count >= 6) break;
                    }
                }
                catch { }

                result.Add(new UsbDriveInfoItem
                {
                    RootPath = d.RootDirectory.FullName,
                    DriveLetter = letter,
                    VolumeLabel = d.VolumeLabel ?? "",
                    TotalBytes = d.TotalSize,
                    FreeBytes = d.AvailableFreeSpace,
                    QuickFiles = quickFiles
                });
            }
        }
        catch { }
        return result;
    }

    /// <summary>
    /// Queries STORAGE_DEVICE_DESCRIPTOR via metadata-only handle (dwDesiredAccess = 0, works WITHOUT Admin!).
    /// Returns true if the volume sits on USB (BusType=7), SD (12), MMC (13), or reports RemovableMedia=1.
    /// </summary>
    private static bool IsExternalUsbOrCardBus(string driveRoot)
    {
        string letter = driveRoot.TrimEnd('\\', ':');
        if (string.IsNullOrWhiteSpace(letter)) return false;

        IntPtr h = CreateFile(
            $@"\\.\{letter}:",
            0, // Metadata-only query access: requires ZERO admin rights!
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (h == INVALID_HANDLE_VALUE) return false;
        try
        {
            byte[] query = new byte[12]; // PropertyId=0 (StorageDeviceProperty), QueryType=0 (PropertyStandardQuery)
            byte[] output = new byte[1024];
            GCHandle hIn = GCHandle.Alloc(query, GCHandleType.Pinned);
            GCHandle hOut = GCHandle.Alloc(output, GCHandleType.Pinned);
            try
            {
                if (DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY,
                        hIn.AddrOfPinnedObject(), (uint)query.Length,
                        hOut.AddrOfPinnedObject(), (uint)output.Length,
                        out uint returned, IntPtr.Zero) && returned >= 32)
                {
                    bool removableMedia = output[10] != 0;
                    int busType = BitConverter.ToInt32(output, 28);
                    // BusTypeUsb = 7, BusTypeSd = 12, BusTypeMmc = 13
                    return removableMedia || busType == 7 || busType == 12 || busType == 13;
                }
            }
            finally
            {
                hIn.Free();
                hOut.Free();
            }
        }
        catch { }
        finally
        {
            CloseHandle(h);
        }
        return false;
    }

    public static void OpenDrive(string rootPath)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{rootPath}\"",
                UseShellExecute = true
            });
        }
        catch { }
    }

    /// <summary>
    /// Safely locks, dismounts, and ejects a removable USB volume via native Win32 DeviceIoControl.
    /// </summary>
    public static (bool Success, string Message) SafeEject(string driveLetter)
    {
        string letter = driveLetter.TrimEnd('\\', ':');
        if (string.IsNullOrWhiteSpace(letter)) return (false, "无效盘符");

        string devicePath = $@"\\.\{letter}:";
        IntPtr handle = CreateFile(
            devicePath,
            GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle == INVALID_HANDLE_VALUE)
        {
            // Fallback for non-admin users / USB Fixed SSDs: invoke Windows Shell native Eject verb!
            if (TryShellEject(letter))
            {
                return (true, $"已请求系统安全弹出 {letter}: 盘");
            }
            return (false, $"无法直接卸载 {letter}: 盘（可能正被占用，请关闭课件后重试）");
        }

        try
        {
            // Retry lock a few times in case Explorer just released it
            bool locked = false;
            for (int i = 0; i < 4; i++)
            {
                if (DeviceIoControl(handle, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
                {
                    locked = true;
                    break;
                }
                Thread.Sleep(150);
            }

            if (!locked)
            {
                return (false, $"{letter}: 盘正被其他程序使用，请关闭课件后再弹出");
            }

            DeviceIoControl(handle, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);

            byte[] prevent = [0]; // FALSE = allow removal
            IntPtr pBuf = Marshal.AllocHGlobal(1);
            try
            {
                Marshal.Copy(prevent, 0, pBuf, 1);
                DeviceIoControl(handle, IOCTL_STORAGE_MEDIA_REMOVAL, pBuf, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
            finally
            {
                Marshal.FreeHGlobal(pBuf);
            }

            bool ejected = DeviceIoControl(handle, IOCTL_STORAGE_EJECT_MEDIA, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            return ejected
                ? (true, $"已安全弹出 {letter}: 盘，现在可以拔出 U 盘")
                : (true, $"已卸载 {letter}: 盘文件系统，现在可以安全拔出");
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static bool TryShellEject(string letter)
    {
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return false;
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell == null) return false;
            dynamic? ns = shell.NameSpace(17); // ssfDRIVES (This PC)
            dynamic? item = ns?.ParseName($"{letter}:\\");
            if (item == null) return false;
            item.InvokeVerb("Eject");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    private const uint FSCTL_LOCK_VOLUME = 0x00090018;
    private const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    private const uint IOCTL_STORAGE_MEDIA_REMOVAL = 0x002D4804;
    private const uint IOCTL_STORAGE_EJECT_MEDIA = 0x002D4808;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(IntPtr hDevice, uint dwIoControlCode, IntPtr lpInBuffer, uint nInBufferSize, IntPtr lpOutBuffer, uint nOutBufferSize, out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);
}
