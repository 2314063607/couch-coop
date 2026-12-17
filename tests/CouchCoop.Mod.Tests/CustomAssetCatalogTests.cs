using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Server;

internal static class CustomAssetCatalogTests
{
    internal static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "couchcoop-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new SpirectlAssetBinaryCache(root);
            await cache.WriteAsync("res://images/example.png", [1, 2, 3, 4], "image/png");
            var items = AssetDownloadCatalog.List(cache.RootPath, "test-version");
            if (items is not [{ Bytes: 4 }] || !items[0].Url.EndsWith("?b=test-version")
                || !items[0].Key.StartsWith("legacy/test-version/res/")) throw new Exception("Catalog did not describe the cached resource");
            var hash = items[0].Key.Split('/')[^1];
            if (AssetDownloadCatalog.Resolve(cache.RootPath, hash) is null) throw new Exception("Catalog resource cannot be read");
            if (AssetDownloadCatalog.Resolve(cache.RootPath, "../../settings.save") is not null) throw new Exception("Catalog accepted traversal");
            await using (var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), null!,
                preferredPort: 13341, resourceCacheRoot: root, isHeadlessClient: true, log: _ => { }))
            {
                var address = await server.StartAsync();
                using var client = new HttpClient { BaseAddress = address };
                using var catalog = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/custom/cache/catalog"));
                var row = catalog.RootElement.GetProperty("items")[0];
                var downloaded = await client.GetByteArrayAsync(row.GetProperty("url").GetString());
                if (!downloaded.SequenceEqual(new byte[] { 1, 2, 3, 4 })) throw new Exception("Catalog HTTP route returned incorrect bytes");
                var stale = await client.GetAsync("/custom/cache/res/" + hash + "?b=stale");
                if (stale.StatusCode != System.Net.HttpStatusCode.NotFound) throw new Exception("Catalog accepted a stale resource version");
            }
            File.Delete(Path.ChangeExtension(AssetDownloadCatalog.Resolve(cache.RootPath, hash)!, ".meta"));
            if (AssetDownloadCatalog.List(cache.RootPath, "test-version").Length != 0) throw new Exception("Catalog included an incomplete cache entry");
            Console.WriteLine("custom asset catalog passed");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
