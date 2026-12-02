using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using SleipnirCore.Services;
using SleipnirCore.Tracing;
using SleipnirWebSocket;
using Xunit;

namespace SleipnirTests.Unit.Ws;

/// <summary>
/// Code-review finding 6 — the terminal 401/500 revalidation frame must survive a
/// saturated send queue. The pre-fix code enqueued it into the bounded DropOldest send
/// channel while concurrent event pumps kept writing: enough concurrent writes in the
/// enqueue → TryComplete window could evict the terminal frame, so the connection closed
/// with status 1008 without the promised revocation notice. The fix carries the terminal
/// frame in reserved send-loop state (written directly between the drain and the close
/// handshake) — the unit test reproduces the race with concurrent writers hammering the
/// public <see cref="SleipnirSubscriptionManager.EnqueueSendAsync"/> entry while the
/// flush+close runs.
/// </summary>
public class SleipnirSubscriptionManagerTerminalFrameTests
{
    /// <summary>Records everything the send loop writes; open/close state is fake.</summary>
    private sealed class RecordingWebSocket : WebSocket
    {
        private readonly object _gate = new();
        private readonly List<string> _frames = new();
        private readonly List<WebSocketCloseStatus?> _closeStatuses = new();
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketState State => _state;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override string? SubProtocol => null;

        public List<string> SnapshotFrames() { lock (_gate) return new List<string>(_frames); }
        public WebSocketCloseStatus? LastCloseStatus { get { lock (_gate) return _closeStatuses.LastOrDefault(); } }

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                if (_state != WebSocketState.Open) return;
                _frames.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            }
            // Yield so the send loop interleaves with concurrent pump writers — the queue
            // must stay live while the terminal path runs, exactly the race under test.
            await Task.Yield();
        }

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                _state = WebSocketState.Closed;
                _closeStatuses.Add(closeStatus);
            }
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
            => CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => throw new NotSupportedException("The test never receives through this fake.");

        public override void Abort() => _state = WebSocketState.Aborted;

        public override void Dispose() => _state = WebSocketState.Closed;
    }

    [Fact]
    public async Task TerminalErrorFrame_IsNotEvictedByConcurrentEventTraffic()
    {
        var socket = new RecordingWebSocket();
        var coreMock = new Mock<ISleipnirCore>();
        var registry = new SleipnirConnectionRegistry();
        // TTL zero → no GC sweep timer; the store only detaches on dispose.
        var store = new SleipnirSubscriptionStore(registry, replayBufferCapacity: 100, resumeTtl: TimeSpan.Zero, maxDurable: 10, logger: null);
        var manager = new SleipnirSubscriptionManager(
            socket, coreMock.Object, registry, store, new JsonSerializerOptions(), logger: null);

        const string TerminalFrame =
            "{\"code\":401,\"id\":\"\",\"error\":{\"code\":401,\"message\":\"The session principal is no longer valid.\"}}";

        // Saturate the bounded send channel first (EventBufferCapacity fallback + the fixed
        // 256 headroom of SleipnirSubscriptionManager).
        for (var i = 0; i < 400; i++)
            await manager.EnqueueSendAsync($"event-{i}");

        // Concurrent event writers keep the saturated queue rolling (DropOldest evicts the
        // oldest on every overflow write) — the exact race the pre-fix code lost.
        var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var n = 0;
            while (!stop.IsCancellationRequested)
                await manager.EnqueueSendAsync($"flood-{n++}");
        })).ToArray();

        await manager.FlushAndCloseAsync(
            TerminalFrame, WebSocketCloseStatus.PolicyViolation,
            "The session principal is no longer valid.", CancellationToken.None);

        stop.Cancel();
        await Task.WhenAll(writers);

        var frames = socket.SnapshotFrames();
        frames.Should().Contain(f => f.Contains("\"code\":401"), "the revocation notice reached the wire");

        frames.Count(f => f == TerminalFrame).Should().Be(1, "the terminal frame is delivered exactly once");
        frames[^1].Should().Be(TerminalFrame,
            "no event frame may follow the terminal frame — pump writes fail with ChannelClosedException once the send channel is completed");
        socket.LastCloseStatus.Should().Be(WebSocketCloseStatus.PolicyViolation,
            "the close handshake follows the terminal frame");

        await manager.DisposeAsync();
    }
}
