using System.Text.RegularExpressions;
using CouchCoop.MirrorProtocol;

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
        if (root is null) return [];
        var versionParam = Uri.EscapeDataString(version);
        var items = new List<Item>();
        var resDirectory = Path.Combine(root, "res");
        if (Directory.Exists(resDirectory))
            items.AddRange(Directory.EnumerateFiles(resDirectory, "*.bin")
                .Select(path => (Hash: Path.GetFileNameWithoutExtension(path), Path: path))
                .Where(row => Regex.IsMatch(row.Hash, "^[a-f0-9]{64}$")
                    && File.Exists(Path.ChangeExtension(row.Path, ".meta")))
                .OrderBy(row => row.Hash, StringComparer.Ordinal).Take(50000)
                .Select(row => new Item($"/custom/cache/res/{row.Hash}?b={versionParam}",
                    $"legacy/{version}/res/{row.Hash}", new FileInfo(row.Path).Length)));

        // Character icons on the join roster are native <img> resources, so predownload them by their own
        // versioned /models/ URL (the exact key assetKey() and network.ts cache them under), not a res hash key.
        foreach (var characterId in CharacterIconIds)
        {
            var assetHash = Hashing.Sha256Hex($"model://characters/{characterId}/icon");
            var path = Path.Combine(root, "model", assetHash + ".bin");
            if (!File.Exists(path) || !File.Exists(Path.ChangeExtension(path, ".meta"))) continue;
            var route = $"/models/characters/{characterId}/icon?b={versionParam}";
            items.Add(new Item(route, route, new FileInfo(path).Length));
        }
        return items.ToArray();
    }

    private static readonly string[] CharacterIconIds =
    [
        "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER",
        "ironclad", "silent", "defect", "regent", "necrobinder"
    ];
}
