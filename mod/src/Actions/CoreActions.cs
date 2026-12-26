using System;
using System.Collections.Generic;
using System.Reflection;
using DevBridge.Core;
using UnityEngine;

namespace DevBridge.Actions
{
    internal static class CoreActions
    {
        private static readonly MethodInfo QuickContinueMethod =
            typeof(XUiC_MainMenu).GetMethod("quickContinue", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo NewsContinueMethod =
            typeof(XUiC_NewsScreen).GetMethod("BtnContinue_OnPress", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        private static readonly object PwLock = new object();
        private static bool hasSavedPasswordSnapshot;
        private static string savedPasswordCache;
        private static bool disconnectHooked;

        public static HttpReply GetState()
        {
            GameManager gm = GameManager.Instance;
            World world = gm != null ? gm.World : null;
            EntityPlayerLocal player = world != null ? world.GetPrimaryPlayer() : null;

            List<XUi> xuis = UiActions.CollectXuisOnce();
            bool spawnOpen = UiActions.FindOpenController<XUiC_SpawnSelectionWindow>(xuis, out _) != null;
            bool newsOpen = UiActions.FindOpenController<XUiC_NewsScreen>(xuis, out _) != null;
            bool menuOpen = UiActions.FindOpenController<XUiC_MainMenu>(xuis, out _) != null;

            string phase;
            if (spawnOpen) phase = "spawn_screen";
            else if (newsOpen) phase = "news_splash";
            else if (player != null && world != null && !player.IsDead() && gm.gameStateManager != null && gm.gameStateManager.IsGameStarted())
            {
                phase = gm.IsPaused() ? "paused" : "in_world";
            }
            else if (menuOpen || (DevBridgeMod.MainMenuReached && world == null)) phase = "main_menu";
            else if (!DevBridgeMod.MainMenuReached && world == null) phase = "initializing";
            else phase = "loading";

            Dictionary<string, object> state = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["instanceId"] = DevBridgeMod.InstanceId,
                ["phase"] = phase,
                ["mainMenuReached"] = DevBridgeMod.MainMenuReached,
                ["worldStarted"] = DevBridgeMod.WorldStarted,
                ["paused"] = gm != null && gm.IsPaused(),
                ["fps"] = Time.unscaledDeltaTime > 1e-5f ? (float)(1.0 / Time.unscaledDeltaTime) : 0f,
                ["screenW"] = Screen.width,
                ["screenH"] = Screen.height,
                ["origin"] = new[] { Origin.position.x, Origin.position.y, Origin.position.z },
                ["openWindows"] = UiActions.ListOpenWindowIds(xuis)
            };

            if (world != null)
            {
                int day = GameUtils.WorldTimeToDays(world.worldTime);
                int hour = GameUtils.WorldTimeToHours(world.worldTime);
                int minute = GameUtils.WorldTimeToMinutes(world.worldTime);
                state["world"] = new Dictionary<string, object>
                {
                    ["day"] = day,
                    ["hour"] = hour,
                    ["minute"] = minute,
                    ["worldTime"] = world.worldTime
                };
            }

            if (player != null)
            {
                Camera cam = player.playerCamera;
                Dictionary<string, object> pDict = new Dictionary<string, object>
                {
                    ["name"] = player.EntityName ?? string.Empty,
                    ["pos"] = new[] { player.position.x, player.position.y, player.position.z },
                    ["rot"] = new[] { player.rotation.x, player.rotation.y, player.rotation.z },
                    ["eyeHeight"] = player.GetEyeHeight(),
                    ["dead"] = player.IsDead(),
                    ["biome"] = player.biomeStandingOn != null ? (player.biomeStandingOn.m_sBiomeName ?? string.Empty) : string.Empty,
                    ["poi"] = (player.prefab != null && player.prefab.prefab != null) ? (player.prefab.prefab.PrefabName ?? string.Empty) : string.Empty
                };
                if (cam != null)
                {
                    pDict["camera"] = new Dictionary<string, object>
                    {
                        ["hdr"] = cam.allowHDR,
                        ["fov"] = cam.fieldOfView,
                        ["rect"] = new[] { cam.rect.x, cam.rect.y, cam.rect.width, cam.rect.height },
                        ["pixelRect"] = new[] { cam.pixelRect.x, cam.pixelRect.y, cam.pixelRect.width, cam.pixelRect.height },
                        ["scenePos"] = new[] { cam.transform.position.x, cam.transform.position.y, cam.transform.position.z }
                    };
                }
                state["player"] = pDict;
            }

            return MainThreadRouter.Ok(state);
        }

        public static HttpReply DoContinue()
        {
            List<XUi> xuis = UiActions.CollectXuisOnce();
            XUiC_NewsScreen news = UiActions.FindOpenController<XUiC_NewsScreen>(xuis, out _);
            if (news != null && NewsContinueMethod != null)
            {
                NewsContinueMethod.Invoke(news, new object[] { null, -1 });
                return MainThreadRouter.Ok(new Dictionary<string, object> { ["action"] = "newsContinue" });
            }

            XUiC_MainMenu mm = UiActions.FindOpenController<XUiC_MainMenu>(xuis, out _);
            if (mm == null)
            {
                return MainThreadRouter.Err(409, "main_menu_not_open");
            }
            if (QuickContinueMethod == null)
            {
                return MainThreadRouter.Err(500, "quickContinue_method_missing");
            }
            QuickContinueMethod.Invoke(mm, null);
            return MainThreadRouter.Ok(new Dictionary<string, object> { ["action"] = "quickContinue" });
        }

        public static HttpReply DoConnect(Dictionary<string, object> body)
        {
            if (!DevBridgeMod.Config.AllowConnect)
            {
                return MainThreadRouter.Err(403, "connect_disabled");
            }

            string ip = MiniJson.GetString(body, "ip", "127.0.0.1");
            int port = MiniJson.GetInt(body, "port", 26900);
            string password = MiniJson.GetString(body, "password", string.Empty);

            ConnectionManager cm = SingletonMonoBehaviour<ConnectionManager>.Instance;
            if (cm == null)
            {
                return MainThreadRouter.Err(500, "connection_manager_unavailable");
            }

            if (!disconnectHooked)
            {
                cm.OnDisconnectFromServer += OnDisconnectCleanup;
                disconnectHooked = true;
            }

            GameServerInfo gsi = new GameServerInfo();
            gsi.SetValue(GameInfoString.IP, ip);
            gsi.SetValue(GameInfoInt.Port, port);

            bool hasPassword = !string.IsNullOrEmpty(password);
            if (hasPassword)
            {
                // Snapshot prior cache so transient automation passwords are never persisted across sessions.
                lock (PwLock)
                {
                    if (!hasSavedPasswordSnapshot)
                    {
                        savedPasswordCache = GamePrefs.GetString(EnumGamePrefs.ServerPasswordCache);
                        hasSavedPasswordSnapshot = true;
                    }
                }
                ServerInfoCache.Instance?.SavePassword(gsi, password);
            }

            cm.Connect(gsi);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["action"] = "connect",
                ["ip"] = ip,
                ["port"] = port,
                ["hasPassword"] = hasPassword,
                ["passwordCacheRestorePending"] = hasPassword
            });
        }

