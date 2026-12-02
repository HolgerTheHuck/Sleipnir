using System.Diagnostics;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SleipnirCommon;
using SleipnirCore.Services;
using SleipnirCore.Services.Helper;
using SleipnirCore.Tracing;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace SleipnirWebSocket;

/// <summary>
/// Middleware for a lightweight, custom WebSocket transport for Sleipnir.
/// Uses only standard WebSockets (RFC 6455) and JSON, so clients in
/// Java, JavaScript, Python or other languages can integrate easily.
/// </summary>
public class SleipnirWebSocketMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ISleipnirCore _sleipnirCore;
    private readonly ILogger<SleipnirWebSocketMiddleware>? _logger;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly SleipnirConnectionRegistry _connectionRegistry;
    private readonly SleipnirSubscriptionStore _subscriptionStore;

    public SleipnirWebSocketMiddleware(
        RequestDelegate next,
        ISleipnirCore sleipnirCore,
        SleipnirConnectionRegistry connectionRegistry,
        SleipnirSubscriptionStore subscriptionStore,
        ILogger<SleipnirWebSocketMiddleware>? logger = null)
    {
        _next = next;
        _sleipnirCore = sleipnirCore;
        _connectionRegistry = connectionRegistry;
        _subscriptionStore = subscriptionStore;
        _logger = logger;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            // Relaxed encoder: Data (JsonElement) is serialized raw — no
            // double-wrapping; UnsafeRelaxed also prevents `"`-escaping
            // in the envelope (ExposedDependencies strings, error messages).
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            // Write-only converter: DataBytes written raw to the wire via WriteRawValue →
            // no JsonDocument tree on the server (single-pass optimization).
            Converters = { new SleipnirResponseJsonConverter() }
        };
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            await _next(context);
            return;
        }

        // North-bound default-deny (security audit F9.1): reject the upgrade before the
        // socket is created when RequireAuthentication is on and the caller is
        // unauthenticated. WS has no per-method opt-out ([SleipnirAnonymous] only takes effect
        // in the invoker gate on REST); here the connection is the trust boundary.
        // Authentication must have populated HttpContext.User upstream
        // (reverse proxy / token middleware).
        if (_sleipnirCore.RequireAuthentication && !(context.User?.Identity?.IsAuthenticated ?? false))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
        _connectionRegistry.IncConnection();
        _logger?.LogInformation("WebSocket connection established: {ConnectionId}", context.Connection.Id);

        await HandleConnectionAsync(context, webSocket);
    }

    private const int MaxMessageSize = 1_048_576; // 1 MB

    /// <summary>
    /// Builds a correlated, JSON-RPC-free error frame as a real <see cref="SleipnirResponse"/>
    /// (Code + <see cref="SleipnirError"/> + Id) instead of an anonymous <c>{ code, data }</c>.
    /// R3: the previous anonymous frames carried the message in <c>data</c> and omitted
    /// <c>id</c>/<c>error</c>, so a C# client could not correlate them (strict dispatcher
    /// dropped the response → hang) and never surfaced the message as a <see cref="SleipnirException"/>.
    /// The <see cref="SleipnirResponseJsonConverter"/> serializes this to
    /// <c>{"code":...,"id":"...","error":{"code":...,"message":"..."}}</c> in one pass.
    /// </summary>
    private static SleipnirResponse BuildErrorFrame(int code, string message, string? id) => new()
    {
        Code = code,
        Id = id ?? string.Empty,
        Error = new SleipnirError { Code = code, Message = message, RequestId = id },
    };

    /// <summary>
    /// Extracts the correlation id up-front from an already-parsed request document. For a
    /// single request / subscribe / unsubscribe this is the top-level <c>id</c>; for a multi
    /// request it is the first element's <c>id</c> (the client correlates the batch response
    /// array on its first element). Case-insensitive (a C# PascalCase client sends
    /// <c>Id</c>/<c>Requests</c>, a JS/TS client <c>id</c>/<c>requests</c>). Returns
    /// <c>null</c> when no id is present (e.g. a malformed/unparseable request).
    /// </summary>
    private static string? ExtractCorrelationId(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;

        string? topId = null;
        bool hasRequests = false;
        JsonElement requestsEl = default;
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                topId = prop.Value.GetString();
            else if (prop.Name.Equals("requests", StringComparison.OrdinalIgnoreCase))
            {
                hasRequests = true;
                requestsEl = prop.Value;
            }
        }

        if (!string.IsNullOrEmpty(topId)) return topId;

        // Multi: fall back to the first request's id.
        if (hasRequests && requestsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var first in requestsEl.EnumerateArray())
            {
                foreach (var prop in first.EnumerateObject())
                {
                    if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.String)
                        return prop.Value.GetString();
                }
                break; // only the first element
            }
        }
        return null;
    }

    private async Task HandleConnectionAsync(HttpContext context, WebSocket webSocket)
    {
        // Phase 3: per-connection subscription manager for events.
        var subscriptions = new SleipnirSubscriptionManager(webSocket, _sleipnirCore, _connectionRegistry, _subscriptionStore, _jsonOptions, _logger);
        // TS-206: per-connection revalidation state. Starts at "now" (monotonic — the
        // handshake just authenticated; re-evaluating within the first interval window
        // would be redundant work). A wall-clock-based start would let a backward
        // clock step suppress all later checks.
        var guard = new PrincipalGuard();

        // TS-206 (code-review finding 1): revalidation must not depend on inbound
        // traffic. An idle-but-subscribed connection under the receive-loop-only check
        // would keep streaming events past a revocation indefinitely (per-message
        // mode) or up to the interval past it. The idle run re-checks the principal
        // without any inbound message and closes the connection on revocation.
        using var revalidationCts = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var revalidationLoop = StartIdleRevalidationLoopAsync(context, subscriptions, guard, revalidationCts.Token);
        try
        {
            var buffer = new byte[1024 * 4];

            while (webSocket.State == WebSocketState.Open)
            {
                // Accumulate bytes (do not decode per chunk) — otherwise multi-byte
                // characters get corrupted at chunk boundaries (A2).
                using var messageStream = new MemoryStream();
                WebSocketReceiveResult result;

                do
                {
                    result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), context.RequestAborted);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                        return;
                    }

                    if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                    {
                        messageStream.Write(buffer, 0, result.Count);

                        if (messageStream.Length > MaxMessageSize)
                        {
                            await SendErrorAsync(subscriptions, 400, "Message too large.", null);
                            return;
                        }
                    }
                }
                while (!result.EndOfMessage);

                if (messageStream.Length == 0)
                    continue;

                var message = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                if (string.IsNullOrWhiteSpace(message))
                    continue;

                // TS-206 (principal revalidation): re-check the handshake principal before
                // the message is dispatched. Null hook (default) is a no-op; a revoked
                // principal or a failing hook closes the connection (fail-closed).
                if (_sleipnirCore.RevalidatePrincipal is not null)
                {
                    // Code-review finding 2: the message is fully received before the
                    // revalidation runs, so extract its correlation id up-front and echo it
                    // on a terminal 401/500 frame — the bundled C#/TS clients resolve frames
                    // by id and would otherwise drop an uncorrelated revocation notice and
                    // surface only the generic connection-closed error. Cost: one extra
                    // small parse per message, only when the hook is set.
                    try
                    {
                        using var probe = JsonDocument.Parse(message);
                        guard.LastMessageId = ExtractCorrelationId(probe.RootElement);
                    }
                    catch (JsonException)
                    {
                        // Malformed message — a terminal frame for it stays uncorrelated
                        // (not avoidable: there is no reliable id to echo).
                    }

                    if (!await RevalidatePrincipalAsync(context, subscriptions, guard))
                        return;
                }

                await ProcessMessageAsync(context, webSocket, message, subscriptions);
            }
        }
        finally
        {
            // Stop the idle revalidation loop before the cleanup — it must not run the
            // hook against a disposed subscription manager.
            revalidationCts.Cancel();
            if (revalidationLoop is not null)
            {
                try { await revalidationLoop; }
                catch { /* the loop observes the cancel; anything else is logged inside it */ }
            }

            // Auto-cleanup: dispose all subscriptions on disconnect.
            await subscriptions.DisposeAsync();
            _connectionRegistry.DecConnection();
        }
    }

    /// <summary>
    /// Message sent in the 401 error frame when the revalidation hook revoked the
    /// principal (return <c>null</c>).
    /// </summary>
    private const string PrincipalRevokedMessage = "The session principal is no longer valid.";

    /// <summary>
    /// Message sent in the 500 error frame when the revalidation hook itself threw
    /// (fail-closed — the connection must not continue on a principal of unknown validity).
    /// </summary>
    private const string PrincipalRevalidationFailedMessage = "Principal revalidation failed.";

    /// <summary>
    /// TS-206 (opt-in principal revalidation): a WebSocket connection is authenticated
    /// once at the handshake — the host's authentication middleware does not run again
    /// during the connection, so a token revoked, a session deleted, or an admin role
    /// downgraded afterwards would keep its rights until the client reconnects. With
    /// <see cref="ISleipnirCore.RevalidatePrincipal"/> set, this hook re-checks the
    /// principal before every dispatched message (or — when
    /// <see cref="ISleipnirCore.PrincipalRevalidationInterval"/> is set — only on the
    /// first check after the interval has elapsed since the last run or the handshake),
    /// plus on the idle-revalidation timer (<see cref="StartIdleRevalidationLoopAsync"/>).
    /// Contract:
    /// <list type="bullet"><item><c>null</c> → revoked: a 401 error frame (echoing the
    /// last inbound correlation id when a message was received — see the
    /// <see cref="PrincipalGuard.LastMessageId"/> rationale) plus a close with
    /// <see cref="WebSocketCloseStatus.PolicyViolation"/>.</item>
    /// <item>a principal → replaces <c>HttpContext.User</c> for the rest of the
    /// connection (a downgraded role takes effect on the next message).</item>
    /// <item>an exception in user code → fail-closed: 500 error frame + close.</item></list>
    /// Runs between messages on the receive loop and on the idle timer, so it can run
    /// concurrently with a dispatch of the other site: the <c>context.User</c> swap is
    /// an atomic reference replacement (a concurrently dispatching call binds against
    /// either the old or the new principal), and the terminal close is single-shot via
    /// the <see cref="PrincipalGuard.TerminalGate"/>. The old receive-loop-only
    /// scheduling was code-review finding 1: an idle connection never revalidated.
    /// <c>SleipnirCore</c> reads the fresh <c>context.User</c>, so calls, subscribes,
    /// resubscribes and batch requests all bind against the revalidated principal.
    /// Default (hook unset) is a no-op — the 1.1.x handshake-only behavior. See
    /// <c>SECURITY.md</c>.
    /// </summary>
    private async Task<bool> RevalidatePrincipalAsync(
        HttpContext context,
        SleipnirSubscriptionManager subscriptions,
        PrincipalGuard guard)
    {
        var revalidate = _sleipnirCore.RevalidatePrincipal;
        if (revalidate == null) return true;

        // A terminal close already issued by the other caller — do not re-run the hook.
        if (guard.TerminalStarted) return false;

        // Interval mode: only re-run when the interval has elapsed since the last run
        // (or since the handshake). Measured monotonically (Stopwatch — finding 5): a
        // backward wall-clock step would make an elapsed computation negative and
        // suppress every later check, stretching the effective revocation window far
        // past the configured interval. null/≤ 0 → per-message mode (run every message).
        if (_sleipnirCore.PrincipalRevalidationInterval is { } interval
            && interval > TimeSpan.Zero
            && Stopwatch.GetElapsedTime(guard.LastRevalidated) < interval)
            return true;

        ClaimsPrincipal? replacement;
        try
        {
            replacement = await revalidate(context);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex,
                "Principal revalidation threw — closing WebSocket connection {ConnectionId} (fail-closed).",
                context.Connection.Id);
            await CloseOnPrincipalAsync(guard, subscriptions, context, 500, PrincipalRevalidationFailedMessage);
            return false;
        }

        if (replacement == null)
        {
            _logger?.LogInformation(
                "Principal revalidation revoked the connection {ConnectionId} — closing.",
                context.Connection.Id);
            await CloseOnPrincipalAsync(guard, subscriptions, context, 401, PrincipalRevokedMessage);
            return false;
        }

        context.User = replacement;
        guard.LastRevalidated = Stopwatch.GetTimestamp();
        return true;
    }

    /// <summary>
    /// Single-shot terminal close sequence (TS-206): terminal error frame + flush +
    /// close, triggered by either the receive loop (per-message/interval check) or the
    /// idle revalidation timer. The first caller wins — the gate makes the second a
    /// no-op, so the two loops cannot interleave two error frames or two close attempts
    /// on the shared socket. The error frame echoes the last inbound correlation id
    /// (<see cref="PrincipalGuard.LastMessageId"/>, usually <c>null</c> on the idle
    /// path where no message is pending).
    /// </summary>
    private async Task CloseOnPrincipalAsync(
        PrincipalGuard guard,
        SleipnirSubscriptionManager subscriptions,
        HttpContext context,
        int code,
        string message)
    {
        lock (guard.TerminalGate)
        {
            if (guard.TerminalStarted) return;
            guard.TerminalStarted = true;
        }
        // Code-review finding 6: the terminal frame must not ride the droppable event send
        // queue — under a saturated queue (BoundedChannelFullMode.DropOldest), concurrent
        // event pumps can evict it between enqueue and TryComplete. FlushAndCloseAsync
        // carries it in the send loop's reserved post-drain state: the loop drains the
        // frames already queued, then sends the terminal frame directly, then closes —
        // no event frame can follow it (post-complete pump writes fail with
        // ChannelClosedException).
        var terminalFrame = JsonSerializer.Serialize(BuildErrorFrame(code, message, guard.LastMessageId), _jsonOptions);
        await subscriptions.FlushAndCloseAsync(terminalFrame, WebSocketCloseStatus.PolicyViolation, message, context.RequestAborted);
    }

    /// <summary>
    /// TS-206 per-connection revalidation state, shared by the receive loop and the
    /// idle-revalidation timer loop (the middleware is a long-lived singleton — no
    /// instance fields may carry per-connection state). <see cref="LastRevalidated"/> is
    /// a monotonic <see cref="Stopwatch"/> timestamp, never a wall-clock value (code
    /// review finding 5: a backward system-clock step would make
    /// <c>UtcNow - last</c> negative and suppress every later check, stretching the
    /// effective revocation window far past the configured interval). The two sites may
    /// run concurrently, so a <see cref="LastRevalidated"/> overwrite from the other site
    /// is allowed to race benignly — both writers only ever advance a successful
    /// revalidation or keep the previous value.
    /// </summary>
    private sealed class PrincipalGuard
    {
        /// <summary>
        /// Monotonic timestamp (<see cref="Stopwatch.GetTimestamp"/>) of the last
        /// successful revalidation — of the handshake when no check has run yet.
        /// </summary>
        public long LastRevalidated = Stopwatch.GetTimestamp();

        /// <summary>
        /// Correlation id of the most recently received inbound message (code review
        /// finding 2), echoed on a terminal 401/500 revocation frame so the bundled
        /// clients' id-based dispatch resolves it instead of dropping the frame and
        /// surfacing only the generic connection-closed error. <c>null</c> while idle
        /// (no inbound message to echo) or when the last message was malformed.
        /// </summary>
        public volatile string? LastMessageId;

        /// <summary>
        /// Single-shot gate for the terminal close sequence — the second caller
        /// (<see cref="CloseOnPrincipalAsync"/>) is a no-op.
        /// </summary>
        public readonly object TerminalGate = new();

        /// <summary>Set under <see cref="TerminalGate"/> when the terminal close began.</summary>
        public bool TerminalStarted;
    }

    /// <summary>
    /// Idle-revalidation scan period for per-message mode (hook set, no interval
    /// configured). The receive loop alone revalidates only between messages, so a
    /// subscribed-but-idle connection would survive a revocation forever (code review
    /// finding 1); this scan bounds the idle gap at the cost of at most one hook
    /// invocation per period per idle connection. Interval mode ticks at the configured
    /// interval instead. Internal so the test suite can shrink it.
    /// </summary>
    internal static TimeSpan IdleRevalidationScanPeriod { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Starts the idle-revalidation timer (code review finding 1): re-checks the
    /// principal periodically even when no message arrives, and closes the connection on
    /// revocation / hook failure. Returns <c>null</c> when the hook is unset (no
    /// revalidation at all — the 1.1.x handshake-only behavior). Tick period: the
    /// configured <see cref="ISleipnirCore.PrincipalRevalidationInterval"/> in interval
    /// mode, <see cref="IdleRevalidationScanPeriod"/> in per-message mode. The
    /// monotonic elapsed gate in <see cref="RevalidatePrincipalAsync"/> still applies —
    /// a message-triggered run postpones the next hook invocation by its own timestamp,
    /// so the worst-case revocation detection latency in interval mode is up to ~2× the
    /// configured interval (documented in <c>SECURITY.md</c>).
    /// </summary>
    /// <remarks>
    /// The loop lives on <paramref name="ct"/> (linked to <c>RequestAborted</c>) — the
    /// receive loop's <c>finally</c> cancels it before disposing the subscription
    /// manager. A terminal close issued here also ends the receive loop: the send loop
    /// performs the close handshake and the pending <c>ReceiveAsync</c> consequently
    /// completes/aborts.
    /// </remarks>
    private Task? StartIdleRevalidationLoopAsync(
        HttpContext context,
        SleipnirSubscriptionManager subscriptions,
        PrincipalGuard guard,
        CancellationToken ct)
    {
        if (_sleipnirCore.RevalidatePrincipal is null)
            return null;

        var tick = _sleipnirCore.PrincipalRevalidationInterval is { } interval && interval > TimeSpan.Zero
            ? interval
            : IdleRevalidationScanPeriod;

        return Task.Run(async () =>
        {
            try
            {
                using var timer = new PeriodicTimer(tick);
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (!await RevalidatePrincipalAsync(context, subscriptions, guard))
                        return; // terminal close issued — the receive loop exits via the socket close
                }
            }
            catch (OperationCanceledException) { /* connection closed/aborted, or host shutdown */ }
            catch (ObjectDisposedException) { /* socket torn down during the close handshake */ }
        }, CancellationToken.None);
    }

    private async Task ProcessMessageAsync(HttpContext context, WebSocket webSocket, string message, SleipnirSubscriptionManager subscriptions)
    {
        // R3: extract the correlation id once, up-front, so every downstream error frame
        // (validation, batch-cap, catch-all) can carry it back to the awaiting caller.
        // Stays null when the JSON is unparseable — the catch-all then sends id="" (an
        // uncorrelated error, unavoidable for a malformed request).
        string? id = null;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            id = ExtractCorrelationId(root);

            // Phase 3: subscribe/unsubscribe detection (kind field). Without kind → call (v1.0 behavior).
            string? kind = null;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.Equals("kind", StringComparison.OrdinalIgnoreCase))
                    {
                        kind = prop.Value.GetString();
                        break;
                    }
                }
            }

            if (kind == "subscribe")
            {
                var request = JsonSerializer.Deserialize<SleipnirRequest>(message, _jsonOptions);
                if (request == null) { await SendErrorAsync(subscriptions, 400, "Invalid subscribe request.", id); return; }
                // Phase R: optional resume fields. lastEventId = the last eventId the client
                // processed (resume from there); subscriptionId = the durable id to resume.
                // Both absent → fresh subscribe. Extracted out-of-band from the raw frame so
                // the SleipnirRequest wire model stays untouched.
                long? lastEventId = null;
                string? resumeSubscriptionId = null;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("lastEventId", out var leid) && leid.ValueKind == JsonValueKind.Number)
                        lastEventId = leid.GetInt64();
                    if (root.TryGetProperty("subscriptionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                        resumeSubscriptionId = sid.GetString();
                }
                var response = await subscriptions.HandleSubscribeAsync(
                    request, context, context.RequestAborted, lastEventId, resumeSubscriptionId, id);
                if (response != null)
                {
                    if (string.IsNullOrEmpty(response.Id)) response.Id = request.Id ?? id ?? string.Empty;
                    await subscriptions.EnqueueSendAsync(JsonSerializer.Serialize(response, _jsonOptions));
                }
                return;
            }

            if (kind == "unsubscribe")
            {
                string? subId = null, reqId = null;
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.Equals("subscriptionId", StringComparison.OrdinalIgnoreCase)) subId = prop.Value.GetString();
                    else if (prop.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) reqId = prop.Value.GetString();
                }
                if (string.IsNullOrEmpty(subId)) { await SendErrorAsync(subscriptions, 400, "unsubscribe requires subscriptionId.", reqId ?? id); return; }
                var response = await subscriptions.HandleUnsubscribeAsync(subId!, reqId, context.RequestAborted);
                if (response != null)
                {
                    if (string.IsNullOrEmpty(response.Id)) response.Id = reqId ?? string.Empty;
                    await subscriptions.EnqueueSendAsync(JsonSerializer.Serialize(response, _jsonOptions));
                }
                return;
            }

            // Calls (without kind field) — existing v1.0 behavior.
            object? response2;

            // Detect multi- vs. single-request. JsonElement.TryGetProperty is
            // case-sensitive — a C# client without a camelCase policy sends PascalCase
            // ("Requests"/"Mode"), a JS/TS client camelCase ("requests"/"mode").
            // Detect case-insensitively, otherwise every batch is treated as a single
            // request (Controller null → 404 with empty Id) and the client cannot
            // correlate the response (→ endless wait, see SleipnirWebSocketClient timeout).
            bool hasRequests = false, hasMode = false;
            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Name.Equals("requests", StringComparison.OrdinalIgnoreCase))
                        hasRequests = true;
                    else if (prop.Name.Equals("mode", StringComparison.OrdinalIgnoreCase))
                        hasMode = true;
                }
            }

            if (hasRequests && hasMode)
            {
                var multiRequest = JsonSerializer.Deserialize<SleipnirMultiRequest>(message, _jsonOptions);
                if (multiRequest?.Requests == null)
                {
                    await SendErrorAsync(subscriptions, 400, "Invalid multi request.", id);
                    return;
                }

                // Batch-cap gate (north-bound hardening F4.1): early 400 instead of fan-out DoS.
                // Source is ISleipnirCore (SleipnirOptions → Invoker → Interface → transports).
                if (_sleipnirCore.MaximumBatchSize > 0 && multiRequest.Requests.Count > _sleipnirCore.MaximumBatchSize)
                {
                    await SendErrorAsync(subscriptions, 400, $"Batch exceeds MaximumBatchSize ({_sleipnirCore.MaximumBatchSize}).", id);
                    return;
                }

                response2 = await _sleipnirCore.InvokeDi(multiRequest.Requests, context, multiRequest.Mode, context.RequestAborted);
            }
            else
            {
                var request = JsonSerializer.Deserialize<SleipnirRequest>(message, _jsonOptions);
                if (request == null)
                {
                    await SendErrorAsync(subscriptions, 400, "Invalid request.", id);
                    return;
                }

                response2 = await _sleipnirCore.InvokeDi(request, context, context.RequestAborted);
            }

            // Hotfix 1.1.1: route all sends through the subscription manager's shared send
            // channel — prevents concurrent WebSocket.SendAsync calls between
            // call responses (middleware thread) and event frames (pump tasks).
            var json = JsonSerializer.Serialize(response2, _jsonOptions);
            await subscriptions.EnqueueSendAsync(json);
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Failed to parse WebSocket message as JSON.");
            // id is null here — a malformed request cannot be correlated. Send the frame so a
            // non-C# client (which manages its own matching) still gets a structured error.
            await SendErrorAsync(subscriptions, 400, RequestEnvelopeError.Describe(ex), id);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Error processing WebSocket message.");
            // 500 (was 400): an unexpected/internal failure is a server error per the stable
            // error catalog, not a client bad-request. Keep the message generic — no leak.
            await SendErrorAsync(subscriptions, 500, "Internal server error.", id);
        }
    }

    /// <summary>
    /// Serializes a <see cref="BuildErrorFrame"/> via the shared send channel. Thin wrapper
    /// so every error site serializes identically (one pass, SleipnirResponseJsonConverter).
    /// </summary>
    private async Task SendErrorAsync(SleipnirSubscriptionManager subscriptions, int code, string message, string? id)
        => await subscriptions.EnqueueSendAsync(JsonSerializer.Serialize(BuildErrorFrame(code, message, id), _jsonOptions));
}
