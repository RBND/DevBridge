using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DevBridge.Core;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace DevBridge.Actions
{
    internal static class CaptureActions
    {
        private sealed class JobState
        {
            public string Id;
            public string Kind;
            public volatile string Status; // running, completed, failed, cancelled
            public volatile bool CancelRequested;
            public Dictionary<string, object> Result;
            public string Error;
            public DateTime StartedUtc;
            public DateTime FinishedUtc;
        }

        private static readonly ConcurrentDictionary<string, JobState> Jobs = new ConcurrentDictionary<string, JobState>(StringComparer.OrdinalIgnoreCase);

        public static HttpReply GetJobStatus(string jobId)
        {
            if (string.IsNullOrEmpty(jobId) || !Jobs.TryGetValue(jobId, out JobState job))
            {
                return MainThreadRouter.Err(404, "job_not_found");
            }
            Dictionary<string, object> d = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["id"] = job.Id,
                ["kind"] = job.Kind,
                ["status"] = job.Status,
                ["startedAt"] = job.StartedUtc.ToString("o")
            };
            if (job.FinishedUtc != default) d["finishedAt"] = job.FinishedUtc.ToString("o");
            if (!string.IsNullOrEmpty(job.Error)) d["error"] = job.Error;
            if (job.Result != null) d["result"] = job.Result;
            return MainThreadRouter.Ok(d);
        }

        public static HttpReply CancelJob(string jobId)
        {
            if (string.IsNullOrEmpty(jobId) || !Jobs.TryGetValue(jobId, out JobState job))
            {
                return MainThreadRouter.Err(404, "job_not_found");
            }
            job.CancelRequested = true;
            return MainThreadRouter.Ok(new Dictionary<string, object>
            {
                ["id"] = job.Id,
                ["cancelRequested"] = true,
                ["status"] = job.Status
            });
        }

        public static void StartCapture(PendingRequest req)
        {
            DevBridgeMod.EnsureRunner();
            if (DevBridgeMod.Runner == null)
            {
                req.Reply = MainThreadRouter.Err(500, "runner_unavailable");
                return;
            }
            req.AsyncHandled = true;
            DevBridgeMod.Runner.StartCoroutine(CaptureCoroutine(req));
        }

        public static void StartSequence(PendingRequest req)
        {
            DevBridgeMod.EnsureRunner();
            if (DevBridgeMod.Runner == null)
            {
                req.Reply = MainThreadRouter.Err(500, "runner_unavailable");
                return;
            }

            bool asyncMode = MiniJson.GetBool(req.Body, "async", false);
            if (asyncMode)
            {
                JobState job = RegisterJob("sequence");
                DevBridgeMod.Runner.StartCoroutine(SequenceCoroutine(null, req.Body, job));
                req.Reply = MainThreadRouter.Ok(new Dictionary<string, object>
                {
                    ["jobId"] = job.Id,
                    ["status"] = job.Status
                });
                return;
            }

            req.AsyncHandled = true;
            DevBridgeMod.Runner.StartCoroutine(SequenceCoroutine(req, req.Body, null));
        }

        public static void StartWait(PendingRequest req)
        {
            DevBridgeMod.EnsureRunner();
            if (DevBridgeMod.Runner == null)
            {
                req.Reply = MainThreadRouter.Err(500, "runner_unavailable");
                return;
            }

            int frames = Mathf.Clamp(MiniJson.GetInt(req.Body, "frames", 0), 0, 600);
            int ms = Mathf.Clamp(MiniJson.GetInt(req.Body, "ms", 0), 0, 25000);
            bool asyncMode = MiniJson.GetBool(req.Body, "async", false);

            if (asyncMode)
            {
                JobState job = RegisterJob("wait");
                DevBridgeMod.Runner.StartCoroutine(WaitCoroutine(null, frames, ms, job));
                req.Reply = MainThreadRouter.Ok(new Dictionary<string, object>
                {
                    ["jobId"] = job.Id,
                    ["status"] = job.Status
                });
                return;
            }

            req.AsyncHandled = true;
            DevBridgeMod.Runner.StartCoroutine(WaitCoroutine(req, frames, ms, null));
        }

        private static JobState RegisterJob(string kind)
        {
            string id = Guid.NewGuid().ToString("N").Substring(0, 12);
            JobState job = new JobState
            {
                Id = id,
                Kind = kind,
                Status = "running",
                StartedUtc = DateTime.UtcNow
            };
            Jobs[id] = job;
            if (Jobs.Count > 64)
            {
                foreach (var kv in Jobs)
                {
                    if (kv.Value.Status != "running")
                    {
                        Jobs.TryRemove(kv.Key, out _);
                        if (Jobs.Count <= 48) break;
                    }
                }
            }
            return job;
        }

        private static IEnumerator WaitCoroutine(PendingRequest req, int frames, int ms, JobState job)
        {
            for (int f = 0; f < frames; f++)
            {
                if (req != null && req.Cancelled) yield break;
                if (job != null && job.CancelRequested)
                {
                    FinishJob(job, "cancelled", null, "cancelled");
                    yield break;
                }
                yield return null;
            }

            if (ms > 0)
            {
                float end = Time.realtimeSinceStartup + (ms / 1000f);
                while (Time.realtimeSinceStartup < end)
                {
                    if (req != null && req.Cancelled) yield break;
                    if (job != null && job.CancelRequested)
                    {
                        FinishJob(job, "cancelled", null, "cancelled");
                        yield break;
                    }
                    yield return null;
                }
            }

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["waitedFrames"] = frames,
                ["waitedMs"] = ms
            };
            if (job != null) FinishJob(job, "completed", payload, null);
            if (req != null) req.Complete(MainThreadRouter.Ok(payload));
        }

        private static IEnumerator CaptureCoroutine(PendingRequest req)
        {
            Dictionary<string, object> args = req.Body ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            bool roiOnly = MiniJson.GetBool(args, "roiOnly", false);
            bool returnBase64 = MiniJson.GetBool(args, "returnBase64", false);
            bool writeFile = !roiOnly && !string.IsNullOrEmpty(MiniJson.GetString(args, "path", string.Empty))
                || (!roiOnly && !returnBase64);

            string format = MiniJson.GetString(args, "format", "png").ToLowerInvariant();
            if (format != "jpg" && format != "jpeg") format = "png";
            int quality = Mathf.Clamp(MiniJson.GetInt(args, "quality", 88), 30, 100);
            int waitFrames = Mathf.Clamp(MiniJson.GetInt(args, "waitFrames", 1), 1, 60);
            int maxWidth = Mathf.Clamp(MiniJson.GetInt(args, "maxWidth", 0), 0, 8192);
            int maxHeight = Mathf.Clamp(MiniJson.GetInt(args, "maxHeight", 0), 0, 8192);

            string resolvedPath = null;
            if (writeFile)
            {
                if (!DevBridgeMod.Config.AllowFileWrite)
                {
                    req.Complete(MainThreadRouter.Err(403, "file_write_disabled"));
                    yield break;
                }

                string requested = MiniJson.GetString(args, "path", string.Empty);
                string sandbox = DevBridgeMod.Config.EffectiveCaptureDir;
                if (string.IsNullOrEmpty(requested))
                {
                    requested = $"cap_{DateTime.Now:yyyyMMdd_HHmmss_fff}.{(format == "png" ? "png" : "jpg")}";
                }
                if (!DevBridgeSecurity.TryResolveOutputPath(requested, sandbox, DevBridgeMod.Config.AllowArbitraryPaths, out resolvedPath, out string pathErr))
                {
                    req.Complete(MainThreadRouter.Err(403, pathErr));
                    yield break;
                }
            }

            // Wait exactly waitFrames frames (including the final EndOfFrame).
            for (int f = 0; f < waitFrames - 1; f++)
            {
                if (req.Cancelled) yield break;
                yield return null;
            }
            yield return new WaitForEndOfFrame();
            if (req.Cancelled) yield break;

            Dictionary<string, object> result = null;
            string captureErr = null;
            yield return CaptureFrameInternal(format, quality, maxWidth, maxHeight, resolvedPath, roiOnly, returnBase64, args,
                (res, err) => { result = res; captureErr = err; });

            if (captureErr != null)
            {
                req.Complete(MainThreadRouter.Err(500, captureErr));
            }
            else
            {
                req.Complete(MainThreadRouter.Ok(result));
            }
        }

        private static IEnumerator SequenceCoroutine(PendingRequest req, Dictionary<string, object> body, JobState job)
        {
            List<Dictionary<string, object>> steps;
            try
            {
                steps = MiniJson.GetObjectList(body, "steps") ?? new List<Dictionary<string, object>>();
            }
            catch (FormatException fex)
            {
                if (job != null) FinishJob(job, "failed", null, fex.Message);
                req?.Complete(MainThreadRouter.Err(400, fex.Message));
                yield break;
            }

            List<string> cleanupCmds = MiniJson.GetStringList(body, "cleanup") ?? new List<string>();
            bool stopOnError = MiniJson.GetBool(body, "stopOnError", false);
            List<object> stepResults = new List<object>();
            List<string> cleanupErrors = new List<string>();
            bool hadError = false;

            try
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    if ((req != null && req.Cancelled) || (job != null && job.CancelRequested))
                    {
                        hadError = true;
                        break;
                    }

                    Dictionary<string, object> step = steps[i];
                    Dictionary<string, object> sr = new Dictionary<string, object> { ["index"] = i };

                    string cmd = MiniJson.GetString(step, "cmd", string.Empty).Trim();
                    if (!string.IsNullOrEmpty(cmd))
                    {
                        if (!DevBridgeMod.Config.AllowConsole)
                        {
                            sr["ok"] = false;
                            sr["error"] = "console_disabled";
                            hadError = true;
                            stepResults.Add(sr);
                            if (stopOnError) break;
                            continue;
                        }
                        try
                        {
                            sr["cmd"] = cmd;
                            sr["lines"] = SdtdConsole.Instance != null
                                ? (SdtdConsole.Instance.ExecuteSync(cmd, null) ?? new List<string>())
                                : new List<string>();
                        }
                        catch (Exception ex)
                        {
                            sr["ok"] = false;
                            sr["error"] = ex.Message;
                            hadError = true;
                            stepResults.Add(sr);
                            if (stopOnError) break;
                            continue;
                        }
                    }

                    int waitFrames = Mathf.Clamp(MiniJson.GetInt(step, "waitFrames", 0), 0, 300);
                    for (int f = 0; f < waitFrames; f++)
                    {
                        yield return null;
                    }

                    int waitMs = Mathf.Clamp(MiniJson.GetInt(step, "waitMs", 0), 0, 15000);
                    if (waitMs > 0)
                    {
                        float end = Time.realtimeSinceStartup + (waitMs / 1000f);
                        while (Time.realtimeSinceStartup < end) yield return null;
                    }

                    Dictionary<string, object> cap = MiniJson.GetObject(step, "capture");
                    if (cap != null)
                    {
                        yield return new WaitForEndOfFrame();
                        bool roiOnly = MiniJson.GetBool(cap, "roiOnly", false);
                        bool returnBase64 = MiniJson.GetBool(cap, "returnBase64", false);
                        string fmt = MiniJson.GetString(cap, "format", "png").ToLowerInvariant();
                        if (fmt != "jpg" && fmt != "jpeg") fmt = "png";
                        int qual = Mathf.Clamp(MiniJson.GetInt(cap, "quality", 88), 30, 100);
                        int mw = Mathf.Clamp(MiniJson.GetInt(cap, "maxWidth", 0), 0, 8192);
                        int mh = Mathf.Clamp(MiniJson.GetInt(cap, "maxHeight", 0), 0, 8192);

                        string resolved = null;
                        bool wantWrite = !roiOnly && (!returnBase64 || !string.IsNullOrEmpty(MiniJson.GetString(cap, "path", string.Empty)));
                        if (wantWrite)
                        {
                            if (!DevBridgeMod.Config.AllowFileWrite)
                            {
                                sr["ok"] = false;
                                sr["error"] = "file_write_disabled";
                                hadError = true;
                                stepResults.Add(sr);
                                if (stopOnError) break;
                                continue;
                            }
                            string reqPath = MiniJson.GetString(cap, "path", $"seq_{DateTime.Now:yyyyMMdd_HHmmss}_{i:00}.{(fmt == "png" ? "png" : "jpg")}");
                            if (!DevBridgeSecurity.TryResolveOutputPath(reqPath, DevBridgeMod.Config.EffectiveCaptureDir, DevBridgeMod.Config.AllowArbitraryPaths, out resolved, out string pathErr))
                            {
                                sr["ok"] = false;
                                sr["error"] = pathErr;
                                hadError = true;
                                stepResults.Add(sr);
                                if (stopOnError) break;
                                continue;
                            }
                        }

                        Dictionary<string, object> capRes = null;
                        string capErr = null;
                        yield return CaptureFrameInternal(fmt, qual, mw, mh, resolved, roiOnly, returnBase64, cap,
                            (r, e) => { capRes = r; capErr = e; });
                        if (capErr != null)
                        {
                            sr["ok"] = false;
                            sr["error"] = capErr;
                            hadError = true;
                            stepResults.Add(sr);
                            if (stopOnError) break;
                            continue;
                        }
                        sr["capture"] = capRes;
                    }

                    sr["ok"] = true;
                    stepResults.Add(sr);
                }
            }
            finally
            {
                if (DevBridgeMod.Config.AllowConsole && SdtdConsole.Instance != null)
                {
                    for (int c = 0; c < cleanupCmds.Count; c++)
                    {
                        string cl = cleanupCmds[c];
                        if (string.IsNullOrWhiteSpace(cl)) continue;
                        try
                        {
                            SdtdConsole.Instance.ExecuteSync(cl, null);
                        }
                        catch (Exception ex)
                        {
                            cleanupErrors.Add($"{cl}: {ex.Message}");
                        }
                    }
                }
            }

            Dictionary<string, object> payload = new Dictionary<string, object>
            {
                ["ok"] = !hadError && cleanupErrors.Count == 0,
                ["steps"] = stepResults,
                ["cleanupErrors"] = cleanupErrors
            };
            if (job != null) FinishJob(job, hadError ? "failed" : "completed", payload, null);
            req?.Complete(MainThreadRouter.Ok(payload));
        }

        private static IEnumerator CaptureFrameInternal(
            string format,
            int quality,
            int maxWidth,
            int maxHeight,
            string resolvedPath,
            bool roiOnly,
            bool returnBase64,
            Dictionary<string, object> args,
            Action<Dictionary<string, object>, string> callback)
        {
            int srcW = Screen.width;
            int srcH = Screen.height;
            int dstW = srcW;
            int dstH = srcH;
            if (maxWidth > 0 && dstW > maxWidth)
            {
                float s = (float)maxWidth / dstW;
                dstW = maxWidth;
                dstH = Math.Max(1, Mathf.RoundToInt(dstH * s));
            }
            if (maxHeight > 0 && dstH > maxHeight)
            {
                float s = (float)maxHeight / dstH;
                dstH = maxHeight;
                dstW = Math.Max(1, Mathf.RoundToInt(dstW * s));
            }

            byte[] rawPixels = null;
            int actualW = 0;
            int actualH = 0;
            int bytesPerPixel = 4;
            GraphicsFormat gfxFormat = GraphicsFormat.R8G8B8A8_UNorm;

            RenderTexture fullRt = null;
            RenderTexture downRt = null;
            RenderTexture prevActive = RenderTexture.active;
            Texture2D readTex = null;

            try
            {
                if (CompatShims.SupportsCaptureIntoRenderTexture && srcW > 0 && srcH > 0)
                {
                    fullRt = RenderTexture.GetTemporary(srcW, srcH, 0, RenderTextureFormat.ARGB32);
                    CompatShims.CaptureScreenshotIntoRenderTexture(fullRt);
                    RenderTexture readFrom = fullRt;
                    bool flipY = SystemInfo.graphicsUVStartsAtTop;
                    if (dstW != srcW || dstH != srcH || flipY)
                    {
                        downRt = RenderTexture.GetTemporary(dstW, dstH, 0, RenderTextureFormat.ARGB32);
                        if (flipY)
                        {
                            // CaptureScreenshotIntoRenderTexture returns top-down UVs on DX11/Metal/Vulkan,
                            // whereas ReadPixels / EncodeArrayToPNG expect bottom-up orientation.
                            Graphics.Blit(fullRt, downRt, new Vector2(1f, -1f), new Vector2(0f, 1f));
                        }
                        else
                        {
                            Graphics.Blit(fullRt, downRt);
                        }
                        readFrom = downRt;
                    }
                    RenderTexture.active = readFrom;
                    readTex = new Texture2D(readFrom.width, readFrom.height, TextureFormat.RGBA32, false);
                    readTex.ReadPixels(new Rect(0, 0, readFrom.width, readFrom.height), 0, 0, false);
                    readTex.Apply(false, false);
                    actualW = readTex.width;
                    actualH = readTex.height;
                    bytesPerPixel = 4;
                    gfxFormat = readTex.graphicsFormat;
                    rawPixels = readTex.GetRawTextureData();
                }
                else
                {
                    readTex = ScreenCapture.CaptureScreenshotAsTexture();
                    if (readTex == null)
                    {
                        callback(null, "capture_returned_null");
                        yield break;
                    }
                    actualW = readTex.width;
                    actualH = readTex.height;
                    gfxFormat = readTex.graphicsFormat;
                    rawPixels = readTex.GetRawTextureData();
                    bytesPerPixel = rawPixels.Length / Math.Max(1, actualW * actualH);
                }
            }
            catch (Exception ex)
            {
                callback(null, ex.Message);
                yield break;
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (readTex != null) UnityEngine.Object.Destroy(readTex);
                if (downRt != null) RenderTexture.ReleaseTemporary(downRt);
                if (fullRt != null) RenderTexture.ReleaseTemporary(fullRt);
            }

            // Copy buffer before leaving main thread (already owned byte[] from GetRawTextureData()).
            Dictionary<string, object> roiArg = MiniJson.GetObject(args, "roi");
            int roiX = roiArg != null ? MiniJson.GetInt(roiArg, "x", 0) : MiniJson.GetInt(args, "roiX", 0);
            int roiY = roiArg != null ? MiniJson.GetInt(roiArg, "y", 0) : MiniJson.GetInt(args, "roiY", 0);
            int roiW = roiArg != null ? MiniJson.GetInt(roiArg, "width", 0) : MiniJson.GetInt(args, "roiW", 0);
            int roiH = roiArg != null ? MiniJson.GetInt(roiArg, "height", 0) : MiniJson.GetInt(args, "roiH", 0);
            bool computeRoi = roiOnly || roiArg != null || MiniJson.GetBool(args, "includeRoi", true);

            Dictionary<string, object> workerResult = null;
            Exception workerError = null;
            ManualResetEventSlim done = new ManualResetEventSlim(false);

            Task.Run(() =>
            {
                try
                {
                    Dictionary<string, object> res = new Dictionary<string, object>
                    {
                        ["width"] = actualW,
                        ["height"] = actualH
                    };

                    if (computeRoi && (bytesPerPixel == 3 || bytesPerPixel == 4))
                    {
                        RoiResult roi = RoiStats.Compute(rawPixels, actualW, actualH, bytesPerPixel, roiX, roiY, roiW, roiH, topDown: false);
                        res["roi"] = roi.ToDictionary();
                    }

                    if (!roiOnly)
                    {
                        uint rowBytes = (uint)(actualW * bytesPerPixel);
                        byte[] encoded = (format == "png")
                            ? ImageConversion.EncodeArrayToPNG(rawPixels, gfxFormat, (uint)actualW, (uint)actualH, rowBytes)
                            : ImageConversion.EncodeArrayToJPG(rawPixels, gfxFormat, (uint)actualW, (uint)actualH, rowBytes, quality);

                        res["format"] = format == "png" ? "png" : "jpg";
                        res["bytes"] = encoded.Length;

                        if (!string.IsNullOrEmpty(resolvedPath))
                        {
                            string parent = Path.GetDirectoryName(resolvedPath);
                            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                            File.WriteAllBytes(resolvedPath, encoded);
                            res["path"] = resolvedPath;
                        }
                        if (returnBase64)
                        {
                            res["mimeType"] = format == "png" ? "image/png" : "image/jpeg";
                            res["base64"] = Convert.ToBase64String(encoded);
                        }
                    }

                    workerResult = res;
                }
                catch (Exception ex)
                {
                    workerError = ex;
                }
                finally
                {
                    done.Set();
                }
            });

            while (!done.IsSet)
            {
                yield return null;
            }
            done.Dispose();

            if (workerError != null)
            {
                callback(null, workerError.Message);
            }
            else
            {
                callback(workerResult, null);
            }
        }

        private static void FinishJob(JobState job, string status, Dictionary<string, object> result, string err)
        {
            job.Status = status;
            job.Result = result;
            job.Error = err;
            job.FinishedUtc = DateTime.UtcNow;
        }
    }
}
