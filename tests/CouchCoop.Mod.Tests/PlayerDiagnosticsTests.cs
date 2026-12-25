using System.Diagnostics;
using System.Text.Json;
using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Diagnostics;

namespace CouchCoop.Mod.Tests;

public static class PlayerDiagnosticsTests
{
    private const string OutputDirEnvVar = "COUCHCOOP_PLAYER_DIAGNOSTICS_DIR";
    private const string IntervalEnvVar = "COUCHCOOP_NET_TIMELINE_INTERVAL_MS";
    private static readonly SemaphoreSlim RunGate = new(1, 1);

    public static void Run() => RunAsync().GetAwaiter().GetResult();

    public static async Task RunAsync()
    {
        await RunGate.WaitAsync().ConfigureAwait(false);
        var savedDir = Environment.GetEnvironmentVariable(OutputDirEnvVar);
        var savedInterval = Environment.GetEnvironmentVariable(IntervalEnvVar);
        var root = Path.Combine(Path.GetTempPath(), "couchcoop-player-diagnostics-tests-" + Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(root);
            Environment.SetEnvironmentVariable(IntervalEnvVar, null);

            TestResolveOutputDirectory(root);
            TestJoinFailureIncident(root);
            TestUnknownReasonCodeRenderedVerbatim(root);
            TestRendererStoppedAndAnomalyThrottle(root);
            await TestPeriodicTimelineSamplerAsync(root).ConfigureAwait(false);
            TestInvalidDirectoryNeverThrows(root);

            Console.WriteLine("player diagnostics: directory resolution, incidents, md throttle, timeline sampling and bad-path safety passed");
        }
        finally
        {
            Environment.SetEnvironmentVariable(OutputDirEnvVar, savedDir);
            Environment.SetEnvironmentVariable(IntervalEnvVar, savedInterval);
            PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = null;
            PlayerDiagnosticsLog.ResetForTests();
            TryDeleteDirectory(root);
            RunGate.Release();
        }
    }

    private static void TestResolveOutputDirectory(string root)
    {
        Environment.SetEnvironmentVariable(OutputDirEnvVar, null);
        var resolvedDefault = PlayerDiagnosticsLog.ResolveOutputDirectory();
        var expectedDefault = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SlayTheSpire2", "couch-coop", "player-diagnostics");
        Check(string.Equals(resolvedDefault, expectedDefault, StringComparison.OrdinalIgnoreCase),
            $"default diagnostics dir must be APPDATA\\SlayTheSpire2\\couch-coop\\player-diagnostics, got {resolvedDefault}");
        Check(!resolvedDefault.Contains("couch-coop-3p", StringComparison.OrdinalIgnoreCase),
            "default diagnostics dir must not hardcode a personal checkout folder");
        Check(!resolvedDefault.StartsWith("D:", StringComparison.OrdinalIgnoreCase),
            "default diagnostics dir must not hardcode a personal drive path");

        var custom = Path.Combine(root, "env-dir");
        Environment.SetEnvironmentVariable(OutputDirEnvVar, custom);
        Check(string.Equals(PlayerDiagnosticsLog.ResolveOutputDirectory(), custom, StringComparison.Ordinal),
            "environment variable must override default diagnostics dir");
        PlayerDiagnosticsLog.ResetForTests();
        Check(string.Equals(PlayerDiagnosticsLog.OutputDirectory, custom, StringComparison.Ordinal),
            "OutputDirectory must reflect reset state resolved from environment");
    }

