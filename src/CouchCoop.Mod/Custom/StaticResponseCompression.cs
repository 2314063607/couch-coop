using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;

namespace CouchCoop.Mod.Custom;

/// <summary>Gzip for the static SPA payload, especially the multi-megabyte new-renderer core wasm.</summary>
internal static class StaticResponseCompression
{
    private const int MinimumBytes = 512;
    private const int MaxCachedEntries = 32;
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new(StringComparer.Ordinal);

    internal static bool ShouldCompress(string path, string contentType, int length)
    {
        if (length < MinimumBytes) return false;
        return path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)
            || string.Equals(contentType, "application/wasm", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
            || contentType.StartsWith("image/svg+xml", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool AcceptsGzip(string? acceptEncoding)
    {
        if (string.IsNullOrWhiteSpace(acceptEncoding)) return false;
        foreach (var part in acceptEncoding.Split(','))
        {
            var token = part.Trim();
            if (token.Length == 0) continue;
            var separator = token.IndexOf(';');
            var coding = (separator >= 0 ? token[..separator] : token).Trim();
            var quality = 1.0;
            if (separator >= 0)
            {
                foreach (var parameter in token[(separator + 1)..].Split(';'))
                {
                    var pair = parameter.Trim();
                    if (!pair.StartsWith("q=", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!double.TryParse(pair[2..], NumberStyles.Float, CultureInfo.InvariantCulture, out quality))
                        quality = 0;
                }
            }
            if (quality > 0 && (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase)
                || coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase)
                || coding == "*")) return true;
        }
        return false;
    }

    internal static byte[] Gzip(byte[] bytes, string cacheKey)
    {
        if (Cache.TryGetValue(cacheKey, out var cached)) return cached;
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(bytes, 0, bytes.Length);
        var compressed = output.ToArray();
        if (Cache.Count >= MaxCachedEntries) Cache.Clear();
        Cache[cacheKey] = compressed;
        return compressed;
    }
}
