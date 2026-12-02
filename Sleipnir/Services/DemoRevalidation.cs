using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Sleipnir.Services;

/// <summary>Request body for the demo revocation endpoint.</summary>
public sealed record DemoRevokeRequest(bool Revoked);

/// <summary>
/// Maps the TS-206 demo control endpoints (GET reads, POST flips the server-side
/// revocation the <see cref="DemoLoginState.RevalidateAsync"/> hook reads).
/// Code-review finding 3: the POST binds its state as a JSON request body via
/// <see cref="DemoRevokeRequest"/> — a bare <c>bool revoked</c> parameter in a Minimal
/// API binds from the route/query string, never from the JSON body, so the documented
/// request <c>{"revoked": true}</c> rejected with 400 "missing query parameter".
/// </summary>
public static class DemoRevalidationEndpoints
{
    public static IEndpointConventionBuilder MapDemoRevokeState(this IEndpointRouteBuilder endpoints)
        => endpoints.MapGet("/demo/revoke", (DemoLoginState login) => Results.Ok(new { login.Revoked }))
            .WithName("GetDemoRevocationState");

    public static IEndpointConventionBuilder MapDemoRevoke(this IEndpointRouteBuilder endpoints)
        => endpoints.MapPost("/demo/revoke", (DemoLoginState login, DemoRevokeRequest body) =>
        {
            login.SetRevoked(body.Revoked);
            return Results.Ok(new { login.Revoked });
        })
        .WithName("SetDemoRevocationState");
}

/// <summary>
/// In-memory login state for the TS-206 demo: which bearer token is valid and whether
/// the corresponding "user" has been revoked server-side since their WebSocket
/// connection was established. Deliberately simple — this is the demo stand-in for a
/// real identity/UserStore, which is application domain (see SECURITY.md).
/// </summary>
public sealed class DemoLoginState
{
    /// <summary>Static demo bearer token (accepted by <see cref="DemoAuthHandler"/>).</summary>
    public const string ValidToken = "demo-token";

    private volatile bool _revoked;

    /// <summary>Whether the demo user is currently locked (server-side revocation).</summary>
    public bool Revoked => _revoked;

    public void SetRevoked(bool revoked) => _revoked = revoked;

    /// <summary>
    /// The <c>SleipnirOptions.RevalidatePrincipal</c> hook. Runs before every dispatched
    /// WebSocket message (no interval configured → per-message mode). Revoked user →
    /// <c>null</c> (the transport closes the connection with 401 + close 1008);
    /// otherwise keep the principal the connection currently has.
    /// </summary>
    public Task<ClaimsPrincipal?> RevalidateAsync(HttpContext context)
        => Task.FromResult<ClaimsPrincipal?>(_revoked ? null : context.User);
}

/// <summary>
/// Minimal demo authentication scheme: a bearer token "demo-token" yields an
/// authenticated principal named "demo" with role "Admin". Everything else stays
/// anonymous — the demo shows that an *authenticated* WebSocket connection is killed on
/// revocation while anonymous traffic is untouched.
/// </summary>
public sealed class DemoAuthOptions : AuthenticationSchemeOptions { }

public sealed class DemoAuthHandler : AuthenticationHandler<DemoAuthOptions>
{
    public const string SchemeName = "DemoBearer";

    public DemoAuthHandler(IOptionsMonitor<DemoAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder) { }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var auth = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Task.FromResult(AuthenticateResult.NoResult());

        if (!string.Equals(auth["Bearer ".Length..].Trim(), DemoLoginState.ValidToken, StringComparison.Ordinal))
            return Task.FromResult(AuthenticateResult.Fail("Invalid demo token."));

        var identity = new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Name, "demo"), new Claim(ClaimTypes.Role, "Admin") },
            DemoAuthHandler.SchemeName);
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), DemoAuthHandler.SchemeName)));
    }
}
