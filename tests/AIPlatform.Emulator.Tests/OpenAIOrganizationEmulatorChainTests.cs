using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AIPlatform.Emulator.Native;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The whole chain with the real OpenAI organisation emulator (<c>Agentics.Extensions.Aspire.OpenAIOrganization</c>)
/// as the upstream, in-process on a TestServer: platform → emulator data plane in every key mode, with the platform
/// minting through the emulated Admin API in pool, registration and project modes. No port is bound. Serial with the
/// other OpenAI tests: they set the provider's static back-offs.
/// </summary>
[Collection(nameof(OpenAIKeyModeCollection))]
public sealed class OpenAIOrganizationEmulatorChainTests : IAsyncLifetime
{
    private const string AdminKey = "sk-admin-TestTangkraftChainAdmin00000000000000000000000000000000000000";
    private const string Shared = "sk-proj-TestTangkraftChainShared0000000000000000000000000000000000000";
    private const string DefaultProject = "proj_TangkraftChainDefault000";
    private const string ProtectedProject = "proj_TangkraftChainProduction";

    private WebApplication? _openai;
    private readonly List<IDisposable> _platforms = [];
    private readonly TimeSpan _backoff = NativeKeys.UnavailableBackoff;
    private readonly TimeSpan _maintainBackoff = OpenAIProvider.MaintainBackoff;
    private readonly TimeSpan _confirmedFor = OpenAIProvider.ConfirmedFor;

    private OpenAIEmulatorState State => _openai!.Services.GetRequiredService<OpenAIEmulatorState>();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration[OpenAIEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(new OpenAIEmulatorSeed(
            [AdminKey],
            [
                new OpenAIProjectSeed(DefaultProject, "Tangkraft dev", Keys: [new OpenAIKeySeed("tangkraft-shared", Shared)]),
                new OpenAIProjectSeed(ProtectedProject, "Tangkraft production", Protected: true),
            ]));
        builder.Services.AddOpenAIOrganizationEmulator(builder.Configuration);
        _openai = builder.Build();
        _openai.MapOpenAIOrganizationEmulator();
        await _openai.StartAsync();
        NativeKeys.UnavailableBackoff = TimeSpan.Zero;
        OpenAIProvider.MaintainBackoff = TimeSpan.Zero;
        OpenAIProvider.ConfirmedFor = TimeSpan.Zero;
    }

    public async ValueTask DisposeAsync()
    {
        NativeKeys.UnavailableBackoff = _backoff;
        OpenAIProvider.MaintainBackoff = _maintainBackoff;
        OpenAIProvider.ConfirmedFor = _confirmedFor;
        foreach (var p in _platforms) p.Dispose();
        if (_openai is not null) await _openai.DisposeAsync();
    }

    private static string Seed(string mode) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": { "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 5000000 } },
          "upstreams": [
            { "id": "openai", "kind": "openai-compatible", "baseUrl": "http://openai.test/v1", "apiKeyVariable": "OPENAI_KEY",
              "native": { "kind": "openai", "adminUrl": "http://openai.test/v1", "adminKeyVariable": "OPENAI_ADMIN_KEY",
                "settings": { "upstreamKeys": "{{mode}}", "instance": "aip-chain", "graceSeconds": "0", "usageIntervalSeconds": "0" } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-6.1-terra", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-6.1-terra" },
            { "id": "chat-big", "family": "gpt-6.2-sol", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-6.2-sol" },
            { "id": "embed", "family": "text-embedding-3-small", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["global"], "upstream": "openai", "deployment": "text-embedding-3-small" },
            { "id": "chat-retired", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["global"], "upstream": "openai", "deployment": "gpt-5-mini" }
          ],
          "tierDefaults": { "chat": "chat-fast" },
          "projectPolicy": { "dataBoundary": ["global"] },
          "mirrorIntervalSeconds": 3600
        }
        """;

    private HttpClient Platform(string mode)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(mode));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("OPENAI_KEY", Shared);
            b.UseSetting("OPENAI_ADMIN_KEY", AdminKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _openai!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        return factory.CreateClient();
    }

    private static readonly object AllRoles = new
    {
        roles = new object[]
        {
            new { name = "chat" }, new { name = "chat-big" }, new { name = "chat-retired" },
            new { name = "embed", kind = "embedding", protocols = new[] { "openai.embeddings" } },
        },
        dataBoundary = new[] { "global" },
    };

    private static Task<(HttpStatusCode Status, System.Text.Json.Nodes.JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));

    public static TheoryData<string> Modes => ["shared", "pool", "registration", "project"];

    [Theory]
    [MemberData(nameof(Modes))]
    public async Task Platform_reaches_the_emulator_data_plane_in_every_key_mode(string mode)
    {
        var c = Platform(mode);
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "oa-chain", "app", AllRoles);

        var chat = await Post(c, key, "/openai/v1/chat/completions",
            new { model = "chat-fast", max_completion_tokens = 64, messages = new[] { new { role = "user", content = "Sig hej til Tangkraft." } } });
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());
        Assert.Contains("Tangkraft", chat.Body["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.True(chat.Body["usage"]!["completion_tokens_details"]!["reasoning_tokens"]!.GetValue<int>() > 0);

        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat-big", input = "Hej" });
        Assert.Equal((HttpStatusCode.OK, "chat-big"), (responses.Status, responses.Body!["model"]!.GetValue<string>()));
        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "Hej" });
        Assert.Equal(HttpStatusCode.OK, embeddings.Status);
        Assert.Equal(1536, embeddings.Body!["data"]![0]!["embedding"]!.AsArray().Count);

        // A retired deployment (gpt-5-mini answers 404 model_not_found) is the platform's 502, not the caller's 404.
        var retired = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-retired", messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.BadGateway, retired.Status);

        OpenAISeenRequest[] seen;
        lock (State.Gate) seen = [.. State.Seen.Where(s => s.Path.StartsWith("/v1/", StringComparison.Ordinal))];
        Assert.All(seen, s => Assert.NotNull(s.KeyId));
        var sharedKeyId = State.Projects[DefaultProject].Keys.Values.Single().Id;
        if (mode == "shared")
        {
            Assert.All(seen, s => Assert.Equal(sharedKeyId, s.KeyId));
            Assert.Empty(State.AdminCalls.Where(a => !a.StartsWith("GET", StringComparison.Ordinal)));
        }
        else
        {
            // Every request came in on a key the platform minted through the emulated Admin API, in a project it made.
            Assert.DoesNotContain(seen, s => s.KeyId == sharedKeyId);
            Assert.All(seen, s => Assert.NotEqual(DefaultProject, s.ProjectId));
            var minted = State.Projects.Values.Where(p => p.Id != DefaultProject && p.Id != ProtectedProject).ToList();
            Assert.NotEmpty(minted);
            Assert.All(minted, p => Assert.StartsWith("aipp-aip-chain", p.Name));
            Assert.Contains(State.AdminCalls, a => a.StartsWith("POST /v1/organization/projects", StringComparison.Ordinal));
            Assert.Contains(State.AdminCalls, a => a.Contains("/service_accounts", StringComparison.Ordinal));
        }
        // The protected project is never written to.
        Assert.Empty(State.ProtectedWrites);
        // Nothing key-shaped comes back to the caller.
        foreach (var r in new[] { chat, responses, embeddings, retired })
            Assert.DoesNotContain("sk-", r.Body?.ToJsonString() ?? "");
    }
}
