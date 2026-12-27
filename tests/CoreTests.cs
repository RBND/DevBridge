using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using DevBridge.Core;
using Xunit;

namespace DevBridge.Tests
{
    public sealed class MiniJsonTests
    {
        [Theory]
        [InlineData("{a: 1}")]
        [InlineData("{\"a\": 1 garbage}")]
        [InlineData("{\"a\": 1,}")]
        [InlineData("[1, 2,]")]
        [InlineData("[1 2]")]
        [InlineData("{\"a\": 1.2.3}")]
        [InlineData("{\"a\": 01}")]
        [InlineData("{\"a\": 1e}")]
        [InlineData("{\"a\": \"unterminated")]
        [InlineData("[1, 2")]
        [InlineData("123")]
        public void ParseObject_MalformedInputs_ThrowFormatException(string raw)
        {
            Assert.Throws<FormatException>(() => MiniJson.ParseObject(raw));
        }

        [Fact]
        public void Parse_DeepNesting_ThrowsFormatExceptionInsteadOfStackOverflow()
        {
            string deep = new string('[', MiniJson.MaxDepth + 5) + new string(']', MiniJson.MaxDepth + 5);
            Assert.Throws<FormatException>(() => MiniJson.Parse(deep));
        }

        [Fact]
        public void Stringify_CyclicDictionary_ThrowsInvalidOperationException()
        {
            var dict = new Dictionary<string, object>();
            dict["self"] = dict;
            Assert.Throws<InvalidOperationException>(() => MiniJson.Stringify(dict));
        }

        [Fact]
        public void Stringify_CyclicList_ThrowsInvalidOperationException()
        {
            var list = new List<object>();
            list.Add(list);
            Assert.Throws<InvalidOperationException>(() => MiniJson.Stringify(list));
        }

        [Fact]
        public void Stringify_FloatAndDoublePrecision_AndNumericTypes()
        {
            var obj = new Dictionary<string, object>
            {
                ["tiny"] = 1e-5f,
                ["coord"] = -293.31451f,
                ["dbl"] = 1.23456789012345,
                ["u32"] = (uint)42,
                ["u64"] = (ulong)12345678901234567UL,
                ["i16"] = (short)-7,
                ["u8"] = (byte)255,
                ["dec"] = 12.34567m
            };

            string json = MiniJson.Stringify(obj);
            Assert.Contains("\"u32\":42", json);
            Assert.Contains("\"u64\":12345678901234567", json);
            Assert.Contains("\"i16\":-7", json);
            Assert.Contains("\"u8\":255", json);
            Assert.Contains("\"dec\":12.34567", json);

            var parsed = MiniJson.ParseObject(json);
            Assert.True(MiniJson.TryGetDouble(parsed, "tiny", out double tiny));
            Assert.Equal(1e-5, tiny, 9);
            Assert.True(MiniJson.TryGetDouble(parsed, "coord", out double coord));
            Assert.Equal(-293.31451, coord, 5);
            Assert.True(MiniJson.TryGetDouble(parsed, "dbl", out double dbl));
            Assert.Equal(1.23456789012345, dbl, 12);
        }

        [Fact]
        public void GetInt_OutOfRange_ThrowsOverflowException()
        {
            var dict = new Dictionary<string, object> { ["n"] = 9999999999.0 };
            Assert.Throws<OverflowException>(() => MiniJson.GetInt(dict, "n", 0));
        }
    }

