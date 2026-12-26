using System;
using System.Collections.Generic;
using System.Reflection;

namespace DevBridge
{
    /// <summary>
    /// Cached reflection shims spanning 7 Days to Die v2.6 through v3.5.0 API variations
    /// so a single DevBridge.dll runs safely across versions without Harmony or hard crashes.
    /// </summary>
    internal static class CompatShims
    {
        private static readonly MethodInfo LogErrorMethod =
            typeof(Log).GetMethod("Error", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);

        private static readonly MethodInfo LocGet3 =
            typeof(Localization).GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(bool), typeof(string) }, null);

        private static readonly MethodInfo LocGet2 =
            typeof(Localization).GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(bool) }, null);

        private static readonly MethodInfo LocGet1 =
            typeof(Localization).GetMethod("Get", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);

        private static readonly MethodInfo LocExists2 =
            typeof(Localization).GetMethod("Exists", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string), typeof(bool) }, null);

        private static readonly MethodInfo LocExists1 =
            typeof(Localization).GetMethod("Exists", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);

        private static readonly MethodInfo AddBuffMethod = FindAddBuffMethod();
        private static readonly MethodInfo RemoveBuffMethod = FindRemoveBuffMethod();
        private static readonly MethodInfo SetCustomVarMethod = FindSetCustomVarMethod();
        private static readonly MethodInfo InvGetSlotsMethod = typeof(Inventory).GetMethod("GetSlots", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static readonly PropertyInfo InvItemGridProp = typeof(Inventory).GetProperty("ItemGrid", BindingFlags.Public | BindingFlags.Instance);
        private static readonly MethodInfo BagGetSlotsMethod = typeof(Bag).GetMethod("GetSlots", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
        private static readonly FieldInfo BagItemGridField = typeof(Bag).GetField("itemGrid", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo ItemStackItemValueProp = typeof(ItemStack).GetProperty("itemValue", BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo ItemStackItemValueField = typeof(ItemStack).GetField("itemValue", BindingFlags.Public | BindingFlags.Instance)
            ?? typeof(ItemStack).GetField("itemValueField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo ItemStackCountProp = typeof(ItemStack).GetProperty("count", BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo ItemStackCountField = typeof(ItemStack).GetField("count", BindingFlags.Public | BindingFlags.Instance)
            ?? typeof(ItemStack).GetField("countField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly PropertyInfo ItemValueTypeProp = typeof(ItemValue).GetProperty("type", BindingFlags.Public | BindingFlags.Instance);
        private static readonly FieldInfo ItemValueTypeField = typeof(ItemValue).GetField("type", BindingFlags.Public | BindingFlags.Instance)
            ?? typeof(ItemValue).GetField("typeField", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly MethodInfo CaptureIntoRtMethod =
            typeof(UnityEngine.ScreenCapture).GetMethod("CaptureScreenshotIntoRenderTexture", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(UnityEngine.RenderTexture) }, null);

        public static bool SupportsCaptureIntoRenderTexture => CaptureIntoRtMethod != null;

        public static void LogError(string message)
        {
            if (LogErrorMethod != null)
            {
                try
                {
                    LogErrorMethod.Invoke(null, new object[] { message });
                    return;
                }
                catch { }
            }
            Log.Out("[ERROR] " + message);
        }

        public static string LocalizationGet(string key, bool caseInsensitive = false, string languageName = null)
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            if (LocGet3 != null)
            {
                return (string)LocGet3.Invoke(null, new object[] { key, caseInsensitive, languageName });
            }
            if (LocGet2 != null)
            {
                return (string)LocGet2.Invoke(null, new object[] { key, caseInsensitive });
            }
            if (LocGet1 != null)
            {
                return (string)LocGet1.Invoke(null, new object[] { key });
            }
            return key;
        }

        public static bool LocalizationExists(string key, bool caseInsensitive = false)
        {
            if (string.IsNullOrEmpty(key)) return false;
            if (LocExists2 != null)
            {
                return (bool)LocExists2.Invoke(null, new object[] { key, caseInsensitive });
            }
            if (LocExists1 != null)
            {
                return (bool)LocExists1.Invoke(null, new object[] { key });
            }
            return false;
        }

        public static string AddBuff(EntityBuffs buffs, string name, int instigatorId, bool netSync, float duration)
        {
            if (buffs == null || AddBuffMethod == null) return "add_buff_unavailable";
            ParameterInfo[] ps = AddBuffMethod.GetParameters();
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                string pn = ps[i].Name ?? string.Empty;
                Type pt = ps[i].ParameterType;
                if (i == 0 && pt == typeof(string)) args[i] = name;
                else if (pn.IndexOf("instigatorId", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(int)) args[i] = instigatorId;
                else if (pn.IndexOf("netSync", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(bool)) args[i] = netSync;
                else if (pn.IndexOf("duration", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(float)) args[i] = duration;
                else if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            }
            object ret = AddBuffMethod.Invoke(buffs, args);
            return ret != null ? ret.ToString() : "OK";
        }

        public static bool RemoveBuff(EntityBuffs buffs, string name, int instigatorId, bool netSync)
        {
            if (buffs == null || RemoveBuffMethod == null) return false;
            ParameterInfo[] ps = RemoveBuffMethod.GetParameters();
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                string pn = ps[i].Name ?? string.Empty;
                Type pt = ps[i].ParameterType;
                if (i == 0 && pt == typeof(string)) args[i] = name;
                else if (pn.IndexOf("instigatorId", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(int)) args[i] = instigatorId;
                else if (pn.IndexOf("netSync", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(bool)) args[i] = netSync;
                else if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            }
            RemoveBuffMethod.Invoke(buffs, args);
            return true;
        }

        public static bool SetCustomVar(EntityBuffs buffs, string name, float value, bool netSync)
        {
            if (buffs == null || SetCustomVarMethod == null) return false;
            ParameterInfo[] ps = SetCustomVarMethod.GetParameters();
            object[] args = new object[ps.Length];
            for (int i = 0; i < ps.Length; i++)
            {
                string pn = ps[i].Name ?? string.Empty;
                Type pt = ps[i].ParameterType;
                if (i == 0 && pt == typeof(string)) args[i] = name;
                else if (i == 1 && pt == typeof(float)) args[i] = value;
                else if (pn.IndexOf("netSync", StringComparison.OrdinalIgnoreCase) >= 0 && pt == typeof(bool)) args[i] = netSync;
                else if (ps[i].HasDefaultValue) args[i] = ps[i].DefaultValue;
                else args[i] = pt.IsValueType ? Activator.CreateInstance(pt) : null;
            }
            SetCustomVarMethod.Invoke(buffs, args);
            return true;
        }

        public static List<ItemStack> GetInventorySlots(Inventory inv)
        {
            if (inv == null) return new List<ItemStack>();
            if (InvGetSlotsMethod != null)
            {
                ItemStack[] arr = InvGetSlotsMethod.Invoke(inv, null) as ItemStack[];
                return arr != null ? new List<ItemStack>(arr) : new List<ItemStack>();
            }
            if (InvItemGridProp != null)
            {
                object grid = InvItemGridProp.GetValue(inv, null);
                List<ItemStack> fromGrid = ReadGridSlots(grid);
                if (fromGrid != null) return fromGrid;
            }
            List<ItemStack> collected = new List<ItemStack>();
            inv.PerformActionOnSlots(stack => collected.Add(stack));
            return collected;
        }

        public static List<ItemStack> GetBagSlots(Bag bag)
        {
            if (bag == null) return new List<ItemStack>();
            if (BagGetSlotsMethod != null)
            {
                ItemStack[] arr = BagGetSlotsMethod.Invoke(bag, null) as ItemStack[];
                return arr != null ? new List<ItemStack>(arr) : new List<ItemStack>();
            }
            if (BagItemGridField != null)
            {
                object grid = BagItemGridField.GetValue(bag);
                List<ItemStack> fromGrid = ReadGridSlots(grid);
                if (fromGrid != null) return fromGrid;
            }
            List<ItemStack> collected = new List<ItemStack>();
            bag.PerformActionOnSlots(stack => collected.Add(stack));
            return collected;
        }

        private static List<ItemStack> ReadGridSlots(object grid)
        {
            if (grid == null) return null;
            Type gt = grid.GetType();
            PropertyInfo lenProp = gt.GetProperty("Length", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getItem = gt.GetMethod("GetItem", BindingFlags.Public | BindingFlags.Instance, null, new[] { typeof(int) }, null);
            if (lenProp == null || getItem == null) return null;
            int len = (int)lenProp.GetValue(grid, null);
            List<ItemStack> result = new List<ItemStack>(len);
            for (int i = 0; i < len; i++)
            {
                result.Add(getItem.Invoke(grid, new object[] { i }) as ItemStack);
            }
            return result;
        }

        public static ItemValue GetItemValue(ItemStack stack)
        {
            if (stack == null) return null;
            if (ItemStackItemValueProp != null) return ItemStackItemValueProp.GetValue(stack, null) as ItemValue;
            if (ItemStackItemValueField != null) return ItemStackItemValueField.GetValue(stack) as ItemValue;
            return null;
        }

        public static int GetStackCount(ItemStack stack)
        {
            if (stack == null) return 0;
            if (ItemStackCountProp != null) return (int)ItemStackCountProp.GetValue(stack, null);
            if (ItemStackCountField != null) return (int)ItemStackCountField.GetValue(stack);
            return 0;
        }

        public static int GetItemType(ItemValue iv)
        {
            if (iv == null) return 0;
            if (ItemValueTypeProp != null) return (int)ItemValueTypeProp.GetValue(iv, null);
            if (ItemValueTypeField != null) return (int)ItemValueTypeField.GetValue(iv);
            return 0;
        }

        public static bool CaptureScreenshotIntoRenderTexture(UnityEngine.RenderTexture rt)
        {
            if (CaptureIntoRtMethod == null || rt == null) return false;
            CaptureIntoRtMethod.Invoke(null, new object[] { rt });
            return true;
        }

        private static MethodInfo FindAddBuffMethod()
        {
            MethodInfo[] methods = typeof(EntityBuffs).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo best = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "AddBuff") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string)) continue;
                if (ps.Length >= 2 && ps[1].ParameterType == typeof(int)) return m;
                if (best == null) best = m;
            }
            return best;
        }

        private static MethodInfo FindRemoveBuffMethod()
        {
            MethodInfo[] methods = typeof(EntityBuffs).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo best = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "RemoveBuff") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 0 || ps[0].ParameterType != typeof(string)) continue;
                if (best == null || ps.Length > best.GetParameters().Length) best = m;
            }
            return best;
        }

        private static MethodInfo FindSetCustomVarMethod()
        {
            MethodInfo[] methods = typeof(EntityBuffs).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo best = null;
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "SetCustomVar") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length < 2 || ps[0].ParameterType != typeof(string) || ps[1].ParameterType != typeof(float)) continue;
                if (best == null || ps.Length < best.GetParameters().Length) best = m;
            }
            return best;
        }
    }
}
