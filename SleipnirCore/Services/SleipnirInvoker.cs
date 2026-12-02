using System.Collections.Concurrent;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using SleipnirCore.Attributes;
using System.Net;
using System.Text.Json.Nodes;
using SleipnirCore.Model.Messages.Mex;
using SleipnirCore.Services.Helper;
using System.Diagnostics;
using SleipnirCore.Tracing;
using Microsoft.Extensions.Logging; // Für JsonPath.Net
using SleipnirCommon.Results;
using SleipnirCommon.Models;
using SleipnirCommon;

namespace SleipnirCore.Services
{
    public class SleipnirInvoker : ISleipnirCore
    {
        private readonly ConcurrentDictionary<string, Type> _routeHandlers = new();
        private readonly ConcurrentDictionary<string, InvokeInfo> _invokeCache = new();

        private readonly SleipnirDiscoveryService _discoveryService;
        private readonly IServiceScopeFactory _serviceScopeFactory;

        private readonly ILogger<SleipnirInvoker> _logger;
        private readonly List<ISleipnirInterceptor> _interceptors;

        /// <summary>
        /// Hotfix 1.1.1: Optionaler Policy-Evaluator für Batch-Pfad. Wird von AddSleipnir
        /// (SleipnirHub) gesetzt, wenn IAuthorizationService verfügbar ist — erlaubt
        /// CheckAuthorisation, Policies auch im Batch-Pre-Pass auszuwerten (nicht nur
        /// im Single-Call-Pfad via SleipnirAuthorizationInterceptor). SleipnirCore bleibt frei
        /// von IAuthorizationService-Abhängigkeit; der Delegate kapselt sie.
        /// Signatur: (HttpContext, policyName) → true (erlaubt) / false (verweigert).
        /// </summary>
        public Func<HttpContext, string, Task<bool>>? PolicyEvaluator { get; set; }

        /// <summary>
        /// Records which client contract each resolved call came from, and calls to
        /// <c>[SleipnirDeprecated]</c> methods (CONTRACT_EVOLUTION.md §7). Set by <c>AddSleipnir</c>;
        /// null (a bare invoker) records nothing.
        /// </summary>
        public SleipnirClientContractRegistry? ClientContracts { get; set; }

        /// <summary>
        /// Records one resolved call. Reads the caller's contract from the HttpContext, so it runs
        /// only where the context may be touched: the single-call path, the serial batch pre-pass
        /// (<see cref="ResolveAndAuthorizeAsync"/>) and subscribe — never in the parallel fan-out.
        /// </summary>
        private void RecordContractUsage(HttpContext? context, InvokeInfo invokeInfo, string controller, string method)
        {
            var registry = ClientContracts;
            if (registry == null)
                return;
            var contract = SleipnirClientContractRegistry.Resolve(context);
            var current = _discoveryService.GetDiscoveryInfo().ContractHash;
            registry.RecordCall(contract, current);
            if (invokeInfo.Deprecated != null)
                registry.RecordDeprecatedCall(controller + "." + method, contract, current);
        }

        /// <summary>
        /// Wenn gesetzt, werden in Fehler-Responses die echten Exception-Details
        /// (SleipnirError.Details) befüllt. In Produktion auf false belassen, um keine
        /// internen Informationen an Clients preiszugeben. Wird durch AddSleipnir anhand
        /// von SleipnirOptions.EnableDetailedErrors bzw. IHostEnvironment.IsDevelopment() gesetzt.
        /// </summary>
        public bool EnableDetailedErrors { get; set; }

        /// <summary>
        /// Maximale Elementzahl eines Top-Level-Array-/Collection-Parameters (Default 1000,
        /// 0 = unbegrenzt). Schützt den Server vor Kardinalitäts-Sprengung, insb. beim
        /// @alias-Whole-Collection-Passthrough (server-seitig erzeugte Arrays — Body-Size-Limits
        /// greifen nicht). string/byte[] ausgenommen. Wird über AddSleipnir aus
        /// SleipnirOptions gesetzt; der Invoker-Default schützt auch einen nackten `new SleipnirInvoker()`.
        /// </summary>
        public int MaxParameterArrayLength { get; set; } = 1000;

        /// <summary>
        /// Maximale Elementzahl eines Top-Level-Array-/Collection-Rückgabewerts (Default 10000,
        /// 0 = unbegrenzt). Verhindert, dass ein Einzelergebnis den Server in Memory treibt.
        /// Greift materialisierte Collections (via ReturnResponse) und IAsyncEnumerable-Streams
        /// (Early-Stop in ConsumeAsyncEnumerable). string/byte[] ausgenommen.
        /// </summary>
        public int MaxResultElementCount { get; set; } = 10000;

        /// <summary>
        /// Wie ein extrahiertes @alias-Fragment an den Consumer-Parametertyp gebunden wird
        /// (Default Weak). Weak = STJ-Duck-Typing mit stillen Defaults (mächtig; das
        /// Subset-Fan-out funktioniert). Strict = das Fragment muss den Consumer-Typ
        /// vollständig decken (jede public read-write Eigenschaft muss im Fragment
        /// vorhanden sein), sonst 400 — schaltet nur die object→object-silent-default-
        /// Zeile um; cross-kind ist in beiden Modi 400. Greift nur @alias-sourced
        /// Parameter. Siehe DEPENDENCY_BINDING.md. Wird über AddSleipnir aus SleipnirOptions
        /// gesetzt; der Invoker-Default (Weak) gilt auch für einen nackten new SleipnirInvoker().
        /// </summary>
        public AliasBindingMode AliasBindingMode { get; set; } = AliasBindingMode.Weak;

        /// <summary>
        /// Opt-in DataAnnotations validation of every bound parameter (default <c>false</c>):
        /// parameter attributes plus the value's object graph (<see cref="SleipnirValidation"/>).
        /// A failure short-circuits with <c>400</c> <c>InvalidArgument</c> carrying
        /// <see cref="SleipnirError.Errors"/> — the controller method is not invoked. Runs in
        /// <c>BuildParameters</c>, so single calls, every batch mode and subscribes are covered.
        /// </summary>
        public bool ValidateParameters { get; set; }

        /// <summary>
        /// Texts of the framework-generated 401/403 messages (localizable). Set via
        /// <c>SleipnirOptions.Messages</c> in <c>AddSleipnir</c>; the defaults are the 1.x texts.
        /// Only <c>error.message</c> changes — code and category stay fixed.
        /// </summary>
        public SleipnirMessages Messages { get; set; } = new();

        /// <summary>
        /// Per-Subscription Buffer-Kapazität für Server-Push-Events
        /// (<c>[SleipnirEvent]</c> + <c>IObservable&lt;T&gt;</c>). <c>null</c> (Default)
        /// → Fallback 100. Ein positiver Wert deckelt den Buffer; Überschuss-Verhalten
        /// steuert <see cref="EventBackpressureStrategy"/>. Ignoriert bei Strategie
        /// <c>Unbounded</c>. Wird über AddSleipnir aus SleipnirOptions gesetzt; per-Event
        /// überschreibbar via <c>[SleipnirEvent(BufferCapacity = …)]</c>. Experimental (Phase 3).
        /// </summary>
        public int? EventBufferCapacity { get; set; }

        /// <summary>
        /// Überschuss-Strategie für vollen Event-Buffer (Default
        /// <see cref="EventBackpressureStrategy.DropOldest"/>). Wird über AddSleipnir aus
        /// SleipnirOptions gesetzt; per-Event überschreibbar via
        /// <c>[SleipnirEvent(BackpressureStrategy = …)]</c>. Experimental (Phase 3) —
        /// siehe <c>STABILITY.md</c> §2 und <c>EventBackpressureStrategy</c>.
        /// </summary>
        public EventBackpressureStrategy EventBackpressureStrategy { get; set; } = EventBackpressureStrategy.DropOldest;

        /// <summary>
        /// Replay-buffer capacity for <c>Resumable</c> events (Phase R) — how many events
        /// the server-side disconnect buffer retains per durable subscription (evict-oldest
        /// on overflow; <c>0</c> = unbounded). <c>null</c> (default) → fallback 1000. Set
        /// from <c>SleipnirOptions.EventReplayBufferCapacity</c> via <c>AddSleipnir</c>.
        /// Only relevant for <c>[SleipnirEvent(Resumable = true)]</c>. Experimental —
        /// see <c>STABILITY.md</c> §2.
        /// </summary>
        public int? EventReplayBufferCapacity { get; set; }

        /// <summary>
        /// North-Bound-Default-Deny. Wenn <c>true</c>, verlangt jede Methode ohne
        /// <c>[SleipnirAnonymous]</c> einen authentifizierten User; <c>[SleipnirAuthorise]</c>
        /// prüft weiterhin Rolle/Authentication. Default <c>false</c> (South-Bound,
        /// nicht breaking). Wird über AddSleipnir aus SleipnirOptions gesetzt. Siehe
        /// SECURITY.md.
        /// </summary>
        public bool RequireAuthentication { get; set; }

        /// <summary>
        /// Maximale Anzahl Requests pro Batch (Default 0 = unbegrenzt, nicht
        /// breaking). Backstop am Batch-Einstieg; die Transport-Multi-Endpunkte
        /// gate-n früher mit 400. Siehe SECURITY.md.
        /// </summary>
        public int MaximumBatchSize { get; set; }

        /// <summary>
        /// TS-206 (WebSocket principal revalidation, opt-in): hook that re-checks the
        /// principal before a WebSocket message is dispatched (return <c>null</c> =
        /// revoked → 401 frame + close; return of a principal replaces
        /// <c>HttpContext.User</c>). <c>null</c> = off. Set from
        /// <c>SleipnirOptions.RevalidatePrincipal</c> via <c>AddSleipnir</c>; read by the
        /// WebSocket middleware. See <c>SECURITY.md</c>.
        /// </summary>
        public Func<HttpContext, Task<System.Security.Claims.ClaimsPrincipal?>>? RevalidatePrincipal { get; set; }

        /// <summary>
        /// Interval for the principal revalidation (null/≤ 0 = before every message;
        /// the start point is the handshake). Set from
        /// <c>SleipnirOptions.PrincipalRevalidationInterval</c> via <c>AddSleipnir</c>.
        /// See <c>SECURITY.md</c>.
        /// </summary>
        public TimeSpan? PrincipalRevalidationInterval { get; set; }

        /// <summary>
        /// Maximale Länge eines client-kontrollierten dependencyMapping-JsonPath
        /// (Default 256, 0 = unbegrenzt). Wird an DependencyResolver.ExtractValue
        /// durchgereicht; ein zu langer Pfad wird vor der Evaluation verworfen.
        /// </summary>
        public int MaxDependencyPathLength { get; set; } = 256;

        /// <summary>
        /// Wenn <c>false</c>, werden <c>$..</c>-Pfade in dependencyMapping
        /// abgelehnt (vor der Evaluation). Default <c>true</c> (nicht breaking).
        /// </summary>
        public bool AllowRecursiveDescent { get; set; } = true;

        // camelCase + relaxed Encoder: Der Payload wird jetzt strukturiert (JsonElement)
        // in Data abgelegt und von den Transporten in einem Pass roh serialisiert —
        // kein Double-Wrapping mehr. UnsafeRelaxed verhindert dennoch `"`-Escaping im
        // Mantel (z. B. in ExposedDependencies-Strings oder Fehlermeldungen).
        private readonly JsonSerializerOptions _jsonSerializerOptions = new()
        {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };


        public SleipnirInvoker(IServiceScopeFactory serviceScopeFactory, ILogger<SleipnirInvoker> logger, IEnumerable<ISleipnirInterceptor>? interceptors = null)
        {
            _logger = logger;
            _serviceScopeFactory = serviceScopeFactory;
            _discoveryService = new SleipnirDiscoveryService(_routeHandlers);
            _interceptors = interceptors?.ToList() ?? new List<ISleipnirInterceptor>();
        }


        #region Registrierung von Controllern

        public void Register<T>()
        {
            Register(typeof(T));
        }

        // Registrierung läuft typischerweise einmal beim Start. Da wir bei
        // Namens-Kollisionen jetzt hart fehlschlagen (statt still TryAdd), sichern
        // wir die Prüf-und-Einfüge-Sequenz ab — sonst könnte eine konkurrente
        // Registrierung die Kollision schlucken, bevor wir sie bemerken.
        private readonly object _registrationLock = new();

        public void Register(Type controllerType)
        {
            var controllerAttr = GetAttribute<SleipnirControllerAttribute>(controllerType);
            if (controllerAttr == null) return;

            lock (_registrationLock)
            {
                // Controller-Name darf nicht von einem anderen Typ belegt sein.
                // Erneute Registrierung desselben Typs bleibt idempotent (z. B. bei
                // mehrfachem Register<T>() oder wiederholtem UseSleipnir()).
                if (_routeHandlers.TryGetValue(controllerAttr.Name, out var existingController)
                    && existingController != controllerType)
                {
                    throw new InvalidOperationException(
                        $"A Sleipnir controller named '{controllerAttr.Name}' is already registered " +
                        $"on type '{existingController.FullName}'. Controller names must be unique. " +
                        $"Either rename one [SleipnirController] or remove the duplicate.");
                }

                _routeHandlers.TryAdd(controllerAttr.Name, controllerType);

                // A registration after the first GetDiscoveryInfo() would otherwise stay
                // invisible until app restart — invalidate the cached DiscoveryInfo so the
                // newly registered controller/methods appear on the next discovery call.
                // (SleipnirDiscoveryService derives from _routeHandlers, so the cache only ever
                // holds a stale snapshot; this is the seam that keeps it current.)
                _discoveryService.InvalidateCache();

                foreach (var methodInfo in controllerType.GetMethods())
                {
                    var methodAttr = GetAttribute<SleipnirMethodAttribute>(methodInfo);
                    var eventAttr = GetAttribute<SleipnirEventAttribute>(methodInfo);

                    // A method is either a request/response call ([SleipnirMethod]) or a
                    // server-push event ([SleipnirEvent]) — never both. The two share the
                    // {Controller}_{name} dispatch namespace, so exactly one marker must be set.
                    if (methodAttr != null && eventAttr != null)
                        throw new InvalidOperationException(
                            $"Method '{controllerAttr.Name}.{methodInfo.Name}' is decorated with both " +
                            $"[SleipnirMethod] and [SleipnirEvent] — use exactly one. [SleipnirMethod] for " +
                            $"request/response calls, [SleipnirEvent] for server-push events (IObservable<T>).");

                    if (methodAttr == null && eventAttr == null)
                        continue;

                    bool isEvent = eventAttr != null;
                    string methodName = isEvent ? eventAttr!.Name : methodAttr!.Name;
                    string key = $"{controllerAttr.Name}_{methodName}";

                    // Return-type contract (fail-loud at registration, like name uniqueness below):
                    // an event method must return IObservable<T> directly (not Task-wrapped); a call
                    // method must NOT — a call returning IObservable<T> is a mis-marked event that
                    // would otherwise surface as an opaque 500 at invoke time.
                    if (isEvent && !IsIObservable(methodInfo.ReturnType))
                        throw new InvalidOperationException(
                            $"Method '{controllerAttr.Name}.{methodName}' is marked [SleipnirEvent] but does " +
                            $"not return IObservable<T>. Event methods must return IObservable<T>.");
                    if (!isEvent && IsIObservable(methodInfo.ReturnType))
                        throw new InvalidOperationException(
                            $"Method '{controllerAttr.Name}.{methodName}' returns IObservable<T> but is marked " +
                            $"[SleipnirMethod]. Use [SleipnirEvent] for server-push events.");

                    // Gleichnamige Sleipnir-Methoden/Events sind nicht erlaubt — Sleipnir hat keine
                    // parameterbasierte Überladungsauflösung, der Dispatch-Key ist rein
                    // namensbasiert. Eine stille TryAdd-First-wins-Doppelung wäre ein
                    // nicht-deterministischer Bug, also werfen wir laut zur Registrierungszeit.
                    // Erneute Registrierung derselben MethodInfo bleibt idempotent.
                    if (_invokeCache.TryGetValue(key, out var existing)
                        && existing.MethodInfo != methodInfo)
                    {
                        throw new InvalidOperationException(
                            $"Sleipnir method '{controllerAttr.Name}.{methodName}' is already registered " +
                            $"on '{existing.MethodInfo.DeclaringType?.FullName}.{existing.MethodInfo.Name}'. " +
                            $"Method/event names within a controller must be unique. Sleipnir does not resolve " +
                            $"overloads by parameters — give each method a distinct [SleipnirMethod]/[SleipnirEvent] name.");
                    }

                    var invokeInfo = new InvokeInfo()
                    {
                        MethodInfo = methodInfo,
                        IsEvent = isEvent,
                        EventBufferCapacity = isEvent ? eventAttr!.BufferCapacity : -1,
                        EventBackpressureStrategy = isEvent ? eventAttr!.BackpressureStrategy : EventBackpressureStrategy.Inherit,
                        EventResumable = isEvent && eventAttr!.Resumable,
                        // Methoden-Level schlägt Controller-Level (Default); beides null
                        // → im RequireAuthentication-Modus verlangt CheckAuthorisation
                        // mindestens IsAuthenticated, sonst default-allow (South-Bound).
                        AuthoriseAttribute = GetAttribute<SleipnirAuthoriseAttribute>(methodInfo)
                            ?? GetAttribute<SleipnirAuthoriseAttribute>(controllerType),
                        AnonymousAttribute = GetAttribute<SleipnirAnonymousAttribute>(methodInfo),
                        Deprecated = (GetAttribute<SleipnirDeprecatedAttribute>(methodInfo)
                                      ?? GetAttribute<SleipnirDeprecatedAttribute>(controllerType))?.Message,
                        CompiledInvocation = CompileInvocation(controllerType, methodInfo),
                        IsAsync = typeof(Task).IsAssignableFrom(methodInfo.ReturnType),
                        HasResult = GetHasResult(methodInfo)
                    };
                    _invokeCache.TryAdd(key, invokeInfo);
                }
            }
        }

