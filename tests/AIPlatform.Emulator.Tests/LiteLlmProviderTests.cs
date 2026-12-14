using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The <c>litellm</c> native-key provider against a stub of the proxy's key API. The stub answers the way
/// v1.113.4 was observed to: a key value must start with <c>sk-</c>, a key is addressed by the SHA-256 of its
/// value, an empty model list means every model, a missing key is 404, and the answer names the model the caller sent.
/// </summary>
public sealed class LiteLlmProviderTests : IAsyncLifetime
{
    private const string Master = "sk-master-for-tests-0123456789";

    private WebApplication? _proxy;
    private readonly StubProxy _stub = new(Master);
    private readonly List<IDisposable> _platforms = [];

    private static string Seed(string dataPlane, string keys = "mirrored", string keyPrefix = "aip_") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true, "keyPrefix": "{{keyPrefix}}",
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "fake", "kind": "fake" },
            { "id": "proxy", "kind": "openai-compatible", "baseUrl": "http://proxy.test/v1", "anthropicBaseUrl": "http://proxy.test",
              "apiKeyVariable": "PROXY_MASTER", "dataPlane": "{{dataPlane}}",
              "native": { "kind": "litellm", "keys": "{{keys}}", "adminKeyVariable": "PROXY_MASTER" } }
          ],
          "models": [
            { "id": "chat-a", "family": "fake", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "fake", "deployment": "fake-small" },
            { "id": "lite-chat", "family": "gw", "protocols": ["openai.chat", "anthropic.messages"], "geography": ["DE"], "upstream": "proxy", "deployment": "lite-chat" },
            { "id": "mapped", "family": "gw", "protocols": ["openai.chat"], "geography": ["DE"], "upstream": "proxy", "deployment": "group-b" }
          ],
          "tierDefaults": { "chat": "mapped" }
        }
        """;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _proxy = builder.Build();
        _stub.Map(_proxy);
        await _proxy.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_proxy is not null) await _proxy.DisposeAsync();
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("PROXY_MASTER", Master);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _proxy!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private static readonly object AllRoles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "lite-chat" }, new { name = "chat-a" } },
        dataBoundary = new[] { "EU" },
    };

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAllAsync(HttpClient c)
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await RegisterAsync(c, token, "thin", "app", AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private const string Stage = "/api/v1/projects/thin/apps/app/stages/dev";

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_credential_gets_one_virtual_key_scoped_like_the_grant_and_nothing_is_stored(string dataPlane)
    {
        var (factory, c) = Platform(Seed(dataPlane));
        var (_, key, id) = await RegisterAllAsync(c);

        var (keyId, native) = Assert.Single(_stub.Keys);
        Assert.Equal(["group-b", "lite-chat"], native.Models.Order(StringComparer.Ordinal));
        // The limit is enforced once: by the proxy when it serves the bytes, by the platform otherwise.
        Assert.Equal(dataPlane == "passthrough" ? 200_000 : null, native.TokensPerMinute);
        Assert.False(native.Blocked);
        Assert.Equal($"aip/thin/app/dev/{id}", native.Alias);
        Assert.Equal(id, native.Metadata!["aip_credential"]!.GetValue<string>());
        Assert.Equal(Mikkel, native.Metadata["developer"]!.GetValue<string>());
        Assert.NotNull(native.Duration);

        // The platform keeps the proxy's id of the key (a hash), never a value: the value is derived again when needed.
        var state = factory.Services.GetRequiredService<PlatformStore>().Doc.Credentials.Single(x => x.Id == id).Native!["proxy"];
        Assert.Equal((keyId, null), (state.KeyId, state.Secret));

        var chat = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        var presented = _stub.LastBearer!;
        Assert.StartsWith("sk-", presented);
        Assert.NotEqual(key, presented);
        Assert.Equal(keyId, LiteLlmProvider.KeyIdOf(presented));
        Assert.Equal("group-b", _stub.LastModel);
        // What the proxy says about itself and its provider stays inside (spec §9.8).
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("x-litellm-", StringComparison.OrdinalIgnoreCase) || h.Key.StartsWith("llm_provider-", StringComparison.OrdinalIgnoreCase));
        Assert.True(chat.Response.Headers.Contains("ai-platform-geography"));
    }

    [Fact]
    public async Task A_grant_change_rescopes_the_key_and_an_empty_scope_is_never_an_empty_list()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (token, _, _) = await RegisterAllAsync(c);
        var native = Assert.Single(_stub.Keys).Value;

        await SendAsync(c, HttpMethod.Put, Stage, token, new { roles = new object[] { new { name = "lite-chat" } }, requestedLimits = new { tokensPerMinute = 500 } });
        Assert.Equal((500, "lite-chat"), (native.TokensPerMinute, Assert.Single(native.Models)));

        // Only a model of another upstream is left. To this proxy an empty list would open every model.
        await SendAsync(c, HttpMethod.Put, Stage, token, new { roles = new object[] { new { name = "chat-a" } } });
        Assert.Equal("no-default-models", Assert.Single(native.Models));
        Assert.DoesNotContain(_stub.Bodies, b => b["models"] is JsonArray { Count: 0 });
    }

    [Fact]
    public async Task Suspend_blocks_resume_unblocks_and_revoke_deletes_only_this_platforms_key()
    {
        var (_, c) = Platform(Seed("passthrough"));
        // A key the organisation made itself, before the platform came.
        _stub.Keys["their-own"] = new StubKey { Alias = "team-data", Models = ["lite-chat"] };
        var (token, _, id) = await RegisterAllAsync(c);
        var (keyId, native) = _stub.Keys.Single(k => k.Key != "their-own");

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        await SendAsync(c, HttpMethod.Post, Stage + "/suspend", admin, new { reason = "test" });
        Assert.True(native.Blocked);
        await SendAsync(c, HttpMethod.Post, Stage + "/resume", admin, new { });
        Assert.False(native.Blocked);

        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"{Stage}/credentials/{id}", token)).Status);
        Assert.Equal("their-own", Assert.Single(_stub.Keys).Key);
        Assert.Contains($"POST /key/delete {keyId}", _stub.Calls);
    }

    [Fact]
    public async Task A_proxy_that_lost_its_keys_is_refilled_with_the_same_value()
    {
        var (_, c) = Platform(Seed("passthrough"));
        var (_, key, _) = await RegisterAllAsync(c);
        var before = Assert.Single(_stub.Keys).Key;
        _stub.Keys.Clear();
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "lite-chat")).Status);
        Assert.Equal(before, Assert.Single(_stub.Keys).Key);
    }

    [Fact]
    public async Task Usage_is_read_per_key_and_model_group_into_the_ledger()
    {
        var (factory, c) = Platform(Seed("passthrough"));
        var (token, key, _) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "lite-chat")).Status);
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "chat")).Status);

        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=thin&groupBy=platformModel", token);
        var rows = usage.Body!["rows"]!.AsArray().ToDictionary(r => r!["platformModel"]!.GetValue<string>(), r => (r!["requests"]!.GetValue<long>(), r["inputTokens"]!.GetValue<long>(), r["outputTokens"]!.GetValue<long>()));
        Assert.Equal((1, 3, 5), rows["lite-chat"]);
        Assert.Equal((1, 3, 5), rows["mapped"]);
    }

    [Fact]
    public async Task With_caller_keys_and_an_sk_prefix_the_platform_key_is_the_virtual_key()
    {
        var (_, c) = Platform(Seed("passthrough", "caller", "sk-"));
        var (token, key, id) = await RegisterAllAsync(c);
        Assert.StartsWith("sk-", key);
        var (keyId, native) = Assert.Single(_stub.Keys);
        Assert.Equal(LiteLlmProvider.KeyIdOf(key), keyId);

        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(c, key, "lite-chat")).Status);
        Assert.Equal(key, _stub.LastBearer);
        // The migration path: the same key works against the proxy directly.
        var direct = await SendAsync(_proxy!.GetTestClient(), HttpMethod.Post, "/v1/chat/completions", key, new { model = "lite-chat", messages = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, direct.Status);

        // Re-scoped by id: the platform no longer has the value.
        await SendAsync(c, HttpMethod.Put, Stage, token, new { roles = new object[] { new { name = "lite-chat" } } });
        Assert.Equal("lite-chat", Assert.Single(native.Models));

        // Lost at the proxy: it cannot be made again, and no key with an unknown value appears.
        _stub.Keys.Clear();
        Assert.Equal(HttpStatusCode.BadGateway, (await ChatAsync(c, key, "lite-chat")).Status);
        await SendAsync(c, HttpMethod.Put, Stage, token, new { roles = new object[] { new { name = "chat" } } });
        Assert.Empty(_stub.Keys);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"{Stage}/credentials/{id}", token)).Status);
    }

    [Fact]
    public async Task With_caller_keys_and_the_default_prefix_the_proxy_refuses_the_value_and_the_mint_fails_with_502()
    {
        var (_, c) = Platform(Seed("passthrough", "caller"));
        var token = await TokenAsync(c, Mikkel);
        await RegisterWithoutKeyAsync(c, token, "thin", "app", AllRoles);
        // spec §8.8.1 [D9.8-16]: the key could never work at the proxy the grant resolves to, so it is not minted.
        var mint = await MintAsync(c, token, "thin", "app");
        Assert.Equal((HttpStatusCode.BadGateway, "upstream_unavailable"), (mint.Status, (string?)mint.Body!["code"]));
        Assert.Null(mint.Body["key"]);
        Assert.Empty(_stub.Keys);
    }

    // ---- the stub ----

    [Fact]
    public void Any_virtual_key_shaped_text_is_scrubbed_not_only_the_presented_one()
    {
        Assert.Equal("key [redacted] refused", LiteLlmProvider.Scrub("key sk-someone0elses0key refused"));
        Assert.Equal("task-summary risk-high", LiteLlmProvider.Scrub("task-summary risk-high"));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_caller_cannot_route_the_proxy_to_another_model_group_by_header_or_by_body_on_either_plane(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        // The proxy's client fallbacks (and guardrail and deployment choices) are the platform's 400 on both planes:
        // a caller who asks for them is told, never quietly served without them.
        var before = _stub.LastInference;
        var steered = await SteeringChatAsync(c, key, "lite-chat");
        Assert.Equal(HttpStatusCode.BadRequest, steered.Status);
        Assert.Equal("fallbacks", steered.Body!["error"]!["param"]!.GetValue<string>());
        Assert.Same(before, _stub.LastInference);   // nothing was sent
        foreach (var (field, value) in new (string, JsonNode)[]
        {
            ("guardrails", new JsonArray("none")), ("metadata", new JsonObject { ["guardrails"] = new JsonObject { ["hide_secrets"] = false } }),
            ("tags", new JsonArray("eu-west")), ("api_base", "http://elsewhere.test"), ("user_config", new JsonObject()), ("router_settings_override", new JsonObject()),
        })
        {
            var body = new JsonObject { ["model"] = "lite-chat", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }), [field] = value };
            var answer = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, body, r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key));
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.StartsWith(field, answer.Body!["error"]!["param"]!.GetValue<string>());
        }
        Assert.Same(before, _stub.LastInference);
        // The header way is closed too, and ordinary metadata still goes.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new JsonObject { ["model"] = "lite-chat", ["metadata"] = new JsonObject { ["team"] = "kundeservice" }, ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }) },
            r => { r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key); r.Headers.TryAddWithoutValidation("ai-model-id", SteeredModel); })).Status);
        Assert.Equal("lite-chat", _stub.LastModel);
        Assert.False(_stub.LastHeaders!.ContainsKey("ai-model-id"));
        Assert.Equal("kundeservice", _stub.LastInference!["metadata"]!["team"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_caller_cannot_bring_its_own_key_region_or_cache_and_its_end_user_id_never_reaches_the_proxy(string dataPlane)
    {
        var (_, c) = Platform(Seed(dataPlane));
        var (_, key, _) = await RegisterAllAsync(c);
        // The key every request of this credential uses tells the proxy never to store an answer; it outranks the body.
        Assert.True(Assert.Single(_stub.Keys).Value.Metadata!["cache"]!["no-store"]!.GetValue<bool>());
        var before = _stub.LastInference;
        foreach (var (field, value, param) in new (string, JsonNode, string)[]
        {
            ("api_key", "sk-someone-elses-deployment-key", "api_key"),
            ("vertex_location", "us-central1", "vertex_location"), ("aws_region_name", "us-east-1", "aws_region_name"),
            ("extra_body", new JsonObject { ["api_key"] = "x" }, "extra_body"), ("extra_headers", new JsonObject { ["x"] = "y" }, "extra_headers"),
            ("cache", new JsonObject { ["ttl"] = 86400, ["namespace"] = "shared" }, "cache"), ("mock_response", "free", "mock_response"),
        })
        {
            var body = new JsonObject { ["model"] = "lite-chat", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }), [field] = value };
            var answer = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, body, r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key));
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal(param, answer.Body!["error"]!["param"]!.GetValue<string>());
        }
        Assert.Same(before, _stub.LastInference);   // nothing was sent

        // Attribution members are removed, and the proxy's cache header does not reach it; the rest goes as sent.
        var ok = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new JsonObject
            {
                ["model"] = "lite-chat", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }),
                ["metadata"] = new JsonObject { ["trace_user_id"] = "anders.berg@tangkraft.test", ["end_user"] = "anders", ["team"] = "kundeservice" },
            },
            r => { r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key); r.Headers.TryAddWithoutValidation("Cache-Control", "s-maxage=86400"); });
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("""{"team":"kundeservice"}""", _stub.LastInference!["metadata"]!.ToJsonString());
        Assert.False(_stub.LastHeaders!.ContainsKey("cache-control"));
    }

    [Fact]
    public async Task The_operator_may_let_a_caller_turn_the_proxy_cache_off_but_not_on()
    {
        var seed = Seed("full").Replace("\"dataPlane\":", """
            "requestFields": { "cache": { "action": "allow", "values": [{ "no-store": true }, { "no-cache": true }] } }, "dataPlane":
            """);
        Assert.Contains("requestFields", seed);
        var (_, c) = Platform(seed);
        var (_, key, _) = await RegisterAllAsync(c);
        async Task<HttpStatusCode> With(JsonNode cache) => (await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new JsonObject { ["model"] = "lite-chat", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }), ["cache"] = cache },
            r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key))).Status;
        Assert.Equal(HttpStatusCode.OK, await With(new JsonObject { ["no-store"] = true }));
        Assert.Equal(HttpStatusCode.BadRequest, await With(new JsonObject { ["ttl"] = 600 }));
    }

    private sealed class StubKey
    {
        public List<string> Models { get; set; } = [];
        public long? TokensPerMinute { get; set; }
        public bool Blocked { get; set; }
        public string? Alias { get; set; }
        public string? Duration { get; set; }
        public JsonObject? Metadata { get; set; }
        public ConcurrentDictionary<string, long> Requests { get; } = new(StringComparer.Ordinal);
    }

    private sealed class StubProxy(string master)
    {
        public ConcurrentDictionary<string, StubKey> Keys { get; } = new(StringComparer.Ordinal);
        public ConcurrentQueue<string> Calls { get; } = new();
        public ConcurrentQueue<JsonObject> Bodies { get; } = new();
        public string? LastBearer { get; private set; }
        public string? LastModel { get; private set; }
        public JsonObject? LastInference { get; private set; }
        public Dictionary<string, string>? LastHeaders { get; private set; }

        private static IResult Error(int status, string type, string message) =>
            Results.Json(new { error = new { message, type, param = (string?)null, code = status.ToString() } }, statusCode: status);

        private static string Bearer(HttpContext http) => http.Request.Headers.Authorization.ToString() is { Length: > 7 } a ? a[7..] : "";

        private static string IdOf(string keyOrId) => keyOrId.StartsWith("sk-", StringComparison.Ordinal) ? LiteLlmProvider.KeyIdOf(keyOrId) : keyOrId;

        private static void Apply(StubKey key, JsonObject body)
        {
            if (body["models"] is JsonArray models) key.Models = models.Select(m => (string)m!).ToList();
            if (body.ContainsKey("tpm_limit")) key.TokensPerMinute = (long?)body["tpm_limit"];
            if (body["blocked"] is JsonValue blocked) key.Blocked = (bool)blocked;
            if (body["key_alias"] is JsonValue alias) key.Alias = (string?)alias;
            if (body["duration"] is JsonValue duration) key.Duration = (string?)duration;
            if (body["metadata"] is JsonObject metadata) key.Metadata = (JsonObject)metadata.DeepClone();
        }

        public void Map(WebApplication app)
        {
            async Task<IResult> Admin(HttpContext http, Func<JsonObject, IResult> act)
            {
                if (Bearer(http) != master) return Error(401, "auth_error", "Authentication Error, Invalid API key provided.");
                var body = http.Request.Method == "POST" ? await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? [] : [];
                Bodies.Enqueue(body);
                return act(body);
            }

            app.MapPost("/key/generate", (Delegate)((HttpContext http) => Admin(http, body =>
            {
                var value = (string?)body["key"] ?? "sk-" + Guid.NewGuid().ToString("n");
                if (!value.StartsWith("sk-", StringComparison.Ordinal)) return Error(400, "invalid_request_error", "Invalid key format. LiteLLM Virtual Key must start with 'sk-'.");
                if ((string?)body["key_alias"] is { } alias && Keys.Values.Any(k => k.Alias == alias)) return Error(400, "bad_request_error", $"Key with alias '{alias}' already exists.");
                var key = new StubKey();
                Apply(key, body);
                Keys[IdOf(value)] = key;
                Calls.Enqueue($"POST /key/generate {IdOf(value)}");
                return Results.Json(new { key = value, token = IdOf(value) });
            })));
            app.MapPost("/key/update", (Delegate)((HttpContext http) => Admin(http, body =>
            {
                var id = IdOf((string)body["key"]!);
                Calls.Enqueue($"POST /key/update {id}");
                if (!Keys.TryGetValue(id, out var key)) return Error(404, "not_found_error", "Key not found.");
                Apply(key, body);
                return Results.Json(new { key = id });
            })));
            foreach (var (path, blocked) in new[] { ("/key/block", true), ("/key/unblock", false) })
                app.MapPost(path, (Delegate)((HttpContext http) => Admin(http, body =>
                {
                    var id = IdOf((string)body["key"]!);
                    Calls.Enqueue($"POST {path} {id}");
                    if (!Keys.TryGetValue(id, out var key)) return Error(404, "not_found_error", "Key not found.");
                    key.Blocked = blocked;
                    return Results.Json(new { token = id, blocked });
                })));
            app.MapPost("/key/delete", (Delegate)((HttpContext http) => Admin(http, body =>
            {
                var ids = body["keys"]!.AsArray().Select(k => IdOf((string)k!)).ToList();
                foreach (var id in ids) Calls.Enqueue($"POST /key/delete {id}");
                var deleted = ids.Where(id => Keys.TryRemove(id, out _)).ToList();
                return deleted.Count == 0 ? Error(404, "invalid_request_error", "{'error': 'No keys found'}") : Results.Json(new { deleted_keys = deleted });
            })));
            app.MapGet("/user/daily/activity", (Delegate)((HttpContext http) => Admin(http, _ =>
            {
                var groups = new JsonObject();
                if (Keys.TryGetValue(http.Request.Query["api_key"].ToString(), out var key))
                    foreach (var (model, requests) in key.Requests)
                        groups[model] = new JsonObject { ["metrics"] = new JsonObject { ["successful_requests"] = requests, ["prompt_tokens"] = 3 * requests, ["completion_tokens"] = 5 * requests, ["failed_requests"] = 2 } };
                return Results.Json(new JsonObject
                {
                    ["results"] = new JsonArray(new JsonObject { ["date"] = "2026-01-01", ["breakdown"] = new JsonObject { ["model_groups"] = groups, ["models"] = new JsonObject() } }),
                    ["metadata"] = new JsonObject { ["page"] = 1, ["total_pages"] = 1, ["has_more"] = false },
                });
            })));

            async Task<IResult> Inference(HttpContext http)
            {
                var presented = Bearer(http) is { Length: > 0 } b ? b : http.Request.Headers["x-api-key"].ToString();
                LastBearer = presented;
                var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? [];
                LastInference = (JsonObject)body.DeepClone();
                LastHeaders = http.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
                var model = LastModel = (string?)body["model"] ?? "";
                if (!Keys.TryGetValue(IdOf(presented), out var key)) return Error(401, "token_not_found_in_db", "Authentication Error, Invalid API key provided.");
                if (key.Blocked) return Error(401, "auth_error", "Authentication Error, Key is blocked.");
                if (key.Models.Count > 0 && !key.Models.Contains(model)) return Error(403, "key_model_access_denied", $"The requested model '{model}' is not available for this API key.");
                key.Requests.AddOrUpdate(model, 1, (_, n) => n + 1);
                http.Response.Headers["x-litellm-model-api-base"] = "http://provider.internal.test/v1";
                http.Response.Headers["x-litellm-key-spend"] = "0.0";
                http.Response.Headers["llm_provider-server"] = "provider";
                return Results.Json(new
                {
                    id = "chatcmpl-stub", @object = "chat.completion", model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "Hello." }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 3, completion_tokens = 5, total_tokens = 8 },
                });
            }
            app.MapPost("/v1/chat/completions", (Delegate)Inference);
        }
    }
}
