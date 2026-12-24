using System.Net.WebSockets;
using System.Text;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Protocol;
using CouchCoop.MirrorProtocol.Envelopes;

namespace CouchCoop.Mod.Server;

public sealed partial class CouchCoopWebSocketConnection
{
    private Task SendEnvelopeAsync(BrowserEnvelope envelope)
        => SendBytesAsync([], CancellationToken.None, sessionEnvelope: envelope);

    // Admitted self-view pages get renderer state; only negotiated, requesting pages get credentials.
    private BrowserEnvelope WithRenderStream(BrowserEnvelope envelope)
    {
        if (!string.Equals(envelope.Type, "session", StringComparison.Ordinal)) return envelope;
        envelope = envelope with { HostNetworkMonitor = _isHeadlessClient ? null : true };
        if (!_isHeadlessClient) envelope = WithRenderStreamLan(envelope);
        if (!IsSelfRenderStreamPage) return envelope with { RenderStream = null, RendererState = null };
        // Read the input fence before the descriptor so an older snapshot cannot carry a newer revision.
        var presentation = Presentation;
        BrowserRendererStateDto RendererState(string state, string? reason, bool restored, string? streamSessionId = null)
            => new(state, reason, restored, presentation.Epoch, presentation.Ready, presentation.Width, presentation.Height,
                presentation.Revision, streamSessionId);
        if (_rendererPageReason is { } pageReason)
            return envelope with { RenderStream = null,
                RendererState = RendererState("failed", pageReason, _rendererSwapHost?.MirrorRestoreComplete ?? true) };
        if (_rendererSwapHost is not { } swap) return envelope with { RendererState = _fallbackRendererState };
        var captureSessionId = swap.StreamSessionId;
        var status = swap.RendererStatus;
        var relay = swap as IHotRenderStreamRelayHost;
        var descriptor = swap.WantsRenderStream(RendererPageId)
            ? _isHeadlessClient && Environment.GetEnvironmentVariable(StreamingSeatDescriptor.DirectEnvironmentVariable) == "1"
                ? StreamingSeatDescriptor.Build(status.Snapshot, _requestOrigin,
                    Environment.GetEnvironmentVariable, StreamingSeatDescriptor.CertificateCovers)
                : relay is { SupportsRenderStreamRelay: true } && _rendererProtocol2
                    ? StreamingSeatDescriptor.BuildRelayed(status.Snapshot, relay.RenderStreamSeatRoute)
                    : null
            : null;
        if (_isHeadlessClient && descriptor is not null
            && Audio.Seat.GrcAudioCue.CredentialFor(status.Snapshot?.Token) is { } audioToken)
            descriptor = descriptor with { Audio = new(audioToken) };
        return envelope with
        {
            RenderStream = descriptor,
            RendererState = RendererState(status.State, status.Reason, swap.MirrorRestoreComplete, captureSessionId),
        };
    }

    // On the HOST, every session carries the LAN streaming offer while a capture is configured. Before a join
    // it decides whether the page can choose the new renderer and whether its join asks for the stream.
    private BrowserEnvelope WithRenderStreamLan(BrowserEnvelope envelope)
    {
        if (_headlessManager is not { } manager) return envelope;
        var offer = manager.RenderStreamLanOffer(_requestOrigin);
        return envelope with
        {
            RenderStreamLan = offer is { } lan ? new BrowserRenderStreamLanDto(lan.WebTransport, lan.Tls, lan.Ws,
                (_rendererSwapHost as IHotRenderStreamRelayHost)?.SupportsRenderStreamRelay == true ? true : null) : null,
            RenderStreamUnavailableReason = manager.RenderStreamUnavailableReason,
        };
    }

    private Task SendResultAsync(BrowserActionResultEnvelope envelope)
        => SendBytesAsync(BrowserJson.SerializeToUtf8Bytes(envelope));

    private Task SendBytesAsync(byte[] bytes)
        => SendBytesAsync(bytes, CancellationToken.None);

    private async Task<bool> SendBytesAsync(byte[] bytes, CancellationToken cancellationToken,
        long? sceneGeneration = null, long? sceneWatchEpoch = null, BrowserEnvelope? sessionEnvelope = null, bool accessUpdate = false, bool sceneFull = false,
        long scenePresentationEpoch = 0, long scenePresentationRevision = 0, HandTargetDelivery? handTargets = null)
    {
        var socket = _socket;
        if (socket is null || socket.State != WebSocketState.Open)
        {
            return false;
        }

        await _sendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (handTargets is not null && !handTargets.IsAllowed()) return false;
            var watchEpoch = sceneWatchEpoch ?? -1;
            if (sceneGeneration is { } generation)
            {
                lock (_sceneLock)
                {
                    if (!AllowsSceneFrame(generation, watchEpoch, scenePresentationEpoch, scenePresentationRevision)) return false;
                }
            }
            BrowserEnvelope? sentSession = null;
            if (sessionEnvelope is not null || accessUpdate)
            {
                var state = AccessState;
                var access = new BrowserHostAccess(state.Allowed, state.Reason, state.Generation, state.SceneResetGeneration);
                sentSession = sessionEnvelope is not null ? WithRenderStream(sessionEnvelope) with { HostAccess = access } : null;
                bytes = sentSession is not null
                    ? BrowserJson.SerializeToUtf8Bytes(sentSession)
                    : BrowserJson.SerializeToUtf8Bytes(new BrowserHostAccessEnvelope("host-access", access));
            }
            if (socket.State == WebSocketState.Open)
            {
                const int fragmentBytes = 64 * 1024;
                // One linked deadline per message, re-armed before each fragment, instead of a fresh CTS and timer
                // per 64 KiB slice. Per-fragment timeout and caller cancellation semantics are unchanged.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                if (bytes.Length == 0)
                {
                    deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                    var flags = WebSocketCompression.FlagsForFrame(isFirstFragment: true, isEndOfMessage: true, byteCount: 0);
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, flags, deadline.Token).ConfigureAwait(false);
                }
                else
                {
                    for (var offset = 0; offset < bytes.Length; offset += fragmentBytes)
                    {
                        var count = Math.Min(fragmentBytes, bytes.Length - offset);
                        var flags = WebSocketCompression.FlagsForFrame(
                            isFirstFragment: offset == 0,
                            isEndOfMessage: offset + count == bytes.Length,
                            byteCount: count);
                        deadline.CancelAfter(HttpResponseWriter.NetworkWriteTimeout);
                        await socket.SendAsync(bytes.AsMemory(offset, count), WebSocketMessageType.Text, flags, deadline.Token).ConfigureAwait(false);
                    }
                }
                if (sceneFull && sceneGeneration is { } fullGeneration)
                {
                    lock (_sceneLock)
                    {
                        if (AllowsSceneFrame(fullGeneration, watchEpoch, scenePresentationEpoch, scenePresentationRevision))
                        {
                            Interlocked.Exchange(ref _fullPresentationEpoch, scenePresentationEpoch);
                            Interlocked.Exchange(ref _fullPresentationRevision, scenePresentationRevision);
                        }
                    }
                }
                if (sentSession is not null)
                    SyncHandTargets(sentSession.RenderStream is not null && sentSession.HostAccess is { Allowed: true } access
                        ? access.Generation : null);
                return true;
            }
            return false;
        }
        finally
        {
            _sendGate.Release();
        }
    }
}
