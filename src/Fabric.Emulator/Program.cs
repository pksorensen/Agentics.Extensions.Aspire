using Fabric.Emulator;
using Fabric.Emulator.Api;
using Fabric.Emulator.Data;

// The Fabric / Power BI emulator: the Power BI REST API (/v1.0/myorg), the Fabric REST API (/v1),
// an MCP server (/mcp), a portal and the Fabric apps it hosts (/apps), over semantic models held in memory and persisted in the data
// directory. Configuration comes from FABRIC_EMULATOR_JSON (written by Aspire.Hosting.Fabric) or a
// file named by FABRIC_EMULATOR_CONFIG.

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = EmulatorApi.MaxUploadBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = EmulatorApi.MaxUploadBytes);

builder.Services.AddSingleton(sp => EmulatorConfig.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<Store>();
builder.Services.AddSingleton<AppContent>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<TokenValidator>();
builder.Services.AddSingleton<Callers>();
builder.Services.AddHttpClient(TokenValidator.ClientName, c => c.Timeout = TimeSpan.FromSeconds(15));

var app = builder.Build();

// Anything unexpected still answers in the API's own error shape.
app.Use(async (http, next) =>
{
    try { await next(); }
    catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException or FormatException && !http.Response.HasStarted)
    {
        var result = http.Request.Path.StartsWithSegments("/v1.0")
            ? Errors.PowerBi(400, "InvalidRequest", e.Message)
            : Errors.Fabric(400, "InvalidRequest", e.Message);
        await result.ExecuteAsync(http);
    }
});

// The apps origin serves the apps and nothing else: no portal, no API, no MCP.
app.Use(async (http, next) =>
{
    var config = http.RequestServices.GetRequiredService<EmulatorConfig>();
    if (config.IsAppsHost(http) && !http.Request.Path.StartsWithSegments("/apps") && !http.Request.Path.StartsWithSegments("/healthz"))
    {
        http.Response.StatusCode = 404;
        return;
    }
    await next();
});

app.MapGet("/healthz", (Store store) => Results.Ok(new
{
    status = "ok",
    workspaces = store.Workspaces.Count,
    models = store.Workspaces.Sum(w => w.Datasets.Count),
}));

Portal.Map(app);
app.UseStaticFiles();
PowerBiApi.Map(app);
FabricApi.Map(app);
EmulatorApi.Map(app);
McpServer.Map(app);
Apps.Map(app);

// Load (and seed) at start rather than on the first request.
app.Services.GetRequiredService<Store>();
var startConfig = app.Services.GetRequiredService<EmulatorConfig>();
if (startConfig.RequiresAuth && startConfig.AppsUrl is null)
    app.Logger.LogWarning("Fabric apps are served on the portal's own origin. Set FABRIC_EMULATOR_APPS_URL to give them one of their own; otherwise an app's script runs with the portal session of whoever opens it.");

app.Run();

public partial class Program;
