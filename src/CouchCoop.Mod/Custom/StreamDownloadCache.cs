using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CouchCoop.Mod.Server;

namespace CouchCoop.Mod.Custom;

/// <summary>Identity bodies shared with the renderer's SHA-256 resource cache.</summary>
internal static class StreamDownloadCache
{
    internal const int MaxResourceBytes = 64 * 1024 * 1024;
    private const long MaxStoredBytes = 2L * 1024 * 1024 * 1024;
    private static readonly SemaphoreSlim Writer = new(1, 1);
    internal static string? DefaultRoot => CouchCoopCacheRoot.DefaultWritableTextureRoot();
    internal static bool ValidHash(string hash) => Regex.IsMatch(hash, "^[a-f0-9]{64}$");
    internal static string? RequestHash(string path) => Regex.Match(path, "/resources/sha256/([a-f0-9]{64})$") is { Success: true } match ? match.Groups[1].Value : null;
    internal static string? Resolve(string? root, string hash)
    {
        if (root is null || !ValidHash(hash)) return null;
        foreach (var extension in ResourceExtensions)
        {
            var directory = extension == ".bin" ? "browser-stream" : "sha256";
            var path = Path.Combine(root, directory, hash + extension);
            if (File.Exists(path) && new FileInfo(path).Length <= MaxResourceBytes) return path;
        }
        return null;
    }
    private static readonly string[] ResourceExtensions = [".bin", ".grt", ".ktx2", ".gom1", ".grm", ".grp"];
    internal static AssetDownloadCatalog.Item[] List(string? root)
    {
        if (root is null) return [];
        // One directory pass per extension, in Resolve's priority order. Probing every hash against every
        // extension turned a 9k-file cache into ~55k filesystem stats and made the catalog request take seconds.
        var byHash = new Dictionary<string, (int Priority, long Bytes)>(StringComparer.Ordinal);
        for (var priority = 0; priority < ResourceExtensions.Length; priority++)
        {
            var extension = ResourceExtensions[priority];
            var directory = Path.Combine(root, extension == ".bin" ? "browser-stream" : "sha256");
            if (!Directory.Exists(directory)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(directory); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var path in files)
            {
                var name = Path.GetFileName(path);
                if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) continue;
                var hash = Path.GetFileNameWithoutExtension(name);
                if (!ValidHash(hash) || byHash.ContainsKey(hash)) continue;
                long length;
                try { length = new FileInfo(path).Length; }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
                if (length > MaxResourceBytes) continue;
                byHash[hash] = (priority, length);
            }
        }
        // Keep browser-stream (.bin) entries first: when the full catalog exceeds the browser cache limit,
        // the client can retain the live stream resources and skip the lower-priority prepared variants.
        return byHash.OrderBy(row => row.Value.Priority).ThenBy(row => row.Key, StringComparer.Ordinal).Take(50000)
            .Select(row => new AssetDownloadCatalog.Item($"/custom/cache/stream/{row.Key}",
                $"sha256/{row.Key}", row.Value.Bytes)).ToArray();
    }
    internal static async Task<byte[]> ReadVerifiedAsync(string path, string hash, CancellationToken token)
    {
        var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
        if (bytes.Length > MaxResourceBytes || !Matches(bytes, hash)) throw new IOException("Invalid cached stream resource.");
        return bytes;
    }
    private static bool Matches(byte[] bytes, string hash) =>
        Convert.ToHexStringLower(SHA256.HashData(bytes)) == hash;

    internal static async Task SaveAsync(string? root, string hash, byte[] wireBody, string? coding, CancellationToken token)
    {
        if (root is null || !ValidHash(hash) || wireBody.Length > MaxResourceBytes) return;
        try
        {
            using var input = new MemoryStream(wireBody);
            using Stream? decoded = coding?.Trim().ToLowerInvariant() switch
            {
                null or "" or "identity" => input,
                "gzip" => new GZipStream(input, CompressionMode.Decompress),
                "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                _ => null
            };
            if (decoded is null) return;
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int read;
            while ((read = await decoded.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            {
                if (output.Length + read > MaxResourceBytes) return;
                output.Write(buffer, 0, read);
            }
            var bytes = output.ToArray();
            if (!Matches(bytes, hash)) return;
            await Writer.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var directory = Path.Combine(root, "browser-stream");
                Directory.CreateDirectory(directory);
                var target = Path.Combine(directory, hash + ".bin");
                if (File.Exists(target)) return;
                var files = new DirectoryInfo(directory).EnumerateFiles("*.bin").OrderBy(file => file.LastWriteTimeUtc).ToArray();
                var total = files.Sum(file => file.Length);
                foreach (var file in files)
                {
                    if (total + bytes.Length <= MaxStoredBytes) break;
                    total -= file.Length; file.Delete();
                }
                var temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
                    File.Move(temporary, target, overwrite: true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            finally { Writer.Release(); }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }
}
