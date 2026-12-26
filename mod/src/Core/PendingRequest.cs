using System;
using System.Collections.Generic;
using System.Threading;

namespace DevBridge.Core
{
    public sealed class HttpReply
    {
        public int StatusCode = 200;
        public string JsonBody = "{}";
    }

    /// <summary>
    /// Thread-safe, cancellable work item passed from HTTP threads to Unity's main thread.
    /// Guarantees timed-out or shutdown requests are skipped before executing side effects.
    /// </summary>
    public sealed class PendingRequest : IDisposable
    {
        public string Method;
        public string Path;
        public Dictionary<string, string> Query;
        public Dictionary<string, object> Body;
        public HttpReply Reply;
        public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public volatile bool AsyncHandled;
        public volatile bool Cancelled;
        private int disposed;

        public void Cancel(int statusCode, string errorCode)
        {
            Cancelled = true;
            if (Reply == null)
            {
                Reply = new HttpReply
                {
                    StatusCode = statusCode,
                    JsonBody = MiniJson.Stringify(new Dictionary<string, object>
                    {
                        ["ok"] = false,
                        ["error"] = errorCode
                    })
                };
            }
            TrySignal();
        }

        public void Complete(HttpReply reply)
        {
            Reply = reply;
            TrySignal();
        }

        public void TrySignal()
        {
            if (Volatile.Read(ref disposed) != 0) return;
            try
            {
                Done.Set();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Cancelled = true;
            try
            {
                Done.Dispose();
            }
            catch
            {
            }
        }
    }
}
