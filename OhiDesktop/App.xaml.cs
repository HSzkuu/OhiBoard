using System.IO;
using System.Windows;
using System.Windows.Media;

namespace OhiDesktop;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                string log = Path.Combine(Models.DesktopSettings.LogsDir, "OhiDesktop_crash.log");
                File.AppendAllText(log, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {args.Exception}\n\n");
            }
            catch { }
            args.Handled = true;
        };
        RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.Default;
        base.OnStartup(e);
    }
}
