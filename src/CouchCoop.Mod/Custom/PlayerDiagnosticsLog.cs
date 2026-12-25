using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Custom;

/// <summary>
/// Player-facing diagnostics recorder: JSONL timelines/incidents plus human-readable Chinese incident reports.
/// Producers only enqueue in memory; all file I/O and retention cleanup run on a single background worker thread.
/// The only timer is the host network timeline sampler (in-memory monitor/registry reads only, never game state).
/// </summary>
public static class PlayerDiagnosticsLog
{
    private const string OutputDirEnvVar = "COUCHCOOP_PLAYER_DIAGNOSTICS_DIR";
    private const string IntervalEnvVar = "COUCHCOOP_NET_TIMELINE_INTERVAL_MS";
    private const int RingCapacity = 120;
    private const int RecentContextCount = 30;
    private const int QueueCapacity = 2000;
    private const int MaxRetainedMarkdown = 200;
    private const int RetentionDays = 14;
    private static readonly TimeSpan MarkdownThrottle = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IoWarnThrottle = TimeSpan.FromSeconds(60);

    private static readonly object StateGate = new();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static State _current = null!;
    private static int _attachCalled;

    static PlayerDiagnosticsLog()
    {
        _current = new State(null);
    }

    /// <summary>
    /// Optional test seam for supplying a deterministic in-memory network snapshot to the sampler.
    /// Production leaves this null and reads <c>HostNetworkMonitor.Shared.Read()</c>.
    /// </summary>
    internal static Func<HostNetworkMonitor.Snapshot>? NetworkSnapshotProviderForTests { get; set; }

    /// <summary>Cached output directory for the active state; tests can replace it via the internal reset hooks.</summary>
    public static string OutputDirectory => Current.DirPath;

    /// <summary>
    /// Idempotently attaches background persistence and, in non-headless-seat processes only, the periodic
    /// network timeline sampler. Safe to call without a running Godot engine.
    /// </summary>
    public static void Attach()
    {
        if (Interlocked.CompareExchange(ref _attachCalled, 1, 0) != 0) return;
        try
        {
            var state = Current;
            if (!IsSeatProcess())
            {
                state.StartSampler(ResolveIntervalFromEnvironment());
            }
        }
        catch (Exception exception)
        {
            WarnSafely($"attach failed: {exception.GetType().Name}");
        }
    }

