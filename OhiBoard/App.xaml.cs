using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OhiBoard.Hardware;

namespace OhiBoard;

public partial class App : Application
{
    [ModuleInitializer]
    internal static void InitSubfolderProbing()
    {
        AssemblyLoadContext.Default.Resolving += (ctx, asmName) =>
        {
            if (string.IsNullOrEmpty(asmName.Name)) return null;
            string baseDir = AppContext.BaseDirectory;
            string file = asmName.Name + ".dll";
            string[] candidates =
            [
                Path.Combine(baseDir, "..", "libs", file),
                Path.Combine(baseDir, "libs", file),
                Path.Combine(baseDir, "..", "core", file)
            ];
            foreach (string c in candidates)
            {
                if (File.Exists(c))
                {
                    return ctx.LoadFromAssemblyPath(Path.GetFullPath(c));
                }
            }
            return null;
        };

        // Resolve native third-party DLLs (e.g. onnxruntime.dll) from sibling libs\ so root stays 100% DLL-free!
        AssemblyLoadContext.Default.ResolvingUnmanagedDll += (_, dllName) =>
        {
            if (string.IsNullOrEmpty(dllName)) return IntPtr.Zero;
            string file = dllName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? dllName : dllName + ".dll";
            string baseDir = AppContext.BaseDirectory;
            string[] candidates =
            [
                Path.Combine(baseDir, "..", "libs", file),
                Path.Combine(baseDir, "libs", file),
                Path.Combine(baseDir, "..", "libs", "runtimes", "win-x64", "native", file),
                Path.Combine(baseDir, "runtimes", "win-x64", "native", file)
            ];
            foreach (string c in candidates)
            {
                if (File.Exists(c) && NativeLibrary.TryLoad(Path.GetFullPath(c), out IntPtr handle))
                {
                    return handle;
                }
            }
            return IntPtr.Zero;
        };
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("AppDomain", args.ExceptionObject as Exception);
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("Dispatcher", args.Exception);
            MessageBox.Show(
                "OhiBoard 遇到未处理的异常，详情已保存到 OhiBoard_crash.log：\n\n" + args.Exception.Message,
                "OhiBoard 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        // Keep full hardware acceleration enabled & unlock WPF animation frame rate to monitor's native Hz (30Hz–240Hz+ continuous — never locked to 60!)
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;
        try
        {
            int nativeHz = Math.Clamp(SystemPerformanceProfiler.ActiveDisplay.RefreshRateHz, 24, 360);
            Timeline.DesiredFrameRateProperty.OverrideMetadata(
                typeof(Timeline),
                new FrameworkPropertyMetadata(nativeHz));
        }
        catch { }
        base.OnStartup(e);
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            string path = Path.Combine(OhiBoard.Models.AppSettings.LogsDir, "OhiBoard_crash.log");
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ({source}) {ex}\n\n");
        }
        catch
        {
        }
    }
}
