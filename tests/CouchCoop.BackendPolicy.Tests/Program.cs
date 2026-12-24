using System.Net.WebSockets;
using System.Reflection;
using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Server;

foreach (var ext in new[] { "wasm", "png", "woff2" })
foreach (var prefix in new[] { "/app/", "app/" })
{
    Check(StaticCachePolicy.Headers($"{prefix}asset-Abcd1234.{ext}", [1])["Cache-Control"].Contains("immutable"), "hashed asset");
    Check(StaticCachePolicy.Headers($"{prefix}asset.{ext}", [1])["Cache-Control"].Contains("must-revalidate"), "unhashed asset");
    Check(StaticCachePolicy.Headers($"/other/asset-Abcd1234.{ext}", [1])["Cache-Control"].Contains("must-revalidate"), "outside app");
}
Check(StaticCachePolicy.Headers("/app/render-stream/rs_gsw_wasm_bg.wasm", [1], contentAddressed: true)["Cache-Control"].Contains("immutable"),
    "build-qualified core wasm is immutable");
Check(StaticCachePolicy.Headers("/app/render-stream/rs_gsw_wasm_bg.wasm", [1])["Cache-Control"].Contains("must-revalidate"),
    "bare core wasm still revalidates");


TestSceneStreamFlowPolicy();
TestCompressionFlags();
await TestWebSocketSendWithDisableCompression(compressed: false);
await TestWebSocketSendWithDisableCompression(compressed: true);

var copy = typeof(WebSocketCompression).GetMethod("CopyAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
foreach (var frames in new[] { new[] { (127, true) }, new[] { (128, true) }, new[] { (256, true) }, new[] { (12, false), (12, true) }, new[] { (0, true) } })
{
    using var source = new FakeSocket(frames);
    using var target = new FakeSocket([]);
    await (Task)copy.Invoke(null, [source, target, CancellationToken.None])!;
    Check(target.Flags.Count == frames.Length, "frame count");
    for (var i = 0; i < frames.Length; i++)
    {
        var expected = frames.Length == 1 && frames[i].Item1 < 128;
        Check(target.Flags[i].HasFlag(WebSocketMessageFlags.DisableCompression) == expected, "compression flag");
        Check(target.Flags[i].HasFlag(WebSocketMessageFlags.EndOfMessage) == frames[i].Item2, "end flag");
    }
}
foreach (var error in new Exception[] { new IOException("probe"), new OperationCanceledException() })
{
    using var source = new FakeSocket([]) { Error = error };
    using var target = new FakeSocket([]);
    try { await (Task)copy.Invoke(null, [source, target, CancellationToken.None])!; throw new Exception("exception swallowed"); }
    catch (Exception caught) when (ReferenceEquals(caught, error)) { }
}
Console.WriteLine("Backend policy tests passed (cache, scene flow, compression flags, live sockets, fragments, exception/cancellation).");

static void TestSceneStreamFlowPolicy()
{
    Check(SceneStreamFlowPolicy.MaxSceneCredits == 2, "scene max credits");
    Check(SceneStreamFlowPolicy.SceneAckTimeoutMs == 1500, "scene ack timeout");
    Check(SceneStreamFlowPolicy.SceneAckTimeoutProbeCredits == 1, "scene probe credits");
    Check(!SceneStreamFlowPolicy.AckTimedOut(0, 1499), "scene timeout before boundary");
    Check(SceneStreamFlowPolicy.AckTimedOut(0, 1500), "scene timeout at boundary");
    Check(!SceneStreamFlowPolicy.AckTimedOut(1, 5000), "scene timeout with credit");
    Check(!SceneStreamFlowPolicy.AckTimedOut(0, 349, 50), "adaptive scene timeout min clamp before 350ms");
    Check(SceneStreamFlowPolicy.AckTimedOut(0, 350, 50), "adaptive scene timeout min clamp at 350ms");
    Check(!SceneStreamFlowPolicy.AckTimedOut(0, 1499, 1000), "adaptive scene timeout max clamp before 1500ms");
    Check(SceneStreamFlowPolicy.AckTimedOut(0, 1500, 1000), "adaptive scene timeout max clamp at 1500ms");
    Check(!SceneStreamFlowPolicy.AckTimedOut(0, 449, 150), "adaptive scene timeout 3x rtt before boundary");
    Check(SceneStreamFlowPolicy.AckTimedOut(0, 450, 150), "adaptive scene timeout 3x rtt at boundary");
    Check(!SceneStreamFlowPolicy.AckTimedOut(0, 1499, 0), "zero smoothed rtt keeps 1500ms boundary");
    Check(SceneStreamFlowPolicy.AckTimedOut(0, 1500, 0), "zero smoothed rtt times out at 1500ms");
    Check(!SceneStreamFlowPolicy.AckTimedOut(1, 5000, 50), "adaptive scene timeout with credit");

    var probe = SceneStreamFlowPolicy.GrantTimeoutProbe(0);
    Check(probe == 1, "timeout grants one probe");
    Check(SceneStreamFlowPolicy.GrantTimeoutProbe(1) == 1, "timeout does not stack probe");
    Check(SceneStreamFlowPolicy.GrantTimeoutProbe(2) == 2, "timeout clamps to max");

    var afterNull = SceneStreamFlowPolicy.SpendCredit(probe, frameTaken: false);
    Check(afterNull == 1, "null drain keeps probe credit");
    Check(SceneStreamFlowPolicy.GrantCreditAfterAck(afterNull) == 2, "ack restores after null drain");

    var timeoutThenAck = SceneStreamFlowPolicy.GrantCreditAfterAck(SceneStreamFlowPolicy.GrantTimeoutProbe(0));
    Check(timeoutThenAck == SceneStreamFlowPolicy.MaxSceneCredits, "timeout then ack reaches max");
    var ackThenTimeout = SceneStreamFlowPolicy.GrantCreditAfterAck(0);
    if (SceneStreamFlowPolicy.AckTimedOut(ackThenTimeout, 5000))
        ackThenTimeout = SceneStreamFlowPolicy.GrantTimeoutProbe(ackThenTimeout);
    Check(ackThenTimeout == 1, "ack before timeout does not stack");
    Check(SceneStreamFlowPolicy.GrantCreditAfterAck(SceneStreamFlowPolicy.MaxSceneCredits) == SceneStreamFlowPolicy.MaxSceneCredits,
        "ack caps at max");

    var spentProbe = SceneStreamFlowPolicy.SpendCredit(probe, frameTaken: true);
    Check(spentProbe == 0, "probe send consumes credit");
    Check(SceneStreamFlowPolicy.GrantCreditAfterAck(spentProbe) == 1, "ack after probe send releases one");
    Check(SceneStreamFlowPolicy.RestoreUnsentCredit(spentProbe) == 1, "unsent frame restores credit");
}

static void TestCompressionFlags()
{
    foreach (var count in new[] { 0, 1, 127 })
    {
        var flags = WebSocketCompression.FlagsForFrame(isFirstFragment: true, isEndOfMessage: true, count);
        Check(flags.HasFlag(WebSocketMessageFlags.DisableCompression), $"small frame {count} disables compression");
        Check(flags.HasFlag(WebSocketMessageFlags.EndOfMessage), $"small frame {count} ends message");
    }
    foreach (var count in new[] { 128, 64 * 1024 })
    {
        var flags = WebSocketCompression.FlagsForFrame(isFirstFragment: true, isEndOfMessage: true, count);
        Check(!flags.HasFlag(WebSocketMessageFlags.DisableCompression), $"large frame {count} keeps compression");
        Check(flags.HasFlag(WebSocketMessageFlags.EndOfMessage), $"large frame {count} ends message");
    }

    var first = WebSocketCompression.FlagsForFrame(isFirstFragment: true, isEndOfMessage: false, byteCount: 1);
    Check(first == WebSocketMessageFlags.None, "fragment first keeps compression");
    var middle = WebSocketCompression.FlagsForFrame(isFirstFragment: false, isEndOfMessage: false, byteCount: 1);
    Check(middle == WebSocketMessageFlags.None, "fragment middle keeps compression");
    var last = WebSocketCompression.FlagsForFrame(isFirstFragment: false, isEndOfMessage: true, byteCount: 1);
    Check(last == WebSocketMessageFlags.EndOfMessage, "fragment tail keeps compression");
}

static async Task TestWebSocketSendWithDisableCompression(bool compressed)
{
    using var stream = new MemoryStream();
    using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
    {
        IsServer = true,
        KeepAliveInterval = Timeout.InfiniteTimeSpan,
        DangerousDeflateOptions = compressed ? new WebSocketDeflateOptions
        {
            ServerContextTakeover = false,
            ClientContextTakeover = false,
            ServerMaxWindowBits = 15,
            ClientMaxWindowBits = 15,
        } : null,
    });

    foreach (var length in new[] { 0, 1, 127 })
    {
        var payload = new byte[length];
        var flags = WebSocketCompression.FlagsForFrame(isFirstFragment: true, isEndOfMessage: true, length);
        Check(flags.HasFlag(WebSocketMessageFlags.DisableCompression), $"socket small frame {length} disables compression");
        await socket.SendAsync(payload, WebSocketMessageType.Text, flags, CancellationToken.None);
        Check(socket.State == WebSocketState.Open, "socket stays open after small frame");
    }
    Check(stream.Length > 0, "socket wrote frames");
}

