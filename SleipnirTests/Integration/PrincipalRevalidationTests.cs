using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using SleipnirHub.Extensions;
using SleipnirTests.Fixtures;
using SleipnirWebSocket;
using Xunit;

namespace SleipnirTests.Integration;

/// <summary>
/// TS-206 — WebSocket principal revalidation (opt-in
/// <see cref="SleipnirOptions.RevalidatePrincipal"/>). E2E against a real Kestrel host.
/// Proves the gap the hook closes: a WebSocket connection is authenticated once at the
/// handshake, so without the hook a revoked token / downgraded role keeps working on the
/// open connection until reconnect. With the hook:
/// - returning <c>null</c> → 401 frame + close 1008 PolicyViolation (the frame echoes
///   the correlation id of the message that triggered the revalidation — code-review
///   finding 2; uncorrelated only when no message is in flight, i.e. the idle path),
/// - returning a principal → replaces <c>HttpContext.User</c> (a downgraded role takes
///   effect on the next message; the connection stays open),
/// - a throwing hook → fail-closed (500 frame + close),
/// - <c>PrincipalRevalidationInterval</c> suppresses per-message revalidation.
/// </summary>
public class PrincipalRevalidationTests
{
    /// <summary>Shared mutable server-side state each test's hook closure reads/writes.</summary>
    private sealed class RevalidationState
    {
        public bool Revoked;
        public bool Downgraded;
        public int HookCalls;
    }

    private static async Task<(WebApplication App, string WsUrl)> BuildHostAsync(
        RevalidationState state,
        Func<HttpContext, RevalidationState, Task<ClaimsPrincipal?>> hook,
        Action<SleipnirOptions>? configure = null)
    {
        var options = new SleipnirOptions { RequireAuthentication = true };
        configure?.Invoke(options);
        // Wrap the test hook — an exception inside the test hook propagates to the
        // middleware as-is (that is the fail-closed contract under test).
        options.RevalidatePrincipal = ctx => hook(ctx, state);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSleipnir(options);
        builder.Services.AddAuthentication("Test")
            .AddScheme<TestAuthOptions, TestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseSleipnir();
        app.UseWebSockets();
        app.UseSleipnirWebSocket("/sleipnirws");
        await app.StartAsync();
        return (app, app.Urls.First().TrimEnd('/').Replace("http://", "ws://") + "/sleipnirws");
    }

