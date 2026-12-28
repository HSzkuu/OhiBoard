using System;
using System.Collections.Generic;
using System.ServiceProcess;
using System.Threading;

namespace CustomOneKeyStart
{
    internal static class Program
    {
        [MTAThread]
        private static int Main(string[] args)
        {
            string mode = "service";
            string configPath = AppConfig.DefaultConfigPath;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i].Trim().ToLowerInvariant();
                if (arg == "--console" || arg == "-c" || arg == "--test")
                {
                    mode = "console";
                }
                else if (arg == "--probe" || arg == "-p")
                {
                    mode = "probe";
                }
                else if (arg == "--help" || arg == "-h" || arg == "/?")
                {
                    PrintUsage();
                    return 0;
                }
                else if (arg == "--config" && i + 1 < args.Length)
                {
                    configPath = args[++i];
                }
            }

            if (mode == "probe")
            {
                RunProbe();
                return 0;
            }

            if (mode == "console" || Environment.UserInteractive)
            {
                if (mode != "console")
                {
                    Console.WriteLine("检测到交互式终端启动，自动以控制台测试模式运行（按 Ctrl+C 退出）。");
                    Console.WriteLine("如需以 Windows 服务方式安装，请以管理员身份运行 install_service.bat。");
                    Console.WriteLine();
                }

                CustomOneKeyStartService svc = new CustomOneKeyStartService(configPath, true);
                ManualResetEventSlim exitEvent = new ManualResetEventSlim(false);
                Console.CancelKeyPress += delegate(object sender, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    exitEvent.Set();
                };

                svc.StartInteractive();
                exitEvent.Wait();
                svc.StopInteractive();
                return 0;
            }

            ServiceBase.Run(new ServiceBase[] { new CustomOneKeyStartService(configPath, false) });
            return 0;
        }

        private static void RunProbe()
        {
            Console.WriteLine("正在枚举系统中的 DirectShow 视频采集设备（严格校验模式，与原版一致）...");
            List<UvcCameraInfo> list = UvcXuDetector.ProbeAllCameras(true);
            if (list.Count == 0)
            {
                Console.WriteLine("未发现任何视频采集设备。");
                return;
            }

            for (int i = 0; i < list.Count; i++)
            {
                UvcCameraInfo c = list[i];
                Console.WriteLine(string.Format("[{0}] {1}", i, c.FriendlyName));
                Console.WriteLine("    DevicePath : " + c.DevicePath);
                if (c.Vid != 0 || c.Pid != 0)
                {
                    bool isArmLift = (c.Vid == 0x1BCF && c.Pid == 0x2289);
                    Console.WriteLine(string.Format("    VID / PID  : 0x{0:X4} ({0}) / 0x{1:X4} ({1}) -> {2}",
                        c.Vid, c.Pid, isArmLift ? "智慧展台抬臂款 (KEY=1开 / KEY=3关)" : "非抬臂款 (KEY=3开/关切换，忽略KEY=1)"));
                }
                Console.WriteLine("    Supported  : " + c.Supported + " (" + c.Reason + ")");
                if (c.XuGuid != Guid.Empty)
                {
                    Console.WriteLine(string.Format("    XU GUID    : {0} (Node {1})", c.XuGuid, c.XuNodeId));
                    Console.WriteLine(string.Format("    Chip Info  : Reg20FF=0x{0:X4}, ChipType={1}, FW={2}, Sig={3}, ButtonPropId=0x{4:X2}",
                        c.ChipReg20FF, c.ChipType, c.FirmwareTag ?? "-", c.VendorSignature ?? "-", c.ButtonPropertyId));
                }
                if (c.Supported)
                {
                    Console.WriteLine(string.Format("    Button Now : {0} (raw={1})", c.ProbeButtonValue, c.ProbeRawHex ?? "-"));
                }
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("CustomOneKeyStart - 可自定义目标软件的展台一键/抬臂自启服务");
            Console.WriteLine();
            Console.WriteLine("用法:");
            Console.WriteLine("  CustomOneKeyStart.exe                 以 Windows 服务模式运行（交互式双击则进入控制台测试模式）");
            Console.WriteLine("  CustomOneKeyStart.exe --console       以控制台模式运行，实时显示检测到的按键值并测试拉起");
            Console.WriteLine("  CustomOneKeyStart.exe --probe         扫描所有摄像头并检测兼容的凌阳 UVC 扩展单元信息");
            Console.WriteLine("  CustomOneKeyStart.exe --config <path> 指定自定义 config.ini 路径");
        }
    }
}
