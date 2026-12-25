using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using CouchCoop.Mod.Server;

internal static class CustomCompressionTests
{
    internal static async Task RunAsync()
    {
        await UpgradeResponseKeepsConnectionUpgradeAsync();
        if (!WebSocketCompression.Offered("permessage-deflate; client_max_window_bits")
            || WebSocketCompression.Offered(null) || WebSocketCompression.Offered("permessage-deflate; server_max_window_bits=10"))
            throw new Exception("Compression negotiation fallback failed");
        var compressed = await RunRelayAsync(true);
        var plain = await RunRelayAsync(false);
        if (compressed >= plain / 2) throw new Exception("Synthetic repetitive scene fixture did not shrink");
        Console.WriteLine($"custom compression passed: synthetic wire compressed={compressed} plain={plain}, reduction={100.0 * (1.0 - (double)compressed / plain):F1}%");
    }

    private static async Task UpgradeResponseKeepsConnectionUpgradeAsync()
    {
        var previous = HttpResponseWriter.CurrentConnection.Value;
        try
        {
            HttpResponseWriter.CurrentConnection.Value = new HttpResponseWriter.ConnectionPolicy();
            using var stream = new MemoryStream();
            await HttpResponseWriter.WriteRawAsync(stream, 101, "Switching Protocols",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Connection"] = "Upgrade",
                    ["Upgrade"] = "websocket",
                    ["Sec-WebSocket-Accept"] = "test"
                });
            var response = Encoding.ASCII.GetString(stream.ToArray());
            if (!response.Contains("Connection: Upgrade\r\n", StringComparison.Ordinal)
                || response.Contains("Connection: close\r\n", StringComparison.Ordinal))
            {
                throw new Exception("WebSocket 101 response was rewritten as an ordinary HTTP response");
            }
        }
        finally
        {
            HttpResponseWriter.CurrentConnection.Value = previous;
        }
    }
    internal static async Task RunBrowserFixtureAsync()
    {
        var bytes = await RunRelayAsync(true, true);
        if (bytes > 10000) throw new Exception("Browser fixture did not negotiate compression");
        Console.WriteLine($"browser compression fixture passed: wire={bytes}");
    }
    private static async Task<long> RunRelayAsync(bool compressed, bool externalBrowser = false)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(externalBrowser ? 60 : 30));
        using var native = new TcpListener(IPAddress.Loopback, 0);
        using var relay = new TcpListener(IPAddress.Loopback, externalBrowser ? 13342 : 0);
        native.Start(); relay.Start();
        var nativePort = ((IPEndPoint)native.LocalEndpoint).Port;
        var relayPort = ((IPEndPoint)relay.LocalEndpoint).Port;
        var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"x\":123.25,\"y\":88.5,\"vertices\":[0,1,2,3,4,5],\"color\":\"ffffff\"}", 4096)));
        var nativeTask = Task.Run(async () =>
        {
            using var peer = await native.AcceptTcpClientAsync(stop.Token);
            var stream = peer.GetStream();
            var request = (await CouchCoopHttpRequest.TryReadAsync(stream, stop.Token))!;
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(request.Header("Sec-WebSocket-Key") + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await HttpResponseWriter.WriteRawAsync(stream, 101, "Switching Protocols", new Dictionary<string,string>
                { ["Upgrade"]="websocket", ["Connection"]="Upgrade", ["Sec-WebSocket-Accept"]=accept }, cancellationToken:stop.Token);
            using var socket = WebSocketCompression.Create(stream, true, false);
            await socket.SendAsync(payload.AsMemory(0, 10000), WebSocketMessageType.Binary, false, stop.Token);
            await socket.SendAsync(payload.AsMemory(10000), WebSocketMessageType.Binary, true, stop.Token);
            await socket.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, stop.Token);
            var input = new byte[32];
            var received = await socket.ReceiveAsync(input.AsMemory(), stop.Token);
            if (received.MessageType != WebSocketMessageType.Text || Encoding.UTF8.GetString(input, 0, received.Count) != "ack")
                throw new Exception("Compression changed upstream input");
            received = await socket.ReceiveAsync(input.AsMemory(), stop.Token);
            if (received.MessageType == WebSocketMessageType.Close)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", stop.Token);
        }, stop.Token);
        CountingStream? counted = null;
        var relayTask = Task.Run(async () =>
        {
            using var peer = await relay.AcceptTcpClientAsync(stop.Token);
            counted = new CountingStream(peer.GetStream());
            var request = (await CouchCoopHttpRequest.TryReadAsync(counted, stop.Token))!;
            using var target = await RenderStreamRelay.ConnectUpstreamAsync(IPAddress.Loopback, nativePort, stop.Token);
            await RenderStreamRelay.ForwardAsync(target.GetStream(), counted, request,
                RenderStreamRelay.RequestHeader(request, "/render-stream", $"127.0.0.1:{nativePort}", "http://127.0.0.1"), stop.Token,
                enableDeflate: compressed);
        }, stop.Token);
        if (externalBrowser)
        {
            Console.WriteLine($"browser compression fixture ready: ws://127.0.0.1:{relayPort}/render-stream");
            await Task.WhenAll(nativeTask, relayTask);
            return counted!.Written;
        }
        using var browser = new ClientWebSocket();
        if (compressed) browser.Options.DangerousDeflateOptions = new WebSocketDeflateOptions
            { ClientContextTakeover = false, ServerContextTakeover = false };
        await browser.ConnectAsync(new Uri($"ws://127.0.0.1:{relayPort}/render-stream"), stop.Token);
        var buffer = new byte[4096];
        using var output = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await browser.ReceiveAsync(buffer.AsMemory(), stop.Token);
            if (result.MessageType != WebSocketMessageType.Binary) throw new Exception("Binary message type changed");
            output.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        if (!output.ToArray().SequenceEqual(payload)) throw new Exception("Compression changed decoded payload");
        result = await browser.ReceiveAsync(buffer.AsMemory(), stop.Token);
        if (result.MessageType != WebSocketMessageType.Text || Encoding.UTF8.GetString(buffer, 0, result.Count) != "hello")
            throw new Exception("Text message changed");
        await browser.SendAsync(Encoding.UTF8.GetBytes("ack"), WebSocketMessageType.Text, true, stop.Token);
        await browser.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", stop.Token);
        await Task.WhenAll(nativeTask, relayTask);
        return counted!.Written;
    }
    private sealed class CountingStream(Stream inner) : Stream
    {
        internal long Written;
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); Interlocked.Add(ref Written, count); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => await inner.ReadAsync(buffer, token);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
        { await inner.WriteAsync(buffer, token); Interlocked.Add(ref Written, buffer.Length); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
