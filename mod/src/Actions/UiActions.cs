using System;
using System.Collections.Generic;
using System.Reflection;
using DevBridge.Core;
using UnityEngine;

namespace DevBridge.Actions
{
    internal static class UiActions
    {
        private static readonly MethodInfo PressedMethod =
            typeof(XUiController).GetMethod("Pressed", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo SimpleButtonBtnField =
            typeof(XUiC_SimpleButton).GetField("button", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly FieldInfo ToggleButtonBtnField =
            typeof(XUiC_ToggleButton).GetField("button", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

        public static List<XUi> CollectXuisOnce()
        {
            List<XUi> result = new List<XUi>(4);
            HashSet<int> seen = new HashSet<int>();

            LocalPlayerUI pui = LocalPlayerUI.primaryUI;
            if (pui?.xui != null && seen.Add(pui.xui.GetInstanceID())) result.Add(pui.xui);

            LocalPlayerUI ppui = LocalPlayerUI.GetUIForPrimaryPlayer();
            if (ppui?.xui != null && seen.Add(ppui.xui.GetInstanceID())) result.Add(ppui.xui);

            var all = LocalPlayerUI.PlayerUIs;
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    XUi x = all[i]?.xui;
                    if (x != null && seen.Add(x.GetInstanceID())) result.Add(x);
                }
            }

            // Only fall back to full scene scan if PlayerUIs yielded nothing.
            if (result.Count == 0)
            {
                XUi[] sceneXuis = UnityEngine.Object.FindObjectsOfType<XUi>();
                for (int i = 0; i < sceneXuis.Length; i++)
                {
                    if (sceneXuis[i] != null && seen.Add(sceneXuis[i].GetInstanceID())) result.Add(sceneXuis[i]);
                }
            }

            return result;
        }

        public static bool IsGroupOpen(XUiWindowGroup wg)
        {
            if (wg == null) return false;
            if (wg.isShowing) return true;
            if (wg.windowManager != null && !string.IsNullOrEmpty(wg.Id) && wg.windowManager.IsWindowOpen(wg.Id)) return true;
            return false;
        }

        public static T FindOpenController<T>(List<XUi> xuis, out XUiWindowGroup foundGroup) where T : XUiController
        {
            foundGroup = null;
            for (int x = 0; x < xuis.Count; x++)
            {
                XUi xui = xuis[x];
                if (xui == null || xui.WindowGroups == null) continue;
                for (int i = 0; i < xui.WindowGroups.Count; i++)
                {
                    XUiWindowGroup wg = xui.WindowGroups[i];
                    if (!IsGroupOpen(wg) || wg.Controller == null) continue;
                    T ctrl = wg.Controller.GetChildByType<T>();
                    if (ctrl != null)
                    {
                        foundGroup = wg;
                        return ctrl;
                    }
                }
            }
            return null;
        }

        public static List<string> ListOpenWindowIds(List<XUi> xuis)
        {
            List<string> ids = new List<string>();
            for (int x = 0; x < xuis.Count; x++)
            {
                XUi xui = xuis[x];
                if (xui == null || xui.WindowGroups == null) continue;
                for (int i = 0; i < xui.WindowGroups.Count; i++)
                {
                    XUiWindowGroup wg = xui.WindowGroups[i];
                    if (IsGroupOpen(wg) && !string.IsNullOrEmpty(wg.Id))
                    {
                        ids.Add(wg.Id);
                    }
                }
            }
            return ids;
        }

        public static HttpReply DoListUi(Dictionary<string, string> query)
        {
            int maxItems = 128;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int parsed))
            {
                maxItems = Mathf.Clamp(parsed, 1, 512);
            }
            int maxDepth = 12;
            if (query.TryGetValue("depth", out string ds) && int.TryParse(ds, out int pd))
            {
                maxDepth = Mathf.Clamp(pd, 1, 24);
            }

            List<XUi> xuis = CollectXuisOnce();
            List<object> windows = new List<object>();

