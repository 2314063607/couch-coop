using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CouchCoop.Mod.Custom;

internal static class StaticCachePolicy
{
    internal static Dictionary<string, string> Headers(string path, byte[] bytes)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["ETag"] = "\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"",
            ["Cache-Control"] = Regex.IsMatch(path, @"-[A-Za-z0-9_-]{8,}\.(js|css)$")
                ? "public, max-age=31536000, immutable"
                : "public, max-age=0, must-revalidate"
        };
}
