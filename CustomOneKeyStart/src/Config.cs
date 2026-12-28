using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace CustomOneKeyStart
{
    public sealed class AppConfig
    {
        // [Target]
        public string ExePath { get; set; }
        public string Arguments { get; set; }
        public string WorkingDirectory { get; set; }
        public string ProcessName { get; set; }
        public int LaunchCooldownMs { get; set; }

        // [Camera]
        public bool CameraEnabled { get; set; }
        public string CameraMode { get; set; }
        public bool CloseOnFold { get; set; }
        public ushort ArmLiftVid { get; set; }
        public ushort ArmLiftPid { get; set; }
        public HashSet<int> OpenKeyValues { get; set; }
        public HashSet<int> CloseKeyValues { get; set; }
        public int PollIntervalMs { get; set; }
        public string DeviceNameFilter { get; set; }
        public bool VerifyVendorSignature { get; set; }
        public int MaxKeyValue { get; set; }
        public HashSet<int> IgnoreKeyValues { get; set; }
        public HashSet<int> ImmediateKeyValues { get; set; }
        public bool FilterFirstNonImmediate { get; set; }

        // [Serial]
        public bool SerialEnabled { get; set; }
        public string SerialPortName { get; set; }
        public int SerialBaudRate { get; set; }
        public bool SerialSendAck { get; set; }

        // [Logging]
        public bool LogEnabled { get; set; }
        public string LogPath { get; set; }
        public bool LogZeroValues { get; set; }

        public DateTime LastWriteUtc { get; private set; }

        public AppConfig()
        {
            ExePath = @"C:\Windows\System32\notepad.exe";
            Arguments = string.Empty;
            WorkingDirectory = string.Empty;
            ProcessName = string.Empty;
            LaunchCooldownMs = 600;

            CameraEnabled = true;
            CameraMode = "zhihui";
            CloseOnFold = true;
            ArmLiftVid = 0x1BCF; // 7119
            ArmLiftPid = 0x2289; // 8841
            OpenKeyValues = new HashSet<int>(new[] { 1 });
            CloseKeyValues = new HashSet<int>(new[] { 3 });
            PollIntervalMs = 100;
            DeviceNameFilter = string.Empty;
            VerifyVendorSignature = true;
            MaxKeyValue = 15;
            IgnoreKeyValues = new HashSet<int>(new[] { 0, 3, 9 });
            ImmediateKeyValues = new HashSet<int>(new[] { 1 });
            FilterFirstNonImmediate = true;

            SerialEnabled = false;
            SerialPortName = "COM1";
            SerialBaudRate = 19200;
            SerialSendAck = true;

            LogEnabled = true;
            LogPath = "CustomOneKeyStart.log";
            LogZeroValues = false;
            LastWriteUtc = DateTime.MinValue;
        }

        public static string DefaultConfigPath
        {
            get { return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "config.ini"); }
        }

        public string ResolvedLogPath
        {
            get
            {
                if (string.IsNullOrWhiteSpace(LogPath))
                {
                    return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "CustomOneKeyStart.log");
                }
                if (Path.IsPathRooted(LogPath))
                {
                    return LogPath;
                }
                return Path.Combine(AppDomain.CurrentDomain.BaseDirectory, LogPath);
            }
        }

        public string ResolvedProcessName
        {
            get
            {
                string name = (ProcessName ?? string.Empty).Trim();
                if (string.Equals(name, "NONE", StringComparison.OrdinalIgnoreCase))
                {
                    return string.Empty;
                }
                if (name.Length > 0)
                {
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        name = name.Substring(0, name.Length - 4);
                    }
                    return name;
                }
                if (!string.IsNullOrWhiteSpace(ExePath))
                {
                    return Path.GetFileNameWithoutExtension(ExePath.Trim().Trim('"'));
                }
                return string.Empty;
            }
        }

        public static AppConfig Load(string path)
        {
            AppConfig cfg = new AppConfig();
            if (!File.Exists(path))
            {
                return cfg;
            }

            cfg.LastWriteUtc = File.GetLastWriteTimeUtc(path);
            string section = string.Empty;

            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#"))
                {
                    continue;
                }
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    section = line.Substring(1, line.Length - 2).Trim().ToLowerInvariant();
                    continue;
                }

                int eq = line.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();

                ApplyKeyValue(cfg, section, key, val);
            }

            if (cfg.PollIntervalMs < 20) cfg.PollIntervalMs = 20;
            if (cfg.LaunchCooldownMs < 0) cfg.LaunchCooldownMs = 0;
            if (cfg.SerialBaudRate <= 0) cfg.SerialBaudRate = 19200;

            return cfg;
        }

        private static void ApplyKeyValue(AppConfig cfg, string section, string key, string val)
        {
            switch (section)
            {
                case "target":
                    if (key == "exepath") cfg.ExePath = val.Trim('"');
                    else if (key == "arguments") cfg.Arguments = val;
                    else if (key == "workingdirectory") cfg.WorkingDirectory = val.Trim('"');
                    else if (key == "processname") cfg.ProcessName = val;
                    else if (key == "launchcooldownms") cfg.LaunchCooldownMs = ParseInt(val, cfg.LaunchCooldownMs);
                    break;

                case "camera":
                    if (key == "enabled") cfg.CameraEnabled = ParseBool(val, cfg.CameraEnabled);
                    else if (key == "mode") cfg.CameraMode = val.Trim().ToLowerInvariant();
                    else if (key == "closeonfold") cfg.CloseOnFold = ParseBool(val, cfg.CloseOnFold);
                    else if (key == "armliftvid") cfg.ArmLiftVid = ParseHexOrDecUShort(val, cfg.ArmLiftVid);
                    else if (key == "armliftpid") cfg.ArmLiftPid = ParseHexOrDecUShort(val, cfg.ArmLiftPid);
                    else if (key == "openkeyvalues") cfg.OpenKeyValues = ParseIntSet(val);
                    else if (key == "closekeyvalues") cfg.CloseKeyValues = ParseIntSet(val);
                    else if (key == "pollintervalms") cfg.PollIntervalMs = ParseInt(val, cfg.PollIntervalMs);
                    else if (key == "devicenamefilter") cfg.DeviceNameFilter = val;
                    else if (key == "verifyvendorsignature") cfg.VerifyVendorSignature = ParseBool(val, cfg.VerifyVendorSignature);
                    else if (key == "maxkeyvalue") cfg.MaxKeyValue = ParseInt(val, cfg.MaxKeyValue);
                    else if (key == "ignorekeyvalues") cfg.IgnoreKeyValues = ParseIntSet(val);
                    else if (key == "immediatekeyvalues") cfg.ImmediateKeyValues = ParseIntSet(val);
                    else if (key == "filterfirstnonimmediate") cfg.FilterFirstNonImmediate = ParseBool(val, cfg.FilterFirstNonImmediate);
                    break;

                case "serial":
                    if (key == "enabled") cfg.SerialEnabled = ParseBool(val, cfg.SerialEnabled);
                    else if (key == "portname") cfg.SerialPortName = val;
                    else if (key == "baudrate") cfg.SerialBaudRate = ParseInt(val, cfg.SerialBaudRate);
                    else if (key == "sendack") cfg.SerialSendAck = ParseBool(val, cfg.SerialSendAck);
                    break;

                case "logging":
                    if (key == "enabled") cfg.LogEnabled = ParseBool(val, cfg.LogEnabled);
                    else if (key == "logpath") cfg.LogPath = val.Trim('"');
                    else if (key == "logzerovalues") cfg.LogZeroValues = ParseBool(val, cfg.LogZeroValues);
                    break;
            }
        }

        private static bool ParseBool(string val, bool fallback)
        {
            if (string.IsNullOrWhiteSpace(val)) return fallback;
            string s = val.Trim().ToLowerInvariant();
            if (s == "true" || s == "1" || s == "yes" || s == "on" || s == "enable") return true;
            if (s == "false" || s == "0" || s == "no" || s == "off" || s == "disable") return false;
            return fallback;
        }

        private static int ParseInt(string val, int fallback)
        {
            int parsed;
            return int.TryParse(val, out parsed) ? parsed : fallback;
        }

        private static ushort ParseHexOrDecUShort(string val, ushort fallback)
        {
            if (string.IsNullOrWhiteSpace(val)) return fallback;
            string s = val.Trim();
            ushort parsed;
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ushort.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
            }
            // Prefer hex (e.g. 1BCF, 2289); if all digits and > 9999 fallback to decimal? Always try hex first when 4 hex chars
            if (ushort.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed))
            {
                return parsed;
            }
            return ushort.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) ? parsed : fallback;
        }

        private static HashSet<int> ParseIntSet(string val)
        {
            HashSet<int> set = new HashSet<int>();
            if (string.IsNullOrWhiteSpace(val))
            {
                return set;
            }
            string[] parts = val.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string p in parts)
            {
                int n;
                if (int.TryParse(p.Trim(), out n))
                {
                    set.Add(n);
                }
            }
            return set;
        }
    }
}
