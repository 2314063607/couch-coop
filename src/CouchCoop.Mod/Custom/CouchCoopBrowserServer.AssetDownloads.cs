using CouchCoop.Mod.Custom;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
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
            var items = AssetDownloadCatalog.List(root, version);
            await HttpResponseWriter.WriteJsonAsync(stream, System.Net.HttpStatusCode.OK,
                new { scope = "host-cached-resources", version, items, totalBytes = items.Sum(item => item.Bytes) }, token).ConfigureAwait(false);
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
