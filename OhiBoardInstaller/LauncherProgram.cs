using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace OhiBoardLauncher
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string runtimeDir = Path.Combine(root, "runtime");
            string selfExe = Path.GetFileName(Process.GetCurrentProcess().MainModule.FileName);
            if (string.IsNullOrEmpty(selfExe)) selfExe = "OhiBoard.exe";
            string targetExe = Path.Combine(runtimeDir, selfExe);

            if (!File.Exists(targetExe))
            {
                // Legacy fallback if upgrading from older app\ layout
                string legacyExe = Path.Combine(root, "app", "OhiBoard.exe");
                if (File.Exists(legacyExe))
                {
                    targetExe = legacyExe;
                }
                else
                {
                    MessageBox.Show(
                        "未找到主程序宿主文件：\n" + targetExe + "\n\n请重新运行 OhiBoard 安装包进行修复。",
                        "OhiBoard 启动失败",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return;
                }
            }

            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                string a = args[i] ?? "";
                if (a.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0)
                {
                    sb.Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
                }
                else
                {
                    sb.Append(a);
                }
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = targetExe,
                    Arguments = sb.ToString(),
                    WorkingDirectory = root,
                    UseShellExecute = false
                };
                if (Directory.Exists(runtimeDir))
                {
                    psi.EnvironmentVariables["DOTNET_ROOT"] = runtimeDir;
                    psi.EnvironmentVariables["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                }
                Process.Start(psi);
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动 OhiBoard 失败：\n" + ex.Message, "OhiBoard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
