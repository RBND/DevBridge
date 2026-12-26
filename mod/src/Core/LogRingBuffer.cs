using System;
using System.Collections.Generic;

namespace DevBridge.Core
{
    public sealed class LogEntry
    {
        public long Id;
        public string Timestamp;
        public string Level;
        public string Message;
        public string StackTrace;

        public Dictionary<string, object> ToDictionary(bool includeStack)
        {
            Dictionary<string, object> d = new Dictionary<string, object>
            {
                ["id"] = Id,
                ["ts"] = Timestamp ?? string.Empty,
                ["level"] = Level ?? string.Empty,
                ["message"] = Message ?? string.Empty
            };
            if (includeStack && !string.IsNullOrEmpty(StackTrace))
            {
                d["stack"] = StackTrace;
            }
            return d;
        }
    }

    /// <summary>
    /// Fixed-size thread-safe ring buffer for Unity log entries with monotonic sequence IDs.
    /// </summary>
    public sealed class LogRingBuffer
    {
        private readonly object gate = new object();
        private readonly LogEntry[] buffer;
        private int head;
        private int count;
        private long nextId = 1;
        private LogEntry lastException;

        public int Capacity => buffer.Length;

        public LogRingBuffer(int capacity)
        {
            if (capacity < 16) capacity = 16;
            buffer = new LogEntry[capacity];
        }

        public long Add(string level, string message, string stackTrace, DateTime? timestampUtc = null)
        {
            DateTime ts = timestampUtc ?? DateTime.Now;
            LogEntry entry = new LogEntry
            {
                Timestamp = ts.ToString("yyyy-MM-ddTHH:mm:ss.fff"),
                Level = level ?? "Log",
                Message = message ?? string.Empty,
                StackTrace = stackTrace ?? string.Empty
            };

            lock (gate)
            {
                entry.Id = nextId++;
                buffer[head] = entry;
                head = (head + 1) % buffer.Length;
                if (count < buffer.Length) count++;

                if (string.Equals(entry.Level, "Exception", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.Level, "Error", StringComparison.OrdinalIgnoreCase))
                {
                    lastException = entry;
                }
                return entry.Id;
            }
        }

        public Dictionary<string, object> Query(
            long sinceId,
            int maxCount,
            string levelFilter,
            string textFilter,
            bool includeStack)
        {
            if (maxCount <= 0) maxCount = 50;
            if (maxCount > buffer.Length) maxCount = buffer.Length;

            List<object> items = new List<object>();
            long latestId;
            long oldestId;
            bool truncated;
            LogEntry lastErrCopy;

            lock (gate)
            {
                latestId = nextId - 1;
                int start = (head - count + buffer.Length) % buffer.Length;
                oldestId = count > 0 ? buffer[start].Id : nextId;
                lastErrCopy = lastException;

                bool hasLevel = !string.IsNullOrEmpty(levelFilter);
                bool hasText = !string.IsNullOrEmpty(textFilter);
                List<LogEntry> matches = new List<LogEntry>();

                for (int i = 0; i < count; i++)
                {
                    LogEntry e = buffer[(start + i) % buffer.Length];
                    if (e == null || e.Id <= sinceId) continue;
                    if (hasLevel && !string.Equals(e.Level, levelFilter, StringComparison.OrdinalIgnoreCase)) continue;
                    if (hasText && e.Message.IndexOf(textFilter, StringComparison.OrdinalIgnoreCase) < 0
                        && (!includeStack || e.StackTrace.IndexOf(textFilter, StringComparison.OrdinalIgnoreCase) < 0))
                    {
                        continue;
                    }
                    matches.Add(e);
                }

                truncated = matches.Count > maxCount;
                int from = truncated ? matches.Count - maxCount : 0;
                for (int i = from; i < matches.Count; i++)
                {
                    items.Add(matches[i].ToDictionary(includeStack));
                }
            }

            Dictionary<string, object> res = new Dictionary<string, object>
            {
                ["ok"] = true,
                ["latestId"] = latestId,
                ["oldestId"] = oldestId,
                ["droppedBefore"] = sinceId > 0 && sinceId < oldestId - 1,
                ["truncated"] = truncated,
                ["entries"] = items
            };
            if (lastErrCopy != null)
            {
                res["lastException"] = lastErrCopy.ToDictionary(true);
            }
            return res;
        }
    }
}
