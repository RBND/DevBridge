using System;
using System.Collections;
using System.Collections.Generic;
using DevBridge.Core;
using UnityEngine;
using UnityEngine.Profiling;

namespace DevBridge.Actions
{
    internal static class PerfActions
    {
        public static HttpReply GetPerf(Dictionary<string, string> query)
        {
            int samples = 0;
            if (query.TryGetValue("samples", out string ss)) int.TryParse(ss, out samples);
            PerfSnapshot snap = DevBridgeMod.Perf.ComputeSnapshot(samples);
            return MainThreadRouter.Ok(BuildPayload(snap));
        }

        public static void StartBench(PendingRequest req)
        {
            DevBridgeMod.EnsureRunner();
            if (DevBridgeMod.Runner == null)
            {
                req.Reply = MainThreadRouter.Err(500, "runner_unavailable");
                return;
            }
            req.AsyncHandled = true;
            DevBridgeMod.Runner.StartCoroutine(BenchCoroutine(req));
        }

        private static IEnumerator BenchCoroutine(PendingRequest req)
        {
            int targetFrames = Mathf.Clamp(MiniJson.GetInt(req.Body, "frames", 300), 30, 2400);
            int warmupFrames = Mathf.Clamp(MiniJson.GetInt(req.Body, "warmupFrames", 15), 0, 120);

            for (int w = 0; w < warmupFrames; w++)
            {
                if (req.Cancelled) yield break;
                yield return null;
            }

            PerfRingStats local = new PerfRingStats(Math.Max(60, targetFrames));
            for (int f = 0; f < targetFrames; f++)
            {
                if (req.Cancelled) yield break;
                yield return null;
                local.RecordFrameMs(Time.unscaledDeltaTime * 1000f);
            }

            PerfSnapshot snap = local.ComputeSnapshot(targetFrames);
            req.Complete(MainThreadRouter.Ok(BuildPayload(snap)));
        }

        private static Dictionary<string, object> BuildPayload(PerfSnapshot snap)
        {
            Dictionary<string, object> d = snap.ToDictionary();
            d["ok"] = true;
            d["managedMemoryBytes"] = GC.GetTotalMemory(false);
            d["gcGen0"] = GC.CollectionCount(0);
            d["gcGen1"] = GC.CollectionCount(1);
            d["gcGen2"] = GC.CollectionCount(2);
            d["unityAllocatedBytes"] = Profiler.GetTotalAllocatedMemoryLong();
            d["unityReservedBytes"] = Profiler.GetTotalReservedMemoryLong();
            return d;
        }
    }
}
