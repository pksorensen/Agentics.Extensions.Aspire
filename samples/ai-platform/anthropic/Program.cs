using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of the Anthropic API. Tangkraft and its people are fictional.
//
// Emulated (no Anthropic account, nothing to pay): Anthropic__Emulated=true, with either key mode.
// Secrets for the real API (dotnet user-secrets, never in this folder):
//   Parameters:anthropic-key        a Console-made API key (every mode)
//   Parameters:anthropic-key-1 ..   pool only: further Console-made keys, -1 .. -PoolSize
//   Parameters:anthropic-admin-key  only with Anthropic:AdminKey=true (usage, cost, key status, suspend/resume)
//
// How the platform holds keys at Anthropic is a toggle: Anthropic:UpstreamKeys = shared | pool. The Anthropic API
// cannot create keys, so there is no key per registration. Whatever the mode, an Anthropic key never reaches a
// consumer: apps only ever see aip_ keys.
var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Anthropic");
var emulated = config.GetValue("Emulated", false);
var planType = (config["Plan"] ?? "").Trim().ToLowerInvariant();
if (planType is not ("" or "team" or "enterprise"))
    throw new InvalidOperationException($"Anthropic:Plan is '{config["Plan"]}'. Use an empty value, team or enterprise.");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (config["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode is not ("shared" or "pool"))
    throw new InvalidOperationException($"Anthropic:UpstreamKeys is '{config["UpstreamKeys"]}'. Use shared or pool.");
var poolSize = config.GetValue("PoolSize", 2);
// Anthropic:DataPlane = full (the platform parses and rebuilds each request) | passthrough (it forwards the bytes).
var plane = (config["DataPlane"] ?? "full").Trim().ToLowerInvariant() switch
{
    "full" => AIDataPlane.Full,
    "passthrough" => AIDataPlane.Passthrough,
    _ => throw new InvalidOperationException($"Anthropic:DataPlane is '{config["DataPlane"]}'. Use full or passthrough."),
};
if (mode == "pool" && poolSize < 1) throw new InvalidOperationException($"Anthropic:PoolSize is {poolSize}; a pool needs at least 1 key.");

void Anthropic(AnthropicOptions a)
{
    // One Anthropic user profile per registration, sent as anthropic-user-profile-id, so a safety action lands on that
    // registration and not on the whole organisation.
    a.Attribution = config.GetValue("Attribution", true);
    a.DataPlane = plane;
    a.ReferencePrefix = config["ReferencePrefix"];
    a.Instance = config["Instance"];
    a.Models(m => m
        .Add("chat-fast", "claude-haiku-5-5", openAIChat: true)
        .Add("chat", "claude-sonnet-5-5")
        .Add("chat-large", "claude-opus-5-5"));
    if (planType.Length > 0) a.Plans(p =>
    {
        // Demo prices, including enterprise; these are not vendor quotes.
        var plan = (planType == "enterprise"
            ? p.ClaudeEnterprise("claude-team", seatPrice: 150m)
            : p.ClaudeTeam("claude-team", seatPrice: 150m))
            .Project("demo-a", "https://git.example.test/tangkraft/demo-a");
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
            ? "Fictional demo: every person and project here is invented, and the models are the Anthropic emulator's."
            : "Fictional demo: every person and project here is invented. The models are real, at Anthropic.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    // The kit declares Anthropic's models global, outside the default EU boundary.
    .WithDataBoundary("global")
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

if (planType.Length > 0)
    ai.WithPlanStorage(PlanStorage.Sqlite)
        .WithPlanTelemetry(t => t.Required().Content(TelemetryContent.Reject));

if (emulated)
{
    // Anthropic:Emulated=true: the Anthropic emulator instead of Anthropic (no account, no secrets, no money). It brings
    // an API key, an admin key and one seeded key per pool member, and no parameter here asks for a real secret.
    var anthropic = builder.AddAnthropicOrganization("anthropic").RunAsEmulator(e =>
    {
        e.WithPort(builder.Configuration.GetValue("Ports:Anthropic", 7772));
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/Anthropic.Emulator/Anthropic.Emulator.csproj"));
    });
    if (mode == "pool")
        for (var i = 1; i <= poolSize; i++) anthropic.WithPoolKey(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
    ai.WithAnthropic(anthropic, a =>
    {
        a.UpstreamKeys = mode == "pool" ? anthropic.PoolUpstreamKeys() : AnthropicUpstreamKeys.Shared;
        Anthropic(a);
    });
}
else
{
    var anthropicKey = builder.AddParameter("anthropic-key", secret: true);
    ai.WithAnthropic(anthropicKey, a =>
    {
        a.UpstreamKeys = mode switch
        {
            "shared" => AnthropicUpstreamKeys.Shared,
            "pool" => AnthropicUpstreamKeys.Pool([.. Enumerable.Range(1, poolSize)
                .Select(i => builder.AddParameter($"anthropic-key-{i}", secret: true))]),
            _ => throw new UnreachableException(),
        };
        a.AdminKey = config.GetValue("AdminKey", false) ? builder.AddParameter("anthropic-admin-key", secret: true) : null;
        Anthropic(a);
    });
}

builder.Build().Run();
