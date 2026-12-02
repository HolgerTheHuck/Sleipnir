using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SleipnirCommon.Models;
using SleipnirCommon.Exceptions;

namespace SleipnirClient.Sleipnir;

/// <summary>
/// Sleipnir client over plain WebSockets (RFC 6455) with ID-based
/// request/response correlation for parallel calls.
///
/// Auto-Reconnect: when the connection drops unexpectedly (server close,
/// transport error), the client reconnects automatically in the background
/// with exponential backoff (mirrors SignalR's <c>WithAutomaticReconnect</c>).
/// In-flight calls on the drop are rejected (SignalR parity); new
/// calls during a reconnect wait on the same in-flight connection.
/// An explicit <see cref="DisposeAsync"/> is terminal — no reconnect.
/// </summary>
public class SleipnirWebSocketClient : SleipnirClientBase, ISleipnirClient, IAsyncDisposable
{
    /// <summary>
    /// Default backoff intervals (SignalR mirror): 2,2,5,5,10,10,30,30s,
    /// 1min,1min,5min. After the last interval the reconnect gives up
    /// (<see cref="SleipnirConnectionState.Disconnected"/>).
    /// </summary>
    public static readonly TimeSpan[] DefaultReconnectDelays =
    {
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
    };

    private ClientWebSocket _webSocket;
    private readonly Uri _uri;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, ITcsHolder> _pendingRequests = new();
    private readonly ConcurrentDictionary<string, ISleipnirSubscriptionHandler> _subscriptions = new();
    private readonly ConcurrentDictionary<string, SubscribeRequestRecord> _subscribeRequests = new();
    private readonly ILogger<SleipnirWebSocketClient>? _logger;

    /// <summary>
    /// Code-review finding 2: connection-level terminal error recorded from an
    /// uncorrelated error frame (empty id + SleipnirError 401/500 — the server's
    /// principal-revocation / revalidation-failure notice on the idle path, where no
    /// request is in flight to echo). Consumed as the close reason at the end of the
    /// read loop, so pending callers end with the real code + message instead of the
    /// generic "WebSocket connection closed." transport error. Cleared when consumed and
    /// whenever a fresh reader starts (<see cref="StartReader"/>).
    /// </summary>
    private volatile SleipnirException? _connectionTerminalError;

    private readonly Func<ClientWebSocket>? _socketFactory;
    private readonly bool _autoReconnect;
    private readonly TimeSpan[] _reconnectDelays;
    private readonly Action<SleipnirConnectionState>? _onStateChanged;
    // Phase R: client-side resume policy consulted per subscription on reconnect. Null → Fresh
    // for every subscription (non-breaking default, today's behavior). Overridable per subscribe.
    private readonly ResumePolicy? _resumePolicy;

    private readonly TimeSpan? _callTimeout;
    private CancellationTokenSource? _readerCts;
    private Task? _readerTask;
    private int _requestCounter;

    private SleipnirConnectionState _state = SleipnirConnectionState.Disconnected;
    private Task? _reconnectTask;
    private CancellationTokenSource? _reconnectCts;
    // Socket currently in-flight inside ConnectAsync (lazy connect or reconnect). DisposeAsync
    // aborts it so a ConnectAsync that does not promptly honor its CancellationToken (e.g. a hung
    // WebSocket upgrade against a 400 rejection on Linux/ManagedWebSocket) cannot block the
    // await on the reconnect task and deadlock disposal.
    private ClientWebSocket? _connectingSocket;
    private readonly object _connectGate = new();
    private bool _disposed;

    /// <summary>
    /// Non-generic interface to store TaskCompletionSource instances of different types.
    /// SetResult takes an already-parsed result object (SleipnirResponse or
    /// List&lt;SleipnirResponse?&gt;) — parsing happens centrally in DispatchResponse via
    /// SleipnirResponseParser (a single pass, DataBytes instead of a JsonDocument tree),
    /// no longer per Holder via JsonSerializer.Deserialize(string).
    /// </summary>
    private interface ITcsHolder
    {
        void SetResult(object result);
        void SetException(Exception ex);
        void SetCanceled(CancellationToken cancellationToken);
    }

    private sealed class TcsHolder<T> : ITcsHolder
    {
        public readonly TaskCompletionSource<T> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>
        /// Runs on the reader thread, before the next frame is dispatched — unlike the awaiting
        /// continuation, which RunContinuationsAsynchronously schedules later. Subscribe uses it to
        /// register the event handler, so an event that follows the ack immediately is not dropped.
        /// </summary>
        public Action<T>? OnResult { get; set; }

        public void SetResult(object result)
        {
            if (!Tcs.Task.IsCompleted)
                OnResult?.Invoke((T)result!);
            Tcs.TrySetResult((T)result!);
        }
        public void SetException(Exception ex) => Tcs.TrySetException(ex);
        // R4: TrySetCanceled (not SetCanceled) — the non-Try version races the reader thread's
        // TrySetResult and the loser throws an unobserved InvalidOperationException inside a
        // thread-pool cancellation callback, which can terminate the process. Try* mirrors
        // SetResult/SetException and silently no-ops on a already-completed TCS. Pass the token
        // so the resulting OperationCanceledException.CancellationToken is faithful.
        public void SetCanceled(CancellationToken cancellationToken) => Tcs.TrySetCanceled(cancellationToken);
    }