        private static void OnDisconnectCleanup()
        {
            RestorePendingPasswordCache("disconnect");
        }

        internal static void RestorePendingPasswordCache(string reason)
        {
            string toRestore;
            lock (PwLock)
            {
                if (!hasSavedPasswordSnapshot) return;
                toRestore = savedPasswordCache;
                savedPasswordCache = null;
                hasSavedPasswordSnapshot = false;
            }

            try
            {
                GamePrefs.Set(EnumGamePrefs.ServerPasswordCache, toRestore ?? string.Empty);
                DevBridgeMod.Logs.Add("Log", $"[DevBridge] Restored ServerPasswordCache ({reason}).", string.Empty);
            }
            catch (Exception ex)
            {
                CompatShims.LogError("[DevBridge] Failed restoring ServerPasswordCache: " + ex.Message);
            }
        }

        public static HttpReply DoSpawn(Dictionary<string, object> body)
        {
            List<XUi> xuis = UiActions.CollectXuisOnce();
            XUiC_SpawnSelectionWindow win = UiActions.FindOpenController<XUiC_SpawnSelectionWindow>(xuis, out _);
            if (win == null)
            {
                EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
                if (player != null && !player.IsDead())
                {
                    return MainThreadRouter.Ok(new Dictionary<string, object> { ["status"] = "already_in_world" });
                }
                return MainThreadRouter.Err(409, "spawn_window_not_open");
            }

            string mStr = MiniJson.GetString(body, "method", "default").ToLowerInvariant();
            SpawnMethod method;
            switch (mStr)
            {
                case "bedroll": method = SpawnMethod.OnBedRoll; break;
                case "nearbedroll": method = SpawnMethod.NearBedroll; break;
                case "backpack": method = SpawnMethod.NearBackpack; break;
                case "random": method = SpawnMethod.NewRandomSpawn; break;
                case "death": method = SpawnMethod.NearDeath; break;
                default: method = SpawnMethod.Invalid; break;
            }

            win.SpawnButtonPressed(method, -1);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["action"] = "spawn",
                ["method"] = method.ToString()
            });
        }

        public static HttpReply DoCmd(Dictionary<string, object> body)
        {
            if (!DevBridgeMod.Config.AllowConsole)
            {
                return MainThreadRouter.Err(403, "console_disabled");
            }
            string cmd = MiniJson.GetString(body, "cmd", string.Empty).Trim();
            if (string.IsNullOrEmpty(cmd))
            {
                return MainThreadRouter.Err(400, "missing_cmd");
            }
            if (SdtdConsole.Instance == null)
            {
                return MainThreadRouter.Err(500, "console_unavailable");
            }
            List<string> lines = SdtdConsole.Instance.ExecuteSync(cmd, null) ?? new List<string>();
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["cmd"] = cmd,
                ["lines"] = lines
            });
        }

        public static HttpReply DoDisconnect()
        {
            InputActions.ClearAll();
            RestorePendingPasswordCache("manual_disconnect");
            GameManager.Instance?.Disconnect();
            return MainThreadRouter.Ok(new Dictionary<string, object> { ["action"] = "disconnect" });
        }

        public static HttpReply DoQuit()
        {
            InputActions.ClearAll();
            RestorePendingPasswordCache("manual_quit");
            Application.Quit();
            return MainThreadRouter.Ok(new Dictionary<string, object> { ["action"] = "quit" });
        }
    }
}
