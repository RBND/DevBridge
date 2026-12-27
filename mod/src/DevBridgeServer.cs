using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using DevBridge.Actions;
using DevBridge.Core;

namespace DevBridge
{
    /// <summary>
    /// Strict loopback-only HTTP server enforcing per-session bearer authentication,
    /// Host/Origin/Sec-Fetch-Site validation, HTTP methods, body/queue limits, and safe cancellation.
    /// </summary>
    internal sealed class DevBridgeServer : IDisposable
    {
        private readonly DevBridgeConfig config;
        private readonly string sessionToken;
        private readonly string instanceId;
        private readonly ConcurrentQueue<PendingRequest> queue = new ConcurrentQueue<PendingRequest>();
        private int queuedCount;
        private HttpListener listener;
        private Thread acceptThread;
        private volatile bool stopping;

        public DevBridgeServer(DevBridgeConfig config, string sessionToken, string instanceId)
        {
            this.config = config;
            this.sessionToken = sessionToken;
            this.instanceId = instanceId;
        }

        public bool Start(out string errorMessage)
        {
            errorMessage = null;
            try
            {
                listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{config.Port}/");
                listener.Start();
                acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "DevBridge_Http"
                };
                acceptThread.Start();
                return true;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                CompatShims.LogError("[DevBridge] Failed to start HttpListener: " + ex.Message);
                try { listener?.Close(); } catch { }
                listener = null;
                return false;
            }
        }

