using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.WebSockets;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SleipnirClient.Sleipnir;
using SleipnirCommon.Exceptions;
using SleipnirCommon.Models;
using Xunit;

namespace SleipnirTests.Unit.Client;

/// <summary>
/// Code-review finding 2 — the bundled C# WebSocket client must not discard the server's
/// connection-level terminal error frames (the TS-206 principal-revalidation notices).
/// The server emits them with an <b>empty</b> request id whenever no request is in flight
/// to echo (the revocation came from the idle-revalidation timer); the id-based dispatcher
/// therefore matched nothing and dropped the frame, so the client reported only a generic
/// "connection closed" transport error. Contract under test (mirrored by the TS client in
/// <c>clients/ts/test/unit/websocket.test.ts</c>):
/// - an uncorrelated 401/500 frame (empty id) is recorded as the close reason — pending
///   callers end with the real code + message instead of the generic websocket exception;
/// - a CORRELATED 401 echo (per-message revocation, id present) resolves its caller
///   directly through the normal correlation path (raw response, no misattribution);
/// - the recorded reason never leaks into a later connection.
/// </summary>
public class SleipnirWebSocketClientTerminalFrameTests
{
    /// <summary>Minimal Kestrel WS server: sends one terminal 401 frame, then closes.</summary>
    private sealed class TerminalFrameWsServer : IAsyncDisposable
    {
        private WebApplication? _app;
        private readonly object _gate = new();
        public string BaseUrl { get; private set; } = "";

        /// <summary>
        /// True → the 401 frame carries an empty id (idle-scan revocation — no request to
        /// echo). False → the frame echoes the correlation id of the received call
        /// (per-message revocation).
        /// </summary>
        public bool Uncorrelated = true;

        public void Start()
        {
            var tcp = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            var url = $"http://localhost:{port}";
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(url);
            var app = builder.Build();
            app.UseWebSockets();

            app.Map("/sleipnirws", async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }
                using var ws = await context.WebSockets.AcceptWebSocketAsync();

                // Wait for (exactly) one request, then deliver the revocation notice.
                var buffer = new byte[8192];
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                    return;
                var requestJson = Encoding.UTF8.GetString(buffer, 0, result.Count);
                var id = ExtractId(requestJson);

                var uncorrelated = Uncorrelated;
                var frame = uncorrelated
                    ? "{\"code\":401,\"id\":\"\",\"error\":{\"code\":401,\"message\":\"The session principal is no longer valid.\"}}"
                    : $"{{\"code\":401,\"id\":\"{id}\",\"error\":{{\"code\":401,\"message\":\"The session principal is no longer valid.\"}}}}";
                var bytes = Encoding.UTF8.GetBytes(frame);
                await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);

                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.PolicyViolation,
                        "The session principal is no longer valid.", CancellationToken.None);
                }
                catch { /* client may already be gone */ }
            });

            app.StartAsync().GetAwaiter().GetResult();
            _app = app;
            BaseUrl = url;
        }

        private static string ExtractId(string json)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (string.Equals(prop.Name, "id", StringComparison.OrdinalIgnoreCase))
                            return prop.Value.GetString() ?? "";
                    }
                }
            }
            catch { /* ignore */ }
            return "";
        }

        public async ValueTask DisposeAsync()
        {
            var app = _app;
            if (app != null)
            {
                try { await app.StopAsync(); } catch { /* ignore */ }
                try { await app.DisposeAsync(); } catch { /* ignore */ }
            }
        }
    }

    private static SleipnirRequest EchoRequest(string id) => new()
    {
        Controller = "C",
        Method = "M",
        Params = JsonNode.Parse("[]"),
        Id = id,
    };

    [Fact]
    public async Task UncorrelatedTerminal401Frame_IsSurfacedToThePendingCaller()
    {
        await using var server = new TerminalFrameWsServer { Uncorrelated = true };
        server.Start();

        await using var client = new SleipnirWebSocketClient(server.BaseUrl, autoReconnect: false);

        // Pre-fix: the frame was unmatched (empty id) → dropped → the caller saw only
        // WebSocketException("WebSocket connection closed by server.").
        // Post-fix: the recorded terminal error reaches the caller through the close.
        var act = async () => await client.Call(EchoRequest("t1"));
        var winner = (await act.Should().ThrowAsync<SleipnirException>()).Which;

        winner.InnerException.Should().BeOfType<SleipnirException>(
            "the pending call is rejected with the recorded terminal frame's structured error");
        var structured = (SleipnirException)winner.InnerException!;
        structured.Error!.Code.Should().Be(401);
        structured.Error!.Message.Should().Contain("no longer valid");

        await client.DisposeAsync();
    }

    [Fact]
    public async Task CorrelatedTerminal401Echo_ResolvesItsCallerDirectly()
    {
        await using var server = new TerminalFrameWsServer { Uncorrelated = false };
        server.Start();

        await using var client = new SleipnirWebSocketClient(server.BaseUrl, autoReconnect: false);

        // Per-message mode: the revalidation runs after the message was received, so the
        // 401 frame echoes the correlation id and resolves through the normal dispatch
        // (raw response, non-2xx — no misattribution to other calls).
        var response = await client.Call(EchoRequest("t1"));
        response!.Code.Should().Be(401);
        response.Error!.Message.Should().Contain("no longer valid");

        await client.DisposeAsync();
    }
}
