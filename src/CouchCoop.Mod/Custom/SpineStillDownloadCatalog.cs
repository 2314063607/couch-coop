using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.MirrorProtocol;
using Spirectl.Sts2.Core.Artifacts;

namespace CouchCoop.Mod.Custom;

/// <summary>Durable journal of still spine:// keys the host has served or prerendered, so predownload
/// also covers material/skin variants that cannot be derived offline.</summary>
internal static class SpineStillKeyJournal
{
    private const int MaxKeys = 50000;
    private static readonly object Gate = new();
    private static string? _loadedRoot;
    private static readonly HashSet<string> Keys = new(StringComparer.Ordinal);

    private static string FilePathFor(string root) => Path.Combine(root, "spine", "known-still-keys.txt");

    private static void EnsureLoadedLocked(string root)
    {
        if (string.Equals(_loadedRoot, root, StringComparison.Ordinal)) return;
        _loadedRoot = root;
        Keys.Clear();
        var path = FilePathFor(root);
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadAllLines(path))
            if (line.Contains("&still=", StringComparison.Ordinal) && Keys.Count < MaxKeys) Keys.Add(line);
    }

    public static void Remember(string? root, string spineKey)
    {
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(spineKey) || spineKey.Length > 2048
            || !spineKey.Contains("&still=", StringComparison.Ordinal)) return;
        try
        {
            lock (Gate)
            {
                EnsureLoadedLocked(root);
                if (Keys.Count >= MaxKeys || !Keys.Add(spineKey)) return;
                var path = FilePathFor(root);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.AppendAllText(path, spineKey + "\n", Encoding.UTF8);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public static string[] Snapshot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return [];
        lock (Gate)
        {
            try { EnsureLoadedLocked(root); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
            var result = new string[Keys.Count];
            Keys.CopyTo(result);
            return result;
        }
    }
}

/// <summary>Catalog of host-baked Spine stills (base prerender catalog plus remembered material variants)</summary>
/// intersected with complete SpineClipWire cache entries so predownload never triggers a bake.
internal sealed class SpineStillDownloadCatalog
{
    private readonly object _gate = new();
    private Task<IReadOnlyList<SpineCatalogEntrySnapshot>>? _entriesTask;
    private readonly ConcurrentDictionary<string, long> _verifiedLengths = new(StringComparer.Ordinal);

    public async Task<AssetDownloadCatalog.Item[]> ListAsync(
        string? root, string version, CouchCoopRuntimeHost? runtimeHost, CancellationToken token)
    {
        if (root is null) return [];
        var byKey = new Dictionary<string, AssetDownloadCatalog.Item>(StringComparer.Ordinal);

        IReadOnlyList<SpineCatalogEntrySnapshot> entries = [];
        if (runtimeHost is not null)
        {
            var entriesTask = GetEntriesTask(runtimeHost);
            try { entries = await entriesTask.WaitAsync(token).ConfigureAwait(false); }
            catch
            {
                lock (_gate) { if (ReferenceEquals(_entriesTask, entriesTask)) _entriesTask = null; }
            }
        }

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            var item = TryBuildItem(root, version, entry.SceneResPath, entry.NodePath, entry.AnimationName, _verifiedLengths);
            if (item is not null) byKey[item.Key] = item;
        }

        foreach (var knownKey in SpineStillKeyJournal.Snapshot(root))
        {
            token.ThrowIfCancellationRequested();
            var item = TryBuildFromSpineKey(root, version, knownKey, _verifiedLengths);
            if (item is not null) byKey[item.Key] = item;
        }

        var ordered = new List<AssetDownloadCatalog.Item>(byKey.Values);
        ordered.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        var result = new AssetDownloadCatalog.Item[Math.Min(50000, ordered.Count)];
        for (var i = 0; i < result.Length; i++) result[i] = ordered[i];
        return result;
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
        string spineKey;
        try { spineKey = CouchCoopSpineClipProvider.BuildSpineKey(sceneResPath, nodePath, anim, still: true); }
        catch (ArgumentException) { return null; }
        return TryBuildFromSpineKey(root, version, spineKey, verifiedCache);
    }

    internal static AssetDownloadCatalog.Item? TryBuildFromSpineKey(
        string root, string version, string spineKey, ConcurrentDictionary<string, long>? verifiedCache = null)
    {
        const string prefix = "spine://";
        if (!spineKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var qIdx = spineKey.IndexOf('?', StringComparison.Ordinal);
        if (qIdx <= prefix.Length) return null;
        var scene = spineKey.Substring(prefix.Length, qIdx - prefix.Length);
        if (!BrowserResourcePath.IsSafeRelative(scene)) return null;

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in spineKey.Substring(qIdx + 1).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = part[..eq];
            var v = part[(eq + 1)..];
            if (k is "node" or "anim" or "skin" or "mat" or "t" or "still") values[k] = v;
        }
        // One-shot recovery keys (skel/retry) never match a normal runtime request; skip them.
        if (!values.ContainsKey("still") || values.ContainsKey("skel")
            || spineKey.Contains("&retry=1", StringComparison.Ordinal)) return null;

        var urlQuery = new List<KeyValuePair<string, string>>();
        void Add(string name) { if (values.TryGetValue(name, out var val)) urlQuery.Add(new(name, val)); }
        Add("node"); Add("anim"); Add("skin"); Add("mat"); Add("still"); Add("t");
        urlQuery.Add(new("b", version));

        // Verify disk entry using the EXACT canonical spineKey hash.
        var hash = Hashing.Sha256Hex(spineKey);
        var binPath = Path.Combine(root, "spine", hash + ".bin");
        if (!File.Exists(binPath) || !File.Exists(Path.ChangeExtension(binPath, ".meta"))) return null;
        long bytes;
        if (verifiedCache is not null && verifiedCache.TryGetValue(hash, out var cachedBytes)) bytes = cachedBytes;
        else
        {
            try
            {
                var contentType = File.ReadAllText(Path.ChangeExtension(binPath, ".meta"));
                if (!string.Equals(contentType, SpineClipWire.ContentType, StringComparison.Ordinal)) return null;
                bytes = new FileInfo(binPath).Length;
                verifiedCache?.TryAdd(hash, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        }

        var urlPath = "/spines/" + string.Join('/', scene.Split('/').Select(Uri.EscapeDataString));
        var url = urlPath + "?" + string.Join('&', urlQuery.Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
        var sorted = new List<KeyValuePair<string, string>>(urlQuery);
        sorted.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
        var key = urlPath + "?" + string.Join('&', sorted.Select(p => UrlFormEncode(p.Key) + "=" + UrlFormEncode(p.Value)));
        return new AssetDownloadCatalog.Item(url, key, bytes);
    }

    private static string UrlFormEncode(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
        {
            if (b == 0x20) { sb.Append('+'); continue; }
            var ch = (char)b;
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')
                || ch is '*' or '-' or '.' or '_') sb.Append(ch);
            else sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }
}
