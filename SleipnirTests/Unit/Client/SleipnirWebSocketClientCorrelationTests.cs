using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using SleipnirClient.Sleipnir;
using SleipnirCommon.Models;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace SleipnirTests.Unit.Client;

/// <summary>
/// Correlation regression for <see cref="SleipnirWebSocketClient"/> (parity with the TS client
/// websocket.ts): the library default request id <c>"Controller.Method"</c> (what
/// <c>SleipnirCall.ToRequest()</c> emits) is identical for every call to the same method. Two
/// concurrent identical calls over ONE connection used to key the same entry in
/// <c>_pendingRequests</c> — the second write dropped the first holder, so the first caller
/// waited until the call timeout while the second received the first's answer (and the second
/// response frame, whose id no longer had a pending request, was dropped). The client must
/// replace that dead id with a unique one (`NextId()`), exactly like absent ids.
/// </summary>
public class SleipnirWebSocketClientCorrelationTests
{
    /// <summary>
    /// Minimal Kestrel WS echo server: answers each request with
    /// <c>{"code":200,"data":"call-N","id":"&lt;request id&gt;"}</c> (N increments per answered
    /// request). Batch (<c>{requests:[...]}</c>) frames are answered with one element per member,
    /// correlated by the members' ids — the shape the strict dispatcher expects.
    /// </summary>
    private sealed class CorrelationWsServer : IAsyncDisposable
    {
        private WebApplication? _app;
        private int _dataSeq;

        public string BaseUrl { get; private set; } = "";

        /// <summary>
        /// How many echoed requests to hold back until the n-th arrives. The echo is otherwise
        /// instantaneous — on a fast CI run, call A completes its whole round-trip before call B
        /// allocates its id, so the twins are never in flight together and the concurrency rule
        /// never fires (correct behavior, flaky assertion). Holding the echoes forces both requests
        /// into the real in-flight overlap this suite tests.
        /// </summary>
        public int RequestsToHold = 1;

        public void Start()
        {
            // Reserve a free port (Kestrel does not resolve port 0 the way HttpListener does).
            var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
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
                await EchoLoopAsync(ws);
            });

