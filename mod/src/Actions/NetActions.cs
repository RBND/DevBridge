using System;
using System.Collections.Generic;
using DevBridge.Core;

namespace DevBridge.Actions
{
    internal static class NetActions
    {
        public static HttpReply GetPackages(Dictionary<string, string> query)
        {
            query.TryGetValue("filter", out string filter);
            Type[] mappings = NetPackageManager.PackageMappings;
            List<object> items = new List<object>();
            if (mappings != null)
            {
                for (int i = 0; i < mappings.Length; i++)
                {
                    Type t = mappings[i];
                    if (t == null) continue;
                    string name = t.FullName ?? t.Name;
                    if (!string.IsNullOrEmpty(filter) && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    items.Add(new Dictionary<string, object>
                    {
                        ["id"] = i,
                        ["type"] = name
                    });
                }
            }
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["knownCount"] = NetPackageManager.KnownPackageCount,
                ["count"] = items.Count,
                ["packages"] = items
            });
        }

        public static HttpReply GetStats()
        {
            ConnectionManager cm = SingletonMonoBehaviour<ConnectionManager>.Instance;
            if (cm == null)
            {
                return MainThreadRouter.Err(500, "connection_manager_unavailable");
            }

            Dictionary<string, object> d = new Dictionary<string, object>
            {
                ["isConnected"] = cm.IsConnected,
                ["isClient"] = cm.IsClient,
                ["isServer"] = cm.IsServer
            };

            GameServerInfo gsi = cm.CurrentGameServerInfoServerOrClient ?? cm.LastGameServerInfo;
            if (gsi != null)
            {
                d["serverIp"] = gsi.GetValue(GameInfoString.IP) ?? string.Empty;
                d["serverPort"] = gsi.GetValue(GameInfoInt.Port);
                d["serverName"] = gsi.GetValue(GameInfoString.GameHost) ?? string.Empty;
            }

            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player != null)
            {
                d["ping"] = player.pingToServer;
            }

            return MainThreadRouter.Ok(d);
        }
    }
}
