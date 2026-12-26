using System;
using System.Collections.Generic;
using System.IO;

namespace DevBridge.Core
{
    /// <summary>
    /// Runtime configuration for DevBridge loaded from config.json and DEVBRIDGE_* environment variables.
    /// </summary>
    public sealed class DevBridgeConfig
    {
        public const int DefaultPort = 18477;
        public const int DefaultMaxBodyBytes = 1048576;
        public const int DefaultMaxQueuedRequests = 32;
        public const int DefaultLogRingSize = 5000;

        public bool Enabled { get; set; } = true;
        public int Port { get; set; } = DefaultPort;
        public string CaptureDir { get; set; } = string.Empty;
        public bool AllowConsole { get; set; } = true;
        public bool AllowInput { get; set; } = true;
        public bool AllowFileWrite { get; set; } = true;
        public bool AllowConnect { get; set; } = true;
        public bool AllowXmlReload { get; set; } = true;
        public bool AllowExtensions { get; set; } = true;
        public bool AllowArbitraryPaths { get; set; } = false;
        public int MaxBodyBytes { get; set; } = DefaultMaxBodyBytes;
        public int MaxQueuedRequests { get; set; } = DefaultMaxQueuedRequests;
        public int LogRingSize { get; set; } = DefaultLogRingSize;

        public string EffectiveCaptureDir
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(CaptureDir))
                {
                    return Path.GetFullPath(CaptureDir);
                }
                return Path.Combine(GetDefaultDataDir(), "captures");
            }
        }

        public static string GetDefaultDataDir()
        {
            if (Environment.OSVersion.Platform == PlatformID.Unix || Environment.OSVersion.Platform == PlatformID.MacOSX)
            {
                string xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
                if (!string.IsNullOrWhiteSpace(xdg))
                {
                    return Path.Combine(xdg, "devbridge");
                }
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return Path.Combine(home, ".local", "share", "devbridge");
            }
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "DevBridge");
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".devbridge");
        }

        public static string GetSessionsDir()
        {
            return Path.Combine(GetDefaultDataDir(), "sessions");
        }

        public static string GetSessionFilePath(int port)
        {
            return Path.Combine(GetSessionsDir(), $"{port}.json");
        }

        public static DevBridgeConfig Load(string configPath, Func<string, string> envGetter = null)
        {
            DevBridgeConfig cfg = new DevBridgeConfig();
            if (!string.IsNullOrWhiteSpace(configPath) && File.Exists(configPath))
            {
                string raw = File.ReadAllText(configPath);
                Dictionary<string, object> map = MiniJson.ParseObject(raw);
                cfg.ApplyDictionary(map);
            }

            if (envGetter == null)
            {
                envGetter = Environment.GetEnvironmentVariable;
            }
            cfg.ApplyEnvOverrides(envGetter);
            cfg.Clamp();
            return cfg;
        }

        public void ApplyDictionary(Dictionary<string, object> map)
        {
            if (map == null) return;
            Enabled = MiniJson.GetBool(map, "enabled", Enabled);
            Port = MiniJson.GetInt(map, "port", Port);
            CaptureDir = MiniJson.GetString(map, "captureDir", CaptureDir);
            AllowConsole = MiniJson.GetBool(map, "allowConsole", AllowConsole);
            AllowInput = MiniJson.GetBool(map, "allowInput", AllowInput);
            AllowFileWrite = MiniJson.GetBool(map, "allowFileWrite", AllowFileWrite);
            AllowConnect = MiniJson.GetBool(map, "allowConnect", AllowConnect);
            AllowXmlReload = MiniJson.GetBool(map, "allowXmlReload", AllowXmlReload);
            AllowExtensions = MiniJson.GetBool(map, "allowExtensions", AllowExtensions);
            AllowArbitraryPaths = MiniJson.GetBool(map, "allowArbitraryPaths", AllowArbitraryPaths);
            MaxBodyBytes = MiniJson.GetInt(map, "maxBodyBytes", MaxBodyBytes);
            MaxQueuedRequests = MiniJson.GetInt(map, "maxQueuedRequests", MaxQueuedRequests);
            LogRingSize = MiniJson.GetInt(map, "logRingSize", LogRingSize);
        }

        public void ApplyEnvOverrides(Func<string, string> envGetter)
        {
            if (envGetter == null) return;
            string enabledEnv = envGetter("DEVBRIDGE_ENABLED");
            if (!string.IsNullOrWhiteSpace(enabledEnv))
            {
                if (enabledEnv == "0" || enabledEnv.Equals("false", StringComparison.OrdinalIgnoreCase)) Enabled = false;
                else if (enabledEnv == "1" || enabledEnv.Equals("true", StringComparison.OrdinalIgnoreCase)) Enabled = true;
            }

            string portEnv = envGetter("DEVBRIDGE_PORT");
            if (!string.IsNullOrWhiteSpace(portEnv) && int.TryParse(portEnv, out int parsedPort))
            {
                Port = parsedPort;
            }

            string capEnv = envGetter("DEVBRIDGE_CAPTURE_DIR");
            if (!string.IsNullOrWhiteSpace(capEnv))
            {
                CaptureDir = capEnv;
            }
        }

        public void Clamp()
        {
            if (Port < 1024 || Port > 65535) Port = DefaultPort;
            if (MaxBodyBytes < 1024) MaxBodyBytes = 1024;
            if (MaxBodyBytes > 16 * 1024 * 1024) MaxBodyBytes = 16 * 1024 * 1024;
            if (MaxQueuedRequests < 4) MaxQueuedRequests = 4;
            if (MaxQueuedRequests > 256) MaxQueuedRequests = 256;
            if (LogRingSize < 100) LogRingSize = 100;
            if (LogRingSize > 50000) LogRingSize = 50000;
        }
    }
}
