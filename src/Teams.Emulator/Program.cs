using Teams.Emulator;

// The Teams emulator: a web chat client in the familiar layout, signed in through the tenant
// emulator, and the Bot Connector a Teams bot talks to. Configuration comes from
// TEAMS_EMULATOR_JSON (written by Aspire.Hosting.TeamsBot) or a file named by TEAMS_EMULATOR_CONFIG.

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(sp => EmulatorConfig.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton<ChatStore>();
builder.Services.AddSingleton<BotAuth>();
builder.Services.AddSingleton<Sessions>();
builder.Services.AddSingleton<Connector>();
// A bot that streams its answer holds the POST open until it is done.
builder.Services.AddHttpClient(Connector.ClientName, c => c.Timeout = TimeSpan.FromMinutes(10));
builder.Services.AddHttpClient(Client.TenantClientName, c => c.Timeout = TimeSpan.FromSeconds(15));

var app = builder.Build();

app.MapGet("/healthz", (EmulatorConfig config) => Results.Ok(new { status = "ok", bots = config.Bots.Count }));

// The client: index.html needs a session; everything else under wwwroot is static.
app.MapGet("/", (HttpContext http, Sessions sessions, IWebHostEnvironment env) =>
    sessions.Current(http) is null
        ? Results.Redirect("/signin?returnTo=" + Uri.EscapeDataString(http.Request.Path + http.Request.QueryString))
        : Results.File(env.WebRootFileProvider.GetFileInfo("index.html").CreateReadStream(), "text/html; charset=utf-8"));
app.UseStaticFiles();

Client.Map(app);
Connector.Map(app);
BotAuth.Map(app);

app.Run();

public partial class Program;
