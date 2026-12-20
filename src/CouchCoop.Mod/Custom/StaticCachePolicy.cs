using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CouchCoop.Mod.Custom;

internal static class StaticCachePolicy
{
    private static readonly Regex HashedAsset = new(@"-[A-Za-z0-9_-]{8,}\.(js|mjs|css|wasm|png|webp|jpg|jpeg|svg|woff2?|ttf|otf|ico)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static Dictionary<string, string> Headers(string path, byte[] bytes)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["ETag"] = "\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"",
            ["Cache-Control"] = (path.StartsWith("/app/", StringComparison.Ordinal) || path.StartsWith("app/", StringComparison.Ordinal))
                && HashedAsset.IsMatch(path)
                ? "public, max-age=31536000, immutable"
                : "public, max-age=0, must-revalidate"
        };
}
