using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.VercelAIGateway;
using Aspire.Hosting.VercelAIGateway.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>
/// The whole chain with no Vercel account: the AI platform in front of the Vercel AI Gateway emulator (the one
/// <c>AddVercelAIGateway(...).RunAsEmulator()</c> runs), both in-process on TestServers. Where the platform's own
/// Vercel tests check its provider against a hostile fake, this checks that the provider and the emulator agree:
/// the catalogue adopted at start with the emulator's prices and eligibility, the four surfaces, the shared key and
/// a pool of two, a caller's steering removed before the gateway (read from the emulator's own request log), the
/// free tier's limits relayed, and no <c>vck_</c> key in any answer or log line.
/// </summary>
[Collection(nameof(PlatformChainCollection))]
public sealed class PlatformChainTests : IAsyncLifetime
{
    // Made up, in the emulator's key shape; not real AI Gateway keys.
    private const string SharedKey = "vck_TangkraftChainShared00000000000000000000000000000";
    private const string PoolKey = "vck_TangkraftChainPoolB000000000000000000000000000000";
    private const string PlatformUrl = "http://localhost:7300";
    private const string Mikkel = "mikkel.lund@tangkraft.test";
    private const string Anders = "anders.berg@tangkraft.test";

    private WebApplication? _vercel;
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private VercelAIGatewayState Gateway => _vercel!.Services.GetRequiredService<VercelAIGatewayState>();

