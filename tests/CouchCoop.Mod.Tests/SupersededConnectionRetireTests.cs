using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CouchCoop.Mod.Connections;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;

namespace CouchCoop.Mod.Tests;

/// <summary>
/// Superseded sessions' host coordination sockets are retired with a browser-visible close code 4001 /
/// reason <c>seat-superseded</c>, only the matching old session's socket closes, and the seat process itself
/// is left owned by the superseding session.
/// </summary>
internal static class SupersededConnectionRetireTests
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    public static async Task RunAsync()
    {
        await SupersedeCloseDelivers4001AndReasonAsync();
        await CloseSupersededConnectionsTouchesOnlyMatchingSessionAsync();
        RegistryNotificationIsolatedAndFiresWhenAlreadyHidden();
        await AllocationTakeoverRaisesEventAndSparesSeatAsync();
        Console.WriteLine("SupersededConnectionRetireTests: ok");
    }

    private static async Task SupersedeCloseDelivers4001AndReasonAsync()
    {
        await using var pair = await LoopbackPair.OpenAsync();
        using var handle = new BrowserSessionHandle(new BrowserSessionRegistry());
        var connection = NewConnection(pair.ServerSocket, handle);
        Assert(connection.SupersedeHandleId == handle.Id, "SupersedeHandleId reads the session handle id");

        await connection.CloseForSupersessionAsync().WaitAsync(TimeSpan.FromSeconds(4));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var result = await pair.Client.ReceiveAsync(new byte[256], timeout.Token);
        Assert(result.MessageType == WebSocketMessageType.Close, "client receives a WebSocket Close frame");
        Assert(pair.Client.CloseStatus == (WebSocketCloseStatus)4001, $"close status is 4001, got {pair.Client.CloseStatus}");
        Assert(pair.Client.CloseStatusDescription == "seat-superseded",
            $"close reason is seat-superseded, got '{pair.Client.CloseStatusDescription}'");

        // Idempotent: a second trigger never re-enters CloseOutputAsync or throws.
        await connection.CloseForSupersessionAsync().WaitAsync(TimeSpan.FromSeconds(2));
        try { await pair.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", timeout.Token); }
        catch { }
    }

    private static async Task CloseSupersededConnectionsTouchesOnlyMatchingSessionAsync()
    {
        await using var oldPair = await LoopbackPair.OpenAsync();
        await using var newPair = await LoopbackPair.OpenAsync();
        await using var unboundPair = await LoopbackPair.OpenAsync();
        using var oldHandle = new BrowserSessionHandle(new BrowserSessionRegistry());
        using var newHandle = new BrowserSessionHandle(new BrowserSessionRegistry());

        var oldConn = NewConnection(oldPair.ServerSocket, oldHandle);
        var newConn = NewConnection(newPair.ServerSocket, newHandle);
        var unboundConn = NewConnection(unboundPair.ServerSocket, null);

        Assert(unboundConn.SupersedeHandleId == Guid.Empty, "unbound connection exposes Guid.Empty");

        var closed = await CouchCoopWebSocketConnection.CloseSupersededConnectionsAsync(
            [oldConn, newConn, unboundConn], oldHandle.Id);
        Assert(closed == 1, $"exactly one matching socket closed, got {closed}");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var oldClose = await oldPair.Client.ReceiveAsync(new byte[256], timeout.Token);
        Assert(oldClose.MessageType == WebSocketMessageType.Close
            && oldPair.Client.CloseStatus == (WebSocketCloseStatus)4001
            && oldPair.Client.CloseStatusDescription == "seat-superseded", "old client saw 4001 seat-superseded");
        try { await oldPair.Client.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", timeout.Token); }
        catch { }

        var emptyClosed = await CouchCoopWebSocketConnection.CloseSupersededConnectionsAsync(
            [newConn, unboundConn], Guid.Empty);
        Assert(emptyClosed == 0, "Guid.Empty never retires unbound sockets");

        // Both surviving sockets still carry ordinary traffic in both directions.
        await AssertSocketStillAliveAsync(newPair, timeout.Token);
        await AssertSocketStillAliveAsync(unboundPair, timeout.Token);
    }

    private static async Task AssertSocketStillAliveAsync(LoopbackPair pair, CancellationToken token)
    {
        await pair.ServerSocket.SendAsync(Encoding.UTF8.GetBytes("alive"), WebSocketMessageType.Text, true, token);
        var buffer = new byte[64];
        var frame = await pair.Client.ReceiveAsync(buffer, token);
        Assert(frame.MessageType == WebSocketMessageType.Text
            && Encoding.UTF8.GetString(buffer, 0, frame.Count) == "alive", "surviving socket still serves text frames");
        await pair.Client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
    }

    private static void RegistryNotificationIsolatedAndFiresWhenAlreadyHidden()
    {
        var registry = new ConnectionRegistry();
        var seen = new List<Guid>();
        registry.SessionSuperseded += _ => throw new InvalidOperationException("faulty subscriber");
        registry.SessionSuperseded += seen.Add;

        var connectingId = Guid.NewGuid();
        registry.Connected(connectingId, "phone");
        registry.SupersedeSession(connectingId);
        Assert(seen.Contains(connectingId), "SupersedeSession notifies even outside LoadingView/Complete");

        var hiddenId = Guid.NewGuid();
        registry.Connected(hiddenId, "phone2");
        registry.BeginAttempt(hiddenId, ConnectionStage.LoadingView, automaticView: true);
        registry.Advance(hiddenId, ConnectionStage.LoadingView);
        registry.WithdrawAutomaticView(hiddenId); // marks the row Hidden
        registry.SupersedeSession(hiddenId);
        Assert(seen.Count(x => x == hiddenId) >= 1, "SupersedeSession notifies for already-Hidden rows");

        var notifiedDirect = Guid.NewGuid();
        registry.NotifySessionSuperseded(notifiedDirect);
        Assert(seen.Contains(notifiedDirect), "NotifySessionSuperseded reaches remaining subscribers past a throwing one");
    }

    private static async Task AllocationTakeoverRaisesEventAndSparesSeatAsync()
    {
        var oldPath = Environment.GetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable);
        var tempPath = Path.Combine(Path.GetTempPath(), $"couchcoop-supersede-test-{Guid.NewGuid():N}.json");
        Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable, tempPath);

        var s1 = Guid.NewGuid();
        var s2 = Guid.NewGuid();
        var s3 = Guid.NewGuid();
        var fired = new List<Guid>();
        Action<Guid> listener = id =>
        {
            if (id == s1 || id == s2 || id == s3) lock (fired) fired.Add(id);
        };
        var processes = new List<FakeSeatProcess>();
        HeadlessClientManager? manager = null;
        try
        {
            ConnectionRegistry.Shared.SessionSuperseded += listener;
            manager = new HeadlessClientManager(
                launcher: slot =>
                {
                    var process = new FakeSeatProcess(slot);
                    lock (processes) processes.Add(process);
                    return process;
                },
                readinessProbe: (_, _) => Task.FromResult(true),
                maxSeatsProbe: () => 3,
                registerProcessExit: false);

            var name = $"Sup{Guid.NewGuid():N}";
            var port1 = await manager.EnsureHeadlessAsync(s1, name, default);
            Assert(port1 is not null, "first session allocated a seat");

            // Mark the old session's registry row Hidden BEFORE takeover: closure must still trigger.
            ConnectionRegistry.Shared.Connected(s1, "test");
            ConnectionRegistry.Shared.BeginAttempt(s1, ConnectionStage.LoadingView, automaticView: true);
            ConnectionRegistry.Shared.WithdrawAutomaticView(s1);

            lock (fired) fired.Clear();
            var port2 = await manager.EnsureHeadlessAsync(s2, name, default);
            Assert(port2 == port1, "name-claim takeover reuses the same seat port");
            lock (fired) Assert(fired.Contains(s1) && !fired.Contains(s2),
                "name-claim takeover notified s1 (Hidden row) and did not notify new session s2");
            Assert(manager.Release(s1) is null, "old session release after takeover is a no-op (seat not killed)");

            // netId-bound takeover of the same slot by a third session.
            lock (fired) fired.Clear();
            var targetNetId = HeadlessClientManager.NetIdForPort(port1!.Value);
            var port3 = await manager.EnsureHeadlessAsync(
                s3, $"Other{Guid.NewGuid():N}", default, targetNetId: targetNetId);
            Assert(port3 == port1, "netId-bound takeover lands on the same seat port");
            lock (fired) Assert(fired.Contains(s2) && !fired.Contains(s3),
                "netId-bound takeover notified s2 and did not notify new session s3");
            Assert(manager.Release(s2) is null, "superseded s2 release after takeover is a no-op (seat not killed)");
            lock (processes)
                Assert(processes.Count == 1 && !processes[0].HasExited, "seat process survived both takeovers");
        }
        finally
        {
            ConnectionRegistry.Shared.SessionSuperseded -= listener;
            manager?.Dispose();
            ConnectionRegistry.Shared.Disconnected(s1);
            ConnectionRegistry.Shared.Disconnected(s2);
            ConnectionRegistry.Shared.Disconnected(s3);
            Environment.SetEnvironmentVariable(MultiplayerNameStore.PathEnvironmentVariable, oldPath);
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
        }
    }

    private static CouchCoopWebSocketConnection NewConnection(WebSocket socket, BrowserSessionHandle? session)
    {
        var connection = (CouchCoopWebSocketConnection)RuntimeHelpers.GetUninitializedObject(
            typeof(CouchCoopWebSocketConnection));
        SetField(connection, "_socket", socket);
        SetField(connection, "_session", session);
        return connection;
    }

    private static void SetField(object target, string name, object? value)
    {
        var field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Missing field {name}");
        field.SetValue(target, value);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception($"[SupersededConnectionRetireTests] FAILED: {message}");
    }

    private sealed class FakeSeatProcess(int id) : IHeadlessProcess
    {
        public int Id => id;
        public bool HasExited { get; private set; }
        public int ExitCode => 0;
        public bool RequestGracefulStop() { HasExited = true; return true; }
        public void Kill() => HasExited = true;
        public void Dispose() { }
    }

    /// <summary>A real loopback WebSocket pair on an ephemeral port (never a fixed port). Server pump owns the server socket.</summary>
    private sealed class LoopbackPair : IAsyncDisposable
    {
        public ClientWebSocket Client { get; }
        public WebSocket ServerSocket { get; }
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stop;
        private readonly Task _serverPump;

        private LoopbackPair(ClientWebSocket client, WebSocket serverSocket, TcpListener listener,
            CancellationTokenSource stop, Task serverPump)
        {
            Client = client;
            ServerSocket = serverSocket;
            _listener = listener;
            _stop = stop;
            _serverPump = serverPump;
        }

        public static async Task<LoopbackPair> OpenAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var socketSource = new TaskCompletionSource<WebSocket>(TaskCreationOptions.RunContinuationsAsynchronously);

            var pump = Task.Run(async () =>
            {
                try
                {
                    using var client = await listener.AcceptTcpClientAsync(stop.Token);
                    await using var stream = client.GetStream();
                    var headers = await ReadHeadersAsync(stream, stop.Token);
                    var key = headers.Split("Sec-WebSocket-Key: ", StringSplitOptions.None)[1]
                        .Split("\r\n", StringSplitOptions.None)[0].Trim();
                    var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                        key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                        + $"Sec-WebSocket-Accept: {accept}\r\n\r\n"), stop.Token);
                    using var serverSocket = WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(3));
                    socketSource.TrySetResult(serverSocket);
                    var buffer = new byte[1024];
                    while (!stop.IsCancellationRequested)
                    {
                        var frame = await serverSocket.ReceiveAsync(buffer, stop.Token);
                        if (frame.MessageType == WebSocketMessageType.Close)
                        {
                            if (serverSocket.State == WebSocketState.CloseReceived)
                                await serverSocket.CloseOutputAsync(serverSocket.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                    serverSocket.CloseStatusDescription, CancellationToken.None);
                            break;
                        }
                    }
                }
                catch
                {
                    // Teardown after the client received its close code or the test aborted the transport.
                }
            });

            var browser = new ClientWebSocket();
            await browser.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/ws"), stop.Token);
            var serverSocket = await socketSource.Task.WaitAsync(TimeSpan.FromSeconds(4));
            return new LoopbackPair(browser, serverSocket, listener, stop, pump);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            try { Client.Abort(); } catch { }
            Client.Dispose();
            try { _listener.Stop(); } catch { }
            try { await _serverPump.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            _stop.Dispose();
        }

        private static async Task<string> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
        {
            var buffer = new byte[16384];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count, 1), token);
                if (read == 0) break;
                count++;
                if (count >= 4 && buffer[count - 4] == '\r' && buffer[count - 3] == '\n'
                    && buffer[count - 2] == '\r' && buffer[count - 1] == '\n')
                {
                    return Encoding.ASCII.GetString(buffer, 0, count);
                }
            }
            throw new InvalidOperationException("WebSocket upgrade headers did not arrive");
        }
    }
}
