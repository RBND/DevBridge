using System.Collections.Generic;
using DevBridge.Core;
using UnityEngine;

namespace DevBridge.Actions
{
    internal static class MovementActions
    {
        public static HttpReply DoTeleport(Dictionary<string, object> body)
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null)
            {
                return MainThreadRouter.Err(409, "no_local_player");
            }
            if (!MiniJson.TryGetDouble(body, "x", out double x)
                || !MiniJson.TryGetDouble(body, "y", out double y)
                || !MiniJson.TryGetDouble(body, "z", out double z))
            {
                return MainThreadRouter.Err(400, "missing_xyz");
            }

            player.SetPosition(new Vector3((float)x, (float)y, (float)z), true);
            bool hasYaw = MiniJson.TryGetDouble(body, "yaw", out double yVal);
            bool hasPitch = MiniJson.TryGetDouble(body, "pitch", out double pVal);
            if (hasYaw || hasPitch)
            {
                float newPitch = hasPitch ? Mathf.Clamp((float)pVal, -89f, 89f) : player.rotation.x;
                float newYaw = hasYaw ? (float)yVal : player.rotation.y;
                ApplyLook(player, newPitch, newYaw);
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["pos"] = new[] { player.position.x, player.position.y, player.position.z },
                ["rot"] = new[] { player.rotation.x, player.rotation.y, player.rotation.z }
            });
        }

        public static HttpReply DoLook(Dictionary<string, object> body)
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null)
            {
                return MainThreadRouter.Err(409, "no_local_player");
            }

            float pitch = player.rotation.x;
            float yaw = player.rotation.y;
            if (MiniJson.TryGetDouble(body, "pitch", out double p)) pitch = (float)p;
            if (MiniJson.TryGetDouble(body, "yaw", out double y)) yaw = (float)y;
            if (MiniJson.TryGetDouble(body, "dpitch", out double dp)) pitch += (float)dp;
            if (MiniJson.TryGetDouble(body, "dyaw", out double dy)) yaw += (float)dy;
            pitch = Mathf.Clamp(pitch, -89f, 89f);

            ApplyLook(player, pitch, yaw);
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["rot"] = new[] { player.rotation.x, player.rotation.y, player.rotation.z },
                ["cameraAngle"] = player.vp_FPCamera != null
                    ? new[] { player.vp_FPCamera.Angle.x, player.vp_FPCamera.Angle.y }
                    : new float[0]
            });
        }

        public static HttpReply DoMove(Dictionary<string, object> body)
        {
            EntityPlayerLocal player = GameManager.Instance?.World?.GetPrimaryPlayer();
            if (player == null)
            {
                return MainThreadRouter.Err(409, "no_local_player");
            }
            float fwd = MiniJson.TryGetDouble(body, "forward", out double f) ? (float)f : 0f;
            float right = MiniJson.TryGetDouble(body, "right", out double r) ? (float)r : 0f;
            float up = MiniJson.TryGetDouble(body, "up", out double u) ? (float)u : 0f;

            float yawRad = player.rotation.y * Mathf.Deg2Rad;
            Vector3 fDir = new Vector3(Mathf.Sin(yawRad), 0f, Mathf.Cos(yawRad));
            Vector3 rDir = new Vector3(Mathf.Cos(yawRad), 0f, -Mathf.Sin(yawRad));
            Vector3 next = player.position + fDir * fwd + rDir * right + new Vector3(0f, up, 0f);
            player.SetPosition(next, true);

            bool hasDy = MiniJson.TryGetDouble(body, "dyaw", out double dyv);
            bool hasDp = MiniJson.TryGetDouble(body, "dpitch", out double dpv);
            if (hasDy || hasDp)
            {
                float np = Mathf.Clamp(player.rotation.x + (hasDp ? (float)dpv : 0f), -89f, 89f);
                float ny = player.rotation.y + (hasDy ? (float)dyv : 0f);
                ApplyLook(player, np, ny);
            }

            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["pos"] = new[] { player.position.x, player.position.y, player.position.z },
                ["rot"] = new[] { player.rotation.x, player.rotation.y, player.rotation.z }
            });
        }

        private static void ApplyLook(EntityPlayerLocal player, float pitch, float yaw)
        {
            Vector3 rot = new Vector3(pitch, yaw, 0f);
            player.rotation = rot;
            player.SetRotation(rot);
            if (player.vp_FPCamera != null)
            {
                // EntityPlayerLocal.SetRotation negates pitch when writing vp_FPCamera.Angle.
                player.vp_FPCamera.SetRotation(new Vector2(-pitch, yaw), true);
            }
        }
    }
}
