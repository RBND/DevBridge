using System;
using System.Collections.Generic;
using System.Reflection;
using DevBridge.Core;
using UnityEngine;

namespace DevBridge.Actions
{
    internal static class SceneActions
    {
        public static HttpReply GetEntities(Dictionary<string, string> query)
        {
            World world = GameManager.Instance?.World;
            EntityPlayerLocal player = world?.GetPrimaryPlayer();
            if (world == null || player == null)
            {
                return MainThreadRouter.Err(409, "no_world_or_player");
            }

            float radius = 64f;
            if (query.TryGetValue("radius", out string rs) && float.TryParse(rs, out float pr))
            {
                radius = Mathf.Clamp(pr, 1f, 512f);
            }
            int limit = 64;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int pl))
            {
                limit = Mathf.Clamp(pl, 1, 500);
            }
            query.TryGetValue("filter", out string filter);

            List<object> items = new List<object>();
            bool truncated = false;
            float rSq = radius * radius;
            var entities = world.Entities?.list;
            if (entities != null)
            {
                for (int i = 0; i < entities.Count; i++)
                {
                    Entity e = entities[i];
                    if (e == null) continue;
                    float distSq = (e.position - player.position).sqrMagnitude;
                    if (distSq > rSq) continue;

                    string name = (e as EntityAlive)?.EntityName ?? e.GetDebugName() ?? string.Empty;
                    string typeName = e.GetType().Name;
                    if (!string.IsNullOrEmpty(filter)
                        && name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0
                        && typeName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    if (items.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }

                    Dictionary<string, object> d = new Dictionary<string, object>
                    {
                        ["id"] = e.entityId,
                        ["type"] = typeName,
                        ["entityType"] = e.entityType.ToString(),
                        ["name"] = name,
                        ["distance"] = Mathf.Sqrt(distSq),
                        ["pos"] = new[] { e.position.x, e.position.y, e.position.z },
                        ["rot"] = new[] { e.rotation.x, e.rotation.y, e.rotation.z },
                        ["dead"] = e.IsDead()
                    };

                    if (e is EntityAlive ea)
                    {
                        d["hp"] = ea.Health;
                        d["maxHp"] = ea.GetMaxHealth();
                        if (ea.Buffs?.ActiveBuffs != null)
                        {
                            List<string> bNames = new List<string>(ea.Buffs.ActiveBuffs.Count);
                            for (int b = 0; b < ea.Buffs.ActiveBuffs.Count; b++)
                            {
                                BuffValue bv = ea.Buffs.ActiveBuffs[b];
                                if (bv != null && !string.IsNullOrEmpty(bv.BuffName)) bNames.Add(bv.BuffName);
                            }
                            d["buffs"] = bNames;
                        }
                    }
                    items.Add(d);
                }
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["count"] = items.Count,
                ["truncated"] = truncated,
                ["radius"] = radius,
                ["entities"] = items
            });
        }

        public static HttpReply DoRaycast(Dictionary<string, string> query)
        {
            World world = GameManager.Instance?.World;
            EntityPlayerLocal player = world?.GetPrimaryPlayer();
            if (world == null || player == null)
            {
                return MainThreadRouter.Err(409, "no_world_or_player");
            }

            float distance = 128f;
            if (query.TryGetValue("distance", out string ds) && float.TryParse(ds, out float pd))
            {
                distance = Mathf.Clamp(pd, 0.5f, 512f);
            }

            Camera cam = player.playerCamera;
            if (cam == null)
            {
                return MainThreadRouter.Err(500, "camera_unavailable");
            }

            Ray ray = new Ray(cam.transform.position, cam.transform.forward);
            Dictionary<string, object> result = new Dictionary<string, object>
            {
                ["distance"] = distance,
                ["origin"] = new[] { ray.origin.x + Origin.position.x, ray.origin.y + Origin.position.y, ray.origin.z + Origin.position.z },
                ["direction"] = new[] { ray.direction.x, ray.direction.y, ray.direction.z }
            };

            bool voxelHit = Voxel.Raycast(world, ray, distance, true, true);
            result["voxelHit"] = voxelHit;
            if (voxelHit && Voxel.voxelRayHitInfo != null && Voxel.voxelRayHitInfo.bHitValid)
            {
                HitInfoDetails h = Voxel.voxelRayHitInfo.hit;
                Vector3i bp = h.blockPos;
                result["block"] = DescribeBlock(world, bp, h.blockValue);
                result["hitPos"] = new[] { h.pos.x, h.pos.y, h.pos.z };
                result["hitTag"] = Voxel.voxelRayHitInfo.tag ?? string.Empty;
                result["biome"] = world.GetBiome(bp.x, bp.z)?.m_sBiomeName ?? string.Empty;
                PrefabInstance pi = GameManager.Instance.GetDynamicPrefabDecorator()?.GetPrefabAtPosition(new Vector3(bp.x, bp.y, bp.z));
                result["poi"] = pi?.prefab?.PrefabName ?? string.Empty;
            }

            if (Physics.Raycast(ray, out RaycastHit physHit, distance))
            {
                GameObject go = physHit.collider != null ? physHit.collider.gameObject : null;
                Dictionary<string, object> physInfo = new Dictionary<string, object>
                {
                    ["hitDistance"] = physHit.distance,
                    ["point"] = new[] { physHit.point.x + Origin.position.x, physHit.point.y + Origin.position.y, physHit.point.z + Origin.position.z },
                    ["normal"] = new[] { physHit.normal.x, physHit.normal.y, physHit.normal.z },
                    ["gameObject"] = go != null ? go.name : string.Empty,
                    ["layer"] = go != null ? LayerMask.LayerToName(go.layer) : string.Empty,
                    ["tag"] = go != null ? go.tag : string.Empty
                };

                if (go != null)
                {
                    Renderer ren = go.GetComponent<Renderer>() ?? go.GetComponentInParent<Renderer>();
                    if (ren != null)
                    {
                        // Never touch Renderer.material (instantiates leaked copies); use sharedMaterial only.
                        Material sm = ren.sharedMaterial;
                        if (sm != null)
                        {
                            physInfo["sharedMaterial"] = sm.name ?? string.Empty;
                            physInfo["shader"] = sm.shader != null ? sm.shader.name : string.Empty;
                        }
                    }
                }
                result["physicsHit"] = physInfo;
            }

            return MainThreadRouter.Ok(result);
        }

        public static HttpReply GetBlock(Dictionary<string, string> query)
        {
            World world = GameManager.Instance?.World;
            if (world == null) return MainThreadRouter.Err(409, "no_world");

            if (!query.TryGetValue("x", out string xs) || !int.TryParse(xs, out int x)
                || !query.TryGetValue("y", out string ys) || !int.TryParse(ys, out int y)
                || !query.TryGetValue("z", out string zs) || !int.TryParse(zs, out int z))
            {
                return MainThreadRouter.Err(400, "missing_xyz");
            }

            BlockValue bv = world.GetBlock(x, y, z);
            Dictionary<string, object> info = DescribeBlock(world, new Vector3i(x, y, z), bv);
            info["biome"] = world.GetBiome(x, z)?.m_sBiomeName ?? string.Empty;
            PrefabInstance pi = GameManager.Instance.GetDynamicPrefabDecorator()?.GetPrefabAtPosition(new Vector3(x, y, z));
            info["poi"] = pi?.prefab?.PrefabName ?? string.Empty;
            return MainThreadRouter.Ok(info);
        }

        private static Dictionary<string, object> DescribeBlock(World world, Vector3i pos, BlockValue bv)
        {
            Block b = bv.Block;
            return new Dictionary<string, object>
            {
                ["pos"] = new[] { pos.x, pos.y, pos.z },
                ["name"] = b != null ? (b.GetBlockName() ?? string.Empty) : "air",
                ["id"] = bv.type,
                ["meta"] = (int)bv.meta,
                ["rotation"] = (int)bv.rotation,
                ["damage"] = bv.damage,
                ["isAir"] = bv.isair,
                ["lightValue"] = b != null ? (int)b.GetLightValue(bv) : 0,
                ["lightOpacity"] = b != null ? b.lightOpacity : 0,
                ["blockLightAtPos"] = world.GetBlockLightValue(pos),
                ["shape"] = (b != null && b.shape != null) ? b.shape.GetType().Name : string.Empty
            };
        }

        public static HttpReply FindInScene(Dictionary<string, string> query)
        {
            query.TryGetValue("name", out string nameFilter);
            int limit = 25;
            if (query.TryGetValue("limit", out string ls) && int.TryParse(ls, out int pl))
            {
                limit = Mathf.Clamp(pl, 1, 100);
            }
            bool includeCustomFields = false;
            if (query.TryGetValue("fields", out string fs)) bool.TryParse(fs, out includeCustomFields);

            Transform[] all = UnityEngine.Object.FindObjectsOfType<Transform>();
            List<object> matches = new List<object>();
            bool truncated = false;

            for (int i = 0; i < all.Length; i++)
            {
                Transform tr = all[i];
                if (tr == null || tr.gameObject == null) continue;
                string goName = tr.gameObject.name ?? string.Empty;
                if (!string.IsNullOrEmpty(nameFilter) && goName.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }
                if (matches.Count >= limit)
                {
                    truncated = true;
                    break;
                }

                Component[] comps = tr.gameObject.GetComponents<Component>();
                List<object> compList = new List<object>();
                for (int c = 0; c < comps.Length && compList.Count < 16; c++)
                {
                    Component comp = comps[c];
                    if (comp == null) continue;
                    compList.Add(InspectComponentSafe(comp, includeCustomFields));
                }

                matches.Add(new Dictionary<string, object>
                {
                    ["name"] = goName,
                    ["active"] = tr.gameObject.activeInHierarchy,
                    ["layer"] = LayerMask.LayerToName(tr.gameObject.layer),
                    ["tag"] = tr.gameObject.tag ?? string.Empty,
                    ["components"] = compList
                });
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["count"] = matches.Count,
                ["truncated"] = truncated,
                ["objects"] = matches
            });
        }

        private static Dictionary<string, object> InspectComponentSafe(Component comp, bool includeCustomFields)
        {
            Dictionary<string, object> d = new Dictionary<string, object>
            {
                ["type"] = comp.GetType().Name
            };

            if (comp is Transform tr)
            {
                d["worldPos"] = new[] { tr.position.x + Origin.position.x, tr.position.y + Origin.position.y, tr.position.z + Origin.position.z };
                d["euler"] = new[] { tr.eulerAngles.x, tr.eulerAngles.y, tr.eulerAngles.z };
                d["scale"] = new[] { tr.localScale.x, tr.localScale.y, tr.localScale.z };
                return d;
            }
            if (comp is Camera cam)
            {
                d["enabled"] = cam.enabled;
                d["fov"] = cam.fieldOfView;
                d["near"] = cam.nearClipPlane;
                d["far"] = cam.farClipPlane;
                d["hdr"] = cam.allowHDR;
                d["depth"] = cam.depth;
                return d;
            }
            if (comp is Light lt)
            {
                d["enabled"] = lt.enabled;
                d["lightType"] = lt.type.ToString();
                d["range"] = lt.range;
                d["intensity"] = lt.intensity;
                d["shadows"] = lt.shadows.ToString();
                d["color"] = new[] { lt.color.r, lt.color.g, lt.color.b };
                return d;
            }
            if (comp is Renderer ren)
            {
                d["enabled"] = ren.enabled;
                d["shadowCasting"] = ren.shadowCastingMode.ToString();
                Material[] mats = ren.sharedMaterials;
                List<string> matNames = new List<string>();
                if (mats != null)
                {
                    for (int m = 0; m < mats.Length && m < 8; m++)
                    {
                        if (mats[m] == null) continue;
                        string sName = mats[m].shader != null ? mats[m].shader.name : "?";
                        matNames.Add($"{mats[m].name} ({sName})");
                    }
                }
                d["sharedMaterials"] = matNames;
                return d;
            }
            if (comp is Collider col)
            {
                d["enabled"] = col.enabled;
                d["isTrigger"] = col.isTrigger;
                return d;
            }
            if (comp is AudioSource audio)
            {
                d["enabled"] = audio.enabled;
                d["playing"] = audio.isPlaying;
                d["volume"] = audio.volume;
                d["clip"] = audio.clip != null ? audio.clip.name : string.Empty;
                return d;
            }

            if (includeCustomFields)
            {
                // Fields only (never invoke properties on unknown mod components) with strict count cap.
                Dictionary<string, object> fields = new Dictionary<string, object>();
                FieldInfo[] fis = comp.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance);
                for (int i = 0; i < fis.Length && fields.Count < 24; i++)
                {
                    try
                    {
                        object v = fis[i].GetValue(comp);
                        if (v == null || v is bool || v is int || v is long || v is float || v is double || v is string)
                        {
                            fields[fis[i].Name] = v;
                        }
                        else if (v is Vector3 v3)
                        {
                            fields[fis[i].Name] = new[] { v3.x, v3.y, v3.z };
                        }
                        else
                        {
                            fields[fis[i].Name] = v.ToString();
                        }
                    }
                    catch { }
                }
                d["fields"] = fields;
            }
            return d;
        }
    }
}
