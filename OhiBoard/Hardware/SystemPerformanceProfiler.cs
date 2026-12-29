using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace OhiBoard.Hardware;

public enum PerformanceTier
{
    LowPower = 0,
    Balanced = 1,
    HighPerformance = 2
}

public sealed record SystemHardwareProfile(
    PerformanceTier Tier,
    string TierLabel,
    string CpuName,
    int LogicalCores,
    double TotalRamGb,
    int RecommendedWidth,
    int RecommendedHeight,
    int MaxPixelBudget,
    double MinPreferredFps,
    string SummaryText);

/// <summary>
/// Profiles local classroom PC hardware (CPU brand/tier, logical thread count, total RAM)
/// using zero-dependency Win32 &amp; Registry calls to automatically choose the smoothest 4:3 document camera resolution.
/// </summary>
public static class SystemPerformanceProfiler
{
    private static readonly Lazy<SystemHardwareProfile> CachedProfile = new(DetectCore);

    public static SystemHardwareProfile Current => CachedProfile.Value;

    public static CameraResolutionOption? PickBestResolution(IReadOnlyList<CameraResolutionOption> supported)
    {
        if (supported == null || supported.Count == 0) return null;
        var profile = Current;

        // Prefer smooth >= MinPreferredFps modes within pixel budget, favoring native 4:3 A4 document aspect ratio
        CameraResolutionOption? best = null;
        double bestScore = double.NegativeInfinity;
        double targetPixels = (double)profile.RecommendedWidth * profile.RecommendedHeight;

        foreach (var opt in supported)
        {
            long px = (long)opt.Width * opt.Height;
            if (px <= 0) continue;

            double score = 0;

            // 1. Frame rate smoothness is king for interactive teaching (penalize sluggish <20fps streams heavily!)
            if (opt.Fps >= profile.MinPreferredFps) score += 220;
            else if (opt.Fps >= 20) score += 120;
            else if (opt.Fps >= 15) score -= 80;
            else score -= 320;

            // 2. Native 4:3 document camera ratio bonus (matches A4/B5 test papers)
            double aspect = (double)opt.Width / Math.Max(1, opt.Height);
            if (Math.Abs(aspect - 4.0 / 3.0) < 0.06) score += 110;
            else if (Math.Abs(aspect - 16.0 / 9.0) < 0.06) score += 45;

            // 3. Hardware pixel budget adherence
            if (px <= profile.MaxPixelBudget)
            {
                double ratio = px / Math.Max(1.0, targetPixels);
                // Peak right around RecommendedWidth x RecommendedHeight
                double closeness = 1.0 - Math.Min(1.5, Math.Abs(Math.Log2(Math.Max(0.125, ratio))));
                score += closeness * 160;
            }
            else
            {
                double overRatio = (double)px / Math.Max(1, profile.MaxPixelBudget);
                score -= 180 * overRatio;
            }

            // 4. Hardware-friendly format bonus (MJPEG/NV12 at high res; YUY2 at >1080p saturates USB 2.0 bandwidth)
            if (opt.NativeFormat.Equals("MJPEG", StringComparison.OrdinalIgnoreCase) ||
                opt.NativeFormat.Equals("NV12", StringComparison.OrdinalIgnoreCase))
            {
                score += 24;
            }
            else if (opt.NativeFormat.Equals("YUY2", StringComparison.OrdinalIgnoreCase) && px > 1_300_000)
            {
                score -= 35;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = opt;
            }
        }

        return best;
    }

    private static SystemHardwareProfile DetectCore()
    {
        string cpuName = ReadCpuBrandString();
        int cores = Math.Max(1, Environment.ProcessorCount);
        double ramGb = ReadTotalRamGb();

        bool isUltraLowCpu =
            cpuName.Contains("Celeron", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Pentium", StringComparison.OrdinalIgnoreCase) ||
            cpuName.Contains("Atom", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(cpuName, @"\b(N\d{2,4}|J\d{4}|i3-[1-9]\d{3})\b", RegexOptions.IgnoreCase);

        bool isModernHighCpu =
            Regex.IsMatch(cpuName, @"\b(i[579]-1[2-9]\d{2,3}|Ultra\s+[579]|Ryzen\s+[579]\s+[5-9]\d{3})\b", RegexOptions.IgnoreCase) ||
            cpuName.Contains("Xeon", StringComparison.OrdinalIgnoreCase);

        PerformanceTier tier;
        if (isUltraLowCpu || cores <= 4 || ramGb < 6.5)
        {
            tier = PerformanceTier.LowPower;
        }
        else if ((cores >= 12 && ramGb >= 14.5) || (isModernHighCpu && cores >= 10 && ramGb >= 14.5))
        {
            tier = PerformanceTier.HighPerformance;
        }
        else
        {
            tier = PerformanceTier.Balanced;
        }

        return tier switch
        {
            PerformanceTier.LowPower => new SystemHardwareProfile(
                tier,
                "轻量流畅档",
                cpuName,
                cores,
                ramGb,
                1280,
                960,
                1_350_000,
                24.0,
                $"本机：{ShortCpuName(cpuName)} · {cores}线程 · {ramGb:0.#}GB 内存 → 自动推荐 1280×960 [4:3]（轻量流畅档）"),

            PerformanceTier.HighPerformance => new SystemHardwareProfile(
                tier,
                "高清高画质档",
                cpuName,
                cores,
                ramGb,
                2048,
                1536,
                5_100_000,
                24.0,
                $"本机：{ShortCpuName(cpuName)} · {cores}线程 · {ramGb:0.#}GB 内存 → 自动推荐 2048×1536 [4:3]（高清高画质档）"),

            _ => new SystemHardwareProfile(
                tier,
                "教室均衡档",
                cpuName,
                cores,
                ramGb,
                1600,
                1200,
                2_200_000,
                24.0,
                $"本机：{ShortCpuName(cpuName)} · {cores}线程 · {ramGb:0.#}GB 内存 → 自动推荐 1600×1200 [4:3]（教室均衡档）")
        };
    }

    private static string ReadCpuBrandString()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? name = key?.GetValue("ProcessorNameString") as string;
            if (!string.IsNullOrWhiteSpace(name))
            {
                return Regex.Replace(name.Trim(), @"\s+", " ");
            }
        }
        catch { }
        return "Unknown CPU";
    }

    private static string ShortCpuName(string raw)
    {
        string s = raw
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("CPU", "", StringComparison.OrdinalIgnoreCase)
            .Replace("Processor", "", StringComparison.OrdinalIgnoreCase)
            .Replace("12th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("13th Gen ", "", StringComparison.OrdinalIgnoreCase)
            .Replace("14th Gen ", "", StringComparison.OrdinalIgnoreCase);
        int atIdx = s.IndexOf('@');
        if (atIdx > 0) s = s[..atIdx];
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 34 ? s[..34] : s;
    }

    private static double ReadTotalRamGb()
    {
        try
        {
            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem))
            {
                return mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            }
        }
        catch { }
        return 8.0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
}
