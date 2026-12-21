using System.Text.Json.Nodes;
using AIPlatform.Emulator;
using AIPlatform.Emulator.Native;

// The ai-platform/1 emulator (contracts C§3): discovery, a built-in identity source, the /api/v1
// control plane and the /openai/v1 data plane in front of the Foundry emulator. Configuration comes
// from AIP_EMULATOR_JSON (written by Aspire.Hosting.AI) or a file named by AIP_EMULATOR_CONFIG.

var builder = WebApplication.CreateBuilder(args);
using var planCertificate = builder.Configuration["AIP_PLAN_CA_PATH"] is { } path ? PlanHttps.Create(path) : null;
if (planCertificate is not null)
    builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(https => https.ServerCertificate = planCertificate));

// Read when services are resolved, not here, so a test host can swap settings and handlers.
builder.Services.AddSingleton(sp => EmulatorConfig.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddPlans();
builder.Services.AddSingleton<PlatformStore>();
builder.Services.AddSingleton<SigningKey>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<IdentityProvider>();
// Brokered sign-in reads the Location of the provider's sign-in redirect, so this client never follows one.
builder.Services.AddHttpClient(IdentityProvider.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
    .AddHttpMessageHandler(sp => new BackchannelHandler(sp.GetRequiredService<EmulatorConfig>().SignIn?.Backchannel,
        sp.GetRequiredService<EmulatorConfig>().SignIn?.Issuer));
builder.Services.AddSingleton<SignInState>();
builder.Services.AddSingleton<LimitWindows>();
builder.Services.AddSingleton<UpstreamMirror>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpstreamMirror>());
// Native keys at the upstreams that keep their own (Native/): one provider per kind, `none` by default.
builder.Services.AddNativeProviders();
builder.Services.AddSingleton<NativeKeys>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NativeKeys>());
builder.Services.AddHttpClient(UpstreamMirror.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        // Caller context may carry æøå (projectName); send header values as UTF-8 rather than throw.
        RequestHeaderEncodingSelector = (_, _) => System.Text.Encoding.UTF8,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    });

// The tool catalog seam (toolgate contract T§7): capabilities poller and the forwarding client. Idle when off.
builder.Services.AddSingleton<ToolCatalogCapabilities>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ToolCatalogCapabilities>());
builder.Services.AddHttpClient(ToolCatalogProxy.ClientName, c => c.Timeout = TimeSpan.FromSeconds(90))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    });

builder.Services.AddSingleton<IGitProvider>(GitProviders.Create);
builder.Services.AddSingleton<GitHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GitHost>());
builder.Services.AddSingleton<Pipelines>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Pipelines>());
// Git smart HTTP streams packs both ways: no timeout, no decompression, never follow a redirect.
builder.Services.AddHttpClient(GitHost.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    });

var app = builder.Build();

var config = app.Services.GetRequiredService<EmulatorConfig>();
Seeding.Apply(config, app.Services.GetRequiredService<PlatformStore>(), app.Logger, app.Services.GetRequiredService<NativeKeys>().CountedLimits);
app.Logger.LogInformation("ai-platform/1 emulator '{Name}' at {Url}, data in {DataDir}, sign-in {SignIn}", config.Platform.Name, config.PublicUrl, config.DataDir,
    config.Brokered ? $"brokered to {config.Issuer}" : "built-in /idp");

app.UseMiddleware<Cors>();

app.MapGet("/healthz", async (UpstreamMirror mirror, IHttpClientFactory http, PlatformStore store, GitHost git) =>
{
    var foundry = false;
    // Only a Foundry emulator is probed: an external provider (openai-compatible) is never called for health.
    if (config.FoundryUpstreams.FirstOrDefault() is { } upstream)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var r = await http.CreateClient(UpstreamMirror.ClientName).GetAsync(upstream.BaseUrl.TrimEnd('/') + "/healthz", cts.Token);
            foundry = r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
    }
    var body = new JsonObject
    {
        ["status"] = "ok",
        ["foundry"] = foundry,
        ["keysMirrored"] = mirror.KeysMirrored,
        ["upstreams"] = new JsonArray(config.Upstreams.Select(u => (JsonNode)new JsonObject
        {
            ["id"] = u.Id, ["kind"] = u.Kind,
            ["models"] = new JsonArray(config.Models.Where(m => config.FindUpstream(m.Upstream) == u).Select(m => (JsonNode)m.Id).ToArray()),
            ["keyConfigured"] = u.IsOpenAICompatible ? u.ApiKey is not null : null,
            ["dataPlane"] = u.DataPlane,
            ["native"] = u.Native is { } n ? new JsonObject { ["kind"] = n.Kind, ["keys"] = n.Keys } : null,
        }).ToArray()),
        ["lastMirrorUtc"] = Time.Iso(mirror.LastMirrorUtc),
    };
    // Only when git is wired; the platform itself is healthy without it (repos then stay pending).
    if (config.Git.Enabled) body["git"] = await git.HealthyAsync(CancellationToken.None);
    return Results.Json(body);
});

Discovery.Map(app);
// One identity source: brokered (spec §7.2) when signIn is configured, else the built-in /idp.
if (config.Brokered) Broker.Map(app); else Identity.Map(app);
ControlPlane.Map(app);
AgentSetup.Map(app);
DataPlane.Map(app);
Plans.Map(app, config);
AgenticsExtensions.Map(app);

app.Run();

public partial class Program;
