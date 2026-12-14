using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using AIPlatform.FakeVendors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Hetzner as an upstream, with the three ways of making upstream keys (shared, pool, one per registration), against
/// <c>FakeHetznerApp</c> in-process. The fake is hostile: it puts the key's prefix in a header of every answer and
/// the key itself in every error body, so the leak checks below would catch a platform that relays them.
/// </summary>
[Collection(nameof(HetznerCollection))]
public sealed class HetznerProviderTests : IAsyncLifetime
{
    private const string Shared = "hit_shared000operator0token0not0real000000000000000";
    private const string Instance = "aip-test";

    private WebApplication? _hetzner;
    private readonly FakeHetznerState _hz = new();
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private FakeHetznerToken _operatorToken = null!;
    private FakeHetznerToken _foreign = null!;
    private readonly TimeSpan _backoff = NativeKeys.UnavailableBackoff;
    private readonly TimeSpan _maintainBackoff = HetznerProvider.MaintainBackoff;
    private readonly List<string> _logs = [];

    private static string Seed(string mode, string settings = "", string tiers = "") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": {
            "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 5000000 },
            "standard":   { "tokensPerMinute": 200000, "tokensPerMonth": 100000000 }{{tiers}}
          },
          "upstreams": [
            { "id": "hetzner", "kind": "openai-compatible", "baseUrl": "http://inference.hetzner.test/v1", "anthropicBaseUrl": "http://inference.hetzner.test",
              "apiKeyVariable": "HETZNER_KEY",
              "native": { "kind": "hetzner", "adminUrl": "http://api.hetzner.test/v1", "adminKeyVariable": "HETZNER_API_TOKEN",
                "settings": { "upstreamKeys": "{{mode}}", "instance": "{{Instance}}", "labels": "purpose=aipp-test", "graceSeconds": "0"{{settings}} } } }
          ],
          "models": [
            { "id": "chat-eu", "family": "glm-5.3-flash", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["EU"], "upstream": "hetzner", "deployment": "zai-org/GLM-5.3-Flash" },
            { "id": "chat-de", "family": "kolibri-1", "kinds": ["chat"], "protocols": ["openai.chat", "anthropic.messages"], "geography": ["EU"], "upstream": "hetzner", "deployment": "Aleph-Alpha/Kolibri-1" },
            { "id": "embed-eu", "family": "bge-m3", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["EU"], "upstream": "hetzner", "deployment": "BAAI/bge-m3" },
            { "id": "chat-gone", "family": "gone", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["EU"], "upstream": "hetzner", "deployment": "vendor/not-served" }
          ],
          "tierDefaults": { "chat": "chat-eu" },
          "projectPolicy": { "dataBoundary": ["EU"] },
          "mirrorIntervalSeconds": 3600
        }
        """;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _hetzner = builder.Build();
        FakeHetznerApp.Map(_hetzner, _hz);
        await _hetzner.StartAsync();
        // The operator's own token (shared mode), and one nobody but its owner may touch: no labels at all.
        _operatorToken = _hz.Tokens.GetOrAdd(1, _ => new FakeHetznerToken { Id = 1, Name = "inference-token-1", Key = Shared });
        _foreign = _hz.Add("someone-elses-token", new() { ["team"] = "data" });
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

    /// <summary>Records every answer the platform gives, body and headers, for the leak scan.</summary>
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

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed, string? dataDir = null, string? sharedKey = Shared, bool apiToken = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", dataDir ?? NewDataDir());
            if (sharedKey is not null) b.UseSetting("HETZNER_KEY", sharedKey);
            b.UseSetting("HETZNER_API_TOKEN", apiToken ? FakeHetznerState.AdminToken : "");
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _hetzner!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                // Every line any part of the platform logs, the HTTP clients included, for the leak scan.
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
                if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole();
            });
        });
        _platforms.Add(factory);
        var client = factory.CreateDefaultClient(new Recorder(_seen));
        return (factory, client);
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

    private static readonly object AllRoles = new
    {
        roles = new object[]
        {
            new { name = "chat" }, new { name = "chat-de" }, new { name = "chat-gone" },
            new { name = "embed-eu", kind = "embedding", protocols = new[] { "openai.embeddings" } },
        },
        dataBoundary = new[] { "EU" },
    };

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAllAsync(HttpClient c, string project = "hz", string app = "app", string tier = "experiment")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, project, app, AllRoles, tier);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body, bool anthropicStyle = false) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            if (anthropicStyle) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
            else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    private static object Chat(string model, string text = "Sig hej.", bool stream = false) =>
        stream ? new { model, stream = true, messages = new[] { new { role = "user", content = text } } } : new { model, messages = new[] { new { role = "user", content = text } } };

    private string PresentedUpstream => _hz.Last!.Headers["authorization"]["Bearer ".Length..];

    private IEnumerable<FakeHetznerToken> Ours => _hz.Tokens.Values.Where(t => t.Labels.GetValueOrDefault("aip-platform") == Instance);

    /// <summary>No key value or key prefix of any token the fake ever held, in anything the platform answered.</summary>
    private void AssertNoKeyLeaked(IEnumerable<string>? extraKeys = null)
    {
        var secrets = _hz.Tokens.Values.SelectMany(t => new[] { t.Key, t.Prefix }).Concat(_retiredKeys).Concat(extraKeys ?? []).Append(Shared).Append(Shared[..12]).Distinct().ToList();
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
            foreach (var secret in secrets)
                Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{what} carries a Hetzner key or key prefix.");
        Assert.DoesNotContain(_seen, s => s.Text.Contains("hit_", StringComparison.Ordinal));
        // Logs too (the hard rule names them): ids and names only, never a key or its prefix.
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        foreach (var line in logs)
            foreach (var secret in secrets)
                Assert.False(line.Contains(secret, StringComparison.Ordinal), $"A log line carries a Hetzner key or key prefix: {line[..Math.Min(80, line.Length)]}");
    }

    private readonly List<string> _retiredKeys = [];
    private void Remember() { foreach (var t in _hz.Tokens.Values) { _retiredKeys.Add(t.Key); _retiredKeys.Add(t.Prefix); } }

    // =========================================================================================
    // shared (mode A)
    // =========================================================================================

    [Fact]
    public async Task Shared_mode_presents_the_operators_token_as_bearer_only_and_mints_nothing()
    {
        var (_, c) = Platform(Seed("shared"), apiToken: false);
        var (_, key, _) = await RegisterAllAsync(c);

        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal(Shared, PresentedUpstream);
        Assert.Equal("zai-org/GLM-5.3-Flash", JsonNode.Parse(_hz.Last!.Body)!["model"]!.GetValue<string>());
        // §9.4: the caller's alias comes back, not the provider's full id; §9.8: nothing names the serving stack.
        Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("x-llm-d-", StringComparison.OrdinalIgnoreCase));
        Assert.False(chat.Response.Headers.Contains("x-hetzner-token"));
        Assert.Equal("EU", chat.Response.Headers.GetValues("ai-platform-geography").Single());

        // Messages: Bearer only — Hetzner refuses x-api-key — even when the caller used x-api-key.
        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-de", max_tokens = 64, messages = new[] { new { role = "user", content = "Hallo" } } }, anthropicStyle: true);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.False(_hz.Last!.Headers.ContainsKey("x-api-key"));
        Assert.Equal(Shared, PresentedUpstream);
        Assert.Equal("chat-de", messages.Body!["model"]!.GetValue<string>());
        Assert.Equal("thinking", messages.Body["content"]![0]!["type"]!.GetValue<string>());

        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat", input = "Hej" });
        Assert.Equal((HttpStatusCode.OK, "chat"), (responses.Status, responses.Body!["model"]!.GetValue<string>()));

        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed-eu", input = "Hej" });
        Assert.Equal(HttpStatusCode.OK, embeddings.Status);
        Assert.Equal("embed-eu", embeddings.Body!["model"]!.GetValue<string>());

        Assert.Empty(_hz.AdminCalls);   // no API token needed, nothing minted
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task An_embeddings_call_is_metered()
    {
        var (_, c) = Platform(Seed("shared"));
        var (token, key, _) = await RegisterAllAsync(c);
        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed-eu", input = "one two three four" });
        Assert.Equal(HttpStatusCode.OK, embeddings.Status);
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=hz", token);
        Assert.Equal(HttpStatusCode.OK, usage.Status);
        Assert.True(usage.Body!["rows"]!.AsArray().Sum(r => r!["inputTokens"]?.GetValue<long>() ?? 0) > 0, usage.Body.ToJsonString());
    }

    [Fact]
    public async Task A_streamed_chat_echoes_the_alias_in_every_chunk()
    {
        var (_, c) = Platform(Seed("shared"));
        var (_, key, _) = await RegisterAllAsync(c);
        var stream = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, Chat("chat", stream: true),
            r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        var text = await stream.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("\"model\":\"chat\"", text);
        Assert.DoesNotContain("GLM", text);
        Assert.DoesNotContain("\"usage\"", text);   // the platform asked for usage, the caller did not
    }

    [Fact]
    public void Any_token_shaped_text_is_scrubbed_not_only_the_presented_one()
    {
        Assert.Equal("a [redacted] b", HetznerProvider.Scrub("a hit_" + new string('x', 48) + " b"));
        Assert.Equal("white_hit_ and hit_short", HetznerProvider.Scrub("white_hit_ and hit_short"));
        Assert.Equal("nothing here", HetznerProvider.Scrub("nothing here"));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_caller_cannot_name_another_model_by_header_and_hetzner_gets_the_granted_one(string dataPlane)
    {
        var seed = Seed("shared");
        if (dataPlane == "passthrough") seed = seed.Replace("\"apiKeyVariable\": \"HETZNER_KEY\",", "\"apiKeyVariable\": \"HETZNER_KEY\", \"dataPlane\": \"passthrough\",");
        var (_, c) = Platform(seed);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await SteeringChatAsync(c, key, "chat")).Status);
        // The header never leaves the platform; the model is the grant's. The fallback members reach Hetzner as they
        // came (passthrough cannot edit the body): it serves the one model a request names and routes on nothing else.
        Assert.False(_hz.Last!.Headers.ContainsKey("ai-model-id"));
        Assert.Equal("zai-org/GLM-5.3-Flash", JsonNode.Parse(_hz.Last.Body)!["model"]!.GetValue<string>());
    }

    // ---- compliance-affecting members: the protocol baseline on an upstream with no rules of its own ----

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_protocol_baseline_holds_on_hetzner_and_an_operator_rule_reaches_only_its_protocol(string dataPlane)
    {
        var seed = Seed("shared").Replace("\"apiKeyVariable\": \"HETZNER_KEY\",",
            "\"apiKeyVariable\": \"HETZNER_KEY\", \"dataPlane\": \"" + dataPlane + "\", \"requestFields\": { \"service_tier\": { \"action\": \"allow\", \"values\": [\"auto\", \"flex\"], \"protocols\": [\"openai.chat\"] } },");
        var (_, c) = Platform(seed);
        var (_, key, _) = await RegisterAllAsync(c);
        int Inferences() => _hz.Seen.Count(s => s.Path is "/v1/responses" or "/v1/chat/completions" or "/v1/messages");
        JsonObject LastSent() => (JsonObject)JsonNode.Parse(_hz.Seen.Last(s => s.Path is "/v1/responses" or "/v1/chat/completions" or "/v1/messages").Body)!;
        Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(string path, JsonObject body) =>
            SendAsync(c, HttpMethod.Post, path, null, body, r =>
            {
                if (path.StartsWith("/anthropic")) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
                else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            });
        JsonArray Hej() => new(new JsonObject { ["role"] = "user", ["content"] = "Hej" });

        Assert.Equal(HttpStatusCode.OK, (await Post("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej" })).Status);
        Assert.False(LastSent()["store"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Post("/openai/v1/chat/completions", new JsonObject { ["model"] = "chat", ["service_tier"] = "flex", ["messages"] = Hej() })).Status);
        Assert.Equal("flex", LastSent()["service_tier"]!.GetValue<string>());
        // The operator's rule is for chat only: Messages keeps its own baseline.
        Assert.Equal(HttpStatusCode.OK, (await Post("/anthropic/v1/messages", new JsonObject { ["model"] = "chat", ["max_tokens"] = 16, ["service_tier"] = "standard_only", ["messages"] = Hej() })).Status);

        var before = Inferences();
        foreach (var (path, body, field) in new (string, JsonObject, string)[]
        {
            ("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej", ["background"] = true }, "background"),
            ("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej", ["service_tier"] = "flex" }, "service_tier"),
            ("/anthropic/v1/messages", new JsonObject { ["model"] = "chat", ["max_tokens"] = 16, ["speed"] = "fast", ["messages"] = Hej() }, "speed"),
            ("/anthropic/v1/messages", new JsonObject { ["model"] = "chat", ["max_tokens"] = 16, ["inference_geo"] = "global", ["messages"] = Hej() }, "inference_geo"),
        })
        {
            var answer = await Post(path, body);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Contains(field + ":", answer.Body!.ToJsonString());
        }
        Assert.Equal(before, Inferences());
    }

    [Fact]
    public async Task Errors_map_to_spec_errors_and_never_to_invalid_credential()
    {
        var (_, c) = Platform(Seed("shared"));
        var (_, key, _) = await RegisterAllAsync(c);

        // Not granted: the platform's own gate answers before the upstream is asked.
        var calls = _hz.Seen.Count;
        var notGranted = await Post(c, key, "/openai/v1/chat/completions", Chat("zai-org/GLM-5.3"));
        Assert.Equal((HttpStatusCode.Forbidden, "model_not_allowed"), (notGranted.Status, notGranted.Body!["error"]!["code"]!.GetValue<string>()));
        Assert.Equal(calls, _hz.Seen.Count);

        // Granted, but the deployment is not served: Hetzner says 401. The caller's key was fine: 502, not 401.
        var gone = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-gone"));
        Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
        Assert.Equal("model_unavailable", (string?)gone.Body!["error"]!["code"]);

        // Rate limit: the upstream throttles the platform, 429 upstream_rate_limited with its Retry-After (spec §9.7).
        var rate = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:429]]"));
        Assert.Equal((HttpStatusCode)429, rate.Status);
        Assert.Equal("rate_limit_error", rate.Body!["error"]!["type"]!.GetValue<string>());
        Assert.Equal("upstream_rate_limited", (string?)rate.Body["error"]!["code"]);
        Assert.False(rate.Response.Headers.Contains("ai-platform-limit"));
        Assert.Equal("7", rate.Response.Headers.GetValues("Retry-After").Single());

        // Cost cap of the operator's shared token: no registration's limit (spec §9.7 limits are per registration),
        // so 503 with Retry-After and no protocol limit named, on both surfaces. (Registration mode: see below.)
        var cap = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:cap]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cap.Status);
        Assert.Equal("upstream_budget_exhausted", (string?)cap.Body!["error"]!["code"]);
        Assert.Equal("server_error", (string?)cap.Body["error"]!["type"]);
        Assert.False(cap.Response.Headers.Contains("ai-platform-limit"));
        Assert.InRange(int.Parse(cap.Response.Headers.GetValues("Retry-After").Single(), CultureInfo.InvariantCulture), 1, 31 * 86400);
        var capMessages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-de", max_tokens = 8, messages = new[] { new { role = "user", content = "x" } } }, anthropicStyle: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, capMessages.Status);
        Assert.DoesNotContain("token_limit_exceeded", capMessages.Body!["error"]!["message"]!.GetValue<string>());
        Assert.StartsWith("upstream_budget_exhausted:", capMessages.Body["error"]!["message"]!.GetValue<string>());
        Assert.Equal("overloaded_error", capMessages.Body["error"]!["type"]!.GetValue<string>());
        _operatorToken.Capped = false;

        // Any other error is relayed, scrubbed: the fake repeats the key in it.
        var boom = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:500]]"));
        Assert.Equal(HttpStatusCode.InternalServerError, boom.Status);
        Assert.Contains("[redacted]", boom.Body!["error"]!["message"]!.GetValue<string>());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Passthrough_maps_the_same_errors_and_scrubs_the_same_way()
    {
        var seed = Seed("shared").Replace("\"apiKeyVariable\": \"HETZNER_KEY\",", "\"apiKeyVariable\": \"HETZNER_KEY\", \"dataPlane\": \"passthrough\",");
        var (_, c) = Platform(seed);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var cap = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:cap]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, cap.Status);
        Assert.False(cap.Response.Headers.Contains("ai-platform-limit"));
        _operatorToken.Capped = false;
        var boom = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:500]]"));
        Assert.Equal(HttpStatusCode.InternalServerError, boom.Status);
        var gone = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-gone"));
        Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // pool
    // =========================================================================================

    [Fact]
    public async Task Pool_mints_its_tokens_with_its_labels_and_spreads_requests_over_them()
    {
        var (factory, c) = Platform(Seed("pool", ", \"poolSize\": \"2\", \"costCap\": \"1.00\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        var used = new HashSet<string>();
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
            used.Add(PresentedUpstream);
        }
        var pool = Ours.ToList();
        Assert.Equal(2, pool.Count);
        Assert.Equal(pool.Select(t => t.Key).Order(), used.Order());
        Assert.All(pool, t =>
        {
            Assert.Equal("1.00", t.CostCap);
            Assert.Equal(("aipp-test", "hetzner", "pool"), (t.Labels["purpose"], t.Labels["aip-upstream"], t.Labels["aip-mode"]));
        });
        // Listing is by this platform's labels; the operator's token and the foreign one are untouched.
        Assert.All(_hz.Selectors, s => Assert.Equal($"aip-platform={Instance},aip-upstream=hetzner", s));
        Assert.Same(_operatorToken, _hz.Tokens[1]);
        Assert.True(_hz.Tokens.ContainsKey(_foreign.Id));
        // Kept in the platform's state (the key is shown once), never in an answer.
        Assert.Equal(2, factory.Services.GetRequiredService<PlatformStore>().Doc.NativePools!["hetzner"].Count);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Rotation_on_demand_switches_to_new_tokens_without_a_failed_request_and_deletes_the_old_ones()
    {
        var (factory, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var before = Ours.Select(t => t.Id).ToHashSet();
        Remember();

        // Requests keep flowing while the pool rotates.
        using var cts = new CancellationTokenSource();
        var failures = 0;
        var traffic = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
                if ((await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status != HttpStatusCode.OK) Interlocked.Increment(ref failures);
        });
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var mikkel = await TokenAsync(c, Mikkel);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/hetzner/rotate", mikkel)).Status);
        var rotated = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/hetzner/rotate", admin);
        Assert.Equal(HttpStatusCode.OK, rotated.Status);
        Assert.Equal(2, rotated.Body!["rotated"]!.GetValue<int>());
        // grace 0: the next pass deletes the old ones.
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        await Task.Delay(100, Ct);
        cts.Cancel();
        await traffic;

        Assert.Equal(0, failures);
        var after = Ours.Select(t => t.Id).ToHashSet();
        Assert.Equal(2, after.Count);
        Assert.Empty(after.Intersect(before));
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Contains(PresentedUpstream, Ours.Select(t => t.Key));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Scheduled_rotation_replaces_a_token_older_than_rotateMinutes()
    {
        var (factory, c) = Platform(Seed("pool", ", \"poolSize\": \"1\", \"rotateMinutes\": \"60\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var store = factory.Services.GetRequiredService<PlatformStore>();
        var first = Assert.Single(store.Doc.NativePools!["hetzner"]);
        lock (store.Gate) first.CreatedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var native = factory.Services.GetRequiredService<NativeKeys>();
        await native.SyncAsync(Ct);   // mint the new one, retire the old (grace 0)
        await native.SyncAsync(Ct);   // delete the retired one
        var now = Assert.Single(Ours);
        Assert.NotEqual(first.Id, now.Id.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(now.Key, PresentedUpstream);
    }

    [Fact]
    public async Task Restart_adopts_its_own_tokens_deletes_its_own_lost_ones_and_never_touches_others()
    {
        var dir = NewDataDir();
        var (first, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), dir, sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var kept = Ours.Select(t => t.Id).ToHashSet();
        first.Dispose();

        // A token with this platform's labels whose key the platform never saw (a crash between mint and save),
        // one of another platform instance, and one that merely looks similar.
        var lost = _hz.Add("lost", new() { ["aip-platform"] = Instance, ["aip-upstream"] = "hetzner", ["aip-mode"] = "pool" });
        var otherInstance = _hz.Add("other", new() { ["aip-platform"] = "aip-elsewhere", ["aip-upstream"] = "hetzner", ["aip-mode"] = "pool" });
        var lookalike = _hz.Add("lookalike", new() { ["aip-platform"] = Instance, ["aip-upstream"] = "hetzner" });

        var (_, c2) = Platform(Seed("pool", ", \"poolSize\": \"2\""), dir, sharedKey: null);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Contains(PresentedUpstream, _hz.Tokens.Values.Where(t => kept.Contains(t.Id)).Select(t => t.Key));
        Assert.False(_hz.Tokens.ContainsKey(lost.Id));
        Assert.True(_hz.Tokens.ContainsKey(otherInstance.Id));
        Assert.True(_hz.Tokens.ContainsKey(lookalike.Id));
        Assert.True(_hz.Tokens.ContainsKey(_foreign.Id));
        Assert.Same(_operatorToken, _hz.Tokens[1]);
        Assert.Equal(kept, Ours.Where(t => t.Labels.ContainsKey("aip-mode")).Select(t => t.Id).ToHashSet());
        Assert.DoesNotContain(_hz.AdminCalls, call => call.EndsWith($"/{_foreign.Id}") || call.EndsWith("/1") || call.EndsWith($"/{otherInstance.Id}") || call.EndsWith($"/{lookalike.Id}"));
    }

    [Fact]
    public async Task A_capped_pool_token_is_skipped_and_when_all_are_capped_the_caller_gets_503()
    {
        var (_, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var pool = Ours.ToList();
        pool[0].Capped = true;
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
            Assert.Equal(pool[1].Key, PresentedUpstream);
        }
        pool[1].Capped = true;
        // The pool's caps are the operator's, no registration's: 503, no protocol limit named.
        var capped = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, capped.Status);
        Assert.False(capped.Response.Headers.Contains("ai-platform-limit"));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_pool_token_deleted_behind_the_platforms_back_is_replaced_and_the_request_still_succeeds()
    {
        var (_, c) = Platform(Seed("pool", ", \"poolSize\": \"1\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var gone = Assert.Single(Ours);
        Remember();
        _hz.Tokens.TryRemove(gone.Id, out _);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.NotEqual(gone.Id, Assert.Single(Ours).Id);
        // An unknown model also answers 401, but the token exists: nothing is replaced for that.
        var count = _hz.AdminCalls.Count(a => a.StartsWith("POST"));
        Assert.Equal(HttpStatusCode.BadGateway, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-gone"))).Status);
        Assert.Equal(count, _hz.AdminCalls.Count(a => a.StartsWith("POST")));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_pool_that_cannot_mint_because_of_the_account_limit_refuses_with_a_502_not_a_500()
    {
        _hz.MaxTokens = _hz.Tokens.Count;   // full
        var (_, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        var refused = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.Contains("no key available", refused.Body!["error"]!["message"]!.GetValue<string>());
        _hz.MaxTokens = 20;
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        AssertNoKeyLeaked();
    }

    // =========================================================================================
    // one token per registration (1:1, mode B)
    // =========================================================================================

    private const string PerRegistration = ", \"eurPerMillionTokens\": \"0.40\"";

    [Fact]
    public async Task Each_registration_gets_one_token_its_credentials_share_with_a_cap_from_its_monthly_limit()
    {
        var (factory, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (token, key, id) = await RegisterAllAsync(c);
        var mine = Assert.Single(Ours);
        // 5,000,000 tokens a month × 0.40 EUR per million = 2.00 EUR.
        Assert.Equal("2.00", mine.CostCap);
        Assert.Equal(("registration", "hz.app.dev", "aipp-test"), (mine.Labels["aip-mode"], mine.Labels["aip-registration"], mine.Labels["purpose"]));
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(mine.Key, PresentedUpstream);

        // A second credential of the same registration: the same token.
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/credentials", token, new { label = "second" });
        Assert.Equal(HttpStatusCode.Created, second.Status);
        Assert.Single(Ours);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, second.Body!["key"]!.GetValue<string>(), "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(mine.Key, PresentedUpstream);

        // Another registration (in a project on a bigger tier): another token: a bigger cap (100M × 0.40 = 40.00).
        var (_, otherKey, _) = await RegisterAllAsync(c, "hz-big", "other", "standard");
        Assert.Equal(2, Ours.Count());
        var other = Ours.Single(t => t.Id != mine.Id);
        Assert.Equal("40.00", other.CostCap);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, otherKey, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(other.Key, PresentedUpstream);

        // The grant changed: the cap follows.
        var narrowed = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/hz/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "chat" } }, requestedLimits = new { tokensPerMonth = 1_000_000 }, dataBoundary = new[] { "EU" } });
        Assert.Equal(HttpStatusCode.OK, narrowed.Status);
        Assert.Equal("1.00", mine.CostCap);   // 0.40 clamped up to Hetzner's minimum
        Assert.Equal(mine.Id, Assert.Single(Ours, t => t.Labels["aip-registration"] == "hz.app.dev").Id);
        Assert.Equal(mine.Id.ToString(CultureInfo.InvariantCulture),
            factory.Services.GetRequiredService<PlatformStore>().Doc.Credentials.Single(x => x.Id == id).Native!["hetzner"].KeyId);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_registrations_own_token_at_its_cap_is_the_protocols_monthly_limit()
    {
        // Registration mode: the cap is tokensPerMonth × price, the registration's own limit (spec §9.7).
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Single(Ours).Capped = true;
        var capped = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal(((HttpStatusCode)429, "token_limit_exceeded"), (capped.Status, capped.Body!["error"]!["code"]!.GetValue<string>()));
        Assert.Equal("tokensPerMonth", capped.Response.Headers.GetValues("ai-platform-limit").Single());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Suspend_deletes_the_token_and_resume_mints_a_new_one_the_caller_never_sees()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (token, key, _) = await RegisterAllAsync(c);
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/credentials", token, new { label = "second" });
        var before = Assert.Single(Ours);
        Remember();
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        Assert.Empty(Ours);   // Hetzner cannot pause, and a cap cannot go below 1.00
        var suspended = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (suspended.Status, suspended.Body!["error"]!["code"]!.GetValue<string>()));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", admin, new { })).Status);
        var after = Assert.Single(Ours);
        Assert.NotEqual(before.Key, after.Key);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(after.Key, PresentedUpstream);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_resume_at_the_account_limit_is_503_and_the_registration_stays_suspended_until_there_is_room()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        Assert.Empty(Ours);
        Remember();
        _hz.MaxTokens = _hz.Tokens.Count;   // meanwhile the account filled up

        // spec §8.10: the token cannot be made again, so the resume fails and nothing is served.
        var resume = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", admin, new { });
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "upstream_capacity_exhausted"), (resume.Status, (string?)resume.Body!["code"]));
        Assert.True(resume.Response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Empty(Ours);
        var refused = await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        Assert.Equal((HttpStatusCode.Forbidden, "registration_suspended"), (refused.Status, (string?)refused.Body!["error"]!["code"]));

        _hz.MaxTokens = 20;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", admin, new { })).Status);
        Assert.Single(Ours);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task The_registrations_token_is_sealed_in_the_state_file_and_the_same_after_a_restart()
    {
        var dir = NewDataDir();
        var (_, c) = Platform(Seed("registration", PerRegistration), dataDir: dir, sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var token = Assert.Single(Ours);
        // spec §8.8.1: an upstream credential kept per platform key is derived or stored encrypted.
        var raw = File.ReadAllText(Path.Combine(dir, "state.json"));
        Assert.DoesNotContain(token.Key, raw);
        Assert.Contains("enc:v1:", raw);

        foreach (var p in _platforms) p.Dispose();
        _platforms.Clear();
        var (_, again) = Platform(Seed("registration", PerRegistration), dataDir: dir, sharedKey: null);
        Assert.Equal(HttpStatusCode.OK, (await Post(again, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(token.Key, PresentedUpstream);
        Assert.Single(Ours);
    }

    [Fact]
    public async Task The_token_goes_with_the_last_revoked_credential_of_its_registration()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (token, key, first) = await RegisterAllAsync(c);
        var second = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/credentials", token, new { label = "second" });
        var secondKey = second.Body!["key"]!.GetValue<string>();
        Remember();

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{first}", token)).Status);
        Assert.Single(Ours);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, secondKey, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{second.Body!["id"]!.GetValue<string>()}", token)).Status);
        Assert.Empty(Ours);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task At_the_account_limit_the_mint_is_503_upstream_capacity_exhausted_until_there_is_room()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        _hz.MaxTokens = _hz.Tokens.Count;   // the account is full
        var token = await TokenAsync(c, Mikkel);
        await RegisterWithoutKeyAsync(c, token, "hz", "app", AllRoles);

        // spec §8.8.1 [D9.8-16]: a key whose upstream credential cannot be made is not minted.
        var refused = await MintAsync(c, token, "hz", "app");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "upstream_capacity_exhausted"), (refused.Status, (string?)refused.Body!["code"]));
        Assert.True(refused.Response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Contains("as many keys as it may", (string?)refused.Body["detail"]);
        Assert.Null(refused.Body["key"]);
        Assert.Empty(Ours);
        var listed = await SendAsync(c, HttpMethod.Get, "/api/v1/projects/hz/apps/app/stages/dev/credentials", token);
        Assert.Empty(listed.Body!["credentials"]!.AsArray());

        _hz.MaxTokens = 20;   // a support request raised the limit
        var minted = await MintAsync(c, token, "hz", "app");
        Assert.Equal(HttpStatusCode.Created, minted.Status);
        Assert.Single(Ours);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, minted.Body!["key"]!.GetValue<string>(), "/openai/v1/chat/completions", Chat("chat"))).Status);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Reconcile_deletes_its_own_unreferenced_registration_tokens_only()
    {
        var (factory, c) = Platform(Seed("registration", PerRegistration + ", \"reconcileSeconds\": \"0\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        var live = Assert.Single(Ours);
        var orphan = new FakeHetznerToken
        {
            Id = 42, Name = "orphan", Key = "hit_orphan" + new string('0', 42), Created = DateTimeOffset.UtcNow.AddHours(-1),
            Labels = new() { ["aip-platform"] = Instance, ["aip-upstream"] = "hetzner", ["aip-mode"] = "registration" },
        };
        _hz.Tokens[42] = orphan;
        var young = _hz.Add("young", new() { ["aip-platform"] = Instance, ["aip-upstream"] = "hetzner", ["aip-mode"] = "registration" });
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.False(_hz.Tokens.ContainsKey(42));
        Assert.True(_hz.Tokens.ContainsKey(young.Id));   // its mint may still be on its way
        Assert.True(_hz.Tokens.ContainsKey(live.Id));
        Assert.True(_hz.Tokens.ContainsKey(_foreign.Id));
        Assert.Same(_operatorToken, _hz.Tokens[1]);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
    }

    [Fact]
    public async Task Cost_caps_are_sent_in_the_invariant_form_whatever_the_culture()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new CultureInfo("da-DK");
        try
        {
            var (_, c) = Platform(Seed("registration", ", \"eurPerMillionTokens\": \"0.333\""), sharedKey: null);
            await RegisterAllAsync(c);
            Assert.NotEmpty(_hz.CapsSent);
            Assert.All(_hz.CapsSent, cap => Assert.Matches(@"^\d+\.\d{2}$", cap));
            Assert.Equal("1.67", Assert.Single(Ours).CostCap);   // 5M × 0.333 = 1.665 → 1.67
        }
        finally { CultureInfo.CurrentCulture = culture; CultureInfo.DefaultThreadCurrentCulture = null; }
    }

    [Fact]
    public async Task The_usage_report_is_admin_only_and_names_tokens_not_keys()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/hetzner/native-usage", await TokenAsync(c, Mikkel))).Status);
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/hetzner/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var row = Assert.Single(report.Body!["tokens"]!.AsArray())!;
        Assert.Equal("hz.app.dev", row["registration"]!.GetValue<string>());
        var model = Assert.Single(row["models"]!.AsArray())!;
        Assert.Equal("zai-org/GLM-5.3-Flash", model["model"]!.GetValue<string>());
        Assert.True(model["inputTokens"]!.GetValue<long>() > 0);
        AssertNoKeyLeaked();
    }


    // =========================================================================================
    // the Hetzner API's budget (3600 requests an hour per project) and the key-mode toggle
    // =========================================================================================

    private int AdminCount(string method) => _hz.AdminCalls.Count(a => a.StartsWith(method + " ", StringComparison.Ordinal));

    [Fact]
    public async Task An_empty_pool_that_cannot_mint_backs_off_instead_of_asking_hetzner_on_every_request()
    {
        HetznerProvider.MaintainBackoff = TimeSpan.FromMinutes(5);
        _hz.MaxTokens = _hz.Tokens.Count;   // full
        var (factory, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.BadGateway, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);   // the loop respects it too
        Assert.Equal(1, AdminCount("POST"));
        Assert.Equal(1, AdminCount("GET"));
        // Past the backoff, with room again: the next request mints and succeeds.
        HetznerProvider.MaintainBackoff = TimeSpan.Zero;
        _hz.MaxTokens = 20;
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_model_hetzner_does_not_serve_costs_no_api_call_and_no_second_request()
    {
        foreach (var mode in new[] { "pool", "registration" })
        {
            var (_, c) = Platform(Seed(mode, PerRegistration), sharedKey: null);
            var (_, key, _) = await RegisterAllAsync(c, project: "hz-" + mode);
            Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
            var (gets, puts, inference) = (AdminCount("GET"), AdminCount("PUT"), _hz.Seen.Count);
            for (var i = 0; i < 5; i++)
            {
                var gone = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-gone"));
                Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
                Assert.Contains("does not serve this model", gone.Body!["error"]!["message"]!.GetValue<string>());
            }
            Assert.Equal((gets, puts, inference + 5), (AdminCount("GET"), AdminCount("PUT"), _hz.Seen.Count));
        }
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_plain_401_on_a_token_that_exists_is_looked_up_once_per_token_not_per_request()
    {
        var (_, c) = Platform(Seed("pool", ", \"poolSize\": \"2\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        foreach (var t in Ours) t.RefuseKey = true;
        var gets = AdminCount("GET");
        for (var i = 0; i < 6; i++)
            Assert.Equal(HttpStatusCode.BadGateway, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(2, AdminCount("GET") - gets);   // one per token, then remembered
        Assert.Equal(0, AdminCount("POST") - 2);      // nothing replaced: the tokens exist
        foreach (var t in Ours) t.RefuseKey = false;

        // Registration mode: the token exists, so no re-mint and no second request.
        var (_, c2) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (_, key2, _) = await RegisterAllAsync(c2, project: "hz-reg");
        var token = Assert.Single(Ours, t => t.Labels["aip-mode"] == "registration");
        token.RefuseKey = true;
        (gets, var puts, var inference) = (AdminCount("GET"), AdminCount("PUT"), _hz.Seen.Count);
        for (var i = 0; i < 4; i++)
            Assert.Equal(HttpStatusCode.BadGateway, (await Post(c2, key2, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal((1, 0, 4), (AdminCount("GET") - gets, AdminCount("PUT") - puts, _hz.Seen.Count - inference));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_429_that_reads_like_the_cap_parks_a_pool_token_only_when_hetzner_says_the_cap_is_spent()
    {
        var (factory, c) = Platform(Seed("pool", ", \"poolSize\": \"2\", \"reconcileSeconds\": \"0\""), sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        var store = factory.Services.GetRequiredService<PlatformStore>();

        // "token limit exceeded", but usage is far below the cap: a rate limit, skipped for its Retry-After only.
        // (The fake answers it on both members, so the caller sees it; with the upstream's Retry-After, not a month.)
        var limited = await Post(c, key, "/openai/v1/chat/completions", Chat("chat", "[[fake:limit]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, limited.Status);   // pool mode: the cap wording is the operator's
        Assert.Equal("3", limited.Response.Headers.GetValues("Retry-After").Single());
        Assert.All(store.Doc.NativePools!["hetzner"], k => Assert.Null(k.CappedUntil));
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<HetznerProvider>().Single();
        var rateLimited = (System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>)typeof(HetznerProvider)
            .GetField("_rateLimited", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(provider)!;
        // The upstream's Retry-After (3 s), not a fixed minute.
        Assert.All(rateLimited.Values, until => Assert.InRange(until - DateTimeOffset.UtcNow, TimeSpan.Zero, TimeSpan.FromSeconds(4)));
        Assert.NotEmpty(rateLimited);

        // A real cap: parked; the cap raised in the Console: unparked by the next reconcile.
        rateLimited.Clear();   // (instead of waiting the 3 s out)
        var pool = Ours.ToList();
        pool[0].Capped = true;
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.NotNull(store.Doc.NativePools!["hetzner"].Single(k => k.Id == pool[0].Id.ToString(CultureInfo.InvariantCulture)).CappedUntil);
        pool[0].Capped = false;
        pool[0].CostCap = "20.00";
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.All(store.Doc.NativePools!["hetzner"], k => Assert.Null(k.CappedUntil));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Flipping_the_key_mode_deletes_the_tokens_of_the_earlier_mode_and_never_anyone_elses()
    {
        var dir = NewDataDir();
        var otherInstance = _hz.Add("other", new() { ["aip-platform"] = "aip-elsewhere", ["aip-upstream"] = "hetzner", ["aip-mode"] = "registration" });
        var lookalike = _hz.Add("lookalike", new() { ["aip-platform"] = Instance, ["aip-upstream"] = "hetzner" });
        void Untouched()
        {
            Assert.Same(_operatorToken, _hz.Tokens[1]);
            Assert.True(_hz.Tokens.ContainsKey(_foreign.Id));
            Assert.True(_hz.Tokens.ContainsKey(otherInstance.Id));
            Assert.True(_hz.Tokens.ContainsKey(lookalike.Id));
        }
        void Age() { foreach (var t in Ours) t.Created = DateTimeOffset.UtcNow.AddHours(-1); }

        // registration: two registrations, two tokens.
        var (first, c) = Platform(Seed("registration", PerRegistration), dir, sharedKey: null);
        var (_, key, id) = await RegisterAllAsync(c);
        await RegisterAllAsync(c, "hz-two", "app2");
        Assert.Equal(2, Ours.Count(t => t.Labels.GetValueOrDefault("aip-mode") == "registration"));
        Remember();
        first.Dispose();
        Age();

        // → pool: the registration tokens go, the pool is minted, the stored registration keys are forgotten.
        var (second, c2) = Platform(Seed("pool", ", \"poolSize\": \"2\""), dir, sharedKey: null);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(["pool", "pool"], Ours.Where(t => t.Labels.ContainsKey("aip-mode")).Select(t => t.Labels["aip-mode"]));
        Assert.Null(second.Services.GetRequiredService<PlatformStore>().Doc.Credentials.Single(x => x.Id == id).Native!["hetzner"].Secret);
        Untouched();
        Remember();
        second.Dispose();
        Age();

        // → shared, with the API token still configured: the pool goes too, nothing is minted.
        var (third, c3) = Platform(Seed("shared"), dir);
        await third.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.DoesNotContain(Ours, t => t.Labels.ContainsKey("aip-mode"));
        Assert.Equal(HttpStatusCode.OK, (await Post(c3, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(Shared, PresentedUpstream);
        Assert.Null(third.Services.GetRequiredService<PlatformStore>().Doc.NativePools?.GetValueOrDefault("hetzner"));
        Untouched();
        Assert.DoesNotContain(_hz.AdminCalls, call => call.StartsWith("DELETE") && (call.EndsWith($"/{_foreign.Id}") || call.EndsWith("/1") || call.EndsWith($"/{otherInstance.Id}") || call.EndsWith($"/{lookalike.Id}")));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Lowering_poolSize_retires_the_surplus()
    {
        var dir = NewDataDir();
        var (first, c) = Platform(Seed("pool", ", \"poolSize\": \"3\""), dir, sharedKey: null);
        var (_, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(3, Ours.Count());
        first.Dispose();
        var (second, c2) = Platform(Seed("pool", ", \"poolSize\": \"1\""), dir, sharedKey: null);
        var native = second.Services.GetRequiredService<NativeKeys>();
        await native.SyncAsync(Ct);   // retire two (grace 0)
        await native.SyncAsync(Ct);   // delete them
        var left = Assert.Single(Ours);
        Assert.Equal(HttpStatusCode.OK, (await Post(c2, key, "/openai/v1/chat/completions", Chat("chat"))).Status);
        Assert.Equal(left.Key, PresentedUpstream);
    }

    [Fact]
    public async Task Revoke_does_not_delete_a_token_whose_labels_are_no_longer_this_platforms()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (token, _, id) = await RegisterAllAsync(c);
        var mine = Assert.Single(Ours);
        mine.Labels["aip-registration"] = "someone.else.dev";   // relabelled in the Console
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.True(_hz.Tokens.ContainsKey(mine.Id));
    }

    [Fact]
    public async Task An_error_body_names_the_callers_model_not_hetzners()
    {
        foreach (var plane in new[] { "", "\"dataPlane\": \"passthrough\"," })
        {
            var (_, c) = Platform(Seed("shared").Replace("\"apiKeyVariable\": \"HETZNER_KEY\",", "\"apiKeyVariable\": \"HETZNER_KEY\", " + plane), apiToken: false);
            var (_, key, _) = await RegisterAllAsync(c, project: plane.Length == 0 ? "hz-full" : "hz-pass");
            var bad = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-eu", "[[fake:400]]"));
            Assert.Equal(HttpStatusCode.BadRequest, bad.Status);
            var text = bad.Body!.ToJsonString();
            Assert.Contains("chat-eu", text);
            Assert.DoesNotContain("GLM", text, StringComparison.OrdinalIgnoreCase);
        }
        AssertNoKeyLeaked();
    }

    [Fact]
    public void A_label_key_hetzner_would_refuse_stops_the_platform_at_start()
    {
        var e = StartFailure(() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed("pool").Replace("purpose=aipp-test", "cost center=x"));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("HETZNER_API_TOKEN", FakeHetznerState.AdminToken);
            b.ConfigureLogging(l => l.ClearProviders());
        }), _platforms);
        Assert.Contains("label key 'cost center'", e.ToString());
    }

    // =========================================================================================
    // the hard rule, across the control plane
    // =========================================================================================

    [Fact]
    public async Task No_control_plane_answer_carries_a_native_key()
    {
        var (_, c) = Platform(Seed("registration", PerRegistration), sharedKey: null);
        var (token, key, id) = await RegisterAllAsync(c);
        await Post(c, key, "/openai/v1/chat/completions", Chat("chat"));
        await SendAsync(c, HttpMethod.Get, "/.well-known/ai-platform");
        await SendAsync(c, HttpMethod.Get, "/api/v1/models", token);
        await SendAsync(c, HttpMethod.Get, "/api/v1/projects/hz", token);
        await SendAsync(c, HttpMethod.Get, "/api/v1/projects/hz/apps/app/stages/dev", token);
        await SendAsync(c, HttpMethod.Get, "/api/v1/projects/hz/apps/app/stages/dev/credentials", token);
        await SendAsync(c, HttpMethod.Get, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{id}", token);
        await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=hz", token);
        await Post(c, key, "/openai/v1/models", new { });
        await SendAsync(c, HttpMethod.Get, "/openai/v1/models", key);
        await SendAsync(c, HttpMethod.Get, "/anthropic/v1/models", null, null, r => r.Headers.TryAddWithoutValidation("x-api-key", key));
        Assert.True(_seen.Count >= 10);
        AssertNoKeyLeaked();
    }

    [Fact]
    public void A_mode_that_mints_without_an_api_token_stops_the_platform_at_start()
    {
        var e = StartFailure(() => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed("pool"));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("HETZNER_API_TOKEN", "");
            b.ConfigureLogging(l => l.ClearProviders());
        }), _platforms);
        Assert.Contains("needs a Hetzner API token", e.ToString());
    }
}

[CollectionDefinition(nameof(HetznerCollection), DisableParallelization = true)]
public sealed class HetznerCollection;