    private async Task StartGatewayAsync(VercelAIGatewayBehaviour behaviour)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var seed = new VercelAIGatewaySeed([new("tangkraft-shared", SharedKey), new("tangkraft-pool-b", PoolKey)], behaviour);
        builder.Configuration[VercelAIGatewayEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration[VercelAIGatewayEmulatorExtensions.DataDirKey] = "";
        builder.Services.AddVercelAIGatewayEmulator(builder.Configuration);
        _vercel = builder.Build();
        _vercel.MapVercelAIGatewayEmulator();
        await _vercel.StartAsync(Ct);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_vercel is not null) await _vercel.DisposeAsync();
    }

    private static string Seed(string settings) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["global"] },
          "upstreams": [
            { "id": "vercel", "kind": "openai-compatible", "baseUrl": "http://vercel-emulator.test/v1", "anthropicBaseUrl": "http://vercel-emulator.test",
              "apiKeyVariable": "VERCEL_KEY", "dataPlane": "full",
              "native": { "kind": "vercel", "settings": { {{settings}} } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "openai/gpt-5-mini" },
            { "id": "claude-paid", "family": "claude-haiku", "kinds": ["chat"], "protocols": ["openai.chat", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "anthropic/claude-haiku-5.5" },
            { "id": "embed", "family": "mistral-embed", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["global"], "upstream": "vercel", "deployment": "mistral/mistral-embed" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    private HttpClient Platform(string seed, Dictionary<string, string>? extra = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", Path.Combine(AppContext.BaseDirectory, "aip-chain-data", Guid.NewGuid().ToString("n")));
            b.UseSetting("VERCEL_KEY", SharedKey);
            foreach (var (k, v) in extra ?? []) b.UseSetting(k, v);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _vercel!.GetTestServer().CreateHandler()));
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

    // ---- the platform's protocol, as a developer reaches it ----

    private static async Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> SendAsync(
        HttpClient client, HttpMethod method, string url, string? bearer = null, object? body = null, Action<HttpRequestMessage>? tweak = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is JsonNode node) request.Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body);
        tweak?.Invoke(request);
        var response = await client.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        JsonNode? parsed = null;
        if (text.Length > 0 && text.TrimStart() is ['{' or '[', ..]) parsed = JsonNode.Parse(text);
        return (response.StatusCode, parsed, response);
    }

    private static async Task<(HttpStatusCode Status, JsonObject Body)> PostFormAsync(HttpClient client, string url, Dictionary<string, string> form)
    {
        using var response = await client.PostAsync(url, new FormUrlEncodedContent(form), Ct);
        return (response.StatusCode, (JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct)) as JsonObject)!);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Device flow with PKCE, approved through the demo hook.</summary>
    private static async Task<string> TokenAsync(HttpClient client, string username, string scope = "ai.develop")
    {
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var code = await PostFormAsync(client, "/idp/device/code", new()
        {
            ["client_id"] = "aip-cli", ["scope"] = scope, ["resource"] = PlatformUrl, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        });
        Assert.Equal(HttpStatusCode.OK, code.Status);
        var approve = await client.PostAsJsonAsync("/x/agentics/demo/device/approve", new { userCode = code.Body["user_code"]!.GetValue<string>(), username }, Ct);
        Assert.Equal(HttpStatusCode.NoContent, approve.StatusCode);
        var token = await PostFormAsync(client, "/idp/token", new()
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code", ["client_id"] = "aip-cli",
            ["device_code"] = code.Body["device_code"]!.GetValue<string>(), ["resource"] = PlatformUrl, ["code_verifier"] = verifier,
        });
        Assert.Equal(HttpStatusCode.OK, token.Status);
        return token.Body["access_token"]!.GetValue<string>();
    }

    /// <summary>Creates a project with an app and a dev registration on every model, and mints a developer key.</summary>
    private static async Task<string> RegisterAsync(HttpClient c)
    {
        var token = await TokenAsync(c, Mikkel);
        Assert.True((await SendAsync(c, HttpMethod.Post, "/api/v1/projects", token, new { id = "kundeservice", displayName = "kundeservice", tier = "experiment" })).Status
            is HttpStatusCode.Created or HttpStatusCode.Conflict);
        Assert.True((await SendAsync(c, HttpMethod.Put, "/api/v1/projects/kundeservice/apps/assistent", token, new { displayName = "assistent" })).Status
            is HttpStatusCode.Created or HttpStatusCode.OK);
        var grant = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/kundeservice/apps/assistent/stages/dev", token, new
        {
            roles = new object[] { new { name = "chat-fast" }, new { name = "claude-paid" }, new { name = "embed", kind = "embedding", protocols = new[] { "openai.embeddings" } } },
            dataBoundary = new[] { "global" },
        });
        Assert.Equal(HttpStatusCode.OK, grant.Status);
        Assert.Equal("active", grant.Body!["status"]!.GetValue<string>());
        var mint = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/kundeservice/apps/assistent/stages/dev/credentials", token, new { label = "chain" });
        Assert.Equal(HttpStatusCode.Created, mint.Status);
        return mint.Body!["key"]!.GetValue<string>();
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Chat(HttpClient c, string key, string model = "chat-fast", bool stream = false) =>
        SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key, stream
            ? new { model, stream = true, messages = new[] { new { role = "user", content = "Sig hej." } } }
            : new { model, messages = new[] { new { role = "user", content = "Sig hej." } } });

    private void AssertNoKeyLeaked()
    {
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
        {
            Assert.False(text.Contains("vck_", StringComparison.Ordinal), $"{what} carries something shaped like an AI Gateway key.");
            Assert.False(text.Contains("x-vercel", StringComparison.OrdinalIgnoreCase), $"{what} carries a gateway header.");
            Assert.False(text.Contains("gen_01", StringComparison.Ordinal), $"{what} carries the gateway's generation id.");
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, l => l.Contains("vck_", StringComparison.Ordinal));
    }

    // =========================================================================================

    [Fact]
    public async Task Shared_mode_adopts_the_catalogue_and_serves_the_four_surfaces_from_the_emulator()
    {
        await StartGatewayAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\""));
        var key = await RegisterAsync(c);

        var chat = await Chat(c, key);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());
        Assert.Equal("Emulated reply from openai/gpt-5-mini.", chat.Body["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key, stream: true)).Status);
        var responses = await SendAsync(c, HttpMethod.Post, "/openai/v1/responses", key, new { model = "chat-fast", input = "Sig hej." });
        Assert.Equal(HttpStatusCode.OK, responses.Status);
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "chat-fast", max_tokens = 64, messages = new[] { new { role = "user", content = "Hallo" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Equal("chat-fast", messages.Body!["model"]!.GetValue<string>());
        var embed = await SendAsync(c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "embed", input = "Tangkraft" });
        Assert.Equal((HttpStatusCode.OK, "embed"), (embed.Status, embed.Body!["model"]!.GetValue<string>()));

        // Every inference request reached the emulator with the shared key.
        var inference = Gateway.Requests.Where(r => r.Status == 200).ToList();
        Assert.True(inference.Count >= 5);
        Assert.All(inference, r => Assert.Equal("tangkraft-shared", r.KeyName));
        Assert.True(Gateway.TotalUsed > 0);

        // The catalogue was adopted at start: the emulator's prices, and its eligibility for this free-tier key.
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Equal("shared", report.Body!["mode"]!.GetValue<string>());
        var catalogue = report.Body["catalogue"]!.AsArray();
        var fast = catalogue.Single(m => m!["platformModel"]!.GetValue<string>() == "chat-fast")!;
        Assert.Equal((400000L, "0.00000025"), (fast["contextWindow"]!.GetValue<long>(), fast["pricingUsdPerToken"]!["input"]!.GetValue<string>()));
        Assert.Equal("eligible", fast["availability"]!["status"]!.GetValue<string>());
        var paid = catalogue.Single(m => m!["platformModel"]!.GetValue<string>() == "claude-paid")!;
        Assert.Equal("plan_restricted", paid["availability"]!["reason"]!.GetValue<string>());
        var credits = Assert.Single(report.Body["keys"]!.AsArray())!["credits"]!;
        Assert.True(decimal.Parse(credits["balanceUsd"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) < 5m);

        // A model the free tier does not cover is the gateway's refusal, relayed as not served.
        Assert.Equal(HttpStatusCode.BadGateway, (await Chat(c, key, "claude-paid")).Status);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_callers_steering_never_reaches_the_gateway_though_the_emulator_obeys_it_directly()
    {
        await StartGatewayAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\""));
        var key = await RegisterAsync(c);

        void Steer(HttpRequestMessage r)
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            r.Headers.TryAddWithoutValidation("ai-model-id", "openai/gpt-5-nano");
        }
        // Body steering is the platform's 400 naming the member: nothing reaches the gateway.
        var before = Gateway.Requests.Count;
        foreach (var (field, value) in new (string, JsonNode)[]
        {
            ("models", new JsonArray("mistral/mistral-small")),
            ("providerOptions", new JsonObject { ["gateway"] = new JsonObject { ["models"] = new JsonArray("mistral/mistral-small"), ["order"] = new JsonArray("mistral") } }),
        })
        {
            var refused = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, new JsonObject
            {
                ["model"] = "chat-fast",
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Sig hej." }),
                [field] = value,
            }, Steer);
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.StartsWith(field, refused.Body!["error"]!["param"]!.GetValue<string>());
        }
        Assert.Equal(before, Gateway.Requests.Count);
        // Header steering is removed: the model is the grant's.
        var steered = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, new JsonObject
        {
            ["model"] = "chat-fast",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Sig hej." }),
        }, Steer);
        Assert.Equal(HttpStatusCode.OK, steered.Status);
        Assert.Contains("openai/gpt-5-mini", steered.Body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());

        var seen = Gateway.Requests.Last();
        Assert.Equal(("openai/gpt-5-mini", null, "openai/gpt-5-mini"), (seen.BodyModel, seen.ModelHeader, seen.ServedModel));
        Assert.Empty(seen.FallbackModels);
        Assert.Null(seen.GatewayOptions);

        // The same steering sent straight to the emulator is obeyed: the platform, not the emulator, removed it.
        using var direct = _vercel!.GetTestClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"openai/gpt-5-mini","messages":[{"role":"user","content":"Sig hej."}]}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", SharedKey);
        request.Headers.TryAddWithoutValidation("ai-model-id", "openai/gpt-5-nano");
        var answer = JsonNode.Parse(await (await direct.SendAsync(request, Ct)).Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("openai/gpt-5-nano", answer["model"]!.GetValue<string>());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Attribution_reaches_the_emulator_as_the_registration_and_is_billed_the_write_cost()
    {
        await StartGatewayAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\", \"attribution\": \"true\""));
        var key = await RegisterAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", key,
            new { model = "chat-fast", messages = new[] { new { role = "user", content = "Sig hej." } } },
            r => r.Headers.TryAddWithoutValidation("ai-reporting-user", Mikkel))).Status);
        var seen = Gateway.Requests.Last();
        Assert.Equal("kundeservice/assistent/dev", seen.ReportingUser);
        Assert.DoesNotContain(Gateway.Requests, r => r.Headers.Values.Any(v => v.Contains("tangkraft.test", StringComparison.Ordinal)));
        Assert.Equal(0.000075m, Gateway.Generations.Last().Surcharge);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_pool_of_two_spreads_over_both_keys_and_moves_off_a_revoked_one()
    {
        await StartGatewayAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        var c = Platform(Seed("\"upstreamKeys\": \"pool\", \"poolKeyVariables\": \"VERCEL_KEY_2\""), new() { ["VERCEL_KEY_2"] = PoolKey });
        var key = await RegisterAsync(c);

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var served = Gateway.Keys.ToDictionary(k => k.Name, k => k.Requests);
        Assert.True(served["tangkraft-shared"] >= 1 && served["tangkraft-pool-b"] >= 1, "both pool keys served");

        Assert.True(Gateway.SetKey("tangkraft-pool-b", null, false, revoked: true, resetSpend: false));
        Gateway.ClearRequests();
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.Equal("tangkraft-shared", Gateway.Requests.Last().KeyName);

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal("pool", report.Body!["mode"]!.GetValue<string>());
        Assert.Equal(["pool-0", "pool-1"], report.Body["keys"]!.AsArray().Select(k => k!["key"]!.GetValue<string>()));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task The_free_tier_rate_limit_and_spent_credit_reach_the_caller_as_429_and_503()
    {
        await StartGatewayAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 2));
        var c = Platform(Seed("\"upstreamKeys\": \"shared\""));
        var key = await RegisterAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Chat(c, key)).Status);
        var limited = await Chat(c, key);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.Status);
        Assert.True(limited.Response.Headers.RetryAfter is not null, "the gateway's Retry-After is relayed");

        Gateway.SetAccount(balance: 0m, freeTier: null, spendReport: null, requestsPerMinute: 0);
        var broke = await SendAsync(c, HttpMethod.Post, "/openai/v1/embeddings", key, new { model = "embed", input = "Tangkraft" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, broke.Status);
        AssertNoKeyLeaked();
    }

    // ---- recording ----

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
                lock (lines) lines.Add($"{level} {category}: {format(state, e)} {structured} {e}");
            }
        }
    }
}

[CollectionDefinition(nameof(PlatformChainCollection), DisableParallelization = true)]
public sealed class PlatformChainCollection;
