using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml.Linq;
using System.Xml.XPath;
using DevBridge.Core;
using Noemax.GZip;
using UnityEngine;

namespace DevBridge.Actions
{
    internal static class ModDevActions
    {
        public static HttpReply GetMods()
        {
            List<Mod> loaded = ModManager.GetLoadedMods();
            List<object> list = new List<object>();
            if (loaded != null)
            {
                for (int i = 0; i < loaded.Count; i++)
                {
                    Mod mod = loaded[i];
                    if (mod == null) continue;
                    List<string> asmNames = new List<string>();
                    if (mod.AllAssemblies != null)
                    {
                        for (int a = 0; a < mod.AllAssemblies.Count; a++)
                        {
                            Assembly asm = mod.AllAssemblies[a];
                            if (asm != null) asmNames.Add(asm.GetName().Name);
                        }
                    }
                    list.Add(new Dictionary<string, object>
                    {
                        ["index"] = i,
                        ["name"] = mod.Name ?? string.Empty,
                        ["displayName"] = mod.DisplayName ?? string.Empty,
                        ["author"] = mod.Author ?? string.Empty,
                        ["version"] = mod.VersionString ?? (mod.Version != null ? mod.Version.ToString() : string.Empty),
                        ["folder"] = mod.FolderName ?? string.Empty,
                        ["path"] = mod.Path ?? string.Empty,
                        ["skipWithAntiCheat"] = mod.SkipLoadingWithAntiCheat,
                        ["assemblies"] = asmNames
                    });
                }
            }
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["count"] = list.Count,
                ["mods"] = list
            });
        }

        public static HttpReply GetHarmonyPatches(Dictionary<string, string> query)
        {
            // Zero compile-time dependency on 0Harmony.dll: pure reflection lookup.
            Type harmonyType = FindLoadedType("HarmonyLib.Harmony");
            if (harmonyType == null)
            {
                return MainThreadRouter.Ok(new Dictionary<string, object>
                {
                    ["available"] = false,
                    ["count"] = 0,
                    ["methods"] = new List<object>()
                });
            }

            MethodInfo getAll = harmonyType.GetMethod("GetAllPatchedMethods", BindingFlags.Public | BindingFlags.Static);
            MethodInfo getInfo = harmonyType.GetMethod("GetPatchInfo", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(MethodBase) }, null);
            if (getAll == null || getInfo == null)
            {
                return MainThreadRouter.Err(500, "harmony_reflection_mismatch");
            }

            query.TryGetValue("filter", out string filter);
            query.TryGetValue("owner", out string ownerFilter);
            int limit = 200;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int pl))
            {
                limit = Mathf.Clamp(pl, 1, 2000);
            }

            IEnumerable patchedMethods = getAll.Invoke(null, null) as IEnumerable;
            List<object> methods = new List<object>();
            bool truncated = false;

            if (patchedMethods != null)
            {
                foreach (object obj in patchedMethods)
                {
                    MethodBase mb = obj as MethodBase;
                    if (mb == null) continue;
                    string declName = mb.DeclaringType != null ? mb.DeclaringType.FullName : "<global>";
                    string sig = declName + "." + mb.Name;

                    if (!string.IsNullOrEmpty(filter) && sig.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    object patchInfo = getInfo.Invoke(null, new object[] { mb });
                    if (patchInfo == null) continue;

                    List<object> prefixes = ReadPatchList(patchInfo, "Prefixes", ownerFilter);
                    List<object> postfixes = ReadPatchList(patchInfo, "Postfixes", ownerFilter);
                    List<object> transpilers = ReadPatchList(patchInfo, "Transpilers", ownerFilter);
                    List<object> finalizers = ReadPatchList(patchInfo, "Finalizers", ownerFilter);

                    if (!string.IsNullOrEmpty(ownerFilter)
                        && prefixes.Count == 0 && postfixes.Count == 0 && transpilers.Count == 0 && finalizers.Count == 0)
                    {
                        continue;
                    }

                    if (methods.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    methods.Add(new Dictionary<string, object>
                    {
                        ["target"] = sig,
                        ["prefixes"] = prefixes,
                        ["postfixes"] = postfixes,
                        ["transpilers"] = transpilers,
                        ["finalizers"] = finalizers
                    });
                }
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["available"] = true,
                ["count"] = methods.Count,
                ["truncated"] = truncated,
                ["methods"] = methods
            });
        }

        private static List<object> ReadPatchList(object patchInfo, string fieldOrProp, string ownerFilter)
        {
            List<object> list = new List<object>();
            Type pit = patchInfo.GetType();
            object raw = pit.GetField(fieldOrProp, BindingFlags.Public | BindingFlags.Instance)?.GetValue(patchInfo)
                ?? pit.GetProperty(fieldOrProp, BindingFlags.Public | BindingFlags.Instance)?.GetValue(patchInfo, null);
            IEnumerable en = raw as IEnumerable;
            if (en == null) return list;

            foreach (object p in en)
            {
                if (p == null) continue;
                Type pt = p.GetType();
                string owner = Convert.ToString(pt.GetField("owner")?.GetValue(p) ?? pt.GetProperty("owner")?.GetValue(p, null)) ?? string.Empty;
                if (!string.IsNullOrEmpty(ownerFilter) && owner.IndexOf(ownerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                object prioObj = pt.GetField("priority")?.GetValue(p) ?? pt.GetProperty("priority")?.GetValue(p, null);
                MethodInfo pm = (pt.GetField("PatchMethod")?.GetValue(p) ?? pt.GetProperty("PatchMethod")?.GetValue(p, null)) as MethodInfo;
                list.Add(new Dictionary<string, object>
                {
                    ["owner"] = owner,
                    ["priority"] = prioObj != null ? Convert.ToInt32(prioObj) : 400,
                    ["patch"] = pm != null ? ((pm.DeclaringType != null ? pm.DeclaringType.FullName + "." : "") + pm.Name) : string.Empty
                });
            }
            return list;
        }

        private static Type FindLoadedType(string fullName)
        {
            Assembly[] asms = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < asms.Length; i++)
            {
                try
                {
                    Type t = asms[i].GetType(fullName, false);
                    if (t != null) return t;
                }
                catch { }
            }
            return null;
        }

        public static HttpReply GetXml(Dictionary<string, string> query)
        {
            query.TryGetValue("name", out string xmlName);
            if (string.IsNullOrWhiteSpace(xmlName))
            {
                List<object> available = new List<object>();
                WorldStaticData.XmlLoadInfo[] infos = WorldStaticData.xmlsToLoad;
                if (infos != null)
                {
                    for (int i = 0; i < infos.Length; i++)
                    {
                        var info = infos[i];
                        if (info == null) continue;
                        available.Add(new Dictionary<string, object>
                        {
                            ["name"] = info.XmlName ?? string.Empty,
                            ["hasCompressedData"] = info.CompressedXmlData != null && info.CompressedXmlData.Length > 0,
                            ["allowReloadDuringGame"] = info.AllowReloadDuringGame,
                            ["loadClientFile"] = info.LoadClientFile
                        });
                    }
                }
                return MainThreadRouter.Ok(new Dictionary<string, object> { ["xmls"] = available });
            }

            query.TryGetValue("xpath", out string xpath);
            int maxMatches = 50;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int pl))
            {
                maxMatches = Mathf.Clamp(pl, 1, 500);
            }

            XDocument doc = LoadLivePatchedXml(xmlName.Trim(), out string source, out string loadError);
            if (doc == null)
            {
                return MainThreadRouter.Err(404, loadError ?? ("xml_not_found: " + xmlName));
            }

            if (string.IsNullOrWhiteSpace(xpath))
            {
                string raw = doc.ToString();
                bool truncated = raw.Length > 65536;
                if (truncated) raw = raw.Substring(0, 65536);
                return MainThreadRouter.Ok(new Dictionary<string, object>
                {
                    ["name"] = xmlName,
                    ["source"] = source,
                    ["truncated"] = truncated,
                    ["xml"] = raw
                });
            }

            List<string> matches = new List<string>();
            bool matchTruncated = false;
            try
            {
                IEnumerable eval = doc.XPathEvaluate(xpath) as IEnumerable;
                if (eval != null && !(eval is string))
                {
                    foreach (object item in eval)
                    {
                        if (matches.Count >= maxMatches)
                        {
                            matchTruncated = true;
                            break;
                        }
                        if (item is XElement el) matches.Add(el.ToString());
                        else if (item is XAttribute attr) matches.Add(attr.Value);
                        else matches.Add(Convert.ToString(item) ?? string.Empty);
                    }
                }
                else
                {
                    matches.Add(Convert.ToString(doc.XPathEvaluate(xpath)) ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                return MainThreadRouter.Err(400, "invalid_xpath: " + ex.Message);
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["name"] = xmlName,
                ["source"] = source,
                ["xpath"] = xpath,
                ["count"] = matches.Count,
                ["truncated"] = matchTruncated,
                ["matches"] = matches
            });
        }

        public static HttpReply ReloadXml(Dictionary<string, object> body)
        {
            if (!DevBridgeMod.Config.AllowXmlReload)
            {
                return MainThreadRouter.Err(403, "xml_reload_disabled");
            }
            string name = MiniJson.GetString(body, "name", string.Empty).Trim();
            if (string.IsNullOrEmpty(name))
            {
                return MainThreadRouter.Err(400, "missing_name");
            }

            WorldStaticData.XmlLoadInfo target = FindXmlLoadInfo(name);
            if (target == null)
            {
                return MainThreadRouter.Err(404, "xml_not_found: " + name);
            }
            if (target.ReloadDuringGameMethod == null)
            {
                return MainThreadRouter.Err(409, "xml_does_not_support_hot_reload: " + name);
            }

            // Always reload via XmlPatcher so mod XML patches are preserved (never WorldStaticData.ReloadInGameXML()).
            XmlFile patched = null;
            IEnumerator routine = XmlPatcher.LoadAndPatchConfig(target.XmlName, xf => patched = xf);
            while (routine != null && routine.MoveNext()) { }

            if (patched == null)
            {
                return MainThreadRouter.Err(500, "xml_patcher_returned_null: " + target.XmlName);
            }

            target.ReloadDuringGameMethod(patched);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["name"] = target.XmlName,
                ["reloaded"] = true,
                ["warning"] = "Hot reload updates definitions in memory via XmlPatcher (preserving mod patches); existing placed entities or cached UI may still require restart."
            });
        }

        private static WorldStaticData.XmlLoadInfo FindXmlLoadInfo(string xmlName)
        {
            WorldStaticData.XmlLoadInfo[] infos = WorldStaticData.xmlsToLoad;
            if (infos == null) return null;
            string clean = xmlName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                ? xmlName.Substring(0, xmlName.Length - 4)
                : xmlName;
            for (int i = 0; i < infos.Length; i++)
            {
                var info = infos[i];
                if (info == null || string.IsNullOrEmpty(info.XmlName)) continue;
                if (string.Equals(info.XmlName, clean, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(info.XmlName, xmlName, StringComparison.OrdinalIgnoreCase))
                {
                    return info;
                }
            }
            return null;
        }

        private static XDocument LoadLivePatchedXml(string xmlName, out string source, out string error)
        {
            source = null;
            error = null;
            WorldStaticData.XmlLoadInfo info = FindXmlLoadInfo(xmlName);
            if (info != null && info.CompressedXmlData != null && info.CompressedXmlData.Length > 0)
            {
                try
                {
                    using (MemoryStream ms = new MemoryStream(info.CompressedXmlData))
                    using (DeflateInputStream ds = new DeflateInputStream(ms))
                    {
                        source = "WorldStaticData.CompressedXmlData";
                        return XDocument.Load(ds);
                    }
                }
                catch (Exception ex)
                {
                    error = "decompress_failed: " + ex.Message;
                }
            }

            try
            {
                string clean = xmlName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                    ? xmlName.Substring(0, xmlName.Length - 4)
                    : xmlName;
                XmlFile patched = null;
                IEnumerator routine = XmlPatcher.LoadAndPatchConfig(clean, xf => patched = xf);
                while (routine != null && routine.MoveNext()) { }
                if (patched != null && patched.XmlDoc != null)
                {
                    source = "XmlPatcher.LoadAndPatchConfig";
                    error = null;
                    return patched.XmlDoc;
                }
            }
            catch (Exception ex)
            {
                error = "xml_patcher_failed: " + ex.Message;
            }

            if (error == null) error = "xml_not_found: " + xmlName;
            return null;
        }

        public static HttpReply GetLocalization(Dictionary<string, string> query)
        {
            query.TryGetValue("key", out string key);
            if (!string.IsNullOrEmpty(key))
            {
                bool ci = false;
                if (query.TryGetValue("caseInsensitive", out string cis)) bool.TryParse(cis, out ci);
                query.TryGetValue("language", out string lang);
                bool exists = CompatShims.LocalizationExists(key, ci);
                string value = CompatShims.LocalizationGet(key, ci, string.IsNullOrEmpty(lang) ? null : lang);
                return MainThreadRouter.Ok(new Dictionary<string, object>
                {
                    ["key"] = key,
                    ["exists"] = exists,
                    ["value"] = value
                });
            }

            query.TryGetValue("filter", out string filter);
            int limit = 100;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int pl))
            {
                limit = Mathf.Clamp(pl, 1, 500);
            }
            Dictionary<string, object> matches = new Dictionary<string, object>();
            bool truncated = false;
            var dict = Localization.Dictionary;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    if (!string.IsNullOrEmpty(filter) && kv.Key.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }
                    if (matches.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }
                    matches[kv.Key] = CompatShims.LocalizationGet(kv.Key, false, null);
                }
            }
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["count"] = matches.Count,
                ["truncated"] = truncated,
                ["entries"] = matches
            });
        }
    }
}
