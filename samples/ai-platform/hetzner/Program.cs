using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of Hetzner's Inference API. Tangkraft and its people are fictional.
//
// Emulated (no Hetzner account, nothing to pay): Hetzner__Emulated=true, with any key mode.
// Secrets for the real service (dotnet user-secrets, never in this folder):
//   Parameters:hetzner-key        an inference token (shared mode uses it for every request)
//   Parameters:hetzner-api-token  a Hetzner API token, read/write (pool and registration modes mint with it)
//
// How the platform holds keys at Hetzner is a toggle: Hetzner:UpstreamKeys = shared | pool | registration.
// Whatever the mode, a Hetzner key never reaches a consumer: apps only ever see aip_ keys. Handing upstream
// keys out is an open question for spec Draft 3 and is not implemented.
var builder = DistributedApplication.CreateBuilder(args);
var hetznerConfig = builder.Configuration.GetSection("Hetzner");

var kitSource = Environment.GetEnvironmentVariable("AGENTICS_KIT_SOURCE") is { Length: > 0 } envKit
    ? envKit
    : typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(m => m.Key == "AgenticsKitSource")?.Value;

var mode = (hetznerConfig["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode is not ("shared" or "pool" or "registration"))
    throw new InvalidOperationException($"Hetzner:UpstreamKeys is '{hetznerConfig["UpstreamKeys"]}'. Use shared, pool or registration.");

// Hetzner:Emulated=true: the Hetzner emulator instead of Hetzner (no account, no secrets, no money). The same
// toggle works: in pool and registration mode the platform mints, lists and deletes tokens at the emulator.
var emulated = hetznerConfig.GetValue("Emulated", false);
IResourceBuilder<HetznerResource>? emulator = null;
IResourceBuilder<ParameterResource>? hetznerKey = null, hetznerApi = null;
if (emulated)
    emulator = builder.AddHetzner("hetzner").RunAsEmulator(e =>
    {
        e.WithInferencePort(builder.Configuration.GetValue("Ports:HetznerInference", 7772))
         .WithManagementPort(builder.Configuration.GetValue("Ports:HetznerManagement", 7773));
        if (kitSource is not null) e.FromSource(Path.Combine(kitSource, "src/Hetzner.Emulator/Hetzner.Emulator.csproj"));
    });
else
{
    hetznerKey = builder.AddParameter("hetzner-key", secret: true);
    hetznerApi = mode == "shared" ? null : builder.AddParameter("hetzner-api-token", secret: true);
}

void Hetzner(HetznerOptions h)
{
    h.UpstreamKeys = mode switch
    {
        "pool" => HetznerUpstreamKeys.Pool(hetznerConfig.GetValue("PoolSize", 2)),
        "registration" => HetznerUpstreamKeys.PerRegistration(
            decimal.Parse(hetznerConfig["EurPerMillionTokens"] ?? "0.40", CultureInfo.InvariantCulture)),
        "shared" => HetznerUpstreamKeys.Shared,
        _ => throw new UnreachableException(),
    };
    foreach (var label in (hetznerConfig["Labels"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        if (label.Split('=', 2) is [var k, var v]) h.Labels[k.Trim()] = v.Trim();
    h.Models(m => m
        .Add("chat-eu", "zai-org/GLM-5.3-Flash")
        .Add("chat-de", "Aleph-Alpha/Kolibri-1")
        .Embeddings("embed-eu", "BAAI/bge-m3")
        .Default("chat", "chat-eu"));
}

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = builder.Configuration.GetValue("Ports:Platform", 7774);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = emulated
            ? "Fictional demo: every person and project here is invented, and the models are the Hetzner emulator's."
            : "Fictional demo: every person and project here is invented. The models are real, at Hetzner.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    .WithDataBoundary("EU")
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

// The emulator brings its own key and API token; the real service takes yours from user secrets.
if (emulator is not null) ai.WithHetzner(emulator, Hetzner);
else ai.WithHetzner(hetznerKey!, h => { h.ApiToken = hetznerApi; Hetzner(h); });

builder.Build().Run();
