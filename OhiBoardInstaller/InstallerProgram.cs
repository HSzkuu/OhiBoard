using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace OhiBoardInstaller
{
    internal static class Program
    {
        public const string AppName = "OhiBoard";
        public const string AppVersion = "1.12.01-20261230";
        public const string ServiceName = "CustomOneKeyStart";
        public const string UninstallRegPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\OhiBoard";

        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool uninstallMode = false;
            bool silentUpdateMode = false;
            bool relaunchAfter = false;
            string silentTargetDir = null;
            int waitPid = 0;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    uninstallMode = true;
                }
                else if (string.Equals(a, "--silent-update", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase))
                {
                    silentUpdateMode = true;
                }
                else if (string.Equals(a, "--relaunch", StringComparison.OrdinalIgnoreCase))
                {
                    relaunchAfter = true;
                }
                else if (string.Equals(a, "--target", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    silentTargetDir = args[++i];
                }
                else if (string.Equals(a, "--wait-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], out waitPid);
                }
            }

            if (uninstallMode)
            {
                RunUninstall();
            }
            else if (silentUpdateMode)
            {
                RunSilentUpdate(silentTargetDir, waitPid, relaunchAfter);
            }
            else
            {
                Application.Run(new SetupForm());
            }
        }

        /// <summary>
        /// Completely headless silent update: zero wizard window, zero MessageBoxes.
        /// Waits for running OhiBoard to exit, updates core/libs/runtime/docs/service/exes while 100% preserving data\ &amp; plugins\.
        /// </summary>
        private static void RunSilentUpdate(string targetDir, int waitPid, bool relaunchAfter)
        {
            try
            {
                // 1. Wait for caller OhiBoard process to exit cleanly (up to 15s)
                if (waitPid > 0)
                {
                    try
                    {
                        using (Process p = Process.GetProcessById(waitPid))
                        {
                            p.WaitForExit(15000);
                        }
                    }
                    catch { }
                }

                KillProcessByName("OhiBoard");
                KillProcessByName("OhiDesktop");

                bool hadService = RunHidden("sc.exe", "query " + ServiceName) == 0;
                if (hadService)
                {
                    RunHidden("sc.exe", "stop " + ServiceName);
                }
                Thread.Sleep(500);

                // 2. Resolve install directory
                if (string.IsNullOrWhiteSpace(targetDir))
                {
                    try
                    {
                        using (RegistryKey key = Registry.LocalMachine.OpenSubKey(UninstallRegPath))
                        {
                            if (key != null) targetDir = key.GetValue("InstallLocation") as string;
                        }
                    }
                    catch { }
                }
                if (string.IsNullOrWhiteSpace(targetDir))
                {
                    targetDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OhiBoard");
                }
                Directory.CreateDirectory(targetDir);

                bool keepOhiDesktop = File.Exists(Path.Combine(targetDir, "OhiDesktop.exe"));

                // 3. Extract payload.zip silently (NEVER overwrite user files inside data\ or user plugins!)
                using (Stream zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
                {
                    if (zipStream == null) return;
                    using (ZipArchive archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                    {
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            string rel = entry.FullName.Replace('/', '\\').TrimStart('\\');
                            if (string.IsNullOrEmpty(rel)) continue;
                            if (!keepOhiDesktop && rel.IndexOf("OhiDesktop", StringComparison.OrdinalIgnoreCase) >= 0)
                                continue;

                            string fullPath = Path.Combine(targetDir, rel);
                            if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                            {
                                Directory.CreateDirectory(fullPath);
                                continue;
                            }

                            // Preserve existing user data\ and plugins\ files untouched
                            if ((rel.StartsWith("data\\", StringComparison.OrdinalIgnoreCase) ||
                                 rel.StartsWith("plugins\\", StringComparison.OrdinalIgnoreCase)) &&
                                File.Exists(fullPath))
                            {
                                continue;
                            }

                            string parent = Path.GetDirectoryName(fullPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            using (Stream es = entry.Open())
                            using (FileStream fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write))
                            {
                                es.CopyTo(fs);
                            }
                        }
                    }
                }

                // 4. Refresh Uninstall.exe, DisplayVersion, and data\ ACLs
                string mainExe = Path.Combine(targetDir, "OhiBoard.exe");
                string uninstallExe = Path.Combine(targetDir, "Uninstall.exe");
                try
                {
                    string selfExe = Assembly.GetExecutingAssembly().Location;
                    if (!string.Equals(selfExe, uninstallExe, StringComparison.OrdinalIgnoreCase))
                        File.Copy(selfExe, uninstallExe, true);
                }
                catch { }

                try
                {
                    using (RegistryKey key = Registry.LocalMachine.CreateSubKey(UninstallRegPath))
                    {
                        if (key != null)
                        {
                            key.SetValue("DisplayVersion", AppVersion);
                            key.SetValue("InstallLocation", targetDir);
                        }
                    }
                }
                catch { }

                try
                {
                    string dataDir = Path.Combine(targetDir, "data");
                    string pluginsDir = Path.Combine(targetDir, "plugins");
                    Directory.CreateDirectory(Path.Combine(dataDir, "config"));
                    Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
                    Directory.CreateDirectory(Path.Combine(dataDir, "plugins"));
                    Directory.CreateDirectory(Path.Combine(dataDir, "plugin-configs"));
                    Directory.CreateDirectory(pluginsDir);
                    RunHidden("icacls.exe", string.Format("\"{0}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", dataDir));
                    RunHidden("icacls.exe", string.Format("\"{0}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", pluginsDir));
                }
                catch { }

                if (hadService)
                {
                    RunHidden("sc.exe", "start " + ServiceName);
                }

                // 5. Relaunch de-elevated via explorer.exe ONLY when requested
                if (relaunchAfter && File.Exists(mainExe))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = "\"" + mainExe + "\"",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
            }
            catch
            {
            }
        }

        private static void RunUninstall()
        {
            DialogResult res = MessageBox.Show(
                "确定要卸载 OhiBoard（教室无限白板与展台）以及配套的展台自启服务吗？",
                "卸载 OhiBoard",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Question);

            if (res != DialogResult.Yes) return;

            string installDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            try
            {
                KillProcessByName("OhiBoard");
                RunHidden("sc.exe", "stop " + ServiceName);
                Thread.Sleep(1000);
                RunHidden("sc.exe", "delete " + ServiceName);

                // Remove Desktop & Start Menu shortcuts
                TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "OhiBoard.lnk"));
                TryDeleteFile(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "OhiBoard.lnk"));

                string startMenuDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", AppName);
                if (Directory.Exists(startMenuDir))
                {
                    try { Directory.Delete(startMenuDir, true); } catch { }
                }

                // Remove Uninstall registry entry & .ohib file association
                try { Registry.LocalMachine.DeleteSubKeyTree(UninstallRegPath, false); } catch { }
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Classes\.ohib", false); } catch { }
                try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Classes\OhiBoard.Document", false); } catch { }
                try { SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero); } catch { }

                // Schedule cleanup of installDir after Uninstall.exe exits
                string cmd = string.Format("/c ping 127.0.0.1 -n 2 >nul & rmdir /s /q \"{0}\"", installDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = cmd,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    CreateNoWindow = true
                });

                MessageBox.Show("OhiBoard 已卸载完成。", "卸载完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("卸载过程中出现错误：" + ex.Message, "卸载错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        [DllImport("shell32.dll")]
        public static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);

        public static void KillProcessByName(string name)
        {
            try
            {
                foreach (Process p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); p.WaitForExit(1500); } catch { }
                }
            }
            catch { }
        }

        public static int RunHidden(string file, string args)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = file,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                using (Process p = Process.Start(psi))
                {
                    p.WaitForExit(10000);
                    return p.ExitCode;
                }
            }
            catch
            {
                return -1;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    internal sealed class SetupForm : Form
    {
        private readonly TextBox _dirBox;
        private readonly Button _browseBtn;
        private readonly CheckBox _chkDesktop;
        private readonly CheckBox _chkStartMenu;
        private readonly CheckBox _chkInstallOhiDesktop;
        private readonly CheckBox _chkService;
        private readonly CheckBox _chkLaunch;
        private readonly ProgressBar _progress;
        private readonly Label _statusLabel;
        private readonly Button _installBtn;
        private readonly Button _closeBtn;
        private readonly PrivateFontCollection _pfc = new PrivateFontCollection();
        private FontFamily _brandFamily;
        private IntPtr _fontMemHandle = IntPtr.Zero;
        private readonly float _dpiScale = 1.0f;

        [DllImport("gdi32.dll")]
        private static extern IntPtr AddFontMemResourceEx(IntPtr pbFont, uint cbFont, IntPtr pdv, [In] ref uint pcFonts);

        private int S(int px)
        {
            return (int)Math.Round(px * _dpiScale);
        }

        public SetupForm()
        {
            using (Graphics g = CreateGraphics())
            {
                _dpiScale = Math.Max(1.0f, g.DpiX / 96.0f);
            }

            AutoScaleMode = AutoScaleMode.None;
            Text = "OhiBoard 安装向导";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(S(600), S(486));
            BackColor = Color.White;
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);

            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OhiBoard.ico"))
                {
                    if (s != null) Icon = new Icon(s);
                }
            }
            catch { }

            // Header Banner
            Panel header = new Panel
            {
                Dock = DockStyle.Top,
                Height = S(116),
                BackColor = Color.FromArgb(24, 78, 58)
            };
            Controls.Add(header);

            PictureBox logo = new PictureBox
            {
                Size = new Size(S(72), S(72)),
                Location = new Point(S(26), S(22)),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.Transparent
            };
            try
            {
                using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("OhiBoard_256.png"))
                {
                    if (s != null) logo.Image = Image.FromStream(s);
                }
            }
            catch { }
            header.Controls.Add(logo);

            try
            {
                using (Stream fs = Assembly.GetExecutingAssembly().GetManifestResourceStream("megamaru.ttf"))
                {
                    if (fs != null)
                    {
                        byte[] fontBytes = new byte[fs.Length];
                        fs.Read(fontBytes, 0, fontBytes.Length);
                        IntPtr ptr = Marshal.AllocCoTaskMem(fontBytes.Length);
                        Marshal.Copy(fontBytes, 0, ptr, fontBytes.Length);
                        // Register in BOTH GDI (AddFontMemResourceEx) and GDI+ (PrivateFontCollection)
                        // so WinForms renders megamaru.ttf crisply regardless of text rendering path!
                        uint dummy = 0;
                        _fontMemHandle = AddFontMemResourceEx(ptr, (uint)fontBytes.Length, IntPtr.Zero, ref dummy);
                        _pfc.AddMemoryFont(ptr, fontBytes.Length);
                        Marshal.FreeCoTaskMem(ptr);
                        if (_pfc.Families.Length > 0) _brandFamily = _pfc.Families[0];
                    }
                }
            }
            catch { }

            Font titleFont = _brandFamily != null
                ? new Font(_brandFamily, 22f, FontStyle.Regular)
                : new Font("Microsoft YaHei UI", 18f, FontStyle.Bold);

            Label title = new Label
            {
                Text = "OhiBoard",
                ForeColor = Color.White,
                Font = titleFont,
                UseCompatibleTextRendering = true,
                AutoSize = true,
                Location = new Point(S(114), S(18))
            };
            header.Controls.Add(title);

            // Place version badge dynamically to the right of GDI+ measured OhiBoard wordmark
            int titleW;
            using (Graphics g = CreateGraphics())
            {
                titleW = (int)Math.Ceiling(g.MeasureString(title.Text, title.Font).Width);
            }
            Label ver = new Label
            {
                Text = "v" + Program.AppVersion,
                ForeColor = Color.FromArgb(167, 243, 208),
                Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(S(114) + titleW + S(6), S(33))
            };
            header.Controls.Add(ver);

            Label sub = new Label
            {
                Text = "教室一体机无限白板 + 手势秒唤展台（.NET 10 免装版）",
                ForeColor = Color.FromArgb(209, 250, 229),
                Font = new Font("Microsoft YaHei UI", 9f),
                AutoSize = true,
                Location = new Point(S(116), S(74))
            };
            header.Controls.Add(sub);

            int padX = S(28);
            int contentW = ClientSize.Width - padX * 2;

            // Install directory row
            Label dirLbl = new Label
            {
                Text = "安装目录",
                ForeColor = Color.FromArgb(71, 85, 105),
                AutoSize = true,
                Location = new Point(padX, S(136))
            };
            Controls.Add(dirLbl);

            string existingDir = GetExistingInstallLocation();
            string defaultDir = !string.IsNullOrEmpty(existingDir) && Directory.Exists(existingDir)
                ? existingDir
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "OhiBoard");

            int browseW = S(88);
            int rowH = S(32);
            _dirBox = new TextBox
            {
                Text = defaultDir,
                Location = new Point(padX, S(162)),
                Width = contentW - browseW - S(10),
                Height = rowH,
                Font = new Font("Microsoft YaHei UI", 9.5f)
            };
            Controls.Add(_dirBox);

            _browseBtn = new Button
            {
                Text = "浏览...",
                Location = new Point(padX + _dirBox.Width + S(10), S(160)),
                Size = new Size(browseW, rowH),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(30, 41, 59),
                Cursor = Cursors.Hand
            };
            _browseBtn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _browseBtn.Click += BrowseBtn_Click;
            Controls.Add(_browseBtn);

            // Checkboxes with generous vertical spacing
            _chkDesktop = new CheckBox
            {
                Text = "创建桌面快捷方式",
                Checked = true,
                AutoSize = true,
                Location = new Point(padX, S(208)),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Controls.Add(_chkDesktop);

            _chkStartMenu = new CheckBox
            {
                Text = "创建开始菜单快捷方式",
                Checked = true,
                AutoSize = true,
                Location = new Point(padX, S(236)),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Controls.Add(_chkStartMenu);

            _chkInstallOhiDesktop = new CheckBox
            {
                Text = "安装 OhiDesktop 桌面小组件（桌面自定义应用 / 白板开关 / U盘检测）",
                Checked = true,
                AutoSize = true,
                Location = new Point(padX, S(264)),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Controls.Add(_chkInstallOhiDesktop);

            _chkService = new CheckBox
            {
                Text = "安装展台抬臂自启服务 (展开自动打开 OhiBoard)",
                Checked = true,
                AutoSize = true,
                Location = new Point(padX, S(292)),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Controls.Add(_chkService);

            _chkLaunch = new CheckBox
            {
                Text = "安装完成后立即启动 OhiBoard",
                Checked = true,
                AutoSize = true,
                Location = new Point(padX, S(320)),
                ForeColor = Color.FromArgb(30, 41, 59)
            };
            Controls.Add(_chkLaunch);

            // Progress & status
            string readyMsg = !string.IsNullOrEmpty(existingDir) && Directory.Exists(existingDir)
                ? "检测到已安装版本，修改目录后安装将自动迁移并清理旧目录。"
                : "准备就绪，点击“立即安装”开始。";
            _statusLabel = new Label
            {
                Text = readyMsg,
                ForeColor = Color.FromArgb(100, 116, 139),
                AutoSize = false,
                Location = new Point(padX, S(362)),
                Size = new Size(contentW, S(24))
            };
            Controls.Add(_statusLabel);

            _progress = new ProgressBar
            {
                Location = new Point(padX, S(390)),
                Size = new Size(contentW, S(14)),
                Minimum = 0,
                Maximum = 100
            };
            Controls.Add(_progress);

            // Action buttons (generous width so Chinese text never clips at any DPI)
            int cancelW = S(84);
            int installW = S(132);
            int btnH = S(38);
            int btnY = S(422);

            _closeBtn = new Button
            {
                Text = "取消",
                Location = new Point(ClientSize.Width - padX - cancelW, btnY),
                Size = new Size(cancelW, btnH),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(241, 245, 249),
                ForeColor = Color.FromArgb(51, 65, 85),
                Cursor = Cursors.Hand
            };
            _closeBtn.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _closeBtn.Click += delegate { Close(); };
            Controls.Add(_closeBtn);

            _installBtn = new Button
            {
                Text = "立即安装",
                Location = new Point(_closeBtn.Left - S(10) - installW, btnY),
                Size = new Size(installW, btnH),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(37, 99, 235),
                ForeColor = Color.White,
                Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            _installBtn.FlatAppearance.BorderSize = 0;
            _installBtn.Click += InstallBtn_Click;
            Controls.Add(_installBtn);
        }

        private void BrowseBtn_Click(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "请选择 OhiBoard 安装目录";
                dlg.SelectedPath = _dirBox.Text;
                if (dlg.ShowDialog() == DialogResult.OK)
                {
                    string sel = dlg.SelectedPath;
                    if (!sel.EndsWith("OhiBoard", StringComparison.OrdinalIgnoreCase))
                    {
                        sel = Path.Combine(sel, "OhiBoard");
                    }
                    _dirBox.Text = sel;
                }
            }
        }

        private void InstallBtn_Click(object sender, EventArgs e)
        {
            string targetDir = _dirBox.Text.Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                MessageBox.Show("请先选择有效的安装路径。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            bool makeDesktop = _chkDesktop.Checked;
            bool makeStartMenu = _chkStartMenu.Checked;
            bool installOhiDesktop = _chkInstallOhiDesktop.Checked;
            bool installSvc = _chkService.Checked;
            bool launchAfter = _chkLaunch.Checked;

            _installBtn.Enabled = false;
            _browseBtn.Enabled = false;
            _dirBox.Enabled = false;
            _chkDesktop.Enabled = false;
            _chkStartMenu.Enabled = false;
            _chkInstallOhiDesktop.Enabled = false;
            _chkService.Enabled = false;
            _chkLaunch.Enabled = false;

            Thread worker = new Thread(delegate()
            {
                try
                {
                    PerformInstall(targetDir, makeDesktop, makeStartMenu, installOhiDesktop, installSvc, launchAfter);
                }
                catch (Exception ex)
                {
                    Invoke(new Action(delegate()
                    {
                        _statusLabel.Text = "安装失败：" + ex.Message;
                        _installBtn.Enabled = true;
                        _browseBtn.Enabled = true;
                        _dirBox.Enabled = true;
                        MessageBox.Show("安装失败：\n" + ex.Message, "安装错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }));
                }
            });
            worker.IsBackground = true;
            worker.Start();
        }

        private void UpdateProgress(int pct, string msg)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<int, string>(UpdateProgress), pct, msg);
                return;
            }
            _progress.Value = Math.Max(0, Math.Min(100, pct));
            _statusLabel.Text = msg;
        }

        private void PerformInstall(string targetDir, bool makeDesktop, bool makeStartMenu, bool installOhiDesktop, bool installSvc, bool launchAfter)
        {
            string previousDir = GetExistingInstallLocation();
            string migratedFrom = null;

            UpdateProgress(5, "正在停止旧进程与服务...");
            Program.KillProcessByName("OhiBoard");
            Program.KillProcessByName("OhiDesktop");
            Program.RunHidden("sc.exe", "stop " + Program.ServiceName);
            Thread.Sleep(500);

            Directory.CreateDirectory(targetDir);

            // Clean legacy v1.0.x loose .NET runtime DLLs & foreign locale folders on upgrade so targetDir stays spotless!
            UpdateProgress(8, "正在整理安装目录...");
            CleanupLegacyLooseFiles(targetDir);

            // Extract embedded payload.zip
            UpdateProgress(10, "正在解压 OhiBoard 文件...");
            long totalBytes = 0;
            using (Stream zipStream = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
            {
                if (zipStream == null) throw new Exception("安装包缺少内嵌 payload.zip 资源！");

                using (ZipArchive archive = new ZipArchive(zipStream, ZipArchiveMode.Read))
                {
                    int totalEntries = Math.Max(1, archive.Entries.Count);
                    int done = 0;
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string rel = entry.FullName.Replace('/', '\\').TrimStart('\\');
                        if (string.IsNullOrEmpty(rel)) continue;
                        if (!installOhiDesktop && rel.IndexOf("OhiDesktop", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            done++;
                            continue;
                        }
                        string fullPath = Path.Combine(targetDir, rel);

                        if (entry.FullName.EndsWith("/") || entry.FullName.EndsWith("\\"))
                        {
                            Directory.CreateDirectory(fullPath);
                        }
                        else
                        {
                            string parent = Path.GetDirectoryName(fullPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            using (Stream es = entry.Open())
                            using (FileStream fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write))
                            {
                                es.CopyTo(fs);
                            }
                            totalBytes += entry.Length;
                        }

                        done++;
                        if (done % 10 == 0 || done == totalEntries)
                        {
                            int pct = 10 + (int)(70.0 * done / totalEntries);
                            UpdateProgress(pct, string.Format("正在解压文件 ({0}/{1})...", done, totalEntries));
                        }
                    }
                }
            }

            string mainExe = Path.Combine(targetDir, "OhiBoard.exe");
            string uninstallExe = Path.Combine(targetDir, "Uninstall.exe");

            // Ensure sibling data\ directory tree exists and is writable by non-admin classroom users
            // (so all configs, Debug logs, and plugins live right next to core\ instead of AppData!)
            UpdateProgress(79, "正在初始化 data 数据目录权限...");
            EnsureWritableDataDirectory(targetDir);

            // If installing to a DIFFERENT directory than an existing installation,
            // migrate user data (data\, legacy config\ & plugins\) and cleanly delete old installation files!
            if (IsSafeMigrationSource(previousDir, targetDir))
            {
                UpdateProgress(80, "正在迁移旧目录数据与插件，并清理原安装文件...");
                MigrateAndRemoveOldInstall(previousDir, targetDir, installOhiDesktop);
                EnsureWritableDataDirectory(targetDir);
                migratedFrom = previousDir;
            }

            // Copy self as Uninstall.exe
            UpdateProgress(82, "正在生成卸载程序与注册系统信息...");
            string selfExe = Assembly.GetExecutingAssembly().Location;
            if (!string.Equals(selfExe, uninstallExe, StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, uninstallExe, true);
            }

            // Register in Windows Add/Remove Programs
            using (RegistryKey key = Registry.LocalMachine.CreateSubKey(Program.UninstallRegPath))
            {
                if (key != null)
                {
                    key.SetValue("DisplayName", "OhiBoard 教室无限白板与展台");
                    key.SetValue("DisplayVersion", Program.AppVersion);
                    key.SetValue("Publisher", "OhiBoard");
                    key.SetValue("InstallLocation", targetDir);
                    key.SetValue("DisplayIcon", mainExe);
                    key.SetValue("UninstallString", "\"" + uninstallExe + "\" --uninstall");
                    key.SetValue("EstimatedSize", (int)(totalBytes / 1024), RegistryValueKind.DWord);
                    key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                    key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                }
            }

            // Register native .ohib board file association so double-clicking opens directly in OhiBoard!
            try
            {
                using (RegistryKey extKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Classes\.ohib"))
                {
                    if (extKey != null) extKey.SetValue("", "OhiBoard.Document");
                }
                using (RegistryKey progKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Classes\OhiBoard.Document"))
                {
                    if (progKey != null) progKey.SetValue("", "OhiBoard 板书工程文件");
                }
                using (RegistryKey iconKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Classes\OhiBoard.Document\DefaultIcon"))
                {
                    if (iconKey != null) iconKey.SetValue("", "\"" + mainExe + "\",0");
                }
                using (RegistryKey cmdKey = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Classes\OhiBoard.Document\shell\open\command"))
                {
                    if (cmdKey != null) cmdKey.SetValue("", "\"" + mainExe + "\" \"%1\"");
                }
                Program.SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
            }
            catch { }

            if (!installOhiDesktop)
            {
                string[] odFiles =
                {
                    Path.Combine(targetDir, "OhiDesktop.exe"),
                    Path.Combine(targetDir, "core", "OhiDesktop.dll"),
                    Path.Combine(targetDir, "core", "OhiDesktop.deps.json"),
                    Path.Combine(targetDir, "core", "OhiDesktop.runtimeconfig.json"),
                    Path.Combine(targetDir, "runtime", "OhiDesktop.exe"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "OhiDesktop.lnk"),
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", Program.AppName, "OhiDesktop.lnk")
                };
                foreach (string f in odFiles)
                {
                    try { if (File.Exists(f)) File.Delete(f); } catch { }
                }
            }

            // Create Shortcuts
            UpdateProgress(88, "正在创建快捷方式...");
            string desktopCompanionExe = Path.Combine(targetDir, "OhiDesktop.exe");
            if (makeDesktop)
            {
                string desktopLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "OhiBoard.lnk");
                CreateShortcut(desktopLnk, mainExe, "", targetDir, "OhiBoard 教室无限白板与展台");
                if (installOhiDesktop && File.Exists(desktopCompanionExe))
                {
                    string odLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "OhiDesktop.lnk");
                    CreateShortcut(odLnk, desktopCompanionExe, "", targetDir, "OhiDesktop 教室桌面小组件（自定义应用 / 白板开关 / U盘检测）");
                }
            }
            if (makeStartMenu)
            {
                string smDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", Program.AppName);
                Directory.CreateDirectory(smDir);
                CreateShortcut(Path.Combine(smDir, "OhiBoard.lnk"), mainExe, "", targetDir, "OhiBoard 教室无限白板与展台");
                if (installOhiDesktop && File.Exists(desktopCompanionExe))
                {
                    CreateShortcut(Path.Combine(smDir, "OhiDesktop.lnk"), desktopCompanionExe, "", targetDir, "OhiDesktop 教室桌面小组件");
                }
                CreateShortcut(Path.Combine(smDir, "卸载 OhiBoard.lnk"), uninstallExe, "--uninstall", targetDir, "卸载 OhiBoard");
            }

            // Optional: Configure & install CustomOneKeyStart service pointing to root OhiBoard.exe (sets DOTNET_ROOT cleanly!)
            if (installSvc)
            {
                UpdateProgress(93, "正在配置并安装展台抬臂自启服务...");
                string svcDir = Path.Combine(targetDir, "service");
                string svcExe = Path.Combine(svcDir, "CustomOneKeyStart.exe");
                string svcIni = Path.Combine(svcDir, "config.ini");
                if (File.Exists(svcExe))
                {
                    WriteServiceConfig(svcIni, mainExe);
                    Program.RunHidden("sc.exe", "delete " + Program.ServiceName);
                    Thread.Sleep(500);
                    Program.RunHidden("sc.exe", string.Format("create {0} binPath= \"\\\"{1}\\\"\" start= auto obj= LocalSystem DisplayName= \"OhiBoard 展台抬臂自启服务\"", Program.ServiceName, svcExe));
                    Program.RunHidden("sc.exe", string.Format("failure {0} reset= 86400 actions= restart/5000/restart/10000/restart/30000", Program.ServiceName));
                    Program.RunHidden("sc.exe", "start " + Program.ServiceName);
                }
            }

            UpdateProgress(100, "安装完成！");

            Invoke(new Action(delegate()
            {
                _closeBtn.Text = "完成";
                string doneMsg = migratedFrom != null
                    ? "OhiBoard 已成功迁移并安装到：\n" + targetDir + "\n\n已自动迁移原有配置/插件并删除旧目录文件：\n" + migratedFrom
                    : "OhiBoard 已成功安装到：\n" + targetDir;
                MessageBox.Show(doneMsg, "安装完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                if (launchAfter && File.Exists(mainExe))
                {
                    try
                    {
                        // Launch via explorer.exe so OhiBoard starts de-elevated (Medium Integrity),
                        // ensuring seamless bidirectional named-pipe IPC with ClassIsland!
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = "\"" + mainExe + "\"",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
                Close();
            }));
        }

        private static string GetExistingInstallLocation()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(Program.UninstallRegPath))
                {
                    if (key != null)
                    {
                        string loc = key.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(loc)) return loc.Trim();
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool IsSafeMigrationSource(string oldDir, string newDir)
        {
            if (string.IsNullOrWhiteSpace(oldDir) || !Directory.Exists(oldDir)) return false;
            try
            {
                string oldNorm = Path.GetFullPath(oldDir).TrimEnd('\\', '/');
                string newNorm = Path.GetFullPath(newDir).TrimEnd('\\', '/');
                if (string.Equals(oldNorm, newNorm, StringComparison.OrdinalIgnoreCase)) return false;

                // Never migrate/delete drive roots, system dirs, or an ancestor of targetDir
                string root = Path.GetPathRoot(oldNorm);
                if (string.Equals(oldNorm, (root ?? "").TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase)) return false;
                if (newNorm.StartsWith(oldNorm + "\\", StringComparison.OrdinalIgnoreCase)) return false;

                string[] protectedDirs =
                {
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
                };
                foreach (string p in protectedDirs)
                {
                    if (!string.IsNullOrEmpty(p) &&
                        string.Equals(oldNorm, Path.GetFullPath(p).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        return false;
                }

                // Require at least one OhiBoard installation marker before cleaning oldDir
                return File.Exists(Path.Combine(oldNorm, "OhiBoard.exe"))
                    || File.Exists(Path.Combine(oldNorm, "Uninstall.exe"))
                    || File.Exists(Path.Combine(oldNorm, "core", "OhiBoard.dll"));
            }
            catch
            {
                return false;
            }
        }

        private static void EnsureWritableDataDirectory(string targetDir)
        {
            try
            {
                string dataDir = Path.Combine(targetDir, "data");
                string pluginsDir = Path.Combine(targetDir, "plugins");
                Directory.CreateDirectory(Path.Combine(dataDir, "config"));
                Directory.CreateDirectory(Path.Combine(dataDir, "logs"));
                Directory.CreateDirectory(Path.Combine(dataDir, "plugins"));
                Directory.CreateDirectory(Path.Combine(dataDir, "plugin-configs"));
                Directory.CreateDirectory(pluginsDir);

                // Grant BUILTIN\Users (*S-1-5-32-545) Modify permissions recursively so standard classroom accounts
                // can write settings, Debug logs, and plugins directly into <InstallDir>\data\ even under Program Files!
                Program.RunHidden("icacls.exe", string.Format("\"{0}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", dataDir));
                Program.RunHidden("icacls.exe", string.Format("\"{0}\" /grant *S-1-5-32-545:(OI)(CI)M /T /Q", pluginsDir));
            }
            catch { }
        }

        private static void MigrateAndRemoveOldInstall(string oldDir, string newDir, bool installOhiDesktop)
        {
            try
            {
                string newDataDir = Path.Combine(newDir, "data");
                string newCfgDir = Path.Combine(newDataDir, "config");

                // 0. Migrate unified data\ folder if present
                string oldData = Path.Combine(oldDir, "data");
                if (Directory.Exists(oldData))
                {
                    CopyDirectoryRecursive(oldData, newDataDir, overwrite: true);
                }

                // 1. Migrate legacy portable config\ folder into new data\config\
                string oldCfg = Path.Combine(oldDir, "config");
                if (Directory.Exists(oldCfg))
                {
                    CopyDirectoryRecursive(oldCfg, newCfgDir, overwrite: true);
                }

                // 2. Migrate user-added third-party plugins\ (skip generated README.txt)
                string oldPlg = Path.Combine(oldDir, "plugins");
                if (Directory.Exists(oldPlg))
                {
                    string newPlg = Path.Combine(newDir, "plugins");
                    Directory.CreateDirectory(newPlg);
                    foreach (string sub in Directory.GetDirectories(oldPlg))
                    {
                        CopyDirectoryRecursive(sub, Path.Combine(newPlg, Path.GetFileName(sub)), overwrite: true);
                    }
                    foreach (string f in Directory.GetFiles(oldPlg))
                    {
                        string fn = Path.GetFileName(f);
                        if (string.Equals(fn, "README.txt", StringComparison.OrdinalIgnoreCase)) continue;
                        try { File.Copy(f, Path.Combine(newPlg, fn), true); } catch { }
                    }
                }

                // 3. Migrate legacy root settings.json / roster.txt if any -> data\config\
                foreach (string legacyFile in new[] { "settings.json", "roster.txt" })
                {
                    string src = Path.Combine(oldDir, legacyFile);
                    if (File.Exists(src))
                    {
                        Directory.CreateDirectory(newCfgDir);
                        try { File.Copy(src, Path.Combine(newCfgDir, legacyFile), true); } catch { }
                    }
                }

                // 4. Update OhiDesktop HKCU Run autostart registry entry if it pointed to oldDir
                try
                {
                    using (RegistryKey runKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                    {
                        if (runKey != null)
                        {
                            string curVal = runKey.GetValue("OhiDesktop") as string;
                            if (!string.IsNullOrEmpty(curVal) && curVal.IndexOf(oldDir, StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                string newOdExe = Path.Combine(newDir, "OhiDesktop.exe");
                                if (installOhiDesktop && File.Exists(newOdExe))
                                    runKey.SetValue("OhiDesktop", "\"" + newOdExe + "\"");
                                else
                                    runKey.DeleteValue("OhiDesktop", false);
                            }
                        }
                    }
                }
                catch { }

                // 5. Remove all OhiBoard installation subfolders & program files from oldDir
                string[] knownDirs = { "core", "data", "libs", "runtime", "service", "docs", "plugins", "app", "config", "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant" };
                foreach (string d in knownDirs)
                {
                    string full = Path.Combine(oldDir, d);
                    if (Directory.Exists(full))
                    {
                        try { Directory.Delete(full, true); } catch { }
                    }
                }

                string[] knownRootFiles = { "OhiBoard.exe", "OhiDesktop.exe", "Uninstall.exe", "settings.json", "roster.txt" };
                foreach (string f in knownRootFiles)
                {
                    string full = Path.Combine(oldDir, f);
                    if (File.Exists(full))
                    {
                        try { File.Delete(full); } catch { }
                    }
                }
                CleanupLegacyLooseFiles(oldDir);

                // 6. Delete oldDir itself if now completely empty (never deletes unrelated user files!)
                if (Directory.Exists(oldDir) &&
                    Directory.GetFiles(oldDir).Length == 0 &&
                    Directory.GetDirectories(oldDir).Length == 0)
                {
                    try { Directory.Delete(oldDir, false); } catch { }
                }
            }
            catch { }
        }

        private static void CopyDirectoryRecursive(string srcDir, string dstDir, bool overwrite)
        {
            Directory.CreateDirectory(dstDir);
            foreach (string f in Directory.GetFiles(srcDir))
            {
                try { File.Copy(f, Path.Combine(dstDir, Path.GetFileName(f)), overwrite); } catch { }
            }
            foreach (string sub in Directory.GetDirectories(srcDir))
            {
                CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)), overwrite);
            }
        }

        private static void CleanupLegacyLooseFiles(string targetDir)
        {
            try
            {
                string[] legacyDirs = { "cs", "de", "es", "fr", "it", "ja", "ko", "pl", "pt-BR", "ru", "tr", "zh-Hans", "zh-Hant", "app", "core", "libs", "runtime" };
                foreach (string d in legacyDirs)
                {
                    string full = Path.Combine(targetDir, d);
                    if (Directory.Exists(full))
                    {
                        try { Directory.Delete(full, true); } catch { }
                    }
                }
                foreach (string f in Directory.GetFiles(targetDir))
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    string name = Path.GetFileName(f);
                    if (ext == ".dll" || ext == ".pdb" || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(f); } catch { }
                    }
                }
            }
            catch { }
        }

        private static void WriteServiceConfig(string iniPath, string ohiBoardExe)
        {
            string content =
                "; OhiBoard 展台抬臂自启服务配置（热重载，修改保存后自动生效）\r\n" +
                "[Target]\r\n" +
                "ExePath=" + ohiBoardExe + "\r\n" +
                "Arguments=--camera\r\n" +
                "WorkingDirectory=\r\n" +
                "ProcessName=OhiBoard\r\n" +
                "LaunchCooldownMs=600\r\n\r\n" +
                "[Camera]\r\n" +
                "Enabled=true\r\n" +
                "Mode=Zhihui\r\n" +
                "CloseOnFold=false\r\n" +
                "ArmLiftVid=1BCF\r\n" +
                "ArmLiftPid=2289\r\n" +
                "OpenKeyValues=1\r\n" +
                "CloseKeyValues=3\r\n" +
                "PollIntervalMs=100\r\n" +
                "DeviceNameFilter=\r\n" +
                "VerifyVendorSignature=true\r\n" +
                "MaxKeyValue=15\r\n\r\n" +
                "[Serial]\r\n" +
                "Enabled=false\r\n" +
                "PortName=COM1\r\n" +
                "BaudRate=19200\r\n" +
                "SendAck=true\r\n\r\n" +
                "[Logging]\r\n" +
                "Enabled=true\r\n" +
                "LogPath=CustomOneKeyStart.log\r\n" +
                "LogZeroValues=false\r\n";

            File.WriteAllText(iniPath, content, new UTF8Encoding(false));
        }

        private static void CreateShortcut(string lnkPath, string targetPath, string args, string workDir, string description)
        {
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return;
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnkPath });
                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath });
                scType.InvokeMember("Arguments", BindingFlags.SetProperty, null, shortcut, new object[] { args ?? "" });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { targetPath + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { description });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
            }
            catch { }
        }
    }
}
