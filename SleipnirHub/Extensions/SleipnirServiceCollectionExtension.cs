using SleipnirCommon;
using SleipnirCommon.MessagePack;
using SleipnirCore.Attributes;
using SleipnirCore.Services;
using SleipnirCore.Services.Helper;
using MessagePack;
using Microsoft.AspNetCore.RateLimiting;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace SleipnirHub.Extensions
{
    public static class SleipnirServiceCollectionExtension
    {
        /// <summary>
        /// Registers Sleipnir with a configuration callback — this is the recommended
        /// entry point for a v1.0 server setup. WebSocket is the primary
        /// (default) channel; SignalR can be optionally enabled via
        /// <see cref="SleipnirOptions.UseSignalR"/>. The pipeline must subsequently call
        /// <c>app.UseWebSockets(); app.UseSleipnirWebSocket(); app.UseSleipnir();</c>
        /// (and <c>app.MapSleipnirEndpoints()</c> as needed).
        ///
        /// Usage:
        /// <code>
        /// builder.Services.AddSleipnir();                       // Defaults (WS primary)
        /// // or
        /// builder.Services.AddSleipnir(o =&gt;
        /// {
        ///     o.EnableDetailedErrors = builder.Environment.IsDevelopment();
        ///     o.RateLimitPermitLimit = 50;                  // only in prod
        ///     o.UseSignalR = true;                          // optional second channel
        /// });
        /// </code>
        /// </summary>
        public static IServiceCollection AddSleipnir(this IServiceCollection services,
            Action<SleipnirOptions>? configure = null)
        {
            var options = new SleipnirOptions();
            configure?.Invoke(options);
            return services.AddSleipnir(options);
        }

        public static IServiceCollection AddSleipnir(this IServiceCollection services,
            SleipnirOptions options)
        {
            // Store options as a singleton in DI so that the pipeline extensions
            // (UseSleipnirTransports/MapSleipnir) can read UseSignalR etc. without parameters.
            services.AddSingleton(options);

            // Opt-in ?access_token= fallback for the WebSocket upgrade + SSE (decision 6.3:
            // narrowly). The transports register their paths into this registry when mapped; the
            // startup filter puts the promoting middleware in front of the host's
            // UseAuthentication (a no-op unless AcceptAccessTokenQuery is on).
            services.AddSingleton<SleipnirCore.Services.SleipnirAccessTokenQueryPaths>();
            services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, SleipnirHub.Auth.SleipnirAccessTokenQueryStartupFilter>();

            // Observability registry (process-wide, lock-free): backs the
            // sleipnir.ws.connections / sleipnir.subscriptions.active ObservableGauges
            // (read by the Prometheus exporter at scrape time) and the JSON
            // /observability snapshot (read directly). Created eagerly here so the
            // static SleipnirConnectionRegistry.Instance / SleipnirMetrics gauge callbacks
            // are wired before the first request — the registry must count calls/batches
            // from the very first invocation, not only after a /observability GET resolves
            // the DI singleton. See SleipnirCore.Tracing.SleipnirConnectionRegistry.
            var connectionRegistry = new SleipnirCore.Tracing.SleipnirConnectionRegistry();
            SleipnirCore.Tracing.SleipnirConnectionRegistry.SetInstance(connectionRegistry);
            SleipnirCore.Tracing.SleipnirMetrics.SetConnectionRegistry(connectionRegistry);
            services.AddSingleton(connectionRegistry);

            // Which contracts the callers were built against + deprecated-method calls
            // (/observability "contracts", CONTRACT_EVOLUTION.md §7).
            services.AddSingleton<SleipnirCore.Tracing.SleipnirClientContractRegistry>();

            // Phase R (resume, experimental): process-wide store of durable event
            // subscriptions for [SleipnirEvent(Resumable = true)] — keeps the IObservable
            // source alive across disconnects, buffers events, replays from lastEventId.
            // Sibling of the connection registry; holds real per-subscription state.
            // See STABILITY.md §2 + docs/design/phase-3-events.md.
            services.AddSingleton<SleipnirCore.Services.SleipnirSubscriptionStore>(sp =>
                new SleipnirCore.Services.SleipnirSubscriptionStore(
                    connectionRegistry,
                    options.EventReplayBufferCapacity,
                    options.EventResumeTtl,
                    options.EventMaxDurableSubscriptions,
                    sp.GetService<Microsoft.Extensions.Logging.ILogger<SleipnirCore.Services.SleipnirSubscriptionStore>>()));

            if (options.UseSignalR)
            {
                // Add SignalR as the transport-layer.
                // Override the three HubOptions only when the caller has set them explicitly —
                // otherwise the SignalR default applies. In particular,
                // MaximumParallelInvocationsPerClient=0 (the SleipnirOptions int default) would
                // make SignalR throw when building the HubConnectionHandler (must be ≥ 1); in
                // that case we leave the SignalR default (1) in place instead of overriding it with 0.
                var fastHub = services.AddSignalR(
                    o =>
                    {
                        o.EnableDetailedErrors = options.EnableDetailedErrors;
                        if (options.MaximumReceiveMessageSize is { } maxMsg && maxMsg > 0)
                            o.MaximumReceiveMessageSize = maxMsg;
                        if (options.StreamBufferCapacity is { } cap && cap > 0)
                            o.StreamBufferCapacity = cap;
                        if (options.MaximumParallelInvocationsPerClient > 0)
                            o.MaximumParallelInvocationsPerClient = options.MaximumParallelInvocationsPerClient;
                    });

                if (options.UseMessagePack)
                {
                    // Custom Resolver: JsonElement (SleipnirResponse.Data since the single-pass
                    // fix) is serialized as native MessagePack tokens rather than as an
                    // escaped JSON string — no double-wrapping tax on the SignalR channel.
                    fastHub.AddMessagePackProtocol(o =>
                        o.SerializerOptions = MessagePackSerializerOptions.Standard
                            .WithResolver(JsonElementResolver.Instance));
                }
            }

            // Configure Minimal-API (REST) JSON options host-wide: camelCase +
            // relaxed encoder. Affects ALL Minimal-API endpoints of the host (Sleipnir is
            // the framework that provides the host) — Data (JsonElement) is then
            // serialized raw in a single pass, without a `"`-escape tax.
            // SleipnirResponseJsonConverter (write-only): writes DataBytes raw to the
            // wire via WriteRawValue → no JsonDocument tree on the server (single-pass optimization).
            services.ConfigureHttpJsonOptions(o =>
            {
                o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                o.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
                o.SerializerOptions.Converters.Add(new SleipnirResponseJsonConverter());
            });

            // Rate Limiting – always register to ensure UseRateLimiter works.
            services.AddRateLimiter(rateLimiterOptions =>
            {
                if (options.RateLimitPermitLimit > 0)
                {
                    rateLimiterOptions.AddFixedWindowLimiter("sleipnir", opt =>
                    {
                        opt.PermitLimit = options.RateLimitPermitLimit;
                        opt.Window = TimeSpan.FromSeconds(options.RateLimitWindowSeconds);
                        opt.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
                        opt.QueueLimit = 0;
                    });
                    rateLimiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                }
            });

            // Add the SleipnirService
            // Singleton for performance-reasons.
            // The SleipnirService will create a scope for the controllers.
            services.AddSingleton<ISleipnirCore>(sp =>
            {
                var invoker = new SleipnirCore.Services.SleipnirInvoker(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetService<Microsoft.Extensions.Logging.ILogger<SleipnirCore.Services.SleipnirInvoker>>()
                        ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SleipnirCore.Services.SleipnirInvoker>.Instance,
                    sp.GetService<IEnumerable<SleipnirCore.Services.ISleipnirInterceptor>>());

                // Client-contract usage + deprecated-method calls (CONTRACT_EVOLUTION.md §7).
                invoker.ClientContracts = sp.GetService<SleipnirCore.Tracing.SleipnirClientContractRegistry>();

                // Enable detailed errors when explicitly requested or in Development.
                var env = sp.GetService<Microsoft.Extensions.Hosting.IHostEnvironment>();
                invoker.EnableDetailedErrors = options.EnableDetailedErrors || (env?.IsDevelopment() ?? false);
                // Propagate the cardinality caps (default 1000/10000, 0 = unlimited).
                invoker.MaxParameterArrayLength = options.MaxParameterArrayLength;
                invoker.MaxResultElementCount = options.MaxResultElementCount;
                // Propagate the alias binding mode (default Weak; Strict = fragment must
                // fully cover the consumer type, otherwise 400 — see DEPENDENCY_BINDING.md).
                invoker.AliasBindingMode = options.AliasBindingMode;
                // Opt-in DataAnnotations parameter validation → 400 with error.errors.
                invoker.ValidateParameters = options.ValidateParameters;
                // Localizable 401/403 texts (ERROR_CATALOG.md §1.2); shared with the auth interceptor.
                invoker.Messages = options.Messages ?? new SleipnirCommon.Results.SleipnirMessages();
                // Event backpressure (Phase 3, experimental): per-subscription buffer capacity
                // + overflow strategy, overridable per event via [SleipnirEvent]. Defaults keep
                // the 1.1.x behavior (capacity 100, drop-oldest) — see STABILITY.md §2.
                invoker.EventBufferCapacity = options.EventBufferCapacity;
                invoker.EventBackpressureStrategy = options.EventBackpressureStrategy;
                // Phase R (resume, experimental): replay-buffer capacity for
                // [SleipnirEvent(Resumable = true)] events. The durable subscription
                // store (TTL/cap) is registered below. See STABILITY.md §2.
                invoker.EventReplayBufferCapacity = options.EventReplayBufferCapacity;
                // North-bound hardening (default non-breaking, see SECURITY.md):
                // RequireAuthentication = default-deny for unattributed methods;
                // MaximumBatchSize = fan-out DoS cap; JsonPath limits = client-path DoS cap.
                invoker.RequireAuthentication = options.RequireAuthentication;
                invoker.MaximumBatchSize = options.MaximumBatchSize;
                // TS-206: opt-in WebSocket principal revalidation — a revoked token or a
                // downgraded role takes effect on the next message instead of at reconnect.
                invoker.RevalidatePrincipal = options.RevalidatePrincipal;
                invoker.PrincipalRevalidationInterval = options.PrincipalRevalidationInterval;
                invoker.MaxDependencyPathLength = options.MaxDependencyPathLength;
                invoker.AllowRecursiveDescent = options.AllowRecursiveDescent;

                // Hotfix 1.1.1: set the policy evaluator for the batch path if
                // IAuthorizationService is available. The delegate encapsulates the ASP.NET Core
                // Authorization dependency so that SleipnirCore stays free of it.
                // On the single-call path the SleipnirAuthorizationInterceptor handles
                // policy evaluation; in the batch pre-pass CheckAuthorisation uses this delegate.
                var authService = sp.GetService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
                if (authService != null)
                {
                    invoker.PolicyEvaluator = async (ctx, policy) =>
                    {
                        var result = await authService.AuthorizeAsync(ctx.User, resource: null, policyName: policy);
                        return result.Succeeded;
                    };
                }

                return invoker;
            });

            // Register built-in interceptors (Phase 1: fixed order Auth → Logging).
            // Auth *before* Logging → Auth runs on the outside, rejects unauthorized calls
            // before the logging interceptor measures them (otherwise we log unauthorized traffic).
            // User interceptors from options.Interceptors come *after* the built-ins
            // (inside, closer to the method invocation) — they can build on resolved InvokeInfo
            // and authorized requests.
            if (options.RegisterBuiltInInterceptors)
            {
                // Auth (outer) — IAuthorizationService is optional (south-bound without
                // ASP.NET Core Authorization); policies are only evaluated when
                // registered. RequireAuthentication is propagated via the closure.
                services.AddSingleton<SleipnirCore.Services.ISleipnirInterceptor>(
                    sp => new SleipnirHub.Interceptors.SleipnirAuthorizationInterceptor(
                        sp.GetService<Microsoft.AspNetCore.Authorization.IAuthorizationService>(),
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SleipnirHub.Interceptors.SleipnirAuthorizationInterceptor>>(),
                        options.RequireAuthentication,
                        options.Messages));

                // Telemetry (middle) — tracing + metrics + OTel logging conventions.
                // Runs after Auth (measures only authorized traffic) and before Logging
                // (outer, wraps the method invocation with the pipeline span).
                services.AddSingleton<SleipnirCore.Services.ISleipnirInterceptor>(
                    sp => new SleipnirHub.Interceptors.SleipnirTelemetryInterceptor(
                        sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<SleipnirHub.Interceptors.SleipnirTelemetryInterceptor>>()));

                // Logging (inner, after Telemetry) — the existing built-in from v1.0
                // (duration logger, kept as a simple logger).
                services.AddSingleton<SleipnirCore.Services.ISleipnirInterceptor, SleipnirCore.Services.SleipnirLoggingInterceptor>();
            }

            // User interceptors (after built-ins → inner). The order in the
            // collection is preserved; IEnumerable<ISleipnirInterceptor> yields them
            // in DI registration order, and the pipeline is built reversed (last
            // runs first). Built-ins (above) are registered first → they run outer.
            foreach (var userInterceptor in options.Interceptors)
            {
                services.AddSingleton<SleipnirCore.Services.ISleipnirInterceptor>(_ => userInterceptor);
            }
            foreach (var userBatchInterceptor in options.BatchInterceptors)
            {
                services.AddSingleton<SleipnirCore.Services.ISleipnirBatchInterceptor>(_ => userBatchInterceptor);
            }

            // Register Fast-Controller as Scoped.
            // AutoDiscover=false controllers deliberately stay out of the bulk scan — they
            // are DI-registered only on explicit registration (Builder/Add<T> or Register<T>).
            // AutoDiscoverControllers=false (fluent builder path) disables the bulk scan; the
            // builder then registers its controllers with DI itself (see SleipnirControllerBuilder).
            if (options.AutoDiscoverControllers)
            {
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    foreach (Type type in TypeScanning.SafeGetTypes(assembly))
                    {
                        var attr = type.GetCustomAttributes(typeof(SleipnirControllerAttribute), true)
                            .OfType<SleipnirControllerAttribute>().FirstOrDefault();
                        if (attr != null && attr.AutoDiscover)
                        {
                            services.AddScoped(type);
                        }
                    }
                }
            }

            return services;
        }

        public static IApplicationBuilder UseSleipnir(
            this IApplicationBuilder app)
        {
            var sleipnirService = app.ApplicationServices.GetService<SleipnirCore.Services.ISleipnirCore>();
            if (sleipnirService == null)
            {
                return app;
            }

            // R5: ISleipnirInterceptor/ISleipnirBatchInterceptor run on the single-call path only in
            // 1.1.x — batch elements bypass the interceptor seam (authorization is unaffected;
            // it is enforced structurally). Warn once at startup when a user registered custom
            // interceptors, so the bypass does not stay silent. The real fix (route the batch path
            // through the pipeline) is still open.
            var startupOptions = app.ApplicationServices.GetService<SleipnirOptions>();
            if (startupOptions?.Interceptors.Count > 0 || startupOptions?.BatchInterceptors.Count > 0)
            {
                var loggerFactory = app.ApplicationServices.GetService<Microsoft.Extensions.Logging.ILoggerFactory>();
                loggerFactory?.CreateLogger("Sleipnir")
                    .LogWarning(
                        "Sleipnir: user interceptors (Interceptors={InterceptorCount}, BatchInterceptors={BatchInterceptorCount}) " +
                        "currently run on the single-call path only, not on batch request elements " +
                        "(/json/multi, WebSocket multi, JSON-RPC batch). Authorization is unaffected (enforced structurally), " +
                        "but any custom interceptor logic is bypassed on batches. " +
                        "See SECURITY_GUIDE.md.",
                        startupOptions.Interceptors.Count, startupOptions.BatchInterceptors.Count);
            }

            // If a SleipnirControllerBuilder was registered (fluent API), use it
            var builder = app.ApplicationServices.GetService<SleipnirControllerBuilder>();
            if (builder != null)
            {
                builder.Apply(app.ApplicationServices, sleipnirService);
                WarnAboutOpaqueContractTypes(app.ApplicationServices, sleipnirService);
                return app;
            }

            // Fallback: register all auto-discovered [SleipnirController] types.
            // AutoDiscover=false controllers (e.g. deliberately invalid test fixtures)
            // are skipped here — they are registered only explicitly.
            // AutoDiscoverControllers=false without a fluent builder would be a setup error
            // (no controllers registered) — we still honor it so the
            // flag stays consistent across both layers (DI registration above, invoker registration here).
            var options = app.ApplicationServices.GetService<SleipnirOptions>();
            if (options is { AutoDiscoverControllers: false })
                return app;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (Type type in TypeScanning.SafeGetTypes(assembly))
                {
                    var attr = type.GetCustomAttributes(typeof(SleipnirControllerAttribute), true)
                        .OfType<SleipnirControllerAttribute>().FirstOrDefault();
                    if (attr != null && attr.AutoDiscover)
                    {
                        sleipnirService.Register(type);
                    }
                }
            }

            WarnAboutOpaqueContractTypes(app.ApplicationServices, sleipnirService);
            return app;
        }

        /// <summary>
        /// Opaque contract types are otherwise silent: a return/parameter/event/property type that
        /// discovery cannot model reaches every generated client as unknown/object, and nobody
        /// notices until the first property access. One startup warning lists the sites while the
        /// fix (a DTO in the API project) is still cheap. Builds the discovery once — it is cached
        /// for the first discovery request anyway.
        /// </summary>
        private static void WarnAboutOpaqueContractTypes(IServiceProvider services, SleipnirCore.Services.ISleipnirCore core)
        {
            var logger = services.GetService<Microsoft.Extensions.Logging.ILoggerFactory>()?.CreateLogger("Sleipnir");
            if (logger == null || !logger.IsEnabled(Microsoft.Extensions.Logging.LogLevel.Warning))
                return;
            try
            {
                var usages = DiscoveryOpaqueScan.Find(core.GetDiscoveryInfo());
                if (usages.Count == 0)
                    return;

                const int max = 20;
                var sites = string.Join("; ", usages.Take(max).Select(u => $"{u.Site}: {u.NativeName}"))
                            + (usages.Count > max ? $"; … ({usages.Count - max} more)" : "");
                logger.LogWarning(
                    "Sleipnir discovery: {Count} contract usage(s) are opaque — generated clients see them as " +
                    "unknown/object: {Sites}. A type is opaque when it is declared outside the controller assemblies " +
                    "(e.g. a Core/Domain project) or is a framework type. Map it to a DTO in the API project, or mark " +
                    "it [SleipnirDataContract] to expand it. A non-generic SleipnirResponse return stays opaque — " +
                    "return SleipnirResponse<T> to keep the payload type. See DISCOVERY_REFERENCE.md.",
                    usages.Count, sites);
            }
            catch (Exception ex)
            {
                // A diagnostic must never break startup; the discovery endpoint reports real failures.
                logger.LogDebug(ex, "Sleipnir: opaque contract-type scan failed.");
            }
        }
    }
}
