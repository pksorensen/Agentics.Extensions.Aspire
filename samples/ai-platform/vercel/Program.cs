using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of Vercel AI Gateway. Tangkraft and its people are fictional.
//
// Emulated (no Vercel account, no credit): Vercel__Emulated=true, with either key mode.
// Secrets for the real gateway (dotnet user-secrets, never in this folder):
//   Parameters:vercel-key        an AI Gateway key (every mode)
//   Parameters:vercel-key-2 ..   pool only: one more per pool member, -2, -3, …
//
// How the platform holds keys at the gateway is a toggle: Vercel:UpstreamKeys = shared | pool. There is no
// registration mode: minting AI Gateway keys takes a Vercel account access token, not an AI Gateway key. Whatever the
// mode, a gateway key never reaches a consumer: apps only ever see aip_ keys.
var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Vercel");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (config["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode == "registration")
    throw new InvalidOperationException("Vercel:UpstreamKeys is 'registration', which Vercel AI Gateway cannot do here: minting a " +
        "gateway key per registration takes a Vercel account access token, not an AI Gateway key. Use shared or pool.");
if (mode is not ("shared" or "pool"))
    throw new InvalidOperationException($"Vercel:UpstreamKeys is '{config["UpstreamKeys"]}'. Use shared or pool.");
var poolSize = config.GetValue("PoolSize", 2);
if (mode == "pool" && poolSize < 2)
    throw new InvalidOperationException($"Vercel:PoolSize is {poolSize}; a pool needs at least 2 keys (vercel-key, vercel-key-2, …).");

void Vercel(VercelOptions v)
{
    // ai-reporting-user = the registration id (project/app/stage), never a person. Vercel bills each reporting write.
    v.Attribution = config.GetValue("Attribution", false);
    // At start the platform checks every id against the gateway's catalogue; "warn" starts anyway.
    v.UnknownModels = config["UnknownModels"] == "warn" ? VercelUnknownModels.Warn : VercelUnknownModels.Error;
    v.Models(m => m
        .Add("chat-fast", "openai/gpt-5-mini")
        .Add("chat-open", "mistral/mistral-small")
        .Embeddings("embed", "mistral/mistral-embed")
        .Default("chat", "chat-fast"));
}

var emulated = config.GetValue("Emulated", false);
var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = builder.Configuration.GetValue("Ports:Platform", 7774);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = emulated
            ? "Fictional demo: every person and project here is invented, and the models are the Vercel AI Gateway emulator's."
            : "Fictional demo: every person and project here is invented. The models are real, behind Vercel AI Gateway.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    // Unpinned gateway models are published as global, outside the default EU boundary.
    .WithDataBoundary("global")
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

if (emulated)
{
    // Vercel:Emulated=true: the Vercel AI Gateway emulator instead of the gateway (no account, no secrets, no credit).
    // It brings its default key and one seeded key per pool member, and no parameter here asks for a real secret.
    // The emulator keeps the free tier's 5 requests a minute per model unless Vercel:EmulatorPaidPlan=true; the
    // conformance probe sends more than that, as it did against a real free-tier account.
    var vercel = builder.AddVercelAIGateway("vercel").RunAsEmulator(e =>
    {
        e.WithPort(builder.Configuration.GetValue("Ports:Vercel", 7772));
        if (config.GetValue("EmulatorPaidPlan", false)) e.WithPaidPlan();
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/VercelAIGateway.Emulator/VercelAIGateway.Emulator.csproj"));
    });
    var pool = mode == "pool" ? Enumerable.Range(2, poolSize - 1).Select(i => vercel.AddKey($"pool-{i}")).ToArray() : [];
    ai.WithVercelAIGateway(vercel, v =>
    {
        v.UpstreamKeys = mode == "pool" ? VercelUpstreamKeys.Pool(pool) : VercelUpstreamKeys.Shared;
        Vercel(v);
    });
}
else
{
    var vercelKey = builder.AddParameter("vercel-key", secret: true);
    ai.WithVercelAIGateway(vercelKey, (VercelOptions v) =>
    {
        v.UpstreamKeys = mode switch
        {
            "shared" => VercelUpstreamKeys.Shared,
            // The pool's first key is vercel-key; the others are made by you at Vercel and given as vercel-key-2, -3, …
            "pool" => VercelUpstreamKeys.Pool([.. Enumerable.Range(2, poolSize - 1).Select(i => builder.AddParameter($"vercel-key-{i}", secret: true))]),
            _ => throw new UnreachableException(),
        };
        Vercel(v);
    });
}

builder.Build().Run();
