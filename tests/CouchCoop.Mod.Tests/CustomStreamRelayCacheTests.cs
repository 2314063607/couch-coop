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
            Console.WriteLine("custom stream relay cache passed (chunked gzip identity, unchanged wire)");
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