    public SleipnirWebSocketClient(string serverBaseUrl, ClientWebSocket? webSocket = null,
        string? wsPath = "sleipnirws", TimeSpan? callTimeout = null,
        ILogger<SleipnirWebSocketClient>? logger = null,
        bool autoReconnect = true, TimeSpan[]? reconnectDelays = null,
        Func<ClientWebSocket>? socketFactory = null,
        Action<SleipnirConnectionState>? onStateChanged = null,
        ResumePolicy? resumePolicy = null)
        : base()
    {
        if (string.IsNullOrWhiteSpace(serverBaseUrl))
            throw new ArgumentException("Server URL must not be empty.", nameof(serverBaseUrl));

        var baseUrl = serverBaseUrl.TrimEnd('/');
        var wsScheme = baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws";
        var hostAndPath = baseUrl.Substring(baseUrl.IndexOf("://", StringComparison.Ordinal) + 3);
        var path = (wsPath ?? "sleipnirws").Trim('/');
        _uri = new Uri($"{wsScheme}://{hostAndPath}/{path}");

        _socketFactory = socketFactory;
        _webSocket = webSocket ?? CreateSocket();
        _callTimeout = callTimeout;
        _logger = logger;

        _autoReconnect = autoReconnect;
        _reconnectDelays = reconnectDelays ?? DefaultReconnectDelays;
        if (_reconnectDelays.Length == 0)
            _autoReconnect = false; // empty array explicitly disables reconnect
        _onStateChanged = onStateChanged;
        _resumePolicy = resumePolicy;
    }

    /// <summary>Current connection state (observer surface for UI/logs).</summary>
    public SleipnirConnectionState State => _state;

