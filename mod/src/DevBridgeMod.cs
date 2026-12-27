using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using DevBridge.Actions;
using DevBridge.Core;
using UnityEngine;

namespace DevBridge
{
    /// <summary>
    /// Mod entry point for DevBridge. Automatically skips dedicated servers and EAC launches,
    /// writes a private per-port session file, and cleanly detaches on shutdown.
    /// </summary>
    public sealed class DevBridgeMod : IModApi
    {
        public const string Version = "1.0.2";

        private static volatile bool mainMenuReached;
        private static volatile bool worldStarted;
        private static volatile bool handlersRegistered;

        internal static bool MainMenuReached { get => mainMenuReached; set => mainMenuReached = value; }
        internal static bool WorldStarted { get => worldStarted; set => worldStarted = value; }
        internal static DevBridgeConfig Config { get; private set; } = new DevBridgeConfig();
        internal static LogRingBuffer Logs { get; private set; } = new LogRingBuffer(DevBridgeConfig.DefaultLogRingSize);
        internal static PerfRingStats Perf { get; } = new PerfRingStats(1200);
        internal static DevBridgeRunner Runner { get; private set; }
        internal static string InstanceId { get; private set; } = string.Empty;
        internal static string ModPath { get; private set; } = string.Empty;

        private static DevBridgeServer server;
        private static string sessionFilePath;
        private static int sessionPid;

        [DllImport("libc", SetLastError = true)]
        private static extern int chmod(string path, int mode);

        public void InitMod(Mod _modInstance)
        {
            if (GameManager.IsDedicatedServer)
            {
                return;
            }

            ModPath = _modInstance != null ? (_modInstance.Path ?? string.Empty) : string.Empty;
            string configPath = string.IsNullOrEmpty(ModPath) ? string.Empty : Path.Combine(ModPath, "config.json");

            if (!DevBridgeConfig.TryLoad(configPath, out DevBridgeConfig loaded, out string configError))
            {
                CompatShims.LogError($"[DevBridge] Not started: {configPath} is invalid: {configError} Fix the file and restart the game.");
                return;
            }
            Config = loaded;

            if (!Config.Enabled)
            {
                Log.Out("[DevBridge] Disabled via config.json or DEVBRIDGE_ENABLED=0.");
                return;
            }

            Logs = new LogRingBuffer(Config.LogRingSize);
            InstanceId = Guid.NewGuid().ToString("N");
            sessionPid = Process.GetCurrentProcess().Id;
            string token = DevBridgeSecurity.GenerateSessionToken();

            EnsureRunner();
            server = new DevBridgeServer(Config, token, InstanceId);
            if (!server.Start(out string err))
            {
                CompatShims.LogError($"[DevBridge] v{Version} failed to bind http://127.0.0.1:{Config.Port}/: {err}");
                server.Dispose();
                server = null;
                return;
            }

            WriteSessionFile(Config.Port, token, sessionPid, InstanceId);
            RegisterHandlers();

            Log.Out($"[DevBridge] v{Version} listening on http://127.0.0.1:{Config.Port}/ (token auth required; session file written).");
        }

        private static void RegisterHandlers()
        {
            if (handlersRegistered) return;
            Application.logMessageReceivedThreaded += OnUnityLog;
            ModEvents.MainMenuOpened.RegisterHandler(OnMainMenuOpened);
            ModEvents.GameStartDone.RegisterHandler(OnGameStartDone);
            ModEvents.PlayerSpawnedInWorld.RegisterHandler(OnPlayerSpawnedInWorld);
            ModEvents.WorldShuttingDown.RegisterHandler(OnWorldShuttingDown);
            ModEvents.GameShutdown.RegisterHandler(OnGameShutdown);
            ModEvents.UnityUpdate.RegisterHandler(OnUnityUpdate);
            handlersRegistered = true;
        }

        private static void UnregisterHandlers(bool skipGameShutdown = false)
        {
            if (!handlersRegistered) return;
            Application.logMessageReceivedThreaded -= OnUnityLog;
            ModEvents.MainMenuOpened.UnregisterHandler(OnMainMenuOpened);
            ModEvents.GameStartDone.UnregisterHandler(OnGameStartDone);
            ModEvents.PlayerSpawnedInWorld.UnregisterHandler(OnPlayerSpawnedInWorld);
            ModEvents.WorldShuttingDown.UnregisterHandler(OnWorldShuttingDown);
            if (!skipGameShutdown)
            {
                ModEvents.GameShutdown.UnregisterHandler(OnGameShutdown);
            }
            ModEvents.UnityUpdate.UnregisterHandler(OnUnityUpdate);
            handlersRegistered = false;
        }

