using Sleipnir.Grpc;
using Sleipnir.Api;
using Sleipnir.Services;
using SleipnirHub.Extensions;
using SleipnirServer;
using Microsoft.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();

builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddGrpc();

// TS-206 demo state: server-side revocation flag + the RevalidatePrincipal hook (opt-in).
var demoLogin = new DemoLoginState();
builder.Services.AddSingleton(demoLogin);

var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>();

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (allowedOrigins is { Length: > 0 })
        {
            policy.WithOrigins(allowedOrigins)
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
        else if (builder.Environment.IsDevelopment())
        {
            policy.AllowAnyOrigin()
                .AllowAnyHeader()
                .AllowAnyMethod();
        }
    });
});

builder.Services.AddSleipnir(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.UseMessagePack = true;          // nur relevant, wenn UseSignalR = true
    options.UseSignalR = true;              // optionaler 2. Kanal — WebSocket ist der Default
    options.MaximumParallelInvocationsPerClient = 100;
    options.MaximumReceiveMessageSize = 102400;
    options.StreamBufferCapacity = 100;
    options.RateLimitPermitLimit = builder.Environment.IsProduction() ? 50 : 0;
    options.RateLimitWindowSeconds = 10;
    // TS-206 (opt-in): WebSocket principal revalidation — the demo hook runs before
    // every dispatched message; returning null revokes the connection (401 frame +
    // close 1008). With the demo state, POST /demo/revoke flips it server-side.
    options.RevalidatePrincipal = demoLogin.RevalidateAsync;
});

builder.Services.AddSingleton<CustomerService>();
builder.Services.AddRazorPages();

// Demo authentication (TS-206): bearer "demo-token" → principal "demo" (role Admin);
// everything else stays anonymous. The app's default posture is unchanged.
builder.Services.AddAuthentication(Sleipnir.Services.DemoAuthHandler.SchemeName)
    .AddScheme<Sleipnir.Services.DemoAuthOptions, Sleipnir.Services.DemoAuthHandler>(
        Sleipnir.Services.DemoAuthHandler.SchemeName, _ => { });

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
app.UseRateLimiter();

app.UseHttpsRedirection();

app.UseStaticFiles();
app.UseDefaultFiles();

app.UseRouting();
app.UseAuthentication(); // populates HttpContext.User (demo bearer) before the transports
app.UseAuthorization();

// Sleipnir-Transport-Middleware (WebSocket primär) + Controller-Registrierung in einem Aufruf.
app.UseSleipnirTransports();

app.MapControllers();

app.MapRazorPages();

// Sleipnir-Endpunkte in einem Aufruf: REST + Developer-UI + SignalR-Hub (da UseSignalR = true).
app.MapSleipnir();

app.MapGrpcService<CustomerGrpcService>();

// TS-206 demo controls: flip the server-side revocation the RevalidatePrincipal hook
// reads. GET returns the current state; POST { "revoked": true } "locks" the demo user
// (the POST binds the JSON body via DemoRevokeRequest — code-review finding 3).
app.MapDemoRevokeState();
app.MapDemoRevoke();

app.Run();
