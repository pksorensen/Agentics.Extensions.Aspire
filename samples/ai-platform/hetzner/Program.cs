using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Microsoft.Extensions.Configuration;

// ai-platform/1 in front of Hetzner's Inference API. Tangkraft and its people are fictional.
//
// Secrets (dotnet user-secrets, never in this folder):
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

var hetznerKey = builder.AddParameter("hetzner-key", secret: true);
var mode = (hetznerConfig["UpstreamKeys"] ?? "shared").Trim().ToLowerInvariant();
if (mode is not ("shared" or "pool" or "registration"))
    throw new InvalidOperationException($"Hetzner:UpstreamKeys is '{hetznerConfig["UpstreamKeys"]}'. Use shared, pool or registration.");
var hetznerApi = mode == "shared" ? null : builder.AddParameter("hetzner-api-token", secret: true);

var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(o =>
    {
        o.HostPort = builder.Configuration.GetValue("Ports:Platform", 7774);
        o.Name = "Tangkraft AI";
        o.Operator = "Tangkraft IT";
        o.PageNote = "Fictional demo: every person and project here is invented. The models are real, at Hetzner.";
        o.SourceProject = kitSource is null ? null : Path.Combine(kitSource, "src/AIPlatform.Emulator/AIPlatform.Emulator.csproj");
    })
    .WithDataBoundary("EU")
    .WithHetzner(hetznerKey, h =>
    {
        h.ApiToken = hetznerApi;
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
    })
    .WithUser("mikkel.lund@tangkraft.test", "Mikkel Lund")
    .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true);

builder.Build().Run();