    private static async Task<ClientWebSocket> ConnectAsync(string wsUrl)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {TestAuthHandler.ValidToken}");
        await ws.ConnectAsync(new Uri(wsUrl), CancellationToken.None);
        return ws;
    }

    private static Task SendAsync(ClientWebSocket ws, string frame)
        => ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(frame)),
            WebSocketMessageType.Text, true, CancellationToken.None);

    private static string Call(string method, string id, string paramName, string value)
        => JsonSerializer.Serialize(new
        {
            controller = "TestInvoker",
            method,
            id,
            @params = new object[] { new { parameterName = paramName, data = (object)value } }
        });

    private sealed record Frame(WebSocketCloseStatus? CloseStatus, JsonElement? Json);

    private static async Task<Frame> NextFrameAsync(ClientWebSocket ws)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None);
            if (result.MessageType == WebSocketMessageType.Close)
                return new Frame(result.CloseStatus, null);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return new Frame(null, JsonDocument.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)).RootElement.Clone());
        }
    }

    [Fact]
    public async Task RevokedPrincipal_Returns401Frame_AndClosesConnection()
    {
        var state = new RevalidationState();
        var (app, wsUrl) = await BuildHostAsync(state, (ctx, st) =>
        {
            st.HookCalls++;
            return Task.FromResult<ClaimsPrincipal?>(st.Revoked ? null : ctx.User);
        });
        await using var _ = app;
        using var ws = await ConnectAsync(wsUrl);

        // Before revocation: the hook revalidates per message (no interval) and keeps
        // the handshake principal → the call succeeds.
        await SendAsync(ws, Call("Echo", "r1", "message", "hello"));
        var ok = await NextFrameAsync(ws);
        ok.CloseStatus.Should().BeNull();
        ok.Json!.Value.GetProperty("code").GetInt32().Should().Be(200);
        state.HookCalls.Should().Be(1, "no interval → the hook revalidates every message");

        // "Lock the user" server-side; the NEXT message must not keep working —
        // the exact gap TS-206 reports (pre-fix: another 200 on the open connection).
        state.Revoked = true;
        await SendAsync(ws, Call("Echo", "r2", "message", "hello"));
        var revoked = await NextFrameAsync(ws);
        revoked.CloseStatus.Should().BeNull();
        revoked.Json!.Value.GetProperty("code").GetInt32().Should().Be(401);
        // Correlated echo (code-review finding 2): the revalidation runs before the frame
        // is parsed, but the inbound message is fully received — its id is extracted
        // up-front so the bundled clients' id-based dispatch resolves this frame.
        revoked.Json.Value.GetProperty("id").GetString().Should().Be("r2");
        revoked.Json.Value.GetProperty("error").GetProperty("message").GetString()
            .Should().Contain("no longer valid");

        // Then the framework closes the connection (fail-closed, not just an error).
        var closed = await NextFrameAsync(ws);
        closed.Json.Should().BeNull();
        closed.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
    }

    [Fact]
    public async Task ReplacedPrincipal_DowngradedRole_TakesEffectOnNextMessage_ConnectionStaysOpen()
    {
        var state = new RevalidationState();
        var (app, wsUrl) = await BuildHostAsync(state, (ctx, st) =>
        {
            st.HookCalls++;
            if (st.Downgraded)
            {
                // Fresh principal without the Admin role (e.g. re-resolved user store).
                var identity = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "test") }, "Test");
                return Task.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(identity));
            }
            return Task.FromResult<ClaimsPrincipal?>(ctx.User);
        });
        await using var _ = app;
        using var ws = await ConnectAsync(wsUrl);

        // Admin at the handshake → the role-gated method succeeds.
        await SendAsync(ws, Call("SecuredWithRole", "s1", "data", "x"));
        var ok = await NextFrameAsync(ws);
        ok.Json!.Value.GetProperty("code").GetInt32().Should().Be(200);

        // Demote the user server-side; the fresh principal replaces context.User.
        state.Downgraded = true;
        await SendAsync(ws, Call("SecuredWithRole", "s2", "data", "x"));
        var denied = await NextFrameAsync(ws);
        denied.Json!.Value.GetProperty("code").GetInt32().Should().Be(403,
            "the [SleipnirAuthorise(Role=\"Admin\")] check must bind against the revalidated principal");

        // Downgrade ≠ revoke: the (still authenticated) connection stays usable.
        await SendAsync(ws, Call("Echo", "s3", "message", "hello"));
        var stillAlive = await NextFrameAsync(ws);
        stillAlive.Json!.Value.GetProperty("code").GetInt32().Should().Be(200);
        state.HookCalls.Should().Be(3);
    }

    [Fact]
    public async Task ThrowingHook_FailsClosed()
    {
        var state = new RevalidationState();
        var (app, wsUrl) = await BuildHostAsync(state, (_, _) =>
        {
            state.HookCalls++;
            throw new InvalidOperationException("user-supplied revalidator exploded");
        });
        await using var _ = app;
        using var ws = await ConnectAsync(wsUrl);

        await SendAsync(ws, Call("Echo", "e1", "message", "hello"));
        var failed = await NextFrameAsync(ws);
        failed.Json!.Value.GetProperty("code").GetInt32().Should().Be(500,
            "a broken revalidator is an internal failure — and must NOT be bypassed");
        failed.Json.Value.GetProperty("error").GetProperty("message").GetString()
            .Should().Be("Principal revalidation failed.");
        // Correlated echo (code-review finding 2): the failing hook runs after the message
        // was received — the caller's pending request must resolve on this id.
        failed.Json.Value.GetProperty("id").GetString().Should().Be("e1");

        var closed = await NextFrameAsync(ws);
        closed.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
    }

    [Fact]
    public async Task RevalidationInterval_SuppressesPerMessageHook()
    {
        var state = new RevalidationState();
        var (app, wsUrl) = await BuildHostAsync(state, (ctx, st) =>
        {
            st.HookCalls++;
            return Task.FromResult<ClaimsPrincipal?>(ctx.User);
        }, options => options.PrincipalRevalidationInterval = TimeSpan.FromHours(1));
        await using var _ = app;
        using var ws = await ConnectAsync(wsUrl);

        // Interval starts at the (just authenticated) handshake — messages within the
        // hour must NOT re-trigger the hook (cheaper than per-message, documented cost:
        // a revocation window up to the interval length).
        await SendAsync(ws, Call("Echo", "i1", "message", "hello"));
        var ok1 = await NextFrameAsync(ws);
        ok1.Json!.Value.GetProperty("code").GetInt32().Should().Be(200);

        await SendAsync(ws, Call("Echo", "i2", "message", "hello"));
        var ok2 = await NextFrameAsync(ws);
        ok2.Json!.Value.GetProperty("code").GetInt32().Should().Be(200);

        state.HookCalls.Should().Be(0,
            "interval mode counts from the handshake — no per-message hook invocations");
    }

    [Fact]
    public async Task IdleConnection_UnderIntervalMode_RevocationDetectedWithoutInboundTraffic()
    {
        var state = new RevalidationState();
        var (app, wsUrl) = await BuildHostAsync(state, (ctx, st) =>
        {
            st.HookCalls++;
            return Task.FromResult<ClaimsPrincipal?>(st.Revoked ? null : ctx.User);
        }, options => options.PrincipalRevalidationInterval = TimeSpan.FromMilliseconds(300));
        await using var _ = app;
        using var ws = await ConnectAsync(wsUrl);

        // Code-review finding 1: the connection goes fully idle after the handshake —
        // no message ever arrives, so the receive-loop-only check (pre-fix) would never
        // revalidate and the events of a subscription would stream past the revocation.
        state.Revoked = true;

        // The 401 frame lands first (uncorrelated — no inbound message to echo), then
        // the close handshake.
        var frame = await NextFrameWithTimeoutAsync(ws, TimeSpan.FromSeconds(10));
        if (frame.Json != null)
        {
            frame.Json.Value.GetProperty("code").GetInt32().Should().Be(401);
            frame.Json.Value.GetProperty("id").GetString().Should().BeEmpty("idle — no inbound message to echo");
            frame = await NextFrameWithTimeoutAsync(ws, TimeSpan.FromSeconds(10));
        }
        frame.Json.Should().BeNull();
        frame.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation,
            "the idle revalidation timer must close the connection within its window");
        state.HookCalls.Should().BeGreaterThan(0, "the hook ran without any inbound message");
    }

    [Fact]
    public async Task IdleConnection_PerMessageMode_IdleScanDetectsRevocation()
    {
        var previousScanPeriod = SleipnirWebSocketMiddleware.IdleRevalidationScanPeriod;
        try
        {
            SleipnirWebSocketMiddleware.IdleRevalidationScanPeriod = TimeSpan.FromMilliseconds(200);

            var state = new RevalidationState();
            var (app, wsUrl) = await BuildHostAsync(state, (ctx, st) =>
            {
                st.HookCalls++;
                return Task.FromResult<ClaimsPrincipal?>(st.Revoked ? null : ctx.User);
            });
            await using var _ = app;
            using var ws = await ConnectAsync(wsUrl);

            // Per-message mode (no interval): the receive loop only revalidates between
            // messages — the idle scan must close the revoked, fully idle connection too.
            state.Revoked = true;

            var frame = await NextFrameWithTimeoutAsync(ws, TimeSpan.FromSeconds(10));
            if (frame.Json != null)
            {
                frame.Json.Value.GetProperty("code").GetInt32().Should().Be(401);
                frame = await NextFrameWithTimeoutAsync(ws, TimeSpan.FromSeconds(10));
            }
            frame.Json.Should().BeNull();
            frame.CloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation);
            state.HookCalls.Should().BeGreaterThan(0);
        }
        finally
        {
            SleipnirWebSocketMiddleware.IdleRevalidationScanPeriod = previousScanPeriod;
        }
    }

    private static async Task<Frame> NextFrameWithTimeoutAsync(ClientWebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), cts.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return new Frame(result.CloseStatus, null);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return new Frame(null, JsonDocument.Parse(Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length)).RootElement.Clone());
        }
    }
}