    private static void TestJoinFailureIncident(string root)
    {
        var dir = Path.Combine(root, "join-failure");
        Environment.SetEnvironmentVariable(OutputDirEnvVar, dir);
        PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = null;
        PlayerDiagnosticsLog.ResetForTests();
        Check(string.Equals(PlayerDiagnosticsLog.OutputDirectory, dir, StringComparison.Ordinal), "test dir active");

        PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = () => BuildFakeSnapshot(88, 1);
        PlayerDiagnosticsLog.RecordJoinFailure(
            "测试玩家小明",
            "seat-port-taken",
            "Observed: assigned port 13357; owner: other-program (pid 4242).",
            new Dictionary<string, object?> { ["targetNetId"] = 1002, ["attemptStage"] = "LoadingView" });
        PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));

        var incidentLines = ReadNonEmptyLines(dir, "incidents-*.jsonl");
        Check(incidentLines.Count == 1, $"expected 1 incident jsonl line, got {incidentLines.Count}");
        using (var doc = JsonDocument.Parse(incidentLines[0]))
        {
            var rootEl = doc.RootElement;
            Check(rootEl.GetProperty("kind").GetString() == "incident", "incident kind field");
            Check(rootEl.GetProperty("category").GetString() == "join_failed", "incident category field");
            Check(rootEl.GetProperty("severity").GetString() == "error", "incident severity field");
            Check(rootEl.GetProperty("role").GetString() is "host" or "seat", "incident role field");
            Check(rootEl.GetProperty("ts").GetString() is { Length: > 20 }, "incident local timestamp");
            Check(rootEl.GetProperty("utc").GetString()!.EndsWith("Z", StringComparison.Ordinal), "incident utc timestamp");
            Check(rootEl.GetProperty("fields").GetProperty("playerName").GetString() == "测试玩家小明", "player name in fields");
            Check(rootEl.GetProperty("fields").GetProperty("reasonCode").GetString() == "seat-port-taken", "reason code in fields");
            var recentNet = rootEl.GetProperty("recentNet");
            Check(recentNet.ValueKind == JsonValueKind.Array && recentNet.GetArrayLength() >= 1, "recentNet array present");
            Check(recentNet[0].TryGetProperty("maxRttMs", out var rtt) && rtt.ValueKind == JsonValueKind.Number && Math.Abs(rtt.GetDouble() - 88) < 0.01,
                "recentNet carries ring sample maxRttMs");
        }

        foreach (var file in Directory.GetFiles(dir, "*.jsonl"))
        {
            var prefixBytes = File.ReadAllBytes(file).Take(3).ToArray();
            Check(!(prefixBytes.Length == 3 && prefixBytes[0] == 0xEF && prefixBytes[1] == 0xBB && prefixBytes[2] == 0xBF),
                "JSONL files must be UTF-8 without BOM");
        }

        var mdFiles = Directory.GetFiles(dir, "incident-*-join_failed.md");
        Check(mdFiles.Length == 1, $"expected 1 join_failed markdown report, got {mdFiles.Length}");
        var markdown = File.ReadAllText(mdFiles[0]);
        Check(markdown.Contains("测试玩家小明", StringComparison.Ordinal), "markdown includes player name");
        Check(markdown.Contains("seat-port-taken", StringComparison.Ordinal), "markdown includes reason code");
        Check(markdown.Contains("端口", StringComparison.Ordinal), "markdown includes Chinese reason explanation");
        Check(markdown.Contains("事发前后网络状态时间线", StringComparison.Ordinal), "markdown includes network section title");
        Check(markdown.Contains("| 时间 | 在线浏览器数 | 最大RTT(ms) | 丢包/未应答 | 下行 KiB/s | 上行 KiB/s |", StringComparison.Ordinal),
            "markdown includes network history table header");

        // Throttling is per category; join_failed twice inside 30s still records 2 JSONL rows but only 1 .md file.
        PlayerDiagnosticsLog.RecordJoinFailure("测试玩家小明", "join-failed", "second failure within throttle window");
        PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));
        Check(ReadNonEmptyLines(dir, "incidents-*.jsonl").Count == 2, "throttled incident still written to JSONL");
        Check(Directory.GetFiles(dir, "incident-*-join_failed.md").Length == 1, "join_failed markdown throttled to 1 within 30s");
        PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = null;
    }

    private static void TestUnknownReasonCodeRenderedVerbatim(string root)
    {
        var dir = Path.Combine(root, "unknown-code");
        Environment.SetEnvironmentVariable(OutputDirEnvVar, dir);
        PlayerDiagnosticsLog.ResetForTests();
        PlayerDiagnosticsLog.RecordJoinFailure("未来版本玩家", "vendor-limit-17", null);
        PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));

        var mdFiles = Directory.GetFiles(dir, "incident-*-join_failed.md");
        Check(mdFiles.Length == 1, "unknown code still writes markdown report");
        var markdown = File.ReadAllText(mdFiles[0]);
        Check(markdown.Contains("vendor-limit-17", StringComparison.Ordinal), "unknown code shown verbatim");
        Check(markdown.Contains("未在已知映射表", StringComparison.Ordinal), "unknown code labelled honestly");
    }

    private static void TestRendererStoppedAndAnomalyThrottle(string root)
    {
        var dir = Path.Combine(root, "renderer-throttle");
        Environment.SetEnvironmentVariable(OutputDirEnvVar, null);
        PlayerDiagnosticsLog.ResetForTests(dir);
        Check(string.Equals(PlayerDiagnosticsLog.OutputDirectory, dir, StringComparison.Ordinal), "explicit reset override dir");

        for (var i = 0; i < 6; i++)
        {
            PlayerDiagnosticsLog.RecordRendererStopped("render-stream", "failed", i % 2 == 0 ? "no-capture" : "presentation-unavailable");
        }
        for (var i = 0; i < 4; i++)
        {
            PlayerDiagnosticsLog.RecordNetworkAnomaly($"测试 RTT 尖峰 #{i}", $"rtt={200 + i}ms");
        }
        PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));

        var lines = ReadNonEmptyLines(dir, "incidents-*.jsonl");
        var rendererCount = 0;
        var anomalyCount = 0;
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            var category = doc.RootElement.GetProperty("category").GetString();
            if (category == "renderer_stopped") rendererCount++;
            if (category == "network_anomaly") anomalyCount++;
            Check(doc.RootElement.TryGetProperty("recentNet", out var recent) && recent.ValueKind == JsonValueKind.Array,
                "every incident carries recentNet");
        }
        Check(rendererCount == 6, $"all renderer_stopped events recorded in JSONL, got {rendererCount}");
        Check(anomalyCount == 4, $"all network_anomaly events recorded in JSONL, got {anomalyCount}");
        Check(Directory.GetFiles(dir, "incident-*-renderer_stopped.md").Length == 1,
            "renderer_stopped .md files throttled to 1 within 30s");
        Check(Directory.GetFiles(dir, "incident-*-network_anomaly.md").Length == 1,
            "network_anomaly .md files throttled to 1 within 30s");

        var rendererMd = File.ReadAllText(Directory.GetFiles(dir, "incident-*-renderer_stopped.md")[0]);
        Check(rendererMd.Contains("新渲染器", StringComparison.Ordinal), "renderer report is in Chinese");
    }

    private static async Task TestPeriodicTimelineSamplerAsync(string root)
    {
        var dir = Path.Combine(root, "timeline-samples");
        Environment.SetEnvironmentVariable(OutputDirEnvVar, null);
        var tick = 0;
        PlayerDiagnosticsLog.ResetForTests(dir);
        PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = () =>
        {
            var current = Interlocked.Increment(ref tick);
            return BuildFakeSnapshot(50 + current, current % 3);
        };
        PlayerDiagnosticsLog.ConfigureForTests(dir, TimeSpan.FromMilliseconds(50));

        try
        {
            await Task.Delay(450).ConfigureAwait(false);
            PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));

            var timelineLines = ReadNonEmptyLines(dir, "timeline-*.jsonl");
            Check(timelineLines.Count >= 3, $"expected several periodic timeline samples, got {timelineLines.Count}");
            using (var last = JsonDocument.Parse(timelineLines[^1]))
            {
                var rootEl = last.RootElement;
                Check(rootEl.GetProperty("kind").GetString() == "sample", "timeline kind is sample");
                Check(rootEl.TryGetProperty("hostWorkingSetMb", out _), "timeline has hostWorkingSetMb");
                Check(rootEl.TryGetProperty("gcMemMb", out _), "timeline has gcMemMb");
                var net = rootEl.GetProperty("net");
                Check(net.GetProperty("connectedBrowsers").GetInt32() == 2, "connectedBrowsers aggregates connected rows");
                Check(net.GetProperty("maxRttMs").ValueKind == JsonValueKind.Number, "maxRttMs present in net");
                Check(net.GetProperty("rxKbps").GetDouble() > 0 && net.GetProperty("txKbps").GetDouble() > 0, "rxKbps/txKbps populated");
                Check(net.GetProperty("missedTotal").ValueKind == JsonValueKind.Number, "missedTotal present");
                var rows = net.GetProperty("rows");
                Check(rows.ValueKind == JsonValueKind.Array && rows.GetArrayLength() == 3, "per-device rows array present");
                Check(rows[0].TryGetProperty("receiveRateKbps", out _) && rows[0].TryGetProperty("sendRateKbps", out _)
                    && rows[0].TryGetProperty("rtt", out _) && rows[0].TryGetProperty("missed", out _),
                    "row contains RTT/rate/missed fields");
                if (Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_CLIENT") != "1")
                {
                    Check(net.TryGetProperty("stages", out var stages) && stages.ValueKind == JsonValueKind.Object,
                        "stages dictionary attached when host registry readable");
                }
            }

            PlayerDiagnosticsLog.RecordNetworkAnomaly("采样后事故携带最近网络", "context check");
            PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));
            var incidentLines = ReadNonEmptyLines(dir, "incidents-*.jsonl");
            Check(incidentLines.Count == 1, "one incident written after sampling");
            using var incidentDoc = JsonDocument.Parse(incidentLines[0]);
            var recent = incidentDoc.RootElement.GetProperty("recentNet");
            Check(recent.GetArrayLength() >= 2, "incident recentNet includes multiple periodic ring samples");
            Check(recent[0].GetProperty("maxRttMs").ValueKind == JsonValueKind.Number, "recentNet maxRttMs from fake snapshot");
        }
        finally
        {
            PlayerDiagnosticsLog.NetworkSnapshotProviderForTests = null;
            PlayerDiagnosticsLog.ResetForTests();
        }
    }

    private static void TestInvalidDirectoryNeverThrows(string root)
    {
        var blockerFile = Path.Combine(root, "i-am-a-regular-file");
        File.WriteAllText(blockerFile, "not a directory");

        foreach (var badDir in new[] { blockerFile, Path.Combine(blockerFile, "nested-child") })
        {
            PlayerDiagnosticsLog.ResetForTests(badDir);
            var sw = Stopwatch.StartNew();
            // All of these must swallow directory/write failures and only throttle internal warnings.
            PlayerDiagnosticsLog.RecordEvent("join_failed", "error", "bad path test", "detail",
                new Dictionary<string, object?> { ["nan"] = double.NaN, ["obj"] = new object(), ["when"] = DateTimeOffset.UtcNow });
            PlayerDiagnosticsLog.RecordJoinFailure("路径异常玩家", "unknown-code", "detail");
            PlayerDiagnosticsLog.RecordRendererStopped("render-stream", "failed", "no-capture");
            PlayerDiagnosticsLog.RecordNetworkAnomaly("bad path anomaly");
            PlayerDiagnosticsLog.FlushForTests(TimeSpan.FromSeconds(5));
            sw.Stop();
            Check(sw.Elapsed < TimeSpan.FromSeconds(15), $"bad path FlushForTests must be bounded, took {sw.Elapsed}");
            Check(!Directory.Exists(badDir), "recorder must not turn a regular file into a directory");
        }
        PlayerDiagnosticsLog.ResetForTests();
    }

    private static HostNetworkMonitor.Snapshot BuildFakeSnapshot(double rtt, int missed)
    {
        var rows = new List<HostNetworkMonitor.Row>
        {
            new("手机甲", rtt, 20, missed, 1024 * 100L, 1024 * 50L, 4096.0, 2048.0, true, 120),
            new("平板乙", rtt / 2, 20, 0, 1024 * 200L, 1024 * 80L, 8192.0, 4096.0, true, 200),
            new("已断开丙", null, 0, 0, 0L, 0L, 0.0, 0.0, false, 30_000),
        };
        return new HostNetworkMonitor.Snapshot(rows, 409600, 204800);
    }

    private static List<string> ReadNonEmptyLines(string dir, string pattern)
    {
        var result = new List<string>();
        foreach (var file in Directory.GetFiles(dir, pattern))
        {
            foreach (var line in File.ReadAllLines(file))
            {
                if (!string.IsNullOrWhiteSpace(line)) result.Add(line);
            }
        }
        return result;
    }

    private static void TryDeleteDirectory(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (!Directory.Exists(path)) return;
                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("PlayerDiagnosticsTests failed: " + message);
    }
}