            for (int x = 0; x < xuis.Count; x++)
            {
                XUi xui = xuis[x];
                if (xui == null || xui.WindowGroups == null) continue;
                for (int i = 0; i < xui.WindowGroups.Count; i++)
                {
                    XUiWindowGroup wg = xui.WindowGroups[i];
                    if (!IsGroupOpen(wg)) continue;

                    List<object> controls = new List<object>();
                    bool truncated = false;
                    if (wg.Controller != null)
                    {
                        CollectInteractive(wg.Id ?? string.Empty, wg.Controller, string.Empty, 0, maxDepth, maxItems, controls, ref truncated);
                    }

                    windows.Add(new Dictionary<string, object>
                    {
                        ["id"] = wg.Id ?? string.Empty,
                        ["xui"] = xui.gameObject != null ? xui.gameObject.name : string.Empty,
                        ["showing"] = wg.isShowing,
                        ["controller"] = wg.Controller != null ? wg.Controller.GetType().Name : string.Empty,
                        ["truncated"] = truncated,
                        ["controls"] = controls
                    });
                }
            }

            return MainThreadRouter.Ok(new Dictionary<string, object> { ["windows"] = windows });
        }

        private static void CollectInteractive(
            string windowId,
            XUiController ctrl,
            string parentPath,
            int depth,
            int maxDepth,
            int maxItems,
            List<object> outList,
            ref bool truncated)
        {
            if (ctrl == null) return;
            if (depth > maxDepth || outList.Count >= maxItems)
            {
                truncated = true;
                return;
            }

            string id = ctrl.ViewComponent != null ? (ctrl.ViewComponent.ID ?? string.Empty) : string.Empty;
            string seg = !string.IsNullOrEmpty(id) ? id : ctrl.GetType().Name;
            string path = string.IsNullOrEmpty(parentPath) ? seg : (parentPath + "/" + seg);

            string kind = ClassifyControl(ctrl);
            if (kind != null)
            {
                Dictionary<string, object> item = new Dictionary<string, object>
                {
                    ["id"] = id,
                    ["selector"] = windowId + "/" + path,
                    ["kind"] = kind,
                    ["type"] = ctrl.GetType().Name,
                    ["visible"] = ctrl.ViewComponent != null && ctrl.ViewComponent.IsVisible,
                    ["enabled"] = ctrl.ViewComponent == null || ctrl.ViewComponent.Enabled
                };

                string text = ReadControlText(ctrl);
                if (!string.IsNullOrEmpty(text))
                {
                    item["text"] = text;
                }
                if (ctrl is XUiC_ToggleButton tb)
                {
                    item["value"] = tb.Value;
                }
                outList.Add(item);
            }

            if (ctrl.Children != null)
            {
                for (int i = 0; i < ctrl.Children.Count; i++)
                {
                    if (outList.Count >= maxItems)
                    {
                        truncated = true;
                        return;
                    }
                    CollectInteractive(windowId, ctrl.Children[i], path, depth + 1, maxDepth, maxItems, outList, ref truncated);
                }
            }
        }

