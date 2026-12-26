using System.Linq;
using CouchCoop.Mod.Custom;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private readonly SpineStillDownloadCatalog _spineStillCatalog = new();

    private async Task HandleAssetDownloadAsync(Stream stream, CouchCoopHttpRequest request, CancellationToken token)
    {
        var root = new SpirectlAssetBinaryCache(resourceCacheRoot).RootPath;
        var version = CouchCoopAssetVersion.Token;
        if (request.Method != "GET")
        {
            await HttpResponseWriter.WriteBytesAsync(stream, 405, "Method Not Allowed", [], "text/plain", null, token).ConfigureAwait(false);
            return;
        }
        if (request.Path == "/custom/cache/catalog")
        {
            var isStream = request.QueryValues.GetValueOrDefault("renderer") == "stream";
            var coreItems = await AssetDownloadCatalog.ListRenderStreamCoreAsync(staticFiles, token).ConfigureAwait(false);
            AssetDownloadCatalog.Item[] items;
            if (isStream)
            {
                items = [.. coreItems, .. StreamDownloadCache.List(streamDownloadRoot ?? StreamDownloadCache.DefaultRoot)];
            }
            else
            {
                var classic = AssetDownloadCatalog.List(root, version);
                var spines = await _spineStillCatalog.ListAsync(root, version, envelopeFactory?.RuntimeHost, token).ConfigureAwait(false);
                items = new AssetDownloadCatalog.Item[coreItems.Length + classic.Length + spines.Length];
                Array.Copy(coreItems, 0, items, 0, coreItems.Length);
                Array.Copy(classic, 0, items, coreItems.Length, classic.Length);
                Array.Copy(spines, 0, items, coreItems.Length + classic.Length, spines.Length);
            }
            await HttpResponseWriter.WriteJsonAsync(stream, System.Net.HttpStatusCode.OK,
                new { scope = isStream ? "host-cached-stream-resources" : "host-cached-resources", version, items, totalBytes = items.Sum(item => item.Bytes) }, token).ConfigureAwait(false);
            return;
        }
        if (request.Path.StartsWith("/custom/cache/stream/", StringComparison.Ordinal))
        {
            var streamHash = request.Path["/custom/cache/stream/".Length..];
            var streamPath = StreamDownloadCache.Resolve(streamDownloadRoot ?? StreamDownloadCache.DefaultRoot, streamHash);
            try
            {
                if (streamPath is null) throw new IOException("Missing resource.");
                var body = await StreamDownloadCache.ReadVerifiedAsync(streamPath, streamHash, token).ConfigureAwait(false);
                await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", body, "application/octet-stream",
                    new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                await HttpResponseWriter.WriteBytesAsync(stream, 404, "Not Found", [], "text/plain", null, token).ConfigureAwait(false);
            }
            return;
        }
        var hash = request.Path["/custom/cache/res/".Length..];
        var path = request.QueryValues.GetValueOrDefault("b") == version ? AssetDownloadCatalog.Resolve(root, hash) : null;
        if (path is null)
        {
            await HttpResponseWriter.WriteBytesAsync(stream, 404, "Not Found", [], "text/plain", null, token).ConfigureAwait(false);
            return;
        }
        try
        {
            var bytes = await File.ReadAllBytesAsync(path, token).ConfigureAwait(false);
            var type = (await File.ReadAllTextAsync(Path.ChangeExtension(path, ".meta"), token).ConfigureAwait(false)).Trim();
            await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", bytes,
                type.Length == 0 ? "application/octet-stream" : type,
                new Dictionary<string, string> { ["Cache-Control"] = "public, max-age=31536000, immutable" }, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            await HttpResponseWriter.WriteBytesAsync(stream, 404, "Not Found", [], "text/plain", null, token).ConfigureAwait(false);
        }
    }
}
