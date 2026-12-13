using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Aspire.Hosting.Hetzner;
using Aspire.Hosting.Hetzner.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The whole chain with no Hetzner account: the platform in front of the real Hetzner emulator (the one
/// <c>AddHetzner(...).RunAsEmulator()</c> runs), both in-process, in each key mode. Where <see cref="HetznerProviderTests"/>
/// checks the provider against a hostile fake, this checks that the provider and the emulator agree: minting,
/// listing by label, deleting, chat on both surfaces, suspend and resume, revoke, and no <c>hit_</c> key in any answer
/// or log line. Token state is read from the emulator's management API, as a Hetzner customer would.
/// </summary>
[Collection(nameof(HetznerCollection))]
public sealed class HetznerEmulatorChainTests : IAsyncLifetime
{
    // Made up, in the emulator's key shape; not a real Hetzner key.
    private const string SeededKey = "hit_TangkraftChainSeeded000000000000000000000000000";
    private const string ApiToken = "test-api-token-tangkraft-chain-00000000000000000000000000000000";
    private const string Instance = "aip-chain";

    private WebApplication? _hetzner;
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];
    private readonly TimeSpan _backoff = NativeKeys.UnavailableBackoff;
    private readonly TimeSpan _maintainBackoff = HetznerProvider.MaintainBackoff;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var seed = new HetznerSeed([new HetznerTokenSeed("tangkraft-operator", SeededKey)], [ApiToken], new HetznerBehaviour());
        builder.Configuration[HetznerEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration["HETZNER_DATA_DIR"] = "";
        builder.Services.AddHetznerEmulator(builder.Configuration);
        _hetzner = builder.Build();
        _hetzner.MapHetznerEmulator();
        await _hetzner.StartAsync(Ct);
        NativeKeys.UnavailableBackoff = TimeSpan.Zero;
        HetznerProvider.MaintainBackoff = TimeSpan.Zero;
    }

    public async ValueTask DisposeAsync()
    {
        NativeKeys.UnavailableBackoff = _backoff;
        HetznerProvider.MaintainBackoff = _maintainBackoff;
        foreach (var p in _platforms) p.Dispose();
        if (_hetzner is not null) await _hetzner.DisposeAsync();
    }

    private static string Seed(string mode, string settings = "") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": { "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 5000000 } },
          "upstreams": [
            { "id": "hetzner", "kind": "openai-compatible", "baseUrl": "http://hetzner-emulator.test/v1", "anthropicBaseUrl": "http://hetzner-emulator.test",
              "apiKeyVariable": "HETZNER_KEY",
              "native": { "kind": "hetzner", "adminUrl": "http://hetzner-emulator.test/v1", "adminKeyVariable": "HETZNER_API_TOKEN",
                "settings": { "upstreamKeys": "{{mode}}", "instance": "{{Instance}}", "labels": "purpose=aipp-chain", "graceSeconds": "0"{{settings}} } } }
          ],
          "models": [
            { "id": "chat-eu", "family": "glm-5.3-flash", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["EU"], "upstream": "hetzner", "deployment": "zai-org/GLM-5.3-Flash" },
            { "id": "embed-eu", "family": "bge-m3", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["EU"], "upstream": "hetzner", "deployment": "BAAI/bge-m3" }
          ],
          "tierDefaults": { "chat": "chat-eu" },
          "projectPolicy": { "dataBoundary": ["EU"] },
          "mirrorIntervalSeconds": 3600
        }
        """;

    private HttpClient Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("HETZNER_KEY", SeededKey);
            b.UseSetting("HETZNER_API_TOKEN", ApiToken);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _hetzner!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
            });
        });
        _platforms.Add(factory);
        return factory.CreateDefaultClient(new Recorder(_seen));
    }

    /// <summary>The emulator's token list through its management API: what the Hetzner Console would show.</summary>
    private async Task<List<JsonNode>> TokensAsync()
    {
        using var client = _hetzner!.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/inference_tokens?per_page=50");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiToken);
        using var response = await client.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!["inference_tokens"]!.AsArray().Select(t => t!).ToList();
    }

    private async Task<List<JsonNode>> OursAsync() =>
        (await TokensAsync()).Where(t => t["labels"]?["aip-platform"]?.GetValue<string>() == Instance).ToList();

    /// <summary>EUR spent this month per token id, from the emulator's own ledger.</summary>
    private async Task<Dictionary<long, decimal>> SpentAsync()
    {
        using var client = _hetzner!.GetTestClient();
        var tokens = JsonNode.Parse(await client.GetStringAsync("/_emulator/tokens", Ct))!.AsArray();
        return tokens.ToDictionary(t => t!["id"]!.GetValue<long>(), t => decimal.Parse(t!["monthCost"]!.ToString(), CultureInfo.InvariantCulture));
    }

    private static long Id(JsonNode token) => token["id"]!.GetValue<long>();

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Chat(HttpClient c, string key) =>
        SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key, new { model = "chat", messages = new[] { new { role = "user", content = "Sig hej." } } });

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Messages(HttpClient c, string key) =>
        SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "chat-eu", max_tokens = 256, messages = new[] { new { role = "user", content = "Hallo" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });

    private static readonly object Roles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "chat-eu" }, new { name = "embed-eu", kind = "embedding", protocols = new[] { "openai.embeddings" } } },
        dataBoundary = new[] { "EU" },
    };

    /// <summary>Sign in, register, mint; then chat on Chat Completions and Messages and embed, all answered by the emulator.</summary>
    private async Task<(string Token, string Key, string CredentialId)> MintAndChatAsync(HttpClient c)
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, "hz", "app", Roles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        Assert.StartsWith("aip_", key);

        var chat = await Chat(c, key);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(chat.Body["choices"]![0]!["message"]!["content"]?.GetValue<string>()));
        Assert.Equal("EU", chat.Response.Headers.GetValues("ai-platform-geography").Single());

        var messages = await Messages(c, key);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Contains(messages.Body!["content"]!.AsArray(), b => b!["type"]!.GetValue<string>() == "text");

        var embed = await SendAsync(c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "embed-eu", input = "Tangkraft" });
        Assert.Equal((HttpStatusCode.OK, "embed-eu"), (embed.Status, embed.Body!["model"]!.GetValue<string>()));
        return (token, key, id);
    }

    private async Task SuspendResumeAsync(HttpClient c, string key)
    {
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/suspend", admin, new { reason = "chain test" })).Status);
        var suspended = await Chat(c, key);
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (suspended.Status, suspended.Body!["error"]!["code"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", admin, new { })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
    }

    private static async Task RevokeAsync(HttpClient c, string token, string credentialId, string key)
    {
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{credentialId}", token)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Chat(c, key)).Status);
    }

    [Fact]
    public async Task Shared_mode_spends_the_seeded_token_and_mints_nothing()
    {
        var c = Platform(Seed("shared"));
        var seeded = Id(Assert.Single(await TokensAsync()));
        var (token, key, id) = await MintAndChatAsync(c);
        Assert.True((await SpentAsync())[seeded] > 0m, "the seeded token carried the calls");

        await SuspendResumeAsync(c, key);
        await RevokeAsync(c, token, id, key);
        Assert.Equal([seeded], (await TokensAsync()).Select(Id));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Pool_mode_mints_two_labelled_tokens_spreads_over_them_and_keeps_them_through_suspend_and_revoke()
    {
        var c = Platform(Seed("pool", ", \"poolSize\": \"2\", \"costCap\": \"1.00\""));
        var seeded = Id(Assert.Single(await TokensAsync()));
        var (token, key, id) = await MintAndChatAsync(c);
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);

        var pool = await OursAsync();
        Assert.Equal(2, pool.Count);
        Assert.All(pool, t =>
        {
            Assert.Equal(("pool", "hetzner", "aipp-chain"), (t["labels"]!["aip-mode"]!.GetValue<string>(), t["labels"]!["aip-upstream"]!.GetValue<string>(), t["labels"]!["purpose"]!.GetValue<string>()));
            Assert.Equal(1.00m, decimal.Parse(t["cost_cap"]!["net"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        });
        var spent = await SpentAsync();
        Assert.All(pool, t => Assert.True(spent[Id(t)] > 0m, $"pool token {Id(t)} carried no call"));
        Assert.Equal(0m, spent[seeded]);   // the operator's token is not used in pool mode

        await SuspendResumeAsync(c, key);
        await RevokeAsync(c, token, id, key);
        Assert.Equal(pool.Select(Id).Order(), (await OursAsync()).Select(Id).Order());
        Assert.Contains(seeded, (await TokensAsync()).Select(Id));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Per_registration_mode_mints_one_token_deletes_it_on_suspend_mints_anew_on_resume_and_deletes_it_on_revoke()
    {
        var c = Platform(Seed("registration", ", \"eurPerMillionTokens\": \"0.40\""));
        var seeded = Id(Assert.Single(await TokensAsync()));
        var (token, key, id) = await MintAndChatAsync(c);
        var first = Assert.Single(await OursAsync());
        Assert.Equal("registration", first["labels"]!["aip-mode"]!.GetValue<string>());
        // The cap follows the registration's month: 5,000,000 tokens × 0.40 EUR per million = 2.00 EUR.
        Assert.Equal(2.00m, decimal.Parse(first["cost_cap"]!["net"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        Assert.True((await SpentAsync())[Id(first)] > 0m);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/suspend", admin, new { reason = "chain test" })).Status);
        Assert.Empty(await OursAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await Chat(c, key)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", admin, new { })).Status);
        var second = Assert.Single(await OursAsync());
        Assert.NotEqual(Id(first), Id(second));
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.True((await SpentAsync())[Id(second)] > 0m);

        await RevokeAsync(c, token, id, key);
        Assert.Empty(await OursAsync());
        Assert.Equal([seeded], (await TokensAsync()).Select(Id));
        AssertNoKeyLeaked();
    }

    /// <summary>No Hetzner key, seeded or minted, in any answer or log line: every one starts <c>hit_</c>.</summary>
    private void AssertNoKeyLeaked()
    {
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
        {
            Assert.False(text.Contains("hit_", StringComparison.Ordinal), $"{what} carries a Hetzner key.");
            Assert.False(text.Contains(ApiToken, StringComparison.Ordinal), $"{what} carries the Hetzner API token.");
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.NotEmpty(logs);
        foreach (var line in logs)
        {
            Assert.False(line.Contains("hit_", StringComparison.Ordinal), $"A log line carries a Hetzner key: {line[..Math.Min(80, line.Length)]}");
            Assert.False(line.Contains(ApiToken, StringComparison.Ordinal), "A log line carries the Hetzner API token.");
        }
    }

    private sealed class Recorder(List<(string, string)> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var headers = string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
            lock (seen) seen.Add(($"{request.Method} {request.RequestUri?.PathAndQuery} → {(int)response.StatusCode}", headers + "\n\n" + text));
            return response;
        }
    }

    private sealed class LogCapture(List<string> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string category) => new Logger(lines, category);
        public void Dispose() { }
        private sealed class Logger(List<string> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? e, Func<TState, Exception?, string> format)
            {
                var structured = state is IEnumerable<KeyValuePair<string, object?>> pairs ? string.Join(" ", pairs.Select(p => $"{p.Key}={p.Value}")) : "";
                lock (lines) lines.Add($"{category}: {format(state, e)} {structured} {e}");
            }
        }
    }
}
