using System.Net;
using CouchCoop.Mod.Connections;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopBrowserServer
{
    private async Task HandleStaticFileRouteAsync(
        Stream stream,
        CouchCoopHttpRequest request,
        IPAddress remoteAddress,
        CancellationToken cancellationToken)
    {
        var file = await staticFiles.TryOpenAsync(request.Path, cancellationToken).ConfigureAwait(false);
        if (file is null)
        {
            _arrivals.Record(remoteAddress, request.Path, ConnectionArrivalOutcome.NotFound,
                userAgent: request.Header("User-Agent"));
            await HttpResponseWriter.WriteJsonErrorAsync(stream, HttpStatusCode.NotFound, "not-found", "Route was not found.", cancellationToken).ConfigureAwait(false);
            return;
        }

        // THE SPA DOCUMENT — the one response that gets a visit id, and therefore the one that may never be
        // cached. Every other static file (the hashed bundle, the wasm, the icons) is byte-identical for every
        // device and keeps exactly the caching it had.
        if (VisitIdTag.IsHtml(file.ContentType))
        {
            var visitId = _arrivals.BeginVisit(remoteAddress, request.Header("User-Agent"), request.Path);
            var tagged = VisitIdTag.Inject(file.Bytes, visitId);
            if (_lifecycleDiagnostics is not null)
            {
                tagged = VisitIdTag.InjectMeta(tagged, _lifecycleDiagnostics.BeginVisitMeta());
            }
            if (SyntheticSeatPort is { } syntheticPort)
            {
                tagged = VisitIdTag.InjectMeta(tagged, $"<meta name=\"couchcoop-synthetic-seat\" content=\"{syntheticPort}\" />");
            }
            await HttpResponseWriter.WriteBytesAsync(
                stream,
                200,
                "OK",
                tagged,
                file.ContentType,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    // Without this the HTTP cache hands several devices the same id, and every arrival after
                    // the first is attributed to whichever device happened to fetch the document first.
                    ["Cache-Control"] = VisitIdTag.RequiredCacheControl
                },
                cancellationToken).ConfigureAwait(false);
            return;
        }

        var buildPinned = request.Path.StartsWith("/app/render-stream/", StringComparison.Ordinal)
            && request.QueryValues.ContainsKey("build");
        var headers = Custom.StaticCachePolicy.Headers(request.Path, file.Bytes, buildPinned);
        var compressible = Custom.StaticResponseCompression.ShouldCompress(request.Path, file.ContentType, file.Bytes.Length);
        if (compressible) headers["Vary"] = "Accept-Encoding";
        var gzip = compressible && Custom.StaticResponseCompression.AcceptsGzip(request.Header("Accept-Encoding"));
        if (gzip)
        {
            headers["Content-Encoding"] = "gzip";
            headers["ETag"] = headers["ETag"].TrimEnd('"') + "-gzip\"";
        }
        if (request.Header("If-None-Match") == headers["ETag"])
        {
            await HttpResponseWriter.WriteBytesAsync(stream, 304, "Not Modified", [], file.ContentType, headers, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (gzip)
        {
            var body = Custom.StaticResponseCompression.Gzip(file.Bytes, headers["ETag"] + ":" + file.Bytes.Length);
            await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", body, file.ContentType, headers, cancellationToken).ConfigureAwait(false);
            return;
        }
        await HttpResponseWriter.WriteBytesAsync(stream, 200, "OK", file.Bytes, file.ContentType, headers, cancellationToken).ConfigureAwait(false);
    }
}
