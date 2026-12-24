using System.Text.Json;
using CouchCoop.Mod.Custom;

namespace CouchCoop.Mod.Tests;

internal static class HostNetworkMonitorTests
{
    internal static void Run()
    {
        long clock = 1000;
        var monitor = new HostNetworkMonitor(() => clock);
        var connection = Guid.NewGuid();
        var page = Guid.NewGuid().ToString("N");
        JsonElement Report(long http = 100, long received = 200, long sent = 50, int samples = 2, int missed = 0,
            double? rtt = 42, string? pageId = null) => JsonSerializer.SerializeToElement(new
            { page = pageId ?? page, http, received, sent, samples, missed, rtt });
        Check(!monitor.Report(connection, null, Report()), "unjoined viewers must not create player rows");
        Check(monitor.Report(connection, "玩家甲", Report()), "first report");
        var first = monitor.Read();
        Check(first.Received == 300 && first.Sent == 50 && first.Rows.Single().ReceiveRate == 0, "initial accounting");
        Check(!monitor.Report(connection, "玩家甲", Report()), "rate limited");
        clock += 5000;
        Check(!monitor.Report(connection, "玩家甲", Report(samples: 1, missed: 2)), "invalid probe counts");
        Check(!monitor.Report(connection, "玩家甲", Report(rtt: 10000)), "expired RTT rejected");
        Check(!monitor.Report(connection, "玩家甲", Report(http: -1)), "negative counter rejected");
        Check(monitor.Report(connection, "玩家甲", Report(http: 200, received: 600, sent: 100, missed: 1)), "next report");
        var next = monitor.Read();
        Check(next.Received == 800 && next.Sent == 100 && next.Rows[0].ReceiveRate == 100, "delta rates and totals");
        Check(next.Rows[0].Missed == 1 && next.Rows[0].Samples == 2 && next.Rows[0].Rtt == 42, "probe data");
        clock += 5000;
        Check(!monitor.Report(connection, "玩家甲", Report()), "counter rollback rejected");
        var replacement = Guid.NewGuid();
        Check(monitor.Report(replacement, "新昵称", Report(http: 200, received: 600, sent: 100)), "socket reconnect");
        monitor.Disconnect(connection);
        Check(monitor.Read().Rows.Single().Connected && monitor.Read().Received == 800, "old socket cannot retire new owner or double count");
        clock += 15000;
        Check(monitor.Read().Rows[0].Rtt is null && monitor.Read().Rows[0].ReceiveRate == 0, "stale data not presented as live");
        monitor.Disconnect(replacement);
        Check(!monitor.Read().Rows.Single().Connected && monitor.Read().Received == 800, "disconnect retains totals");
        for (var i = 0; i < 70; i++)
        {
            clock += 5000;
            var id = Guid.NewGuid();
            Check(monitor.Report(id, "浏览器", Report(pageId: Guid.NewGuid().ToString("N"))), "bounded retired rows reusable");
            monitor.Disconnect(id);
        }
        Check(monitor.Read().Rows.Count == 64 && monitor.Read().Received == 800 + 70 * 300, "bounded memory preserves grand total");
        Console.WriteLine("host network monitor: accounting, reconnect, validation, staleness and capacity passed");

        HostNetworkMonitor.Row Row(string name, double? rtt = 42, int samples = 10, int missed = 1, bool connected = true, long ageMs = 100)
            => new(name, rtt, samples, missed, 0, 0, 0, 0, connected, ageMs);
        Check(HostNetworkMonitor.FormatPlayerLines([]).Count == 0, "no players yields no rows");
        var lines = HostNetworkMonitor.FormatPlayerLines(
        [
            Row("乙", rtt: null, samples: 0, missed: 0),
            Row("甲", rtt: 42.4, samples: 20, missed: 1),
            Row("甲", rtt: 999, samples: 10, missed: 9, connected: false),
            Row("已断开", connected: false),
        ]);
        Check(lines.Count == 2 && lines[0] == "乙   --   0%" && lines[1] == "甲   42 ms   5%",
            "connected-only projection formats rtt and loss percent");
        var deduped = HostNetworkMonitor.FormatPlayerLines(
        [
            Row("同名", rtt: 30, ageMs: 5000),
            Row("同名", rtt: 88, ageMs: 200),
        ]);
        Check(deduped.Count == 1 && deduped[0] == "同名   88 ms   10%", "duplicate names keep most recent row");
        Console.WriteLine("host network overlay projection: filtering, dedup and formatting passed");
    }

    private static void Check(bool value, string detail)
    {
        if (!value) throw new Exception("Host network monitor: " + detail);
    }
}
