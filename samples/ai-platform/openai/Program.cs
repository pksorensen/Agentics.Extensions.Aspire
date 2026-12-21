using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of the OpenAI API. Tangkraft and its people are fictional.
//
// Emulated (no OpenAI account, nothing to pay): OpenAI__Emulated=true, with any key mode.
// Secrets for the real API (dotnet user-secrets, never in this folder):
//   Parameters:openai-admin-key  an organisation admin key (pool and registration mint with it)
//   Parameters:openai-key        a project API key (shared mode only)
//
// How the platform holds keys at OpenAI is a toggle: OpenAI:UpstreamKeys = registration | pool | shared. Whatever the
// mode, an OpenAI key never reaches a consumer: apps only ever see aip_ keys.
var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("OpenAI");
var emulated = config.GetValue("Emulated", false);
var planType = (config["Plan"] ?? "").Trim().ToLowerInvariant();
if (planType is not ("" or "business" or "enterprise"))
    throw new InvalidOperationException($"OpenAI:Plan is '{config["Plan"]}'. Use an empty value, business or enterprise.");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (config["UpstreamKeys"] ?? "registration").Trim().ToLowerInvariant();
if (mode is not ("shared" or "pool" or "registration"))
    throw new InvalidOperationException($"OpenAI:UpstreamKeys is '{config["UpstreamKeys"]}'. Use shared, pool or registration.");
decimal? Usd(string setting) => string.IsNullOrWhiteSpace(config[setting]) ? null : decimal.Parse(config[setting]!, CultureInfo.InvariantCulture);
var spendLimit = Usd("SpendLimitUsd") ?? 1.00m;

void OpenAI(OpenAIOptions o)
{
    o.UpstreamKeys = mode switch
    {
        "shared" => OpenAIUpstreamKeys.Shared,
        "pool" => OpenAIUpstreamKeys.Pool(config.GetValue("PoolSize", 2),
            config.GetValue("RotateMinutes", 0) is > 0 and var minutes ? TimeSpan.FromMinutes(minutes) : null, spendLimit),
        "registration" => OpenAIUpstreamKeys.PerRegistration(Usd("UsdPerMillionTokens"), spendLimit),
        _ => throw new UnreachableException(),
    };
    // The one project the platform creates and mints in (pool and registration). OpenAI projects can only be
    // archived, never deleted: keep a recognisable name in a shared organisation.
    o.ProjectName = config["ProjectName"] ?? "aipp-test-example-12";
    o.Instance = config["Instance"];
    o.Models(m => m
        .Add("chat-fast", "gpt-6.1-terra")
        .Add("chat", "gpt-6.2-sol")
        .Embeddings("embed", "text-embedding-3-small"));
    if (planType.Length > 0) o.Plans(p =>
    {
        // Demo prices, including enterprise; these are not vendor quotes.
        var plan = (planType == "enterprise"
            ? p.ChatGptEnterprise("chatgpt", seatPrice: 30m)
            : p.ChatGptBusiness("chatgpt", seatPrice: 30m))
            .Project("demo-a", "https://git.example.test/tangkraft/demo-a")
            .Policy(x => x.SandboxModes("read-only", "workspace-write").ReasoningEffort("medium"));
        // Emulation seeds vendor identities. Live mode is an email-only demo roster:
        // replace the generated principal ids with real vendor ids before billing.
        plan.Seat("mikkel.lund@tangkraft.test", emulated ? "Mikkel Lund" : "mikkel.lund@tangkraft.test")
            .Seat("anders.berg@tangkraft.test", emulated ? "Anders Berg" : "anders.berg@tangkraft.test");
    });
}

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = builder.Configuration.GetValue("Ports:Platform", 7774);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = emulated
            ? "Fictional demo: every person and project here is invented, and the models are the OpenAI emulator's."
            : "Fictional demo: every person and project here is invented. The models are real, at OpenAI.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    // OpenAI's models are declared global, outside the default EU boundary.
    .WithDataBoundary("global")
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

if (planType.Length > 0)
    ai.WithPlanStorage(PlanStorage.Sqlite)
        .WithPlanTelemetry(t => t.Required().Content(TelemetryContent.Reject));

if (emulated)
{
    // OpenAI:Emulated=true: the OpenAI organisation emulator instead of OpenAI (no account, no secrets, no money). It
    // brings a project key and an admin key, and no parameter here asks for a real secret. The same toggle works: in
    // pool and registration mode the platform creates its project, service accounts and keys at the emulator.
    var openai = builder.AddOpenAIOrganization("openai").RunAsEmulator(e =>
    {
        e.WithPort(builder.Configuration.GetValue("Ports:OpenAI", 7772));
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/OpenAIOrganization.Emulator/OpenAIOrganization.Emulator.csproj"));
    });
    ai.WithOpenAIOrganization(openai, OpenAI);
}
else
{
    // A project key is asked for only in shared mode; pool and registration mint their own keys with the admin key.
    var openaiKey = mode == "shared" ? builder.AddParameter("openai-key", secret: true) : null;
    ai.WithOpenAI(openaiKey, (OpenAIOptions o) =>
    {
        // OpenAI:CleanUp=true asks for the admin key in shared mode too: the platform then deletes the service accounts
        // it made in an earlier pool or registration run.
        o.AdminKey = mode == "shared" && !config.GetValue("CleanUp", false) ? null : builder.AddParameter("openai-admin-key", secret: true);
        OpenAI(o);
    });
}

// Codex uses HTTPS for its policy bundle and subscription backend.
if (planType.Length > 0)
    builder.CreateResourceBuilder(ai.Resource.Emulator!).WithEndpoint("https", e =>
        e.Port = builder.Configuration.GetValue("Ports:PlanHttps", 7773));

builder.Build().Run();