    /// <summary>
    /// Establishes the WebSocket connection and starts the background reader.
    /// A closed/aborted socket is replaced with a fresh one first (closed
    /// sockets are not reusable).
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct = default)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SleipnirWebSocketClient));

        if (_webSocket.State == WebSocketState.Open)
            return;

        // A closed/aborted socket cannot be reused → create a fresh one.
        if (_webSocket.State is WebSocketState.Closed or WebSocketState.Aborted)
        {
            var dead = _webSocket;
            _webSocket = CreateSocket();
            try { dead.Dispose(); } catch { /* ignore */ }
        }

        SetState(SleipnirConnectionState.Connecting);
        try
        {
            lock (_connectGate)
                _connectingSocket = _webSocket;
            await _webSocket.ConnectAsync(_uri, ct);
        }
        catch
        {
            SetState(SleipnirConnectionState.Disconnected);
            throw;
        }
        finally
        {
            lock (_connectGate)
                _connectingSocket = null;
        }

        StartReader();
        SetState(SleipnirConnectionState.Connected);
    }

    public override async Task<SleipnirResponse?> Call(SleipnirRequest? request, CancellationToken ct = default)
    {
        if (request == null)
            return null;

        await EnsureConnectedAsync(ct);
        return await SendAndAwaitResponseAsync<SleipnirResponse?>(request, ct);
    }

    public override async Task<IEnumerable<SleipnirResponse?>?> Call(SleipnirMultiRequest? request, CancellationToken ct = default)
    {
        if (request == null)
            return null;

        // Id assignment before serialization (caller-owned mutation, documented on Call) — see
        // PrepareAndRegister: id-less requests get a unique NextId(); a supplied id — including
        // the SleipnirCall builder default "Controller.Method" — is KEPT verbatim when free and
        // suffixed ("...#1") only when a pending request on this connection already holds it.
        // Expecting the echoed response ids to equal the builder default is wrong whenever two
        // identical requests are in flight at once.

        await EnsureConnectedAsync(ct);
        return await SendAndAwaitResponseAsync<List<SleipnirResponse?>>(request, ct);
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SleipnirWebSocketClient));
        if (_webSocket.State == WebSocketState.Open)
            return;

        // Is a background reconnect running? Wait on it (do not connect ourselves)
        // so parallel calls share the same in-flight reconnect.
        var reconnect = _reconnectTask;
        if (reconnect != null && _state == SleipnirConnectionState.Reconnecting)
        {
            try { await reconnect.WaitAsync(ct); }
            catch (OperationCanceledException) { /* ct canceled — re-evaluate below */ }
            if (_webSocket.State == WebSocketState.Open)
                return;
        }

        if (_webSocket.State == WebSocketState.Open)
            return;

        // Connect race (B2): only one caller may connect, the rest wait and see Open.
        await _connectLock.WaitAsync(ct);
        try
        {
            if (_webSocket.State == WebSocketState.Open)
                return;
            await ConnectAsync(ct);
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private string NextId()
    {
        var n = Interlocked.Increment(ref _requestCounter);
        return $"ws-{n}-{Guid.NewGuid():N}";
    }

    /// <summary>
    /// Gate making the pending-check + registration of a wire-correlation id atomic. Without it,
    /// two concurrent identical calls could both observe a free id and then overwrite each other
    /// in <see cref="_pendingRequests"/> (the exact collision this client guards against since the
    /// request-id fix).
    /// </summary>
    private readonly object _idAllocationGate = new();

    /// <summary>
    /// Resolves the wire-correlation id for one request. Id-less requests get a unique
    /// <see cref="NextId"/> (GUID — colision-free by construction). An id the caller supplied —
    /// including the <see cref="SleipnirCall"/> builder default "{controller}.{method}" — is kept
    /// verbatim whenever no pending request on this connection holds it, so fetch-by-name
    /// (<see cref="SleipnirMultiCallResponse.Get{T}(string)"/>) keeps working for WS-routed
    /// batches. If a pending request already holds the id (concurrent identical calls / batches),
    /// a "#n" suffix is appended ("Order.GetById#1"): unique again, but its bare name is owned by
    /// the in-flight twin. Caller-chosen ids are never silently replaced by a GUID.
    /// </summary>
    private string NextFreeCorrelationId(string? requestedId)
    {
        if (string.IsNullOrEmpty(requestedId))
            return NextId();
        if (!_pendingRequests.ContainsKey(requestedId))
            return requestedId;
        for (var n = 1; ; n++)
        {
            var candidate = $"{requestedId}#{n}";
            if (!_pendingRequests.ContainsKey(candidate))
                return candidate;
        }
    }

    /// <summary>
    /// Assigns wire-correlation ids before send — under <see cref="_idAllocationGate"/>, with the
    /// pending registration inside the same critical section, so the check-then-register is atomic.
    /// The server echoes per-request ids; a batch response array is correlated by the FIRST
    /// element's id (see ParseMessage), so that is the id registered as a pending key.
    /// Note: this mutates the caller-owned request objects — acceptable, documented on Call.
    /// </summary>
    private string PrepareAndRegister(object payload, ITcsHolder holder)
    {
        lock (_idAllocationGate)
        {
            string requestId;
            if (payload is SleipnirRequest hr)
            {
                requestId = NextFreeCorrelationId(hr.Id);
                hr.Id = requestId;
            }
            else if (payload is SleipnirMultiRequest mr)
            {
                // R3: a SleipnirMultiRequest without ids hung forever — NextId() was generated but
                // never written into any request, so the server echoed "" and the strict
                // dispatcher dropped the response (with callTimeout=null → infinite wait). Every
                // id-less member gets an id before serializing; taken readable ids get suffixed.
                if (mr.Requests != null)
                {
                    foreach (var r in mr.Requests)
                        r.Id = NextFreeCorrelationId(r.Id);
                }
                requestId = mr.Requests?.FirstOrDefault()?.Id ?? NextId();
            }
            else
            {
                requestId = NextId();
            }

            _pendingRequests[requestId] = holder;
            return requestId;
        }
    }

    private async Task<T?> SendAndAwaitResponseAsync<T>(object payload, CancellationToken ct)
    {
        var holder = new TcsHolder<T>();
        var requestId = PrepareAndRegister(payload, holder);

        // Call timeout: a linked CTS that cancels both the send and the wait.
        CancellationTokenSource? timeoutCts = null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            var effectiveCt = ct;
            if (_callTimeout is { } timeout)
            {
                timeoutCts = new CancellationTokenSource(timeout);
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                effectiveCt = linkedCts.Token;
            }

            var json = JsonSerializer.Serialize(payload, JsonOptions);
            var bytes = Encoding.UTF8.GetBytes(json);

            // Only serialize sends — receives are handled by the background reader
            await _sendLock.WaitAsync(effectiveCt);
            try
            {
                await _webSocket.SendAsync(
                    new ArraySegment<byte>(bytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    effectiveCt);
            }
            finally
            {
                _sendLock.Release();
            }

            // Wait for the matching response
            using var reg = effectiveCt.Register(() => holder.SetCanceled(effectiveCt));
            return await holder.Tcs.Task;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Unified error surface (C1): transport errors surface as SleipnirException.
            throw new SleipnirException("WebSocket transport error.", ex);
        }
        finally
        {
            _pendingRequests.TryRemove(requestId, out _);
            linkedCts?.Dispose();
            timeoutCts?.Dispose();
        }
    }

    /// <summary>
    /// Background loop that reads all WebSocket messages and dispatches
    /// them to the correct pending request by matching the response ID.
    /// On termination (close/error) all pending calls are rejected and a
    /// background reconnect is triggered (except on dispose).
    /// </summary>
    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1024 * 4);
        bool serverClosed = false;
        Exception? transportException = null;

        try
        {
            while (_webSocket.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                // Accumulate bytes (do not decode per chunk) — otherwise multi-byte
                // characters at chunk boundaries get corrupted (A2).
                using var messageBuffer = new MemoryStream();

                WebSocketReceiveResult result;
                do
                {
                    result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await _webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Ack", CancellationToken.None);
                        serverClosed = true;
                        break;
                    }

                    if (result.MessageType == WebSocketMessageType.Text && result.Count > 0)
                    {
                        messageBuffer.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (serverClosed)
                    break;

                if (messageBuffer.Length == 0)
                    continue;

                // Raw bytes via the live MemoryStream buffer (no string intermediate,
                // no copy — the parser only copies the DataBytes slice it keeps).
                // The MemoryStream lives until the end of the iteration (using var),
                // i.e. beyond the synchronous dispatch call.
                var messageBytes = messageBuffer.GetBuffer().AsMemory(0, (int)messageBuffer.Length);

                DispatchResponse(messageBytes);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown (Dispose) — no reconnect.
        }
        catch (Exception ex)
        {
            transportException = ex;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        // Reject all pending calls (SignalR mirror: in-flight throws on drop). Precedence
        // (code-review finding 2): a real transport exception wins; otherwise a terminal
        // error frame recorded just before a SERVER-initiated close wins — the caller sees
        // the real 401/500 code + message instead of the generic websocket exception; the
        // generic messages remain the fallback, matching the pre-fix behavior.
        Exception? frameTerminalError = _connectionTerminalError;
        Exception closeError;
        if (transportException != null)
        {
            closeError = transportException;
        }
        else if (frameTerminalError != null)
        {
            closeError = frameTerminalError;
        }
        else
        {
            closeError = serverClosed
                ? new WebSocketException("WebSocket connection closed by server.")
                : new WebSocketException("WebSocket connection closed.");
        }
        CancelAllPending(closeError);
        _connectionTerminalError = null;

        // Unexpected termination (not dispose) → background reconnect.
        StartReconnect();
    }

    /// <summary>
    /// Parses the response bytes ONCE via <see cref="SleipnirResponseParser"/> (captures
    /// ID, envelope and DataBytes in a single pass — no JsonDocument tree), extracts
    /// the correlation ID and resolves the matching pending call. Single responses
    /// correlate by <c>id</c>; batch responses (JSON array) by the ID of the first
    /// element (the server sends per-request IDs since v1).
    /// </summary>
    private void DispatchResponse(ReadOnlyMemory<byte> messageBytes)
    {
        // Phase 3: detect event frames ({type:"event"/"complete"/"error",...}) first.
        // They have no "code" field and correlate by subscriptionId, not by call ID.
        if (TryDispatchEventFrame(messageBytes))
            return;

        try
        {
            var (result, responseId) = ParseMessage(messageBytes);

            // Code-review finding 2: a connection-level terminal error frame (empty id +
            // SleipnirError 401/500) resolves no pending call — it is the server's
            // revocation / revalidation-failure notice on the idle path. Record it as the
            // close reason instead of dropping it into the unmatched-log: the imminent
            // close then surfaces the real code + message to whichever calls are still
            // pending. Never misattributed to in-flight calls with a real id (B3).
            if (result is SleipnirResponse single
                && single.Error != null
                && string.IsNullOrEmpty(single.Id)
                && (single.Code == 401 || single.Code == 500))
            {
                _connectionTerminalError = new SleipnirException(single.Error);
                _logger?.LogWarning(
                    "Received connection-level terminal WebSocket error (code={Code}, message={Message}).",
                    single.Code, single.Error.Message);
                return;
            }

            if (responseId != null && _pendingRequests.TryGetValue(responseId, out var holder))
            {
                holder.SetResult(result);
                return;
            }

            // No match -> do NOT guess (B3: silent misattribution). Drop + log;
            // the waiting caller aborts via its CancellationToken.
            _logger?.LogWarning("Received WebSocket response with no matching pending request (id={Id}). Dropping.", responseId);
        }
        catch (JsonException ex)
        {
            CancelAllPending(ex);
        }
    }

    /// <summary>
    /// Parses the wire bytes into a single <see cref="SleipnirResponse"/> (object root)
    /// or a batch list (array root) and returns the correlation ID (for batches,
    /// the ID of the first element). A single pass, DataBytes instead of a JsonElement tree.
    /// </summary>
    private static (object Result, string? Id) ParseMessage(ReadOnlyMemory<byte> messageBytes)
    {
        var span = messageBytes.Span;
        var reader = new Utf8JsonReader(span, new JsonReaderOptions());
        if (!reader.Read())
            throw new JsonException("Empty WebSocket message.");

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var list = SleipnirResponseParser.ParseArray(span);
            var firstId = list.Count > 0 ? list[0]?.Id : null;
            return (list, firstId);
        }

        var resp = SleipnirResponseParser.Parse(span);
        return (resp, resp.Id);
    }

    private void CancelAllPending(Exception ex)
    {
        foreach (var kv in _pendingRequests)
        {
            kv.Value.SetException(ex);
        }
        _pendingRequests.Clear();
    }

    private ClientWebSocket CreateSocket()
    {
        if (_socketFactory != null)
            return _socketFactory();
        return new ClientWebSocket();
    }

    /// <summary>
    /// Starts (if active and not already running) a background reader
    /// on the current socket and replaces a previously running reader.
    /// </summary>
    private void StartReader()
    {
        // Clean up the previous reader (on reconnect it has already ended anyway).
        var oldCts = _readerCts;
        _readerCts = new CancellationTokenSource();
        // A terminal error reason belongs to the connection it rode in on — a fresh
        // reader must not inherit it.
        _connectionTerminalError = null;
        _readerTask = Task.Run(() => ReadLoopAsync(_readerCts.Token), CancellationToken.None);
        if (oldCts != null)
        {
            try { oldCts.Cancel(); } catch { /* ignore */ }
            try { oldCts.Dispose(); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// Triggers the background reconnect (idempotent). No-op on dispose,
    /// disabled reconnect, or an already-running reconnect.
    /// </summary>
    private void StartReconnect()
    {
        if (_disposed || !_autoReconnect)
            return;
        if (_reconnectTask != null && !_reconnectTask.IsCompleted)
            return;

        SetState(SleipnirConnectionState.Reconnecting);
        _reconnectCts?.Dispose();
        _reconnectCts = new CancellationTokenSource();
        var token = _reconnectCts.Token;
        _reconnectTask = ReconnectLoopAsync(token);
    }

    private async Task ReconnectLoopAsync(CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < _reconnectDelays.Length; i++)
            {
                if (_disposed)
                    return;

                try
                {
                    await Task.Delay(_reconnectDelays[i], ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                if (_disposed)
                    return;

                await _connectLock.WaitAsync(ct);
                try
                {
                    if (_disposed)
                        return;
                    // Someone else (lazy connect) already connected.
                    if (_webSocket.State == WebSocketState.Open)
                        return;

                    // Create a fresh socket (the old one is Closed/Aborted).
                    var socket = CreateSocket();
                    try
                    {
                        lock (_connectGate)
                            _connectingSocket = socket;
                        await socket.ConnectAsync(_uri, ct);
                        _webSocket = socket;
                        StartReader();
                        SetState(SleipnirConnectionState.Connected);
                        _logger?.LogInformation("WebSocket reconnected after {Attempt} attempt(s).", i + 1);

                        // Phase 3: re-subscribe all active subscriptions (decision 6).
                        _ = Task.Run(() => ResubscribeAllAsync(ct), ct);

                        return; // success
                    }
                    catch (OperationCanceledException)
                    {
                        try { socket.Dispose(); } catch { /* ignore */ }
                        throw; // cancel → leave the loop
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogWarning("WebSocket reconnect attempt {Attempt} failed: {Message}", i + 1, ex.Message);
                        try { socket.Dispose(); } catch { /* ignore */ }
                        // continue to the next backoff interval
                    }
                    finally
                    {
                        lock (_connectGate)
                        {
                            if (ReferenceEquals(_connectingSocket, socket))
                                _connectingSocket = null;
                        }
                    }
                }
                finally
                {
                    _connectLock.Release();
                }
            }

            // Backoff exhausted → give up.
            SetState(SleipnirConnectionState.Disconnected);
            _logger?.LogWarning("WebSocket reconnect exhausted — connection stays offline.");
        }
        catch (OperationCanceledException)
        {
            // Dispose — no state update (DisposeAsync sets Disconnected).
        }
    }

    private void SetState(SleipnirConnectionState state)
    {
        _state = state;
        try { _onStateChanged?.Invoke(state); } catch { /* observer errors are not fatal */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        // Stop the reconnect (terminal — no further reconnect).
        _reconnectCts?.Cancel();
        // An in-flight ConnectAsync that does not promptly honor its CancellationToken
        // (e.g. a hung WS upgrade) would block the await _reconnectTask.
        // Abort the connecting socket so ConnectAsync returns immediately.
        ClientWebSocket? inflight;
        lock (_connectGate)
            inflight = _connectingSocket;
        if (inflight != null)
        {
            try { inflight.Dispose(); } catch { /* ignore */ }
        }
        if (_reconnectTask != null)
        {
            try { await _reconnectTask; } catch { /* ignore */ }
        }
        _reconnectCts?.Dispose();

        _readerCts?.Cancel();
        if (_readerTask != null)
        {
            try { await _readerTask; } catch { /* ignore */ }
        }

        CancelAllPending(new ObjectDisposedException(nameof(SleipnirWebSocketClient)));
        CancelAllSubscriptions(new ObjectDisposedException(nameof(SleipnirWebSocketClient)));

        if (_webSocket.State == WebSocketState.Open)
        {
            try
            {
                await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
            }
            catch { /* ignore */ }
        }

        _webSocket.Dispose();
        SetState(SleipnirConnectionState.Disconnected);
        _sendLock.Dispose();
        _connectLock.Dispose();
        _readerCts?.Dispose();
    }

    // ─── Phase 3: Subscribe / Unsubscribe / Event-Dispatch ────────────────

    /// <summary>
    /// Subscribes to a server event (Phase 3). Sends <c>{kind:"subscribe",...}</c>,
    /// receives the subscribe response with <c>subscriptionId</c> and returns a
    /// <see cref="SleipnirSubscription{T}"/> that pushes server events. On reconnect
    /// (auto-reconnect on) the client re-subscribes automatically with the same parameters.
    /// </summary>
    public async Task<SleipnirSubscription<T>> SubscribeAsync<T>(
        string controller, string method, object?[]? args = null,
        ResumePolicy? resumePolicy = null, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);

        var requestId = NextId();
        var subscribeJson = JsonSerializer.Serialize(new
        {
            kind = "subscribe",
            controller,
            method,
            @params = BuildParams(args),
            id = requestId,
        }, JsonOptions);

        var holder = new TcsHolder<SleipnirResponse>();
        var registered = RegisterHandlerOnAck<T>(holder, ct);
        _pendingRequests[requestId] = holder;
        // Phase R: the record (args + per-subscribe resume policy) is keyed by subscriptionId once
        // the response arrives — ResubscribeAllAsync looks it up by the live subscriptionId, so it
        // must NOT be keyed by the transient requestId (that was the pre-R2 bug: the record was
        // unreachable on reconnect/unsubscribe, silently leaked, and re-subscribe was skipped).
        var record = new SubscribeRequestRecord(controller, method, args, resumePolicy);

        await SendRawAsync(subscribeJson, ct);

        SleipnirResponse? response;
        try { response = await holder.Tcs.Task; }
        finally { _pendingRequests.TryRemove(requestId, out _); }

        if (response == null || !response.IsSuccess)
            throw new SleipnirException($"Subscribe failed: code={response?.Code}, msg={response?.Error?.Message}");

        var subscriptionId = ExtractSubscriptionId(response);
        if (string.IsNullOrEmpty(subscriptionId))
            throw new SleipnirException("Subscribe response missing subscriptionId.");

        var subscription = registered() ?? throw new SleipnirException("Subscribe response could not be registered.");
        record.SubscriptionId = subscriptionId;
        _subscribeRequests[subscriptionId!] = record;

        return subscription;
    }

    /// <summary>
    /// Request-based subscribe (unified <see cref="ISleipnirClient"/> surface). Unpacks the
    /// <see cref="SleipnirRequest"/>'s controller/method/params and sends the same
    /// <c>{kind:"subscribe",...}</c> frame, but with the request's already-named params
    /// (built via <see cref="SleipnirCall"/>) instead of the positional <c>arg{i}</c> names.
    /// The original request is retained for reconnect re-subscribe.
    /// </summary>
    public override async Task<SleipnirSubscription<T>> SubscribeAsync<T>(
        SleipnirRequest? request, ResumePolicy? resumePolicy = null, CancellationToken ct = default)
    {
        if (request == null)
            throw new ArgumentNullException(nameof(request));
        await EnsureConnectedAsync(ct);

        var requestId = NextId();
        var subscribeJson = JsonSerializer.Serialize(new
        {
            kind = "subscribe",
            controller = request.Controller,
            method = request.Method,
            @params = request.Params, // already the named-param JsonArray (from SleipnirCall)
            id = requestId,
        }, JsonOptions);

        var holder = new TcsHolder<SleipnirResponse>();
        var registered = RegisterHandlerOnAck<T>(holder, ct);
        _pendingRequests[requestId] = holder;
        var record = new SubscribeRequestRecord(request.Controller, request.Method, args: null, resumePolicy)
        {
            Request = request,
        };

        await SendRawAsync(subscribeJson, ct);

        SleipnirResponse? response;
        try { response = await holder.Tcs.Task; }
        finally { _pendingRequests.TryRemove(requestId, out _); }

        if (response == null || !response.IsSuccess)
            throw new SleipnirException($"Subscribe failed: code={response?.Code}, msg={response?.Error?.Message}");

        var subscriptionId = ExtractSubscriptionId(response);
        if (string.IsNullOrEmpty(subscriptionId))
            throw new SleipnirException("Subscribe response missing subscriptionId.");

        var subscription = registered() ?? throw new SleipnirException("Subscribe response could not be registered.");
        record.SubscriptionId = subscriptionId;
        _subscribeRequests[subscriptionId!] = record;

        return subscription;
    }

    /// <summary>
    /// Registers the subscription's event handler from the subscribe ack on the reader thread
    /// (<see cref="TcsHolder{T}.OnResult"/>). The server may push the first event right behind the
    /// ack; registered in the awaiting continuation (scheduled asynchronously), the handler came
    /// too late and the reader dropped that event. Returns the registered subscription (null when
    /// the ack was an error or carried no id — the caller then throws as before). Never throws on
    /// the reader thread: an unexpected ack shape leaves the handler unregistered.
    /// </summary>
    private Func<SleipnirSubscription<T>?> RegisterHandlerOnAck<T>(TcsHolder<SleipnirResponse> holder, CancellationToken ct)
    {
        SleipnirSubscription<T>? subscription = null;
        holder.OnResult = response =>
        {
            try
            {
                var id = response?.IsSuccess == true ? ExtractSubscriptionId(response) : null;
                if (string.IsNullOrEmpty(id)) return;
                subscription = new SleipnirSubscription<T>(id!, UnsubscribeAsync, ct);
                var handler = new SleipnirSubscriptionHandler<T>(subscription) { SubscriptionId = id! };
                subscription.AttachCursor(() => handler.SubscriptionId, () => handler.LastEventId);
                _subscriptions[id!] = handler;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Subscribe ack could not be registered on the reader thread.");
            }
        };
        return () => subscription;
    }

    private async Task UnsubscribeAsync(string subscriptionId, CancellationToken ct)
    {
        if (!_subscriptions.TryRemove(subscriptionId, out _)) return;
        _subscribeRequests.Remove(subscriptionId, out _);

        var unsubJson = JsonSerializer.Serialize(new
        {
            kind = "unsubscribe",
            subscriptionId,
            id = NextId(),
        }, JsonOptions);

        try { await SendRawAsync(unsubJson, ct); } catch { /* best-effort */ }
    }

    /// <summary>
    /// Detects event frames in the read loop and routes them to the matching subscription.
    /// Returns true if it was an event frame (already dispatched).
    /// </summary>
    private bool TryDispatchEventFrame(ReadOnlyMemory<byte> messageBytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(messageBytes);
            var root = doc.RootElement;
            // A batch response is a JSON array — not an event frame. JsonElement.TryGetProperty
            // throws InvalidOperationException on a non-object root, so guard the kind first
            // (R3: the WS multi path was never exercised before and surfaced this latent throw).
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("type", out var typeProp)) return false;

            var type = typeProp.GetString();
            if (string.IsNullOrEmpty(type)) return false;

            if (!root.TryGetProperty("subscriptionId", out var subIdProp)) return false;
            var subscriptionId = subIdProp.GetString();
            if (string.IsNullOrEmpty(subscriptionId) || !_subscriptions.TryGetValue(subscriptionId!, out var handler))
                return false;

            switch (type)
            {
                case "event":
                    // Phase R: capture the per-subscription monotonic eventId for client-side dedup
                    // of replayed frames (at-least-once within the replay window). Absent on
                    // non-resumable event sources → no dedup, forwarded verbatim.
                    long? eventId = null;
                    if (root.TryGetProperty("eventId", out var evIdProp) && evIdProp.ValueKind == JsonValueKind.Number)
                        eventId = evIdProp.GetInt64();
                    if (root.TryGetProperty("data", out var dataProp))
                        handler.OnNext(eventId, dataProp.GetRawText());
                    return true;
                case "complete":
                    handler.OnCompleted();
                    return true;
                case "error":
                    var msg = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : "Subscription error";
                    handler.OnError(new SleipnirException(msg ?? "Subscription error"));
                    return true;
                default:
                    return false;
            }
        }
        catch (JsonException) { return false; }
    }

    private void CancelAllSubscriptions(Exception ex)
    {
        foreach (var kv in _subscriptions) kv.Value.OnError(ex);
        _subscriptions.Clear();
    }

    /// <summary>
    /// Re-subscribes all active subscriptions after a reconnect. Per subscription the resume policy
    /// is consulted (per-subscribe override → client-wide → Fresh): <b>Fresh</b> starts a new
    /// subscription (new id, gap lost — today's behavior); <b>Resume</b> sends the durable
    /// subscriptionId + lastEventId so the server replays the disconnect gap; <b>Drop</b> ends the
    /// subscription without re-subscribing. A Resume that the server cannot satisfy (TTL expired,
    /// non-resumable event) degrades to Fresh — the server returns a fresh subscriptionId.
    /// </summary>
    private async Task ResubscribeAllAsync(CancellationToken ct)
    {
        if (_subscriptions.IsEmpty) return;
        _logger?.LogDebug("Re-subscribing {Count} subscriptions after reconnect", _subscriptions.Count);

        var oldSubscriptions = _subscriptions.ToArray();
        _subscriptions.Clear();

        foreach (var kv in oldSubscriptions)
        {
            var oldId = kv.Key;
            var handler = kv.Value;
            if (!_subscribeRequests.TryRemove(oldId, out var record)) continue;

            // Phase R: resolve the reconnect decision. Per-subscribe policy wins, then the
            // client-wide policy, then Fresh (non-breaking default). LastEventId is the cursor the
            // server replays past; null when no event was received yet (replay from the start).
            var policy = record.ResumePolicy ?? _resumePolicy;
            var lastEventId = handler.LastEventId;
            var context = new SubscriptionResumeContext(
                record.Controller, record.Method, oldId,
                lastEventId > 0 ? lastEventId : (long?)null);
            var decision = policy?.Invoke(context) ?? ResumeDecision.Fresh;

            if (decision == ResumeDecision.Drop)
            {
                _logger?.LogDebug("Drop resume decision for {Controller}.{Method} — not re-subscribing",
                    record.Controller, record.Method);
                handler.OnCompleted();
                continue;
            }

            var isResume = decision == ResumeDecision.Resume;

            try
            {
                var requestId = NextId();
                string subscribeJson;
                if (isResume)
                {
                    // Resume: send the durable subscriptionId + lastEventId. The server attaches to
                    // the existing durable state and replays buffered frames with eventId > lastEventId.
                    subscribeJson = JsonSerializer.Serialize(new
                    {
                        kind = "subscribe",
                        controller = record.Controller,
                        method = record.Method,
                        @params = GetParamsNode(record),
                        id = requestId,
                        subscriptionId = oldId,
                        lastEventId,
                    }, JsonOptions);
                    // Race fix: replay frames arrive immediately after the response, and the response
                    // continuation runs async (RunContinuationsAsynchronously) — the reader would
                    // dispatch the first replay frame before the post-response handler registration
                    // and drop it. The durable id is known up-front, so pre-register the handler
                    // under oldId before sending. If the server degrades to Fresh (returns a new id),
                    // re-key below.
                    _subscriptions[oldId] = handler;
                }
                else
                {
                    subscribeJson = JsonSerializer.Serialize(new
                    {
                        kind = "subscribe",
                        controller = record.Controller,
                        method = record.Method,
                        @params = GetParamsNode(record),
                        id = requestId,
                    }, JsonOptions);
                }

                var holder = new TcsHolder<SleipnirResponse>();
                // Re-key the handler under the live id on the reader thread, before the next frame
                // (see RegisterHandlerOnAck): the server pushes on the new id right behind the ack.
                // Resume keeps the durable id (already pre-registered above). A new id — Fresh, or a
                // Resume degraded to fresh — is a new server subscription whose eventId counter
                // restarts at 1: reset the dedup cursor, or the fresh stream is deduped away. (The
                // Fresh path used to keep the old cursor and dropped the first events after every
                // reconnect of a resumable event.)
                holder.OnResult = r =>
                {
                    try
                    {
                        var id = ExtractSubscriptionId(r);
                        if (string.IsNullOrEmpty(id)) return;
                        if (id != oldId)
                        {
                            if (isResume) _subscriptions.TryRemove(oldId, out _);
                            handler.ResetEventCursor();
                        }
                        handler.SubscriptionId = id!;
                        _subscriptions[id!] = handler;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogDebug(ex, "Re-subscribe ack could not be registered on the reader thread.");
                    }
                };
                _pendingRequests[requestId] = holder;

                await SendRawAsync(subscribeJson, ct);
                var response = await holder.Tcs.Task;
                _pendingRequests.TryRemove(requestId, out _);

                var newSubId = ExtractSubscriptionId(response);
                if (string.IsNullOrEmpty(newSubId))
                {
                    if (isResume) _subscriptions.TryRemove(oldId, out _);
                    handler.OnError(new SleipnirException("Re-subscribe response missing subscriptionId."));
                    continue;
                }

                record.SubscriptionId = newSubId;
                _subscribeRequests[newSubId!] = record;
            }
            catch (Exception ex)
            {
                if (isResume) _subscriptions.TryRemove(oldId, out _);
                _logger?.LogWarning(ex, "Re-subscribe failed for {Controller}.{Method}", record.Controller, record.Method);
                handler.OnError(ex);
            }
        }
    }

    private static string? ExtractSubscriptionId(SleipnirResponse response)
    {
        if (response.Data == null) return null;
        if (response.Data.Value.ValueKind == JsonValueKind.Object)
        {
            if (response.Data.Value.TryGetProperty("subscriptionId", out var subId))
                return subId.GetString();
        }
        return response.Data.Value.GetString();
    }

    private static List<SleipnirParameter>? BuildParams(object?[]? args)
    {
        if (args == null || args.Length == 0) return null;
        var list = new List<SleipnirParameter>(args.Length);
        for (int i = 0; i < args.Length; i++)
            // Positional: arg{i} never matches a parameter name, so the server binds by num —
            // which must be the index (it defaulted to 0 for every arg, so only the first bound).
            list.Add(new SleipnirParameter { Num = i, ParameterName = $"arg{i}", Data = JsonSerializer.SerializeToNode(args[i], JsonOptions) });
        return list;
    }

    /// <summary>
    /// Reconnect params: prefer the retained request's named params (request-based subscribe),
    /// else rebuild the positional <c>arg{i}</c> array from the original args.
    /// </summary>
    private static JsonNode? GetParamsNode(SubscribeRequestRecord record)
    {
        if (record.Request != null) return record.Request.Params;
        return JsonSerializer.SerializeToNode(BuildParams(record.Args), JsonOptions);
    }

    private async Task SendRawAsync(string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        await _sendLock.WaitAsync(ct);
        try
        {
            await _webSocket.SendAsync(new ArraySegment<byte>(bytes),
                WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally { _sendLock.Release(); }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private interface ISleipnirSubscriptionHandler
    {
        /// <summary>Highest event eventId processed for this subscription (0 = none yet).</summary>
        long LastEventId { get; }
        /// <summary>The live server subscription id (re-keyed when a reconnect gets a new id).</summary>
        string SubscriptionId { get; set; }
        void OnNext(long? eventId, string dataJson);
        void OnCompleted();
        void OnError(Exception ex);
        /// <summary>
        /// Reset the dedup cursor to "no event seen". Used when a Resume degrades to Fresh: the new
        /// server subscription restarts its eventId counter at 1, so the stale pre-reconnect cursor
        /// would otherwise drop the fresh stream as duplicates.
        /// </summary>
        void ResetEventCursor();
    }

    private sealed class SleipnirSubscriptionHandler<T> : ISleipnirSubscriptionHandler
    {
        private readonly SleipnirSubscription<T> _subscription;
        // Phase R: max eventId processed (0 = none). Atomic — the reader task is single, but the
        // field is read cross-thread by ResubscribeAllAsync to build the resume context.
        private long _lastEventId;
        public SleipnirSubscriptionHandler(SleipnirSubscription<T> subscription) => _subscription = subscription;

        public long LastEventId => Interlocked.Read(ref _lastEventId);

        // Written on the reader thread (ack), read by the handle's SubscriptionId getter.
        private volatile string _subscriptionId = "";
        public string SubscriptionId { get => _subscriptionId; set => _subscriptionId = value; }

        public void OnNext(long? eventId, string dataJson)
        {
            // Phase R: at-least-once dedup. The server replays the disconnect gap from its buffer;
            // drop any frame whose eventId we have already processed (eventId <= last seen). Frames
            // without an eventId (non-resumable sources) are forwarded verbatim — no dedup.
            if (eventId.HasValue)
            {
                long id = eventId.GetValueOrDefault();
                if (id <= Interlocked.Read(ref _lastEventId))
                    return;
                Interlocked.Exchange(ref _lastEventId, id);
            }

            try
            {
                var value = JsonSerializer.Deserialize<T>(dataJson, JsonOptions);
                _subscription.Subject.OnNext(value!);
            }
            catch (JsonException ex) { _subscription.Subject.OnError(ex); }
        }

        public void OnCompleted() => _subscription.Subject.OnCompleted();
        public void OnError(Exception ex) => _subscription.Subject.OnError(ex);
        public void ResetEventCursor() => Interlocked.Exchange(ref _lastEventId, 0);
    }

    /// <summary>
    /// Survives reconnect: the original subscribe arguments plus the per-subscribe resume policy
    /// (null → fall back to the client-wide <c>_resumePolicy</c>, then Fresh). Keyed by the live
    /// subscriptionId in <c>_subscribeRequests</c> so ResubscribeAllAsync can find it.
    /// </summary>
    private sealed class SubscribeRequestRecord
    {
        public SubscribeRequestRecord(string controller, string method, object?[]? args, ResumePolicy? resumePolicy)
        {
            Controller = controller;
            Method = method;
            Args = args;
            ResumePolicy = resumePolicy;
        }

        public string Controller { get; }
        public string Method { get; }
        public object?[]? Args { get; }
        /// <summary>
        /// The original request (request-based subscribe path). When set, reconnect
        /// re-sends <c>request.Params</c> directly instead of rebuilding from <see cref="Args"/>.
        /// </summary>
        public SleipnirRequest? Request { get; set; }
        public ResumePolicy? ResumePolicy { get; }
        public string? SubscriptionId { get; set; }
    }
}