using System.Net.WebSockets;

namespace CouchCoop.Mod.Server;

/// <summary>
/// Server-initiated retirement of ONLY the host coordination socket belonging to a session that a newer
/// session has superseded on a seat. Sends close code 4001 ("seat-superseded") and never touches the seat
/// process itself (its <c>_sessionToSlot</c> binding has already moved to the new session, so the normal
/// disconnect teardown for this old session id finds no owned seat to release or detach).
/// </summary>
public sealed partial class CouchCoopWebSocketConnection
{
    internal const int SupersedeCloseCode = 4001;
    internal const string SupersedeCloseReason = "seat-superseded";
    private int _supersedeCloseStarted;

    internal Guid SupersedeHandleId => _session?.Id ?? Guid.Empty;

    /// <summary>
    /// Close this connection's socket with code 4001 / reason <c>seat-superseded</c> at most once.
    /// </summary>
    /// <remarks>
    /// Uses <see cref="WebSocket.CloseOutputAsync"/> rather than setting a close path that rewrites the status:
    /// the browser receives our exact Close frame (4001 + <c>seat-superseded</c>) and fires its <c>close</c>
    /// event with those values. We deliberately do NOT pre-close with <c>NormalClosure</c>; <c>_closing</c>
    /// only stops new stream/input work and does not change what <c>ReceiveLoopAsync</c> reports.
    /// </remarks>
    internal async Task CloseForSupersessionAsync()
    {
        if (Interlocked.Exchange(ref _supersedeCloseStarted, 1) != 0) return;
        _closing = true;
        await CloseSocketForSupersessionAsync(_socket).ConfigureAwait(false);
    }

    /// <summary>Match by live session handle id and start retirement on every matching connection. Never throws.</summary>
    internal static async Task<int> CloseSupersededConnectionsAsync(
        IEnumerable<CouchCoopWebSocketConnection> connections,
        Guid supersededSessionId)
    {
        if (supersededSessionId == Guid.Empty) return 0;
        var matches = connections
            .Where(connection => connection.SupersedeHandleId == supersededSessionId)
            .ToArray();
        if (matches.Length == 0) return 0;
        await Task.WhenAll(matches.Select(connection =>
        {
            try { return connection.CloseForSupersessionAsync(); }
            catch { return Task.CompletedTask; }
        })).ConfigureAwait(false);
        return matches.Length;
    }

    private static async Task CloseSocketForSupersessionAsync(WebSocket? socket)
    {
        if (socket is null) return;
        try
        {
            if (socket.State != WebSocketState.Open && socket.State != WebSocketState.CloseReceived) return;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(
                (WebSocketCloseStatus)SupersedeCloseCode,
                SupersedeCloseReason,
                deadline.Token).ConfigureAwait(false);
        }
        catch
        {
            // Retirement is best-effort and must never surface into a join or registry callback. A socket
            // whose close frame could not be written within 2s is aborted locally so its receive loop exits.
            try { socket.Abort(); }
            catch { }
        }
    }
}
