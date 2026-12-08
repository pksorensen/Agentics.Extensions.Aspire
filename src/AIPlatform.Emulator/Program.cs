using System.Text.Json.Nodes;
using AIPlatform.Emulator;

// The ai-platform/1 emulator (contracts C§3): discovery, a built-in identity source, the /api/v1
// control plane and the /openai/v1 data plane in front of the Foundry emulator. Configuration comes
// from AIP_EMULATOR_JSON (written by Aspire.Hosting.AI) or a file named by AIP_EMULATOR_CONFIG.

var builder = WebApplication.CreateBuilder(args);

// Read when services are resolved, not here, so a test host can swap settings and handlers.
builder.Services.AddSingleton(sp => EmulatorConfig.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<PlatformStore>();
builder.Services.AddSingleton<SigningKey>();
builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<SignInState>();
builder.Services.AddSingleton<LimitWindows>();
builder.Services.AddSingleton<UpstreamMirror>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpstreamMirror>());
builder.Services.AddHttpClient(UpstreamMirror.ClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        // Caller context may carry æøå (projectName); send header values as UTF-8 rather than throw.
        RequestHeaderEncodingSelector = (_, _) => System.Text.Encoding.UTF8,
        AutomaticDecompression = System.Net.DecompressionMethods.None,
    });

var app = builder.Build();

var config = app.Services.GetRequiredService<EmulatorConfig>();
Seeding.Apply(config, app.Services.GetRequiredService<PlatformStore>(), app.Logger);
app.Logger.LogInformation("ai-platform/1 emulator '{Name}' at {Url}, data in {DataDir}", config.Platform.Name, config.PublicUrl, config.DataDir);

app.UseMiddleware<Cors>();

app.MapGet("/healthz", async (UpstreamMirror mirror, IHttpClientFactory http, PlatformStore store) =>
{
    var foundry = false;
    if (config.Upstreams.FirstOrDefault() is { BaseUrl.Length: > 0 } upstream)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var r = await http.CreateClient(UpstreamMirror.ClientName).GetAsync(upstream.BaseUrl.TrimEnd('/') + "/healthz", cts.Token);
            foundry = r.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { }
    }
    return Results.Json(new JsonObject
    {
        ["status"] = "ok",
        ["foundry"] = foundry,
        ["keysMirrored"] = mirror.KeysMirrored,
        ["lastMirrorUtc"] = Time.Iso(mirror.LastMirrorUtc),
    });
});

Discovery.Map(app);
Identity.Map(app);
ControlPlane.Map(app);
DataPlane.Map(app);
AgenticsExtensions.Map(app);

app.Run();

public partial class Program;
