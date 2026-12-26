using System.Text.RegularExpressions;
using System.Text.Json;
using CouchCoop.MirrorProtocol;
using CouchCoop.Mod.Server;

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

    /// <summary>
    /// The new renderer's three boot-critical static files, when the shipped frontend contains a complete,
    /// self-consistent core build. URLs use the same build tree as renderStreamCoreConfig().
    /// </summary>
    internal static async Task<Item[]> ListRenderStreamCoreAsync(StaticSpaFileProvider staticFiles,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var buildFile = await staticFiles.TryReadExactAsync("/app/render-stream/core-build", cancellationToken).ConfigureAwait(false);
            if (buildFile is null) return [];
            using var document = JsonDocument.Parse(buildFile.Bytes);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("schema", out var schema) || schema.GetString() != "render-stream-client-core/1"
                || !root.TryGetProperty("rs_core_tree", out var treeValue) || treeValue.GetString() is not { } tree
                || !Regex.IsMatch(tree, "^[0-9a-f]{12}(-dirty)?$", RegexOptions.CultureInvariant)
                || !root.TryGetProperty("wasm_sha256", out var shaValue) || shaValue.GetString() is not { } sha
                || !Regex.IsMatch(sha, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant)
                || !root.TryGetProperty("wasm_bytes", out var bytesValue) || !bytesValue.TryGetInt64(out var wasmBytes)
                || wasmBytes <= 0)
                return [];
            var glueLength = staticFiles.TryGetExactLength("/app/render-stream/rs_gsw_wasm_client.js");
            var wasmLength = staticFiles.TryGetExactLength("/app/render-stream/rs_gsw_wasm_bg.wasm");
            if (glueLength is not > 0 || wasmLength is not > 0 || wasmLength != wasmBytes || buildFile.Bytes.Length <= 0)
                return [];
            var query = Uri.EscapeDataString(tree);
            Item Core(string name, long bytes)
            {
                var route = $"/app/render-stream/{name}?build={query}";
                return new Item(route, route, bytes);
            }
            return
            [
                Core("rs_gsw_wasm_client.js", glueLength.Value),
                Core("rs_gsw_wasm_bg.wasm", wasmLength.Value),
                Core("core-build", buildFile.Bytes.Length)
            ];
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return [];
        }
    }

    private static readonly string[] CharacterIconIds =
    [
        "IRONCLAD", "SILENT", "DEFECT", "REGENT", "NECROBINDER",
        "ironclad", "silent", "defect", "regent", "necrobinder"
    ];
}
