using System;
using System.IO.Ports;
using System.Text;

namespace CustomOneKeyStart
{
    public sealed class SerialTrigger : IDisposable
    {
        // "KEY1"
        private static readonly byte[] CmdKey1 = new byte[] { 0x4B, 0x45, 0x59, 0x31 };
        // "SRC\x00\x01\x17" (HZB DeviceOpen)
        private static readonly byte[] CmdHzbOpen = new byte[] { 0x53, 0x52, 0x43, 0x00, 0x01, 0x17 };
        // "SQ!"
        private static readonly byte[] CmdAck = new byte[] { 0x53, 0x51, 0x21 };

        private readonly Logger _logger;
        private SerialPort _port;
        private bool _sendAck;

        public event Action<string> OnOpenTriggered;

        public SerialTrigger(Logger logger)
        {
            _logger = logger;
        }

        public void Start(AppConfig cfg)
        {
            Stop();
            if (!cfg.SerialEnabled)
            {
                return;
            }

            _sendAck = cfg.SerialSendAck;
            string portName = (cfg.SerialPortName ?? string.Empty).Trim();
            if (portName.Length == 0)
            {
                string[] ports = SerialPort.GetPortNames();
                if (ports.Length == 0)
                {
                    _logger.Warn("串口已启用，但系统未找到任何可用 COM 口");
                    return;
                }
                portName = ports[0];
            }

            try
            {
                _port = new SerialPort(portName, cfg.SerialBaudRate, Parity.None, 8, StopBits.One);
                _port.DataReceived += Port_DataReceived;
                _port.ErrorReceived += Port_ErrorReceived;
                _port.Open();
                _logger.Info(string.Format("串口监听已启动: {0} @ {1}bps", portName, cfg.SerialBaudRate));
            }
            catch (Exception ex)
            {
                _logger.Error(string.Format("打开串口 {0} 失败: {1}", portName, ex.Message));
                Stop();
            }
        }

        public void Stop()
        {
            if (_port != null)
            {
                try
                {
                    _port.DataReceived -= Port_DataReceived;
                    _port.ErrorReceived -= Port_ErrorReceived;
                    if (_port.IsOpen) _port.Close();
                    _port.Dispose();
                }
                catch
                {
                }
                _port = null;
            }
        }

        public void Dispose()
        {
            Stop();
        }

        private void Port_ErrorReceived(object sender, SerialErrorReceivedEventArgs e)
        {
            _logger.Warn("串口接收错误: " + e.EventType);
        }

        private void Port_DataReceived(object sender, SerialDataReceivedEventArgs e)
        {
            try
            {
                SerialPort port = _port;
                if (port == null || !port.IsOpen) return;

                int count = port.BytesToRead;
                if (count <= 0) return;

                byte[] buf = new byte[count];
                int read = port.Read(buf, 0, count);
                if (read <= 0) return;

                StringBuilder hex = new StringBuilder(read * 3);
                for (int i = 0; i < read; i++)
                {
                    if (i > 0) hex.Append(' ');
                    hex.Append(buf[i].ToString("X2"));
                }
                _logger.Info("收到串口数据: " + hex.ToString());

                string matched = null;
                if (ContainsBytes(buf, read, CmdKey1))
                {
                    matched = "串口 KEY1";
                }
                else if (ContainsBytes(buf, read, CmdHzbOpen))
                {
                    matched = "串口 HZB DeviceOpen";
                }

                if (matched != null)
                {
                    if (_sendAck)
                    {
                        try { port.Write(CmdAck, 0, CmdAck.Length); } catch { }
                    }
                    Action<string> handler = OnOpenTriggered;
                    if (handler != null)
                    {
                        handler(matched);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Error("处理串口数据异常: " + ex.Message);
            }
        }

        private static bool ContainsBytes(byte[] haystack, int haystackLen, byte[] needle)
        {
            if (haystackLen < needle.Length) return false;
            for (int i = 0; i <= haystackLen - needle.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        ok = false;
                        break;
                    }
                }
                if (ok) return true;
            }
            return false;
        }
    }
}
