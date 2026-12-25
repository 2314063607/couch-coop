using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Server;

internal static class CustomStreamRelayCacheTests
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "couchcoop-stream-relay-" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = Encoding.UTF8.GetBytes(new string('x', 10000));
            var hash = Convert.ToHexStringLower(SHA256.HashData(identity));
            using var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.SmallestSize, true)) gzip.Write(identity);
            var coded = packed.ToArray();
            var chunks = Encoding.ASCII.GetBytes($"{coded.Length:x}\r\n").Concat(coded).Concat("\r\n0\r\n\r\n"u8.ToArray()).ToArray();
            var response = "HTTP/1.1 200 OK\r\nContent-Encoding: gzip\r\nTransfer-Encoding: chunked\r\n\r\n"u8.ToArray().Concat(chunks).ToArray();
            using var upstream = new FixtureStream(response);
            using var browser = new FixtureStream(null);
            var requestBytes = Encoding.ASCII.GetBytes($"GET /render-stream/seat/resources/sha256/{hash} HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var request = await CouchCoopHttpRequest.TryReadAsync(new MemoryStream(requestBytes), default);
            await RenderStreamRelay.ForwardAsync(upstream, browser, request!, requestBytes, default, downloadCacheRoot: root);
            var path = StreamDownloadCache.Resolve(root, hash) ?? throw new Exception("Relay did not retain the resource.");
            if (!(await StreamDownloadCache.ReadVerifiedAsync(path, hash, default)).SequenceEqual(identity))
                throw new Exception("Relay retained chunk framing or compressed bytes.");
            if (!browser.Output.ToArray().AsSpan()[^chunks.Length..].SequenceEqual(chunks))
                throw new Exception("Capture changed the forwarded wire body.");

            var browserAccept = $"GET /render-stream/seat/resources/sha256/{hash} HTTP/1.1\r\nHost: localhost\r\nAccept-Encoding: gzip, deflate, br, zstd\r\n\r\n";
            var parsedBrowserAccept = await CouchCoopHttpRequest.TryReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(browserAccept)), default)
                ?? throw new Exception("Fixture request failed to parse.");
            var negotiatedHeader = Encoding.ASCII.GetString(RenderStreamRelay.UpstreamHeaderFor(parsedBrowserAccept, Encoding.ASCII.GetBytes(browserAccept)));
            if (!negotiatedHeader.Contains("\r\nAccept-Encoding: gzip\r\n", StringComparison.Ordinal)
                || negotiatedHeader.Contains("zstd", StringComparison.OrdinalIgnoreCase))
                throw new Exception("Hash GET did not negotiate gzip-only with upstream.");
            var wsRequest = $"GET /render-stream/seat/ws HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nAccept-Encoding: gzip, zstd\r\n\r\n";
            var parsedWs = await CouchCoopHttpRequest.TryReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(wsRequest)), default)
                ?? throw new Exception("WebSocket fixture request failed to parse.");
            if (!RenderStreamRelay.UpstreamHeaderFor(parsedWs, Encoding.ASCII.GetBytes(wsRequest))
                .SequenceEqual(Encoding.ASCII.GetBytes(wsRequest)))
                throw new Exception("WebSocket upgrade Accept-Encoding was modified.");

            // An unsupported coding (e.g. zstd if a custom upstream ignored negotiation) is forwarded to the
            // browser untouched and never saved as a bogus empty file in the host download catalog.
            var secondIdentity = Encoding.UTF8.GetBytes("uncached-zstd-body");
            var secondHash = Convert.ToHexStringLower(SHA256.HashData(secondIdentity));
            var zstdBody = new byte[] { 0x28, 0xb5, 0x2f, 0xfd, 1, 2, 3, 4 };
            var zstdResponse = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {zstdBody.Length}\r\nContent-Encoding: zstd\r\n\r\n").Concat(zstdBody).ToArray();
            using var zstdUpstream = new FixtureStream(zstdResponse);
            using var zstdBrowser = new FixtureStream(null);
            var zstdRequestBytes = Encoding.ASCII.GetBytes($"GET /render-stream/seat/resources/sha256/{secondHash} HTTP/1.1\r\nHost: localhost\r\n\r\n");
            var zstdRequest = await CouchCoopHttpRequest.TryReadAsync(new MemoryStream(zstdRequestBytes), default);
            await RenderStreamRelay.ForwardAsync(zstdUpstream, zstdBrowser, zstdRequest!, zstdRequestBytes, default, downloadCacheRoot: root);
            if (StreamDownloadCache.Resolve(root, secondHash) is not null)
                throw new Exception("Unsupported zstd wire body was persisted without decoding.");
            if (!zstdBrowser.Output.ToArray().AsSpan()[^zstdBody.Length..].SequenceEqual(zstdBody))
                throw new Exception("zstd wire body did not reach the browser unchanged.");
            Console.WriteLine("custom stream relay cache passed (chunked gzip identity, unchanged wire, gzip negotiation, zstd guard)");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    private sealed class FixtureStream(byte[]? input) : Stream
    {
        private readonly MemoryStream _input = new(input ?? []);
        internal MemoryStream Output { get; } = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (input is null) await Task.Delay(Timeout.Infinite, token);
            return await _input.ReadAsync(buffer, token);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => Output.WriteAsync(buffer, token);
        public override Task FlushAsync(CancellationToken token) => Task.CompletedTask;
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _input.Read(buffer, offset, count);
        public override void Write(byte[] buffer, int offset, int count) => Output.Write(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