static void Check(bool value, string label) { if (!value) throw new Exception(label); }
sealed class FakeSocket((int Count, bool End)[] frames) : WebSocket
{
    int index;
    public Exception? Error;
    public List<WebSocketMessageFlags> Flags = [];
    public override WebSocketCloseStatus? CloseStatus => WebSocketCloseStatus.NormalClosure;
    public override string? CloseStatusDescription => null;
    public override WebSocketState State => WebSocketState.Open;
    public override string? SubProtocol => null;
    public override void Abort() { }
    public override void Dispose() { }
    public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken t) => Task.CompletedTask;
    public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken t) => Task.CompletedTask;
    public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken token = default)
    {
        if (Error != null) throw Error;
        if (buffer.Length != 32768) throw new Exception("receive buffer size changed");
        if (index == frames.Length) return ValueTask.FromResult(new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true));
        var f = frames[index++];
        return ValueTask.FromResult(new ValueWebSocketReceiveResult(f.Count, WebSocketMessageType.Binary, f.End));
    }
    public override ValueTask SendAsync(ReadOnlyMemory<byte> b, WebSocketMessageType m, WebSocketMessageFlags f, CancellationToken t = default) { Flags.Add(f); return ValueTask.CompletedTask; }
    public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> b, CancellationToken t) => throw new NotSupportedException();
    public override Task SendAsync(ArraySegment<byte> b, WebSocketMessageType m, bool e, CancellationToken t) => throw new NotSupportedException();
}
