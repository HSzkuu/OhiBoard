using System.IO;
using System.Windows;
using System.Windows.Media;

namespace OhiBoard;

public partial class App : Application
{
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

        // Keep full hardware acceleration enabled for smooth 60fps ink & 4K camera rendering
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;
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
