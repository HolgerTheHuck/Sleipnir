# Security Policy

## Supported Versions

| Version | Supported | Notes |
|---------|-----------|-------|
| 1.1.x   | ✅ Active | Current release — security fixes applied. |
| 1.0.x   | ⚠️ Maintenance | Critical fixes only; upgrade to 1.1.x recommended. |
| < 1.0   | ❌ Unsupported | Pre-release / internal. |

## Reporting a Vulnerability

**Do not open a public GitHub issue for security vulnerabilities.**

Instead, report vulnerabilities privately:

1. Use [GitHub's private vulnerability reporting](https://github.com/HolgerTheHuck/Sleipnir/security/advisories/new) (preferred), or
2. Email the maintainer directly.

Please include:

- A clear description of the vulnerability and its impact.
- The affected transport (REST, WebSocket, SignalR, JSON-RPC).
- Reproduction steps or a proof-of-concept.
- If known, the audit finding code (F1–F12).

**Response timeline:**

- **Acknowledgement:** within 48 hours.
- **Initial assessment:** within 7 days.
- **Fix or mitigation:** target 30 days (severity-dependent); a security advisory is published when the fix is released.

We follow [coordinated disclosure](https://security.github.com/web/best-practices/communicate-possible-security-issue): we'll work with you on a fix and a public advisory before disclosure.

## Security Posture

Sleipnir is designed as a **code-first RPC framework** — your C# classes are the contract, and the framework dispatches calls to them. The security model is **defense in depth**, with the trust boundary at the transport layer:

### Authentication & Authorization

- **Sleipnir does not run its own identity provider.** It reads `HttpContext.User` — configure your auth scheme (JWT bearer, cookies, mTLS via reverse proxy) *before* the Sleipnir transport, so `HttpContext.User` is populated.
- **`RequireAuthentication`** (default `false` for south-bound, non-breaking): when `true`, every method requires an authenticated user unless it explicitly opts out with `[SleipnirAnonymous]`.
- **`[SleipnirAuthorise]`** — require authentication; with `Role = "Admin"`, require that role (`IsInRole`).
- **`[SleipnirAuthorise(Policy = "...")]`** (1.1.0) — evaluate an ASP.NET Core authorization policy via `IAuthorizationService`.
- **`[SleipnirAnonymous]`** — deliberate opt-out for health checks, public handshakes, etc.
- **403 vs 401** (1.1.0) — `ForbiddenAccessException` distinguishes "authenticated but not permitted" (403, `PermissionDenied`) from "not authenticated" (401, `Unauthenticated`).
- **WebSocket principal revalidation** (`RevalidatePrincipal`, opt-in, default `null`) — a WebSocket connection is authenticated **once at the handshake**: the connection is one long-lived request and the host's authentication middleware does not run again, so a token revoked, a session deleted, or an admin role downgraded afterwards keeps working on the open connection until the client reconnects (REST/SSE re-run authentication per request and have no such gap). With the hook set, the WebSocket middleware re-checks the principal **per dispatched message** (per-message mode) or — with `PrincipalRevalidationInterval` — on the first check after the interval has elapsed since the last run or the handshake (cheaper, but a revocation detection window up to ~2× the interval: a message-triggered run just before a timer tick postpones the tick's hook call by its own timestamp). Revalidation also runs **on a per-connection idle timer** independently of inbound traffic, so a connection that stops sending calls/subscriptions is still revoked and closed: in per-message mode the idle scan runs every 30 s (fixed, `IdleRevalidationScanPeriod`); in interval mode it tick-uses the configured interval. Elapsed-time measurement is **monotonic** (`Stopwatch`) — a backward system-clock step cannot silently suppress checks. Contract: return `null` → revoke (401 error frame, then close 1008 PolicyViolation); return a principal → it **replaces** `HttpContext.User` for the rest of the connection (a downgraded role takes effect on the next message); a throwing hook fails closed (500 frame + close). The 401/500 terminal frame **echoes the correlation id of the message that triggered the revalidation** when one is in flight (per-message path, in-flight call — the bundled clients resolve it directly); on the idle path no id exists, the frame is uncorrelated. Delivery of the terminal frame is **reliable**: it travels in the send loop's reserved post-drain state (never through the droppable event queue), is written after the queue drain and before the close handshake, and no event frame can follow it. Client contract (bundled C# + TS WebSocket clients): an **uncorrelated** 401/500 frame with an empty id is kept as the pending **close reason** — in-flight/pending calls and subscriptions end with the real code + message instead of the generic "connection closed" transport error, while correlated frames resolve their caller directly. The hook runs between messages (receive loop) and on the idle timer, so it can run concurrently with a dispatch of the other site — the `context.User` swap is an atomic reference replacement; a concurrently dispatching call binds against either the old or the new principal, and both terminal paths are single-shot (no duplicate 401 frames or close attempts).

See [`SECURITY_GUIDE.md`](SECURITY_GUIDE.md) for the full posture matrix and deployment checklist.

### Size & Cost Controls (DoS Surface)

- **`MaximumBatchSize`** — caps the number of requests in a batch (default 0 = unlimited; set > 0 for north-bound).
- **`MaxParameterArrayLength`** / **`MaxResultElementCount`** — cardinality caps for array parameters and results (default 1000 / 10000).
- **`MaxDependencyPathLength`** / **`AllowRecursiveDescent`** — limit client-controlled JsonPath evaluation (default 256 / `true`).
- **`RateLimitPermitLimit`** — fixed-window rate limiting on REST endpoints and SignalR hub (default 0 = off; set > 0 for north-bound).
- **Body caps** — REST 1 MB (`RequestSizeLimitAttribute`), WebSocket 1 MB message (`MaxMessageSize`).

### Transport Gates

- **WebSocket upgrade** — rejected with 401 before `AcceptWebSocketAsync` when `RequireAuthentication` and unauthenticated. Handshake-only by design; for revocation on live connections see the **`RevalidatePrincipal`** hook under Authentication & Authorization.
- **SignalR hub** — `.RequireAuthorization()` applied when `RequireAuthentication`.
- **`?access_token=` (opt-in, `AcceptAccessTokenQuery`, default `false`)** — accepted only on the WebSocket upgrade and the SSE `/events/…` GETs, promoted to `Authorization: Bearer` before `UseAuthentication` (an existing header wins) and stripped from the query string for downstream logging. Never read on REST/JSON-RPC/discovery. Cookie auth remains the recommended browser path. See `TRANSPORT_REFERENCE.md` §7.
- **Discovery** — `GET /api/sleipnir/discovery` and `sleipnir.discover` gated behind auth when `RequireAuthentication` (attack-surface oracle).

### Structurally Safe

- **No code injection** — `Expression.Compile` builds delegates from server-controlled `MethodInfo`; client input flows as parameter values, never as code.
- **No path traversal** — dispatch is by name (`{Controller}_{Method}` dictionary lookup), not by path.
- **No polymorphic deserialization gadget** — `System.Text.Json` with server-side types from the method signature; no client-controlled `TypeNameHandling`.
- **Batch / WS / JSON-RPC do not bypass `[SleipnirAuthorise]`** — all paths run through `ResolveAndAuthorizeAsync`.
- **User interceptors do not run on batch elements (1.1.x)** — `ISleipnirInterceptor`/`ISleipnirBatchInterceptor` instances currently run only on the single-call path, not on batch request elements; authorization is unaffected (enforced structurally), but any custom interceptor logic (tenant isolation, validation, rate limiting) is silently bypassed on batches. Do not build a security control on the interceptor seam in 1.1.x — use `[SleipnirAuthorise]`/policies and the framework-level gates. Batch-pipeline routing is a known gap; a startup warning fires when `options.Interceptors` is non-empty.

## North-Bound Deployment Checklist

Before exposing Sleipnir to untrusted clients:

1. **Configure authentication** (JWT/Cookie/mTLS) that populates `HttpContext.User`.
2. **Set `SleipnirOptions`**: `RequireAuthentication = true`, `RateLimitPermitLimit > 0`, `MaximumBatchSize > 0`.
3. **Set `ASPNETCORE_ENVIRONMENT = Production`** (no stack-trace leaks via `EnableDetailedErrors`).
4. **Do not ship the DevUI** (`MapSleipnirDeveloperUi`) to untrusted clients — omit it or put it behind auth.
5. **Set Kestrel limits** (`MaxConcurrentConnections`, `MaxRequestBodySize`).
6. **Put a reverse proxy in front** — TLS termination, connection-rate limiting (especially for WebSocket), header filtering.
7. **Discovery is behind auth** (automatic with `RequireAuthentication`).
8. **Smoke test**: unauthenticated call → rejected; authenticated → 200; `[SleipnirAnonymous]` method → 200 unauth; `[SleipnirAuthorise("admin")]` without role → 401; batch > `MaximumBatchSize` → 400.
9. **WebSocket revocation policy** — decide how fast a revoked token / downgraded role must lose its open WebSocket connections. Default = at reconnect; set `RevalidatePrincipal` when that is too slow — with an idle timer closing revoked idle connections as well (per-message mode: up to 30 s idle scan; interval mode: up to ~2× `PrincipalRevalidationInterval` revocation detection window on fully idle connections).

Operational guide: [`SECURITY_GUIDE.md`](SECURITY_GUIDE.md).