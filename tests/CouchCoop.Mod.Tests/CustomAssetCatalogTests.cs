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
            var streamBody = new byte[] { 5, 6, 7, 8 };
            var streamHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(streamBody));
            using var coded = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(coded, System.IO.Compression.CompressionLevel.SmallestSize, true))
                gzip.Write(streamBody);
            await StreamDownloadCache.SaveAsync(root, streamHash, coded.ToArray(), "gzip", default);
            var streamItems = StreamDownloadCache.List(root);
            if (streamItems is not [{ Bytes: 4 }] || streamItems[0].Key != "sha256/" + streamHash)
                throw new Exception("Stream catalog did not list decoded identity bytes.");
            await StreamDownloadCache.SaveAsync(root, new string('a', 64), streamBody, null, default);
            await StreamDownloadCache.SaveAsync(root, new string('a', 64), streamBody, "gzip", default);
            if (StreamDownloadCache.List(root).Length != 1 || StreamDownloadCache.Resolve(root, "../secret") is not null)
                throw new Exception("Stream cache accepted a bad hash.");
            Directory.CreateDirectory(Path.Combine(root, "sha256"));
            var texture = new byte[] { 9, 10 };
            var textureHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(texture));
            await File.WriteAllBytesAsync(Path.Combine(root, "sha256", textureHash + ".ktx2"), texture);
            var ordered = StreamDownloadCache.List(root);
            if (ordered.Length != 2 || ordered[0].Key != "sha256/" + streamHash)
                throw new Exception("Stream catalog omitted a prepared texture or did not prioritize live browser-stream bytes.");
            Directory.CreateDirectory(Path.Combine(root, "app", "render-stream"));
            var wasm = Enumerable.Repeat(System.Text.Encoding.UTF8.GetBytes("render-stream-wasm-"), 256)
                .SelectMany(value => value).ToArray();
            await File.WriteAllBytesAsync(Path.Combine(root, "app", "render-stream", "test.wasm"), wasm);
            var coreGlue = System.Text.Encoding.UTF8.GetBytes("console.log('render-stream-core');");
            var coreWasm = new byte[] { 0x00, 0x61, 0x73, 0x6d, 1, 2, 3, 4 };
            const string coreTree = "afdc09b104c9";
            var coreBuild = System.Text.Json.JsonSerializer.Serialize(new
            {
                schema = "render-stream-client-core/1",
                rs_core_tree = coreTree,
                wasm_sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(coreWasm)),
                wasm_bytes = coreWasm.Length
            });
            var coreGluePath = Path.Combine(root, "app", "render-stream", "rs_gsw_wasm_client.js");
            var coreWasmPath = Path.Combine(root, "app", "render-stream", "rs_gsw_wasm_bg.wasm");
            var coreBuildPath = Path.Combine(root, "app", "render-stream", "core-build");
            await File.WriteAllBytesAsync(coreGluePath, coreGlue);
            await File.WriteAllBytesAsync(coreWasmPath, coreWasm);
            await File.WriteAllTextAsync(coreBuildPath, coreBuild);
            await using (var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root), null!,
                preferredPort: 13341, resourceCacheRoot: root, streamDownloadRoot: root, isHeadlessClient: true, log: _ => { }))
            {
                var address = await server.StartAsync();
                using var client = new HttpClient { BaseAddress = address };
                using var catalog = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/custom/cache/catalog"));
                var catalogItems = catalog.RootElement.GetProperty("items").EnumerateArray().ToArray();
                var row = catalogItems.Single(item => item.GetProperty("url").GetString()!
                    .StartsWith("/custom/cache/res/", StringComparison.Ordinal));
                var downloaded = await client.GetByteArrayAsync(row.GetProperty("url").GetString());
                if (!downloaded.SequenceEqual(new byte[] { 1, 2, 3, 4 })) throw new Exception("Catalog HTTP route returned incorrect bytes");
                // Spine stills come from the persistent journal and verified cache blobs alone, so catalog
                // generation works even with envelopeFactory (and therefore GetSpineCatalog) unavailable.
                var routeStillKey = CouchCoop.Mod.Server.CouchCoopSpineClipProvider.BuildSpineKey(
                    "res://scenes/x.tscn", "Visuals", "attack", still: true);
                await cache.WriteAsync(routeStillKey, [31, 32, 33, 34, 35], "application/vnd.couchcoop.spine-clip");
                SpineStillKeyJournal.Remember(cache.RootPath!, routeStillKey);
                using (var withStill = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/custom/cache/catalog")))
                {
                    var stillRows = withStill.RootElement.GetProperty("items").EnumerateArray()
                        .Where(i => i.GetProperty("url").GetString()!.StartsWith("/spines/", StringComparison.Ordinal)).ToArray();
                    var rowKey = stillRows.Length == 1 ? stillRows[0].GetProperty("key").GetString() ?? "" : "";
                    if (stillRows.Length != 1 || stillRows[0].GetProperty("bytes").GetInt64() != 5
                        || !rowKey.StartsWith("/spines/scenes/x.tscn?anim=attack&b=", StringComparison.Ordinal)
                        || !rowKey.EndsWith("&node=Visuals&still=1", StringComparison.Ordinal))
                        throw new Exception("Catalog HTTP route did not list the journaled spine still without runtime catalog scan.");
                }
                var coreRow = catalogItems.Single(item => item.GetProperty("url").GetString()!
                    .StartsWith("/app/render-stream/rs_gsw_wasm_client.js?build=", StringComparison.Ordinal));
                if (coreRow.GetProperty("bytes").GetInt64() != coreGlue.Length
                    || !(await client.GetByteArrayAsync(coreRow.GetProperty("url").GetString())).SequenceEqual(coreGlue)
                    || !catalogItems.Any(item => item.GetProperty("key").GetString()
                        == $"/app/render-stream/core-build?build={coreTree}"))
                    throw new Exception("Catalog did not expose the render-stream core trio correctly.");
                var stale = await client.GetAsync("/custom/cache/res/" + hash + "?b=stale");
                if (stale.StatusCode != System.Net.HttpStatusCode.NotFound) throw new Exception("Catalog accepted a stale resource version");
                using var streamCatalog = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/custom/cache/catalog?renderer=stream"));
                var streamRows = streamCatalog.RootElement.GetProperty("items").EnumerateArray().ToArray();
                if (streamCatalog.RootElement.GetProperty("scope").GetString() != "host-cached-stream-resources"
                    || streamRows.Length != 5
                    || !streamRows[0].GetProperty("url").GetString()!.StartsWith("/app/render-stream/rs_gsw_wasm_client.js?build=", StringComparison.Ordinal))
                    throw new Exception("Stream HTTP catalog invalid.");
                if (!(await client.GetByteArrayAsync("/custom/cache/stream/" + streamHash)).SequenceEqual(streamBody))
                    throw new Exception("Stream HTTP route returned the coded body.");
                using (var gzipRequest = new HttpRequestMessage(HttpMethod.Get, "/app/render-stream/test.wasm"))
                {
                    gzipRequest.Headers.AcceptEncoding.ParseAdd("gzip");
                    using var gzipResponse = await client.SendAsync(gzipRequest);
                    if (!gzipResponse.Content.Headers.ContentEncoding.Contains("gzip")
                        || !gzipResponse.Headers.Vary.Contains("Accept-Encoding"))
                        throw new Exception("Static wasm route did not negotiate gzip compression.");
                    await using var compressed = await gzipResponse.Content.ReadAsStreamAsync();
                    await using var gunzip = new System.IO.Compression.GZipStream(compressed, System.IO.Compression.CompressionMode.Decompress);
                    using var decoded = new MemoryStream();
                    await gunzip.CopyToAsync(decoded);
                    if (!decoded.ToArray().SequenceEqual(wasm))
                        throw new Exception("Gzip static wasm route did not round-trip the file bytes.");
                }
                await File.WriteAllBytesAsync(StreamDownloadCache.Resolve(root, streamHash)!, [0, 0, 0, 0]);
                if ((await client.GetAsync("/custom/cache/stream/" + streamHash)).StatusCode != System.Net.HttpStatusCode.NotFound)
                    throw new Exception("Stream HTTP served corrupt bytes.");
            }
            File.Delete(Path.ChangeExtension(AssetDownloadCatalog.Resolve(cache.RootPath, hash)!, ".meta"));
            if (AssetDownloadCatalog.List(cache.RootPath, "test-version").Length != 0) throw new Exception("Catalog included an incomplete cache entry");

            await cache.WriteAsync("model://characters/IRONCLAD/icon", [11, 12, 13], "image/png");
            var iconItems = AssetDownloadCatalog.List(cache.RootPath, "test-version");
            const string expectedIconRoute = "/models/characters/IRONCLAD/icon?b=test-version";
            if (iconItems.Length != 1 || iconItems[0].Url != expectedIconRoute || iconItems[0].Key != expectedIconRoute || iconItems[0].Bytes != 3)
                throw new Exception("Catalog did not expose the cached model icon by its versioned route and key");

            // Pre-baked spine stills appear in the catalog under the exact canonical assetKey URL form.
            var stillBytes = new byte[] { 21, 22, 23, 24, 25 };
            var stillKey = CouchCoop.Mod.Server.CouchCoopSpineClipProvider.BuildSpineKey(
                "res://scenes/creature_visuals/ironclad.tscn", "Visuals", "attack", still: true);
            await cache.WriteAsync(stillKey, stillBytes, "application/vnd.couchcoop.spine-clip");
            var stillItem = SpineStillDownloadCatalog.TryBuildItem(
                cache.RootPath!, "test-version", "res://scenes/creature_visuals/ironclad.tscn", "Visuals", "attack");
            const string expectedStillUrl = "/spines/scenes/creature_visuals/ironclad.tscn?node=Visuals&anim=attack&still=1&b=test-version";
            const string expectedStillKey = "/spines/scenes/creature_visuals/ironclad.tscn?anim=attack&b=test-version&node=Visuals&still=1";
            if (stillItem is null || stillItem.Url != expectedStillUrl || stillItem.Key != expectedStillKey || stillItem.Bytes != 5)
                throw new Exception("Spine still catalog item did not match expected URL, canonical key, or cached length");
            // A material-variant still recorded in the journal must round-trip through its exact cache key.
            var matKey = CouchCoop.Mod.Server.CouchCoopSpineClipProvider.BuildSpineKey(
                "res://scenes/x.tscn", "Visuals", "hurt", still: true, mat: "a0c26fecf2008375");
            await cache.WriteAsync(matKey, stillBytes, "application/vnd.couchcoop.spine-clip");
            SpineStillKeyJournal.Remember(cache.RootPath!, matKey);
            SpineStillKeyJournal.Remember(cache.RootPath!, matKey);
            var matItem = SpineStillDownloadCatalog.TryBuildFromSpineKey(cache.RootPath!, "test-version", matKey);
            const string expectedMatKeyUrl = "/spines/scenes/x.tscn?anim=hurt&b=test-version&mat=a0c26fecf2008375&node=Visuals&still=1";
            if (matItem is null || matItem.Key != expectedMatKeyUrl || !matItem.Url.Contains("mat=a0c26fecf2008375&still=1&b=test-version", StringComparison.Ordinal))
                throw new Exception("Material-variant spine still journal item did not round-trip to canonical assetKey");
            SpineStillKeyJournal.Remember(cache.RootPath!, stillKey);
            var listedStills = new SpineStillDownloadCatalog().List(cache.RootPath!, "test-version");
            if (listedStills.Length < 2 || !listedStills.Any(i => i.Key == expectedStillKey) || !listedStills.Any(i => i.Key == expectedMatKeyUrl))
                throw new Exception("Journal-only spine still catalog did not list both journaled base and material stills");
            // Per-instance material hashes must stay bounded so they never crowd out stable material-free stills.
            for (var m = 0; m < 260; m++)
            {
                var extraMatKey = CouchCoop.Mod.Server.CouchCoopSpineClipProvider.BuildSpineKey(
                    "res://scenes/m.tscn", "Visuals", "idle", still: true, mat: m.ToString("x16"));
                await cache.WriteAsync(extraMatKey, stillBytes, "application/vnd.couchcoop.spine-clip");
                SpineStillKeyJournal.Remember(cache.RootPath!, extraMatKey);
            }
            var boundedList = new SpineStillDownloadCatalog().List(cache.RootPath!, "test-version");
            if (!boundedList.Any(i => i.Key == expectedStillKey) || boundedList.Count(i => i.Url.Contains("mat=")) > 256)
                throw new Exception("Material-variant spine stills were not bounded ahead of stable base stills");
            var retryKey = CouchCoop.Mod.Server.CouchCoopSpineClipProvider.BuildSpineKey(
                "res://scenes/x.tscn", "Visuals", "hurt", still: true, retry: true, mat: "a0c26fecf2008375");
            if (SpineStillDownloadCatalog.TryBuildFromSpineKey(cache.RootPath!, "test-version", retryKey) is not null)
                throw new Exception("Retry-only spine still key should not enter the predownload catalog");

            var staticFiles = new StaticSpaFileProvider(root);
            var coreItems = await AssetDownloadCatalog.ListRenderStreamCoreAsync(staticFiles);
            if (coreItems.Length != 3 || coreItems[0].Url != $"/app/render-stream/rs_gsw_wasm_client.js?build={coreTree}"
                || coreItems[0].Key != coreItems[0].Url || coreItems[0].Bytes != coreGlue.Length
                || coreItems[1].Url != $"/app/render-stream/rs_gsw_wasm_bg.wasm?build={coreTree}"
                || coreItems[1].Bytes != coreWasm.Length
                || coreItems[2].Url != $"/app/render-stream/core-build?build={coreTree}"
                || coreItems[2].Bytes != coreBuild.Length)
                throw new Exception("Render-stream core catalog items do not match the live URLs, keys, or lengths.");
            var originalBuild = await File.ReadAllTextAsync(coreBuildPath);
            await File.WriteAllTextAsync(coreBuildPath, originalBuild.Replace($"\"wasm_bytes\":{coreWasm.Length}", $"\"wasm_bytes\":{coreWasm.Length + 1}"));
            if ((await AssetDownloadCatalog.ListRenderStreamCoreAsync(staticFiles)).Length != 0)
                throw new Exception("Core catalog accepted a mismatched wasm byte count.");
            await File.WriteAllTextAsync(coreBuildPath, "{not-json");
            if ((await AssetDownloadCatalog.ListRenderStreamCoreAsync(staticFiles)).Length != 0)
                throw new Exception("Core catalog accepted malformed build metadata.");
            await File.WriteAllTextAsync(coreBuildPath, originalBuild);
            File.Delete(coreWasmPath);
            if ((await AssetDownloadCatalog.ListRenderStreamCoreAsync(staticFiles)).Length != 0)
                throw new Exception("Core catalog accepted a missing wasm file.");
            Console.WriteLine("custom asset catalog passed");
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
