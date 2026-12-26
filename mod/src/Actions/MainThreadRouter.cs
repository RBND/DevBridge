using System;
using System.Collections.Generic;
using DevBridge.Core;

namespace DevBridge.Actions
{
    internal static class MainThreadRouter
    {
        public static void Execute(PendingRequest req)
        {
            if (req.Path.StartsWith("/ext/", StringComparison.Ordinal))
            {
                req.Reply = DevBridgeExtensions.Dispatch(req);
                return;
            }

            switch (req.Path)
            {
                case "/state":
                    req.Reply = CoreActions.GetState();
                    return;
                case "/continue":
                    req.Reply = CoreActions.DoContinue();
                    return;
                case "/connect":
                    req.Reply = CoreActions.DoConnect(req.Body);
                    return;
                case "/spawn":
                    req.Reply = CoreActions.DoSpawn(req.Body);
                    return;
                case "/cmd":
                    req.Reply = CoreActions.DoCmd(req.Body);
                    return;
                case "/disconnect":
                    req.Reply = CoreActions.DoDisconnect();
                    return;
                case "/quit":
                    req.Reply = CoreActions.DoQuit();
                    return;

                case "/teleport":
                    req.Reply = MovementActions.DoTeleport(req.Body);
                    return;
                case "/look":
                    req.Reply = MovementActions.DoLook(req.Body);
                    return;
                case "/move":
                    req.Reply = MovementActions.DoMove(req.Body);
                    return;

                case "/ui":
                    req.Reply = UiActions.DoListUi(req.Query);
                    return;
                case "/ui/click":
                    req.Reply = UiActions.DoClickUi(req.Body);
                    return;
                case "/ui/input":
                    req.Reply = UiActions.DoInputUi(req.Body);
                    return;
                case "/ui/open":
                    req.Reply = UiActions.DoOpenUi(req.Body);
                    return;
                case "/ui/close":
                    req.Reply = UiActions.DoCloseUi(req.Body);
                    return;

                case "/capture":
                    CaptureActions.StartCapture(req);
                    return;
                case "/sequence":
                    CaptureActions.StartSequence(req);
                    return;
                case "/wait":
                    CaptureActions.StartWait(req);
                    return;

                case "/mods":
                    req.Reply = ModDevActions.GetMods();
                    return;
                case "/harmony/patches":
                    req.Reply = ModDevActions.GetHarmonyPatches(req.Query);
                    return;
                case "/xml":
                    req.Reply = ModDevActions.GetXml(req.Query);
                    return;
                case "/xml/reload":
                    req.Reply = ModDevActions.ReloadXml(req.Body);
                    return;
                case "/localization":
                    req.Reply = ModDevActions.GetLocalization(req.Query);
                    return;

                case "/entities":
                    req.Reply = SceneActions.GetEntities(req.Query);
                    return;
                case "/raycast":
                    req.Reply = SceneActions.DoRaycast(req.Query);
                    return;
                case "/block":
                    req.Reply = SceneActions.GetBlock(req.Query);
                    return;
                case "/scene/find":
                    req.Reply = SceneActions.FindInScene(req.Query);
                    return;

                case "/player/inventory":
                    req.Reply = PlayerActions.GetInventory();
                    return;
                case "/player/buffs":
                    req.Reply = PlayerActions.GetBuffs();
                    return;
                case "/player/buff":
                    req.Reply = PlayerActions.ModifyBuff(req.Body);
                    return;

                case "/input/action":
                    req.Reply = InputActions.DoInputAction(req.Body);
                    return;

                case "/perf":
                    req.Reply = PerfActions.GetPerf(req.Query);
                    return;
                case "/bench":
                    PerfActions.StartBench(req);
                    return;

                case "/net/packages":
                    req.Reply = NetActions.GetPackages(req.Query);
                    return;
                case "/net/stats":
                    req.Reply = NetActions.GetStats();
                    return;

                default:
                    req.Reply = Err(404, "unknown_endpoint: " + req.Path);
                    return;
            }
        }

        public static HttpReply Ok(Dictionary<string, object> payload)
        {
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

        public static HttpReply Err(int status, string message)
        {
            return new HttpReply
            {
                StatusCode = status,
                JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["error"] = message
                })
            };
        }
    }
}
