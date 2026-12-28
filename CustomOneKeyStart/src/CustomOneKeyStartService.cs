using System;
using System.IO;
using System.ServiceProcess;
using System.Threading;

namespace CustomOneKeyStart
{
    public sealed class CustomOneKeyStartService : ServiceBase
    {
        public const string DefaultServiceName = "CustomOneKeyStart";

        private readonly Logger _logger = new Logger();
        private readonly string _configPath;
        private readonly bool _consoleMode;
        private readonly object _triggerLock = new object();

        private AppConfig _config;
        private SerialTrigger _serialTrigger;
        private Thread _workerThread;
        private ManualResetEventSlim _stopEvent;
        private DateTime _lastLaunchUtc = DateTime.MinValue;
        private DateTime _lastCloseUtc = DateTime.MinValue;
        private int _startSub = -1;

        public CustomOneKeyStartService(string configPath, bool consoleMode)
        {
            ServiceName = DefaultServiceName;
            CanStop = true;
            CanPauseAndContinue = false;
            AutoLog = true;

            _configPath = string.IsNullOrWhiteSpace(configPath) ? AppConfig.DefaultConfigPath : configPath;
            _consoleMode = consoleMode;
            _logger.ConsoleMode = consoleMode;
        }

        public void StartInteractive()
        {
            OnStart(new string[0]);
        }

        public void StopInteractive()
        {
            OnStop();
        }

        protected override void OnStart(string[] args)
        {
            _config = AppConfig.Load(_configPath);
            _logger.Configure(_config.LogEnabled, _config.ResolvedLogPath);

            _logger.Info("==================================================");
            _logger.Info("CustomOneKeyStart 服务启动");
            _logger.Info("配置文件: " + _configPath + (File.Exists(_configPath) ? "" : " (不存在，使用默认值)"));
            _logger.Info("目标程序: " + _config.ExePath);
            if (!string.IsNullOrWhiteSpace(_config.Arguments))
            {
                _logger.Info("启动参数: " + _config.Arguments);
            }
            _logger.Info(string.Format("检测模式: {0} | 合臂自动关闭={1} | 抬臂机型=0x{2:X4}:0x{3:X4}",
                _config.CameraMode, _config.CloseOnFold, _config.ArmLiftVid, _config.ArmLiftPid));
            _logger.Info("防重进程名: " + (string.IsNullOrEmpty(_config.ResolvedProcessName) ? "(禁用，每次都启动)" : _config.ResolvedProcessName));

            _stopEvent = new ManualResetEventSlim(false);
            _startSub = -1;

            _serialTrigger = new SerialTrigger(_logger);
            _serialTrigger.OnOpenTriggered += HandleSerialOpenTriggered;
            _serialTrigger.Start(_config);

            if (_config.CameraEnabled)
            {
                _workerThread = new Thread(CameraPollLoop);
                _workerThread.IsBackground = true;
                _workerThread.SetApartmentState(ApartmentState.MTA);
                _workerThread.Start();
            }
            else
            {
                _logger.Info("摄像头 UVC 检测已在配置中禁用");
            }
        }

        protected override void OnStop()
        {
            _logger.Info("正在停止 CustomOneKeyStart 服务...");

            if (_stopEvent != null)
            {
                _stopEvent.Set();
            }

            if (_serialTrigger != null)
            {
                _serialTrigger.Dispose();
                _serialTrigger = null;
            }

            if (_workerThread != null && _workerThread.IsAlive)
            {
                if (!_workerThread.Join(3000))
                {
                    try { _workerThread.Interrupt(); } catch { }
                }
                _workerThread = null;
            }

            if (_stopEvent != null)
            {
                _stopEvent.Dispose();
                _stopEvent = null;
            }

            _logger.Info("CustomOneKeyStart 服务已停止");
        }

