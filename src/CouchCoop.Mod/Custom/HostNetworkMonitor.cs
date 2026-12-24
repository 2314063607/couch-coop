using System.Text.Json;

namespace CouchCoop.Mod.Custom;

// Browser-reported application bytes, not TCP/IP accounting. No gameplay reads or network polling.
internal sealed class HostNetworkMonitor
{
    internal static HostNetworkMonitor Shared { get; } = new();
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Func<long> _clock;
    private long _received, _sent;
    internal HostNetworkMonitor(Func<long>? clock = null) => _clock = clock ?? (() => Environment.TickCount64);

    internal sealed record Row(string Name, double? Rtt, int Samples, int Missed,
        long Received, long Sent, double ReceiveRate, double SendRate, bool Connected, long AgeMs);
    internal sealed record Snapshot(IReadOnlyList<Row> Rows, long Received, long Sent);
    private sealed class Entry
    {
        internal Guid Owner;
        internal string Name = "";
        internal long Received, Sent, Updated;
        internal double ReceiveRate, SendRate;
        internal double? Rtt;
        internal int Samples, Missed;
        internal bool Connected = true;
    }

    internal bool Report(Guid id, string? name, JsonElement report)
    {
        // The name comes from this socket's join, never from an untrusted telemetry name field.
        if (string.IsNullOrWhiteSpace(name) || name.Length > 64 || name.Any(char.IsControl)
            || !report.TryGetProperty("page", out var pageElement) || pageElement.ValueKind != JsonValueKind.String
            || !Guid.TryParseExact(pageElement.GetString(), "N", out var page)
            || !Counter(report, "http", out var http) || !Counter(report, "received", out var received)
            || !Counter(report, "sent", out var sent) || !Counter(report, "samples", out var samples)
            || !Counter(report, "missed", out var missed) || samples > 60 || missed > samples) return false;
        double? rtt = null;
        if (report.TryGetProperty("rtt", out var rttElement) && rttElement.ValueKind != JsonValueKind.Null)
        {
            if (rttElement.ValueKind != JsonValueKind.Number || !rttElement.TryGetDouble(out var value)
                || !double.IsFinite(value) || value < 0 || value >= 10000) return false;
            rtt = value;
        }
        received += http;
        lock (_gate)
        {
            var now = _clock();
            if (!_entries.TryGetValue(page, out var row))
            {
                if (_entries.Count >= 64)
                {
                    var retired = _entries.Where(pair => !pair.Value.Connected)
                        .OrderBy(pair => pair.Value.Updated).Select(pair => (Guid?)pair.Key).FirstOrDefault();
                    if (retired is null) return false;
                    _entries.Remove(retired.Value);
                }
                _entries[page] = row = new Entry { Updated = now };
            }
            else if (now - row.Updated < 2000 || received < row.Received || sent < row.Sent) return false;
            var seconds = (now - row.Updated) / 1000d;
            _received += received - row.Received;
            _sent += sent - row.Sent;
            row.ReceiveRate = seconds > 0 ? (received - row.Received) / seconds : 0;
            row.SendRate = seconds > 0 ? (sent - row.Sent) / seconds : 0;
            row.Received = received; row.Sent = sent; row.Name = name;
            row.Rtt = rtt; row.Samples = (int)samples; row.Missed = (int)missed;
            row.Updated = now; row.Connected = true; row.Owner = id;
        }
        return true;
    }

    internal void Disconnect(Guid id)
    {
        lock (_gate)
        {
            foreach (var row in _entries.Values.Where(row => row.Owner == id))
            {
                row.Connected = false; row.ReceiveRate = row.SendRate = 0;
            }
        }
    }

    internal Snapshot Read()
    {
        lock (_gate)
        {
            var now = _clock();
            return new(_entries.Values.OrderByDescending(row => row.Connected).ThenBy(row => row.Name)
                .Select(row => new Row(row.Name, now - row.Updated < 15000 && row.Connected ? row.Rtt : null,
                    row.Samples, row.Missed, row.Received, row.Sent,
                    now - row.Updated < 15000 && row.Connected ? row.ReceiveRate : 0,
                    now - row.Updated < 15000 && row.Connected ? row.SendRate : 0,
                    row.Connected, Math.Max(0, now - row.Updated))).ToArray(), _received, _sent);
        }
    }

    // Application ping-probe timeout share, not TCP/IP packet loss. Pure projection for headless tests.
    internal static IReadOnlyList<string> FormatPlayerLines(IEnumerable<Row> rows) => rows
        .Where(row => row.Connected)
        .GroupBy(row => row.Name, StringComparer.Ordinal)
        .Select(group => group.OrderBy(row => row.AgeMs).First())
        .OrderBy(row => row.Name, StringComparer.Ordinal)
        .Select(row =>
        {
            var rtt = row.Rtt is { } ms ? $"{ms:F0} ms" : "--";
            var loss = row.Samples > 0 ? row.Missed * 100.0 / row.Samples : 0;
            return $"{row.Name}   {rtt}   {loss:F0}%";
        })
        .ToArray();

    private static bool Counter(JsonElement source, string name, out long value)
    {
        value = 0;
        return source.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out value) && value >= 0 && value <= 9007199254740991;
    }
}
