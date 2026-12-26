using System;
using System.Collections.Generic;
using DevBridge.Core;

namespace DevBridge.Actions
{
    internal static class PlayerActions
    {
        public static HttpReply GetInventory()
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null) return MainThreadRouter.Err(409, "no_local_player");

            List<object> toolbelt = DescribeSlots(CompatShims.GetInventorySlots(player.inventory));
            List<object> bag = DescribeSlots(CompatShims.GetBagSlots(player.bag));

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["holdingItemIdx"] = player.inventory != null ? player.inventory.holdingItemIdx : -1,
                ["toolbelt"] = toolbelt,
                ["bag"] = bag
            });
        }

        private static List<object> DescribeSlots(List<ItemStack> slots)
        {
            List<object> list = new List<object>();
            for (int i = 0; i < slots.Count; i++)
            {
                ItemStack st = slots[i];
                if (st == null || st.IsEmpty()) continue;
                ItemValue iv = CompatShims.GetItemValue(st);
                if (iv == null) continue;
                ItemClass ic = iv.ItemClassOrMissing;
                list.Add(new Dictionary<string, object>
                {
                    ["slot"] = i,
                    ["name"] = ic != null ? (ic.GetItemName() ?? string.Empty) : string.Empty,
                    ["type"] = CompatShims.GetItemType(iv),
                    ["count"] = CompatShims.GetStackCount(st),
                    ["quality"] = (int)iv.Quality,
                    ["useTimes"] = iv.UseTimes,
                    ["maxUseTimes"] = iv.MaxUseTimes,
                    ["meta"] = iv.Meta
                });
            }
            return list;
        }

        public static HttpReply GetBuffs()
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null) return MainThreadRouter.Err(409, "no_local_player");

            List<object> active = new List<object>();
            if (player.Buffs?.ActiveBuffs != null)
            {
                for (int i = 0; i < player.Buffs.ActiveBuffs.Count; i++)
                {
                    BuffValue bv = player.Buffs.ActiveBuffs[i];
                    if (bv == null) continue;
                    active.Add(new Dictionary<string, object>
                    {
                        ["name"] = bv.BuffName ?? string.Empty,
                        ["durationSec"] = bv.DurationInSeconds,
                        ["finished"] = bv.Finished,
                        ["invalid"] = bv.Invalid
                    });
                }
            }

            Dictionary<string, object> cvars = new Dictionary<string, object>();
            if (player.Buffs?.CVars != null)
            {
                int added = 0;
                foreach (var kv in player.Buffs.CVars)
                {
                    if (added++ >= 128) break;
                    cvars[kv.Key] = kv.Value;
                }
            }

            List<object> quests = new List<object>();
            if (player.QuestJournal?.quests != null)
            {
                for (int i = 0; i < player.QuestJournal.quests.Count && i < 64; i++)
                {
                    Quest q = player.QuestJournal.quests[i];
                    if (q == null) continue;
                    quests.Add(new Dictionary<string, object>
                    {
                        ["id"] = q.ID ?? string.Empty,
                        ["state"] = q.CurrentState.ToString(),
                        ["phase"] = (int)q.CurrentPhase
                    });
                }
            }

            Dictionary<string, object> progression = new Dictionary<string, object>();
            if (player.Progression != null)
            {
                progression["level"] = player.Progression.Level;
                progression["skillPoints"] = player.Progression.SkillPoints;
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["buffs"] = active,
                ["cvars"] = cvars,
                ["quests"] = quests,
                ["progression"] = progression
            });
        }

        public static HttpReply ModifyBuff(Dictionary<string, object> body)
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null || player.Buffs == null) return MainThreadRouter.Err(409, "no_local_player");

            string op = MiniJson.GetString(body, "op", "add").ToLowerInvariant();
            string name = MiniJson.GetString(body, "name", string.Empty).Trim();
            if (string.IsNullOrEmpty(name)) return MainThreadRouter.Err(400, "missing_name");

            if (op == "add")
            {
                float duration = MiniJson.TryGetDouble(body, "duration", out double d) ? (float)d : -1f;
                string status = CompatShims.AddBuff(player.Buffs, name, player.entityId, true, duration);
                return MainThreadRouter.Ok(new Dictionary<string, object> { ["op"] = op, ["name"] = name, ["status"] = status });
            }
            if (op == "remove")
            {
                bool ok = CompatShims.RemoveBuff(player.Buffs, name, player.entityId, true);
                return MainThreadRouter.Ok(new Dictionary<string, object> { ["op"] = op, ["name"] = name, ["removed"] = ok });
            }
            if (op == "cvar")
            {
                if (!MiniJson.TryGetDouble(body, "value", out double val)) return MainThreadRouter.Err(400, "missing_value");
                bool ok = CompatShims.SetCustomVar(player.Buffs, name, (float)val, true);
                return MainThreadRouter.Ok(new Dictionary<string, object> { ["op"] = op, ["name"] = name, ["value"] = (float)val, ["set"] = ok });
            }

            return MainThreadRouter.Err(400, "unknown_op: " + op);
        }
    }
}