        #endregion

        public DiscoveryInfo GetDiscoveryInfo()
        {
            var discovery = _discoveryService.GetDiscoveryInfo();
            return discovery;
        }

        #region Haupt-Invoke-Methoden

        // WARN (Hotfix 1.1.1): ISleipnirBatchInterceptor / SleipnirOptions.BatchInterceptors werden
        // aktuell NICHT aufgerufen — der Batch-Pfad geht direkt in ExecuteInParallel/etc.
        // ohne Batch-Interceptor-Pipeline. User-Interceptors aus SleipnirOptions.Interceptors
        // laufen ebenfalls nur im Single-Call-Pfad (InvokeDi(single)). Auth im Batch-Pfad
        // läuft über ResolveAndAuthorizeAsync → CheckAuthorisation (incl. Policy via
        // PolicyEvaluator, Hotfix 1.1.1). Batch-Interceptor-Pipeline = v1.2 geplant.
        public async Task<IEnumerable<SleipnirResponse?>> InvokeDi(
            IEnumerable<SleipnirRequest> requests,
            HttpContext? context,
            ExecutionMode mode = ExecutionMode.Parallel,
            CancellationToken ct = default)
        {
            var requestList = requests.ToList();

            // Batch-Cap-Backstop: die Transport-Multi-Endpunkte gate-n früher mit 400;
            // dieser Check schützt direkte In-Process-Aufrufer (Tests, ISleipnirCore-Konsumenten).
            if (MaximumBatchSize > 0 && requestList.Count > MaximumBatchSize)
                throw new InvalidOperationException(
                    $"Batch exceeds MaximumBatchSize ({MaximumBatchSize}): {requestList.Count} requests.");

            // GraphKey-Kollisions-Gate (audit 2026-08-22 / F3) — für ALLE Batch-Modi:
            // doppelte Ids oder id-lose Requests auf derselben Route kollidieren im
            // GraphKey-Raum. Primär betrifft das die @alias-Auflösung (GraphBuilder-
            // requestById überschreibt, priorResponses nimmt den letzten Write, Serial-
            // TryAdd schlägt still fehl → falsche Alias-Quelle), aber auch ohne Aliase
            // brechen doppelte Ids die Client-Korrelation (zwei Responses, eine Id).
            // Fail-loud am Batch-Eingang.
            var keyCollisionErrors = DetectGraphKeyCollisions(requestList);
            if (keyCollisionErrors != null)
                return keyCollisionErrors;

            // Batch-Parent-Activity (rpc.system + sleipnir.batch.mode/count). Null ohne Listener.
            using var batchActivity = SleipnirTracing.StartBatch(requestList, mode);

            // Batch-Metrics (sleipnir.batch.fan_out/count) — kostenneutral ohne MetricReader.
            SleipnirMetrics.RecordBatch(requestList, mode);

            // Auto-detect: if requests have DependencyMappings, use batch-based
            // topological execution regardless of the specified mode.
            if (requestList.Any(r => r.DependencyMapping != null && r.DependencyMapping.Count > 0))
            {
                batchActivity?.SetTag("sleipnir.batch.mode", "DependencyBatches");
                return await ExecuteInDependencyBatches(requestList, context, ct);
            }

            switch (mode)
            {
                case ExecutionMode.Parallel:
                    return await ExecuteInParallel(requestList, context, ct);

                case ExecutionMode.Serial:
                    return await ExecuteSequentially(requestList, context, ct);

                default:
                    throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        public async Task<SleipnirResponse?> InvokeDi(SleipnirRequest request, HttpContext? context, CancellationToken ct = default)
        {
            // Build the interceptor pipeline wrapping the actual execution.
            // Phase 1: Pipeline trägt SleipnirInvocationContext (HttpContext, später InvokeInfo/Activity).
            SleipnirInvocationDelegate pipeline = ctx => ExecuteSingleInvocationSimple(ctx.Request, ctx.HttpContext, ctx.CancellationToken);

            // Wrap interceptors in reverse order (last interceptor runs first).
            for (int i = _interceptors.Count - 1; i >= 0; i--)
            {
                var interceptor = _interceptors[i];
                var next = pipeline;
                pipeline = ctx => interceptor.InvokeAsync(ctx, next);
            }

            var stopwatch = Stopwatch.StartNew();
            // Call-Activity umschließt die ganze Interceptor-Pipeline — ein künftiger
            // Tracing-Interceptor würde zum Kind-Span, kein Double-Count. Null ohne Listener.
            using var activity = SleipnirTracing.StartCall(request);
            _logger.LogTrace("Starting RPC call {Controller}.{Method} with request ID {RequestId}", request.Controller, request.Method, request.Id);

            var invocationContext = new SleipnirInvocationContext
            {
                Request = request,
                HttpContext = context,
                CancellationToken = ct,
                Activity = activity,
            };

            SleipnirResponse? response;
            try
            {
                response = await pipeline(invocationContext);
                invocationContext.Response = response;
                SleipnirTracing.SetCallStatus(activity, response);
                _logger.LogDebug("RPC call {Controller}.{Method} completed. Status Code: {Code}", request.Controller, request.Method, response?.Code);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "RPC call {Controller}.{Method} failed.", request.Controller, request.Method);
                response = InternalServerError("An internal error occurred while processing the request.", ex);
                invocationContext.Response = response;
                SleipnirTracing.RecordException(activity, ex);
                SleipnirTracing.SetCallStatus(activity, response);
            }
            finally
            {
                stopwatch.Stop();
                _logger.LogTrace("RPC call {Controller}.{Method} took {Duration} ms", request.Controller, request.Method, stopwatch.ElapsedMilliseconds);
            }
            // RequestId auf allen Pfaden durchreichen (auch Fehlerpfade).
            if (response != null && string.IsNullOrEmpty(response.Id))
                response.Id = request?.Id ?? string.Empty;
            return response;
        }

        /// <summary>
        /// Phase 3 (Events): Resolve + Auth + Parameter-Binding, dann Methodenaufruf, der
        /// ein <c>IObservable&lt;T&gt;</c> zurückgeben muss. Gibt das Observable roh zurück
        /// (statt es zu serialisieren) — der Aufrufer subscribt darauf und pusht Events.
        /// Auth läuft über <see cref="CheckAuthorisation"/> (wie Calls); Parameter über
        /// <see cref="BuildParameters"/>. CancellationToken wird injiziert. Siehe
        /// <c>docs/design/phase-3-events.md</c>.
        /// </summary>
        public async Task<SleipnirSubscribeResult> SubscribeAsync(
            SleipnirRequest request, HttpContext? context, CancellationToken ct = default)
        {
            try
            {
                var controllerType = GetControllerType(request.Controller);
                if (controllerType == null)
                    return SleipnirSubscribeResult.Fail(ControllerNotFound(request.Controller));

                string key = $"{request.Controller}_{request.Method}";
                if (!_invokeCache.TryGetValue(key, out var invokeInfo))
                    return SleipnirSubscribeResult.Fail(MethodNotFound(request.Controller, request.Method));

                // An event method is subscribable; a call method is not. Reject before auth/bind/
                // invoke so a mis-targeted subscribe never executes the call method as a side effect.
                if (!invokeInfo.IsEvent)
                    return SleipnirSubscribeResult.Fail(BadRequest(
                        $"Method '{request.Method}' on controller '{request.Controller}' is not an event; " +
                        $"mark it with [SleipnirEvent] to make it subscribable."));

                // Auth (wie Calls — 401/403 Unterscheidung, Phase 1).
                try { await CheckAuthorisation(invokeInfo, context); }
                catch (UnauthorizedAccessException) { return SleipnirSubscribeResult.Fail(Unauthorized()); }
                catch (ForbiddenAccessException) { return SleipnirSubscribeResult.Fail(Forbidden()); }
                RecordContractUsage(context, invokeInfo, request.Controller, request.Method);

                // Parameter binden (wie Calls).
                var parameters = BuildParameters(request.Params, invokeInfo.MethodInfo!.GetParameters(),
                    $"{request.Controller}.{request.Method}", ct);
                if (parameters.Items == null) return SleipnirSubscribeResult.Fail(parameters.Response!);

                // Binary-Params (symmetrisch zu Calls, falls ein Event mal byte[]-Params braucht).
                InjectBinaryParameters(parameters.Items!, invokeInfo.MethodInfo.GetParameters(), request.BinaryData);

                // Controller via DI resolved + kompilierten Delegate aufrufen (wie ExecuteMethod).
                using var scope = _serviceScopeFactory.CreateScope();
                var instance = scope.ServiceProvider.GetService(controllerType);
                if (instance == null)
                    return SleipnirSubscribeResult.Fail(InternalServerError($"Controller '{request.Controller}' not registered in DI."));

                var result = invokeInfo.CompiledInvocation?.Invoke(instance, parameters.Items!);

                // Result must be IObservable<T> — otherwise the method is not a [SleipnirEvent].
                // Note: the direct test `result is IObservable<object?>` only works for
                // reference-type elements (IObservable<out T> covariance). Value-type
                // elements (IObservable<int> …) are not covariantly assignable to
                // IObservable<object?> and would be wrongly rejected as "not an IObservable<T>".
                // TryAsObservableObject takes the covariance cast for reference types (no
                // overhead) and builds a boxing adapter IObservable<object?> for value types,
                // boxing each T to object?.
                if (!TryAsObservableObject(result, out var observable))
                    return SleipnirSubscribeResult.Fail(BadRequest(
                        $"Method '{request.Method}' on controller '{request.Controller}' does not return an IObservable<T> — not a subscribable event."));

                // Backpressure pro-Subscription auflösen: Per-Event-Override schlägt globale
                // Option; Attribut-Sentinel (Inherit / -1) → globale Option; globale Option
                // null/Inherit → Default 100 / DropOldest. Unbounded ignoriert die Kapazität
                // (kapazitätslos). Die aufgelösten Werte trägt das Result an den
                // SubscriptionManager, der den Buffer pro Subscription damit anlegt.
                var globalStrategy = EventBackpressureStrategy == EventBackpressureStrategy.Inherit
                    ? EventBackpressureStrategy.DropOldest
                    : EventBackpressureStrategy;
                var strategy = invokeInfo.EventBackpressureStrategy != EventBackpressureStrategy.Inherit
                    ? invokeInfo.EventBackpressureStrategy
                    : globalStrategy;
                int capacity = strategy == EventBackpressureStrategy.Unbounded
                    ? 0
                    : (invokeInfo.EventBufferCapacity >= 0
                        ? invokeInfo.EventBufferCapacity
                        : (EventBufferCapacity ?? 100));
                if (capacity < 0) capacity = 100;

                // Phase R: replay-buffer capacity for Resumable events (Fallback 1000).
                var replayCapacity = invokeInfo.EventResumable
                    ? (EventReplayBufferCapacity is { } rc && rc > 0 ? rc : 1000)
                    : 0;

                return SleipnirSubscribeResult.Ok(observable, capacity, strategy,
                    resumable: invokeInfo.EventResumable, replayBufferCapacity: replayCapacity);
            }
            catch (Exception ex)
            {
                return SleipnirSubscribeResult.Fail(InternalServerError("An internal error occurred while subscribing.", ex));
            }
        }

        /// <summary>
        /// Phase R (resume): re-runs the same authorization a fresh <see cref="SubscribeAsync"/>
        /// runs, without re-invoking the controller method. The subscription manager calls this on
        /// a reconnect resume (with the ORIGINAL controller/method recorded on the durable state,
        /// not the client-claimed ones — so a caller cannot lie about the route to land a weaker
        /// auth check). Returns <c>null</c> when authorized; otherwise the 401/403 (or 404 if the
        /// route vanished) response the manager returns to the client while tearing down the
        /// durable subscription. Mirrors the auth prefix of <see cref="SubscribeAsync"/>.
        /// </summary>
        public async Task<SleipnirResponse?> AuthorizeSubscribeAsync(
            string controller, string method, HttpContext? context)
        {
            var controllerType = GetControllerType(controller);
            if (controllerType == null)
                return ControllerNotFound(controller);

            string key = $"{controller}_{method}";
            if (!_invokeCache.TryGetValue(key, out var invokeInfo))
                return MethodNotFound(controller, method);

            if (!invokeInfo.IsEvent)
                return BadRequest(
                    $"Method '{method}' on controller '{controller}' is not an event; " +
                    $"mark it with [SleipnirEvent] to make it subscribable.");

            try { await CheckAuthorisation(invokeInfo, context); }
            catch (UnauthorizedAccessException) { return Unauthorized(); }
            catch (ForbiddenAccessException) { return Forbidden(); }

            return null;
        }

        #endregion

        #region Ausführungs-Strategien

        private async Task<SleipnirResponse?> ExecuteSingleInvocationSimple(
            SleipnirRequest request,
            HttpContext? context,
            CancellationToken ct)
        {
            try
            {
                var controllerType = GetControllerType(request.Controller);
                if (controllerType == null)
                    return ControllerNotFound(request.Controller);

                string key = $"{request.Controller}_{request.Method}";
                if (!_invokeCache.TryGetValue(key, out var invokeInfo))
                    return MethodNotFound(request.Controller, request.Method);

                // An event method is subscribable only (kind:"subscribe"); a plain call to it
                // is a client misuse. Reject with an actionable 400 instead of attempting to
                // serialize the IObservable<T> (which would surface as an opaque 500).
                if (invokeInfo.IsEvent)
                    return BadRequest($"Method '{request.Method}' on controller '{request.Controller}' is a " +
                        $"server-push event; use kind:\"subscribe\" over WebSocket to subscribe.");

                try
                {
                    await CheckAuthorisation(invokeInfo, context);

                }
                catch (UnauthorizedAccessException)
                {
                    return Unauthorized();
                }
                catch (ForbiddenAccessException)
                {
                    return Forbidden();
                }
                RecordContractUsage(context, invokeInfo, request.Controller, request.Method);

                // Im Single-Call ohne Dependencies brauchen wir keine Alias-Auflösung:
                var parameters = BuildParameters(request.Params, invokeInfo.MethodInfo!.GetParameters(),
                    $"{request.Controller}.{request.Method}", ct);
                if (parameters.Items == null) return parameters.Response;

                // Inject binary data for byte[] parameters
                InjectBinaryParameters(parameters.Items!, invokeInfo.MethodInfo.GetParameters(), request?.BinaryData);

                var result = await ExecuteMethod(invokeInfo, controllerType, parameters.Items, ct);
                if (result != null)
                    result.Id = request?.Id ?? string.Empty;
                return result;
            }
            catch (Exception ex)
            {
                return InternalServerError("An internal error occurred while processing the request.", ex);
            }
        }


        private async Task<IEnumerable<SleipnirResponse?>> ExecuteInParallel(
            IEnumerable<SleipnirRequest> requests,
            HttpContext? context,
            CancellationToken ct)
        {
            var requestList = requests.ToList();

            // Serialer Auth-Pre-Pass: Lookup + Autorisierung pro Request. Das ist die einzige
            // Stelle, die den HttpContext berührt — bewusst serial, bevor der Fan-out per
            // Task.WhenAll die Ausführung parallelisiert. HttpContext ist nicht threadsicher;
            // durch den Pre-Pass erreicht die parallele Region den Context nie (OnAuthorization-
            // Overrides dürfen ebenfalls nicht concurrent darauf schreiben — s. CLAUDE.md).
            var decisions = new AuthDecision[requestList.Count];
            for (int i = 0; i < requestList.Count; i++)
                decisions[i] = await ResolveAndAuthorizeAsync(requestList[i], context, ct);

            // Fan-out (OHNE Context): nur ExecuteAuthorized läuft parallel. Es berührt weder den
            // Context noch teilt es veränderbares State — ExecuteMethod erzeugt eigenen DI-Scope.
            var results = await Task.WhenAll(
                requestList.Select((request, i) =>
                    decisions[i].IsError
                        ? Task.FromResult(decisions[i].Error)
                        : ExecuteAuthorized(request, decisions[i].Info!, decisions[i].ControllerType!, ct)));

            // RequestId durchreichen (Erfolgspfade setzen die Id bereits, Fehlerpfade nicht).
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i] != null && string.IsNullOrEmpty(results[i]!.Id))
                    results[i]!.Id = requestList[i].Id ?? string.Empty;
            }
            return results;
        }

        private async Task<IEnumerable<SleipnirResponse?>> ExecuteSequentially(
            IEnumerable<SleipnirRequest> requests,
            HttpContext? context,
            CancellationToken ct)
        {
            var requestList = requests.ToList();

            // GraphKey-Kollisions-Gate läuft zentral in InvokeDi (alle Batch-Modi).

            // Lookup nach Id für die @alias-Auflösung innerhalb der Sequenz.
            var responses = new ConcurrentDictionary<string, SleipnirResponse?>();
            // Ergebnis in Request-Reihenfolge sammeln — ConcurrentDictionary.Values
            // bewahrt KEINE Einfügereihenfolge, weshalb Batch-Clients, die über das
            // erste Array-Element korrelieren (WebSocket/SignalR: root[0].Id), ohne
            // diese Ordnung keinen Match finden und bis ins Timeout hängen. Der
            // Parallel-Pfad (ExecuteInParallel) gibt results bereits index-genau in
            // Request-Reihenfolge zurück — dieses Verhalten muss Serial ebenfalls halten.
            var orderedResults = new List<SleipnirResponse?>(requestList.Count);

            foreach (var current in requestList)
            {
                // Auth VOR Alias-Auflösung (audit 2026-08-22 / D4): der topologische Pfad
                // autorisiert im Pre-Pass vor der Substitution — der Serial-Pfad muss dasselbe
                // tun, sonst bekommt ein unautorisierter Request mit unversorgtem Alias eine
                // 400 (unresolved) statt der verdienten 401, und die Auflösungs-Fehler
                // verraten unautorisierbaren Aufrufern die Mapping-Form der Route.
                var decision = await ResolveAndAuthorizeAsync(current, context, ct);
                if (decision.IsError)
                {
                    var err = decision.Error!;
                    if (string.IsNullOrEmpty(err.Id))
                        err.Id = current?.Id ?? string.Empty;
                    responses.TryAdd(current?.Id ?? String.Empty, err);
                    orderedResults.Add(err);
                    continue;
                }

                // Verwende den neuen Mechanismus zum Auflösen von Abhängigkeiten
                var resolution = ResolveParameterValues(current, responses);
                if (resolution.Error != null)
                {
                    // Error-Response muss die Request-Id tragen, damit Clients den
                    // fehlerhaften Schritt korrelieren können — analog zum topologischen
                    // Pfad (ExecuteDependentRequestAsync setzt err.Id ebenfalls).
                    if (string.IsNullOrEmpty(resolution.Error.Id))
                        resolution.Error.Id = current?.Id ?? string.Empty;
                    responses.TryAdd(current?.Id ?? String.Empty, resolution.Error);
                    orderedResults.Add(resolution.Error);
                    continue;
                }

                var effectiveRequest = new SleipnirRequest()
                {
                    Id = current.Id,
                    Controller = current.Controller,
                    Method = current.Method,
                    Params = resolution.ResolvedParams,
                    DependencyMapping = current.DependencyMapping,
                    // Keep the raw binary for ExecuteAuthorized's byte[] injection (audit F1),
                    // symmetric to the topological path's `effective`.
                    BinaryData = current.BinaryData
                };

                // Ausführung mit dem bereits autorisierten Decision (Auth lief oben).
                SleipnirResponse? result = await ExecuteAuthorized(
                    effectiveRequest, decision.Info!, decision.ControllerType!, ct);

                if (result != null && string.IsNullOrEmpty(result.Id))
                    result.Id = current?.Id ?? string.Empty;
                responses.TryAdd(current?.Id ?? String.Empty, result);
                orderedResults.Add(result);
            }

            return orderedResults;
        }


        /// <summary>
        /// Führt Requests in topologischen Batches aus: unabhängige Requests laufen parallel
        /// (Task.WhenAll pro Batch), abhängige Requests warten auf ihre Provider aus früheren
        /// Batches. Der HttpContext wird <b>serial im Auth-Pre-Pass pro Batch</b> berührt —
        /// die parallele Ausführung greift nie concurrent darauf zu. Fehlgeschlagene Provider
        /// (401/Fehler/nicht-exportiert) werden propagiert: ihre Dependents laufen nicht, sondern
        /// bekommen eine erklärende 400 (siehe <see cref="ExplainUnavailability"/>), statt erst
        /// zur Laufzeit am fehlenden Alias mit nichtssagendem „Unresolved dependencies" zu
        /// scheitern. Die Transitivität fällt natürlich heraus: ein übersprungener Provider
        /// hat keine ExposedDependencies → seine Dependents werden im nächsten Batch ebenfalls
        /// als unavailable erkannt usw.
        /// </summary>
        private async Task<IEnumerable<SleipnirResponse?>> ExecuteInDependencyBatches(
            List<SleipnirRequest> requests,
            HttpContext? context,
            CancellationToken ct)
        {
            List<List<SleipnirRequest>> batches;
            try
            {
                batches = DependencyGraphBuilder.SortByDependencyBatches(requests);
            }
            catch (InvalidOperationException ex)
            {
                // Cycle detected OR self-dependency (audit D7) – return error for all requests.
                // Die konkrete Ursache steht in ex.Message (Cycle: "Cycle detected…";
                // Self-Dependency: "Request '<key>' depends on its own alias '@a'. …").
                _logger.LogWarning(ex, "Invalid dependency graph in request batch: {Reason}", ex.Message);
                return requests.Select(r => new SleipnirResponse
                {
                    Code = (int)HttpStatusCode.BadRequest,
                    Id = r.Id,
                    // Ursache durchreichen: Cycle- oder Self-Dependency-Meldung aus dem GraphBuilder.
                    Error = new SleipnirError { Code = 400, Message = ex.Message, RequestId = r.Id }
                });
            }

            // alias → Graph-Key des Providers (statisch aus den DependencyMapping-Keys). Muss
            // die gleiche Key-Auflösung wie DependencyGraphBuilder nutzen, damit die Propagierung
            // den Provider in priorResponses findet (siehe GraphKey).
            var aliasToProvider = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in requests)
            {
                if (r.DependencyMapping != null)
                {
                    foreach (var kvp in r.DependencyMapping)
                        aliasToProvider[kvp.Key] = GraphKey(r);
                }
            }

            // Duplicate-alias gate (fail-loud, analog zur Name-Uniqueness bei der Registrierung):
            // Zwei Requests, die denselben Alias exposen, machen die Auflösung nichtdeterministisch —
            // aliasToProvider nimmt "last in request order", während ResolveParameterValues die
            // ExposedDependencies ALLER priorResponses.Values merged (ConcurrentDictionary.Values
            // hat keine definierte Reihenfolge). Verfügbarkeitsprüfung könnte gegen Provider A
            // bestehen, während Provider B's Fragment injiziert wird. Daher: hart am Batch-Eingang
            // ablehnen, bevor irgendein Request läuft.
            var duplicateAliasErrors = DetectDuplicateAliasProviders(requests);
            if (duplicateAliasErrors != null)
                return duplicateAliasErrors;

            // GraphKey-Kollisions-Gate läuft zentral in InvokeDi (alle Batch-Modi) —
            // hier im topologischen Pfad kein zweiter Check nötig.

            var allResponses = new List<SleipnirResponse?>();

            // Extraktions-Fehler-Diagnose (audit D6): GraphKey → (alias → generischer Grund).
            // Füllt ExecuteAuthorized bei fehlgeschlagener Exposes-Extraktion; ExplainUnavailability
            // meldet dem Dependenden dann "extraction failed (<reason>)" statt "did not expose".
            var extractionFailures = new ConcurrentDictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);

            // Aufgetürmte Responses VORHERIGER Batches — abhängige Requests lesen hieraus ihre
            // @alias-Platzhalter (analog zu ExecuteSequentially) UND die Verfügbarkeits-
            // Propagierung schlägt hier nach, ob ein Provider fehlgeschlagen ist. Innerhalb
            // eines Batches sind die Requests per Kahn unabhängig, daher darf ein Batch nur
            // die Responses früherer Batches sehen (die Writes erfolgen erst nach Task.WhenAll,
            // also ohne Race innerhalb des Batches). Gekeyt nach GraphKey (nicht nach response.Id,
            // damit auch Request-Ids konsistent mit dem GraphBuilder aufgelöst werden).
            var priorResponses = new ConcurrentDictionary<string, SleipnirResponse?>();

            foreach (var batch in batches)
            {
                // Serialer Auth-Pre-Pass pro Batch (Context nur hier, serial): Lookup +
                // Autorisierung je Request, bevor der Fan-out die Ausführung parallelisiert.
                var decisions = new AuthDecision[batch.Count];
                for (int i = 0; i < batch.Count; i++)
                    decisions[i] = await ResolveAndAuthorizeAsync(batch[i], context, ct);

                // Fan-out (OHNE Context): Auth-Fehler → gemerkte Response; sonst Verfügbarkeits-
                // Check gegen priorResponses, dann @alias-Auflösung + ExecuteAuthorized.
                var batchResponses = await Task.WhenAll(batch.Select((request, i) =>
                    ExecuteDependentRequestAsync(request, decisions[i], priorResponses, aliasToProvider, extractionFailures, ct)));

                for (int i = 0; i < batchResponses.Length; i++)
                {
                    var response = batchResponses[i];
                    allResponses.Add(response);
                    if (response != null)
                        priorResponses[GraphKey(batch[i])] = response;
                }
            }

            return allResponses;
        }

        /// <summary>
        /// Graph-Key eines Requests — identisch zur Auflösung in
        /// <see cref="DependencyGraphBuilder.SortByDependencyBatches"/>: Request-Id, oder
        /// Fallback <c>Controller.Method</c> bei leerer Id. Gehäkelt mit dem GraphBuilder, damit
        /// die Verfügbarkeits-Propagierung den Provider in priorResponses findet.
        /// </summary>
        private static string GraphKey(SleipnirRequest r)
        {
            var id = r.Id ?? string.Empty;
            return !string.IsNullOrEmpty(id) ? id : $"{r.Controller}.{r.Method}";
        }

        /// <summary>
        /// Duplicate-alias gate: prüft, ob zwei Requests im Batch denselben Alias exposen.
        /// Gibt im Kollisionsfall per-Request-400s für ALLE Requests des Batches zurück
        /// (der Batch ist als Ganzes nicht ausführbar), sonst <c>null</c>. Vergleich ordinal
        /// — konsistent mit <see cref="aliasToProvider"/> und der Alias-Erkennung in
        /// <see cref="ReplaceDependencyByAliasCore"/>.
        /// </summary>
        private static List<SleipnirResponse?>? DetectDuplicateAliasProviders(List<SleipnirRequest> requests)
        {
            // alias → Graph-Key des ersten Providers (für die Fehlermeldung).
            var firstProviderByAlias = new Dictionary<string, string>(StringComparer.Ordinal);
            string? duplicateAlias = null;
            string duplicateProviderA = string.Empty, duplicateProviderB = string.Empty;

            foreach (var r in requests)
            {
                if (r.DependencyMapping == null) continue;
                foreach (var alias in r.DependencyMapping.Keys)
                {
                    if (firstProviderByAlias.TryGetValue(alias, out var first))
                    {
                        duplicateAlias = alias;
                        duplicateProviderA = first;
                        duplicateProviderB = GraphKey(r);
                        break;
                    }
                    firstProviderByAlias[alias] = GraphKey(r);
                }
                if (duplicateAlias != null) break;
            }

            if (duplicateAlias == null) return null;

            _ = duplicateProviderA; // in der Meldung unten verwendet
            var message =
                $"Duplicate alias '@{duplicateAlias}': provided by '{duplicateProviderA}' and '{duplicateProviderB}'. " +
                "Each alias must be exposed by exactly one request in the batch.";
            return requests.Select(r => new SleipnirResponse
            {
                Code = (int)HttpStatusCode.BadRequest,
                Id = r.Id,
                Error = new SleipnirError { Code = 400, Message = message, RequestId = r.Id }
            }).ToList();
        }

        /// <summary>
        /// GraphKey-Kollisions-Gate: prüft, ob zwei Requests im Batch auf denselben effektiven
        /// Graph-Key fallen (Request-Id, Fallback <c>Controller.Method</c> bei leerer Id).
        /// Kollisionen entstehen durch (a) zwei Requests mit derselben nicht-leeren Id,
        /// (b) zwei id-lose Requests auf derselben Route, oder (c) eine Request-Id, die
        /// zufällig dem <c>Controller.Method</c>-Fallback eines anderen Requests entspricht.
        /// Gibt im Kollisionsfall per-Request-400s für ALLE Requests zurück, sonst <c>null</c>.
        /// </summary>
        private static List<SleipnirResponse?>? DetectGraphKeyCollisions(List<SleipnirRequest> requests)
        {
            // key → Graph-Key des ersten Requests (für die Fehlermeldung).
            var firstByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            string? collidingKey = null;
            string collisionOwnerA = string.Empty, collisionOwnerB = string.Empty;

            foreach (var r in requests)
            {
                var key = GraphKey(r);
                if (firstByKey.TryGetValue(key, out var first))
                {
                    collidingKey = key;
                    collisionOwnerA = first;
                    collisionOwnerB = DescribeRequest(r);
                    break;
                }
                firstByKey[key] = DescribeRequest(r);
            }

            if (collidingKey == null) return null;

            var message =
                $"Duplicate request key '{collidingKey}': requests '{collisionOwnerA}' and '{collisionOwnerB}' " +
                "resolve to the same graph key. Give every request a unique id (or use distinct routes for id-less requests).";
            return requests.Select(r => new SleipnirResponse
            {
                Code = (int)HttpStatusCode.BadRequest,
                Id = r.Id,
                Error = new SleipnirError { Code = 400, Message = message, RequestId = r.Id }
            }).ToList();
        }

        /// <summary>Menschlich lesbare Beschreibung eines Requests für Fehlermeldungen:
        ///  die Id wenn vorhanden, sonst Controller.Method.</summary>
        private static string DescribeRequest(SleipnirRequest r)
            => !string.IsNullOrEmpty(r.Id) ? r.Id : $"{r.Controller}.{r.Method}";

        /// <summary>
        /// Führt einen einzelnen abhängigen Request im topologischen Pfad aus (parallel im Fan-out,
        /// KEIN HttpContext). Reihenfolge: Auth-Fehler aus dem Pre-Pass → Verfügbarkeits-
        /// Propagierung gegen priorResponses → @alias-Auflösung → ExecuteAuthorized.
        /// </summary>
        private async Task<SleipnirResponse?> ExecuteDependentRequestAsync(
            SleipnirRequest request,
            AuthDecision decision,
            ConcurrentDictionary<string, SleipnirResponse?> priorResponses,
            Dictionary<string, string> aliasToProvider,
            ConcurrentDictionary<string, Dictionary<string, string>> extractionFailures,
            CancellationToken ct)
        {
            // Auth-Fehler aus dem Pre-Pass → bereits getracete Response.
            if (decision.IsError)
            {
                var err = decision.Error!;
                if (string.IsNullOrEmpty(err.Id)) err.Id = request?.Id ?? string.Empty;
                return err;
            }

            // Verfügbarkeits-Propagierung: ist einer der konsumierten Aliase von einem
            // fehlgeschlagenen Provider nicht bedient? Dann läuft dieser Request nicht, sondern
            // bekommt eine erklärende 400 — spart die verschwendete Ausführung und benennt die
            // Ursache (statt nichtssagendem „Unresolved dependencies" weiter unten).
            var unavailable = ExplainUnavailability(request!, aliasToProvider, priorResponses, extractionFailures);
            if (unavailable != null)
            {
                if (string.IsNullOrEmpty(unavailable.Id)) unavailable.Id = request?.Id ?? string.Empty;
                return unavailable;
            }

            // @alias-Auflösung gegen priorResponses (bestehend).
            SleipnirRequest effective = request!;
            if (request?.Params != null)
            {
                var resolution = ResolveParameterValues(request, priorResponses);
                if (resolution.Error != null)
                {
                    var err = resolution.Error;
                    if (string.IsNullOrEmpty(err.Id)) err.Id = request?.Id ?? string.Empty;
                    return err;
                }
                effective = new SleipnirRequest()
                {
                    Id = request!.Id,
                    Controller = request.Controller,
                    Method = request.Method,
                    Params = resolution.ResolvedParams,
                    DependencyMapping = request.DependencyMapping,
                    // Keep the raw binary so ExecuteAuthorized can still inject it into a
                    // byte[] parameter after the alias resolution (audit F1 — without this
                    // copy the topological path lost BinaryData and the param stayed null).
                    BinaryData = request.BinaryData,
                };
            }

            var response = await ExecuteAuthorized(effective, decision.Info!, decision.ControllerType!, ct,
                extractionFailures, GraphKey(effective));
            if (response != null && string.IsNullOrEmpty(response.Id))
                response.Id = effective?.Id ?? string.Empty;
            return response;
        }

        /// <summary>
        /// Prüft, ob alle konsumierten @alias-Platzhalter eines Requests durch erfolgreiche
        /// Provider aus <paramref name="priorResponses"/> bedient sind. Liefert eine getracete
        /// 400-Response mit erklärender Meldung, sobald ein Alias nicht verfügbar ist — andernfalls
        /// null (verfügbar). Ursachen: kein Provider; ProviderResponse ist Fehler (401/4xx/5xx);
        /// Provider hat den Alias deklariert aber nicht exportiert (Pfad matchte nichts / void).
        /// </summary>
        private SleipnirResponse? ExplainUnavailability(
            SleipnirRequest request,
            Dictionary<string, string> aliasToProvider,
            ConcurrentDictionary<string, SleipnirResponse?> priorResponses,
            ConcurrentDictionary<string, Dictionary<string, string>>? extractionFailures = null)
        {
            if (request.Params == null)
                return null;

            var consumed = DependencyGraphBuilder.ExtractAliases(request.Params);
            if (consumed.Count == 0)
                return null;

            foreach (var alias in consumed)
            {
                if (!aliasToProvider.TryGetValue(alias, out var providerKey))
                    return TraceCallError(request,
                        BadRequest($"Dependency '@{alias}' unavailable: no provider exposes '@{alias}'."));

                if (!priorResponses.TryGetValue(providerKey, out var providerResponse) || providerResponse == null)
                    return TraceCallError(request,
                        BadRequest($"Dependency '@{alias}' unavailable: provider '{providerKey}' produced no result."));

                if (providerResponse.Code < 200 || providerResponse.Code >= 300)
                {
                    var reason = providerResponse.Code == (int)HttpStatusCode.Unauthorized
                        ? "was unauthorized (401)"
                        : $"returned HTTP {providerResponse.Code}";
                    return TraceCallError(request,
                        BadRequest($"Dependency '@{alias}' unavailable: provider '{providerKey}' {reason}."));
                }

                if (providerResponse.ExposedDependencies == null ||
                    !providerResponse.ExposedDependencies.ContainsKey(alias))
                {
                    // Diagnose (audit D6): wenn der Provider den Alias deklariert hatte, die
                    // Extraktion aber scheiterte (ungültiger Pfad, Cap, kein Match), nenne die
                    // echte Ursache statt des irreführenden "did not expose". Grund-Text ist
                    // generisch (kein Pfad-/Payload-Inhalt); ohne Eintrag bleibt die
                    // bisherige Meldung (z. B. void/null-Result).
                    if (extractionFailures != null &&
                        extractionFailures.TryGetValue(providerKey, out var failures) &&
                        failures.TryGetValue(alias, out var failReason))
                        return TraceCallError(request,
                            BadRequest($"Dependency '@{alias}' unavailable: provider '{providerKey}' " +
                                       $"failed to extract '@{alias}' ({failReason})."));

                    return TraceCallError(request,
                        BadRequest($"Dependency '@{alias}' unavailable: provider '{providerKey}' did not expose '@{alias}'."));
                }
            }

            return null;
        }

        /// <summary>Merkt einen Extraktions-Fehler am GraphKey des Providers (audit D6), damit
        /// die Verfügbarkeits-Propagierung dem Dependenden die echte Ursache melden kann.
        /// Thread-sicher: das Fan-out schreibt parallel, GraphKeys sind durch das D3-Gate
        /// eindeutig. Grund-Text bleibt generisch (kein Pfad-/Payload-Inhalt).</summary>
        private static void RecordExtractionFailure(
            ConcurrentDictionary<string, Dictionary<string, string>> extractionFailures,
            string graphKey, string alias, string reason)
        {
            var dict = extractionFailures.GetOrAdd(graphKey, _ => new Dictionary<string, string>(StringComparer.Ordinal));
            lock (dict) dict[alias] = reason;
        }


        /// <summary>
        /// Löst Alias-Platzhalter (@alias) in den Parametern eines Requests anhand der
        /// ExposedDependencies vorheriger Responses auf. Gibt BadRequest zurück, wenn
        /// ein Alias nicht auflösbar ist. Arbeitiert direkt auf dem nativen
        /// <see cref="SleipnirRequest.Params"/>-<see cref="JsonNode"/> (DeepClone, damit das
        /// DTO unverändert bleibt) und reicht den aufgelösten Knoten weiter — kein
        /// String-Roundtrip mehr.
        /// </summary>
        private (JsonNode? ResolvedParams, SleipnirResponse? Error) ResolveParameterValues(
            SleipnirRequest current,
            ConcurrentDictionary<string, SleipnirResponse?>? previousResponses)
        {
            var paramsNode = current.Params;
            if (paramsNode == null)
                return (null, null);

            // DeepClone: die Substitution mutiert den Knotenbaum — das DTO darf dabei
            // unverändert bleiben (ein Request-Objekt wird nicht doppelt aufgelöst,
            // aber der Clone bewahrt die Trennung sauber).
            JsonNode? parameterNode;
            try
            {
                parameterNode = paramsNode.DeepClone();
            }
            catch (Exception)
            {
                return (null, BadRequest("Invalid parameter JSON format."));
            }

            if (!ContainsAlias(parameterNode))
            {
                // Kein Alias → Strict hat nichts zu prüfen (nur @alias-sourced). Paranoid
                // prüft auch Literale: hier sind es ausschließlich Literale.
                if (AliasBindingMode == AliasBindingMode.Paranoid)
                {
                    var paranoidError = ParanoidBindingCheck(current, parameterNode);
                    if (paranoidError != null)
                        return (null, paranoidError);
                }
                return (parameterNode, null);
            }

            // Alle ExposedDependencies aus den bisherigen Responses zusammenführen.
            // ExposedDependencies ist Dictionary<string,string>: die Werte sind die
            // JSON-Form des extrahierten Fragments (ToJsonString), das in
            // ReplaceDependencyByAliasCore per JsonNode.Parse zu einem nativen Knoten wird.
            var mergedDependencies = new Dictionary<string, string>(StringComparer.Ordinal);
            if (previousResponses != null)
            {
                foreach (var response in previousResponses.Values)
                {
                    if (response?.ExposedDependencies != null)
                    {
                        foreach (var kv in response.ExposedDependencies)
                        {
                            mergedDependencies[kv.Key] = kv.Value;
                        }
                    }
                }
            }

            // Führe den Ersetzungsvorgang durch (und protokolliere die Ersetzungen für
            // den optionalen Strict-Binding-Check):
            var replacements = new List<AliasReplacement>();
            var unresolved = ReplaceDependencyByAlias(parameterNode, mergedDependencies, replacements);
            if (unresolved.Count > 0)
            {
                return (null, BadRequest($"Unresolved dependencies: {string.Join(", ", unresolved)}"));
            }

            // Strict-Modus: das Fragment muss den Consumer-Typ vollständig decken. Nur
            // @alias-sourced Parameter (replacements); Literale sind bewusst gesendet.
            if (AliasBindingMode == AliasBindingMode.Strict && replacements.Count > 0)
            {
                var strictError = StrictBindingCheck(current, replacements);
                if (strictError != null)
                    return (null, strictError);
            }
            else if (AliasBindingMode == AliasBindingMode.Paranoid)
            {
                // Paranoid: wie Strict, aber für ALLE Parameter (incl. Literale) und
                // rekursiv in verschachtelte Objekte/Array-Elemente. Liest direkt aus dem
                // aufgelösten parameterNode (Alias-Daten sind inzwischen injiziert).
                var paranoidError = ParanoidBindingCheck(current, parameterNode);
                if (paranoidError != null)
                    return (null, paranoidError);
            }

            return (parameterNode, null);
        }

        /// <summary>
        /// Strict-Binding-Check: für jede @alias-Ersetzung prüfen, ob das injizierte
        /// Fragment den deklarierten Consumer-Parametertyp vollständig deckt. Jede public
        /// read-write Eigenschaft des Consumer-Typs muss im Fragment-JSON (case-insensitiv,
        /// wie STJ liest) vorhanden sein — fehlt eine, würde STJ sie im Weak-Modus still
        /// defaulten; im Strict-Modus wird das zu einem harten 400. Skalare/Collection-/
        /// Dictionary-/object-Consumer haben keine prüfbaren Eigenschaften → übersprungen.
        /// Cross-kind wird hier nicht geprüft (STJ wirft ohnehin in beiden Modi).
        /// </summary>
        private SleipnirResponse? StrictBindingCheck(SleipnirRequest current, List<AliasReplacement> replacements)
        {
            // Consumer-Methoden-Signatur aus dem Route-Cache holen (gleicher Key wie beim Dispatch).
            if (!_invokeCache.TryGetValue($"{current.Controller}_{current.Method}", out var invokeInfo)
                || invokeInfo.MethodInfo == null)
                return null; // unbekannte Methode → der normale Ausführungspfad liefert die 404

            var byName = new Dictionary<string, ParameterInfo>(StringComparer.Ordinal);
            foreach (var p in invokeInfo.MethodInfo.GetParameters())
            {
                if (!string.IsNullOrEmpty(p.Name))
                    byName[p.Name] = p;
            }

            foreach (var rep in replacements)
            {
                if (!byName.TryGetValue(rep.ParamName, out var param))
                    continue; // Parameter unbekannt → BuildParameters liefert den Default/Fehler

                var required = RequiredPropertyNames(param.ParameterType);
                if (required.Count == 0)
                    continue; // Skalar/Collection/Dictionary/object — nichts zu decken.

                // Fragment als JsonObject parsen. Kein Object → STJ wird ohnehin 400 liefern
                // (cross-kind object→scalar bzw. scalar→object); Strict muss nicht vorwegnehmen.
                JsonObject? fragment;
                try { fragment = JsonNode.Parse(rep.FragmentJson) as JsonObject; }
                catch { continue; } // unparsebar → überlasse es STJ.
                if (fragment == null) continue;

                var present = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in fragment) present.Add(kvp.Key);

                var missing = required.Where(r => !present.Contains(r)).ToList();
                if (missing.Count > 0)
                {
                    var list = string.Join(", ", missing.Select(m => $"'{m}'"));
                    return BadRequest(
                        $"Strict alias binding: parameter '{rep.ParamName}' ({param.ParameterType.Name}) " +
                        $"requires property {list}, which is absent from the '@{rep.Alias}' fragment. " +
                        $"In weak mode this would be silently defaulted; in strict mode it is rejected.");
                }
            }
            return null;
        }

        /// <summary>Die deckungspflichtigen Eigenschaften eines Typs als (Wire-Name → CLR-
        ///  Property)-Paare: public read-write, ohne [JsonIgnore] (inkl. Condition), unter
        ///  ihrem STJ-Wire-Namen (JsonPropertyName/CamelCase-Policy). Der Strict/Paranoid-
        ///  Vergleich läuft gegen den Wire-Namen; die Rekursion in CollectMissing steigt
        ///  über die CLR-Property in den deklarierten Typ ab. Indexer, get-only und
        ///  nicht-public Setter ausgenommen. Liefert leer für Skalare/Strings/Arrays/
        ///  Dictionarys/object — diese haben keine deckbaren Eigenschaften. Pro Typ gecacht
        ///  (audit D5/R9.5).</summary>
        private static readonly ConcurrentDictionary<Type, List<(string WireName, PropertyInfo Property)>> CoverablePropertiesCache = new();

        private static List<string> RequiredPropertyNames(Type type)
            => CoverableProperties(type).Select(cp => cp.WireName).ToList();

        private static List<(string WireName, PropertyInfo Property)> CoverableProperties(Type type)
            => CoverablePropertiesCache.GetOrAdd(type, static t =>
            {
                var props = new List<(string, PropertyInfo)>();
                // Nullable<T> und Enums haben keine bindbaren Eigenschaften; string ebenso.
                if (Nullable.GetUnderlyingType(t) != null || t.IsEnum || t == typeof(string))
                    return props;
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.GetIndexParameters().Length > 0) continue;       // Indexer
                    if (!p.CanWrite) continue;                              // get-only (computed)
                    if (p.GetSetMethod(nonPublic: false) == null) continue; // kein public Setter

                    // STJ-Metadaten (audit D5): [JsonIgnore] respektieren — die Property
                    // wird nie deserialisiert, darf also nicht als "required" gelten.
                    var ignore = p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>();
                    if (ignore != null && ignore.Condition != JsonIgnoreCondition.Never)
                        continue;

                    // Wire-Name: [JsonPropertyName] schlägt die Naming-Policy. Der Strict/
                    // Paranoid-Vergleich läuft case-insensitiv gegen die Fragment-Schlüssel,
                    // also muss hier der Name stehen, den STJ tatsächlich im JSON erwartet.
                    var jsonName = p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()
                                   ?.Name;
                    props.Add((string.IsNullOrEmpty(jsonName) ? ToCamelCase(p.Name) : jsonName!, p));
                }
                return props;
            });

        /// <summary>CamelCase-Umsetzung passend zur Invoker-JsonSerializerOptions
        ///  (PropertyNamingPolicy = CamelCase): erstes Zeichen lowercased.</summary>
        private static string ToCamelCase(string name)
            => char.ToLowerInvariant(name[0]) + name[1..];

        /// <summary>
        /// Paranoid-Binding-Check — die fail-lauteste Variante. Wie <see cref="StrictBindingCheck"/>,
        /// aber mit zwei Erweiterungen: (a) er prüft <b>alle</b> Parameter — <c>@alias</c>-sourced
        /// <i>und</i> Literale, die der Aufrufer bewusst gesendet hat — und (b) er prüft
        /// <b>rekursiv</b>: steigt in verschachtelte Objekte und Array-Elemente ab. Jede public
        /// read-write Eigenschaft des Consumer-Typs, in jeder Tiefe, muss im Fragment vorhanden
        /// sein, sonst 400. Cross-kind wird nicht geprüft (STJ wirft ohnehin in allen Modi);
        /// Widening (int→long) bleibt erlaubt; Subset-Fan-out (consumer ⊆ fragment) bindet auch
        /// hier, da nichts fehlt. Läuft in <see cref="ResolveParameterValues"/> für jeden Request.
        /// </summary>
        private SleipnirResponse? ParanoidBindingCheck(SleipnirRequest current, JsonNode parameterNode)
        {
            // Consumer-Methoden-Signatur aus dem Route-Cache (gleicher Key wie beim Dispatch).
            if (!_invokeCache.TryGetValue($"{current.Controller}_{current.Method}", out var invokeInfo)
                || invokeInfo.MethodInfo == null)
                return null; // unbekannte Methode → der normale Ausführungspfad liefert die 404

            var byName = new Dictionary<string, ParameterInfo>(StringComparer.Ordinal);
            foreach (var p in invokeInfo.MethodInfo.GetParameters())
            {
                if (!string.IsNullOrEmpty(p.Name))
                    byName[p.Name] = p;
            }

            // parameterNode ist ein JsonArray von {"parameterName","data"}-Einträgen. data ist
            // ein nativer JSON-Wert (Object/Array/Skalar); Skalare haben keine deckbaren
            // Eigenschaften und werden über ExtractFragment übersprungen.
            if (parameterNode is not JsonArray paramArray)
                return null;

            foreach (var entry in paramArray)
            {
                if (entry is not JsonObject entryObj)
                    continue;

                var paramName = entryObj["parameterName"]?.GetValue<string>()
                                ?? entryObj["ParameterName"]?.GetValue<string>();
                if (string.IsNullOrEmpty(paramName))
                    continue;
                if (!byName.TryGetValue(paramName, out var param))
                    continue; // Parameter unbekannt → BuildParameters liefert den Fehler

                // Das Fragment/der Literal-Wert aus dem data-Feld (Object oder Array; Skalar/null
                // hat keine deckbaren Eigenschaften und wird übersprungen).
                var fragment = ExtractFragment(entryObj);
                if (fragment == null)
                    continue;

                var paramType = param.ParameterType;
                var missing = new List<string>();

                if (fragment is JsonObject fragObj)
                {
                    if (RequiredPropertyNames(paramType).Count > 0)
                        CollectMissing(paramType, fragObj, paramName, missing);
                }
                else if (fragment is JsonArray fragArr)
                {
                    // Top-Level-Array-Parameter (List<T>/T[]): in jedes Element absteigen,
                    // dessen Typ coverable Eigenschaften hat. CollectMissing selbst steigt
                    // in verschachtelte Arrays innerhalb von Elementen ab.
                    var elemType = GetCollectionElementType(paramType);
                    if (elemType != null && RequiredPropertyNames(elemType).Count > 0)
                    {
                        var i = 0;
                        foreach (var elem in fragArr)
                        {
                            if (elem is JsonObject elemObj)
                                CollectMissing(elemType, elemObj, $"{paramName}[{i}]", missing);
                            i++;
                        }
                    }
                }

                if (missing.Count > 0)
                {
                    var list = string.Join(", ", missing.Select(m => $"'{m}'"));
                    return BadRequest(
                        $"Paranoid binding: parameter '{paramName}' ({paramType.Name}) " +
                        $"is not fully covered by its fragment. Missing: {list}. In weak mode these " +
                        $"would be silently defaulted; in strict mode the top-level check would pass " +
                        $"(it checks only @alias parameters and does not recurse); paranoid mode " +
                        $"enforces full coverage of every parameter — including literals — at every depth.");
                }
            }
            return null;
        }

        /// <summary>
        /// Liest das native <c>data</c>-Feld eines SleipnirParameter-Eintrags und liefert es als
        /// <see cref="JsonNode"/> — ein <see cref="JsonObject"/> oder <see cref="JsonArray"/>,
        /// je nachdem, was der Literal/das Fragment ist; für Skalare/null <c>null</c> (nichts
        /// zu decken). <c>data</c> ist seit der Wire-Vereinfachung ein nativer JSON-Wert (kein
        /// JSON-String mehr), daher entfällt das frühere <c>JsonNode.Parse</c> des String-Inhalts.
        /// </summary>
        private static JsonNode? ExtractFragment(JsonObject entryObj)
        {
            var dataNode = entryObj["data"] ?? entryObj["Data"];
            if (dataNode is JsonObject directObj)
                return directObj;
            if (dataNode is JsonArray directArr)
                return directArr;
            // Skalare (Zahl/String/Bool/null) haben keine deckbaren Eigenschaften → null.
            return null;
        }

        /// <summary>
        /// Sammelt fehlende deckungspflichtige Eigenschaften rekursiv. Für jede public read-write
        /// Eigenschaft des Consumer-Typs, die im Fragment fehlt (case-insensitiv, wie STJ liest),
        /// wird der dotted Pfad in <paramref name="missing"/> notiert. Für vorhandene Eigenschaften,
        /// deren deklarierter Typ ein coverable Object ist und deren Fragment-Wert ein nicht-null
        /// JsonObject ist, steigt der Check ab (Tiefe). Für Collection-Typen (List&lt;T&gt;/T[]/
        /// IEnumerable&lt;T&gt;) steigt er in jedes JsonArray-Element ab. Die Rekursion folgt der
        /// Fragment-Struktur (ein Baum) → endet von selbst, kein Zyklus-Risiko.
        /// </summary>
        private static void CollectMissing(
            Type consumerType, JsonObject fragment, string path, List<string> missing)
        {
            var required = CoverableProperties(consumerType);
            if (required.Count == 0)
                return;

            // Vorhandene Fragment-Schlüssel (case-insensitiv, wie STJ liest).
            var present = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in fragment)
                present[kvp.Key] = kvp.Value;

            foreach (var (propName, prop) in required)
            {
                var childPath = string.IsNullOrEmpty(path) ? propName : $"{path}.{propName}";

                if (!present.ContainsKey(propName))
                {
                    missing.Add(childPath);
                    continue;
                }

                // Vorhanden → ggf. in den deklarierten Typ absteigen, wenn das Fragment dort
                // ein Objekt ist (Objekt-Eigenschaft) oder ein Array (Collection-Eigenschaft).
                // Abstieg über die CLR-Property (prop), Vergleich über den Wire-Namen.
                var propType = prop.PropertyType;

                switch (present[propName])
                {
                    case JsonObject nestedFrag:
                        if (RequiredPropertyNames(propType).Count > 0)
                            CollectMissing(propType, nestedFrag, childPath, missing);
                        break;
                    case JsonArray arrFrag:
                        var elemType = GetCollectionElementType(propType);
                        if (elemType != null && RequiredPropertyNames(elemType).Count > 0)
                        {
                            var i = 0;
                            foreach (var elem in arrFrag)
                            {
                                if (elem is JsonObject elemObj)
                                    CollectMissing(elemType, elemObj, $"{childPath}[{i}]", missing);
                                i++;
                            }
                        }
                        break;
                }
            }
        }

        /// <summary>
        /// Für einen Collection-Typ (Array oder generische Sequenz wie List&lt;T&gt;/
        /// IEnumerable&lt;T&gt;/ICollection&lt;T&gt;) der Element-Typ; sonst <c>null</c>.
        /// Dictionarys sind bewusst ausgenommen (offene Schlüsselmenge, keine
        /// "fehlende Eigenschaft"-Semantik auf der Werteseite).
        /// </summary>
        private static Type? GetCollectionElementType(Type type)
        {
            if (type.IsArray)
                return type.GetElementType();
            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IEnumerable<>)
                    || def == typeof(ICollection<>) || def == typeof(IReadOnlyList<>)
                    || def == typeof(IReadOnlyCollection<>) || def == typeof(HashSet<>)
                    || def == typeof(ISet<>))
                    return type.GetGenericArguments()[0];
            }
            // IEnumerable<T>-Schnittstellen am konkreten Typ (z. B. custom Collections).
            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>)
                    && iface.GetGenericArguments()[0] != typeof(object))
                    return iface.GetGenericArguments()[0];
            }
            return null;
        }

        /// <summary>
        /// Durchläuft den JsonNode rekursiv und gibt zurück, ob ein String-Wert ein
        /// @alias-Platzhalter ist. Die Erkennung liegt in der gemeinsamen Grammatik
        /// (<see cref="AliasGrammar.ContainsAlias"/>) — trim-frei, mit @@-Escape.
        /// </summary>
        private bool ContainsAlias(JsonNode? node) => AliasGrammar.ContainsAlias(node);


        #endregion

        #region Hilfsmethoden für die Ausführung

        private HashSet<string> ReplaceDependencyByAlias(
            JsonNode? node,
            Dictionary<string, string> exposedDependencies,
            List<AliasReplacement>? replacements = null)
        {
            var unresolved = new HashSet<string>(StringComparer.Ordinal);
            ReplaceDependencyByAliasCore(node, exposedDependencies, unresolved, replacements);
            return unresolved;
        }

        private void ReplaceDependencyByAliasCore(
            JsonNode? node,
            Dictionary<string, string> exposedDependencies,
            HashSet<string> unresolved,
            List<AliasReplacement>? replacements)
        {
            if (node == null) return;
            if (node is JsonValue jsonValue)
            {
                if (jsonValue.TryGetValue<string>(out var strValue)
                    && AliasGrammar.Classify(strValue, out var aliasName) == AliasKind.AliasReference)
                {
                    string alias = aliasName; // z. B. "firstId" (aus "@firstId")
                    if (exposedDependencies.TryGetValue(alias, out var actualValue))
                    {
                        // actualValue ist die JSON-Form des extrahierten Werts (siehe
                        // exposed[alias] = extracted.ToJsonString()) — z. B. "2" (int),
                        // "\"hi\"" (string) oder "{...}" (Objekt). Da SleipnirParameter.Data
                        // nun ein nativer JsonNode-Wert ist, parsen wir actualValue in
                        // seinen nativen Typ (Zahl/String/Object) und injizieren ihn direkt.
                        // Das frühere JsonValue.Create (das einen String-Knoten erzeugte,
                        // damit `data` ein String blieb) entfällt — BuildParameters bindet
                        // den nativen Knoten per JsonSerializer.Deserialize(JsonNode, Type).
                        // Strict-Check-Buchhaltung: protokolliere die Ersetzung, wenn der
                        // Alias direkt der Wert eines SleipnirParameter-Objekts ist (Eltern-
                        // JsonObject hat einen parameterName-/ParameterName-Eintrag). Für
                        // in Literalen verschachtelte Aliase wird nicht gebucht — der Strict-
                        // Check gilt dem Top-Level-Transfer (siehe ResolveParameterValues).
                        if (replacements != null && node.Parent is JsonObject repParent)
                        {
                            var paramName = repParent["parameterName"]?.GetValue<string>()
                                            ?? repParent["ParameterName"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(paramName))
                                replacements.Add(new AliasReplacement(paramName, alias, actualValue));
                        }
                        var newNode = JsonNode.Parse(actualValue);
                        ReplaceInParent(node, newNode);
                    }
                    else
                    {
                        unresolved.Add(alias);
                    }
                }
                // Hinweis: @@-escaped Literale ("@@x") werden bewusst HIER nicht behandelt —
                // das Unescape passiert zentral in BuildParameters, damit es auf allen Pfaden
                // gilt (Single-Call, Parallel, Topologie, Subscribe), nicht nur wo die
                // Alias-Substitution läuft.
            }
            else if (node is JsonObject jsonObj)
            {
                foreach (var property in jsonObj.ToList())
                {
                    if (property.Value != null)
                    {
                        ReplaceDependencyByAliasCore(property.Value, exposedDependencies, unresolved, replacements);
                    }
                }
            }
            else if (node is JsonArray jsonArr)
            {
                foreach (var t in jsonArr)
                {
                    ReplaceDependencyByAliasCore(t, exposedDependencies, unresolved, replacements);
                }
            }
        }

        /// <summary>Protokoll einer @alias-Ersetzung für den Strict-Binding-Check:
        ///  welcher Consumer-Parameter hat welchen Alias durch welches Fragment erhalten?</summary>
        private readonly record struct AliasReplacement(string ParamName, string Alias, string FragmentJson);

        private static void ReplaceInParent(JsonNode oldNode, JsonNode newNode)
        {
            // Erzeuge einen Klon des neuen Knotens, damit dieser keinen Elternbezug hat.
            var newNodeClone = JsonNode.Parse(newNode.ToJsonString());
            var parent = oldNode.Parent;
            if (parent is JsonObject parentObj)
            {
                // Durchlaufe alle Properties des Eltern-Objekts.
                foreach (var kvp in parentObj.ToList())
                {
                    if (kvp.Value == oldNode)
                    {
                        // Ersetze den alten Knoten durch den neuen Knoten.
                        parentObj[kvp.Key] = newNodeClone;
                        break;
                    }
                }
            }
            else if (parent is JsonArray parentArr)
            {
                // Durchlaufe das Array und ersetze den alten Knoten.
                for (int i = 0; i < parentArr.Count; i++)
                {
                    if (parentArr[i] == oldNode)
                    {
                        parentArr[i] = newNodeClone;
                        break;
                    }
                }
            }
            else
            {
                throw new InvalidOperationException("Knoten ohne Eltern können nicht ersetzt werden.");
            }
        }


        /// <summary>
        /// Ergebnis des seriellen Auth-Pre-Pass: entweder auflösbare Route + autorisiert
        /// (<see cref="IsError"/> = false) oder eine getracete Fehler-Response.
        /// </summary>
        private readonly struct AuthDecision
        {
            public readonly InvokeInfo? Info;
            public readonly Type? ControllerType;
            public readonly SleipnirResponse? Error;
            public AuthDecision(InvokeInfo? info, Type? type, SleipnirResponse? error)
            { Info = info; ControllerType = type; Error = error; }
            public bool IsError => Error != null;
        }

        /// <summary>
        /// Phase 1 (serial-sicher): löst Controller &amp; Methode auf und führt die Autorisierung
        /// durch — das ist die <b>einzige</b> Stelle, die im Batch-Pfad den <see cref="HttpContext"/>
        /// berührt (über <see cref="CheckAuthorisation"/> → <c>OnAuthorization(context)</c>).
        /// Wird bewusst <b>serial im Pre-Pass</b> aufgerufen, bevor die parallele Ausführung
        /// (Phase 2 = <see cref="ExecuteAuthorized"/>) per <c>Task.WhenAll</c> fächert, sodass
        /// der Context nie concurrent erreicht wird. Pre-Execution-Fehler (Controller/Method
        /// nicht gefunden, unauthorized) werden mit einem eigenen <c>SleipnirCall</c>-Span getraced,
        /// damit auch 4xx/401 im Telemetry sichtbar bleiben.
        /// </summary>
        private async Task<AuthDecision> ResolveAndAuthorizeAsync(
            SleipnirRequest request, HttpContext? context, CancellationToken ct)
        {
            var controllerType = GetControllerType(request.Controller);
            if (controllerType == null)
                return new AuthDecision(null, null, TraceCallError(request,
                    ControllerNotFound(request.Controller)));

            string key = $"{request.Controller}_{request.Method}";
            if (!_invokeCache.TryGetValue(key, out var invokeInfo))
                return new AuthDecision(null, null, TraceCallError(request,
                    MethodNotFound(request.Controller, request.Method)));

            // An event method is subscribable only (kind:"subscribe"); a plain call to it is a
            // client misuse. Reject with an actionable 400 instead of an opaque 500 at serialize
            // time. Covers the parallel/serial/topological batch paths.
            if (invokeInfo.IsEvent)
                return new AuthDecision(null, null, TraceCallError(request,
                    BadRequest($"Method '{request.Method}' on controller '{request.Controller}' is a " +
                        $"server-push event; use kind:\"subscribe\" over WebSocket to subscribe.")));

            try
            {
                await CheckAuthorisation(invokeInfo, context);
            }
            catch (UnauthorizedAccessException)
            {
                return new AuthDecision(null, null, TraceCallError(request, Unauthorized()));
            }
            catch (ForbiddenAccessException)
            {
                return new AuthDecision(null, null, TraceCallError(request, Forbidden()));
            }

            RecordContractUsage(context, invokeInfo, request.Controller, request.Method);
            return new AuthDecision(invokeInfo, controllerType, null);
        }

        /// <summary>
        /// Phase 2 (parallel-sicher, KEIN <see cref="HttpContext"/>): übernimmt Parameter-Bau,
        /// Methoden-Ausführung und Exposes-Extraktion aus dem ehemaligen ExecuteSingleInvocation.
        /// <see cref="ExecuteMethod"/> erzeugt seinen eigenen DI-Scope pro Call und ist von sich
        /// aus parallel-safe. Der per-Request <c>SleipnirCall</c>-Span wird hier geöffnet und
        /// <c>Activity.Current</c> darauf gesetzt, damit User-Code-Spans während ExecuteMethod
        /// korrekt unter dem Call-Span schachteln (wie beim ehemaligen ExecuteSingleInvocation).
        /// Binary-Parameter (<c>byte[]</c>) werden — symmetrisch zum Single-Call-Pfad — aus
        /// <see cref="SleipnirRequest.BinaryData"/> injiziert (audit F1): previously a batch
        /// request's raw binary was silently dropped and the byte[] parameter stayed null.
        /// </summary>
        private async Task<SleipnirResponse?> ExecuteAuthorized(
            SleipnirRequest request,
            InvokeInfo invokeInfo,
            Type controllerType,
            CancellationToken ct,
            ConcurrentDictionary<string, Dictionary<string, string>>? extractionFailures = null,
            string? graphKey = null)
        {
            using var activity = SleipnirTracing.StartCall(request);
            var previous = Activity.Current;
            Activity.Current = activity;
            try
            {
                var parameters = BuildParameters(request.Params, invokeInfo.MethodInfo!.GetParameters(),
                    $"{request.Controller}.{request.Method}", ct);
                // BuildParameters liefert bei Fehler (Cap überschritten, Duplikat-Name,
                // falscher Typ, ungültiges JSON) (Items: null, Response: BadRequest). Der
                // Vergleich `== default` ((null,null)) fängt (null, BadRequest) NICHT ab —
                // dann fiel der Fehler durch zu ExecuteMethod(null-Args) → NRE → 500, und
                // die saubere 400 (z. B. „überschreitet MaxParameterArrayLength") ging
                // verloren. Auf Items==null prüfen (wie der Single-Call-Pfad).
                if (parameters.Items == null) return Status(parameters.Response);

                // Binary params, symmetric to the single-call path (audit F1): a batch request
                // can carry raw binary for a byte[] parameter. Every batch mode (Parallel /
                // Serial / topological) routes through ExecuteAuthorized, so this one call
                // closes the binary asymmetry — before, the batch request's BinaryData was
                // silently dropped and the byte[] parameter stayed null.
                InjectBinaryParameters(parameters.Items!, invokeInfo.MethodInfo.GetParameters(), request.BinaryData);

                var result = await ExecuteMethod(invokeInfo, controllerType, parameters.Items!, ct);
                if (result != null)
                    result.Id = request.Id;

                // Exposes-Extraktion nur bei Erfolg (2xx). Ein Fehler-Response exposiert
                // nichts — auch nicht, wenn es (wie SleipnirResults.Error(ProblemDetails)) ein
                // non-null Data mit Pfad-tragenden Feldern (title/status/detail) trägt. Sonst
                // würden Werte aus einem Fehler-Payload als ExposedDependencies geliefert und
                // an Dependents weitergereicht. Dependents sehen über die Propagierung (s.
                // ExplainUnavailability: „returned HTTP <code>") ohnehin den Fehlverlauf;
                // dieser Gate verhindert zusätzlich den Datenleck aus dem Fehler-Payload.
                if (request.DependencyMapping != null && result != null && result.IsSuccess && result.Data.HasValue)
                {
                    var exposed = new Dictionary<string, string>();
                    // DependencyResolver extrahiert Werte aus dem strukturierten Data (JsonElement).
                    // byte[]-Returns liegen nicht mehr in Data (sondern in Content) → HasValue ist
                    // dort false und der Block wird sauber übersprungen (kein 500 durch unparsebares
                    // Base64 mehr — der alte Sonderfall entfällt mit dem Single-Pass-Modell).
                    foreach (var kv in request.DependencyMapping)
                    {
                        string alias = kv.Key;
                        string jsonPath = kv.Value;
                        try
                        {
                            var extracted = DependencyResolver.ExtractValue(
                                result.Data.Value, jsonPath, MaxDependencyPathLength, AllowRecursiveDescent);
                            if (extracted != null)
                                // ToJsonString (nicht ToString!) bewahrt den JSON-Typ: Zahl/Bool/Object
                                // bleiben korrekt kodiert, damit die @alias-Substitution weiter unten
                                // typgetreu injiziert wird (siehe ReplaceDependencyByAlias).
                                exposed[alias] = extracted.ToJsonString();
                            // extracted == null bei gültigem Pfad ohne Match ist KEIN Extraktions-
                            // fehler, sondern der dokumentierte "did not expose"-Fall (auch für
                            // void/null-Results). Nur die catch-Exception unten bucht die Diagnose.
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex,
                                "Failed to extract dependency for alias {Alias} (path {Path}) — result data could not be resolved.",
                                alias, jsonPath);
                            // Diagnose (audit D6): Grund am GraphKey merken, damit die
                            // Verfügbarkeits-Propagierung dem Dependenden "extraction failed
                            // (<reason>)" statt des irreführenden "did not expose" meldet.
                            // Grund-Text bleibt generisch (kein Pfad-/Payload-Inhalt).
                            if (extractionFailures != null && graphKey != null)
                                RecordExtractionFailure(extractionFailures, graphKey, alias,
                                    ex is ArgumentException ? "invalid JsonPath" : "extraction error");
                        }
                    }
                    result.ExposedDependencies = exposed;
                }

                return Status(result);
            }
            catch (Exception ex)
            {
                SleipnirTracing.RecordException(activity, ex);
                var errorResponse = InternalServerError("An internal error occurred while processing the request.", ex);
                // Metrics für den Exception-Pfad (Internal, 5xx).
                SleipnirMetrics.RecordCall(request, errorResponse, durationMs: 0, SleipnirErrorCategory.Internal);
                return Status(errorResponse);
            }
            finally
            {
                Activity.Current = previous;
            }

            // Setzt den OTel-Status aus der Response und reicht sie durch (ein Aufruf pro Return-Pfad).
            SleipnirResponse? Status(SleipnirResponse? response)
            {
                SleipnirTracing.SetCallStatus(activity, response);
                // Metrics für den Erfolgs-/Business-Fehler-Pfad. durationMs=0 hier, da
                // die genaue Dauer nur dem Single-Call-Pfad (Telemetry-Interceptor) vorbe-
                // halten ist — im Batch-Pfad messen wir Counts/ErrorRate, nicht p50/p90
                // (die würden durch die parallele Fan-out-Statistik verfälscht).
                SleipnirMetrics.RecordCall(request, response, durationMs: 0,
                    category: response?.Error?.Category ?? SleipnirErrorCategory.None);
                return response;
            }
        }

        /// <summary>
        /// Öffnet einen kurzen <c>SleipnirCall</c>-Span für einen Pre-Execution-Fehler (Auth/Lookup
        /// aus <see cref="ResolveAndAuthorizeAsync"/> sowie Verfügbarkeits-/Auflösungs-Fehler aus
        /// dem topologischen Pfad), setzt den OTel-Status aus der Response und disposed. Sicherstellt,
        /// dass jeder Request genau einen Span erhält — Fehlerpfade hier, Ausführung in
        /// <see cref="ExecuteAuthorized"/>.
        /// </summary>
        private SleipnirResponse? TraceCallError(SleipnirRequest request, SleipnirResponse? response)
        {
            using var activity = SleipnirTracing.StartCall(request);
            SleipnirTracing.SetCallStatus(activity, response);
            // Metrics für Pre-Execution-Fehler (Auth/Lookup/Verfügbarkeit).
            SleipnirMetrics.RecordCall(request, response, durationMs: 0,
                category: response?.Error?.Category ?? SleipnirErrorCategory.None);
            return response;
        }

        #endregion

        #region Parameter-Bau und Validierung

        /// <param name="route">
        /// <c>Controller.Method</c> of the call — named in every 400 so a caller can tell which
        /// call of a batch failed.
        /// </param>
        private (object?[]? Items, SleipnirResponse? Response) BuildParameters(
            JsonNode? paramsNode,
            ParameterInfo[] methodParams,
            string route,
            CancellationToken ct)
        {
            try
            {
                // Parameter-Liste aus dem nativen Params-JsonArray (Einträge mit
                // parameterName/num/data, data ist nativer JsonNode). Direkter Durchlauf
                // statt Deserialize<List<SleipnirParameter>>(string) — kein String-Roundtrip.
                // HasData separates an explicit JSON null (data: null) from an absent data
                // field: JsonNode represents both as C# null.
                var entries = new List<(string Name, int Num, JsonNode? Data, bool HasData)>();
                if (paramsNode is JsonArray arr)
                {
                    foreach (var entry in arr)
                    {
                        if (entry is not JsonObject eo)
                            continue;
                        var name = eo["parameterName"]?.GetValue<string>()
                                   ?? eo["ParameterName"]?.GetValue<string>()
                                   ?? string.Empty;
                        int num = 0;
                        var numNode = eo["num"] ?? eo["Num"];
                        if (numNode is JsonValue nv && nv.TryGetValue<int>(out var ni))
                            num = ni;
                        bool hasData = eo.ContainsKey("data") || eo.ContainsKey("Data");
                        var data = eo["data"] ?? eo["Data"];
                        // @@-Escape (AliasGrammar): ein String-Wert "@@x" ist das Literal
                        // "@x". Das Unescape passiert HIER — zentral für alle Pfade
                        // (Single-Call, Parallel, Topologie, Subscribe) — und nicht in der
                        // Alias-Substitution, die nur der topologische Pfad durchläuft.
                        if (data is JsonValue dv && dv.TryGetValue<string>(out var ds)
                            && AliasGrammar.IsEscapedLiteral(ds))
                        {
                            data = JsonValue.Create(AliasGrammar.Unescape(ds));
                        }
                        entries.Add((name, num, data, hasData));
                    }
                }

                // Nach Parameternamen indizieren. Doppelte Namen als BadRequest melden,
                // statt über ToDictionary eine unbehandelte Exception auszulösen.
                var byName = new Dictionary<string, (JsonNode? Data, bool HasData)>(StringComparer.Ordinal);
                foreach (var (name, _, data, hasData) in entries)
                {
                    if (string.IsNullOrEmpty(name))
                        continue;
                    if (byName.ContainsKey(name))
                        return (null, BadRequest($"Duplicate parameter name '{name}' for '{route}'."));
                    byName[name] = (data, hasData);
                }

                // Parameter ohne CancellationToken in der Reihenfolge der Methodensignatur.
                // Der clientseitige SleipnirCall-Builder vergibt Num ohnehin ohne Kenntnis der
                // CancellationToken-Parameter, daher wird hier an der bereinigten Folge gebunden.
                var nonTokenParams = methodParams
                    .Where(p => p.ParameterType != typeof(CancellationToken))
                    .ToArray();
                var paramNames = new HashSet<string>(
                    nonTokenParams.Where(p => p.Name != null).Select(p => p.Name!), StringComparer.Ordinal);

                var parameters = new object?[methodParams.Length];
                foreach (var param in methodParams)
                {
                    if (param.ParameterType == typeof(CancellationToken))
                    {
                        parameters[param.Position] = ct;
                        continue;
                    }

                    string name = param.Name ?? $"param{param.Position}";

                    // 1. Bindung nach Parameternamen (bevorzugt).
                    bool matched = byName.TryGetValue(name, out var named);
                    var (jsonValue, hasData) = named;

                    // 2. Positions-Fallback: über Num, falls kein Name gepasst hat.
                    //    byte[]-Parameter werden hier ausgespart, da sie nachträglich über
                    //    InjectBinaryParameters aus SleipnirRequest.BinaryData gefüllt werden.
                    //    An entry whose name belongs to another parameter of this method is
                    //    already bound by name — without an explicit num (default 0) it would
                    //    otherwise bind the same value a second time into the first parameter.
                    if (!matched && param.ParameterType != typeof(byte[]))
                    {
                        int positionalIndex = Array.IndexOf(nonTokenParams, param);
                        foreach (var e in entries)
                        {
                            if (e.Num == positionalIndex && !paramNames.Contains(e.Name))
                            {
                                jsonValue = e.Data;
                                hasData = e.HasData;
                                matched = true;
                                break;
                            }
                        }
                    }

                    if (!matched || !hasData)
                    {
                        // Omitted parameter (or an entry without a data field): the C# default
                        // value, null for a nullable parameter — otherwise a 400 naming it. A
                        // non-nullable value type used to end as a NullReferenceException in the
                        // compiled delegate (generic 500), and a silent default(T) hid caller bugs.
                        if (!TryGetOmittedValue(param, out var omitted))
                            return (null, BadRequest(
                                $"Missing required parameter '{name}' (type '{param.ParameterType.Name}') for '{route}'."));
                        parameters[param.Position] = omitted;
                        continue;
                    }

                    if (jsonValue == null)
                    {
                        // Explicit JSON null: fine for reference types and Nullable<T>; a
                        // non-nullable value type would fail in the compiled delegate (500).
                        if (param.ParameterType.IsValueType && Nullable.GetUnderlyingType(param.ParameterType) == null)
                            return (null, BadRequest(
                                $"Parameter '{name}' of '{route}' does not accept null (type '{param.ParameterType.Name}')."));
                        continue;
                    }

                    try
                    {
                        parameters[param.Position] =
                            JsonSerializer.Deserialize(jsonValue, param.ParameterType,
                                _jsonSerializerOptions);
                    }
                    catch (Exception)
                    {
                        return (null, BadRequest(
                            $"Parameter '{name}' of '{route}' cannot be converted to type '{param.ParameterType.Name}' " +
                            $"(received JSON {DescribeJsonKind(jsonValue)})."));
                    }

                    // Kardinalitäts-Cap auf Collection-Parametern (Top-Level). Schützt
                    // vor Riesen-Arrays, die insb. beim @alias-Whole-Collection-Passthrough
                    // serverseitig erzeugt werden (Body-Size-Limits greifen dort nicht).
                    // string ausnehmen (ist IEnumerable<char>); byte[] wird via
                    // InjectBinaryParameters gefüllt und ist keine Kardinalitäts-Frage.
                    if (MaxParameterArrayLength > 0
                        && parameters[param.Position] is not string and not byte[]
                        && parameters[param.Position] is ICollection colParam
                        && colParam.Count > MaxParameterArrayLength)
                    {
                        return (null, BadRequest(
                            $"Parameter '{name}' of '{route}' exceeds MaxParameterArrayLength " +
                            $"({MaxParameterArrayLength}; is {colParam.Count}). " +
                            "Paginate or raise the cap (0 = unlimited)."));
                    }
                }
                if (ValidateParameters)
                {
                    var validation = ValidateBoundParameters(methodParams, parameters);
                    if (validation != null) return (null, validation);
                }
                return (parameters, null);
            }
            catch (Exception)
            {
                return (null, BadRequest($"Error processing request parameters for '{route}'."));
            }
        }

        /// <summary>
        /// The value bound to a parameter the request did not carry. Optional are: a declared C#
        /// default value, <c>Nullable&lt;T&gt;</c>, a reference type that is NRT-nullable or
        /// NRT-oblivious (no annotation context — the previous null binding is kept), and
        /// <c>byte[]</c> (filled from <c>BinaryData</c> afterwards). Everything else is required:
        /// returns <c>false</c>. Matches the discovery presence rule (non-nullable = required).
        /// Only reached for omitted parameters, so the per-call NullabilityInfoContext is off the
        /// hot path (the context is not thread-safe and therefore not shared).
        /// </summary>
        private static SleipnirResponse? ValidateBoundParameters(ParameterInfo[] methodParams, object?[] values)
        {
            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            foreach (var param in methodParams)
            {
                if (param.ParameterType == typeof(CancellationToken)) continue;
                SleipnirValidation.ValidateParameter(param, values[param.Position], errors);
            }
            return errors.Count == 0 ? null : SleipnirResults.ValidationProblem(errors);
        }

        private static bool TryGetOmittedValue(ParameterInfo param, out object? value)
        {
            var type = param.ParameterType;
            if (param.HasDefaultValue)
            {
                var dv = param.DefaultValue;
                value = dv == null || dv == DBNull.Value || dv == Missing.Value ? GetDefault(type) : dv;
                return true;
            }

            value = null;
            if (type == typeof(byte[]) || Nullable.GetUnderlyingType(type) != null)
                return true;
            if (type.IsValueType)
                return false;
            try
            {
                return new NullabilityInfoContext().Create(param).WriteState != NullabilityState.NotNull;
            }
            catch
            {
                return true;
            }
        }

        private static string DescribeJsonKind(JsonNode node) => node.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => "boolean",
            var kind => kind.ToString().ToLowerInvariant(),
        };


        /// <summary>
        /// Injects binary data from SleipnirRequest.BinaryData into byte[] parameters.
        /// If a method has a byte[] parameter, it receives the raw binary payload
        /// instead of a Base64-encoded JSON string.
        /// </summary>
        private static void InjectBinaryParameters(object?[] parameters, ParameterInfo[] methodParams, byte[]? binaryData)
        {
            if (binaryData == null || binaryData.Length == 0) return;

            // Find the first byte[] parameter and inject the binary data
            for (int i = 0; i < methodParams.Length; i++)
            {
                if (methodParams[i].ParameterType == typeof(byte[]))
                {
                    parameters[i] = binaryData;
                    break; // Only inject into the first byte[] parameter
                }
            }
        }
        private static object? GetDefault(Type type)
        {
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }


        #endregion

        #region Methoden-Ausführung und Reflection-Handling

        private static bool GetHasResult(MethodInfo methodInfo)
        {
            var returnType = methodInfo.ReturnType;

            if (returnType == typeof(void))
                return false;

            // IAsyncEnumerable<T> always has results
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
                return true;

            if (typeof(Task).IsAssignableFrom(returnType))
            {
                return returnType.IsGenericType;
            }

            return true;
        }

        /// <summary>
        /// Returns true if the type is IAsyncEnumerable&lt;T&gt;.
        /// </summary>
        private static bool IsAsyncEnumerable(Type type)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
                return true;

            // Check if the type implements IAsyncEnumerable<T> (e.g. compiler-generated state machines)
            return type.GetInterfaces()
                .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
        }

        /// <summary>
        /// Returns the element type of an IAsyncEnumerable&lt;T&gt;, or null if not applicable.
        /// </summary>
        private static Type? GetAsyncEnumerableElementType(Type type)
        {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>))
                return type.GetGenericArguments()[0];

            // Check interfaces for compiler-generated types
            var iface = type.GetInterfaces()
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
            if (iface != null)
                return iface.GetGenericArguments()[0];

            // Also handle Task<IAsyncEnumerable<T>>
            if (typeof(Task).IsAssignableFrom(type) && type.IsGenericType)
            {
                var taskResultType = type.GetGenericArguments()[0];
                if (IsAsyncEnumerable(taskResultType))
                    return GetAsyncEnumerableElementType(taskResultType);
            }

            return null;
        }

        private static Func<object, object?[], object?> CompileInvocation(Type controllerType, MethodInfo methodInfo)
        {
            // Parameter: (object instance, object?[] args)
            var instanceParam = Expression.Parameter(typeof(object), "instance");
            var argsParam = Expression.Parameter(typeof(object?[]), "args");

            var parameters = methodInfo.GetParameters();
            var argExpressions = new Expression[parameters.Length];

            for (int i = 0; i < parameters.Length; i++)
            {
                var paramInfo = parameters[i];
                // args[i]
                var indexed = Expression.ArrayIndex(argsParam, Expression.Constant(i));

                Expression converted;
                if (paramInfo.ParameterType == typeof(CancellationToken))
                {
                    // CancellationToken wird zur Laufzeit vom Invoker eingesetzt.
                    converted = Expression.Default(typeof(CancellationToken));
                }
                else
                {
                    converted = Expression.Convert(indexed, paramInfo.ParameterType);
                }

                argExpressions[i] = converted;
            }

            // ((ControllerType)instance).MethodName(...)
            var castInstance = Expression.Convert(instanceParam, controllerType);
            var call = Expression.Call(castInstance, methodInfo, argExpressions);

            Expression body;
            if (methodInfo.ReturnType == typeof(void))
            {
                body = Expression.Block(call, Expression.Constant(null, typeof(object)));
            }
            else if (methodInfo.ReturnType.IsValueType)
            {
                body = Expression.Convert(call, typeof(object));
            }
            else
            {
                body = Expression.TypeAs(call, typeof(object));
            }

            var lambda = Expression.Lambda<Func<object, object?[], object?>>(body, instanceParam, argsParam);
            return lambda.Compile();
        }

        private async Task<SleipnirResponse?> ExecuteMethod(
            InvokeInfo invokeInfo,
            Type? controllerType,
            object?[]? parameters,
            CancellationToken ct)
        {
            using var scope = _serviceScopeFactory.CreateScope();
            if (controllerType != null)
            {
                var instance = scope.ServiceProvider.GetService(controllerType);

                if (instance == null)
                    return InternalServerError($"Failed to resolve controller '{controllerType.Name}' from the DI container.");

                try
                {
                    var compiled = invokeInfo.CompiledInvocation;
                    if (compiled == null)
                    {
                        return InternalServerError($"Method '{invokeInfo.MethodInfo?.Name}' is not compiled.");
                    }

                    // Ersetze ggf. CancellationToken-Platzhalter durch den realen Wert
                    var methodParams = invokeInfo.MethodInfo!.GetParameters();
                    for (int i = 0; i < methodParams.Length; i++)
                    {
                        if (methodParams[i].ParameterType == typeof(CancellationToken))
                        {
                            parameters![i] = ct;
                        }
                    }

                    var result = compiled(instance, parameters!);

                    // Handle IAsyncEnumerable<T> directly (non-Task)
                    if (IsAsyncEnumerable(invokeInfo.MethodInfo!.ReturnType) && result != null)
                    {
                        var elementType = GetAsyncEnumerableElementType(invokeInfo.MethodInfo.ReturnType)!;
                        object list;
                        try
                        {
                            list = await ConsumeAsyncEnumerable(result, elementType, ct, MaxResultElementCount);
                        }
                        catch (ResultCardinalityExceededException ex)
                        {
                            return BadRequest(ex.Message, HttpStatusCode.RequestEntityTooLarge);
                        }
                        return Ok(JsonSerializer.SerializeToUtf8Bytes(list, _jsonSerializerOptions));
                    }

                    // Handle Task<IAsyncEnumerable<T>>
                    if (invokeInfo.IsAsync && result is Task taskResult)
                    {
                        await taskResult;

                        if (invokeInfo.HasResult)
                        {
                            var resultValue = GetTaskResult(taskResult);

                            // Check if the Task result is IAsyncEnumerable<T>
                            if (resultValue != null && IsAsyncEnumerable(resultValue.GetType()))
                            {
                                var elementType = GetAsyncEnumerableElementType(resultValue.GetType())!;
                                object list;
                                try
                                {
                                    list = await ConsumeAsyncEnumerable(resultValue, elementType, ct, MaxResultElementCount);
                                }
                                catch (ResultCardinalityExceededException ex)
                                {
                                    return BadRequest(ex.Message, HttpStatusCode.RequestEntityTooLarge);
                                }
                                return Ok(JsonSerializer.SerializeToUtf8Bytes(list, _jsonSerializerOptions));
                            }

                            return ReturnResponse(resultValue, instance?.GetType());
                        }

                        // Task ohne Ergebnis (async void-ähnlich) → 204 No Content.
                        return NoContent();
                    }

                    // Synchrone void-Methoden → 204 No Content.
                    if (!invokeInfo.HasResult)
                        return NoContent();

                    return ReturnResponse(result, controllerType);
                }
                catch (TargetInvocationException tie)
                {
                    return InternalServerError("An internal error occurred while processing the request.", tie.InnerException);
                }
            }
            else
            {
                return BadRequest("No Controller", HttpStatusCode.BadRequest);
            }
        }

        private object? GetTaskResult(Task taskResult)
        {
            if (taskResult is null)
                return null;

            // Für Task&lt;T&gt; greifen wir direkt über die generische Eigenschaft auf das Result zu.
            // Dies spart Reflection (GetProperty) pro Request.
            if (taskResult.GetType().IsGenericType)
            {
                return ((dynamic)taskResult).Result;
            }

            return null;
        }
        /// <summary>
        /// Consumes an IAsyncEnumerable<T> and collects all elements into a List<T>.
        /// Uses a generic helper method to avoid reflection issues with compiler-generated state machines.
        /// </summary>
        private static async Task<object> ConsumeAsyncEnumerable(
            object asyncEnumerable, Type elementType, CancellationToken ct, int maxElements)
        {
            var helperType = typeof(AsyncEnumerableConsumer<>).MakeGenericType(elementType);
            var method = helperType.GetMethod("Consume")!;
            var task = (Task)method.Invoke(null, new[] { asyncEnumerable, ct, maxElements })!;
            await task;
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }

        /// <summary>
        /// Signalisiert, dass ein IAsyncEnumerable-Resultat die MaxResultElementCount
        /// überschritten hat. Wird im Streaming-Pfad geworfen, damit der Konsum früh
        /// abgebrochen wird (bevor eine Riesen-Liste allokiert ist) statt erst nach
        /// vollständiger Materialisierung.
        /// </summary>
        private sealed class ResultCardinalityExceededException : Exception
        {
            public ResultCardinalityExceededException(int cap, int count)
                : base($"Stream überschreitet MaxResultElementCount ({cap}; bei Element {count}). Paginieren oder Cap erhöhen (0 = unbegrenzt).")
            { }
        }

        /// <summary>
        /// Generic helper class for consuming IAsyncEnumerable<T> without reflection.
        /// </summary>
        private static class AsyncEnumerableConsumer<T>
        {
            public static async Task<List<T>> Consume(IAsyncEnumerable<T> source, CancellationToken ct, int maxElements)
            {
                var list = new List<T>();
                await foreach (var item in source.WithCancellation(ct))
                {
                    // Early-Stop: nicht erst die komplette Riesen-Sequenz allokieren.
                    if (maxElements > 0 && list.Count >= maxElements)
                        throw new ResultCardinalityExceededException(maxElements, list.Count);
                    list.Add(item);
                }
                return list;
            }
        }
        #endregion

        #region Hilfsmethoden & Response-Fabriken

        private static T? GetAttribute<T>(MemberInfo member) where T : Attribute
            => (T?)member.GetCustomAttributes(typeof(T), false).FirstOrDefault();

        /// <summary>
        /// True if <paramref name="type"/> is <c>IObservable&lt;T&gt;</c> (the direct, non-task-
        /// wrapped generic). Used by <c>Register</c> to enforce the [SleipnirEvent] return-type
        /// contract at registration time. <c>Task&lt;IObservable&lt;T&gt;&gt;</c> returns false.
        /// </summary>
        private static bool IsIObservable(Type type)
            => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IObservable<>);

        /// <summary>
        /// Converts the invoke result of a [SleipnirEvent] into the non-generic
        /// <c>IObservable&lt;object?&gt;</c> the SubscriptionManager subscribes to. Reference-type
        /// elements (e.g. <c>IObservable&lt;ChatStreamEvent&gt;</c>) are assigned directly via
        /// <c>IObservable&lt;out T&gt;</c> covariance — no overhead, the SubscriptionManager sees
        /// exactly the original source. For value-type elements (e.g. <c>IObservable&lt;int&gt;</c>)
        /// <see cref="BoxingObservableAdapter"/> builds an adapter that boxes each <c>T</c> to
        /// <c>object?</c>: covariance does not apply to value types, so a direct
        /// <c>result is IObservable&lt;object?&gt;</c> would reject them (this was the subscribe-time
        /// bug up to 1.2.0).
        /// </summary>
        private static bool TryAsObservableObject(object? result, out IObservable<object?> observable)
        {
            if (result is IObservable<object?> covariant)
            {
                observable = covariant;
                return true;
            }
            if (result is not null)
            {
                var iobs = result.GetType().GetInterfaces()
                    .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IObservable<>));
                if (iobs is not null)
                {
                    observable = new BoxingObservableAdapter(result, iobs.GetGenericArguments()[0]);
                    return true;
                }
            }
            observable = null!;
            return false;
        }

        /// <summary>
        /// <c>IObservable&lt;object?&gt;</c> adapter over an <c>IObservable&lt;T&gt;</c> with a
        /// value-type element. Subscribes the inner source with a <see cref="BoxingObserver{T}"/>
        /// and forwards <c>OnNext</c> (boxing T → object?), <c>OnCompleted</c>, and <c>OnError</c>.
        /// </summary>
        private sealed class BoxingObservableAdapter(object source, Type elementType) : IObservable<object?>
        {
            public IDisposable Subscribe(IObserver<object?> observer)
            {
                var adapter = Activator.CreateInstance(
                    typeof(BoxingObserver<>).MakeGenericType(elementType),
                    bindingAttr: BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                    binder: null,
                    args: new object[] { observer },
                    culture: null)!;
                var iobsType = typeof(IObservable<>).MakeGenericType(elementType);
                var subscribe = iobsType.GetMethod(nameof(IObservable<object?>.Subscribe))!;
                return (IDisposable)subscribe.Invoke(source, new[] { adapter })!;
            }
        }

        /// <summary>An <c>IObserver&lt;T&gt;</c> that forwards to an <c>IObserver&lt;object?&gt;</c>.</summary>
        private sealed class BoxingObserver<T> : IObserver<T>
        {
            private readonly IObserver<object?> _inner;
            public BoxingObserver(IObserver<object?> inner) => _inner = inner;
            public void OnNext(T value) => _inner.OnNext(value);
            public void OnError(Exception error) => _inner.OnError(error);
            public void OnCompleted() => _inner.OnCompleted();
        }

        private SleipnirResponse ReturnResponse(object? result, Type? instanceType)
        {
            // null-Ergebnis → 200 mit leerem Data (kein 204 — die Methode hat erfolgreich
            // kein Ergebnis geliefert, das ist ein anderer Zustand als void/Task).
            if (result is null) return Ok((byte[]?)null);

            if (result is SleipnirResponse sleipnirResp)
                return sleipnirResp;

            // Binary return: Bytes landen ausschließlich in Content (kein Base64-String
            // mehr in Data → keine doppelte Belegung, kein Parse-Problem im Dep-Pfad).
            if (result is byte[] bytes)
                return new SleipnirResponse { Code = (int)HttpStatusCode.OK, Content = bytes };

            // Kardinalitäts-Cap auf Top-Level-Collection-Resultaten (List/Array/Dictionary).
            // string ist IEnumerable<char> → ausgenommen. Streaming-Returns werden vorher
            // konsumiert und in ConsumeAsyncEnumerable frühzeitig gestoppt (siehe unten),
            // landen aber als materialisierte List<T> auch hier — dieser Check ist der
            // einheitliche Rückfall für Task<T>/Sync-Returns.
            if (MaxResultElementCount > 0
                && result is not string
                && result is ICollection colResult
                && colResult.Count > MaxResultElementCount)
            {
                return BadRequest(
                    $"Rückgabewert überschreitet MaxResultElementCount " +
                    $"({MaxResultElementCount}; Ist {colResult.Count}). " +
                    "Paginieren oder Cap erhöhen (0 = unbegrenzt).",
                    HttpStatusCode.RequestEntityTooLarge);
            }

            // Single-Pass: object → rohe UTF-8-Bytes (kein JsonDocument-Baum). Der
            // Transport-Converter schreibt DataBytes via WriteRawValue direkt in den
            // Wire. Data bleibt null und wird nur bei Dep-Chaining lazy gelesen.
            try { return Ok(JsonSerializer.SerializeToUtf8Bytes(result, _jsonSerializerOptions)); }
            catch
            {
                _logger.LogWarning("Failed to serialize result of type {ResultType} from controller {ControllerType}",
                    result.GetType().Name, instanceType?.FullName);
                return InternalServerError("Failed to serialize the response.");
            }
        }

        private Type? GetControllerType(string controllerName)
            => _routeHandlers.GetValueOrDefault(controllerName);

        private async Task CheckAuthorisation(InvokeInfo invokeInfo, HttpContext? context)
        {
            // [SleipnirAnonymous] → immer erlaubt, auch im RequireAuthentication-Modus
            // (bewusst öffentlicher Endpunkt, z.B. Health/Ping). Greift nur am
            // REST-Transport (per-Request-Gate im Invoker).
            if (invokeInfo.AnonymousAttribute != null) return;

            // Explizite [SleipnirAuthorise] (Method- oder Controller-Level) →
            // Role/Authentication-Check + Policy (Hotfix 1.1.1: Policy auch im Batch-Pfad).
            if (invokeInfo.AuthoriseAttribute != null)
            {
                if (!await invokeInfo.AuthoriseAttribute.OnAuthorization(context))
                {
                    var authenticated = context?.User?.Identity?.IsAuthenticated ?? false;
                    if (!authenticated)
                        throw new UnauthorizedAccessException();
                    throw new ForbiddenAccessException();
                }

                // Hotfix 1.1.1: Policy-Evaluation auch im Batch-Pfad. Im Single-Call-Pfad
                // übernimmt das der SleipnirAuthorizationInterceptor; hier (CheckAuthorisation,
                // gerufen von ResolveAndAuthorizeAsync im Batch-Pre-Pass) nutzen wir den
                // PolicyEvaluator-Delegate, falls gesetzt (von AddSleipnir via SleipnirHub).
                var policy = invokeInfo.AuthoriseAttribute.Policy;
                if (!string.IsNullOrEmpty(policy) && context != null)
                {
                    if (PolicyEvaluator == null)
                        throw new ForbiddenAccessException(); // Policy konfiguriert, aber kein Evaluator → verweigern
                    var allowed = await PolicyEvaluator(context, policy);
                    if (!allowed)
                        throw new ForbiddenAccessException();
                }
                return;
            }

            // Unbestückte Methode:
            //  - RequireAuthentication=false (South-Bound-Default): erlaubt (default-allow).
            //  - RequireAuthentication=true  (North-Bound): IsAuthenticated verlangen.
            if (RequireAuthentication)
            {
                var authenticated = context?.User?.Identity?.IsAuthenticated ?? false;
                if (!authenticated)
                    throw new UnauthorizedAccessException();
            }
        }

        #endregion

        #region Response-Generierung

        private SleipnirResponse BadRequest(string message, HttpStatusCode code = HttpStatusCode.BadRequest)
            => CreateError((int)code, message, CategoryFor((int)code));

        // Routing misses. The message prefixes ("Controller '…'" / "Method '…'") are load-bearing:
        // the JSON-RPC adapter maps them to -32601. The hint (registered names, case-insensitive
        // near miss, stale-build note) is appended only with EnableDetailedErrors — in Production
        // it would enumerate the API surface past a discovery endpoint that sits behind auth.

        private SleipnirResponse ControllerNotFound(string controller)
        {
            var message = $"Controller '{controller}' not found.";
            if (EnableDetailedErrors)
                message += RouteHint(controller, _routeHandlers.Keys, "Registered controllers");
            return BadRequest(message, HttpStatusCode.NotFound);
        }

        private SleipnirResponse MethodNotFound(string controller, string method)
        {
            var message = $"Method '{method}' not found on controller '{controller}'.";
            if (EnableDetailedErrors && GetControllerType(controller) is { } controllerType)
            {
                // ReflectedType guards the key prefix: controllers "a" and "a_b" share "a_".
                var prefix = controller + "_";
                var known = _invokeCache
                    .Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)
                                 && kv.Value.MethodInfo.ReflectedType == controllerType)
                    .Select(kv => kv.Key[prefix.Length..]);
                message += RouteHint(method, known, "Available methods");
            }
            return BadRequest(message);
        }

        private static string RouteHint(string requested, IEnumerable<string> known, string label)
        {
            var names = known.OrderBy(n => n, StringComparer.Ordinal).ToList();
            var nearMiss = names.FirstOrDefault(n => string.Equals(n, requested, StringComparison.OrdinalIgnoreCase));
            if (nearMiss != null)
                return $" Did you mean '{nearMiss}'? Names are case-sensitive.";

            const int max = 25;
            var list = names.Count == 0
                ? "none"
                : string.Join(", ", names.Take(max)) + (names.Count > max ? $", … ({names.Count - max} more)" : "");
            return $" {label}: {list}. If it was added recently, the running server may be a stale build.";
        }

        // Erfolg: strukturierter Ergebniswert in Data (roh, ein Pass — kein Double-Wrapping).
        // Der Bulk-Pfad nutzt Ok(byte[]) mit rohen UTF-8-Bytes (DataBytes); Data bleibt
        // null und wird erst lazy materialisiert, wenn ein Reader (Dep-Chaining, Tests)
        // darauf zugreift. Ok(JsonElement?) bleibt für den Legacy/Spezial-Pfad.
        private SleipnirResponse Ok(JsonElement? data)
            => new() { Code = SleipnirErrorCodes.Ok, Data = data };

        private SleipnirResponse Ok(byte[]? dataBytes)
            => new() { Code = SleipnirErrorCodes.Ok, DataBytes = dataBytes };

        private SleipnirResponse NoContent()
            => new() { Code = SleipnirErrorCodes.NoContent };

        private SleipnirResponse Unauthorized()
            => CreateError(SleipnirErrorCodes.Unauthorized, SleipnirMessages.ResolveUnauthenticated(Messages), SleipnirErrorCategory.Unauthenticated);

        /// <summary>
        /// 403 Forbidden — authentifiziert, aber Rolle/Policy verweigert (Phase 1).
        /// Spiegel von <see cref="SleipnirResults.Forbidden"/>; PermissionDenied-Kategorie.
        /// </summary>
        private SleipnirResponse Forbidden()
            => CreateError(SleipnirErrorCodes.Forbidden, SleipnirMessages.ResolvePermissionDenied(Messages), SleipnirErrorCategory.PermissionDenied);

        private SleipnirResponse InternalServerError(string message)
            => CreateError(SleipnirErrorCodes.InternalServerError, message, SleipnirErrorCategory.Internal);

        /// <summary>
        /// Erzeugt eine 500-Response. Die Message bleibt generisch (kein Leak in Produktion);
        /// die echten Exception-Details werden nur bei aktiviertem EnableDetailedErrors
        /// in SleipnirError.Details abgelegt.
        /// </summary>
        private SleipnirResponse InternalServerError(string message, Exception? ex)
        {
            var response = CreateError(SleipnirErrorCodes.InternalServerError, message, SleipnirErrorCategory.Internal);
            if (ex != null && EnableDetailedErrors && response.Error != null)
                response.Error.Details = ex.ToString();
            return response;
        }

        /// <summary>
        /// Fehler-Response: Data bleibt null (Fehler tragen nur Code + Error-Objekt),
        /// die Message wohnt in Error.Message. Kein String-Payload in Data mehr.
        /// Die semantische Kategorie wird aus dem Code abgeleitet (siehe <see cref="CategoryFor"/>),
        /// falls der Caller keine explizite angibt — so bleiben die bestehenden Aufrufstellen
        /// ohne Änderung kategorisiert.
        /// </summary>
        private SleipnirResponse CreateError(int code, string? message, SleipnirErrorCategory category = SleipnirErrorCategory.None)
        {
            return new SleipnirResponse
            {
                Code = code,
                Data = null,
                Error = new SleipnirError
                {
                    Code = code,
                    Message = message ?? "Unknown error",
                    Category = category == SleipnirErrorCategory.None ? CategoryFor(code) : category,
                }
            };
        }

        /// <summary>
        /// Leitet die semantische <see cref="SleipnirErrorCategory"/> aus einem numerischen
        /// Code ab (Default-Kategorisierung für bestehende Aufrufstellen, die keine
        /// explizite Kategorie übergeben). Hält die Kategorisierung an einer Stelle
        /// zentral, statt sie in jeder Fabrik zu duplizieren.
        /// </summary>
        private static SleipnirErrorCategory CategoryFor(int code) => code switch
        {
            SleipnirErrorCodes.BadRequest or 422 => SleipnirErrorCategory.InvalidArgument,
            SleipnirErrorCodes.Unauthorized => SleipnirErrorCategory.Unauthenticated,
            SleipnirErrorCodes.Forbidden => SleipnirErrorCategory.PermissionDenied,
            SleipnirErrorCodes.NotFound => SleipnirErrorCategory.NotFound,
            SleipnirErrorCodes.Conflict => SleipnirErrorCategory.Conflict,
            SleipnirErrorCodes.RequestEntityTooLarge or 429 => SleipnirErrorCategory.ResourceExhausted,
            SleipnirErrorCodes.InternalServerError => SleipnirErrorCategory.Internal,
            SleipnirErrorCodes.ServiceUnavailable => SleipnirErrorCategory.Unavailable,
            SleipnirErrorCodes.ClientClosedRequest => SleipnirErrorCategory.Cancelled,
            _ => SleipnirErrorCategory.None,
        };

        #endregion

        public class InvokeInfo
        {
            public MethodInfo MethodInfo { get; set; } = null!;
            public SleipnirAuthoriseAttribute? AuthoriseAttribute { get; set; }

            /// <summary>
            /// True for [SleipnirEvent] methods — subscribable via <see cref="SubscribeAsync"/>,
            /// not callable via the normal call path (InvokeDi returns a 400 for them).
            /// </summary>
            public bool IsEvent { get; set; }

            /// <summary>
            /// Per-Event Override der Buffer-Kapazität aus
            /// <c>[SleipnirEvent(BufferCapacity = …)]</c>; <c>-1</c> → globale
            /// <see cref="SleipnirInvoker.EventBufferCapacity"/>-Option. Nur für
            /// <see cref="IsEvent"/>-Methoden relevant.
            /// </summary>
            public int EventBufferCapacity { get; set; } = -1;

            /// <summary>
            /// Per-Event Override der Überschuss-Strategie aus
            /// <c>[SleipnirEvent(BackpressureStrategy = …)]</c>;
            /// <see cref="EventBackpressureStrategy.Inherit"/> → globale
            /// <see cref="SleipnirInvoker.EventBackpressureStrategy"/>-Option. Nur für
            /// <see cref="IsEvent"/>-Methoden relevant.
            /// </summary>
            public EventBackpressureStrategy EventBackpressureStrategy { get; set; } = EventBackpressureStrategy.Inherit;

            /// <summary>
            /// Per-event <c>[SleipnirEvent(Resumable = true)]</c> opt-in for
            /// <c>Last-Event-Id</c> resume + a server-side disconnect buffer (Phase R).
            /// Only relevant for <see cref="IsEvent"/> methods. See
            /// <c>SleipnirEventAttribute.Resumable</c>.
            /// </summary>
            public bool EventResumable { get; set; }

            /// <summary>
            /// Methoden-Level [SleipnirAnonymous] → Opt-out vom RequireAuthentication-
            /// Default-Deny (Health/Ping). Null, wenn nicht vorhanden.
            /// </summary>
            public SleipnirAnonymousAttribute? AnonymousAttribute { get; set; }

            /// <summary><c>[SleipnirDeprecated]</c> message (method, else controller); null when not deprecated.</summary>
            public string? Deprecated { get; set; }

            /// <summary>
            /// Kompilierter Delegate für den Methodenaufruf.
            /// Signatur: (object controllerInstance, object?[] args) => object?
            /// Falls die Methode async ist, wird der zurückgegebene Task noch nicht awaited.
            /// </summary>
            public Func<object, object?[], object?>? CompiledInvocation { get; set; }

            /// <summary>
            /// True, wenn die Methode asynchron (Task/Task&lt;T&gt;) ist.
            /// </summary>
            public bool IsAsync { get; set; }

            /// <summary>
            /// True, wenn die Methode einen Rückgabewert liefert (Task&lt;T&gt; oder synchroner Wert).
            /// </summary>
            public bool HasResult { get; set; }
        }
    }
}
