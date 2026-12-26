using System;
using System.Collections.Generic;

namespace DevBridge.Core
{
    public sealed class PerfSnapshot
    {
        public int SampleCount;
        public float AvgMs;
        public float AvgFps;
        public float MinMs;
        public float MaxMs;
        public float P50Ms;
        public float P95Ms;
        public float P99Ms;
        public float OnePercentLowFps;
        public float PointOnePercentLowFps;

        public Dictionary<string, object> ToDictionary()
        {
            return new Dictionary<string, object>
            {
                ["samples"] = SampleCount,
                ["avgMs"] = AvgMs,
                ["avgFps"] = AvgFps,
                ["minMs"] = MinMs,
                ["maxMs"] = MaxMs,
                ["p50Ms"] = P50Ms,
                ["p95Ms"] = P95Ms,
                ["p99Ms"] = P99Ms,
                ["onePercentLowFps"] = OnePercentLowFps,
                ["pointOnePercentLowFps"] = PointOnePercentLowFps
            };
        }
    }

    /// <summary>
    /// Zero-allocation circular buffer for frame-time pacing metrics and percentile calculations.
    /// </summary>
    public sealed class PerfRingStats
    {
        private readonly object gate = new object();
        private readonly float[] ring;
        private readonly float[] scratch;
        private int head;
        private int count;

        public int Capacity => ring.Length;

        public PerfRingStats(int capacity = 1200)
        {
            if (capacity < 60) capacity = 60;
            if (capacity > 2400) capacity = 2400;
            ring = new float[capacity];
            scratch = new float[capacity];
        }

        public void RecordFrameMs(float ms)
        {
            if (float.IsNaN(ms) || float.IsInfinity(ms) || ms <= 0f) return;
            lock (gate)
            {
                ring[head] = ms;
                head = (head + 1) % ring.Length;
                if (count < ring.Length) count++;
            }
        }

        public void Clear()
        {
            lock (gate)
            {
                head = 0;
                count = 0;
            }
        }

        public PerfSnapshot ComputeSnapshot(int lastN = 0)
        {
            int n;
            double sum = 0.0;
            lock (gate)
            {
                n = lastN > 0 ? Math.Min(lastN, count) : count;
                if (n <= 0)
                {
                    return new PerfSnapshot();
                }

                int start = (head - n + ring.Length) % ring.Length;
                for (int i = 0; i < n; i++)
                {
                    float v = ring[(start + i) % ring.Length];
                    scratch[i] = v;
                    sum += v;
                }
            }

            Array.Sort(scratch, 0, n);
            float avgMs = (float)(sum / n);
            float avgFps = avgMs > 1e-5f ? 1000f / avgMs : 0f;

            float onePctAvg = TailMeanMs(scratch, n, 0.01);
            float pointOnePctAvg = TailMeanMs(scratch, n, 0.001);

            return new PerfSnapshot
            {
                SampleCount = n,
                AvgMs = avgMs,
                AvgFps = avgFps,
                MinMs = scratch[0],
                MaxMs = scratch[n - 1],
                P50Ms = Percentile(scratch, n, 0.50),
                P95Ms = Percentile(scratch, n, 0.95),
                P99Ms = Percentile(scratch, n, 0.99),
                OnePercentLowFps = onePctAvg > 1e-5f ? 1000f / onePctAvg : 0f,
                PointOnePercentLowFps = pointOnePctAvg > 1e-5f ? 1000f / pointOnePctAvg : 0f
            };
        }

        private static float Percentile(float[] sorted, int n, double p)
        {
            if (n <= 0) return 0f;
            int idx = (int)Math.Ceiling(p * n) - 1;
            if (idx < 0) idx = 0;
            if (idx >= n) idx = n - 1;
            return sorted[idx];
        }

        private static float TailMeanMs(float[] sorted, int n, double fraction)
        {
            int tailCount = Math.Max(1, (int)Math.Ceiling(n * fraction));
            double sum = 0.0;
            for (int i = n - tailCount; i < n; i++)
            {
                sum += sorted[i];
            }
            return (float)(sum / tailCount);
        }
    }
}
