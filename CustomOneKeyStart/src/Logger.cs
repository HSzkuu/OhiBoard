using System;
using System.IO;
using System.Text;

namespace CustomOneKeyStart
{
    public sealed class Logger
    {
        private readonly object _lock = new object();
        private volatile bool _enabled = true;
        private volatile bool _consoleMode = false;
        private string _logPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CustomOneKeyStart.log");

        public bool ConsoleMode
        {
            get { return _consoleMode; }
            set { _consoleMode = value; }
        }

        public void Configure(bool enabled, string logPath)
        {
            lock (_lock)
            {
                _enabled = enabled;
                if (!string.IsNullOrWhiteSpace(logPath))
                {
                    _logPath = logPath;
                }
            }
        }

        public void Info(string message)
        {
            Write("INFO", message);
        }

        public void Warn(string message)
        {
            Write("WARN", message);
        }

        public void Error(string message)
        {
            Write("ERROR", message);
        }

        private void Write(string level, string message)
        {
            string line = string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}", DateTime.Now, level, message);

            if (_consoleMode)
            {
                try
                {
                    Console.WriteLine(line);
                }
                catch
                {
                }
            }

            if (!_enabled)
            {
                return;
            }

            lock (_lock)
            {
                try
                {
                    string dir = Path.GetDirectoryName(_logPath);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    // Rotate if log exceeds 5 MB
                    FileInfo fi = new FileInfo(_logPath);
                    if (fi.Exists && fi.Length > 5 * 1024 * 1024)
                    {
                        string bak = _logPath + ".bak";
                        if (File.Exists(bak)) File.Delete(bak);
                        File.Move(_logPath, bak);
                    }

                    File.AppendAllText(_logPath, line + Environment.NewLine, Encoding.UTF8);
                }
                catch
                {
                }
            }
        }
    }
}
