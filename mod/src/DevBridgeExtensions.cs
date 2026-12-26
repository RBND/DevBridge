using System;
using System.Collections.Generic;
using DevBridge.Core;

namespace DevBridge
{
    public sealed class DevBridgeExtensionContext
    {
        public string Method { get; internal set; }
        public string ModId { get; internal set; }
        public string Action { get; internal set; }
        public Dictionary<string, string> Query { get; internal set; }
        public Dictionary<string, object> Body { get; internal set; }
    }

    public delegate Dictionary<string, object> ExtensionHandler(DevBridgeExtensionContext ctx);

    /// <summary>
    /// Public static registration API allowing other 7D2D mods to expose custom diagnostics
    /// at /ext/&lt;modId&gt;/&lt;action&gt; behind DevBridge's bearer token and browser-blocking middleware.
    /// </summary>
    public static class DevBridgeExtensions
    {
        private sealed class Entry
        {
            public string Method;
            public string ModId;
            public string Action;
            public string Description;
            public ExtensionHandler Handler;
        }

        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Entry> Registry = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        public static bool Register(string modId, string action, string method, ExtensionHandler handler, string description = "")
        {
            if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(action) || handler == null)
            {
                return false;
            }
            string m = string.IsNullOrWhiteSpace(method) ? "POST" : method.Trim().ToUpperInvariant();
            if (m != "GET" && m != "POST") return false;

            string key = BuildKey(m, modId.Trim(), action.Trim());
            lock (Gate)
            {
                Registry[key] = new Entry
                {
                    Method = m,
                    ModId = modId.Trim(),
                    Action = action.Trim(),
                    Description = description ?? string.Empty,
                    Handler = handler
                };
            }
            return true;
        }

        public static bool Unregister(string modId, string action, string method)
        {
            if (string.IsNullOrWhiteSpace(modId) || string.IsNullOrWhiteSpace(action)) return false;
            string m = string.IsNullOrWhiteSpace(method) ? "POST" : method.Trim().ToUpperInvariant();
            string key = BuildKey(m, modId.Trim(), action.Trim());
            lock (Gate)
            {
                return Registry.Remove(key);
            }
        }

        public static int UnregisterMod(string modId)
        {
            if (string.IsNullOrWhiteSpace(modId)) return 0;
            int removed = 0;
            lock (Gate)
            {
                List<string> toRemove = new List<string>();
                foreach (var kv in Registry)
                {
                    if (string.Equals(kv.Value.ModId, modId.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        toRemove.Add(kv.Key);
                    }
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    if (Registry.Remove(toRemove[i])) removed++;
                }
            }
            return removed;
        }

        internal static List<object> ListRegistered()
        {
            List<object> list = new List<object>();
            lock (Gate)
            {
                foreach (Entry e in Registry.Values)
                {
                    list.Add(new Dictionary<string, object>
                    {
                        ["method"] = e.Method,
                        ["mod"] = e.ModId,
                        ["action"] = e.Action,
                        ["path"] = $"/ext/{e.ModId}/{e.Action}",
                        ["description"] = e.Description
                    });
                }
            }
            return list;
        }

        internal static HttpReply Dispatch(PendingRequest req)
        {
            if (!DevBridgeMod.Config.AllowExtensions)
            {
                return new HttpReply
                {
                    StatusCode = 403,
                    JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = "extensions_disabled"
                    })
                };
            }

            // Expected path: /ext/<mod>/<action>
            string rest = req.Path.Substring("/ext/".Length);
            int slash = rest.IndexOf('/');
            if (slash <= 0 || slash >= rest.Length - 1)
            {
                return new HttpReply
                {
                    StatusCode = 400,
                    JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = "invalid_extension_path"
                    })
                };
            }

            string modId = rest.Substring(0, slash);
            string action = rest.Substring(slash + 1);
            string key = BuildKey(req.Method, modId, action);

            Entry entry;
            lock (Gate)
            {
                if (!Registry.TryGetValue(key, out entry))
                {
                    return new HttpReply
                    {
                        StatusCode = 404,
                        JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                        {
                            ["ok"] = false,
                            ["error"] = "extension_not_found",
                            ["path"] = req.Path
                        })
                    };
                }
            }

            DevBridgeExtensionContext ctx = new DevBridgeExtensionContext
            {
                Method = req.Method,
                ModId = entry.ModId,
                Action = entry.Action,
                Query = req.Query ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Body = req.Body ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            };

            Dictionary<string, object> payload = entry.Handler(ctx) ?? new Dictionary<string, object>();
            if (!payload.ContainsKey("ok"))
            {
                payload["ok"] = true;
            }
            return new HttpReply
            {
                StatusCode = 200,
                JsonBody = MiniJson.Stringify(payload)
            };
        }

        private static string BuildKey(string method, string modId, string action)
        {
            return method + "|" + modId + "|" + action;
        }
    }
}