        private static string ClassifyControl(XUiController ctrl)
        {
            if (ctrl is XUiC_SimpleButton) return "simple_button";
            if (ctrl is XUiC_ToggleButton) return "toggle_button";
            if (ctrl is XUiC_TextInput) return "text_input";
            if (ctrl.ViewComponent is XUiV_Button) return "button";
            if (ctrl.ViewComponent is XUiV_Sprite && ctrl.ViewComponent.EventOnPress) return "sprite_button";
            if (ctrl.ViewComponent != null && ctrl.ViewComponent.EventOnPress) return "clickable";
            if (ctrl.ViewComponent is XUiV_Label lbl && !string.IsNullOrEmpty(lbl.ID)) return "label";
            string tn = ctrl.GetType().Name;
            if (tn.IndexOf("Tab", StringComparison.OrdinalIgnoreCase) >= 0 || tn.IndexOf("Entry", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                if (ctrl.ViewComponent != null && !string.IsNullOrEmpty(ctrl.ViewComponent.ID))
                {
                    return "entry";
                }
            }
            return null;
        }

        private static string ReadControlText(XUiController ctrl)
        {
            if (ctrl is XUiC_SimpleButton sb) return sb.Text ?? string.Empty;
            if (ctrl is XUiC_TextInput ti) return ti.Text ?? string.Empty;
            if (ctrl.ViewComponent is XUiV_Label lbl) return lbl.Text ?? string.Empty;
            return string.Empty;
        }

        public static HttpReply DoClickUi(Dictionary<string, object> body)
        {
            string selector = MiniJson.GetString(body, "selector", string.Empty);
            string id = MiniJson.GetString(body, "id", string.Empty);
            string windowFilter = MiniJson.GetString(body, "window", string.Empty);
            if (string.IsNullOrEmpty(selector) && string.IsNullOrEmpty(id))
            {
                return MainThreadRouter.Err(400, "missing_id_or_selector");
            }
            if (PressedMethod == null)
            {
                return MainThreadRouter.Err(500, "ui_unavailable");
            }

            List<XUi> xuis = CollectXuisOnce();
            XUiController hit = ResolveController(xuis, windowFilter, selector, id, out XUiWindowGroup hitGroup);
            if (hit == null)
            {
                return MainThreadRouter.Err(404, "control_not_found: " + (!string.IsNullOrEmpty(selector) ? selector : id));
            }

            XUiController target = ResolveClickableTarget(hit);
            PressedMethod.Invoke(target, new object[] { -1 });

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["window"] = hitGroup?.Id ?? string.Empty,
                ["matched"] = hit.GetType().Name,
                ["clickedId"] = target.ViewComponent?.ID ?? string.Empty,
                ["resolvedChildClickable"] = !ReferenceEquals(hit, target)
            });
        }

        private static XUiController ResolveClickableTarget(XUiController hit)
        {
            // XUiC_SimpleButton binds Btn_OnPress to ViewComponent as XUiV_Button, or child named "clickable".
            if (hit is XUiC_SimpleButton sb)
            {
                if (SimpleButtonBtnField?.GetValue(sb) is XUiV_Button btnView && btnView.Controller != null)
                {
                    return btnView.Controller;
                }
                XUiController clickable = sb.GetChildById("clickable");
                if (clickable != null) return clickable;
            }
            if (hit is XUiC_ToggleButton tb)
            {
                if (ToggleButtonBtnField?.GetValue(tb) is XUiV_Button btnView && btnView.Controller != null)
                {
                    return btnView.Controller;
                }
                XUiController clickable = tb.GetChildById("clickable");
                if (clickable != null) return clickable;
            }
            return hit;
        }

        public static HttpReply DoInputUi(Dictionary<string, object> body)
        {
            string selector = MiniJson.GetString(body, "selector", string.Empty);
            string id = MiniJson.GetString(body, "id", string.Empty);
            string windowFilter = MiniJson.GetString(body, "window", string.Empty);
            string text = MiniJson.GetString(body, "text", string.Empty);
            bool submit = MiniJson.GetBool(body, "submit", false);

            if (string.IsNullOrEmpty(selector) && string.IsNullOrEmpty(id))
            {
                return MainThreadRouter.Err(400, "missing_id_or_selector");
            }

            List<XUi> xuis = CollectXuisOnce();
            XUiController hit = ResolveController(xuis, windowFilter, selector, id, out XUiWindowGroup hitGroup);
            if (hit == null)
            {
                return MainThreadRouter.Err(404, "control_not_found");
            }

            XUiC_TextInput ti = hit as XUiC_TextInput ?? hit.GetChildByType<XUiC_TextInput>();
            if (ti == null)
            {
                return MainThreadRouter.Err(400, "target_is_not_text_input");
            }

            ti.Text = text;
            ti.TriggerOnChangeHandler(true);
            if (submit)
            {
                ti.OnSubmit();
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["window"] = hitGroup?.Id ?? string.Empty,
                ["text"] = ti.Text ?? string.Empty,
                ["submitted"] = submit
            });
        }

        public static HttpReply DoOpenUi(Dictionary<string, object> body)
        {
            string name = MiniJson.GetString(body, "window", string.Empty);
            if (string.IsNullOrEmpty(name)) return MainThreadRouter.Err(400, "missing_window");
            bool modal = MiniJson.GetBool(body, "modal", true);

            GUIWindowManager wm = GetWindowManager();
            if (wm == null) return MainThreadRouter.Err(500, "window_manager_unavailable");

            wm.Open(name, modal);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["window"] = name,
                ["modal"] = modal,
                ["open"] = wm.IsWindowOpen(name)
            });
        }

        public static HttpReply DoCloseUi(Dictionary<string, object> body)
        {
            string name = MiniJson.GetString(body, "window", string.Empty);
            if (string.IsNullOrEmpty(name)) return MainThreadRouter.Err(400, "missing_window");

            GUIWindowManager wm = GetWindowManager();
            if (wm == null) return MainThreadRouter.Err(500, "window_manager_unavailable");

            wm.Close(name);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["window"] = name,
                ["open"] = wm.IsWindowOpen(name)
            });
        }

        private static GUIWindowManager GetWindowManager()
        {
            LocalPlayerUI pui = LocalPlayerUI.GetUIForPrimaryPlayer() ?? LocalPlayerUI.primaryUI;
            return pui != null ? pui.windowManager : null;
        }

        private static XUiController ResolveController(
            List<XUi> xuis,
            string windowFilter,
            string selector,
            string id,
            out XUiWindowGroup hitGroup)
        {
            hitGroup = null;
            if (!string.IsNullOrEmpty(selector))
            {
                for (int x = 0; x < xuis.Count; x++)
                {
                    XUi xui = xuis[x];
                    if (xui?.WindowGroups == null) continue;
                    for (int i = 0; i < xui.WindowGroups.Count; i++)
                    {
                        XUiWindowGroup wg = xui.WindowGroups[i];
                        if (!IsGroupOpen(wg) || wg.Controller == null) continue;
                        string wgId = wg.Id ?? string.Empty;
                        if (!string.IsNullOrEmpty(windowFilter) && !string.Equals(wgId, windowFilter, StringComparison.OrdinalIgnoreCase)) continue;
                        XUiController found = FindBySelectorPath(wg.Controller, wgId, string.Empty, selector);
                        if (found != null)
                        {
                            hitGroup = wg;
                            return found;
                        }
                    }
                }
            }

            if (!string.IsNullOrEmpty(id))
            {
                for (int x = 0; x < xuis.Count; x++)
                {
                    XUi xui = xuis[x];
                    if (xui?.WindowGroups == null) continue;
                    for (int i = 0; i < xui.WindowGroups.Count; i++)
                    {
                        XUiWindowGroup wg = xui.WindowGroups[i];
                        if (!IsGroupOpen(wg) || wg.Controller == null) continue;
                        if (!string.IsNullOrEmpty(windowFilter) && !string.Equals(wg.Id, windowFilter, StringComparison.OrdinalIgnoreCase)) continue;
                        XUiController hit = wg.Controller.GetChildById(id);
                        if (hit != null)
                        {
                            hitGroup = wg;
                            return hit;
                        }
                    }
                }
            }
            return null;
        }

        private static XUiController FindBySelectorPath(XUiController ctrl, string wgId, string parentPath, string targetSelector)
        {
            string id = ctrl.ViewComponent != null ? (ctrl.ViewComponent.ID ?? string.Empty) : string.Empty;
            string seg = !string.IsNullOrEmpty(id) ? id : ctrl.GetType().Name;
            string path = string.IsNullOrEmpty(parentPath) ? seg : (parentPath + "/" + seg);
            string full = wgId + "/" + path;
            if (string.Equals(full, targetSelector, StringComparison.OrdinalIgnoreCase))
            {
                return ctrl;
            }
            if (ctrl.Children != null)
            {
                for (int i = 0; i < ctrl.Children.Count; i++)
                {
                    XUiController sub = FindBySelectorPath(ctrl.Children[i], wgId, path, targetSelector);
                    if (sub != null) return sub;
                }
            }
            return null;
        }
    }
}
