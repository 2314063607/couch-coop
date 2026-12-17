using System.Net.WebSockets;

namespace CouchCoop.Mod.Server;

internal static class WebSocketCompression
{
    internal const string Extension = "permessage-deflate; server_no_context_takeover; client_no_context_takeover";
    internal static bool Offered(string? extensions)
    {
        foreach (var offer in (extensions ?? "").Split(','))
        {
            var parts = offer.Split(';', StringSplitOptions.TrimEntries);
            if (!parts[0].Equals("permessage-deflate", StringComparison.OrdinalIgnoreCase)) continue;
            if (parts.Skip(1).All(part => part is "client_max_window_bits" or "client_max_window_bits=15"
                or "server_max_window_bits=15" or "server_no_context_takeover" or "client_no_context_takeover")) return true;
        }
        return false;
    }
    internal static WebSocket Create(Stream stream, bool server, bool compressed, string? protocol = null)
        => WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
        {
            IsServer = server, SubProtocol = protocol, KeepAliveInterval = TimeSpan.FromSeconds(30),
            DangerousDeflateOptions = compressed ? new WebSocketDeflateOptions
            {
                ServerContextTakeover = false, ClientContextTakeover = false,
                ServerMaxWindowBits = 15, ClientMaxWindowBits = 15
            } : null
        });
    internal static async Task BridgeAsync(Stream upstream, Stream browser, string? protocol, CancellationToken token)
    {
        using var source = Create(upstream, false, false, protocol);
        using var destination = Create(browser, true, true, protocol);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var down = CopyAsync(source, destination, stop.Token);
        var up = CopyAsync(destination, source, stop.Token);
        await Task.WhenAny(down, up).ConfigureAwait(false);
        stop.Cancel();
        try { await Task.WhenAll(down, up).ConfigureAwait(false); }
        catch (Exception error) when (error is OperationCanceledException or WebSocketException or IOException) { }
    }
    private static async Task CopyAsync(WebSocket source, WebSocket destination, CancellationToken token)
    {
        var buffer = new byte[32768];
        while (!token.IsCancellationRequested)
        {
            var received = await source.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close)
            {
                if (source.State == WebSocketState.CloseReceived)
                    await source.CloseOutputAsync(source.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                        source.CloseStatusDescription, token).ConfigureAwait(false);
                await destination.CloseOutputAsync(source.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                    source.CloseStatusDescription, token).ConfigureAwait(false);
                return;
            }
            await destination.SendAsync(buffer.AsMemory(0, received.Count), received.MessageType,
                received.EndOfMessage, token).ConfigureAwait(false);
        }
    }
}
