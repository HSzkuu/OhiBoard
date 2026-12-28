using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace CustomOneKeyStart
{
    public static class ProcessLauncher
    {
        private const uint MAXIMUM_ALLOWED = 0x02000000;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const uint NORMAL_PRIORITY_CLASS = 0x00000020;

        public static bool IsProcessRunning(string processName)
        {
            if (string.IsNullOrWhiteSpace(processName))
            {
                return false;
            }

            string target = processName.Trim();
            try
            {
                Process[] procs = Process.GetProcessesByName(target);
                try
                {
                    return procs.Length > 0;
                }
                finally
                {
                    foreach (Process p in procs)
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch
            {
                return false;
            }
        }

        public static bool LaunchTarget(AppConfig cfg, bool runInConsoleMode, Logger logger)
        {
            string exePath = (cfg.ExePath ?? string.Empty).Trim().Trim('"');
            if (string.IsNullOrEmpty(exePath))
            {
                logger.Warn("未配置 ExePath，跳过启动");
                return false;
            }

            string procName = cfg.ResolvedProcessName;
            if (!string.IsNullOrEmpty(procName) && IsProcessRunning(procName))
            {
                logger.Info(string.Format("目标进程 \"{0}\" 已在运行，跳过重复启动", procName));
                return false;
            }

            string workDir = (cfg.WorkingDirectory ?? string.Empty).Trim().Trim('"');
            if (string.IsNullOrEmpty(workDir) && File.Exists(exePath))
            {
                workDir = Path.GetDirectoryName(exePath);
            }

            string args = cfg.Arguments ?? string.Empty;

            if (runInConsoleMode)
            {
                return LaunchDirect(exePath, args, workDir, logger);
            }

            return LaunchInActiveUserSession(exePath, args, workDir, logger);
        }

        public static bool CloseTarget(AppConfig cfg, Logger logger)
        {
            string procName = cfg.ResolvedProcessName;
            if (string.IsNullOrEmpty(procName))
            {
                logger.Warn("未配置有效 ProcessName（或为 NONE），无法执行自动关闭");
                return false;
            }

            bool closedAny = false;
            try
            {
                Process[] procs = Process.GetProcessesByName(procName);
                foreach (Process p in procs)
                {
                    try
                    {
                        if (p.HasExited) continue;
                        int pid = p.Id;
                        bool exited = false;
                        try
                        {
                            if (p.CloseMainWindow())
                            {
                                exited = p.WaitForExit(800);
                            }
                        }
                        catch
                        {
                        }
                        if (!exited && !p.HasExited)
                        {
                            p.Kill();
                            p.WaitForExit(1500);
                        }
                        logger.Info(string.Format("已关闭目标进程 \"{0}\" (PID={1})", procName, pid));
                        closedAny = true;
                    }
                    catch (Exception ex)
                    {
                        logger.Warn(string.Format("关闭目标进程 \"{0}\" 失败: {1}", procName, ex.Message));
                    }
                    finally
                    {
                        try { p.Dispose(); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                logger.Error("枚举目标进程失败: " + ex.Message);
            }

            return closedAny;
        }

        private static bool LaunchDirect(string exePath, string args, string workDir, Logger logger)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = args,
                    UseShellExecute = true
                };
                if (!string.IsNullOrEmpty(workDir) && Directory.Exists(workDir))
                {
                    psi.WorkingDirectory = workDir;
                }
                Process.Start(psi);
                logger.Info(string.Format("已启动目标程序(控制台模式): \"{0}\" {1}", exePath, args));
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("启动目标程序失败: " + ex.Message);
                return false;
            }
        }

        private static bool LaunchInActiveUserSession(string exePath, string args, string workDir, Logger logger)
        {
            // Determine command line: support .exe directly, and .bat/.cmd/.lnk/scripts via cmd or explorer
            string appName = null;
            string cmdLine;
            string ext = Path.GetExtension(exePath).ToLowerInvariant();
            if (ext == ".exe")
            {
                appName = File.Exists(exePath) ? exePath : null;
                cmdLine = string.IsNullOrWhiteSpace(args)
                    ? string.Format("\"{0}\"", exePath)
                    : string.Format("\"{0}\" {1}", exePath, args);
            }
            else if (ext == ".bat" || ext == ".cmd")
            {
                string comspec = Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";
                appName = comspec;
                cmdLine = string.IsNullOrWhiteSpace(args)
                    ? string.Format("\"{0}\" /c \"\"{1}\"\"", comspec, exePath)
                    : string.Format("\"{0}\" /c \"\"{1}\" {2}\"", comspec, exePath, args);
            }
            else
            {
                // .lnk, URL, document, etc.
                string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                appName = explorer;
                cmdLine = string.Format("\"{0}\" \"{1}\"", explorer, exePath);
            }

            IntPtr userToken = IntPtr.Zero;
            IntPtr primaryToken = IntPtr.Zero;
            IntPtr envBlock = IntPtr.Zero;

            try
            {
                uint sessionId = WTSGetActiveConsoleSessionId();
                if (sessionId == 0xFFFFFFFF)
                {
                    logger.Warn("当前无活动控制台用户会话（未登录桌面），无法拉起界面程序");
                    return false;
                }

                if (!WTSQueryUserToken(sessionId, out userToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    logger.Error(string.Format("WTSQueryUserToken(session={0}) 失败，Win32Error={1}（请确认服务以 LocalSystem 运行）", sessionId, err));
                    return false;
                }

                if (!DuplicateTokenEx(userToken, MAXIMUM_ALLOWED, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out primaryToken))
                {
                    int err = Marshal.GetLastWin32Error();
                    logger.Error("DuplicateTokenEx 失败，Win32Error=" + err);
                    return false;
                }

                uint creationFlags = NORMAL_PRIORITY_CLASS;
                if (CreateEnvironmentBlock(out envBlock, primaryToken, false))
                {
                    creationFlags |= CREATE_UNICODE_ENVIRONMENT;
                }
                else
                {
                    envBlock = IntPtr.Zero;
                }

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = @"winsta0\default";

                PROCESS_INFORMATION pi;
                string validWorkDir = (!string.IsNullOrEmpty(workDir) && Directory.Exists(workDir)) ? workDir : null;

                bool ok = CreateProcessAsUser(
                    primaryToken,
                    appName,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    creationFlags,
                    envBlock,
                    validWorkDir,
                    ref si,
                    out pi);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    logger.Error(string.Format("CreateProcessAsUser 失败，Win32Error={0}，Cmd={1}", err, cmdLine));
                    return false;
                }

                logger.Info(string.Format("已在用户会话 {0} 中启动目标程序 (PID={1}): {2}", sessionId, pi.dwProcessId, cmdLine));
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("跨会话启动目标程序异常: " + ex.Message);
                return false;
            }
            finally
            {
                if (envBlock != IntPtr.Zero) DestroyEnvironmentBlock(envBlock);
                if (primaryToken != IntPtr.Zero) CloseHandle(primaryToken);
                if (userToken != IntPtr.Zero) CloseHandle(userToken);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", SetLastError = true)]
        private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int ImpersonationLevel,
            int TokenType,
            out IntPtr phNewToken);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

        [DllImport("userenv.dll", SetLastError = true)]
        private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateProcessAsUser(
            IntPtr hToken,
            string lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}
