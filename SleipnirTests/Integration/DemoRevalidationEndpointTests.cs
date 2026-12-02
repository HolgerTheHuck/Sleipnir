using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sleipnir.Services;
using Xunit;

namespace SleipnirTests.Integration;

/// <summary>
/// Code-review finding 3 — the demo revocation endpoint must bind its state from the
/// DOCUMENTED JSON request body (<c>POST /demo/revoke {"revoked": true}</c>). The pre-fix
/// endpoint accepted a bare <c>bool revoked</c> parameter, which Minimal APIs infer from
/// the route/query string — never the JSON body — so the documented request rejected with
/// a 400 "missing required query parameter" and the demo could not revoke its WebSocket
/// principal with its own documented format. Regression: the DTO body binding
/// (<see cref="DemoRevokeRequest"/>) works and GET mirrors the flipped state.
/// </summary>
public class DemoRevalidationEndpointTests
{
    [Fact]
    public async Task PostWithDocumentedJsonBody_BindsAndFlipsRevocationState()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<DemoLoginState>();
        var app = builder.Build();
        app.MapDemoRevokeState();
        app.MapDemoRevoke();
        await app.StartAsync();
        await using var _ = app;

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        // Exactly the request shape documented on the endpoint.
        var response = await client.PostAsync("/demo/revoke",
            new StringContent("{\"revoked\": true}", Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var postBody = await response.Content.ReadFromJsonAsync<JsonElement>();
        postBody.GetProperty("revoked").GetBoolean().Should().BeTrue();

        // The state is also visible via the GET endpoint and visible to the hook.
        var state = await client.GetFromJsonAsync<JsonElement>("/demo/revoke");
        state.GetProperty("revoked").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ExplicitNullInBody_RejectsWith400()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<DemoLoginState>();
        var app = builder.Build();
        app.MapDemoRevoke();
        await app.StartAsync();
        await using var _ = app;

        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        var response = await client.PostAsync("/demo/revoke",
            new StringContent("{\"revoked\": null}", Encoding.UTF8, "application/json"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest,
            "a null into the required bool property must not flip the demo state");
    }
}