        private void ReloadConfigIfChanged()
        {
            try
            {
                if (!File.Exists(_configPath))
                {
                    return;
                }
                DateTime mtime = File.GetLastWriteTimeUtc(_configPath);
                if (mtime != _config.LastWriteUtc)
                {
                    bool prevSerialEnabled = _config.SerialEnabled;
                    string prevSerialPort = _config.SerialPortName;
                    int prevSerialBaud = _config.SerialBaudRate;

                    AppConfig next = AppConfig.Load(_configPath);
                    _config = next;
                    _logger.Configure(next.LogEnabled, next.ResolvedLogPath);
                    _logger.Info("检测到 config.ini 变更，已自动热重载配置 -> 目标程序: " + next.ExePath);

                    if (_serialTrigger != null &&
                        (prevSerialEnabled != next.SerialEnabled ||
                         !string.Equals(prevSerialPort, next.SerialPortName, StringComparison.OrdinalIgnoreCase) ||
                         prevSerialBaud != next.SerialBaudRate))
                    {
                        _serialTrigger.Start(next);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("热重载 config.ini 失败: " + ex.Message);
            }
        }

        private void HandleSerialOpenTriggered(string source)
        {
            ReloadConfigIfChanged();
            TriggerLaunch(source);
        }

        private void CameraPollLoop()
        {
            UvcXuDetector detector = new UvcXuDetector();
            bool loggedNoDevice = false;
            int configCheckCounter = 0;

            try
            {
                while (!_stopEvent.IsSet)
                {
                    configCheckCounter++;
                    if (configCheckCounter >= 10)
                    {
                        configCheckCounter = 0;
                        ReloadConfigIfChanged();
                    }

                    AppConfig cfg = _config;
                    if (!cfg.CameraEnabled)
                    {
                        if (detector.IsOpen) detector.Close();
                        _stopEvent.Wait(1000);
                        continue;
                    }

                    // Yield the consume-on-read Sunplus XU register while OhiBoard itself is running
                    // so the service and OhiBoard's built-in SunplusUvcMonitor never steal events from each other!
                    if (!cfg.CloseOnFold &&
                        string.Equals(cfg.ResolvedProcessName, "OhiBoard", StringComparison.OrdinalIgnoreCase) &&
                        ProcessLauncher.IsProcessRunning("OhiBoard"))
                    {
                        if (detector.IsOpen) detector.Close();
                        _stopEvent.Wait(500);
                        continue;
                    }

                    if (!detector.IsOpen)
                    {
                        if (!detector.TryOpenFirstSupported(cfg.DeviceNameFilter, cfg.VerifyVendorSignature, _logger, !loggedNoDevice))
                        {
                            if (!loggedNoDevice)
                            {
                                _logger.Info("未检测到通过校验的凌阳 UVC 展台设备，持续等待接入...");
                                loggedNoDevice = true;
                            }
                            _stopEvent.Wait(1500);
                            continue;
                        }
                        loggedNoDevice = false;
                    }

                    int keyVal;
                    int errCode;
                    string rawHex;
                    if (!detector.TryCheckButtonState(out keyVal, out errCode, out rawHex))
                    {
                        _logger.Warn(string.Format("读取设备按键状态失败 (err=0x{0:X})，准备重新枚举设备", errCode));
                        detector.Close();
                        loggedNoDevice = false;
                        _stopEvent.Wait(2000);
                        continue;
                    }

                    if (keyVal != 0 || cfg.LogZeroValues)
                    {
                        _logger.Info(string.Format("检测到按键/状态值: {0} (raw={1})", keyVal, rawHex));
                    }

                    if (cfg.MaxKeyValue > 0 && keyVal > cfg.MaxKeyValue)
                    {
                        _logger.Warn(string.Format("忽略异常键值 KEY={0} (超过 MaxKeyValue={1}, raw={2})", keyVal, cfg.MaxKeyValue, rawHex));
                    }
                    else if (keyVal != 0)
                    {
                        HandleCameraKey(cfg, detector.ActiveCamera, keyVal);
                    }

                    _stopEvent.Wait(cfg.PollIntervalMs);
                }
            }
            catch (ThreadInterruptedException)
            {
            }
            catch (Exception ex)
            {
                _logger.Error("摄像头轮询线程异常: " + ex.ToString());
            }
            finally
            {
                detector.Dispose();
            }
        }

        private void HandleCameraKey(AppConfig cfg, UvcCameraInfo cam, int keyVal)
        {
            string mode = (cfg.CameraMode ?? "zhihui").Trim().ToLowerInvariant();

            if (mode == "zhihui")
            {
                bool isArmLiftDev = (cam != null && cam.Vid == cfg.ArmLiftVid && cam.Pid == cfg.ArmLiftPid);

                if (keyVal == 1)
                {
                    if (isArmLiftDev)
                    {
                        TriggerLaunch("智慧展台抬臂启动 (KEY=1)");
                    }
                    else
                    {
                        _logger.Info(string.Format("非抬臂款设备 (VID=0x{0:X4}, PID=0x{1:X4})，按智慧展台规则忽略 KEY=1",
                            cam != null ? cam.Vid : 0, cam != null ? cam.Pid : 0));
                    }
                }
                else if (keyVal == 3)
                {
                    if (isArmLiftDev)
                    {
                        if (cfg.CloseOnFold)
                        {
                            TriggerClose("智慧展台合臂关闭 (KEY=3)");
                        }
                    }
                    else
                    {
                        // Non-arm-lift model: KEY=3 acts as toggle (close if running, else launch)
                        string procName = cfg.ResolvedProcessName;
                        if (!string.IsNullOrEmpty(procName) && ProcessLauncher.IsProcessRunning(procName))
                        {
                            if (cfg.CloseOnFold)
                            {
                                TriggerClose("智慧展台按键切换关闭 (KEY=3)");
                            }
                        }
                        else
                        {
                            TriggerLaunch("智慧展台按键切换启动 (KEY=3)");
                        }
                    }
                }
                // KEY 2/4/8 and all other values are intentionally ignored in Zhihui mode (matching BHRemoteControl.exe)
                return;
            }

            if (mode == "exact")
            {
                if (cfg.OpenKeyValues.Contains(keyVal))
                {
                    TriggerLaunch("精确键值启动 (KEY=" + keyVal + ")");
                }
                else if (cfg.CloseOnFold && cfg.CloseKeyValues.Contains(keyVal))
                {
                    TriggerClose("精确键值关闭 (KEY=" + keyVal + ")");
                }
                return;
            }

            // Legacy mode (TheImagingCenter OneKeyStartServer.exe)
            if (!cfg.IgnoreKeyValues.Contains(keyVal))
            {
                _startSub++;
                bool isImmediate = cfg.ImmediateKeyValues.Contains(keyVal);
                bool shouldFire = !cfg.FilterFirstNonImmediate || _startSub > 0 || isImmediate;

                if (shouldFire)
                {
                    _startSub++;
                    TriggerLaunch("UVC 按键/抬臂 (KEY=" + keyVal + ")");
                }
                else
                {
                    _logger.Info(string.Format("忽略服务启动后的首次非立即按键值 KEY={0}（防初始杂波）", keyVal));
                }
            }
        }

        private void TriggerLaunch(string reason)
        {
            lock (_triggerLock)
            {
                AppConfig cfg = _config;
                DateTime now = DateTime.UtcNow;
                double elapsedMs = (now - _lastLaunchUtc).TotalMilliseconds;
                if (cfg.LaunchCooldownMs > 0 && elapsedMs < cfg.LaunchCooldownMs)
                {
                    _logger.Info(string.Format("触发来源 [{0}] 处于启动冷却期内 ({1:F0}ms < {2}ms)，忽略", reason, elapsedMs, cfg.LaunchCooldownMs));
                    return;
                }

                _logger.Info("触发自动启动，来源: " + reason);
                if (ProcessLauncher.LaunchTarget(cfg, _consoleMode, _logger))
                {
                    _lastLaunchUtc = now;
                    _lastCloseUtc = DateTime.MinValue; // Allow immediate fold (KEY=3) right after lift (KEY=1)
                }
            }
        }

        private void TriggerClose(string reason)
        {
            lock (_triggerLock)
            {
                AppConfig cfg = _config;
                DateTime now = DateTime.UtcNow;
                double elapsedMs = (now - _lastCloseUtc).TotalMilliseconds;
                if (cfg.LaunchCooldownMs > 0 && elapsedMs < cfg.LaunchCooldownMs)
                {
                    _logger.Info(string.Format("触发来源 [{0}] 处于关闭冷却期内 ({1:F0}ms < {2}ms)，忽略", reason, elapsedMs, cfg.LaunchCooldownMs));
                    return;
                }

                if (ProcessLauncher.CloseTarget(cfg, _logger))
                {
                    _logger.Info("触发自动关闭，来源: " + reason);
                    _lastCloseUtc = now;
                    _lastLaunchUtc = DateTime.MinValue; // Allow immediate re-lift (KEY=1) right after fold (KEY=3)
                }
            }
        }
    }
}
