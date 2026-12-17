using System.Text.RegularExpressions;

namespace CouchCoop.Mod.Custom;

internal static class AssetDownloadCatalog
{
    internal sealed record Item(string Url, string Key, long Bytes);
    internal static string? Resolve(string? root, string hash)
    {
        if (root is null || !Regex.IsMatch(hash, "^[a-f0-9]{64}$")) return null;
        var path = Path.Combine(root, "res", hash + ".bin");
        return File.Exists(path) && File.Exists(Path.ChangeExtension(path, ".meta")) ? path : null;
    }
    internal static Item[] List(string? root, string version)
    {
        if (root is null || !Directory.Exists(Path.Combine(root, "res"))) return [];
        return Directory.EnumerateFiles(Path.Combine(root, "res"), "*.bin")
            .Select(path => (Hash: Path.GetFileNameWithoutExtension(path), Path: path))
            .Where(row => Resolve(root, row.Hash) is not null)
            .OrderBy(row => row.Hash, StringComparer.Ordinal).Take(50000)
            .Select(row => new Item($"/custom/cache/res/{row.Hash}?b={Uri.EscapeDataString(version)}",
                $"legacy/{version}/res/{row.Hash}", new FileInfo(row.Path).Length)).ToArray();
    }
}
