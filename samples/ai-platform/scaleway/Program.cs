using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of Scaleway Generative APIs. Tangkraft and its people are fictional.
//
// Emulated (no Scaleway account, no spend): Scaleway__Emulated=true, with either key mode.
// Secrets for the real service (dotnet user-secrets, never in this folder):
//   Parameters:scaleway-access-key       the IAM API key's access key (SCW…), every mode
//   Parameters:scaleway-secret-key       its secret key (a UUID), every mode
//   Parameters:scaleway-secret-key-2 ..  pool only: one more secret key per pool member, -2, -3, …
//   Parameters:scaleway-project-id       Scaleway:ProjectScoped=true only: the Project the key's policy covers
//
// How the platform holds keys at Scaleway is a toggle: Scaleway:UpstreamKeys = shared | pool. There is no
// registration mode: minting a key per registration takes IAM application and group management on the
// Organization. Whatever the mode, a Scaleway key never reaches a consumer: apps only ever see aip_ keys.
var builder = DistributedApplication.CreateBuilder(args);
var config = builder.Configuration.GetSection("Scaleway");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (config["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode == "registration")
    throw new InvalidOperationException("Scaleway:UpstreamKeys is 'registration', which is not implemented: minting a Scaleway key per " +
        "registration takes IAMApplicationManager and IAMGroupManager on the Organization. Use shared or pool.");
if (mode is not ("shared" or "pool"))
    throw new InvalidOperationException($"Scaleway:UpstreamKeys is '{config["UpstreamKeys"]}'. Use shared or pool.");
var poolSize = config.GetValue("PoolSize", 2);
if (mode == "pool" && poolSize < 2)
    throw new InvalidOperationException($"Scaleway:PoolSize is {poolSize}; a pool needs at least 2 keys (scaleway-secret-key, scaleway-secret-key-2, …).");

var emulated = config.GetValue("Emulated", false);
var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = builder.Configuration.GetValue("Ports:Platform", 7774);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = emulated
            ? "Fictional demo: every person and project here is invented, and the models are the Scaleway emulator's."
            : "Fictional demo: every person and project here is invented. The models are real, on Scaleway Generative APIs in Paris.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    // Scaleway documents Serverless as hosted in Paris, so every model is FR, which is within the EU boundary.
    .WithDataBoundary("EU")
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

// Real: the parameters scaleway-access-key and scaleway-secret-key. Emulated: the same names, seeded by the emulator.
var scaleway = builder.AddScaleway("scaleway");
if (emulated)
    scaleway.RunAsEmulator(e =>
    {
        e.WithPort(builder.Configuration.GetValue("Ports:Scaleway", 7772));
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/Scaleway.Emulator/Scaleway.Emulator.csproj"));
    });
// Requests to /{project_id}/v1 instead of /v1: what a key whose policy covers one Project needs.
if (config.GetValue("ProjectScoped", false)) scaleway.WithProjectId();
// The pool's first key is scaleway-secret-key; the others are scaleway-secret-key-2, -3, … (seeded when emulated).
var pool = mode == "pool" ? Enumerable.Range(2, poolSize - 1).Select(i => scaleway.AddKey(i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray() : [];

ai.WithScaleway(scaleway, s =>
{
    s.UpstreamKeys = mode == "pool" ? ScalewayUpstreamKeys.Pool(pool) : ScalewayUpstreamKeys.Shared;
    s.Models(m => m
        .Add("chat-eu", "mistral-small-3.2-24b-instruct-2506", protocols: ["openai.chat", "openai.responses"])
        .Add("chat-code", "qwen3-coder-30b-a3b-instruct")
        .Embeddings("embed-eu", "bge-multilingual-gemma2")
        .Default("chat", "chat-eu"));
});

builder.Build().Run();
