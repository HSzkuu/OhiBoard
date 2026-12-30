using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using OhiBoard.Hardware;

namespace OhiBoard.RenderBench;

public sealed record BenchRunReport(
    string Timestamp,
    string CommitSha,
    string Backend,
    int RunIndex,
    int InternalWidth,
    int InternalHeight,
    int OutputWidth,
    int OutputHeight,
    int MaxFrameLatency,
    double DurationSec,
    string Cpu,
    string Gpu,
    double RamGb,
    string Display,
    double DisplayHz,
    string OsVersion,
    string DotNetVersion,
    List<ScenarioMetrics> Scenarios);

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--test-boundaries", StringComparison.OrdinalIgnoreCase)))
        {
            return RunBoundaryMode(args);
        }
        if (args.Any(a => a.Equals("--merge-dir", StringComparison.OrdinalIgnoreCase)))
        {
            string dir = GetArg(args, "--merge-dir", ".");
            MergeReports(dir);
            return 0;
        }

        string backendArg = GetArg(args, "--backend", "SwapChain");
        string internalRes = GetArg(args, "--internal-res", "2560x1440");
        string outputRes = GetArg(args, "--output-res", "native");
        int maxLatency = int.TryParse(GetArg(args, "--latency", "1"), out int l) ? Math.Clamp(l, 1, 3) : 1;
        double durationSec = double.TryParse(GetArg(args, "--duration-sec", "4"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? Math.Clamp(d, 1.5, 120.0) : 4.0;
        int runIdx = int.TryParse(GetArg(args, "--run-index", "1"), out int ri) ? ri : 1;
        string outDir = GetArg(args, "--out-dir", Path.Combine(Path.GetTempPath(), "OhiBoard_RenderBench"));
        string commitSha = GetArg(args, "--commit", "unknown");

        ParseRes(internalRes, 2560, 1440, out int intW, out int intH);
        var prof = SystemPerformanceProfiler.Current;
        int defOutW = Math.Max(1280, prof.Display.PhysicalWidth);
        int defOutH = Math.Max(720, prof.Display.PhysicalHeight);
        int outW = defOutW, outH = defOutH;
        if (!outputRes.Equals("native", StringComparison.OrdinalIgnoreCase))
        {
            ParseRes(outputRes, defOutW, defOutH, out outW, out outH);
        }

        Directory.CreateDirectory(outDir);

        var opts = new BenchOptions(
            BackendName: backendArg,
            InternalWidth: intW,
            InternalHeight: intH,
            OutputWidth: outW,
            OutputHeight: outH,
            MaxFrameLatency: maxLatency,
            DurationSec: durationSec,
            OutputDir: outDir,
            RunIndex: runIdx);

        using IBoardBenchBackend backend = backendArg.ToLowerInvariant() switch
        {
            "wpf" => new WpfOrD2DBenchBackend("Wpf"),
            "d2d" or "direct2d" => new WpfOrD2DBenchBackend("Direct2D"),
            "swapchain" or "swapchain-l2" => new SwapChainD2DBackend(),
            _ => throw new ArgumentException($"Unknown backend: {backendArg}. Expected Wpf, D2D, or SwapChain.")
        };

        Console.WriteLine($"=== OhiBoard.RenderBench | Backend={backendArg} (L={maxLatency}) | Run={runIdx} | Internal={intW}x{intH} | Output={outW}x{outH} | Dur={durationSec:0.#}s ===");
        Console.WriteLine($"HW: CPU={prof.CpuName} | GPU={prof.PrimaryGpu.Name} | RAM={prof.TotalRamGb:0.0}GB | Display={prof.Display.PhysicalWidth}x{prof.Display.PhysicalHeight}@{prof.Display.ExactHz:0.##}Hz (DPI {prof.Display.DpiScale * 100:0}%)");

        backend.Initialize(opts);

        // Warmup pass (not recorded)
        double dpi = Math.Max(1.0, prof.Display.DpiScale);
        double logicalW = Math.Clamp(outW / dpi, 800, 3840);
        double logicalH = Math.Clamp(outH / dpi, 600, 2160);
        var warmupSuite = ReplayTraceGenerator.BuildStandardSuite(logicalW, logicalH, 1.5);
        backend.RunScenario(warmupSuite[1], rawCsvPath: null);

        var suite = ReplayTraceGenerator.BuildStandardSuite(logicalW, logicalH, durationSec);
        var results = new List<ScenarioMetrics>(suite.Count);
        string csvDir = Path.Combine(outDir, "csv");
        Directory.CreateDirectory(csvDir);

        foreach (var sc in suite)
        {
            string csvPath = Path.Combine(csvDir, $"{backend.Name}_r{runIdx}_{sc.Id}.csv");
            var m = backend.RunScenario(sc, csvPath);
            results.Add(m);
            Console.WriteLine(
                $"[{backend.Name,-12}] {sc.Id,-20} | FPS={m.AvgFps,5:0.0} | Frame P50/P95/P99/Max={BenchStats.Fmt(m.FrameP50Ms)}/{BenchStats.Fmt(m.FrameP95Ms)}/{BenchStats.Fmt(m.FrameP99Ms)}/{BenchStats.Fmt(m.FrameMaxMs)}ms (>25ms={m.OverBudget25Pct:0.0}%) | " +
                $"CommitP95={BenchStats.Fmt(m.CommitP95Ms)}ms | EraseP95={BenchStats.Fmt(m.EraseP95Ms)}ms | In2PresP95={BenchStats.Fmt(m.InputToPresentP95Ms)}ms | GpuP95={BenchStats.Fmt(m.GpuWorkP95Ms)}ms | " +
                $"WS={m.WorkingSetPeakMb:0}MB | Rebuilds={m.FullRebuildCount} | Sub/F={m.MaxSubmitsPerFrame}");
        }

        var report = new BenchRunReport(
            Timestamp: DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:ssK"),
            CommitSha: commitSha,
            Backend: backend.Name,
            RunIndex: runIdx,
            InternalWidth: intW,
            InternalHeight: intH,
            OutputWidth: outW,
            OutputHeight: outH,
            MaxFrameLatency: maxLatency,
            DurationSec: durationSec,
            Cpu: prof.CpuName,
            Gpu: prof.PrimaryGpu.Name,
            RamGb: prof.TotalRamGb,
            Display: $"{prof.Display.PhysicalWidth}x{prof.Display.PhysicalHeight} (DPI {prof.Display.DpiScale * 100:0}%)",
            DisplayHz: prof.Display.ExactHz,
            OsVersion: Environment.OSVersion.VersionString,
            DotNetVersion: Environment.Version.ToString(),
            Scenarios: results);

        string jsonPath = Path.Combine(outDir, $"run_{backend.Name}_r{runIdx}.json");
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, JsonOpts), new UTF8Encoding(false));
        Console.WriteLine($"Saved run report: {jsonPath}");
        return 0;
    }

    private static int RunBoundaryMode(string[] args)
    {
        string mode = GetArg(args, "--backend", "Direct2D");
        Console.WriteLine($"=== Phase 0 Stroke Boundary & Chunk-Promotion Verification ({mode}) ===");
        var res = BoundaryTests.RunAll(mode);
        int pass = 0, fail = 0;
        foreach (var r in res)
        {
            if (r.Passed) pass++; else fail++;
            Console.WriteLine($"[{(r.Passed ? "PASS" : "FAIL")}] {r.Name,-28} | {r.Detail}");
        }
        Console.WriteLine($"\nBOUNDARY TOTAL: {pass} PASSED, {fail} FAILED");
        return fail == 0 ? 0 : 1;
    }

    private static void MergeReports(string dir)
    {
        var files = Directory.GetFiles(dir, "run_*.json").OrderBy(f => f).ToList();
        var runs = new List<BenchRunReport>();
        foreach (var f in files)
        {
            var r = JsonSerializer.Deserialize<BenchRunReport>(File.ReadAllText(f), JsonOpts);
            if (r != null) runs.Add(r);
        }
        if (runs.Count == 0)
        {
            Console.WriteLine($"No run_*.json files found in {dir}");
            return;
        }

        var backends = runs.Select(r => r.Backend).Distinct().ToList();
        var scenarioIds = runs[0].Scenarios.Select(s => s.ScenarioId).ToList();
        var first = runs[0];

        var sb = new StringBuilder();
        sb.AppendLine("# OhiBoard.RenderBench 多后端实机对照报告");
        sb.AppendLine();
        sb.AppendLine("## 测试环境与配置");
        sb.AppendLine();
        sb.AppendLine("| 项目 | 配置 |");
        sb.AppendLine("|---|---|");
        sb.AppendLine($"| 生成时间 | {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} |");
        sb.AppendLine($"| Git 提交 | `{first.CommitSha}` |");
        sb.AppendLine($"| CPU / RAM | {first.Cpu} / {first.RamGb:0.0} GB |");
        sb.AppendLine($"| GPU | {first.Gpu} |");
        sb.AppendLine($"| 显示器 | {first.Display} @ {first.DisplayHz:0.##} Hz |");
        sb.AppendLine($"| 操作系统 / .NET | {first.OsVersion} / .NET {first.DotNetVersion} |");
        sb.AppendLine($"| 内部画布 / 输出窗口 | `{first.InternalWidth}×{first.InternalHeight}` / `{first.OutputWidth}×{first.OutputHeight}` |");
        sb.AppendLine($"| 轮次 / 每场景时长 | {runs.Count / Math.Max(1, backends.Count)} 轮轮换 / {first.DurationSec:0.#}s |");
        sb.AppendLine();

        sb.AppendLine("## 各后端中位数对照总表");
        sb.AppendLine();
        sb.AppendLine("| 场景 | 后端 | Avg FPS | Frame P50/P95/P99/Max (ms) | >25ms% | Live P95 | Commit P95/P99 | Erase P95 | In→Pres P50/P95 | GPU P95 | Peak WS (MB) | Est GPU (MB) | Rebuilds | MaxSub/F | CPU% |");
        sb.AppendLine("|---|---|---:|---|---:|---:|---|---:|---|---:|---:|---:|---:|---:|---:|");

        var summaryList = new List<object>();

        foreach (var scId in scenarioIds)
        {
            foreach (var b in backends)
            {
                var samples = runs
                    .Where(r => r.Backend == b)
                    .SelectMany(r => r.Scenarios)
                    .Where(s => s.ScenarioId == scId)
                    .ToList();
                if (samples.Count == 0) continue;

                static double Med(IEnumerable<double> vals)
                {
                    var arr = vals.Where(v => !double.IsNaN(v)).OrderBy(v => v).ToArray();
                    if (arr.Length == 0) return double.NaN;
                    return arr[arr.Length / 2];
                }

                double fps = Med(samples.Select(s => s.AvgFps));
                double fp50 = Med(samples.Select(s => s.FrameP50Ms));
                double fp95 = Med(samples.Select(s => s.FrameP95Ms));
                double fp99 = Med(samples.Select(s => s.FrameP99Ms));
                double fmax = Med(samples.Select(s => s.FrameMaxMs));
                double over25 = Med(samples.Select(s => s.OverBudget25Pct));
                double live95 = Med(samples.Select(s => s.LiveFlushP95Ms));
                double com95 = Med(samples.Select(s => s.CommitP95Ms));
                double com99 = Med(samples.Select(s => s.CommitP99Ms));
                double er95 = Med(samples.Select(s => s.EraseP95Ms));
                double i2p50 = Med(samples.Select(s => s.InputToPresentP50Ms));
                double i2p95 = Med(samples.Select(s => s.InputToPresentP95Ms));
                double gpu95 = Med(samples.Select(s => s.GpuWorkP95Ms));
                double ws = Med(samples.Select(s => s.WorkingSetPeakMb));
                double egpu = Med(samples.Select(s => s.EstimatedGpuMb));
                double reb = Med(samples.Select(s => (double)s.FullRebuildCount));
                double maxSub = Med(samples.Select(s => (double)s.MaxSubmitsPerFrame));
                double cpu = Med(samples.Select(s => s.CpuUsagePct));

                sb.AppendLine(
                    $"| `{scId}` | **{b}** | {BenchStats.Fmt(fps)} | {BenchStats.Fmt(fp50)}/{BenchStats.Fmt(fp95)}/{BenchStats.Fmt(fp99)}/{BenchStats.Fmt(fmax)} | {over25:0.0}% | " +
                    $"{BenchStats.Fmt(live95)} | {BenchStats.Fmt(com95)}/{BenchStats.Fmt(com99)} | {BenchStats.Fmt(er95)} | " +
                    $"{BenchStats.Fmt(i2p50)}/{BenchStats.Fmt(i2p95)} | {BenchStats.Fmt(gpu95)} | {ws:0.0} | {egpu:0.0} | {reb:0} | {maxSub:0} | {cpu:0.0}% |");

                summaryList.Add(new
                {
                    ScenarioId = scId,
                    Backend = b,
                    Runs = samples.Count,
                    MedianAvgFps = fps,
                    MedianFrameP50Ms = fp50,
                    MedianFrameP95Ms = fp95,
                    MedianFrameP99Ms = fp99,
                    MedianFrameMaxMs = fmax,
                    MedianOver25Pct = over25,
                    MedianLiveP95Ms = live95,
                    MedianCommitP95Ms = com95,
                    MedianCommitP99Ms = com99,
                    MedianEraseP95Ms = er95,
                    MedianInputToPresentP50Ms = i2p50,
                    MedianInputToPresentP95Ms = i2p95,
                    MedianGpuWorkP95Ms = gpu95,
                    MedianPeakWorkingSetMb = ws,
                    MedianFullRebuilds = reb,
                    MedianMaxSubmitsPerFrame = maxSub,
                    MedianCpuPct = cpu
                });
            }
        }

        sb.AppendLine();
        sb.AppendLine("## 测量边界说明");
        sb.AppendLine("- `In→Pres` 为软件时间戳（回放事件入队到 `CompositionTarget.Rendering` 或 `IDXGISwapChain.Present` 返回），不含触摸屏硬件扫描与面板像素响应延迟；真实端到端发光延迟需高速相机或 PresentMon/ETW 验证。");
        sb.AppendLine("- `Peak WS (MB)` 为进程工作集，`Est GPU (MB)` 为估算显存，二者分开列示不相加。");
        sb.AppendLine("- `GPU P95` 仅在支持延后 D3D11 Timestamp Query（`DoNotFlush` 异步回读）的 `SwapChain` 后端记录。");

        string mdPath = Path.Combine(dir, "comparison.md");
        string sumJsonPath = Path.Combine(dir, "summary.json");
        File.WriteAllText(mdPath, sb.ToString(), new UTF8Encoding(false));
        File.WriteAllText(sumJsonPath, JsonSerializer.Serialize(new { Environment = first, Medians = summaryList, RawRuns = runs }, JsonOpts), new UTF8Encoding(false));
        Console.WriteLine($"Merged {runs.Count} runs -> {mdPath}");
    }

    private static string GetArg(string[] args, string name, string fallback)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        }
        return fallback;
    }

    private static void ParseRes(string s, int defW, int defH, out int w, out int h)
    {
        w = defW; h = defH;
        var parts = s.Split('x', 'X');
        if (parts.Length == 2 && int.TryParse(parts[0], out int pw) && int.TryParse(parts[1], out int ph) && pw >= 320 && ph >= 240)
        {
            w = pw; h = ph;
        }
    }
}
