using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.MirrorProtocol;
using Spirectl.Sts2.Core.Artifacts;

namespace CouchCoop.Mod.Custom;

/// <summary>
/// Lists host-baked single-frame Spine stills in the canonical cache download catalog.
/// Uses the exact scene/animation catalog the host's prerender job bakes, intersected with complete
/// SpineClipWire entries already in the binary cache, so predownload serves cached bytes without baking.
/// </summary>
internal sealed class SpineStillDownloadCatalog
{
    private readonly object _gate = new();
    private Task<IReadOnlyList<SpineCatalogEntrySnapshot>>? _entriesTask;
    // Keyed by the content key's SHA-256: once verified as a complete SpineClipWire blob, bytes/length are immutable.
    private readonly ConcurrentDictionary<string, long> _verifiedLengths = new(StringComparer.Ordinal);

    public async Task<AssetDownloadCatalog.Item[]> ListAsync(
        string? root, string version, CouchCoopRuntimeHost? runtimeHost, CancellationToken token)
    {
        if (root is null || runtimeHost is null) return [];
        var entriesTask = GetEntriesTask(runtimeHost);
        IReadOnlyList<SpineCatalogEntrySnapshot> entries;
        try { entries = await entriesTask.WaitAsync(token).ConfigureAwait(false); }
        catch
        {
            // A transient scene-scan failure must not permanently disable spine stills for this process.
            lock (_gate) { if (ReferenceEquals(_entriesTask, entriesTask)) _entriesTask = null; }
            return [];
        }

        var items = new List<AssetDownloadCatalog.Item>();
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var item = TryBuildItem(root, version, entry.SceneResPath, entry.NodePath, entry.AnimationName, _verifiedLengths);
            if (item is not null) items.Add(item);
        }
        return items.OrderBy(i => i.Key, StringComparer.Ordinal).Take(50000).ToArray();
    }

    private Task<IReadOnlyList<SpineCatalogEntrySnapshot>> GetEntriesTask(CouchCoopRuntimeHost runtimeHost)
    {
        lock (_gate)
        {
            return _entriesTask ??= Task.Run(() =>
            {
                var catalog = runtimeHost.GetSpineCatalog(new SpineCatalogRequestSnapshot());
                return (IReadOnlyList<SpineCatalogEntrySnapshot>)(catalog.Entries ?? Array.Empty<SpineCatalogEntrySnapshot>());
            });
        }
    }

    internal static AssetDownloadCatalog.Item? TryBuildItem(
        string root, string version, string sceneResPath, string? nodePath, string anim,
        ConcurrentDictionary<string, long>? verifiedCache = null)
    {
        if (string.IsNullOrWhiteSpace(sceneResPath)) return null;
        var scene = sceneResPath.StartsWith("res://", StringComparison.Ordinal)
            ? sceneResPath["res://".Length..] : sceneResPath;
        scene = scene.Trim().Trim('/');
        var animTrim = anim.Trim();
        var nodeTrim = nodePath?.Trim() ?? string.Empty;
        if (!BrowserResourcePath.IsSafeRelative(scene) || !BrowserResourcePath.IsSafeSelector(animTrim)
            || !BrowserResourcePath.IsSafeSelector(nodeTrim)) return null;

        string spineKey;
        try { spineKey = CouchCoopSpineClipProvider.BuildSpineKey(sceneResPath, nodeTrim.Length > 0 ? nodeTrim : null, animTrim, still: true); }
        catch (ArgumentException) { return null; }
        var hash = Hashing.Sha256Hex(spineKey);
        var binPath = Path.Combine(root, "spine", hash + ".bin");
        if (!File.Exists(binPath) || !File.Exists(Path.ChangeExtension(binPath, ".meta"))) return null;

        long bytes;
        if (verifiedCache is not null && verifiedCache.TryGetValue(hash, out var cachedBytes)) bytes = cachedBytes;
        else
        {
            try
            {
                var metaPath = Path.ChangeExtension(binPath, ".meta");
                using var reader = File.OpenText(metaPath);
                var contentType = reader.ReadToEnd();
                if (!string.Equals(contentType, SpineClipWire.ContentType, StringComparison.Ordinal)) return null;
                bytes = new FileInfo(binPath).Length;
                verifiedCache?.TryAdd(hash, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        var urlPath = "/spines/" + string.Join('/', scene.Split('/').Select(Uri.EscapeDataString));
        // Query order in url mirrors client spineClipUrl; key uses canonicalSearch() (sorted + URLSearchParams).
        var ordered = new List<KeyValuePair<string, string>>();
        if (nodeTrim.Length > 0) ordered.Add(new("node", nodeTrim));
        ordered.Add(new("anim", animTrim));
        ordered.Add(new("still", "1"));
        ordered.Add(new("b", version));
        var url = urlPath + "?" + string.Join('&', ordered.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));

        var canonical = ordered.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => UrlFormEncode(p.Key) + "=" + UrlFormEncode(p.Value));
        var key = urlPath + "?" + string.Join('&', canonical);
        return new AssetDownloadCatalog.Item(url, key, bytes);
    }

    // WHATWG application/x-www-form-urlencoded serializer used by URLSearchParams.toString().
    private static string UrlFormEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == 0x20) { sb.Append('+'); continue; }
            var ch = (char)b;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')
                || ch is '*' or '-' or '.' or '_')
            {
                sb.Append(ch);
            }
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
