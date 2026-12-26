using System;
using System.Collections.Generic;
using System.IO;
using DevBridge.Core;
using InControl;
using UnityEngine;

namespace DevBridge.Actions
{
    /// <summary>
    /// Zero-Harmony InControl BindingSource injector for PlayerActionsLocal, PlayerActionsPermanent, and PlayerActionsGUI.
    /// Automatically removes injected bindings when duration expires or when DevBridge shuts down.
    /// </summary>
    internal static class InputActions
    {
        private sealed class VirtualBindingSource : BindingSource
        {
            public volatile bool Active;
            public volatile float Value;

            public override float GetValue(InputDevice inputDevice) => Active ? Value : 0f;
            public override bool GetState(InputDevice inputDevice) => Active && Math.Abs(Value) > 0.001f;
            public override string Name => "DevBridgeVirtual";
            public override string DeviceName => "DevBridge";
            public override InputDeviceClass DeviceClass => InputDeviceClass.Unknown;
            public override InputDeviceStyle DeviceStyle => InputDeviceStyle.Unknown;
            public override BindingSourceType BindingSourceType => BindingSourceType.KeyBindingSource;

            public override bool Equals(BindingSource other) => ReferenceEquals(this, other);
            public override void Save(BinaryWriter writer) { }
            public override void Load(BinaryReader reader, ushort dataFormatVersion) { }
        }

        private sealed class ActiveHold
        {
            public PlayerAction Action;
            public VirtualBindingSource Binding;
            public float ExpireAt;
        }

        private static readonly List<ActiveHold> ActiveHolds = new List<ActiveHold>();

        public static HttpReply DoInputAction(Dictionary<string, object> body)
        {
            if (!DevBridgeMod.Config.AllowInput)
            {
                return MainThreadRouter.Err(403, "input_disabled");
            }

            string actionName = MiniJson.GetString(body, "action", string.Empty).Trim();
            if (string.IsNullOrEmpty(actionName))
            {
                return MainThreadRouter.Err(400, "missing_action");
            }

            float durationMs = Mathf.Clamp(MiniJson.TryGetDouble(body, "durationMs", out double dm) ? (float)dm : 100f, 16f, 10000f);
            float value = Mathf.Clamp(MiniJson.TryGetDouble(body, "value", out double v) ? (float)v : 1f, 0f, 1f);
            string setName = MiniJson.GetString(body, "set", "auto").ToLowerInvariant();

            PlayerAction target = ResolvePlayerAction(setName, actionName, out string resolvedSet);
            if (target == null)
            {
                return MainThreadRouter.Err(404, "unknown_input_action: " + actionName);
            }

            VirtualBindingSource src = new VirtualBindingSource { Active = true, Value = value };
            target.AddBinding(src);
            ActiveHolds.Add(new ActiveHold
            {
                Action = target,
                Binding = src,
                ExpireAt = Time.realtimeSinceStartup + (durationMs / 1000f)
            });

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["set"] = resolvedSet,
                ["action"] = target.Name,
                ["value"] = value,
                ["durationMs"] = durationMs
            });
        }

        public static void Tick()
        {
            if (ActiveHolds.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            for (int i = ActiveHolds.Count - 1; i >= 0; i--)
            {
                ActiveHold hold = ActiveHolds[i];
                if (now >= hold.ExpireAt)
                {
                    RemoveHold(hold);
                    ActiveHolds.RemoveAt(i);
                }
            }
        }

        public static void ClearAll()
        {
            for (int i = ActiveHolds.Count - 1; i >= 0; i--)
            {
                RemoveHold(ActiveHolds[i]);
            }
            ActiveHolds.Clear();
        }

        private static void RemoveHold(ActiveHold hold)
        {
            try
            {
                hold.Binding.Active = false;
                hold.Binding.Value = 0f;
                hold.Action.RemoveBinding(hold.Binding);
            }
            catch
            {
            }
        }

        private static PlayerAction ResolvePlayerAction(string setName, string actionName, out string resolvedSet)
        {
            resolvedSet = string.Empty;
            LocalPlayerUI pui = LocalPlayerUI.GetUIForPrimaryPlayer() ?? LocalPlayerUI.primaryUI;
            PlayerActionsLocal local = pui != null ? pui.playerInput : null;
            if (local == null) return null;

            if (setName == "auto" || setName == "local")
            {
                PlayerAction a = FindInSet(local, actionName);
                if (a != null) { resolvedSet = "local"; return a; }
            }
            if ((setName == "auto" || setName == "permanent") && local.PermanentActions != null)
            {
                PlayerAction a = FindInSet(local.PermanentActions, actionName);
                if (a != null) { resolvedSet = "permanent"; return a; }
            }
            if ((setName == "auto" || setName == "gui") && local.GUIActions != null)
            {
                PlayerAction a = FindInSet(local.GUIActions, actionName);
                if (a != null) { resolvedSet = "gui"; return a; }
            }
            return null;
        }

        private static PlayerAction FindInSet(PlayerActionSet set, string actionName)
        {
            var actions = set.Actions;
            for (int i = 0; i < actions.Count; i++)
            {
                PlayerAction pa = actions[i];
                if (pa != null && string.Equals(pa.Name, actionName, StringComparison.OrdinalIgnoreCase))
                {
                    return pa;
                }
            }
            return null;
        }
    }
}
