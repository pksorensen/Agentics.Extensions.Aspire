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
/// Vercel AI Gateway as an upstream with its own provider (<c>native.kind: vercel</c>), against the hostile
/// <c>FakeVercelGatewayApp</c> in-process: shared and pooled keys, the catalogue checked at start, what a caller may
/// not steer, and what never comes back. The fake names its serving provider everywhere, repeats keys in error bodies
/// and headers, and obeys a caller's fallback list, so the checks below catch a platform that relays or forwards
/// too much.
/// </summary>
[Collection(nameof(VercelGatewayCollection))]
public sealed class VercelGatewayTests : IAsyncLifetime
{
    private const string Shared = "vck_platform0shared0key0not0real00000000000000";
    private const string Second = "vck_pool0second0key0not0real0000000000000000";

    private WebApplication? _vercel;
    private FakeVercelGatewayState _gw = new();
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];

    private const string DefaultModels = """
        { "id": "chat-fast", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "openai/gpt-5-mini" },
        { "id": "claude-paid", "family": "claude-haiku", "kinds": ["chat"], "protocols": ["openai.chat", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "anthropic/claude-haiku-5.5" },
        { "id": "embed", "family": "fake-embed", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["global"], "upstream": "vercel", "deployment": "mistral/fake-embed" }
        """;

    private static string Seed(string settings = "", string? models = null, string boundary = "\"global\"", string dataPlane = "full", string native = "") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": [{{boundary}}] },
          "upstreams": [
            { "id": "vercel", "kind": "openai-compatible", "baseUrl": "http://ai-gateway.vercel.test/v1", "anthropicBaseUrl": "http://ai-gateway.vercel.test",
              "apiKeyVariable": "VERCEL_KEY", "dataPlane": "{{dataPlane}}",
              "native": { "kind": "vercel", {{native}} "settings": { {{settings}} } } }
          ],
          "models": [ {{models ?? DefaultModels}} ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    public async ValueTask InitializeAsync()
    {
        _gw.Add(Shared);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _vercel = builder.Build();
        FakeVercelGatewayApp.Map(_vercel, _gw);
        await _vercel.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_vercel is not null) await _vercel.DisposeAsync();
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
                lock (lines) lines.Add($"{level} {category}: {format(state, e)} {structured} {e}");
            }
        }
    }

    private WebApplicationFactory<Program> Factory(string seed, string? sharedKey = Shared, Dictionary<string, string>? extra = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            if (sharedKey is not null) b.UseSetting("VERCEL_KEY", sharedKey);
            foreach (var (k, v) in extra ?? []) b.UseSetting(k, v);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _vercel!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
                if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole();
            });
        });

    private HttpClient Platform(string seed, string? sharedKey = Shared, Dictionary<string, string>? extra = null)
    {
        var factory = Factory(seed, sharedKey, extra);
        _platforms.Add(factory);
        return factory.CreateDefaultClient(new Recorder(_seen));
    }

    private Exception StartFails(string seed, Dictionary<string, string>? extra = null)
    {
        return StartFailure(() => Factory(seed, Shared, extra), _platforms);
    }

    private static readonly object AllRoles = new
    {
        roles = new object[]
        {
            new { name = "chat-fast" }, new { name = "claude-paid" },
            new { name = "embed", kind = "embedding", protocols = new[] { "openai.embeddings" } },
        },
        dataBoundary = new[] { "global" },
    };

    private static async Task<(string Token, string Key)> RegisterAllAsync(HttpClient c, object? roles = null, string project = "kundeservice")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, _) = await RegisterAsync(c, token, project, "assistent", roles ?? AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key);
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body,
        bool anthropicStyle = false, Action<HttpRequestMessage>? tweak = null) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            if (anthropicStyle) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
            else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            tweak?.Invoke(r);
        });

    private static object Chat(string model, string text = "Sig hej.", bool stream = false) =>
        stream ? new { model, stream = true, messages = new[] { new { role = "user", content = text } } } : new { model, messages = new[] { new { role = "user", content = text } } };

    private JsonObject LastUpstreamBody => (JsonObject)JsonNode.Parse(_gw.Last!.Body)!;
    private string LastUpstreamKey => _gw.Last!.Headers["authorization"]["Bearer ".Length..];

    /// <summary>No AI Gateway key, nor anything shaped like one, in any answer the platform gave or any line it
    /// logged; and the serving provider's name in no answer.</summary>
    private void AssertNoLeak()
    {
        var secrets = _gw.Keys.Keys.SelectMany(k => new[] { k, k[..12] }).Distinct().ToList();
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
        {
            Assert.False(text.Contains("vck_", StringComparison.Ordinal), $"{what} carries something shaped like a Vercel key.");
            foreach (var secret in secrets) Assert.False(text.Contains(secret, StringComparison.Ordinal), $"{what} carries a Vercel key or its prefix.");
            Assert.False(text.Contains(FakeVercelGatewayApp.Provider, StringComparison.OrdinalIgnoreCase), $"{what} names the gateway's serving provider.");
            Assert.False(text.Contains("x-vercel", StringComparison.OrdinalIgnoreCase), $"{what} carries a Vercel header.");
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        foreach (var line in logs)
        {
            Assert.False(line.Contains("vck_", StringComparison.Ordinal), $"A log line carries something shaped like a Vercel key: {line[..Math.Min(120, line.Length)]}");
        }
    }

    // =========================================================================================
    // shared key: the four surfaces, the alias, the usage, what the caller cannot steer
    // =========================================================================================

    [Fact]
    public async Task Shared_mode_serves_chat_responses_messages_and_embeddings_with_the_callers_alias_and_no_routing()
    {
        var c = Platform(Seed());
        var (token, key) = await RegisterAllAsync(c);

        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"));
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal(Shared, LastUpstreamKey);
        Assert.Equal("openai/gpt-5-mini", LastUpstreamBody["model"]!.GetValue<string>());
        Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());                  // §9.4
        Assert.Null(chat.Body["choices"]![0]!["message"]!["provider_metadata"]);            // §9.8
        Assert.Null(chat.Body["generationId"]);
        Assert.Null(chat.Body["usage"]!["gateway_cost"]);                                    // §14.1: prices are the admin report's
        Assert.True(chat.Body["usage"]!["prompt_tokens"]!.GetValue<long>() > 0);
        Assert.False(chat.Response.Headers.Contains("x-vercel-id"));
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("unknown", chat.Response.Headers.GetValues("ai-platform-geography").Single());

        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat-fast", input = "Hej" });
        Assert.Equal((HttpStatusCode.OK, "chat-fast"), (responses.Status, responses.Body!["model"]!.GetValue<string>()));
        Assert.Null(responses.Body["provider_metadata"]);

        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 64, messages = new[] { new { role = "user", content = "Hallo" } } }, anthropicStyle: true);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Equal("/v1/messages", _gw.Last!.Path);
        Assert.Equal(Shared, _gw.Last.Headers["x-api-key"]);                                 // measured: x-api-key works there
        Assert.Equal("chat-fast", messages.Body!["model"]!.GetValue<string>());
        Assert.Null(messages.Body["provider_metadata"]);

        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "en to tre fire" });
        Assert.Equal(HttpStatusCode.OK, embeddings.Status);
        Assert.Equal("embed", embeddings.Body!["model"]!.GetValue<string>());
        Assert.Null(embeddings.Body["providerMetadata"]);

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=kundeservice", token);
        Assert.Equal(HttpStatusCode.OK, usage.Status);
        Assert.True(usage.Body!["rows"]!.AsArray().Sum(r => r!["inputTokens"]?.GetValue<long>() ?? 0) > 0, usage.Body.ToJsonString());
        AssertNoLeak();
    }

    [Fact]
    public async Task Streams_echo_the_alias_in_every_event_and_carry_no_routing()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);

        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", stream: true));
        var text = await chat.Response.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Contains("\"model\":\"chat-fast\"", text);
        Assert.DoesNotContain("gpt-5-mini", text);
        Assert.DoesNotContain("provider_metadata", text);
        Assert.True(LastUpstreamBody["stream_options"]!["include_usage"]!.GetValue<bool>());

        // Measured: the completed event names the model without its creator. The alias still comes back.
        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat-fast", input = "Hej", stream = true });
        text = await responses.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("response.completed", text);
        Assert.DoesNotContain("gpt-5-mini", text);
        Assert.DoesNotContain("provider_metadata", text);

        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 64, stream = true, messages = new[] { new { role = "user", content = "Hallo" } } }, anthropicStyle: true);
        text = await messages.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("message_start", text);
        Assert.Contains("\"model\":\"chat-fast\"", text);
        Assert.DoesNotContain("gpt-5-mini", text);
        Assert.DoesNotContain("provider_metadata", text);
        AssertNoLeak();
    }

    [Fact]
    public async Task The_gateways_cache_controls_take_only_what_the_anthropic_rules_allow()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        JsonObject Body(string member, string value) => new()
        {
            ["model"] = "chat-fast", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }), [member] = value,
        };
        var before = _gw.Last;
        foreach (var (member, value) in new[] { ("cache_ttl", "1h"), ("caching", "always") })
        {
            var refused = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, Body(member, value), r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal(member, refused.Body!["error"]!["param"]!.GetValue<string>());
        }
        Assert.Same(before, _gw.Last);
        var ok = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, Body("cache_ttl", "5m"), r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("5m", LastUpstreamBody["cache_ttl"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_caller_cannot_steer_the_gateway_or_its_reporting()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        // The fake obeys a fallback list: forwarded, this would make it serve a model the grant does not name.
        var body = new JsonObject
        {
            ["model"] = "chat-fast", ["user"] = "anders.berg@tangkraft.test",
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }),
            ["providerOptions"] = new JsonObject
            {
                ["gateway"] = new JsonObject { ["models"] = new JsonArray("anthropic/claude-haiku-5.5"), ["only"] = new JsonArray("azure"), ["byok"] = new JsonObject { ["openai"] = new JsonArray() } },
                ["openai"] = new JsonObject { ["reasoningEffort"] = "low" },
            },
        };
        var before = _gw.Last;
        var chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, body, r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            r.Headers.TryAddWithoutValidation("ai-reporting-user", "anders.berg@tangkraft.test");
            r.Headers.TryAddWithoutValidation("ai-reporting-tags", "team:kundeservice");
            r.Headers.TryAddWithoutValidation("x-session-id", "steer-me");
        });
        // The caller's gateway options are the platform's 400: a fallback list, a provider filter or request-scoped
        // keys are never quietly dropped, so the caller is not told it got what it asked for.
        Assert.Equal(HttpStatusCode.BadRequest, chat.Status);
        Assert.Equal("providerOptions.gateway", chat.Body!["error"]!["param"]!.GetValue<string>());
        Assert.Same(before, _gw.Last);
        ((JsonObject)body["providerOptions"]!).Remove("gateway");
        // A vendor's own options reach the model service as that vendor's members, past the protocol's rules
        // (providerOptions.openai.store, providerOptions.anthropic.container): refused too, by name.
        chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, body, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.BadRequest, chat.Status);
        Assert.Equal("providerOptions.openai", chat.Body!["error"]!["param"]!.GetValue<string>());
        Assert.Same(before, _gw.Last);
        body.Remove("providerOptions");
        chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, body, r =>
        {
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            r.Headers.TryAddWithoutValidation("ai-reporting-user", "anders.berg@tangkraft.test");
            r.Headers.TryAddWithoutValidation("ai-reporting-tags", "team:kundeservice");
            r.Headers.TryAddWithoutValidation("x-session-id", "steer-me");
        });
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        var seen = LastUpstreamBody;
        Assert.Null(seen["providerOptions"]?["gateway"]);
        Assert.Null(seen["user"]);   // an end-user id for the gateway's spend reporting is removed, not refused
        Assert.False(_gw.Last!.Headers.ContainsKey("ai-reporting-user"));   // attribution is off by default
        Assert.False(_gw.Last.Headers.ContainsKey("ai-reporting-tags"));
        Assert.False(_gw.Last.Headers.ContainsKey("x-session-id"));
        Assert.DoesNotContain(_gw.Last.Headers.Values, v => v.Contains("tangkraft.test"));
        Assert.DoesNotContain(_gw.Last.Headers.Values, v => v.StartsWith("aip_", StringComparison.Ordinal));
        AssertNoLeak();
    }

    [Fact]
    public async Task Attribution_sends_the_registration_id_never_a_person()
    {
        var c = Platform(Seed("\"attribution\": \"true\""));
        var (_, key) = await RegisterAllAsync(c);
        await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"), tweak: r => r.Headers.TryAddWithoutValidation("ai-reporting-user", "mikkel.lund@tangkraft.test"));
        Assert.Equal("kundeservice/assistent/dev", _gw.Last!.Headers["ai-reporting-user"]);
        await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "hej" });
        Assert.Equal("kundeservice/assistent/dev", _gw.Last!.Headers["ai-reporting-user"]);
        Assert.False(_gw.Last.Headers.ContainsKey("ai-reporting-tags"));
        Assert.DoesNotContain(_gw.Seen, s => s.Headers.Values.Any(v => v.Contains("tangkraft.test")) || Encoding.UTF8.GetString(s.Body).Contains("tangkraft.test"));
        AssertNoLeak();
    }

    // =========================================================================================
    // errors: what the gateway's refusals become
    // =========================================================================================

    [Fact]
    public async Task A_model_the_plan_does_not_cover_is_a_502_not_served_and_not_a_credential_error()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        var before = _gw.Inference;
        var paid = await Post(c, key, "/openai/v1/chat/completions", Chat("claude-paid"));
        Assert.Equal(HttpStatusCode.BadGateway, paid.Status);
        Assert.Contains("does not serve this model", paid.Body!["error"]!["message"]!.GetValue<string>());
        Assert.NotEqual("invalid_credential", (string?)paid.Body["error"]!["code"]);
        Assert.Equal(1, _gw.Inference - before);   // no key repair, no retry
        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "claude-paid", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } }, anthropicStyle: true);
        Assert.Equal(HttpStatusCode.BadGateway, messages.Status);
        Assert.DoesNotContain("Free tier", messages.Response.Content.ReadAsStringAsync(Ct).Result);
        AssertNoLeak();
    }

    [Fact]
    public async Task A_rejected_shared_key_is_a_502_once_and_never_invalid_credential()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        _gw.Keys[Shared].Revoked = true;
        var before = _gw.Inference;
        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, chat.Status);
        Assert.Contains("refused the platform's credentials", chat.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Null(chat.Body["error"]!["code"]?.GetValue<string>() is "invalid_credential" ? "x" : null);
        Assert.Equal(1, _gw.Inference - before);   // shared: nothing to repair, not sent twice
        AssertNoLeak();
    }

    [Fact]
    public async Task Spent_credit_is_a_503_naming_no_registration_limit_and_a_rate_limit_keeps_the_gateways_wait()
    {
        var c = Platform(Seed("\"budgetRetrySeconds\": \"120\""));
        var (_, key) = await RegisterAllAsync(c);

        // A key budget (402 quota_for_entity_exceeded): the operator's, not this registration's monthly limit (§9.7).
        var broke = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:402]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, broke.Status);
        Assert.Equal("upstream_budget_exhausted", broke.Body!["error"]!["code"]?.GetValue<string>());
        Assert.Equal("server_error", broke.Body["error"]!["type"]!.GetValue<string>());
        Assert.Equal("120", broke.Response.Headers.GetValues("Retry-After").Single());
        Assert.False(broke.Response.Headers.Contains("ai-platform-limit"));

        // No credit on the account (402): the same, on the Messages surface.
        _gw.Keys[Shared].Balance = 0;
        var empty = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } }, anthropicStyle: true);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, empty.Status);
        Assert.Equal("overloaded_error", empty.Body!["error"]!["type"]!.GetValue<string>());   // spec §9.8 table
        Assert.StartsWith("upstream_budget_exhausted:", empty.Body["error"]!["message"]!.GetValue<string>());
        Assert.False(empty.Response.Headers.Contains("ai-platform-limit"));
        _gw.Keys[Shared].Balance = 5;

        var limited = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:429]]"));
        Assert.Equal((HttpStatusCode)429, limited.Status);
        Assert.Equal("12", limited.Response.Headers.GetValues("Retry-After").Single());
        Assert.Equal("upstream_rate_limited", limited.Body!["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain(limited.Response.Headers, h => h.Key.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase));
        AssertNoLeak();
    }

    // =========================================================================================
    // steering by header and by top-level body members; what the gateway's answer may carry
    // =========================================================================================

    /// <summary>The gateway's own list of control headers (its CORS answer, measured 2026-12-13), less the ones the
    /// platform sets itself.</summary>
    private static readonly string[] GatewayControlHeaders =
    [
        "ai-model-id", "ai-language-model-id", "ai-gateway-auth-method", "ai-gateway-protocol-version", "ai-language-model-streaming",
        "ai-language-model-specification-version", "ai-reporting-tags", "ai-reporting-user", "http-referer", "x-title",
        "x-ai-gateway-api-key", "idempotency-key", "x-vercel-ai-gateway-team", "x-vercel-gateway-extended-time", "x-session-id",
        "x-session-affinity", "DPoP", "TypeSafe-Danger-Zone-Long-Context",
    ];

    [Fact]
    public async Task A_caller_cannot_pick_the_model_with_a_header_or_any_other_gateway_control_header()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        // Granted chat-fast; ai-model-id would make the gateway serve another model and the answer would still say chat-fast.
        void Steer(HttpRequestMessage r)
        {
            foreach (var h in GatewayControlHeaders)
                r.Headers.TryAddWithoutValidation(h, h == "ai-model-id" || h == "ai-language-model-id" ? "google/fake-eu-chat" : "steer");
            r.Headers.TryAddWithoutValidation("x-custom-anything", "steer");
        }
        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"), tweak: Steer);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        foreach (var h in GatewayControlHeaders.Append("x-custom-anything"))
            Assert.False(_gw.Last!.Headers.ContainsKey(h.ToLowerInvariant()), $"{h} reached the gateway");
        Assert.Equal("openai/gpt-5-mini", LastUpstreamBody["model"]!.GetValue<string>());

        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } },
            anthropicStyle: true, tweak: r => { Steer(r); r.Headers.TryAddWithoutValidation("anthropic-beta", "interleaved-thinking-2025-05-14"); });
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.False(_gw.Last!.Headers.ContainsKey("ai-model-id"));
        Assert.Equal("2023-06-01", _gw.Last.Headers["anthropic-version"]);                // the protocol's own headers still go
        Assert.Equal("interleaved-thinking-2025-05-14", _gw.Last.Headers["anthropic-beta"]);
        AssertNoLeak();
    }

    [Fact]
    public async Task Top_level_fallback_models_and_provider_are_refused_and_end_user_ids_removed()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        JsonObject Body(string field, JsonNode value) => new()
        {
            ["model"] = "chat-fast", [field] = value, ["safety_identifier"] = "anders.berg@tangkraft.test", ["temperature"] = 0.2,
            ["tools"] = new JsonArray(new JsonObject { ["type"] = "function", ["function"] = new JsonObject { ["name"] = "price", ["parameters"] = new JsonObject { ["type"] = "object" } } }),
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }),
        };
        var before = _gw.Last;
        foreach (var (field, value) in new (string, JsonNode)[] { ("models", new JsonArray("google/fake-eu-chat")), ("provider", new JsonObject { ["sort"] = "cost" }), ("provider_options", new JsonObject()) })
        {
            var refused = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, Body(field, value), r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
            Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
            Assert.Equal(field, refused.Body!["error"]!["param"]!.GetValue<string>());
        }
        Assert.Same(before, _gw.Last);
        var chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, Body("seed", 7), r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        var seen = LastUpstreamBody;
        Assert.Null(seen["safety_identifier"]);
        Assert.Equal(0.2, seen["temperature"]!.GetValue<double>());   // ordinary parameters stay
        Assert.NotNull(seen["tools"]);

        // The fake obeys the top-level list when the primary fails: forwarded, an unknown primary would be served by it.
        var raw = new JsonObject { ["model"] = "chat-fast", ["models"] = new JsonArray("google/fake-eu-chat"), ["input"] = "Hej" };
        var responses = await SendAsync(c, HttpMethod.Post, "/openai/v1/responses", null, raw, r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.BadRequest, responses.Status);
        Assert.Equal("models", responses.Body!["error"]!["param"]!.GetValue<string>());
        AssertNoLeak();
    }

    [Fact]
    public async Task An_answer_from_another_model_is_refused_whole_or_streamed()
    {
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:other-model]]"));
        Assert.Equal(HttpStatusCode.BadGateway, chat.Status);
        Assert.Equal("model_unavailable", chat.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Contains("other than the one granted", chat.Body!["error"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("fake-eu-chat", chat.Body.ToJsonString());

        var stream = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:other-model]]", stream: true));
        // Spec Draft 3 §9.4: the first event names the other model, so nothing was relayed yet: a whole 502
        // (a mismatch found later ends the stream with an error event: StreamMismatchTests).
        Assert.Equal(HttpStatusCode.BadGateway, stream.Status);
        Assert.Equal("model_unavailable", stream.Body!["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("fake-eu-chat", stream.Body.ToJsonString());
        lock (_logs) Assert.Contains(_logs, l => l.Contains("streamed an answer from model google/fake-eu-chat", StringComparison.Ordinal));

        // The model asked for answers on every surface: no false refusal.
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/responses", new { model = "chat-fast", input = "Hej" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } }, anthropicStyle: true)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "hej" })).Status);
        AssertNoLeak();
    }

    private static readonly string[] AllowedAnswerHeaders = ["Content-Type", "Content-Length", "Retry-After", "Cache-Control", "Date", "Transfer-Encoding"];

    [Fact]
    public async Task Answers_carry_no_gateway_header_no_billing_and_no_gateway_generation_id_on_any_surface()
    {
        var c = Platform(Seed("\"attribution\": \"true\""));
        var (token, key) = await RegisterAllAsync(c);
        var calls = new (string Path, object Body, bool Anthropic)[]
        {
            ("/openai/v1/chat/completions", Chat("chat-fast"), false),
            ("/openai/v1/chat/completions", Chat("chat-fast", stream: true), false),
            ("/openai/v1/responses", new { model = "chat-fast", input = "Hej" }, false),
            ("/openai/v1/responses", new { model = "chat-fast", input = "Hej", stream = true }, false),
            ("/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } }, true),
            ("/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 16, stream = true, messages = new[] { new { role = "user", content = "Hej" } } }, true),
            ("/openai/v1/embeddings", new { model = "embed", input = "hej" }, false),
        };
        foreach (var (path, body, anthropic) in calls)
        {
            var r = await Post(c, key, path, body, anthropicStyle: anthropic);
            Assert.Equal(HttpStatusCode.OK, r.Status);
            var names = r.Response.Headers.Concat(r.Response.Content.Headers).Select(h => h.Key).ToList();
            Assert.All(names, n => Assert.True(n.StartsWith("ai-platform-", StringComparison.OrdinalIgnoreCase) || AllowedAnswerHeaders.Contains(n, StringComparer.OrdinalIgnoreCase),
                $"{path}: the gateway's header {n} reached the caller"));
            var text = await r.Response.Content.ReadAsStringAsync(Ct);
            foreach (var billing in new[] { "\"cost\"", "market_cost", "gateway_cost", "is_byok", "reporting_tag_write_cost", "surcharge_cost", "cost_details" })
                Assert.DoesNotContain(billing, text);
            Assert.DoesNotContain("gen_", text);
            Assert.Contains("_tokens", text);   // token counts stay
        }

        // One stream, one id: every chunk carries the same platform id.
        var chunks = await (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", stream: true))).Response.Content.ReadAsStringAsync(Ct);
        var ids = chunks.Split('\n').Where(l => l.StartsWith("data: {", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l[6..])!["id"]!.GetValue<string>()).Distinct().ToList();
        Assert.StartsWith("chatcmpl-", Assert.Single(ids));

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=kundeservice", token);
        Assert.True(usage.Body!["rows"]!.AsArray().Sum(r => r!["inputTokens"]?.GetValue<long>() ?? 0) > 0, "tokens still metered");
        AssertNoLeak();
    }

    [Fact]
    public async Task An_echoed_key_in_an_error_body_a_header_or_an_answer_never_reaches_the_caller()
    {
        _gw.Add(Second);   // a sibling key the gateway can echo, presented or not
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);

        var echo = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:echo]]"));
        Assert.Equal(HttpStatusCode.BadRequest, echo.Status);
        var text = await echo.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Invalid parameter 'temperature'", text);   // the caller still learns what was wrong
        Assert.DoesNotContain("vck_", text);
        Assert.DoesNotContain("azure", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("providerMetadata", text);
        Assert.False(echo.Response.Headers.Contains("x-debug-credential"));

        var answer = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:answer-echo]]"));
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Contains("[redacted]", answer.Body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());

        var stream = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:answer-echo]]", stream: true));
        Assert.DoesNotContain("vck_", await stream.Response.Content.ReadAsStringAsync(Ct));

        var failed = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast", "[[vercel:500]]"));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);
        AssertNoLeak();
    }

    // =========================================================================================
    // pool
    // =========================================================================================

    [Fact]
    public async Task A_pool_spreads_requests_and_moves_off_a_rejected_or_spent_key_without_failing_the_request()
    {
        _gw.Add(Second);
        var seed = Seed("\"upstreamKeys\": \"pool\", \"poolKeyVariables\": \"VERCEL_KEY_2\"");
        var c = Platform(seed, extra: new() { ["VERCEL_KEY_2"] = Second });
        var (token, key) = await RegisterAllAsync(c);

        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"))).Status);
        Assert.True(_gw.Keys[Shared].Requests >= 1 && _gw.Keys[Second].Requests >= 1, "both pool keys served");

        _gw.Keys[Second].Revoked = true;
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"))).Status);
        Assert.Equal(Shared, LastUpstreamKey);

        _gw.Keys[Second].Revoked = false;
        _gw.Keys[Shared].BudgetExceeded = true;
        // The revoked key is still parked; with both refused, the caller hears the gateway's verdict in protocol terms.
        var both = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, both.Status);
        Assert.Equal("upstream_budget_exhausted", both.Body!["error"]!["code"]?.GetValue<string>());   // the account's budget, not the registration's limit

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Equal("pool", report.Body!["mode"]!.GetValue<string>());
        Assert.Equal(["pool-0", "pool-1"], report.Body["keys"]!.AsArray().Select(k => k!["key"]!.GetValue<string>()));
        Assert.All(report.Body["keys"]!.AsArray(), k => Assert.NotNull(k!["skippedUntil"]));
        AssertNoLeak();
    }

    // =========================================================================================
    // the catalogue at start, the admin report
    // =========================================================================================

    [Fact]
    public async Task The_catalogue_is_adopted_at_start_and_the_report_shows_it_with_credits_and_what_is_enforced()
    {
        var c = Platform(Seed());
        await RegisterAllAsync(c);
        Assert.True(_gw.CatalogueReads >= 2);   // public, then once with the key for availability
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("claude-paid") && l.Contains("plan_restricted"));

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", await TokenAsync(c, Mikkel))).Status);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var body = report.Body!;
        Assert.Equal("shared", body["mode"]!.GetValue<string>());
        var shared = Assert.Single(body["keys"]!.AsArray())!;
        Assert.Equal("5", shared["credits"]!["balanceUsd"]!.GetValue<string>());
        Assert.False(body["spendReport"]!["available"]!.GetValue<bool>());
        Assert.Equal(0, _gw.ReportReads);   // billed per query: not asked unless spendReport is on
        Assert.Null(body["enforced"]!["inferenceRegion"]);
        Assert.True(body["enforced"]!["callerGatewayOptionsRemoved"]!.GetValue<bool>());
        var fast = body["catalogue"]!.AsArray().Single(m => m!["platformModel"]!.GetValue<string>() == "chat-fast")!;
        Assert.Equal(400000, fast["contextWindow"]!.GetValue<long>());
        Assert.Equal(128000, fast["maxOutputTokens"]!.GetValue<long>());
        Assert.Equal("0.00000025", fast["pricingUsdPerToken"]!["input"]!.GetValue<string>());
        Assert.Equal("all", fast["catalogueClaims"]!["zdr"]!.GetValue<string>());
        var paid = body["catalogue"]!.AsArray().Single(m => m!["platformModel"]!.GetValue<string>() == "claude-paid")!;
        Assert.Equal("plan_restricted", paid["availability"]!["reason"]!.GetValue<string>());

        // Pricing is outside the protocol (§14.1): discovery does not carry it.
        var discovery = await SendAsync(c, HttpMethod.Get, "/api/v1/models", await TokenAsync(c, Mikkel));
        Assert.DoesNotContain("pricing", discovery.Body!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("openai/", discovery.Body.ToJsonString());
        AssertNoLeak();
    }

    [Fact]
    public async Task The_spend_report_is_asked_only_when_enabled_and_degrades_on_a_plan_without_it()
    {
        var c = Platform(Seed("\"spendReport\": \"true\""));
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Equal(1, _gw.ReportReads);
        Assert.False(report.Body!["spendReport"]!["available"]!.GetValue<bool>());
        Assert.Contains("paid plan", report.Body["spendReport"]!["reason"]!.GetValue<string>());

        _gw.FreeTier = false;
        report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.True(report.Body!["spendReport"]!["available"]!.GetValue<bool>());
        Assert.Single(report.Body["spendReport"]!["rows"]!.AsArray());
    }

    [Fact]
    public void An_id_the_catalogue_does_not_list_stops_the_platform_at_start_naming_it()
    {
        var models = DefaultModels.Replace("mistral/fake-embed", "mistral/does-not-exist");
        var e = StartFails(Seed(models: models));
        Assert.Contains("'embed' names 'mistral/does-not-exist'", e.ToString());
        Assert.DoesNotContain("vck_", e.ToString());
    }

    [Fact]
    public async Task An_unknown_id_is_only_a_warning_when_the_operator_says_so()
    {
        var models = DefaultModels.Replace("mistral/fake-embed", "mistral/does-not-exist");
        var c = Platform(Seed("\"unknownModels\": \"warn\"", models));
        var (_, key) = await RegisterAllAsync(c);
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("mistral/does-not-exist"));
        // At request time the gateway's 404 is "not served", never relayed with the upstream id.
        var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed", input = "hej" });
        Assert.Equal(HttpStatusCode.BadGateway, embeddings.Status);
        Assert.DoesNotContain("does-not-exist", await embeddings.Response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public void A_model_of_the_wrong_type_stops_the_platform_at_start()
    {
        var models = DefaultModels.Replace("\"deployment\": \"mistral/fake-embed\"", "\"deployment\": \"openai/gpt-5-mini\"");
        Assert.Contains("'embed' is an embedding model, but 'openai/gpt-5-mini' is a language model", StartFails(Seed(models: models)).ToString());
        var image = DefaultModels.Replace("\"deployment\": \"openai/gpt-5-mini\"", "\"deployment\": \"openai/gpt-image-fake\"");
        Assert.Contains("'chat-fast' is a chat model, but 'openai/gpt-image-fake' is an image model", StartFails(Seed(models: image)).ToString());
    }

    [Fact]
    public async Task An_unreachable_catalogue_is_a_warning_and_the_platform_serves()
    {
        _gw.CatalogueDown = true;
        var c = Platform(Seed());
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"))).Status);
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.StartsWith("Warning", StringComparison.Ordinal) && l.Contains("catalogue not readable"));
    }

    // =========================================================================================
    // the platform's pins: region, training, retention; geography only as enforced
    // =========================================================================================

    private const string EuModels = """
        { "id": "chat-eu", "family": "fake-eu", "kinds": ["chat"], "protocols": ["openai.chat", "anthropic.messages"], "geography": ["EU"], "upstream": "vercel", "deployment": "google/fake-eu-chat" },
        { "id": "embed-eu", "family": "fake-embed", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["EU"], "upstream": "vercel", "deployment": "mistral/fake-embed" }
        """;

    [Fact]
    public async Task A_pinned_region_goes_on_every_request_and_is_the_published_geography()
    {
        var c = Platform(Seed("\"inferenceRegion\": \"eu\", \"disallowPromptTraining\": \"true\"", EuModels, "\"EU\""));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "eu", "app",
            new { roles = new object[] { new { name = "chat-eu" }, new { name = "embed-eu", kind = "embedding", protocols = new[] { "openai.embeddings" } } }, dataBoundary = new[] { "EU" } });

        // A caller's own region (here outside the model's) is the platform's 400, never quietly replaced by the pin.
        var asked = await Post(c, key, "/openai/v1/chat/completions", new
        {
            model = "chat-eu", messages = new[] { new { role = "user", content = "Hej" } },
            providerOptions = new { gateway = new { inferenceRegion = new { scope = "zone", geoRegion = "us" } } },
        });
        Assert.Equal(HttpStatusCode.BadRequest, asked.Status);
        Assert.Equal("providerOptions.gateway", asked.Body!["error"]!["param"]!.GetValue<string>());
        var chat = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-eu", messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("EU", chat.Response.Headers.GetValues("ai-platform-geography").Single());
        var gateway = LastUpstreamBody["providerOptions"]!["gateway"]!;
        Assert.Equal("eu", gateway["inferenceRegion"]!["geoRegion"]!.GetValue<string>());
        Assert.True(gateway["disallowPromptTraining"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/embeddings", new { model = "embed-eu", input = "hej" })).Status);
        Assert.Equal("eu", LastUpstreamBody["providerOptions"]!["gateway"]!["inferenceRegion"]!["geoRegion"]!.GetValue<string>());

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal("eu", report.Body!["enforced"]!["inferenceRegion"]!.GetValue<string>());
        AssertNoLeak();
    }

    [Fact]
    public void Geography_must_be_what_the_platform_enforces()
    {
        // No region pinned: a model cannot claim EU.
        Assert.Contains("only enforces 'unknown'", StartFails(Seed(models: EuModels, boundary: "\"EU\"")).ToString());
        // A pinned region the model does not offer (gpt-5-mini lists no regions): stopped at start, not a 400 per request.
        var pinned = DefaultModels.Replace("\"global\"", "\"EU\"");
        Assert.Contains("'chat-fast' is pinned to region 'eu', but 'openai/gpt-5-mini' offers no regional routing", StartFails(Seed("\"inferenceRegion\": \"eu\"", pinned, "\"EU\"")).ToString());
        // A model without a ZDR provider under a ZDR pin.
        var nozdr = """{ "id": "chat-x", "family": "x", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["global"], "upstream": "vercel", "deployment": "vendor/no-zdr-chat" }""";
        Assert.Contains("requires zero data retention", StartFails(Seed("\"zeroDataRetention\": \"true\"", nozdr)).ToString());
    }

    [Fact]
    public async Task Zero_data_retention_on_a_free_account_is_a_502_not_a_credential_error()
    {
        var c = Platform(Seed("\"zeroDataRetention\": \"true\""));
        var (_, key) = await RegisterAllAsync(c);
        var chat = await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, chat.Status);
        Assert.Contains("does not serve this model", chat.Body!["error"]!["message"]!.GetValue<string>());
        Assert.True(LastUpstreamBody["providerOptions"]!["gateway"]!["zeroDataRetention"]!.GetValue<bool>());
        AssertNoLeak();
    }

    [Fact]
    public async Task Under_an_EU_boundary_an_unpinned_model_is_refused_at_registration_and_a_pinned_one_is_granted()
    {
        // Unpinned, the gateway may route anywhere: the platform says "global" and an EU project cannot have it.
        var c = Platform(Seed(boundary: "\"EU\""));
        var token = await TokenAsync(c, Mikkel);
        await SendAsync(c, HttpMethod.Post, "/api/v1/projects", token, new { id = "eu", displayName = "eu", tier = "experiment" });
        await SendAsync(c, HttpMethod.Put, "/api/v1/projects/eu/apps/app", token, new { displayName = "app" });
        var grant = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/eu/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "chat-fast" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal("denied", grant.Body!["status"]!.GetValue<string>());
        Assert.Equal("boundary.unmeetable", grant.Body["reasons"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(0, _gw.Inference);

        // Pinned to eu, with models whose providers serve the EU, the same project gets them.
        var pinned = Platform(Seed("\"inferenceRegion\": \"eu\"", EuModels, "\"EU\""));
        var t2 = await TokenAsync(pinned, Mikkel);
        var (g2, _, _) = await RegisterAsync(pinned, t2, "eu", "app", new { roles = new object[] { new { name = "chat-eu" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal("active", g2["status"]!.GetValue<string>());
    }

    // =========================================================================================
    // configurations the platform refuses
    // =========================================================================================

    [Theory]
    // What the hosting writes: the shared native.poolKeyVariables array, the seam every pooled provider reads.
    [InlineData("\"poolKeyVariables\": [\"VERCEL_KEY_2\"],", "")]
    // Both forms naming the same variable: one pool member, not two.
    [InlineData("\"poolKeyVariables\": [\"VERCEL_KEY_2\"],", ", \"poolKeyVariables\": \"VERCEL_KEY_2\"")]
    public async Task A_pool_named_in_native_poolKeyVariables_is_the_same_pool(string native, string setting)
    {
        _gw.Add(Second);
        var c = Platform(Seed("\"upstreamKeys\": \"pool\"" + setting, native: native), extra: new() { ["VERCEL_KEY_2"] = Second });
        var (_, key) = await RegisterAllAsync(c);
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", Chat("chat-fast"))).Status);
        Assert.True(_gw.Keys[Shared].Requests >= 1 && _gw.Keys[Second].Requests >= 1, "both pool keys served");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", await TokenAsync(c, Anders, "ai.develop ai.admin"));
        Assert.Equal(["pool-0", "pool-1"], report.Body!["keys"]!.AsArray().Select(k => k!["key"]!.GetValue<string>()));
        AssertNoLeak();
    }

    [Fact]
    public void A_typed_pool_without_pool_mode_stops_the_platform_at_start() =>
        Assert.Contains("upstreamKeys is not pool", StartFails(Seed(native: "\"poolKeyVariables\": [\"X\"],")).ToString());

    [Theory]
    [InlineData("\"upstreamKeys\": \"registration\"", "needs a Vercel account access token")]
    [InlineData("\"upstreamKeys\": \"pool\"", "names none in poolKeyVariables")]
    [InlineData("\"poolKeyVariables\": \"X\"", "upstreamKeys is not pool")]
    [InlineData("\"inferenceRegion\": \"mars\"", "inferenceRegion 'mars'")]
    [InlineData("\"attribution\": \"yes\"", "must be true or false")]
    [InlineData("\"tags\": \"a\"", "unknown Vercel setting 'tags'")]
    [InlineData("\"budgetUsd\": \"5\"", "upstreamKeys is not registration")]
    [InlineData("\"upstreamKeys\": \"pool\", \"poolKeyVariables\": \"VERCEL_KEY_2\", \"readySeconds\": \"3\"", "upstreamKeys is not registration")]
    public void A_bad_setting_stops_the_platform_at_start(string settings, string expected) =>
        Assert.Contains(expected, StartFails(Seed(settings)).ToString());

    [Theory]
    [InlineData("vck_TangkraftAccountIsAGatewayKey0000000000000000000", "", "holds an AI Gateway key")]
    [InlineData("emu_acct_tangkraft", ", \"readySeconds\": \"31\"", "at most 30")]
    [InlineData("emu_acct_tangkraft", ", \"budgetUsd\": \"0.50\"", "budgetUsd")]
    [InlineData("emu_acct_tangkraft", ", \"keyPrefix\": \"AIPP_\"", "keyPrefix")]
    [InlineData("emu_acct_tangkraft", ", \"upstreamKeys\": \"per-key\"", "Use shared, pool or registration")]
    public void A_bad_registration_setting_stops_the_platform_at_start(string accountToken, string settings, string expected)
    {
        var seed = Seed("\"upstreamKeys\": \"registration\"" + settings, native: "\"adminKeyVariable\": \"VERCEL_ACCOUNT\",");
        if (settings.Contains("per-key", StringComparison.Ordinal)) seed = Seed("\"upstreamKeys\": \"per-key\"", native: "\"adminKeyVariable\": \"VERCEL_ACCOUNT\",");
        var e = StartFails(seed, new() { ["VERCEL_ACCOUNT"] = accountToken }).ToString();
        Assert.Contains(expected, e);
        Assert.DoesNotContain("vck_", e);
        Assert.DoesNotContain("emu_acct_", e);
    }

    [Fact]
    public void Passthrough_is_refused_because_only_the_full_data_plane_removes_the_callers_routing() =>
        Assert.Contains("cannot use the passthrough data plane", StartFails(Seed(dataPlane: "passthrough")).ToString());

    // =========================================================================================
    // mutation checks: each protection, removed, is caught
    // =========================================================================================

    [Fact]
    public void Each_protection_is_load_bearing()
    {
        var provider = new VercelProvider(null!, new EmulatorConfig(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<VercelProvider>.Instance);
        var upstream = new UpstreamConfig { Id = "x" };
        // The key shape: any vck_ value, not only the presented one.
        Assert.Equal("a [redacted] b", provider.ScrubText(upstream, "a vck_someone0elses0key b"));
        Assert.Equal("nothing here", provider.ScrubText(upstream, "nothing here"));
        Assert.Matches(VercelProvider.KeyShape, Second);

        // Routing members, in every place the gateway puts them, and provider names in error text.
        var answer = JsonNode.Parse("""
            {"choices":[{"message":{"content":"hi","provider_metadata":{"gateway":{"routing":{"resolvedProvider":"azure"}}}},"delta":{"provider_metadata":{}}}],
             "response":{"provider_metadata":{}},"generationId":"gen_1","providerMetadata":{},
             "error":{"message":"Rate limit for x on azure. Providers considered: azure.","param":{"name":"E"}}}
            """)!.AsObject();
        Assert.True(provider.SanitizeAnswer(upstream, answer));
        var text = answer.ToJsonString();
        Assert.DoesNotContain("provider_metadata", text);
        Assert.DoesNotContain("providerMetadata", text);
        Assert.DoesNotContain("generationId", text);
        Assert.DoesNotContain("azure", text);
        Assert.Contains("on the model service", text);
        Assert.Equal("hi", answer["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.False(provider.SanitizeAnswer(upstream, JsonNode.Parse("""{"choices":[{"message":{"content":"clean"}}]}""")!.AsObject()));

        // Classification of the measured refusals.
        UpstreamRefusalKind? Kind(int status, string body) => provider.Classify(upstream, status, body)?.Kind;
        Assert.Equal(UpstreamRefusalKind.ModelNotServed, Kind(403, """{"error":{"message":"Free tier users do not have access to this model.","type":"no_providers_available"}}"""));
        Assert.Equal(UpstreamRefusalKind.ModelNotServed, Kind(404, """{"error":{"message":"Model 'a/b' not found","type":"model_not_found"}}"""));
        Assert.Equal(UpstreamRefusalKind.ModelNotServed, Kind(400, """{"error":{"message":"No provider supports the requested inference region.","type":"invalid_request_error","param":{"name":"NoInferenceEndpointProvidersError"}}}"""));
        Assert.Equal(UpstreamRefusalKind.RateLimit, Kind(429, """{"error":{"type":"rate_limit_exceeded"}}"""));
        Assert.Null(Kind(401, """{"error":{"type":"authentication_error"}}"""));
        Assert.Null(Kind(403, """{"error":{"message":"Spend report access requires a paid plan.","type":"forbidden"}}"""));
        Assert.Null(Kind(400, """{"error":{"message":"Invalid parameter 'temperature'.","type":"invalid_request_error"}}"""));
    }
}

[CollectionDefinition(nameof(VercelGatewayCollection), DisableParallelization = true)]
public sealed class VercelGatewayCollection;