    public sealed class SecurityTests
    {
        [Fact]
        public void ValidateRequestHeaders_EnforcesHostOriginSecFetchSiteAndBearerToken()
        {
            string token = DevBridgeSecurity.GenerateSessionToken();
            Assert.True(token.Length >= 40);

            Assert.True(DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", null, null, "Bearer " + token, 18477, token).Allowed);
            Assert.True(DevBridgeSecurity.ValidateRequestHeaders("localhost:18477", null, "none", "Bearer " + token, 18477, token).Allowed);

            Assert.Equal(403, DevBridgeSecurity.ValidateRequestHeaders("evil.com:18477", null, null, "Bearer " + token, 18477, token).StatusCode);
            Assert.Equal(403, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:9999", null, null, "Bearer " + token, 18477, token).StatusCode);
            Assert.Equal(403, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", "https://example.com", null, "Bearer " + token, 18477, token).StatusCode);
            Assert.Equal(403, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", null, "cross-site", "Bearer " + token, 18477, token).StatusCode);
            Assert.Equal(403, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", null, "same-site", "Bearer " + token, 18477, token).StatusCode);

            Assert.Equal(401, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", null, null, null, 18477, token).StatusCode);
            Assert.Equal(401, DevBridgeSecurity.ValidateRequestHeaders("127.0.0.1:18477", null, null, "Bearer wrong", 18477, token).StatusCode);
        }

        [Fact]
        public void IsMethodAllowed_BlocksGetMutationsAndPostReads()
        {
            Assert.False(DevBridgeSecurity.IsMethodAllowed("/quit", "GET", out string reqQuit));
            Assert.Equal("POST", reqQuit);
            Assert.True(DevBridgeSecurity.IsMethodAllowed("/quit", "POST", out _));
            Assert.False(DevBridgeSecurity.IsMethodAllowed("/disconnect", "GET", out _));
            Assert.False(DevBridgeSecurity.IsMethodAllowed("/health", "POST", out string reqHealth));
            Assert.Equal("GET", reqHealth);
            Assert.True(DevBridgeSecurity.IsMethodAllowed("/health", "GET", out _));
            Assert.True(DevBridgeSecurity.IsMethodAllowed("/ext/MyMod/diag", "GET", out _));
            Assert.True(DevBridgeSecurity.IsMethodAllowed("/ext/MyMod/diag", "POST", out _));
        }

        [Fact]
        public void TryResolveOutputPath_BlocksTraversalOutsideSandboxAndPrefixSpoofing()
        {
            string sandbox = Path.Combine(Path.GetTempPath(), "devbridge_test_sandbox");
            Assert.True(DevBridgeSecurity.TryResolveOutputPath("shot.png", sandbox, false, out string okPath, out _));
            Assert.StartsWith(Path.GetFullPath(sandbox), okPath);

            Assert.False(DevBridgeSecurity.TryResolveOutputPath("../outside.png", sandbox, false, out _, out string errTrav));
            Assert.Equal("path_traversal_blocked", errTrav);

            string outsideSibling = sandbox + "_evil" + Path.DirectorySeparatorChar + "x.png";
            Assert.False(DevBridgeSecurity.TryResolveOutputPath(outsideSibling, sandbox, false, out _, out string errOut));
            Assert.Equal("path_outside_sandbox", errOut);

            Assert.True(DevBridgeSecurity.TryResolveOutputPath(outsideSibling, sandbox, true, out string arbPath, out _));
            Assert.Equal(Path.GetFullPath(outsideSibling), arbPath);
        }

        [Fact]
        public void ReadBodyCapped_RejectsOversizedStream()
        {
            byte[] small = Encoding.UTF8.GetBytes("{\"ok\":true}");
            using (var ms = new MemoryStream(small))
            {
                byte[] res = DevBridgeSecurity.ReadBodyCapped(ms, 64, out bool tooLarge);
                Assert.False(tooLarge);
                Assert.Equal(small.Length, res.Length);
            }

            byte[] big = new byte[2048];
            using (var ms = new MemoryStream(big))
            {
                byte[] res = DevBridgeSecurity.ReadBodyCapped(ms, 1024, out bool tooLarge);
                Assert.True(tooLarge);
                Assert.Null(res);
            }
        }
    }

    public sealed class CoreUtilityTests
    {
        [Fact]
        public void LogRingBuffer_TracksSequenceIdsFiltersAndLastException()
        {
            var ring = new LogRingBuffer(20);
            for (int i = 0; i < 25; i++)
            {
                ring.Add(i == 22 ? "Exception" : "Log", "msg " + i, i == 22 ? "at Foo.Bar()" : string.Empty);
            }

            var res = ring.Query(sinceId: 1, maxCount: 50, levelFilter: "", textFilter: "", includeStack: true);
            Assert.True((bool)res["droppedBefore"]);
            Assert.Equal(25L, (long)res["latestId"]);
            var lastEx = Assert.IsType<Dictionary<string, object>>(res["lastException"]);
            Assert.Equal("msg 22", lastEx["message"]);
            Assert.Equal("at Foo.Bar()", lastEx["stack"]);

            var filtered = ring.Query(sinceId: 20, maxCount: 10, levelFilter: "Exception", textFilter: "", includeStack: true);
            var entries = Assert.IsType<List<object>>(filtered["entries"]);
            Assert.Single(entries);
        }

        [Fact]
        public void PendingRequest_CancelSetsFlagsAndAllowsSafeDispose()
        {
            var req = new PendingRequest { Path = "/cmd", Method = "POST" };
            req.Cancel(504, "main_thread_timeout");
            Assert.True(req.Cancelled);
            Assert.True(req.Done.IsSet);
            Assert.Equal(504, req.Reply.StatusCode);
            req.Dispose();
            req.TrySignal(); // must not throw after dispose
        }

        [Fact]
        public void SequenceExecutor_RunsCleanupEvenWhenStepThrows()
        {
            var ran = new List<string>();
            var results = SequenceExecutor.RunWithCleanup(
                new[] { "step0", "boom", "step2" },
                (step, idx) =>
                {
                    ran.Add(step);
                    if (step == "boom") throw new InvalidOperationException("forced failure");
                },
                new[] { "restore off" },
                cmd => ran.Add("cleanup:" + cmd),
                stopOnError: true,
                out List<string> cleanupErrors,
                out bool hadError);

            Assert.True(hadError);
            Assert.Empty(cleanupErrors);
            Assert.Equal(2, results.Count);
            Assert.Contains("cleanup:restore off", ran);
            Assert.DoesNotContain("step2", ran);
        }

        [Fact]
        public void PerfRingStats_ComputesPercentilesAndLows()
        {
            var perf = new PerfRingStats(200);
            for (int i = 1; i <= 100; i++)
            {
                perf.RecordFrameMs(i);
            }
            var snap = perf.ComputeSnapshot(100);
            Assert.Equal(100, snap.SampleCount);
            Assert.Equal(50.5f, snap.AvgMs, 2);
            Assert.Equal(1f, snap.MinMs, 2);
            Assert.Equal(100f, snap.MaxMs, 2);
            Assert.Equal(50f, snap.P50Ms, 2);
            Assert.Equal(95f, snap.P95Ms, 2);
            Assert.Equal(99f, snap.P99Ms, 2);
            Assert.Equal(10f, snap.OnePercentLowFps, 2);
            Assert.Equal(10f, snap.PointOnePercentLowFps, 2);
        }

        [Fact]
        public void RoiStats_ComputesAccurateRgbAndThresholdPercentages()
        {
            // 2x2 RGBA32 bottom-up: row0 (bottom) = [0,0,0,255], [255,255,255,255]; row1 (top) = [10,20,30,255], [2,2,2,255]
            byte[] buf =
            {
                0, 0, 0, 255,      255, 255, 255, 255,
                10, 20, 30, 255,   2, 2, 2, 255
            };
            var full = RoiStats.Compute(buf, 2, 2, 4, 0, 0, 2, 2, topDown: false, nearBlackThreshold: 5, clippedThreshold: 254);
            Assert.Equal(4, full.PixelCount);
            Assert.Equal(25f, full.PctBlack, 2);
            Assert.Equal(50f, full.PctNearBlack, 2);
            Assert.Equal(25f, full.PctClipped, 2);
            Assert.Equal((byte)0, full.MinR);
            Assert.Equal((byte)255, full.MaxR);

            var topLeft = RoiStats.Compute(buf, 2, 2, 4, 0, 0, 1, 1, topDown: false);
            Assert.Equal(10f, topLeft.MeanR, 2);
            Assert.Equal(20f, topLeft.MeanG, 2);
            Assert.Equal(30f, topLeft.MeanB, 2);
        }

        [Fact]
        public void DevBridgeConfig_AppliesEnvAndClamps()
        {
            var cfg = new DevBridgeConfig();
            cfg.ApplyDictionary(new Dictionary<string, object>
            {
                ["enabled"] = true,
                ["port"] = 18480,
                ["allowArbitraryPaths"] = false,
                ["maxBodyBytes"] = 50,
                ["logRingSize"] = 999999
            });
            cfg.ApplyEnvOverrides(k => k == "DEVBRIDGE_PORT" ? "18499" : null);
            cfg.Clamp();

            Assert.Equal(18499, cfg.Port);
            Assert.Equal(1024, cfg.MaxBodyBytes);
            Assert.Equal(50000, cfg.LogRingSize);
            Assert.False(cfg.AllowArbitraryPaths);
        }

        private static bool TryLoadText(string json, out DevBridgeConfig cfg, out string error)
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, json);
                return DevBridgeConfig.TryLoad(path, out cfg, out error, _ => null);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [InlineData("{\"allowConsole\": false,}")]
        [InlineData("{\"allowConsole\": false, \"captureDir\": \"D:\\shots\"}")]
        [InlineData("{\"allowConsole\": 0}")]
        [InlineData("{\"allowConsole\": \"no\"}")]
        [InlineData("{\"allowConsole\": null}")]
        [InlineData("not json")]
        [InlineData("")]
        [InlineData("null")]
        [InlineData("[]")]
        public void DevBridgeConfig_InvalidFile_FailsInsteadOfUsingDefaults(string json)
        {
            Assert.False(TryLoadText(json, out DevBridgeConfig cfg, out string error));
            Assert.Null(cfg);
            Assert.False(string.IsNullOrEmpty(error));
        }

        [Fact]
        public void DevBridgeConfig_ValidOrMissingFile_Loads()
        {
            Assert.True(TryLoadText("{\"enabled\": false, \"allowConsole\": \"False\"}", out DevBridgeConfig cfg, out _));
            Assert.False(cfg.Enabled);
            Assert.False(cfg.AllowConsole);
            Assert.True(cfg.AllowInput);
            Assert.True(DevBridgeConfig.TryLoad("does-not-exist.json", out DevBridgeConfig defaults, out _, _ => null));
            Assert.True(defaults.Enabled);
        }

        [Fact]
        public void AllowInputFalse_BlocksEveryWayToActOnThePlayerOrUi()
        {
            var cfg = new DevBridgeConfig { AllowInput = false };
            foreach (string path in new[] { "/input/action", "/ui/click", "/ui/input", "/ui/open", "/ui/close", "/teleport", "/look", "/move", "/player/buff" })
            {
                Assert.False(DevBridgeSecurity.IsActionPermitted(cfg, path, "POST", out string code), path);
                Assert.Equal("input_disabled", code);
            }
            Assert.True(DevBridgeSecurity.IsActionPermitted(cfg, "/cmd", "POST", out _));
            Assert.True(DevBridgeSecurity.IsActionPermitted(cfg, "/ui", "GET", out _));
            Assert.True(DevBridgeSecurity.IsActionPermitted(new DevBridgeConfig(), "/teleport", "POST", out _));
        }

        [Fact]
        public void ReadOnly_AllowsReadsAndMeasurementsOnly()
        {
            Assert.True(TryLoadText("{\"readOnly\": true, \"allowConsole\": true}", out DevBridgeConfig cfg, out _));
            Assert.False(cfg.AllowConsole);
            Assert.False(cfg.AllowConnect);
            Assert.False(cfg.AllowXmlReload);
            foreach (string path in new[] { "/cmd", "/quit", "/disconnect", "/continue", "/spawn", "/connect", "/xml/reload", "/teleport", "/ext/a/b", "/added/later" })
            {
                Assert.False(DevBridgeSecurity.IsActionPermitted(cfg, path, "POST", out string code), path);
                Assert.Equal("read_only", code);
            }
            foreach (string path in new[] { "/capture", "/sequence", "/wait", "/bench", "/job/abc/cancel" })
            {
                Assert.True(DevBridgeSecurity.IsActionPermitted(cfg, path, "POST", out _), path);
            }
            Assert.True(DevBridgeSecurity.IsActionPermitted(cfg, "/ext/a/b", "GET", out _));
        }

        [Fact]
        public void QueryArgs_ParseTheSameInEveryCulture()
        {
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            try
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                var q = new Dictionary<string, string> { ["a"] = "64.5", ["b"] = "-10.5", ["c"] = "7", ["d"] = "x", ["e"] = "1e99" };
                Assert.True(QueryArgs.TryGetDouble(q, "a", out double a));
                Assert.Equal(64.5, a);
                Assert.True(QueryArgs.TryGetBlockCoord(q, "b", out int b));
                Assert.Equal(-11, b);
                Assert.True(QueryArgs.TryGetBlockCoord(q, "c", out int c));
                Assert.Equal(7, c);
                Assert.False(QueryArgs.TryGetBlockCoord(q, "d", out _));
                Assert.False(QueryArgs.TryGetBlockCoord(q, "e", out _));
                Assert.False(QueryArgs.TryGetBlockCoord(q, "missing", out _));
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }
    }
}