    /// <summary>Generic structured incident entry. Never blocks on disk I/O and never throws to callers.</summary>
    public static void RecordEvent(string category, string severity, string summary,
        string? detail = null, IReadOnlyDictionary<string, object?>? fields = null)
    {
        try
        {
            var state = Current;
            category = CleanText(category, 64) ?? "event";
            severity = CleanText(severity, 16)?.ToLowerInvariant() ?? "info";
            summary = CleanText(summary, 4096) ?? string.Empty;
            detail = detail is null ? null : CleanText(detail, 32768);

            var fieldCopy = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (fields is not null)
            {
                var count = 0;
                foreach (var pair in fields)
                {
                    if (count++ >= 64) break;
                    if (string.IsNullOrEmpty(pair.Key)) continue;
                    fieldCopy[pair.Key.Length > 64 ? pair.Key[..64] : pair.Key] = NormalizeFieldValue(pair.Value);
                }
            }

            var recentNet = CaptureRecentContext(state);
            var isSeat = IsSeatProcess();
            var role = isSeat ? "seat" : "host";
            var seatSlot = isSeat ? ReadSeatSlot() : null;
            var now = DateTimeOffset.Now;

            var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ts"] = FormatLocalTimestamp(now),
                ["utc"] = FormatUtcTimestamp(now),
                ["kind"] = "incident",
                ["category"] = category,
                ["severity"] = severity,
                ["summary"] = summary,
                ["detail"] = detail,
                ["role"] = role,
            };
            if (seatSlot is int slot) payload["seatSlot"] = slot;
            payload["fields"] = fieldCopy;
            payload["recentNet"] = recentNet;

            state.Enqueue(WorkItem.ForIncident(now, category, severity, summary, detail, role, seatSlot,
                fieldCopy, recentNet, payload));
        }
        catch (Exception exception)
        {
            WarnSafely($"record event failed: {exception.GetType().Name}");
        }
    }

    /// <summary>Records a failed player join with its rejection/issue code and optional extra context.</summary>
    public static void RecordJoinFailure(string? playerName, string? reasonCode, string? detail,
        IReadOnlyDictionary<string, object?>? extra = null)
    {
        try
        {
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (extra is not null)
            {
                foreach (var pair in extra) fields[pair.Key] = pair.Value;
            }
            fields["playerName"] = playerName;
            fields["reasonCode"] = reasonCode;
            var who = string.IsNullOrWhiteSpace(playerName) ? "未提供名字的玩家" : playerName;
            var code = string.IsNullOrWhiteSpace(reasonCode) ? "unknown" : reasonCode;
            RecordEvent("join_failed", "error", $"玩家加入失败：{who}（{code}）", detail, fields);
        }
        catch (Exception exception)
        {
            WarnSafely($"record join failure failed: {exception.GetType().Name}");
        }
    }

    /// <summary>Records a render-stream stop/failure (source e.g. "render-stream", "swap", or "browser").</summary>
    public static void RecordRendererStopped(string source, string state, string? reason)
    {
        try
        {
            var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["source"] = source,
                ["state"] = state,
                ["reason"] = reason,
                ["reasonCode"] = reason ?? state,
            };
            var severity = string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase) ? "error" : "warn";
            RecordEvent("renderer_stopped", severity,
                $"新渲染器停止/异常：{source} 状态 {state}（{reason ?? "无原因说明"}）", reason, fields);
        }
        catch (Exception exception)
        {
            WarnSafely($"record renderer stopped failed: {exception.GetType().Name}");
        }
    }

    /// <summary>Records a network anomaly such as an RTT spike, timeout burst, or unexpected disconnect.</summary>
    public static void RecordNetworkAnomaly(string summary, string? detail = null)
        => RecordEvent("network_anomaly", "warn", summary, detail);

    internal static string ResolveOutputDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(OutputDirEnvVar);
        if (!string.IsNullOrWhiteSpace(configured)) return configured.Trim();
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SlayTheSpire2", "couch-coop", "player-diagnostics");
    }

    internal static void FlushForTests(TimeSpan timeout)
    {
        try
        {
            if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromSeconds(5);
            var signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (Current.Enqueue(WorkItem.ForFlush(signal)))
            {
                try { signal.Task.Wait(timeout); }
                catch { /* Test flush is best-effort and never throws. */ }
            }
        }
        catch { /* Never let test cleanup fail a suite on persistence shutdown. */ }
    }

    internal static void ResetForTests(string? outputDirOverride = null)
    {
        NetworkSnapshotProviderForTests = null;
        ReplaceState(new State(outputDirOverride), startSamplerInterval: null);
    }

    internal static void ConfigureForTests(string dir, TimeSpan sampleInterval)
    {
        var state = new State(dir);
        ReplaceState(state, sampleInterval > TimeSpan.Zero ? sampleInterval : TimeSpan.FromMilliseconds(50));
    }

    private static State Current
    {
        get
        {
            var existing = Volatile.Read(ref _current);
            if (existing is not null) return existing;
            lock (StateGate)
            {
                _current ??= new State(null);
                return _current;
            }
        }
    }

    private static void ReplaceState(State next, TimeSpan? startSamplerInterval)
    {
        State previous;
        lock (StateGate)
        {
            previous = _current;
            _current = next;
        }
        if (startSamplerInterval is TimeSpan interval) next.StartSampler(interval);
        if (!ReferenceEquals(previous, next)) previous.Stop(joinTimeout: TimeSpan.FromSeconds(3));
    }

    private static TimeSpan ResolveIntervalFromEnvironment()
    {
        const int defaultMs = 10_000;
        var raw = Environment.GetEnvironmentVariable(IntervalEnvVar);
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms)) return TimeSpan.FromMilliseconds(defaultMs);
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, 3000, 120_000));
    }

    private static bool IsSeatProcess()
    {
        try { return CouchCoopMod.IsHeadlessClient; }
        catch
        {
            return string.Equals(Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_CLIENT"), "1",
                StringComparison.Ordinal);
        }
    }

    private static int? ReadSeatSlot()
    {
        var raw = Environment.GetEnvironmentVariable("COUCHCOOP_HEADLESS_SLOT");
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) ? slot : null;
    }

    private static List<Dictionary<string, object?>> CaptureRecentContext(State state)
    {
        try
        {
            if (state.NeedsFreshContextSample(TimeSpan.FromSeconds(5)))
            {
                CaptureSample(state, enqueueTimeline: false);
            }
        }
        catch (Exception exception)
        {
            WarnSafely($"context sample failed: {exception.GetType().Name}");
        }
        return state.SnapshotRecent(RecentContextCount);
    }

    private static void CaptureSample(State state, bool enqueueTimeline)
    {
        try
        {
            var snapshot = NetworkSnapshotProviderForTests?.Invoke() ?? HostNetworkMonitor.Shared.Read();
            var rows = new List<Dictionary<string, object?>>(snapshot.Rows.Count);
            double? maxRtt = null;
            long missedTotal = 0;
            long samplesTotal = 0;
            double rxBytesPerSec = 0;
            double txBytesPerSec = 0;
            var connectedBrowsers = 0;

            foreach (var row in snapshot.Rows)
            {
                if (row.Connected)
                {
                    connectedBrowsers++;
                    missedTotal += row.Missed;
                    samplesTotal += row.Samples;
                    rxBytesPerSec += row.ReceiveRate;
                    txBytesPerSec += row.SendRate;
                }
                if (row.Rtt is { } rtt && double.IsFinite(rtt))
                {
                    if (maxRtt is null || rtt > maxRtt.Value) maxRtt = rtt;
                }

                rows.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = row.Name,
                    ["rtt"] = row.Rtt,
                    ["samples"] = row.Samples,
                    ["missed"] = row.Missed,
                    ["connected"] = row.Connected,
                    ["ageMs"] = row.AgeMs,
                    ["receiveRateKbps"] = RoundRate(row.ReceiveRate),
                    ["sendRateKbps"] = RoundRate(row.SendRate),
                });
            }

            var net = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["connectedBrowsers"] = connectedBrowsers,
                ["maxRttMs"] = maxRtt,
                ["missedTotal"] = missedTotal,
                ["samplesTotal"] = samplesTotal,
                ["rxKbps"] = RoundRate(rxBytesPerSec),
                ["txKbps"] = RoundRate(txBytesPerSec),
                ["receivedBytesTotal"] = snapshot.Received,
                ["sentBytesTotal"] = snapshot.Sent,
                ["rows"] = rows,
            };

            Dictionary<string, object?>? stages = null;
            if (!IsSeatProcess())
            {
                try
                {
                    stages = ConnectionRegistry.Shared.Snapshot().Rows
                        .GroupBy(row => row.Stage.ToString(), StringComparer.Ordinal)
                        .ToDictionary(group => group.Key, group => (object?)group.Count(), StringComparer.Ordinal);
                }
                catch { stages = null; }
                if (stages is not null) net["stages"] = stages;
            }

            var now = DateTimeOffset.Now;
            var ts = FormatLocalTimestamp(now);
            var sampleJson = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["ts"] = ts,
                ["utc"] = FormatUtcTimestamp(now),
                ["kind"] = "sample",
                ["hostWorkingSetMb"] = Math.Round(Environment.WorkingSet / (1024d * 1024d), 2),
                ["gcMemMb"] = Math.Round(GC.GetTotalMemory(false) / (1024d * 1024d), 2),
                ["net"] = net,
            };
            if (stages is not null) sampleJson["stages"] = stages;

            var ring = new RingSample(state.NextSequence(), now, ts, maxRtt, missedTotal,
                RoundRate(rxBytesPerSec), RoundRate(txBytesPerSec), connectedBrowsers, sampleJson);
            state.AddRing(ring);
            if (enqueueTimeline) state.Enqueue(WorkItem.ForSample(now, ring, sampleJson));
        }
        catch (Exception exception)
        {
            WarnSafely($"sample failed: {exception.GetType().Name}");
        }
    }

    private static double RoundRate(double bytesPerSecond)
        => double.IsFinite(bytesPerSecond) ? Math.Round(bytesPerSecond / 1024d, 2) : 0;

    private static string FormatLocalTimestamp(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

    private static string FormatUtcTimestamp(DateTimeOffset value)
        => value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static string? CleanText(string? value, int cap)
    {
        if (string.IsNullOrEmpty(value)) return value is null ? null : string.Empty;
        var trimmed = value.Trim();
        return trimmed.Length > cap ? trimmed[..cap] : trimmed;
    }

    private static object? NormalizeFieldValue(object? value)
    {
        try
        {
            return value switch
            {
                null => null,
                string text => CleanText(text, 8192),
                bool flag => flag,
                double d => double.IsFinite(d) ? d : null,
                float f => float.IsFinite(f) ? f : null,
                decimal m => m,
                byte or sbyte or short or ushort or int or uint or long or ulong => value,
                Enum enumeration => enumeration.ToString(),
                DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
                DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
                Guid guid => guid.ToString("N", CultureInfo.InvariantCulture),
                _ => CleanText(value.ToString(), 2048) ?? value.GetType().Name,
            };
        }
        catch
        {
            return value?.GetType().Name;
        }
    }

    private static string SanitizeFileToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        return sb.Length == 0 ? "event" : sb.ToString();
    }

    private static void WarnSafely(string message)
    {
        try { CouchCoopLog.Warn($"[PlayerDiagnostics] {message}"); }
        catch { /* Diagnostics must never affect gameplay or sockets. */ }
    }

    private sealed record RingSample(
        long Seq,
        DateTimeOffset Time,
        string Ts,
        double? MaxRttMs,
        long MissedTotal,
        double RxKbps,
        double TxKbps,
        int ConnectedBrowsers,
        Dictionary<string, object?> SampleJson)
    {
        public Dictionary<string, object?> ToCompactContext() => new(StringComparer.Ordinal)
        {
            ["ts"] = Ts,
            ["maxRttMs"] = MaxRttMs,
            ["missedTotal"] = MissedTotal,
            ["rxKbps"] = RxKbps,
            ["txKbps"] = TxKbps,
            ["connectedBrowsers"] = ConnectedBrowsers,
        };
    }

    private sealed class WorkItem
    {
        public required string Kind { get; init; }
        public required DateTimeOffset LocalTime { get; init; }
        public RingSample? Ring { get; init; }
        public Dictionary<string, object?>? Json { get; init; }
        public TaskCompletionSource<bool>? FlushSignal { get; init; }
        public string Category { get; init; } = string.Empty;
        public string Severity { get; init; } = string.Empty;
        public string Summary { get; init; } = string.Empty;
        public string? Detail { get; init; }
        public string Role { get; init; } = string.Empty;
        public int? SeatSlot { get; init; }
        public Dictionary<string, object?> Fields { get; init; } = new(StringComparer.Ordinal);
        public List<Dictionary<string, object?>> RecentNet { get; init; } = new();

        public static WorkItem ForSample(DateTimeOffset time, RingSample ring, Dictionary<string, object?> json)
            => new() { Kind = "sample", LocalTime = time, Ring = ring, Json = json };

        public static WorkItem ForFlush(TaskCompletionSource<bool> signal)
            => new() { Kind = "flush", LocalTime = DateTimeOffset.Now, FlushSignal = signal };

        public static WorkItem ForIncident(DateTimeOffset time, string category, string severity, string summary,
            string? detail, string role, int? seatSlot, Dictionary<string, object?> fields,
            List<Dictionary<string, object?>> recentNet, Dictionary<string, object?> json)
            => new()
            {
                Kind = "incident", LocalTime = time, Category = category, Severity = severity, Summary = summary,
                Detail = detail, Role = role, SeatSlot = seatSlot, Fields = fields, RecentNet = recentNet, Json = json,
            };
    }

    private sealed class State
    {
        private readonly object _ringGate = new();
        private readonly object _lifecycleGate = new();
        private readonly List<RingSample> _ring = new();
        private readonly BlockingCollection<WorkItem> _queue = new(QueueCapacity);
        private readonly Thread _worker;
        private Timer? _timer;
        private int _stopping;
        private int _sampleBusy;
        private long _nextSeq;
        private long _lastWrittenSampleSeq;
        private long _lastIoWarnUtcTicks;
        private readonly Dictionary<string, DateTimeOffset> _lastMarkdownUtc = new(StringComparer.Ordinal);
        private DateTimeOffset _lastJsonlCleanupUtc = DateTimeOffset.MinValue;

        public State(string? directoryOverride)
        {
            DirPath = string.IsNullOrWhiteSpace(directoryOverride)
                ? ResolveOutputDirectory()
                : directoryOverride.Trim();
            _worker = new Thread(RunWorker)
            {
                IsBackground = true,
                Name = "CouchCoop.PlayerDiagnostics",
            };
            _worker.Start();
        }

        public string DirPath { get; }

        public long NextSequence() => Interlocked.Increment(ref _nextSeq);

        public bool NeedsFreshContextSample(TimeSpan maxAge)
        {
            lock (_ringGate)
            {
                if (_ring.Count == 0) return true;
                return DateTimeOffset.Now - _ring[^1].Time >= maxAge;
            }
        }

        public void AddRing(RingSample sample)
        {
            lock (_ringGate)
            {
                _ring.Add(sample);
                while (_ring.Count > RingCapacity) _ring.RemoveAt(0);
            }
        }

        public List<Dictionary<string, object?>> SnapshotRecent(int count)
        {
            lock (_ringGate)
            {
                return _ring.Skip(Math.Max(0, _ring.Count - count)).Select(sample => sample.ToCompactContext()).ToList();
            }
        }

        private List<RingSample> SnapshotRingAfter(long sequence)
        {
            lock (_ringGate)
            {
                return _ring.Where(sample => sample.Seq > sequence).OrderBy(sample => sample.Seq).ToList();
            }
        }

        public void StartSampler(TimeSpan interval)
        {
            lock (_lifecycleGate)
            {
                if (_timer is not null || Volatile.Read(ref _stopping) != 0) return;
                var safeInterval = interval < TimeSpan.FromMilliseconds(10) ? TimeSpan.FromMilliseconds(10) : interval;
                _timer = new Timer(OnTimer, null, TimeSpan.Zero, safeInterval);
            }
        }

        public void Stop(TimeSpan joinTimeout)
        {
            if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
            lock (_lifecycleGate)
            {
                _timer?.Dispose();
                _timer = null;
            }
            try { _queue.CompleteAdding(); } catch { /* Already completed. */ }
            try { if (!ReferenceEquals(_worker, Thread.CurrentThread)) _worker.Join(joinTimeout); } catch { /* Best effort. */ }
        }

        public bool Enqueue(WorkItem item)
        {
            if (Volatile.Read(ref _stopping) != 0) return false;
            try { return _queue.TryAdd(item); }
            catch { return false; }
        }

        private void OnTimer(object? state)
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            if (Interlocked.CompareExchange(ref _sampleBusy, 1, 0) != 0) return;
            try { CaptureSample(this, enqueueTimeline: true); }
            catch (Exception exception) { WarnThrottled("timer", exception); }
            finally { Volatile.Write(ref _sampleBusy, 0); }
        }

        private void RunWorker()
        {
            try
            {
                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    try { ProcessItem(item); }
                    catch (Exception exception)
                    {
                        WarnThrottled("worker item", exception);
                        item.FlushSignal?.TrySetResult(true);
                    }
                }
            }
            catch (Exception exception)
            {
                WarnThrottled("worker loop", exception);
            }
        }

        private void ProcessItem(WorkItem item)
        {
            switch (item.Kind)
            {
                case "flush":
                    try
                    {
                        foreach (var pending in SnapshotRingAfter(_lastWrittenSampleSeq))
                        {
                            if (WriteTimeline(pending)) _lastWrittenSampleSeq = Math.Max(_lastWrittenSampleSeq, pending.Seq);
                        }
                    }
                    finally
                    {
                        item.FlushSignal?.TrySetResult(true);
                    }
                    break;

                case "sample" when item.Json is not null && item.Ring is not null:
                    if (item.Ring.Seq > _lastWrittenSampleSeq && WriteTimeline(item.Ring))
                        _lastWrittenSampleSeq = Math.Max(_lastWrittenSampleSeq, item.Ring.Seq);
                    if (DateTimeOffset.UtcNow - _lastJsonlCleanupUtc >= TimeSpan.FromHours(24))
                        CleanupOldFiles(includeMarkdown: false);
                    break;

                case "incident" when item.Json is not null:
                    var incidentPath = Path.Combine(DirPath,
                        $"incidents-{item.LocalTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.jsonl");
                    WriteLineWithRetry(incidentPath, SerializeLine(item.Json), "incident jsonl");
                    if (ShouldWriteMarkdown(item))
                    {
                        WriteMarkdown(item);
                        CleanupOldFiles(includeMarkdown: true);
                    }
                    break;
            }
        }

        private bool WriteTimeline(RingSample ring)
        {
            var path = Path.Combine(DirPath,
                $"timeline-{ring.Time.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.jsonl");
            return WriteLineWithRetry(path, SerializeLine(ring.SampleJson), "timeline jsonl");
        }

        private bool ShouldWriteMarkdown(WorkItem item)
        {
            if (item.Category != "join_failed" && item.Category != "renderer_stopped" && item.Category != "network_anomaly")
                return false;
            if (item.Category == "renderer_stopped"
                && item.Fields.TryGetValue("state", out var stateValue)
                && stateValue is string stateText
                && string.Equals(stateText, "mirror", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var now = DateTimeOffset.UtcNow;
            if (_lastMarkdownUtc.TryGetValue(item.Category, out var last) && now - last < MarkdownThrottle) return false;
            _lastMarkdownUtc[item.Category] = now;
            return true;
        }

        private void WriteMarkdown(WorkItem item)
        {
            var name = $"incident-{item.LocalTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{SanitizeFileToken(item.Category)}.md";
            var path = Path.Combine(DirPath, name);
            var markdown = MarkdownReportBuilder.Build(item);
            var bytes = Encoding.UTF8.GetBytes(markdown);
            WriteBytesWithRetry(path, bytes, append: false, "markdown report");
        }

        private static byte[] SerializeLine(Dictionary<string, object?> payload)
        {
            var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
            Array.Resize(ref json, json.Length + 1);
            json[^1] = (byte)'\n';
            return json;
        }

        private bool WriteLineWithRetry(string path, byte[] line, string operation)
            => WriteBytesWithRetry(path, line, append: true, operation);

        private bool WriteBytesWithRetry(string path, byte[] bytes, bool append, string operation)
        {
            Exception? lastError = null;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(DirPath);
                    using (var stream = new FileStream(path, append ? FileMode.Append : FileMode.Create,
                               FileAccess.Write, FileShare.ReadWrite))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush();
                    }
                    return true;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    lastError = exception;
                    if (attempt < 4) Thread.Sleep(30);
                }
            }
            WarnThrottled(operation, lastError ?? new IOException("write failed"));
            return false;
        }

        private void CleanupOldFiles(bool includeMarkdown)
        {
            _lastJsonlCleanupUtc = DateTimeOffset.UtcNow;
            try
            {
                if (!Directory.Exists(DirPath)) return;
                if (includeMarkdown)
                {
                    try
                    {
                        var excess = new DirectoryInfo(DirPath)
                            .GetFiles("incident-*.md", SearchOption.TopDirectoryOnly)
                            .OrderByDescending(file => file.LastWriteTimeUtc)
                            .ThenByDescending(file => file.Name, StringComparer.Ordinal)
                            .Skip(MaxRetainedMarkdown)
                            .ToArray();
                        foreach (var file in excess)
                        {
                            try { file.Delete(); } catch { /* Ignore cleanup failures. */ }
                        }
                    }
                    catch { /* Ignore cleanup failures. */ }
                }

                var cutoff = DateTime.Today.AddDays(-RetentionDays);
                foreach (var prefix in new[] { "timeline-", "incidents-" })
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(DirPath, prefix + "*.jsonl", SearchOption.TopDirectoryOnly))
                        {
                            try
                            {
                                var stem = Path.GetFileNameWithoutExtension(file);
                                var datePart = stem.Length > prefix.Length ? stem[prefix.Length..] : string.Empty;
                                if (DateTime.TryParseExact(datePart, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                                        DateTimeStyles.None, out var date)
                                    && date < cutoff)
                                {
                                    File.Delete(file);
                                }
                            }
                            catch { /* Ignore individual file cleanup failures. */ }
                        }
                    }
                    catch { /* Ignore glob cleanup failures. */ }
                }
            }
            catch { /* Never let retention touch callers. */ }
        }

        private void WarnThrottled(string operation, Exception exception)
        {
            var nowTicks = DateTimeOffset.UtcNow.UtcTicks;
            var lastTicks = Interlocked.Read(ref _lastIoWarnUtcTicks);
            if (nowTicks - lastTicks < IoWarnThrottle.Ticks) return;
            if (Interlocked.CompareExchange(ref _lastIoWarnUtcTicks, nowTicks, lastTicks) != lastTicks) return;
            WarnSafely($"{operation} failed ({exception.GetType().Name}): {exception.Message}");
        }
    }

    private static class MarkdownReportBuilder
    {
        public static string Build(WorkItem item)
        {
            var sb = new StringBuilder(4096);
            var categoryTitle = item.Category switch
            {
                "join_failed" => "玩家加入失败",
                "renderer_stopped" => "新渲染器停止 / 异常",
                "network_anomaly" => "网络异常",
                _ => item.Category,
            };

            var playerName = GetFieldText(item.Fields, "playerName");
            var reasonCode = FirstNonEmpty(
                GetFieldText(item.Fields, "reasonCode"),
                GetFieldText(item.Fields, "code"),
                GetFieldText(item.Fields, "reason"));

            sb.Append("# 事故诊断报告：").Append(categoryTitle).Append("\n\n");
            sb.Append("## 基本信息\n\n");
            sb.Append("- **发生时间（本地时区）**：")
                .Append(item.LocalTime.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("- **UTC 时间**：").Append(FormatUtcTimestamp(item.LocalTime)).Append('\n');
            sb.Append("- **事件类别**：").Append(EscapeInline(item.Category)).Append("（").Append(categoryTitle).Append("）\n");
            sb.Append("- **严重级别**：").Append(EscapeInline(item.Severity)).Append('\n');
            sb.Append("- **进程角色**：").Append(item.Role == "seat" ? "座位进程（seat）" : "房主进程（host）");
            if (item.SeatSlot is int slot) sb.Append("，座位槽位 slot = ").Append(slot.ToString(CultureInfo.InvariantCulture));
            sb.Append("，PID = ").Append(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append("- **玩家名**：").Append(string.IsNullOrEmpty(playerName) ? "（未提供）" : EscapeInline(playerName)).Append('\n');
            sb.Append("- **错误码 / 原因码**：").Append(string.IsNullOrEmpty(reasonCode) ? "（无）" : EscapeInline(reasonCode)).Append('\n');
            if (item.Category == "renderer_stopped")
            {
                sb.Append("- **渲染器来源 / 状态 / 原始原因**：")
                    .Append(EscapeInline(GetFieldText(item.Fields, "source") ?? "未知"))
                    .Append(" / ").Append(EscapeInline(GetFieldText(item.Fields, "state") ?? "未知"))
                    .Append(" / ").Append(EscapeInline(GetFieldText(item.Fields, "reason") ?? "无")).Append('\n');
            }
            sb.Append("- **摘要**：").Append(EscapeInline(item.Summary)).Append("\n\n");

            sb.Append("## 详情\n\n");
            sb.Append(string.IsNullOrWhiteSpace(item.Detail) ? "（无更多详情）" : item.Detail.Trim());
            sb.Append("\n\n");

            sb.Append("## 常见原因提示\n\n");
            sb.Append(ResolveHint(item.Category, reasonCode)).Append("\n\n");

            sb.Append("## 附加字段\n\n");
            sb.Append("| 字段 | 值 |\n| --- | --- |\n");
            foreach (var pair in item.Fields)
            {
                sb.Append("| ").Append(EscapeCell(pair.Key)).Append(" | ").Append(EscapeCell(FormatValue(pair.Value))).Append(" |\n");
            }
            sb.Append('\n');

            sb.Append("## 事发前后网络状态时间线\n\n");
            sb.Append("> 取自本进程内存环形缓冲在事发时保留的最近样本（完整缓冲 120 条，此处最多 30 条；按时间先后排列）。");
            sb.Append("RTT 与丢包/未应答来自浏览器应用层 ping 探测（非 TCP/IP 重传统计），下行/上行 KiB/s 为浏览器上报的应用层流量速率。\n\n");
            sb.Append("| 时间 | 在线浏览器数 | 最大RTT(ms) | 丢包/未应答 | 下行 KiB/s | 上行 KiB/s |\n");
            sb.Append("| --- | ---: | ---: | ---: | ---: | ---: |\n");
            if (item.RecentNet.Count == 0)
            {
                sb.Append("| （暂无网络样本） | - | - | - | - | - |\n");
            }
            else
            {
                foreach (var sample in item.RecentNet)
                {
                    sb.Append("| ").Append(ShortTime(GetMapText(sample, "ts")))
                        .Append(" | ").Append(GetMapText(sample, "connectedBrowsers"))
                        .Append(" | ").Append(GetMapText(sample, "maxRttMs"))
                        .Append(" | ").Append(GetMapText(sample, "missedTotal"))
                        .Append(" | ").Append(GetMapText(sample, "rxKbps"))
                        .Append(" | ").Append(GetMapText(sample, "txKbps")).Append(" |\n");
                }
            }
            sb.Append("\n---\n提示：若上表在事发前出现最大 RTT 持续飙高、未应答数上升或在线浏览器数骤降，优先排查玩家设备到主机的网络链路（Wi-Fi 信号、跨网段/公网路由、防火墙）；若网络指标平稳而错误码指向座位/端口/对局状态，则优先按上方“常见原因提示”处理主机侧状态。\n");
            return sb.ToString();
        }

        private static string ResolveHint(string category, string? code)
        {
            if (!string.IsNullOrEmpty(code) && ReasonHints.TryGetValue(code, out var exact))
                return $"**{EscapeInline(code)}**：{exact}";
            if (!string.IsNullOrEmpty(code))
            {
                foreach (var pair in PrefixHints)
                {
                    if (code.StartsWith(pair.Key, StringComparison.Ordinal))
                        return $"**{EscapeInline(code)}**（匹配前缀 `{EscapeInline(pair.Key)}`）：{pair.Value}";
                }
            }

            if (!string.IsNullOrEmpty(code))
            {
                return $"原因码 **{EscapeInline(code)}** 未在已知映射表中（原样保留，未做猜测性改写）。请结合上方详情与下方事发前后网络状态时间线判断：网络抖动通常伴随 RTT 升高或未应答增加，否则查看主机 `godot.log` 与连接面板报告中的同名字段。";
            }

            return category switch
            {
                "network_anomaly" => "未附带具体错误码的网络异常事件。对照下方时间线查看最大 RTT、未应答计数与收发速率的变化趋势，确认是否为短时拥塞、Wi-Fi 漫游或跨网链路抖动。",
                "renderer_stopped" => "未附带具体原因的渲染器停止记录。请查看上方来源与状态字段：若为主动切回 mirror 且画面正常可忽略；若为 failed 或意外 ended，请检查座位捕获扩展与显卡/WebGL 状态。",
                _ => "未附带具体原因码。请查看上方详情字段。",
            };
        }

        private static string? GetFieldText(IReadOnlyDictionary<string, object?> fields, string key)
            => fields.TryGetValue(key, out var value) ? FormatValue(value) : null;

        private static string? FirstNonEmpty(params string?[] values)
        {
            foreach (var value in values)
                if (!string.IsNullOrWhiteSpace(value)) return value;
            return null;
        }

        private static string FormatValue(object? value) => value switch
        {
            null => string.Empty,
            string text => text,
            double d => d.ToString("0.##", CultureInfo.InvariantCulture),
            float f => f.ToString("0.##", CultureInfo.InvariantCulture),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

        private static string GetMapText(IReadOnlyDictionary<string, object?> map, string key)
        {
            if (!map.TryGetValue(key, out var value) || value is null) return "-";
            return FormatValue(value);
        }

        private static string ShortTime(string ts)
            => ts.Length >= 23 && ts[10] == 'T' ? ts[11..23] : ts;

        private static string EscapeInline(string value)
            => value.Replace("\r", " ").Replace("\n", " ").Trim();

        private static string EscapeCell(string value)
        {
            var single = EscapeInline(value).Replace("|", "\\|");
            return single.Length > 500 ? single[..500] + "…" : single;
        }

        private static readonly Dictionary<string, string> ReasonHints = new(StringComparer.Ordinal)
        {
            ["seat-unavailable"] = "座位当前不可加入（对局进行中且该座位不在当前已连入的实例中，游戏不允许中途新实例入局；或大厅中座位实例处于卡死待清理状态 seatStatus=stuck/offline）。请确认对局处于大厅选人/读档界面，或等待房主自动清理卡死座位后重试。",
            ["seat-run-in-progress"] = "对局已在进行中（NetError.RunInProgress），游戏拒绝未在局的座位实例中途加入。该内部原因在 joinRejection 上通常归并为 seat-unavailable；请回大厅后再让新玩家加入。",
            ["spawn-failed"] = "座位游戏实例启动或视图建立失败（未拿到可用端口、私有浏览器中继提前退出、安全端口解析超时等）。可稍后重试一次；若反复出现，检查主机残留进程与 HTTPS 证书状态。",
            ["no-free-instance"] = "当前没有可复用的空闲座位实例（不在允许新玩家加入的选人/读档窗口，且该名字没有已占用的座位）。",
            ["not-a-session-player"] = "提交的名字不在当前会话/对局玩家名单中（自由输入了非本局玩家名字，或对局进行中输入新名字且不允许新实例加入）。请点选名单中的座位按钮，或在大厅中加入。",
            ["join-failed"] = "主机加入处理代码抛出未预期异常。请查看上方“详情”与 joinRejectionDetail 中的具体异常文本，并将本文件发给维护者。",
            ["launch-exception"] = "启动座位游戏实例时抛出异常（进程启动失败或启动管线中断）。请查看详情中的异常堆栈。",
            ["seat-port-taken"] = "座位应绑定的本机端口已被其他程序（或其他残留游戏进程）占用。请关闭占用该端口的程序或残留的无头游戏进程后重试。",
            ["seat-port-blocked"] = "座位进程已在监听端口，但主机本机回环连接被拦截（通常是 Windows 防火墙或第三方安全软件拦截了游戏/回环通信）。请在主机防火墙/安全软件中放行游戏与座位进程。",
            ["seat-network-path"] = "座位实例在主机上已正常运行并可被主机本机访问，但玩家设备到该座位端口的网络路径不通。请检查玩家与主机是否在同一可达网络、跨网段/公网端口转发或防火墙入站规则（含 UDP/TCP 端口段）。",
            ["seat-control-blocked"] = "座位游戏正在运行并能提供网页，但无法通过本机回环地址向主机回传控制心跳（常见于主机安全软件/防火墙拦截进程间回环连接）。请在主机侧放行相关程序。",
            ["host-no-couch-listener"] = "主机建房时本地 CouchCoop 联机监听未建立（建房所需端口被其他程序或另一份游戏进程占用）。请关闭本机其他正在运行/残留的《杀戮尖塔 2》进程后重新建房。",
            ["host-transport-not-started"] = "已进入联机大厅，但未观察到 CouchCoop 玩家传输层启动（无可用联机监听）。请返回主菜单重新建房；反复出现时检查端口占用与主机日志。",
            ["startup-timeout"] = "座位实例在启动截止时间内未完成就绪（启动超时）。机械硬盘或低功耗主机冷启动较慢，可适当调高座位就绪超时后重试，并查看磁盘与杀毒扫描负载。",
            ["browser-view-slow"] = "浏览器超过 30 秒仍未显示游戏首帧（慢加载）。可能是弱网/跨网带宽不足、手机 WebView 资源加载缓慢或座位负载过高。",
            ["browser-transport-lost"] = "浏览器与游戏视图之间的 WebSocket 意外断开（玩家设备到主机/座位链路的网络中断、切后台休眠、Wi-Fi 切换或页面被系统回收）。对照下方网络时间线查看是否有 RTT 飙升或未应答增加。",
            ["browser-render-failed"] = "浏览器端渲染游戏画面失败（见 client-view-error 上报的详情）。",
            ["no-capture"] = "渲染流捕获扩展单例不存在（捕获扩展未加载或加载失败），已回退到旧渲染器。",
            ["presentation-unavailable"] = "调整/恢复游戏画面分辨率或视口尺寸失败，无法安全进入新渲染器，已回退到旧渲染器。",
            ["seat-cleanup-pending"] = "座位实例正在清理/回收中，暂时无法分配或绑定；稍后重试即可。",
        };

        private static readonly KeyValuePair<string, string>[] PrefixHints =
        {
            new("attach-failed:", "挂载渲染流捕获扩展时抛出异常，详见原因文本中的异常类型与消息。"),
            new("attach-refused:", "挂载渲染流捕获扩展被拒绝（返回非零错误码），请确认捕获扩展版本与游戏版本匹配。"),
            new("arm-refused:", "启用渲染流捕获被拒绝（返回非零错误码），捕获器可能正处于忙碌或异常状态。"),
            new("disarm-refused:", "关闭渲染流捕获时返回非预期状态码，渲染器状态机停留在失败保护态并回退旧渲染器。"),
            new("core-load-failed", "浏览器拉取新渲染器核心脚本失败或加载超时（弱网、链路中断或主机静态资源服务异常）。"),
            new("live-connect-failed", "浏览器连接新渲染器数据通道失败（鉴权令牌失效、端口不可达或网络中断）。"),
        };
    }
}
