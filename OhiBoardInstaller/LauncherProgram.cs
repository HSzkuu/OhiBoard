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
            string appDir = Path.Combine(root, "app");
            string targetExe = Path.Combine(appDir, "OhiBoard.exe");

            if (!File.Exists(targetExe))
            {
                MessageBox.Show(
                    "未找到主程序文件：\n" + targetExe + "\n\n请重新运行 OhiBoard 安装包进行修复。",
                    "OhiBoard 启动失败",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return;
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
                Process.Start(new ProcessStartInfo
                {
                    FileName = targetExe,
                    Arguments = sb.ToString(),
                    WorkingDirectory = appDir,
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show("启动 OhiBoard 失败：\n" + ex.Message, "OhiBoard", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }
}
