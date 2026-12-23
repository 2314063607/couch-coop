using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using CouchCoop.Mod.Custom;
using CouchCoop.Mod.Contracts;
using CouchCoop.Mod.Runtime;
using CouchCoop.Mod.Server;
using CouchCoop.Mod.Session;
using static TestAssert.InvalidOperation;

internal sealed partial class BrowserServerRouteTests
{
    internal static async Task RunHostNetworkAsync()
    {
        using var root = new TempStaticRoot();
        using var modePath = new EnvScope(CouchPlayModeStore.PathEnvironmentVariable, Path.Combine(root.Path, "mode.json"));
        CouchPlayModeStore.ResetForTests();
        try
        {
            Expect(CouchPlayModeStore.TrySet(CouchPlayMode.EveryScreen), "test mode persisted");
            var runtime = new RecordingSpirectlRuntime { Mode = RuntimeStateMode.SingleplayerAmbiguous };
            using var facts = runtime.InstallGameFacts();
            await using var server = new CouchCoopBrowserServer(new StaticSpaFileProvider(root.Path),
                new CapturingAssetAdapter(), runtime.NewEnvelopeFactory(), preferredPort: 0,
                hostBrowserAccess: new TestHostBrowserAccess(false), headlessManagerFactory: () => null);
            var uri = await server.StartAsync();
            using var socket = new ClientWebSocket();
            await socket.ConnectAsync(new UriBuilder(uri) { Scheme = "ws", Path = "/ws",
                Query = StreamingQuery.Replace("watch=1", "watch=0") }.Uri, CancellationToken.None);
            var session = await DrainConnectAsync(socket);
            Expect(session.GetProperty("hostNetworkMonitor").GetBoolean(), "host advertises diagnostics in existing session");
            var name = "Network-" + Guid.NewGuid().ToString("N")[..8];
            await SendJoinAsync(socket, "network-join", name);
            var before = HostNetworkMonitor.Shared.Read().Received;
            var payload = JsonSerializer.Serialize(new { type = "network-report", page = Guid.NewGuid().ToString("N"),
                http = 100, received = 200, sent = 50, rtt = 73, samples = 3, missed = 1, name = "spoofed" });
            await socket.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);
            await socket.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"ping\",\"t0\":-1000000000001}"),
                WebSocketMessageType.Text, true, CancellationToken.None);
            while (true)
            {
                using var message = JsonDocument.Parse(await ReadWsMessageAsync(socket));
                if (message.RootElement.GetProperty("type").GetString() != "pong") continue;
                Expect(message.RootElement.GetProperty("t0").GetDouble() == -1000000000001, "reserved diagnostic token echoed");
                break;
            }
            var snapshot = HostNetworkMonitor.Shared.Read();
            var row = snapshot.Rows.Single(value => value.Name == name);
            Expect(snapshot.Received == before + 300 && row.Sent == 50 && row.Rtt == 73,
                "real WebSocket routes report under joined identity, ignoring supplied name");
            await CloseWebSocketSilentlyAsync(socket);
            Expect(await WaitForAsync(() => !HostNetworkMonitor.Shared.Read().Rows.Single(value => value.Name == name).Connected),
                "transport teardown marks row disconnected");
            Console.WriteLine("host network WebSocket: negotiation, joined identity, pong and teardown passed");
        }
        finally { CouchPlayModeStore.ResetForTests(); }
    }
}
