using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of Vercel AI Gateway. Tangkraft and its people are fictional.
//
// Emulated (no Vercel account, no credit): Vercel__Emulated=true, with either key mode.
// Secrets for the real gateway (dotnet user-secrets, never in this folder):
//   Parameters:vercel-key            an AI Gateway key (every mode)
//   Parameters:vercel-key-2 ..       pool only: one more per pool member, -2, -3, …
//   Parameters:vercel-account-token  registration only: a Vercel account access token (vercel.com/account/settings/tokens),
//                                    scoped to the gateway's team; it mints, budgets and deletes the per-registration keys
//
// How the platform holds keys at the gateway is a toggle: Vercel:UpstreamKeys = shared | pool | registration.
// Registration mints one AI Gateway key per registration, named aipp-{instance}-vercel-…, with a budget of
// Vercel:KeyBudgetUsd (default 1.00, Vercel's minimum), and deletes it on revoke; it never touches a key without that
// name. Whatever the mode, a gateway key never reaches a consumer: apps only ever see aip_ keys.
var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Vercel");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (config["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode is not ("shared" or "pool" or "registration"))
    throw new InvalidOperationException($"Vercel:UpstreamKeys is '{config["UpstreamKeys"]}'. Use shared, pool or registration.");
// Registration: one key per registration with an operator budget. An explicit instance, so a platform started with a
// fresh data directory still recognises (and cleans up) the keys an earlier run of this sample minted.
var perRegistration = VercelUpstreamKeys.PerRegistration(budgetUsd: config.GetValue("KeyBudgetUsd", 1.00m));
const string Instance = "tangkraft-sample";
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
        // As measured live: a minted key works within about a second; a deleted one keeps working for 66–77 s.
        e.WithKeyActivationDelay(config.GetValue("EmulatorKeyActivationMs", 1000));
        e.WithKeyRevocationDelay(config.GetValue("EmulatorKeyRevocationMs", 70000));
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/VercelAIGateway.Emulator/VercelAIGateway.Emulator.csproj"));
    });
    var pool = mode == "pool" ? Enumerable.Range(2, poolSize - 1).Select(i => vercel.AddKey($"pool-{i}")).ToArray() : [];
    ai.WithVercelAIGateway(vercel, v =>
    {
        v.UpstreamKeys = mode switch { "pool" => VercelUpstreamKeys.Pool(pool), "registration" => perRegistration, _ => VercelUpstreamKeys.Shared };
        if (mode == "registration") v.Instance = Instance;   // the emulator's account token comes from the resource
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
            "registration" => perRegistration,
            _ => throw new UnreachableException(),
        };
        if (mode == "registration")
        {
            v.AccountToken = builder.AddParameter("vercel-account-token", secret: true);
            v.Instance = Instance;
        }
        Vercel(v);
    });
}

builder.Build().Run();