            app.StartAsync().GetAwaiter().GetResult();
            _app = app;
            BaseUrl = url;
        }

        private async Task EchoLoopAsync(WebSocket ws)
        {
            var buffer = new byte[8192];
            var seen = 0;
            var held = new List<(string Json, string? BatchFirstId)>();
            while (ws.State == WebSocketState.Open)
            {
                // Accumulate fragments until EndOfMessage (as the production ReadLoop does) — a
                // single ReceiveAsync may deliver mid-JSON for frames larger than the buffer.
                using var message = new MemoryStream();
                bool endOfMessage;
                do
                {
                    WebSocketReceiveResult r;
                    try { r = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None); }
                    catch { return; }
                    if (r.MessageType == WebSocketMessageType.Close)
                        return;
                    message.Write(buffer, 0, r.Count);
                    endOfMessage = r.EndOfMessage;
                }
                while (!endOfMessage);

                var text = Encoding.UTF8.GetString(message.ToArray());
                string? batchFirstId;
                var responses = ParseAndBuildResponses(text, out batchFirstId);
                var respJson = batchFirstId != null
                    ? JsonSerializer.Serialize(responses)
                    : JsonSerializer.Serialize(responses[0]);
                seen++;
                if (seen < RequestsToHold)
                {
                    // Hold the echo until the n-th request arrived (in-flight overlap).
                    held.Add((respJson, batchFirstId));
                    continue;
                }
                try
                {
                    // Release the held echoes first (wire order = request order), then this one.
                    foreach (var (json, _) in held)
                        await SendTextAsync(ws, json);
                    held.Clear();
                    await SendTextAsync(ws, respJson);
                }
                catch { return; }
            }
        }

        private static async Task SendTextAsync(WebSocket ws, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
        }

        private List<Dictionary<string, object?>> ParseAndBuildResponses(string json, out string? batchFirstId)
        {
            batchFirstId = null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var requests = new List<(string? id, string controller, string method)>();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("requests", out var members))
            {
                foreach (var m in members.EnumerateArray())
                    requests.Add((GetString(m, "id"), GetString(m, "controller"), GetString(m, "method")));
                batchFirstId = requests.FirstOrDefault().id;
            }
            else
            {
                requests.Add((GetString(root, "id"), GetString(root, "controller"), GetString(root, "method")));
            }

            var list = new List<Dictionary<string, object?>>();
            foreach (var (id, _, _) in requests)
            {
                var n = Interlocked.Increment(ref _dataSeq);
                list.Add(new Dictionary<string, object?>
                {
                    ["code"] = 200,
                    ["data"] = $"call-{n}",
                    ["id"] = id ?? "",
                    ["isSuccess"] = true,
                });
            }
            return list;
        }

        private static string GetString(JsonElement obj, string name)
            => obj.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";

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

    /// <summary>A request carrying exactly the <c>SleipnirCall.ToRequest()</c> default id — the dead
    /// correlation id this suite is about (identical for every call to the same method).</summary>
    private static SleipnirRequest BuilderDefaultRequest() => new()
    {
        Controller = "Projects",
        Method = "ListProjects",
        Params = JsonNode.Parse("[]"),
        Id = "Projects.ListProjects", // SleipnirCall.ToRequest() default (Named("name") unset)
    };

    private static SleipnirRequest NoIdRequest() => new()
    {
        Controller = "Projects",
        Method = "ListProjects",
        Params = JsonNode.Parse("[]"),
    };

    [Fact]
    public async Task TwoConcurrentIdenticalBuilderDefaultIds_EachCallerReceivesItsOwnResponse()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        // Fix rule: readable ids are KEPT whenever free; only an id a pending request already
        // holds gets a "#n" suffix. One twin keeps "Projects.ListProjects", the concurrent twin
        // sends "Projects.ListProjects#1" — both correlatable, and fetch-by-name
        // (SleipnirMultiCallResponse.Get<T>("Projects.ListProjects")) keeps working for the
        // in-flight request that owns the bare builder default. Hold both echoes: an instantaneous
        // echo lets call A complete before call B allocates its id (both readable, correctly)
        // — a fast CI run then never sees the overlap this test is about.
        server.RequestsToHold = 2;
        var taskA = client.Call(BuilderDefaultRequest());
        var taskB = client.Call(BuilderDefaultRequest());
        var responses = await Task.WhenAll(taskA, taskB);

        responses.Should().NotContainNulls("both calls must complete");
        // Unique data values ("call-N") prove each caller received its own echo — not the twin's.
        responses[0]!.Data!.Value.GetString().Should().NotBe(responses[1]!.Data!.Value.GetString());
        // Completion order is nondeterministic — assert the wire-id rule as a set.
        new[] { responses[0]!.Id, responses[1]!.Id }
            .Where(id => id == "Projects.ListProjects").Should().HaveCount(1,
                "the id is kept readable whenever no pending request holds it");
        new[] { responses[0]!.Id, responses[1]!.Id }
            .Where(id => id == "Projects.ListProjects#1").Should().HaveCount(1,
                "the in-flight twin's id is suffixed, not replaced by a GUID");
    }

    [Fact]
    public async Task TwoConcurrentNoIdCalls_EachCallerReceivesItsOwnResponse()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        var taskA = client.Call(NoIdRequest());
        var taskB = client.Call(NoIdRequest());
        // Hold both echoes so the twins are truly in flight together (see the builder-default note).
        server.RequestsToHold = 2;
        var responses = await Task.WhenAll(taskA, taskB);

        responses.Should().NotContainNulls("both calls must complete");
        responses[0]!.Data!.Value.GetString().Should().NotBe(responses[1]!.Data!.Value.GetString());
        responses[0]!.Id!.Should().StartWith("ws-"); // NextId() shape
        responses[0]!.Id!.Should().NotBe(responses[1]!.Id);
    }

    [Fact]
    public async Task TwoConcurrentIdenticalBatches_EachBatchReceivesItsOwnResponseArray()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        // The batch correlates via the FIRST member's id — two identical batches with builder
        // default / no ids must not share that key. Hold both echoes (in-flight overlap — see
        // the builder-default note).
        server.RequestsToHold = 2;
        var t1 = client.Call(new SleipnirMultiRequest
        {
            Requests = new List<SleipnirRequest> { BuilderDefaultRequest(), NoIdRequest() },
        });
        var t2 = client.Call(new SleipnirMultiRequest
        {
            Requests = new List<SleipnirRequest> { BuilderDefaultRequest(), NoIdRequest() },
        });
        var batches = await Task.WhenAll(t1, t2);

        batches.Should().NotContainNulls("both batches must complete");
        // Exactly one in-flight batch keeps the bare builder default ("list-projects#"-style id is
        // only allocated when a pending request holds it); the concurrent one gets "#1".
        var firstIds = new[] { batches[0]!.First()!.Id, batches[1]!.First()!.Id };
        firstIds.Where(id => id == "Projects.ListProjects").Should().HaveCount(1,
            "the first allocation keeps the readable id (the Get<T>(name) key)");
        firstIds.Where(id => id == "Projects.ListProjects#1").Should().HaveCount(1,
            "the concurrent batch's first member gets a readable #1 suffix");
        // The responses' ids tie each batch to its own echo set — unique data values prove no
        // cross-talk (batch a resolving with batch b's array would show the twin's ids).
        var ids1 = batches[0]!.Select(r => r!.Id).ToList();
        var ids2 = batches[1]!.Select(r => r!.Id).ToList();
        ids1.Intersect(ids2).Should().BeEmpty("every echoed request id is unique per connection");
    }

    [Fact]
    public async Task NonConcurrentBatch_KeepsBuilderDefaultIds_SoFetchByNameKeepsWorking()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        // The generated-client sample flow (Sleipnir.Samples.GeneratedClient/Program.cs): a batch
        // whose members carry the readable builder-default ids of DISTINCT methods, fetched by
        // name through SleipnirMultiCallResponse.Get<T>("Controller.Method"). The wire ids must
        // survive a non-concurrent WS batch unchanged.
        var order = new SleipnirRequest { Controller = "Order", Method = "GetById", Params = JsonNode.Parse("[]"), Id = "Order.GetById" };
        var customer = new SleipnirRequest { Controller = "Customer", Method = "GetById", Params = JsonNode.Parse("[]"), Id = "Customer.GetById" };
        var address = new SleipnirRequest { Controller = "Address", Method = "GetById", Params = JsonNode.Parse("[]"), Id = "Address.GetById" };

        var responses = await client.Call(new SleipnirMultiRequest
        {
            Requests = new List<SleipnirRequest> { order, customer, address },
        });

        responses.Should().NotContainNulls();
        // The readable ids are intact (in request order, which the echo preserves) — the exact
        // keys Get<T>/<GetError> fetch by.
        order.Id.Should().Be("Order.GetById", "an unambiguous id survives the send untouched");
        customer.Id.Should().Be("Customer.GetById");
        address.Id.Should().Be("Address.GetById");

        var mcr = new SleipnirMultiCallResponse { Responses = responses!.ToList() };
        // The server's echo assigns "call-1/2/3" in request order — fetch by name and by position
        // must both work (T=string: data is a plain JSON string).
        mcr.Get<string>("Order.GetById").Should().Be("call-1");
        mcr.Get<string>("Customer.GetById").Should().Be("call-2");
        mcr.GetAt<string>(2).Should().Be("call-3");
        mcr.Get<string>("Nothing.GetById").Should().BeNull("an unknown name has no member");
        mcr.GetAt<string>(99).Should().BeNull("an out-of-range index has no member");
    }

    [Fact]
    public async Task GetAt_DistinguishesTwoMembersSharingAnId()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        // Two calls to the SAME method without .Named(...) share the builder-default id — Get<T>
        // by name can only ever return one of them; GetAt<T> by position distinguishes them.
        // (Within ONE batch only the FIRST member's id registers as the pending key, so the
        // second member's identical readable id still passes the free check: both are sent
        // unchanged, the server echoes the same name for both.)
        var responses = (await client.Call(new SleipnirMultiRequest
        {
            Requests = new List<SleipnirRequest> { BuilderDefaultRequest(), BuilderDefaultRequest() },
        }))!.ToList();

        responses.Should().NotContainNulls();
        responses[0]!.Id!.Should().Be("Projects.ListProjects");
        responses[1]!.Id!.Should().Be("Projects.ListProjects", "same name for both members");

        var mcr = new SleipnirMultiCallResponse { Responses = responses };
        mcr.GetAt<string>(0).Should().NotBeNull();
        mcr.GetAt<string>(1).Should().NotBeNull();
        // Distinct echo values ("call-N") — position, not name, tells them apart.
        mcr.GetAt<string>(0).Should().NotBe(mcr.GetAt<string>(1));
    }

    [Fact]
    public async Task CallerChosenExplicitId_IsKeptVerbatim()
    {
        await using var server = new CorrelationWsServer();
        server.Start();
        await using var client = new SleipnirWebSocketClient(server.BaseUrl,
            callTimeout: TimeSpan.FromSeconds(5));

        var request = new SleipnirRequest
        {
            Controller = "Projects",
            Method = "ListProjects",
            Params = JsonNode.Parse("[]"),
            Id = "my-call-42", // caller's correlation handle — must not be rewritten
        };
        var response = await client.Call(request);

        response.Should().NotBeNull();
        response!.Code.Should().Be(200);
        response.Id.Should().Be("my-call-42",
            "a caller-chosen id is the caller's correlation handle (JSON-RPC semantics)");
    }
}