        internal static void EnsureRunner()
        {
            if (Runner != null) return;
            GameObject go = new GameObject("DevBridge_Runner");
            UnityEngine.Object.DontDestroyOnLoad(go);
            Runner = go.AddComponent<DevBridgeRunner>();
        }

        private static void WriteSessionFile(int port, string token, int pid, string instId)
        {
            try
            {
                string dir = DevBridgeConfig.GetSessionsDir();
                Directory.CreateDirectory(dir);
                SetUnixPermissions(dir, 448); // 0700

                string target = DevBridgeConfig.GetSessionFilePath(port);
                string tmp = target + "." + instId + ".tmp";
                string payload = MiniJson.Stringify(new Dictionary<string, object>
                {
                    ["name"] = "DevBridge",
                    ["version"] = Version,
                    ["port"] = port,
                    ["token"] = token,
                    ["pid"] = pid,
                    ["instanceId"] = instId,
                    ["captureDir"] = Config.EffectiveCaptureDir,
                    ["startedAt"] = DateTime.UtcNow.ToString("o")
                });

                File.WriteAllText(tmp, payload);
                SetUnixPermissions(tmp, 384); // 0600

                if (File.Exists(target))
                {
                    File.Delete(target);
                }
                File.Move(tmp, target);
                SetUnixPermissions(target, 384); // 0600
                sessionFilePath = target;
            }
            catch (Exception ex)
            {
                CompatShims.LogError("[DevBridge] Failed to write session file: " + ex.Message);
            }
        }

        private static void RemoveSessionFileIfOwned()
        {
            if (string.IsNullOrEmpty(sessionFilePath)) return;
            try
            {
                if (!File.Exists(sessionFilePath)) return;
                string raw = File.ReadAllText(sessionFilePath);
                Dictionary<string, object> map = MiniJson.ParseObject(raw);
                int filePid = MiniJson.GetInt(map, "pid", -1);
                string fileInst = MiniJson.GetString(map, "instanceId", string.Empty);
                if (filePid == sessionPid && string.Equals(fileInst, InstanceId, StringComparison.Ordinal))
                {
                    File.Delete(sessionFilePath);
                }
            }
            catch
            {
                // Best effort cleanup on exit.
            }
            finally
            {
                sessionFilePath = null;
            }
        }

        private static void SetUnixPermissions(string path, int octalMode)
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix && Environment.OSVersion.Platform != PlatformID.MacOSX)
            {
                return;
            }
            try
            {
                chmod(path, octalMode);
            }
            catch
            {
            }
        }

        private static void OnUnityLog(string condition, string stackTrace, LogType type)
        {
            Logs.Add(type.ToString(), condition, stackTrace);
        }

        private static void OnMainMenuOpened(ref ModEvents.SMainMenuOpenedData _)
        {
            mainMenuReached = true;
            worldStarted = false;
            EnsureRunner();
        }

        private static void OnGameStartDone(ref ModEvents.SGameStartDoneData _)
        {
            worldStarted = true;
            CoreActions.RestorePendingPasswordCache("game_start_done");
            EnsureRunner();
        }

        private static void OnPlayerSpawnedInWorld(ref ModEvents.SPlayerSpawnedInWorldData _)
        {
            CoreActions.RestorePendingPasswordCache("player_spawned");
        }

        private static void OnWorldShuttingDown(ref ModEvents.SWorldShuttingDownData _)
        {
            worldStarted = false;
            InputActions.ClearAll();
            CoreActions.RestorePendingPasswordCache("world_shutdown");
        }

        private static void OnUnityUpdate(ref ModEvents.SUnityUpdateData _)
        {
            float dtMs = Time.unscaledDeltaTime * 1000f;
            if (dtMs > 0f && dtMs < 10000f)
            {
                Perf.RecordFrameMs(dtMs);
            }
            InputActions.Tick();
            EnsureRunner();
            server?.DrainMainThreadQueue();
        }

        private static void OnGameShutdown(ref ModEvents.SGameShutdownData _)
        {
            InputActions.ClearAll();
            CoreActions.RestorePendingPasswordCache("game_shutdown");
            UnregisterHandlers(skipGameShutdown: true);
            server?.Dispose();
            server = null;
            RemoveSessionFileIfOwned();
            if (Runner != null)
            {
                UnityEngine.Object.Destroy(Runner.gameObject);
                Runner = null;
            }
        }
    }

    internal sealed class DevBridgeRunner : MonoBehaviour
    {
        private void Awake()
        {
            DontDestroyOnLoad(gameObject);
        }
    }
}