        public void DrainMainThreadQueue()
        {
            int budget = 8;
            while (budget-- > 0 && queue.TryDequeue(out PendingRequest req))
            {
                Interlocked.Decrement(ref queuedCount);
                if (req.Cancelled || stopping)
                {
                    req.TrySignal();
                    continue;
                }

                try
                {
                    MainThreadRouter.Execute(req);
                }
                catch (Exception ex)
                {
                    req.Complete(new HttpReply
                    {
                        StatusCode = 500,
                        JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                        {
                            ["ok"] = false,
                            ["error"] = ex.Message,
                            ["stack"] = ex.StackTrace ?? string.Empty
                        })
                    });
                }

                if (!req.AsyncHandled && !req.Done.IsSet)
                {
                    if (req.Reply == null)
                    {
                        req.Reply = new HttpReply { StatusCode = 200, JsonBody = "{\"ok\":true}" };
                    }
                    req.TrySignal();
                }
            }
        }

        private void AcceptLoop()
        {
            int consecutiveErrors = 0;
            while (!stopping && listener != null && listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = listener.GetContext();
                    consecutiveErrors = 0;
                }
                catch
                {
                    if (stopping) return;
                    consecutiveErrors++;
                    int delayMs = Math.Min(250, 10 * consecutiveErrors);
                    Thread.Sleep(delayMs);
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ => HandleContext(ctx));
            }
        }

        private void HandleContext(HttpListenerContext ctx)
        {
            try
            {
                string host = ctx.Request.Headers["Host"];
                string origin = ctx.Request.Headers["Origin"];
                string secFetchSite = ctx.Request.Headers["Sec-Fetch-Site"];
                string auth = ctx.Request.Headers["Authorization"];

                SecurityCheckResult sec = DevBridgeSecurity.ValidateRequestHeaders(
                    host,
                    origin,
                    secFetchSite,
                    auth,
                    config.Port,
                    sessionToken);
                if (!sec.Allowed)
                {
                    WriteJson(ctx.Response, sec.StatusCode, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = sec.ErrorCode
                    }));
                    return;
                }

                string path = (ctx.Request.Url?.AbsolutePath ?? "/").TrimEnd('/').ToLowerInvariant();
                if (string.IsNullOrEmpty(path)) path = "/";
                string method = (ctx.Request.HttpMethod ?? "GET").ToUpperInvariant();

                if (!DevBridgeSecurity.IsMethodAllowed(path, method, out string requiredMethod))
                {
                    if (!string.IsNullOrEmpty(requiredMethod))
                    {
                        try { ctx.Response.Headers["Allow"] = requiredMethod; } catch { }
                    }
                    WriteJson(ctx.Response, 405, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = "method_not_allowed",
                        ["allowed"] = requiredMethod ?? "GET, POST"
                    }));
                    return;
                }

                if (!DevBridgeSecurity.IsActionPermitted(config, path, method, out string deniedCode))
                {
                    WriteJson(ctx.Response, 403, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = deniedCode
                    }));
                    return;
                }

                Dictionary<string, string> query = ParseQuery(ctx.Request.Url?.Query);

                // Background-safe endpoints that stay responsive even during heavy loading stalls.
                if (path == "/health")
                {
                    WriteJson(ctx.Response, 200, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["name"] = "DevBridge",
                        ["version"] = DevBridgeMod.Version,
                        ["instanceId"] = instanceId,
                        ["port"] = config.Port,
                        ["mainMenuReached"] = DevBridgeMod.MainMenuReached,
                        ["worldStarted"] = DevBridgeMod.WorldStarted,
                        ["queuedRequests"] = Volatile.Read(ref queuedCount),
                        ["capabilities"] = new Dictionary<string, object>
                        {
                            ["readOnly"] = config.ReadOnly,
                            ["allowConsole"] = config.AllowConsole,
                            ["allowInput"] = config.AllowInput,
                            ["allowFileWrite"] = config.AllowFileWrite,
                            ["allowConnect"] = config.AllowConnect,
                            ["allowXmlReload"] = config.AllowXmlReload,
                            ["allowExtensions"] = config.AllowExtensions,
                            ["allowArbitraryPaths"] = config.AllowArbitraryPaths
                        }
                    }));
                    return;
                }

                if (path == "/log")
                {
                    long sinceId = 0;
                    if (query.TryGetValue("sinceId", out string sid)) long.TryParse(sid, out sinceId);
                    int count = 50;
                    if (query.TryGetValue("count", out string cs)) int.TryParse(cs, out count);
                    query.TryGetValue("level", out string level);
                    query.TryGetValue("filter", out string filter);
                    bool includeStack = true;
                    if (query.TryGetValue("includeStack", out string inc)) bool.TryParse(inc, out includeStack);
                    WriteJson(ctx.Response, 200, MiniJson.Stringify(DevBridgeMod.Logs.Query(sinceId, count, level, filter, includeStack), 1024));
                    return;
                }

                if (path.StartsWith("/job/", StringComparison.Ordinal))
                {
                    if (path.EndsWith("/cancel", StringComparison.Ordinal))
                    {
                        string cancelId = path.Substring("/job/".Length, path.Length - "/job/".Length - "/cancel".Length).TrimEnd('/');
                        HttpReply cancelReply = CaptureActions.CancelJob(cancelId);
                        WriteJson(ctx.Response, cancelReply.StatusCode, cancelReply.JsonBody);
                        return;
                    }
                    string jobId = path.Substring("/job/".Length);
                    HttpReply jobReply = CaptureActions.GetJobStatus(jobId);
                    WriteJson(ctx.Response, jobReply.StatusCode, jobReply.JsonBody);
                    return;
                }

                if (path == "/ext")
                {
                    WriteJson(ctx.Response, 200, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = true,
                        ["enabled"] = config.AllowExtensions,
                        ["extensions"] = DevBridgeExtensions.ListRegistered()
                    }));
                    return;
                }

                Dictionary<string, object> body = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                if (ctx.Request.HasEntityBody)
                {
                    byte[] rawBytes = DevBridgeSecurity.ReadBodyCapped(ctx.Request.InputStream, config.MaxBodyBytes, out bool tooLarge);
                    if (tooLarge)
                    {
                        WriteJson(ctx.Response, 413, MiniJson.Stringify(new Dictionary<string, object>
                        {
                            ["ok"] = false,
                            ["error"] = "payload_too_large",
                            ["maxBytes"] = config.MaxBodyBytes
                        }));
                        return;
                    }
                    if (rawBytes != null && rawBytes.Length > 0)
                    {
                        Encoding enc = ctx.Request.ContentEncoding ?? Encoding.UTF8;
                        string rawText = enc.GetString(rawBytes);
                        try
                        {
                            body = MiniJson.ParseObject(rawText);
                        }
                        catch (FormatException fex)
                        {
                            WriteJson(ctx.Response, 400, MiniJson.Stringify(new Dictionary<string, object>
                            {
                                ["ok"] = false,
                                ["error"] = "invalid_json",
                                ["detail"] = fex.Message
                            }));
                            return;
                        }
                    }
                }

                if (stopping)
                {
                    WriteJson(ctx.Response, 503, "{\"ok\":false,\"error\":\"shutting_down\"}");
                    return;
                }

                int currentQueue = Interlocked.Increment(ref queuedCount);
                if (currentQueue > config.MaxQueuedRequests)
                {
                    Interlocked.Decrement(ref queuedCount);
                    WriteJson(ctx.Response, 503, MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = "queue_full",
                        ["maxQueuedRequests"] = config.MaxQueuedRequests
                    }));
                    return;
                }

                using (PendingRequest req = new PendingRequest
                {
                    Method = method,
                    Path = path,
                    Query = query,
                    Body = body
                })
                {
                    queue.Enqueue(req);

                    int timeoutMs = ResolveTimeoutMs(path);
                    if (!req.Done.Wait(timeoutMs))
                    {
                        req.Cancel(504, "main_thread_timeout");
                        WriteJson(ctx.Response, 504, "{\"ok\":false,\"error\":\"main_thread_timeout\"}");
                        return;
                    }

                    HttpReply reply = req.Reply ?? new HttpReply { StatusCode = 500, JsonBody = "{\"ok\":false,\"error\":\"empty_reply\"}" };
                    WriteJson(ctx.Response, reply.StatusCode, reply.JsonBody);
                }
            }
            catch (Exception ex)
            {
                WriteJson(ctx.Response, 500, MiniJson.Stringify(new Dictionary<string, object>
                {
                    ["ok"] = false,
                    ["error"] = ex.Message
                }));
            }
        }

        private static int ResolveTimeoutMs(string path)
        {
            if (path == "/sequence" || path == "/bench") return 60000;
            if (path == "/capture") return 25000;
            if (path == "/xml/reload" || path == "/wait") return 30000;
            return 15000;
        }

        private static Dictionary<string, string> ParseQuery(string q)
        {
            Dictionary<string, string> dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(q)) return dict;
            string s = q.StartsWith("?") ? q.Substring(1) : q;
            string[] parts = s.Split('&');
            for (int i = 0; i < parts.Length; i++)
            {
                string p = parts[i];
                if (string.IsNullOrEmpty(p)) continue;
                int eq = p.IndexOf('=');
                if (eq >= 0)
                {
                    dict[Uri.UnescapeDataString(p.Substring(0, eq))] = Uri.UnescapeDataString(p.Substring(eq + 1));
                }
                else
                {
                    dict[Uri.UnescapeDataString(p)] = string.Empty;
                }
            }
            return dict;
        }

        private static void WriteJson(HttpListenerResponse resp, int statusCode, string json)
        {
            try
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json ?? "{}");
                resp.StatusCode = statusCode;
                resp.ContentType = "application/json; charset=utf-8";
                resp.Headers["Cache-Control"] = "no-store";
                resp.ContentLength64 = bytes.Length;
                resp.OutputStream.Write(bytes, 0, bytes.Length);
                resp.Close();
            }
            catch
            {
                // Client disconnected or response already closed; ignore safely.
                try { resp.Abort(); } catch { }
            }
        }

        public void Dispose()
        {
            stopping = true;
            try { listener?.Stop(); } catch { }
            try { listener?.Close(); } catch { }
            listener = null;

            while (queue.TryDequeue(out PendingRequest req))
            {
                Interlocked.Decrement(ref queuedCount);
                req.Cancel(503, "shutting_down");
            }
        }
    }
}
