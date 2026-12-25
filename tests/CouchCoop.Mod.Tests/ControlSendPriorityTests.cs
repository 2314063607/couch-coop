using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Protocol;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Tests;

/// <summary>
/// Verifies whole-message control priority for pong / session / access / result envelopes against bulk scene
/// frames, WebSocket message atomicity, normal-lane FIFO, anti-starvation and exact `t0` echo for browser probes.
/// Entry points for Program.cs: `ControlSendPriorityTests.Run()` (sync) or `await ControlSendPriorityTests.RunAsync()`.
/// </summary>
public static class ControlSendPriorityTests
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    public static async Task RunAsync()
    {
        await ControlLanePreemptsQueuedNormalTurnsAsync();
        await ControlLaneStarvationCapAsync();
        await TurnstileCancellationDoesNotLeakOrBlockAsync();
        await ConnectionPriorityKeepsFramesAtomicAndSceneFifoAsync();
        await PongTEchoMatchesBrowserContractAsync();
        await MainThreadPingCoalescesAndKeepsExactT0Async();
        Console.WriteLine("Control send priority: 6 cases passed");
    }

    private static async Task ControlLanePreemptsQueuedNormalTurnsAsync()
    {
        var gate = new ControlSendPriorityGate(maxConsecutiveControl: 16);
        await gate.EnterAsync(control: false, CancellationToken.None);

        var order = new List<string>();
        var tasks = new List<Task>();
        void QueueTurn(bool control, string label)
        {
            tasks.Add(Task.Run(async () =>
            {
                await gate.EnterAsync(control, CancellationToken.None);
                lock (order)
                {
                    order.Add(label);
                }
                gate.Exit();
            }));
        }

        QueueTurn(false, "normal-1");
        await WaitUntilAsync(() => gate.PendingCounts.Normal == 1, "normal-1 enqueued");
        QueueTurn(false, "normal-2");
        await WaitUntilAsync(() => gate.PendingCounts.Normal == 2, "normal-2 enqueued");
        QueueTurn(false, "normal-3");
        await WaitUntilAsync(() => gate.PendingCounts.Normal == 3, "normal-3 enqueued");
        QueueTurn(true, "control-1");
        await WaitUntilAsync(() => gate.PendingCounts.Control == 1, "control-1 enqueued");
        QueueTurn(true, "control-2");
        await WaitUntilAsync(() => gate.PendingCounts.Control == 2, "control-2 enqueued");

        gate.Exit(); // release the initial holder
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(order.SequenceEqual(new[] { "control-1", "control-2", "normal-1", "normal-2", "normal-3" }),
            $"control lane preempts queued normal backlog and keeps FIFO per lane: {string.Join(",", order)}");
        Assert(gate.PendingCounts is { Control: 0, Normal: 0 }, "queues drain after burst");
    }

    private static async Task ControlLaneStarvationCapAsync()
    {
        const int cap = 3;
        var gate = new ControlSendPriorityGate(maxConsecutiveControl: cap);
        await gate.EnterAsync(control: false, CancellationToken.None);

        var order = new List<string>();
        var tasks = new List<Task>();
        void QueueTurn(bool control, string label)
        {
            tasks.Add(Task.Run(async () =>
            {
                await gate.EnterAsync(control, CancellationToken.None);
                lock (order)
                {
                    order.Add(label);
                }
                gate.Exit();
            }));
        }

        // Queue one normal item first and enough control items to exceed the cap repeatedly.
        QueueTurn(false, "normal");
        await WaitUntilAsync(() => gate.PendingCounts.Normal == 1, "normal turn queued");
        for (var i = 0; i < cap * 3; i++) QueueTurn(true, "c" + i);
        await WaitUntilAsync(() => gate.PendingCounts.Control == cap * 3, "control turns queued");

        gate.Exit();
        await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        var normalIndex = order.IndexOf("normal");
        Assert(normalIndex >= 1 && normalIndex <= cap,
            $"normal turn is served within {cap} control turns even under continuous control load (index {normalIndex})");

        // When the normal queue is empty, control traffic never has to wait on the cap.
        var solo = new ControlSendPriorityGate(maxConsecutiveControl: 1);
        await solo.EnterAsync(false, CancellationToken.None);
        var soloTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await solo.EnterAsync(true, CancellationToken.None);
            solo.Exit();
        })).ToArray();
        solo.Exit();
        await Task.WhenAll(soloTasks).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(solo.PendingCounts.Control == 0, "control-only traffic flows without unnecessary blocking");
    }

    private static async Task TurnstileCancellationDoesNotLeakOrBlockAsync()
    {
        var gate = new ControlSendPriorityGate();
        await gate.EnterAsync(false, CancellationToken.None);
        using var cts = new CancellationTokenSource();
        var grantedOrder = new List<string>();
        var cancelledTurn = Task.Run(async () =>
        {
            try
            {
                await gate.EnterAsync(true, cts.Token);
                return "granted";
            }
            catch (OperationCanceledException)
            {
                return "cancelled";
            }
        });
        var normalOne = Task.Run(async () =>
        {
            await gate.EnterAsync(false, CancellationToken.None);
            lock (grantedOrder) grantedOrder.Add("normal-1");
            gate.Exit();
        });
        await WaitUntilAsync(() => gate.PendingCounts.Normal == 1, "normal-1 pending before normal-2");
        var normalTwo = Task.Run(async () =>
        {
            await gate.EnterAsync(false, CancellationToken.None);
            lock (grantedOrder) grantedOrder.Add("normal-2");
            gate.Exit();
        });

        await WaitUntilAsync(() => gate.PendingCounts is { Control: 1, Normal: 2 }, "queued turn and normal turns pending");
        cts.Cancel();
        Assert(await cancelledTurn.WaitAsync(TimeSpan.FromSeconds(5)) == "cancelled", "cancelled queued turn faults with cancellation");
        gate.Exit();
        await Task.WhenAll(normalOne, normalTwo).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(grantedOrder.SequenceEqual(new[] { "normal-1", "normal-2" }), "cancelled waiter never consumes a turn or blocks peers");
    }

    private static async Task ConnectionPriorityKeepsFramesAtomicAndSceneFifoAsync()
    {
        using var socket = new ControlledSocket();
        var connection = NewConnection(socket);
        var big = MakeTaggedPayload("BIG-0", 200 * 1024);
        var releaseFragment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fragmentOneEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.BeforeFragment = async index =>
        {
            if (index == 1)
            {
                fragmentOneEntered.TrySetResult();
                await releaseFragment.Task;
            }
        };

        // A 200 KiB scene-sized message splits into 4 x 64 KiB fragments and blocks on fragment #1 while
        // still holding _sendGate (mid-WebSocket-message).
        var bigSend = InvokeSendBytes(connection, big);
        await fragmentOneEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert(socket.ActiveWritesInFlight == 1, "big message write is in flight on the socket");

        var normalA = InvokeSendBytes(connection, "NORMAL-A"u8.ToArray());
        var normalB = InvokeSendBytes(connection, "NORMAL-B"u8.ToArray());
        var normalC = InvokeSendBytes(connection, "NORMAL-C"u8.ToArray());
        var pongSend = (Task<bool>)SendPongMethod.Invoke(connection, [424242.125, null])!;

        var priorityGate = GetPriorityGate(connection);
        await WaitUntilAsync(() =>
        {
            var pending = priorityGate.PendingCounts;
            return pending.Normal == 3 && pending.Control == 1;
        }, "normal and control senders queued while the first message is blocked mid-write");

        Assert(socket.Messages.Count == 0, "no message (and no pong) can complete before the in-progress message");
        releaseFragment.TrySetResult();

        await Task.WhenAll(bigSend, normalA, normalB, normalC, pongSend).WaitAsync(TimeSpan.FromSeconds(5));
        foreach (var task in new[] { bigSend, normalA, normalB, normalC })
            Assert(await task, "normal send completed on the wire");
        Assert(await pongSend, "pong send completed on the wire");

        var messages = socket.Messages;
        Assert(messages.Count == 5, $"expected five whole messages on the wire, got {messages.Count}");
        Assert(messages[0].Bytes.Length == big.Length && messages[0].Bytes.SequenceEqual(big) && messages[0].FragmentFlags.Count == 4,
            "in-progress 4-fragment message wrote contiguously with zero interleaved bytes from another message");
        Assert(messages[0].FragmentFlags.Take(3).All(f => (f & WebSocketMessageFlags.EndOfMessage) == 0)
            && (messages[0].FragmentFlags[3] & WebSocketMessageFlags.EndOfMessage) != 0,
            "only the last fragment of the big message carries EndOfMessage");

        using (var pongDoc = JsonDocument.Parse(messages[1].Bytes))
        {
            Assert(pongDoc.RootElement.GetProperty("type").GetString() == "pong", "control pong overtook queued normal backlog");
            Assert(pongDoc.RootElement.GetProperty("t0").GetDouble() == 424242.125, "priority pong preserves exact t0");
            Assert(!pongDoc.RootElement.TryGetProperty("mainThread", out _), "network pong omits null mainThread as before");
        }
        Assert(messages[1].FragmentFlags.Count == 1
            && (messages[1].FragmentFlags[0] & WebSocketMessageFlags.DisableCompression) != 0
            && (messages[1].FragmentFlags[0] & WebSocketMessageFlags.EndOfMessage) != 0,
            "pong is a single uncompressed EndOfMessage frame");

        Assert(Encoding.ASCII.GetString(messages[2].Bytes) == "NORMAL-A"
            && Encoding.ASCII.GetString(messages[3].Bytes) == "NORMAL-B"
            && Encoding.ASCII.GetString(messages[4].Bytes) == "NORMAL-C",
            "normal messages keep their original FIFO order behind control traffic");
        Assert(socket.ConcurrentWriteViolations == 0, "never two socket writes in flight concurrently");
    }

    private static async Task PongTEchoMatchesBrowserContractAsync()
    {
        using var socket = new ControlledSocket();
        var connection = NewConnection(socket);
        var clockToken = Math.Pow(2, 48) + 5; // mirrorClient reserves tokens at 2**48 above page clock
        var wakeToken = -987654321.25;        // negative wake/idle probe token
        var expected = new[] { 111.25, 222.5, wakeToken, clockToken };

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bigStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        socket.BeforeFragment = async index =>
        {
            if (index == 0)
            {
                bigStarted.TrySetResult();
                await hold.Task;
            }
        };
        var blocker = InvokeSendBytes(connection, MakeTaggedPayload("BLOCKER", 64 * 1024 + 16));
        await bigStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Storm of network probes while a bulk write is mid-flight: every distinct t0 must still get its
        // own pong echoing that exact t0 (never rewritten to the newest t0, never silently dropped).
        var pongTasks = expected.Select(t0 => (Task)SendPongMethod.Invoke(connection, [t0, null])!).ToArray();
        hold.TrySetResult();
        await Task.WhenAll(pongTasks.Append(blocker)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert(await socket.WaitForMessagesAsync(5, 5000), "blocker plus four pongs delivered");

        var clockSamples = new Dictionary<double, double> { [clockToken] = 1234.0 };
        var matchedTokens = new List<double>();
        var networkRttT0s = new List<double>();
        foreach (var message in socket.Messages)
        {
            if (message.Bytes.Length == 0 || message.Bytes[0] != (byte)'{') continue; // skip the BLOCKER filler
            using var doc = JsonDocument.Parse(message.Bytes);
            if (doc.RootElement.GetProperty("type").GetString() != "pong") continue;
            var t0 = doc.RootElement.GetProperty("t0").GetDouble();
            // Mirror mirrorClient.ts: clockSamples exact lookup first, then negative wake token, then RTT.
            if (clockSamples.Remove(t0)) { matchedTokens.Add(t0); continue; }
            if (t0 < 0)
            {
                if (t0 == wakeToken) matchedTokens.Add(t0);
                continue;
            }
            networkRttT0s.Add(t0);
        }

        Assert(networkRttT0s.Count == 2 && expected.Take(2).All(networkRttT0s.Contains),
            "each ordinary ping t0 was echoed exactly for performance.now() - t0 RTT math");
        Assert(matchedTokens.Count == 2 && matchedTokens.Contains(wakeToken) && matchedTokens.Contains(clockToken)
            && clockSamples.Count == 0,
            "negative wake token and exact clock-sample token matched by their own t0 without loss or substitution");
    }

    private static async Task MainThreadPingCoalescesAndKeepsExactT0Async()
    {
        using var socket = new ControlledSocket();
        var connection = NewConnection(socket);
        var priorEnqueue = GameDeferred.Enqueue;
        var posted = new List<Action>();
        try
        {
            if (!CouchCoopMod.HostExiting)
            {
                GameDeferred.Enqueue = work => { lock (posted) posted.Add(work); };
                Assert(connection.TryQueueMainThreadPing(1000.5), "first main-thread ping admitted");
                await WaitUntilAsync(() => { lock (posted) return posted.Count >= 1; }, "main-thread callback queued");
                bool deferredCaptured;
                lock (posted) deferredCaptured = posted.Count == 1;

                // While the first callback is queued and not yet run, duplicates and newer pings must NOT pile
                // up callbacks or background tasks.
                Assert(!connection.TryQueueMainThreadPing(2000.75), "newer main-thread ping coalesced while one is outstanding");
                Assert(!connection.TryQueueMainThreadPing(1000.5), "duplicate same-t0 main-thread ping coalesced");
                await Task.Delay(30);
                lock (posted) Assert(posted.Count == 1, "exactly one main-thread callback was posted");

                Action first;
                lock (posted) first = posted[0];
                first();
                Assert(await socket.WaitForMessagesAsync(1, 5000), "main-thread pong delivered after callback");
                lock (posted) Assert(posted.Count == 1, "coalesced pings never post late extra callbacks");

                Assert(connection.TryQueueMainThreadPing(2000.75), "slot reopens once the queued callback runs");
                await WaitUntilAsync(() => { lock (posted) return posted.Count >= 2; }, "second main-thread callback queued");
                Action second;
                lock (posted) second = posted[1];
                second();
                Assert(await socket.WaitForMessagesAsync(2, 5000), "second main-thread pong delivered");
                await Task.Delay(30);

                var pongs = new List<JsonElement>();
                foreach (var message in socket.Messages)
                {
                    using var doc = JsonDocument.Parse(message.Bytes);
                    if (doc.RootElement.GetProperty("type").GetString() == "pong") pongs.Add(doc.RootElement.Clone());
                }
                Assert(pongs.Count == 2, "exactly two pongs for two admitted main-thread probes");
                Assert(pongs[0].GetProperty("t0").GetDouble() == 1000.5 && pongs[0].GetProperty("mainThread").GetBoolean()
                    && pongs[1].GetProperty("t0").GetDouble() == 2000.75 && pongs[1].GetProperty("mainThread").GetBoolean(),
                    "each main-thread pong echoes its own exact t0 and mainThread:true bucket marker");
            }

            // Closed socket: never enqueue another main-thread probe.
            socket.CloseFromServer();
            int before;
            lock (posted) before = posted.Count;
            Assert(!connection.TryQueueMainThreadPing(3000.25), "closed socket refuses main-thread probe");
            lock (posted) Assert(posted.Count == before, "closed socket posts no deferred callback");
        }
        finally
        {
            List<Action> remaining;
            lock (posted) remaining = posted.ToList();
            try
            {
                foreach (var work in remaining) work();
            }
            finally
            {
                GameDeferred.Enqueue = priorEnqueue;
            }
        }
    }

    // --- Test plumbing ---

    private static readonly MethodInfo SendBytesMethod = typeof(CouchCoopWebSocketConnection)
        .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
        .Single(m => m.Name == "SendBytesAsync" && m.GetParameters().Length == 10);

    private static readonly MethodInfo SendPongMethod = typeof(CouchCoopWebSocketConnection)
        .GetMethod("SendPongAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Task<bool> InvokeSendBytes(CouchCoopWebSocketConnection connection, byte[] bytes)
        => (Task<bool>)SendBytesMethod.Invoke(connection,
            [bytes, CancellationToken.None, null, null, null, false, false, 0L, 0L, null])!;

    private static ControlSendPriorityGate GetPriorityGate(CouchCoopWebSocketConnection connection)
        => (ControlSendPriorityGate)typeof(CouchCoopWebSocketConnection)
            .GetField("_sendPriorityGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    private static CouchCoopWebSocketConnection NewConnection(WebSocket socket)
    {
        var runtime = new global::BrowserServerRouteTests.RecordingSpirectlRuntime();
        var factory = runtime.NewEnvelopeFactory();
        var connection = (CouchCoopWebSocketConnection)typeof(CouchCoopWebSocketConnection)
            .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single().Invoke(
                [factory, new ConcurrentDictionary<Guid, CouchCoopWebSocketConnection>(),
                    (Func<CouchCoopSceneObserver?>)(() => null), (Action)(() => { }), (Action)(() => { }),
                    (Action<bool>)(_ => { }), null, null, true, true, false, false,
                    new ConnectionArrivalLog(), null, null, null, null, null]);
        typeof(CouchCoopWebSocketConnection).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(connection, socket);
        return connection;
    }

    private static byte[] MakeTaggedPayload(string tag, int size)
    {
        var bytes = new byte[size];
        Array.Fill(bytes, (byte)0x5A);
        var prefix = Encoding.ASCII.GetBytes(tag + "\n");
        prefix.CopyTo(bytes, 0);
        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string label)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.ElapsedMilliseconds > 5000) throw new InvalidOperationException("Control send priority timeout: " + label);
            await Task.Delay(5);
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Control send priority: " + message);
    }

    private sealed class RecordedMessage
    {
        internal required byte[] Bytes { get; init; }
        internal required List<WebSocketMessageFlags> FragmentFlags { get; init; }
    }

    private sealed class ControlledSocket : WebSocket
    {
        private readonly object _sync = new();
        private readonly List<RecordedMessage> _messages = new();
        private readonly MemoryStream _current = new();
        private List<WebSocketMessageFlags> _currentFlags = new();
        private readonly SemaphoreSlim _messageSignal = new(0);
        private int _fragmentCount;
        private int _activeWrites;
        private WebSocketState _state = WebSocketState.Open;

        internal Func<int, Task>? BeforeFragment { get; set; }
        internal int ConcurrentWriteViolations { get; private set; }
        internal int ActiveWritesInFlight => Volatile.Read(ref _activeWrites);
        internal List<RecordedMessage> Messages { get { lock (_sync) return _messages.ToList(); } }
        internal void CloseFromServer() => _state = WebSocketState.Closed;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Closed;
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token)
            => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token)
            => throw new NotSupportedException();

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage,
            CancellationToken token)
            => RecordAsync(buffer.ToArray(), endOfMessage,
                endOfMessage ? WebSocketMessageFlags.EndOfMessage : WebSocketMessageFlags.None, token);

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType,
            WebSocketMessageFlags messageFlags, CancellationToken cancellationToken = default)
            => new(RecordAsync(buffer.ToArray(), (messageFlags & WebSocketMessageFlags.EndOfMessage) != 0, messageFlags,
                cancellationToken));

        private async Task RecordAsync(byte[] bytes, bool endOfMessage, WebSocketMessageFlags flags, CancellationToken token)
        {
            var index = Interlocked.Increment(ref _fragmentCount) - 1;
            if (Interlocked.Increment(ref _activeWrites) > 1) ConcurrentWriteViolations++;
            try
            {
                if (BeforeFragment is { } hook) await hook(index).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                lock (_sync)
                {
                    _current.Write(bytes, 0, bytes.Length);
                    _currentFlags.Add(flags);
                    if (endOfMessage)
                    {
                        _messages.Add(new RecordedMessage
                        {
                            Bytes = _current.ToArray(),
                            FragmentFlags = _currentFlags,
                        });
                        _current.SetLength(0);
                        _currentFlags = new List<WebSocketMessageFlags>();
                    }
                }

                if (endOfMessage) _messageSignal.Release();
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }

        internal async Task<bool> WaitForMessagesAsync(int count, int timeoutMs)
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            try
            {
                while (true)
                {
                    lock (_sync) { if (_messages.Count >= count) return true; }
                    await _messageSignal.WaitAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }
}
