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
/// The Anthropic API as an upstream, in both key modes (one shared key, a pool of operator-made keys), with and
/// without attribution, against a hostile <c>FakeAnthropicApp</c> in-process: its organisation holds keys of other
/// products the platform must never change, its errors can quote any key, and one of its answers carries the key in
/// a header. Every test ends with a leak scan of what the platform answered and logged.
/// </summary>
[Collection(nameof(AnthropicCollection))]
public sealed class AnthropicProviderTests : IAsyncLifetime
{
    private const string Instance = "aip-test";

    private WebApplication? _anthropic;
    private readonly FakeVendorState _state = new() { ApiKey = "sk-ant-api03-unused-single-key-0000" };
    private readonly FakeAnthropicOrg _org = new();
    private FakeAnthropicKey _k1 = null!, _k2 = null!, _foreign = null!, _foreignAdmin = null!;
    private readonly List<IDisposable> _platforms = [];
    private readonly List<(string What, string Text)> _seen = [];
    private readonly List<string> _logs = [];
    private readonly TimeSpan _backoff = AnthropicProvider.ProfileBackoff, _refused = AnthropicProvider.RefusedFor, _young = AnthropicProvider.YoungProfile;

    private static string Seed(string mode = "shared", string attribution = "on", string settings = "", string pool = "", string extraModels = "") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["global"] },
          "upstreams": [
            { "id": "anthropic", "kind": "openai-compatible", "baseUrl": "http://api.anthropic.test/v1", "anthropicBaseUrl": "http://api.anthropic.test",
              "apiKeyVariable": "ANTHROPIC_KEY",
              "native": { "kind": "anthropic", "keys": "mirrored", "adminUrl": "http://api.anthropic.test/v1/organizations", "adminKeyVariable": "ANTHROPIC_ADMIN_KEY",
                "poolKeyVariables": [{{pool}}],
                "settings": { "upstreamKeys": "{{mode}}", "attribution": "{{attribution}}", "accessType": "application", "instance": "{{Instance}}"{{settings}} } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "claude-fake", "protocols": ["anthropic.messages"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-fake-small" },
            { "id": "chat-large", "family": "claude-fake", "protocols": ["anthropic.messages", "openai.chat"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-fake-large" },
            { "id": "chat-gone", "family": "claude-fake", "protocols": ["anthropic.messages"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-fake-retired" }{{extraModels}}
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    private const string PoolVariables = "\"ANTHROPIC_KEY_2\"";

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _anthropic = builder.Build();
        // The platform's two keys, and two of other products in the same organisation.
        _k1 = new FakeAnthropicKey { Name = "aipp-pool-1" };
        _k2 = new FakeAnthropicKey { Name = "aipp-pool-2", ExpiresAt = DateTimeOffset.UtcNow.AddHours(5) };
        _foreign = new FakeAnthropicKey { Name = "another-product-prod", Foreign = true };
        _foreignAdmin = new FakeAnthropicKey { Name = "another-team", Foreign = true, WorkspaceId = null };
        _org.Keys.AddRange([_foreign, _k1, _foreignAdmin, _k2]);
        FakeAnthropicApp.Map(_anthropic, _state, _org);
        await _anthropic.StartAsync();
        AnthropicProvider.ProfileBackoff = TimeSpan.FromMinutes(10);
        AnthropicProvider.RefusedFor = TimeSpan.FromMinutes(10);
        AnthropicProvider.YoungProfile = TimeSpan.Zero;
    }

    public async ValueTask DisposeAsync()
    {
        AnthropicProvider.ProfileBackoff = _backoff;
        AnthropicProvider.RefusedFor = _refused;
        AnthropicProvider.YoungProfile = _young;
        foreach (var p in _platforms) p.Dispose();
        if (_anthropic is not null) await _anthropic.DisposeAsync();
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

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed, string? dataDir = null, bool adminKey = true,
        FakeAnthropicKey? shared = null, FakeAnthropicKey? second = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", dataDir ?? NewDataDir());
            b.UseSetting("ANTHROPIC_KEY", (shared ?? _k1).Secret);
            b.UseSetting("ANTHROPIC_KEY_2", (second ?? _k2).Secret);
            b.UseSetting("ANTHROPIC_ADMIN_KEY", adminKey ? _org.AdminKey : "");
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _anthropic!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l =>
            {
                l.ClearProviders();
                l.SetMinimumLevel(LogLevel.Trace);
                l.AddProvider(new LogCapture(_logs));
                if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole();
            });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateDefaultClient(new Recorder(_seen)));
    }

    private static readonly object AllRoles = new
    {
        roles = new object[] { new { name = "chat-fast" }, new { name = "chat-large" }, new { name = "chat-gone" } },
        dataBoundary = new[] { "global" },
    };

    private static async Task<(string Token, string Key)> RegisterAllAsync(HttpClient c, string project = "an", string app = "app")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, _) = await RegisterAsync(c, token, project, app, AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key);
    }

    private static object Body(string model, string text = "Say hello.", bool stream = false) =>
        new { model, max_tokens = 64, stream, messages = new[] { new { role = "user", content = text } } };

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Messages(HttpClient c, string key, object body,
        string path = "/anthropic/v1/messages", Action<HttpRequestMessage>? tweak = null, bool version = true) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            if (version) r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            tweak?.Invoke(r);
        });

    private static async Task<(HttpStatusCode Status, string Text, HttpResponseMessage Response)> Raw(HttpClient c, string key, object body, string path = "/anthropic/v1/messages")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent(body) };
        if (path.StartsWith("/anthropic")) { request.Headers.TryAddWithoutValidation("x-api-key", key); request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var response = await c.SendAsync(request, Ct);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct), response);
    }

    private static StringContent JsonContent(object body) => new(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private FakeVendorSeen LastInference => _state.Seen.Last(s => s.Path.StartsWith("/v1/messages") || s.Path == "/v1/chat/completions");

    private int Inferences => _state.Seen.Count(s => s.Path.StartsWith("/v1/messages") || s.Path == "/v1/chat/completions");

    /// <summary>Nothing shaped like an Anthropic key, and no key of the organisation, in anything the platform
    /// answered or logged.</summary>
    private void AssertNoKeyLeaked()
    {
        var secrets = _org.Keys.Select(k => k.Secret).Append(_org.AdminKey).Append(_state.ApiKey).ToList();
        Assert.NotEmpty(_seen);
        foreach (var (what, text) in _seen)
        {
            Assert.False(text.Contains("sk-ant-", StringComparison.Ordinal), $"{what} carries something shaped like an Anthropic key.");
            foreach (var secret in secrets) Assert.False(text.Contains(secret[^12..], StringComparison.Ordinal), $"{what} carries the end of a key.");
        }
        List<string> logs;
        lock (_logs) logs = [.. _logs];
        Assert.Contains(logs, l => l.Contains("System.Net.Http.HttpClient.upstream", StringComparison.Ordinal));
        foreach (var line in logs)
            Assert.False(line.Contains("sk-ant-", StringComparison.Ordinal), $"A log line carries an Anthropic key: {line[..Math.Min(100, line.Length)]}");
    }

    /// <summary>No key of anyone else in the organisation was ever changed.</summary>
    private void AssertForeignKeysUntouched()
    {
        Assert.DoesNotContain(_org.Mutations, m => m.KeyId == _foreign.Id || m.KeyId == _foreignAdmin.Id);
        Assert.Equal(("active", "active"), (_foreign.Status, _foreignAdmin.Status));
    }

    // =========================================================================================
    // shared key + attribution
    // =========================================================================================

    [Fact]
    public async Task Shared_mode_sends_the_key_in_x_api_key_only_with_the_registrations_profile_and_the_callers_model_back()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var message = await Messages(c, key, Body("chat-fast"), tweak: r => r.Headers.TryAddWithoutValidation("anthropic-user-profile-id", "uprof_01CallerPickedThisOne00000"));
        Assert.Equal(HttpStatusCode.OK, message.Status);
        var seen = LastInference;
        Assert.Equal(_k1.Secret, seen.Headers["x-api-key"]);
        Assert.False(seen.Headers.ContainsKey("authorization"));
        Assert.DoesNotContain(seen.Headers.Values, v => v.Contains(key));
        Assert.Equal("claude-fake-small", JsonNode.Parse(seen.Body)!["model"]!.GetValue<string>());
        Assert.Equal("chat-fast", message.Body!["model"]!.GetValue<string>());   // §9.4

        // One profile, made by the platform, never the caller's: no name, no email, an opaque reference.
        var profileId = seen.Headers["anthropic-user-profile-id"];
        Assert.StartsWith("uprof_", profileId);
        Assert.NotEqual("uprof_01CallerPickedThisOne00000", profileId);
        var profile = Assert.Single(_org.Profiles.Values);
        Assert.Equal(profileId, profile["id"]!.GetValue<string>());
        Assert.Equal("application", profile["access_type"]!.GetValue<string>());
        Assert.Null(profile["name"]);
        var reference = profile["external_user_details"]!["reference_id"]!.GetValue<string>();
        Assert.StartsWith("aipreg_", reference);
        Assert.DoesNotContain("an/app", profile.ToJsonString());
        Assert.DoesNotContain("tangkraft", profile.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(Instance, profile["metadata"]!["aip-platform"]!.GetValue<string>());
        // The profile was made with the inference key; the admin key cannot.
        Assert.Equal(_k1.Secret, _state.Seen.Single(s => s.Path == "/v1/user_profiles").Headers["x-api-key"]);

        // The organisation's identifiers and limits stay behind.
        Assert.False(message.Response.Headers.Contains("request-id"));
        Assert.False(message.Response.Headers.Contains("anthropic-organization-id"));
        Assert.False(message.Response.Headers.Contains("anthropic-workspace-id"));
        Assert.DoesNotContain(message.Response.Headers, h => h.Key.StartsWith("anthropic-ratelimit-"));

        // Every request of the registration carries the same profile: count_tokens and a stream.
        var count = await Messages(c, key, new { model = "chat-fast", messages = new[] { new { role = "user", content = "Hej" } } }, "/anthropic/v1/messages/count_tokens");
        Assert.Equal(HttpStatusCode.OK, count.Status);
        Assert.Equal(profileId, LastInference.Headers["anthropic-user-profile-id"]);
        var stream = await Raw(c, key, Body("chat-fast", stream: true));
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        Assert.Contains("\"model\":\"chat-fast\"", stream.Text);   // in message_start
        Assert.DoesNotContain("\"model\":\"claude-fake-small\"", stream.Text);
        Assert.Equal(profileId, LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal(1, _org.ProfileCreates);

        // A second registration gets its own profile.
        var (_, other) = await RegisterAllAsync(c, "an2");
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, other, Body("chat-fast"))).Status);
        Assert.NotEqual(profileId, LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal(2, _org.ProfileCreates);

        Assert.Empty(_org.AdminCalls);   // no admin key, no Admin API
        Assert.Empty(_org.Mutations);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Twenty_parallel_first_requests_make_exactly_one_profile_and_a_restart_reuses_it()
    {
        _org.ProfileCreateDelay = TimeSpan.FromMilliseconds(300);
        var dir = NewDataDir();
        var (_, c) = Platform(Seed(), dir, adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var answers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Messages(c, key, Body("chat-fast"))));
        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Equal(1, _org.ProfileCreates);
        var profileId = Assert.Single(_org.Profiles.Keys);
        Assert.All(_state.Seen.Where(s => s.Path == "/v1/messages"), s => Assert.Equal(profileId, s.Headers["anthropic-user-profile-id"]));

        // The id is in the platform's state: a restart does not make another.
        _platforms[0].Dispose();
        var (_, again) = Platform(Seed(), dir, adminKey: false);
        Assert.Equal(HttpStatusCode.OK, (await Messages(again, key, Body("chat-fast"))).Status);
        Assert.Equal(profileId, LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal(1, _org.ProfileCreates);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_profile_the_service_no_longer_knows_is_made_again_once_and_the_caller_never_sees_the_400()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var first = Assert.Single(_org.Profiles.Keys);

        // The organisation lost it (another organisation's key, a reset): the service answers 400 naming the id.
        _org.Profiles.Clear();
        _org.EverMade.Clear();
        var before = Inferences;
        var answer = await Messages(c, key, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal(before + 2, Inferences);   // refused once, then sent again with the new profile
        var second = Assert.Single(_org.Profiles.Keys);
        Assert.NotEqual(first, second);
        Assert.Equal(second, LastInference.Headers["anthropic-user-profile-id"]);

        // When the new one cannot be made either, `on` sends the request unattributed rather than fail it.
        _org.Profiles.Clear();
        _org.EverMade.Clear();
        _org.FailProfileCreate = 403;
        answer = await Messages(c, key, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.False(LastInference.Headers.ContainsKey("anthropic-user-profile-id"));
        Assert.DoesNotContain(_seen, s => s.Text.Contains("user_profile_id", StringComparison.Ordinal) || s.Text.Contains("uprof_", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Required_attribution_refuses_with_a_502_when_no_profile_can_be_made_and_on_backs_off()
    {
        _org.FailProfileCreate = 403;
        var (_, strict) = Platform(Seed(attribution: "required"), adminKey: false);
        var (_, key) = await RegisterAllAsync(strict);
        var before = Inferences;
        var refused = await Messages(strict, key, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.Equal("error", refused.Body!["type"]!.GetValue<string>());
        Assert.Equal(before, Inferences);   // nothing was sent unattributed

        var (_, lenient) = Platform(Seed(attribution: "on"), adminKey: false);
        var (_, key2) = await RegisterAllAsync(lenient);
        var creates = _state.Seen.Count(s => s.Path == "/v1/user_profiles");
        Assert.Equal(HttpStatusCode.OK, (await Messages(lenient, key2, Body("chat-fast"))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Messages(lenient, key2, Body("chat-fast"))).Status);
        Assert.Equal(creates + 1, _state.Seen.Count(s => s.Path == "/v1/user_profiles"));   // backed off after the first failure
        Assert.Contains(_logs, l => l.Contains("unattributed", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task With_attribution_off_no_profile_is_made_and_a_callers_profile_header_still_does_not_travel()
    {
        var (_, c) = Platform(Seed(attribution: "off"), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        var answer = await Messages(c, key, Body("chat-fast"), tweak: r => r.Headers.TryAddWithoutValidation("anthropic-user-profile-id", "uprof_01CallerPickedThisOne00000"));
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.False(LastInference.Headers.ContainsKey("anthropic-user-profile-id"));
        Assert.Equal(0, _org.ProfileCreates);
        AssertNoKeyLeaked();
    }

    // ---- compliance-affecting members: inference_geo, speed, service_tier ----

    private const string UsModel = """
        ,
            { "id": "chat-us", "family": "claude-fake", "protocols": ["anthropic.messages"], "geography": ["US"], "upstream": "anthropic", "deployment": "claude-fake-large" }
        """;

    private static string OnPlane(string seed, string plane, string fields = "") =>
        seed.Replace("\"apiKeyVariable\": \"ANTHROPIC_KEY\",", $"\"apiKeyVariable\": \"ANTHROPIC_KEY\", \"dataPlane\": \"{plane}\"{(fields.Length > 0 ? $", \"requestFields\": {fields}" : "")},");

    private JsonObject LastSent => (JsonObject)JsonNode.Parse(LastInference.Body)!;

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_global_model_takes_only_global_standard_speed_and_its_own_tier_and_a_caller_asking_for_more_is_told(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(), plane), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        // What the platform allows goes as it came; nothing is added for a global model.
        var ok = new Dictionary<string, object> { ["model"] = "chat-fast", ["max_tokens"] = 64, ["messages"] = new[] { new { role = "user", content = "Hej" } },
            ["inference_geo"] = "global", ["speed"] = "standard", ["service_tier"] = "standard_only", ["metadata"] = new { trace = "t-7" } };
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, ok)).Status);
        Assert.Equal("global", LastSent["inference_geo"]!.GetValue<string>());
        Assert.Equal("standard_only", LastSent["service_tier"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.Null(LastSent["inference_geo"]);
        Assert.Null(LastSent["speed"]);

        var before = Inferences;
        foreach (var (field, value) in new (string, object)[] { ("inference_geo", "us"), ("speed", "fast"), ("service_tier", "priority"), ("inference_geo", 1) })
        {
            var answer = await Messages(c, key, BodyWith(field, value));
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal("invalid_request_error", answer.Body!["error"]!["type"]!.GetValue<string>());
            Assert.StartsWith("field_not_allowed: " + field + ":", answer.Body["error"]!["message"]!.GetValue<string>());
        }
        // Over the OpenAI SDK compatibility endpoint there is no inference_geo at all.
        var compat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat-large", inference_geo = "global", messages = new[] { new { role = "user", content = "Hej" } } },
            r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
        Assert.Equal(HttpStatusCode.BadRequest, compat.Status);
        Assert.Equal("inference_geo", compat.Body!["error"]!["param"]!.GetValue<string>());
        Assert.Equal(before, Inferences);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_model_declared_us_is_pinned_to_us_on_every_message_but_not_on_count_tokens(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(extraModels: UsModel), plane), adminKey: false);
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "us", "app", new { roles = new object[] { new { name = "chat-us" } }, dataBoundary = new[] { "global" } });
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-us"))).Status);
        Assert.Equal("us", LastSent["inference_geo"]!.GetValue<string>());     // the workspace default can no longer send it elsewhere
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, new { model = "chat-us", max_tokens = 64, inference_geo = "us", messages = new[] { new { role = "user", content = "Hej" } } })).Status);
        var global = await Messages(c, key, new { model = "chat-us", max_tokens = 64, inference_geo = "global", messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.Equal(HttpStatusCode.BadRequest, global.Status);
        Assert.StartsWith("field_not_allowed: inference_geo:", global.Body!["error"]!["message"]!.GetValue<string>());
        // count_tokens does not take the member (the API refuses it there); the check still holds.
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, new { model = "chat-us", messages = new[] { new { role = "user", content = "Hej" } } }, path: "/anthropic/v1/messages/count_tokens")).Status);
        var counted = (JsonObject)JsonNode.Parse(_state.Seen.Last(s => s.Path.StartsWith("/v1/messages/count_tokens")).Body)!;
        Assert.Null(counted["inference_geo"]);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_one_hour_cache_a_server_tool_or_stored_state_is_refused_by_path_and_claude_codes_own_request_goes_as_sent(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(), plane), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        var before = Inferences;
        foreach (var (json, field) in new[]
        {
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":[{"type":"text","text":"Hej","cache_control":{"type":"ephemeral","ttl":"1h"}}]}]}""", "messages[0].content[0].cache_control.ttl"),
            ("""{"model":"chat-fast","max_tokens":64,"system":[{"type":"text","text":"s","cache_control":{"type":"ephemeral","ttl":"1h"}}],"messages":[{"role":"user","content":"Hej"}]}""", "system[0].cache_control.ttl"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"tools":[{"type":"web_search_20250305","name":"web_search"}]}""", "tools[0].type"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"tools":[{"type":"code_execution_20250825","name":"code_execution"}]}""", "tools[0].type"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"container":"container_1"}""", "container"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"mcp_servers":[{"type":"url","url":"https://x.test","name":"x"}]}""", "mcp_servers"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":[{"type":"document","source":{"type":"file","file_id":"file_1"}}]}]}""", "messages[0].content[0].source.type"),
            ("""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"diagnostics":{"previous_message_id":"msg_1"}}""", "diagnostics.previous_message_id"),
        })
        {
            var answer = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
            {
                r.Headers.TryAddWithoutValidation("x-api-key", key);
                r.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            });
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Equal("invalid_request_error", answer.Body!["error"]!["type"]!.GetValue<string>());
            Assert.StartsWith($"field_not_allowed: {field}:", answer.Body["error"]!["message"]!.GetValue<string>());
        }
        Assert.Equal(before, Inferences);

        // Claude Code's shape: custom tools with a five-minute cache mark, a tool call whose input has a "type" and a
        // "ttl" of its own. It goes as sent; only metadata.user_id is removed.
        const string cc = """{"model":"chat-fast","max_tokens":64,"system":[{"type":"text","text":"s","cache_control":{"type":"ephemeral"}}],"messages":[{"role":"user","content":"Hej"},{"role":"assistant","content":[{"type":"tool_use","id":"t1","name":"Read","input":{"type":"x","cache_control":{"ttl":"1h"}}}]},{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"ok","cache_control":{"type":"ephemeral","ttl":"5m"}}]}],"tools":[{"name":"Read","input_schema":{"type":"object"},"cache_control":{"type":"ephemeral"}}],"metadata":{"user_id":"u"}}""";
        var ok = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Content = new StringContent(cc, System.Text.Encoding.UTF8, "application/json");
        });
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("1h", LastSent["messages"]![1]!["content"]![0]!["input"]!["cache_control"]!["ttl"]!.GetValue<string>());
        if (plane == "passthrough")
            Assert.EndsWith(cc[cc.IndexOf(",\"system\"", StringComparison.Ordinal)..].Replace("\"metadata\":{\"user_id\":\"u\"}", "\"metadata\":{}"),
                System.Text.Encoding.UTF8.GetString(LastInference.Body));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_operator_may_allow_server_web_search_and_a_version_code_execution_could_call_needs_direct_callers(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(), plane, """{ "tools[*]{type=web_search_*}": { "action": "allow", "reason": "Tangkraft pays for search" } }"""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        async Task<(HttpStatusCode Status, JsonNode? Body)> Send(string tool)
        {
            var answer = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
            {
                r.Headers.TryAddWithoutValidation("x-api-key", key);
                r.Content = new StringContent($$"""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hej"}],"tools":[{{tool}}]}""", System.Text.Encoding.UTF8, "application/json");
            });
            return (answer.Status, answer.Body);
        }
        Assert.Equal(HttpStatusCode.OK, (await Send("""{"type":"web_search_20250305","name":"web_search","max_uses":3}""")).Status);
        Assert.Equal("web_search_20250305", LastSent["tools"]![0]!["type"]!.GetValue<string>());
        var dated = await Send("""{"type":"web_search_20260209","name":"web_search"}""");
        Assert.Equal(HttpStatusCode.BadRequest, dated.Status);
        Assert.StartsWith("field_not_allowed: tools[0].allowed_callers:", dated.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await Send("""{"type":"web_search_20260209","name":"web_search","allowed_callers":["direct"]}""")).Status);
        // Web fetch is another family: still refused.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send("""{"type":"web_fetch_20250910","name":"web_fetch"}""")).Status);
    }

    [Theory]
    [InlineData("""{ "tools[*]{type=mcp_toolset}": { "action": "allow" } }""", "requestFields 'tools[*]{type=mcp_toolset}'")]
    [InlineData("""{ "tools[*]{type}": { "action": "allow", "values": ["anything"] } }""", "list of types is the platform's own")]
    [InlineData("""{ "messages[*].content[*].citations": { "action": "strip" } }""", "'strip' is for a member at the top")]
    [InlineData("""{ "a..b": { "action": "refuse" } }""", "not a member name")]
    public void An_operator_rule_outside_the_grammar_or_on_a_locked_family_stops_the_platform(string fields, string expected)
    {
        var failure = Assert.ThrowsAny<Exception>(() => Platform(OnPlane(Seed(), "full", fields), adminKey: false));
        Assert.Contains(expected, failure.ToString());
    }

    [Fact]
    public async Task The_operator_may_allow_fast_mode_and_the_premium_reaches_the_service()
    {
        var (_, c) = Platform(OnPlane(Seed(), "full", """{ "speed": { "action": "allow", "values": ["standard", "fast"] } }"""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, BodyWith("speed", "fast"))).Status);
        Assert.Equal("fast", LastSent["speed"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{ "inference_geo": { "action": "forward" } }""", "", "requestFields 'inference_geo'")]
    [InlineData("""{ "user_profile_id": { "action": "allow", "values": ["uprof_x"] } }""", "", "requestFields 'user_profile_id'")]
    [InlineData("", """
        ,
            { "id": "chat-eu", "family": "claude-fake", "protocols": ["anthropic.messages"], "geography": ["EU"], "upstream": "anthropic", "deployment": "claude-fake-large" }
        """, "either unpinned (inference_geo 'global') or in the 'US'")]
    [InlineData("", """
        ,
            { "id": "chat-us", "family": "claude-fake", "protocols": ["anthropic.messages", "openai.chat"], "geography": ["US"], "upstream": "anthropic", "deployment": "claude-fake-large" }
        """, "takes no inference_geo")]
    public void What_the_platform_cannot_enforce_or_the_operator_may_not_relax_stops_it_at_start(string fields, string models, string expected)
    {
        var failure = Assert.ThrowsAny<Exception>(() => Platform(OnPlane(Seed(extraModels: models), "full", fields), adminKey: false));
        Assert.Contains(expected, failure.ToString());
    }

    private static Dictionary<string, object> BodyWith(string field, object value, bool count = false)
    {
        var body = new Dictionary<string, object> { ["model"] = "chat-fast", ["messages"] = new[] { new { role = "user", content = "Say hello." } }, [field] = value };
        if (!count) body["max_tokens"] = 64;
        return body;
    }

    [Fact]
    public async Task A_callers_body_field_named_like_the_header_is_the_services_400_and_never_replaces_the_profile()
    {
        const string field = "anthropic-user-profile-id";
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var profile = Assert.Single(_org.Profiles.Keys);

        for (var i = 0; i < 3; i++)
        {
            var answer = await Messages(c, key, BodyWith(field, 1));
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);   // the service's own 400, relayed: not a 502
            Assert.Contains("Extra inputs are not permitted", answer.Body!["error"]!["message"]!.GetValue<string>());
            answer = await Messages(c, key, BodyWith(field, 1, count: true), path: "/anthropic/v1/messages/count_tokens");
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.StartsWith(field + ":", answer.Body!["error"]!["message"]!.GetValue<string>());
        }
        Assert.Equal(1, _org.ProfileCreates);   // no new profile, however often
        Assert.Equal(profile, Assert.Single(_org.Profiles.Keys));
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.Equal(profile, LastInference.Headers["anthropic-user-profile-id"]);
        Assert.DoesNotContain(_logs, l => l.Contains("was refused", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    /// <summary>The Messages API takes <c>user_profile_id</c> in the body too and uses it when no header is present
    /// (measured): a caller who sends one would choose the attribution. The platform owns it (spec §9.10 rule 3): it is
    /// removed on both data planes, attribution on or off, so the request goes on attributed only as the platform
    /// attributes it, and the caller's value never reaches the service.</summary>
    [Theory]
    [InlineData("on", "full")]
    [InlineData("off", "full")]
    [InlineData("on", "passthrough")]
    [InlineData("off", "passthrough")]
    public async Task A_callers_body_user_profile_id_is_removed_and_never_reaches_the_service(string attribution, string plane)
    {
        var seed = Seed(attribution: attribution).Replace("\"apiKeyVariable\": \"ANTHROPIC_KEY\",", $"\"apiKeyVariable\": \"ANTHROPIC_KEY\", \"dataPlane\": \"{plane}\",");
        var (_, c) = Platform(seed, adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var profiles = _org.Profiles.Keys.ToList();
        var creates = _org.ProfileCreates;
        var platformProfile = LastInference.Headers.GetValueOrDefault("anthropic-user-profile-id");
        // A profile the organisation really has: the spoof the service would accept.
        var victim = "uprof_01" + new string('V', 22);
        _org.EverMade[victim] = true;
        var before = Inferences;

        foreach (var value in new object[] { victim, 1 })
        {
            var answer = await Messages(c, key, BodyWith("user_profile_id", value));
            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.False(LastSent.ContainsKey("user_profile_id"));
            Assert.Equal(platformProfile, LastInference.Headers.GetValueOrDefault("anthropic-user-profile-id"));
            answer = await Messages(c, key, BodyWith("user_profile_id", value, count: true), path: "/anthropic/v1/messages/count_tokens");
            Assert.Equal(HttpStatusCode.OK, answer.Status);
            Assert.False(LastSent.ContainsKey("user_profile_id"));
        }
        // An escaped member name is the same member.
        var escaped = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            r.Content = new StringContent($$"""{"model":"chat-fast","max_tokens":64,"messages":[{"role":"user","content":"Hi"}],"user\u005fprofile_id":"{{victim}}"}""",
                System.Text.Encoding.UTF8, "application/json");
        });
        Assert.Equal(HttpStatusCode.OK, escaped.Status);
        if (plane == "passthrough")
            Assert.EndsWith("""[{"role":"user","content":"Hi"}]}""", System.Text.Encoding.UTF8.GetString(LastInference.Body));   // the member and its comma, nothing else

        Assert.Equal(before + 5, Inferences);   // each went on, without the member
        Assert.DoesNotContain(_state.Seen, s => System.Text.Encoding.UTF8.GetString(s.Body).Contains(victim, StringComparison.Ordinal));
        Assert.Equal(creates, _org.ProfileCreates);
        Assert.Equal(profiles, _org.Profiles.Keys.ToList());
        AssertNoKeyLeaked();
    }

    /// <summary>Claude Code sends <c>metadata.user_id</c> on every request (a hash of the machine and the account,
    /// plus the session). It is an end-user id (spec §9.10 rule 3): removed on both planes, and the request goes on;
    /// on the passthrough plane exactly the member's bytes are removed.</summary>
    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_coding_clis_metadata_user_id_is_removed_on_both_planes_and_the_request_goes_on(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(), plane), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        const string userId = "user_0f3a9c_account_5d1e_session_8b2c";
        var answer = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null, null, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            r.Content = new StringContent($$"""{"model":"chat-fast","messages":[{"role":"user","content":"Hi"}],"metadata":{"user_id":"{{userId}}"},"max_tokens":64,"stream":false}""",
                System.Text.Encoding.UTF8, "application/json");
        });
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        var sent = System.Text.Encoding.UTF8.GetString(LastInference.Body);
        Assert.DoesNotContain(userId, sent);
        if (plane == "passthrough")
            Assert.EndsWith(""","messages":[{"role":"user","content":"Hi"}],"metadata":{},"max_tokens":64,"stream":false}""", sent);
        else Assert.False(LastSent.ContainsKey("metadata"));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task An_operators_strip_on_metadata_and_the_locked_user_id_strip_go_together(string plane)
    {
        var (_, c) = Platform(OnPlane(Seed(), plane, """{ "metadata": { "action": "strip" } }"""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        var answer = await Messages(c, key, new Dictionary<string, object> { ["model"] = "chat-fast", ["max_tokens"] = 64,
            ["messages"] = new[] { new { role = "user", content = "Hi" } }, ["metadata"] = new { user_id = "u-7", trace = "t" } });
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.False(LastSent.ContainsKey("metadata"));
    }

    [Fact]
    public async Task A_restricted_profile_the_service_refuses_is_kept_and_never_made_again()
    {
        var (factory, c) = Platform(Seed(settings: ", \"reconcileSeconds\": \"0\""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var profile = Assert.Single(_org.Profiles.Keys);
        _org.Profiles[profile]["enforcement_status"] = "restricted";
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);   // reconcile reads the status

        _org.EverMade.Clear();   // the service now refuses the id, naming it
        var answer = await Messages(c, key, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, answer.Status);
        Assert.Contains("upstream_unavailable", answer.Body!.ToJsonString());   // the attribution is the platform's (§9.11)
        Assert.DoesNotContain(profile, answer.Body!.ToJsonString());
        Assert.Equal(1, _org.ProfileCreates);
        Assert.Contains(_logs, l => l.Contains("restricted", StringComparison.Ordinal) && l.Contains("kept", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_profile_create_that_outlives_the_platforms_deadline_backs_off_instead_of_failing_the_request()
    {
        var timeout = AnthropicProvider.ProfileCreateTimeout;
        AnthropicProvider.ProfileCreateTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            _org.ProfileCreateDelay = TimeSpan.FromSeconds(2);
            var (_, c) = Platform(Seed(), adminKey: false);
            var (_, key) = await RegisterAllAsync(c);
            var creates = _state.Seen.Count(s => s.Path == "/v1/user_profiles");
            var answer = await Messages(c, key, Body("chat-fast"));
            Assert.Equal(HttpStatusCode.OK, answer.Status);   // `on`: unattributed, not a 500
            Assert.False(LastInference.Headers.ContainsKey("anthropic-user-profile-id"));
            Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
            Assert.Equal(creates + 1, _state.Seen.Count(s => s.Path == "/v1/user_profiles"));   // backed off: no second create

            var (_, strict) = Platform(Seed(attribution: "required"), adminKey: false);
            var (_, key2) = await RegisterAllAsync(strict, "an2");
            Assert.Equal(HttpStatusCode.BadGateway, (await Messages(strict, key2, Body("chat-fast"))).Status);
            AssertNoKeyLeaked();
        }
        finally { AnthropicProvider.ProfileCreateTimeout = timeout; }
    }

    [Fact]
    public async Task A_profile_made_while_the_caller_went_away_is_recorded_and_used_next_time()
    {
        _org.ProfileCreateDelay = TimeSpan.FromMilliseconds(600);
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        using (var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/anthropic/v1/messages") { Content = JsonContent(Body("chat-fast")) };
            request.Headers.TryAddWithoutValidation("x-api-key", key);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.SendAsync(request, gone.Token));
        }
        bool Recorded() { lock (_logs) return _logs.Any(l => l.Contains("made for", StringComparison.Ordinal)); }
        for (var i = 0; i < 50 && !Recorded(); i++) await Task.Delay(100, Ct);
        var profile = Assert.Single(_org.Profiles.Keys);
        _org.ProfileCreateDelay = TimeSpan.Zero;
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.Equal(profile, LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal(1, _org.ProfileCreates);
    }

    // =========================================================================================
    // the data plane: thinking, refusals, errors, scrubbing, headers
    // =========================================================================================

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task Thinking_blocks_signatures_and_refusals_pass_untouched(string mode)
    {
        var seed = Seed().Replace("\"apiKeyVariable\": \"ANTHROPIC_KEY\",", $"\"apiKeyVariable\": \"ANTHROPIC_KEY\", \"dataPlane\": \"{mode}\",");
        var (_, c) = Platform(seed, adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var thinking = await Messages(c, key, Body("chat-large", "[[fake:thinking]]"));
        Assert.Equal(HttpStatusCode.OK, thinking.Status);
        Assert.Equal("thinking", thinking.Body!["content"]![0]!["type"]!.GetValue<string>());
        Assert.Equal(FakeAnthropicApp.Signature, thinking.Body["content"]![0]!["signature"]!.GetValue<string>());

        var stream = await Raw(c, key, Body("chat-large", "[[fake:thinking]]", stream: true));
        Assert.Contains("\"type\":\"thinking_delta\"", stream.Text);
        Assert.Contains("\"signature\":\"" + FakeAnthropicApp.Signature + "\"", stream.Text.Replace("\\u002B", "+"));
        Assert.Contains(mode == "full" ? "\"model\":\"chat-large\"" : "\"model\":\"claude-fake-large\"", stream.Text);

        var refusal = await Messages(c, key, Body("chat-large", "[[fake:refusal]]"));
        Assert.Equal(HttpStatusCode.OK, refusal.Status);
        Assert.Equal("refusal", refusal.Body!["stop_reason"]!.GetValue<string>());
        var refusalStream = await Raw(c, key, Body("chat-large", "[[fake:refusal]]", stream: true));
        Assert.Contains("\"stop_reason\":\"refusal\"", refusalStream.Text);
        AssertNoKeyLeaked();
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task An_error_that_quotes_keys_and_an_answer_that_carries_one_in_a_header_reach_the_caller_scrubbed(string mode)
    {
        var seed = Seed().Replace("\"apiKeyVariable\": \"ANTHROPIC_KEY\",", $"\"apiKeyVariable\": \"ANTHROPIC_KEY\", \"dataPlane\": \"{mode}\",");
        var (_, c) = Platform(seed, adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var echoed = await Raw(c, key, Body("chat-fast", "[[fake:echo-key]]"));
        Assert.Equal(HttpStatusCode.BadRequest, echoed.Status);
        Assert.Contains("invalid_request_error", echoed.Text);
        Assert.DoesNotContain("sk-ant-", echoed.Text);
        Assert.DoesNotContain("req_", echoed.Text);

        var header = await Raw(c, key, Body("chat-fast", "[[fake:echo-header]]"));
        Assert.Equal(HttpStatusCode.OK, header.Status);
        Assert.False(header.Response.Headers.Contains("x-debug-credential"));
        Assert.False(header.Response.Headers.Contains("x-debug-owner"));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Limits_overload_and_refused_keys_are_the_protocols_answers()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var limited = await Messages(c, key, Body("chat-fast", "[[fake:429]]"));
        Assert.Equal((HttpStatusCode)429, limited.Status);
        Assert.Equal("17", limited.Response.Headers.GetValues("Retry-After").Single());
        // The upstream throttles the platform, not the registration (spec §9.7): its own code, the Messages way.
        Assert.Equal("rate_limit_error", limited.Body!["error"]!["type"]!.GetValue<string>());
        Assert.StartsWith("upstream_rate_limited:", limited.Body["error"]!["message"]!.GetValue<string>());
        Assert.False(limited.Response.Headers.Contains("ai-platform-limit"));

        // The organisation's monthly cap is no registration's limit (Anthropic has no per-key cap): 503 with
        // Retry-After to the access date, and no protocol limit named (spec §9.7 limits are per registration).
        var capped = await Messages(c, key, Body("chat-fast", "[[fake:spend-cap]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, capped.Status);
        Assert.Equal("overloaded_error", capped.Body!["error"]!["type"]!.GetValue<string>());   // spec §9.8 table
        Assert.StartsWith("upstream_budget_exhausted:", capped.Body["error"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("token_limit_exceeded", capped.Body!["error"]!["message"]!.GetValue<string>());
        Assert.False(capped.Response.Headers.Contains("ai-platform-limit"));
        Assert.True(int.Parse(capped.Response.Headers.GetValues("Retry-After").Single()) > 0);

        var overloaded = await Messages(c, key, Body("chat-fast", "[[fake:529]]"));
        Assert.Equal((HttpStatusCode)529, overloaded.Status);   // relayed in the native shape (§9.8)
        Assert.Equal("overloaded_error", overloaded.Body!["error"]!["type"]!.GetValue<string>());

        // The platform's key refused: a 502, never invalid_credential, never the key.
        var (_, wrong) = Platform(Seed(), adminKey: false, shared: new FakeAnthropicKey { Status = "inactive" });
        var (_, key2) = await RegisterAllAsync(wrong);
        var refused = await Messages(wrong, key2, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.StartsWith("upstream_unavailable:", refused.Body!["error"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("invalid_credential", refused.Body!.ToJsonString());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_model_not_granted_is_refused_before_any_upstream_call_and_one_the_service_does_not_serve_is_a_502()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);   // makes the profile
        var before = _state.Seen.Count;

        var raw = await Messages(c, key, Body("claude-fake-small"));
        Assert.Equal(HttpStatusCode.Forbidden, raw.Status);
        Assert.StartsWith("model_not_allowed:", raw.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Equal(before, _state.Seen.Count);

        var gone = await Messages(c, key, Body("chat-gone"));
        Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
        Assert.StartsWith("model_unavailable:", gone.Body!["error"]!["message"]!.GetValue<string>());
        Assert.DoesNotContain("claude-fake-retired", gone.Body!.ToJsonString());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task The_version_is_defaulted_and_a_beta_off_the_allow_list_is_refused_never_edited()
    {
        var (_, c) = Platform(Seed(settings: ", \"betas\": \"allowed-one-2026-01-01, allowed-two\""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        // Not on the list: the caller's 400, before anything is sent or made upstream (spec §9.1: unchanged or not at all).
        var before = (Inferences, _org.ProfileCreates);
        var refused = await Messages(c, key, Body("chat-fast"), version: false,
            tweak: r => r.Headers.TryAddWithoutValidation("anthropic-beta", "allowed-one-2026-01-01,not-allowed"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("invalid_request_error", refused.Body!["error"]!["type"]!.GetValue<string>());
        Assert.StartsWith("field_not_allowed: anthropic-beta: 'not-allowed'", refused.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Equal(before, (Inferences, _org.ProfileCreates));

        // All on the list: the header travels byte for byte, spacing included.
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"), version: false,
            tweak: r => r.Headers.TryAddWithoutValidation("anthropic-beta", "allowed-two ,  allowed-one-2026-01-01"))).Status);
        Assert.Equal("2023-06-01", LastInference.Headers["anthropic-version"]);
        Assert.Equal("allowed-two ,  allowed-one-2026-01-01", LastInference.Headers["anthropic-beta"]);

        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"),
            tweak: r => { r.Headers.Remove("anthropic-version"); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-01-01"); })).Status);
        Assert.Equal("2023-01-01", LastInference.Headers["anthropic-version"]);   // the caller's own version is kept
        Assert.False(LastInference.Headers.ContainsKey("anthropic-beta"));
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Without_an_upstream_list_the_platforms_default_list_applies()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        // Spec §9.1 [D9.1-3]: no longer "empty means every value".
        var before = Inferences;
        var refused = await Messages(c, key, Body("chat-fast"),
            tweak: r => r.Headers.TryAddWithoutValidation("anthropic-beta", "claude-code-20250219, any-two"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.StartsWith("field_not_allowed: anthropic-beta: 'any-two'", refused.Body!["error"]!["message"]!.GetValue<string>());
        Assert.Equal(before, Inferences);

        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"),
            tweak: r => r.Headers.TryAddWithoutValidation("anthropic-beta", "claude-code-20250219,interleaved-thinking-2025-05-14"))).Status);
        Assert.Equal("claude-code-20250219,interleaved-thinking-2025-05-14", LastInference.Headers["anthropic-beta"]);
    }

    [Theory]
    [InlineData("context-1m-2025-08-07")]
    [InlineData("extended-cache-ttl-2025-04-11")]
    public async Task A_beta_off_the_allow_list_is_refused_on_the_OpenAI_compatibility_endpoint_too(string beta)
    {
        // Spec §9.1, §9.10: the header is platform-owned on every surface. The upstream's OpenAI-compatible surface
        // relays it as well, so a value judged only on /anthropic would reach it unchecked over /openai.
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        var before = Inferences;
        var refused = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat-large", messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); r.Headers.TryAddWithoutValidation("anthropic-beta", beta); });
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal("field_not_allowed", refused.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("anthropic-beta", refused.Body["error"]!["param"]!.GetValue<string>());
        Assert.Equal(before, Inferences);

        // An allowed value is relayed unchanged there too.
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat-large", messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key); r.Headers.TryAddWithoutValidation("anthropic-beta", "claude-code-20250219"); })).Status);
    }

    [Fact]
    public async Task The_OpenAI_compatibility_endpoint_serves_a_model_that_lists_openai_chat()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);

        var chat = await ChatAsync(c, key, "chat-large");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("/v1/chat/completions", LastInference.Path);
        Assert.Equal(_k1.Secret, LastInference.Headers["x-api-key"]);
        Assert.StartsWith("uprof_", LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal("chat-large", chat.Body!["model"]!.GetValue<string>());
        var stream = await ChatAsync(c, key, "chat-large", stream: true);
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        // The endpoint's request id and the organisation's rate limits under their OpenAI-style names stay behind.
        foreach (var response in new[] { chat.Response, stream.Response })
            Assert.DoesNotContain(response.Headers.Concat(response.Content.Headers), h =>
                h.Key.StartsWith("x-ratelimit-", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("x-request-id", StringComparison.OrdinalIgnoreCase)
                || h.Key.StartsWith("cf-", StringComparison.OrdinalIgnoreCase));

        // A Messages-only model is not reachable over the OpenAI surface (§10.3: no translation).
        var before = Inferences;
        Assert.Equal(HttpStatusCode.Forbidden, (await ChatAsync(c, key, "chat-fast")).Status);
        Assert.Equal(before, Inferences);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Prompt_cache_reads_and_writes_count_as_input_and_as_cached_input()
    {
        var (_, c) = Platform(Seed(), adminKey: false);
        var (token, key) = await RegisterAllAsync(c);
        var answer = await Messages(c, key, Body("chat-fast", "[[fake:cache]]"));
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        var input = answer.Body!["usage"]!["input_tokens"]!.GetValue<long>();

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=an&groupBy=platformModel", token);
        var row = usage.Body!["rows"]!.AsArray().Single(r => r!["platformModel"]!.GetValue<string>() == "chat-fast")!;
        Assert.Equal(input + 1000 + 200, row["inputTokens"]!.GetValue<long>());
        Assert.Equal(1000, row["cachedInputTokens"]!.GetValue<long>());
    }

    // =========================================================================================
    // pool
    // =========================================================================================

    [Fact]
    public async Task A_pool_spreads_requests_and_skips_a_key_the_organisation_deactivated()
    {
        var (factory, c) = Platform(Seed("pool", pool: PoolVariables));
        var (_, key) = await RegisterAllAsync(c);
        for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var used = _state.Seen.Where(s => s.Path == "/v1/messages").Select(s => s.Headers["x-api-key"]).ToHashSet();
        Assert.Equal(new HashSet<string> { _k1.Secret, _k2.Secret }, used);

        // A rate limit is the organisation's: it is not retried on another key.
        var before = Inferences;
        Assert.Equal((HttpStatusCode)429, (await Messages(c, key, Body("chat-fast", "[[fake:429]]"))).Status);
        Assert.Equal(before + 1, Inferences);

        // Someone deactivates key 1 in the Console: the refused request is retried on key 2, and key 1 stays out.
        _k1.Status = "inactive";
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.Equal(_k2.Secret, LastInference.Headers["x-api-key"]);
        var keys = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", await TokenAsync(c, Anders, "ai.admin"));
        var one = keys.Body!["keys"]!.AsArray().Single(k => k!["member"]!.GetValue<string>() == "key-1")!;
        Assert.Equal(("inactive", false), (one["status"]!.GetValue<string>(), one["inRotation"]!.GetValue<bool>()));

        // With every key out, the platform says so without a key.
        _k2.Status = "inactive";
        var none = await Messages(c, key, Body("chat-fast"));
        Assert.Equal(HttpStatusCode.BadGateway, none.Status);
        _k1.Status = _k2.Status = "active";
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        AssertForeignKeysUntouched();
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task An_admin_suspends_and_resumes_a_pool_key_at_the_organisation_and_nothing_else_is_ever_changed()
    {
        var (_, c) = Platform(Seed("pool", pool: PoolVariables));
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", await TokenAsync(c, Mikkel))).Status);
        var admin = await TokenAsync(c, Anders, "ai.admin");

        var list = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", admin);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        var keys = list.Body!["keys"]!.AsArray().ToDictionary(k => k!["member"]!.GetValue<string>(), k => k!);
        Assert.Equal(_k1.Id, keys["key-1"]["apiKeyId"]!.GetValue<string>());
        Assert.Equal(_k2.Id, keys["key-2"]["apiKeyId"]!.GetValue<string>());
        Assert.True(keys["key-2"]["expiresSoon"]!.GetValue<bool>());   // within the 72 h warning
        Assert.False(keys["key-1"]["expiresSoon"]!.GetValue<bool>());
        Assert.Contains(_logs, l => l.Contains("expires", StringComparison.Ordinal) && l.Contains(_k2.Id, StringComparison.Ordinal));

        var suspended = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/suspend", admin);
        Assert.Equal(HttpStatusCode.OK, suspended.Status);
        Assert.Equal("inactive", _k1.Status);
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.All(_state.Seen.Where(s => s.Path == "/v1/messages").TakeLast(4), s => Assert.Equal(_k2.Secret, s.Headers["x-api-key"]));

        var resumed = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/resume", admin);
        Assert.Equal(HttpStatusCode.OK, resumed.Status);
        Assert.Equal("active", _k1.Status);
        Assert.Equal([(_k1.Id, "status", "inactive"), (_k1.Id, "status", "active")], _org.Mutations.ToArray());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-9/suspend", admin)).Status);
        // A foreign key's id is not a member either.
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(c, HttpMethod.Post, $"/api/v1/admin/upstreams/anthropic/keys/{_foreign.Id}/suspend", admin)).Status);
        AssertForeignKeysUntouched();
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task In_shared_mode_the_one_key_cannot_be_suspended_and_nothing_is_changed_at_the_organisation()
    {
        var (_, c) = Platform(Seed());   // with an admin key: the dangerous case
        var (_, key) = await RegisterAllAsync(c);
        var admin = await TokenAsync(c, Anders, "ai.admin");
        var list = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", admin);
        Assert.Equal(HttpStatusCode.OK, list.Status);   // still readable
        Assert.Equal("shared", list.Body!["mode"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/suspend", admin)).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/resume", admin)).Status);
        Assert.Empty(_org.Mutations);
        Assert.Equal("active", _k1.Status);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        AssertForeignKeysUntouched();
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task A_pool_key_whose_hint_matches_a_foreign_key_too_is_never_changed()
    {
        // Another product's key with the same beginning and end as the platform's second key.
        var twin = new FakeAnthropicKey { Name = "lookalike", Foreign = true, Secret = _k2.Secret[..14] + "DIFFERENT-MIDDLE-0000" + _k2.Secret[^4..] };
        _org.Keys.Add(twin);
        var (_, c) = Platform(Seed("pool", pool: PoolVariables));
        var admin = await TokenAsync(c, Anders, "ai.admin");
        var list = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", admin);
        var member = list.Body!["keys"]!.AsArray().Single(k => k!["member"]!.GetValue<string>() == "key-2")!;
        Assert.Null(member["apiKeyId"]);
        Assert.Equal("unmatched", member["status"]!.GetValue<string>());

        var refused = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-2/suspend", admin);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Empty(_org.Mutations);
        Assert.Equal(("active", "active"), (_k2.Status, twin.Status));
        AssertForeignKeysUntouched();
    }

    [Fact]
    public void An_unknown_key_mode_or_caller_keys_fail_at_start_with_the_draft_3_path_named()
    {
        var mode = Assert.ThrowsAny<Exception>(() => Platform(Seed("per-registration")).Client.GetAsync("/healthz", Ct).GetAwaiter().GetResult());
        Assert.Contains("workload identity federation", mode.ToString());
    }

    // =========================================================================================
    // the admin report
    // =========================================================================================

    [Fact]
    public async Task The_admin_report_covers_only_the_platforms_own_keys_and_profiles_in_dollars()
    {
        var (_, c) = Platform(Seed("pool", pool: PoolVariables));
        var (_, key) = await RegisterAllAsync(c);
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        var profileId = Assert.Single(_org.Profiles.Keys);

        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/native-usage", await TokenAsync(c, Mikkel))).Status);
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/native-usage", await TokenAsync(c, Anders, "ai.admin"));
        Assert.Equal(HttpStatusCode.OK, report.Status);
        var body = report.Body!;

        // Asked with the platform's key ids and profile ids as filters, and the beta.
        var calls = _org.AdminCalls.ToList();
        Assert.Contains(calls, p => p.StartsWith("/v1/organizations/analytics/cost") && p.Contains(Uri.EscapeDataString(_k1.Id)) && p.Contains(Uri.EscapeDataString(_k2.Id)));
        Assert.DoesNotContain(calls, p => p.Contains("analytics") && (p.Contains(_foreign.Id) || p.Contains(_foreignAdmin.Id)));
        Assert.Contains(calls, p => p.StartsWith("/v1/organizations/analytics/usage") && p.Contains(Uri.EscapeDataString(profileId)));

        var byKey = body["usageByKey"]!.AsArray();
        Assert.All(byKey, r => Assert.Contains(r!["apiKeyId"]!.GetValue<string>(), new[] { _k1.Id, _k2.Id }));
        Assert.NotEmpty(byKey);
        // Cents in, dollars out: the fake's row n reports n×10 requests and n×1000+280 cents, so a group's dollars
        // are its requests plus 2.80 per row summed.
        static decimal Usd(JsonNode? n) => decimal.Parse(n!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(byKey, r =>
        {
            var rest = Usd(r!["costUsd"]) - r["requests"]!.GetValue<long>();
            Assert.True(rest > 0 && rest % 2.80m == 0, $"{Usd(r["costUsd"])} USD for {r["requests"]} requests");
        });
        Assert.All(byKey, r => Assert.True(Usd(r!["listCostUsd"]) > Usd(r["costUsd"])));
        var byRegistration = body["usageByRegistration"]!.AsArray();
        Assert.All(byRegistration, r => Assert.Equal("an/app/dev", r!["registration"]!.GetValue<string>()));
        Assert.Equal("Claude Fake", body["organisationRateLimits"]![0]!["group"]!.GetValue<string>());
        Assert.Equal("an/app/dev", body["profiles"]![0]!["registration"]!.GetValue<string>());
        Assert.Equal("2026-12-13T08:00:00Z", body["dataRefreshedAt"]!.GetValue<string>());
        AssertForeignKeysUntouched();
        AssertNoKeyLeaked();

        // Without an admin key there is nothing the platform could narrow to itself: no report at all.
        var (_, bare) = Platform(Seed(), adminKey: false);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(bare, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/native-usage", await TokenAsync(bare, Anders, "ai.admin"))).Status);
    }

    [Fact]
    public void Cost_amounts_in_cents_are_reported_in_dollars() =>
        Assert.Equal(("412.8", "0.000001", null), (AnthropicProvider.Usd("41280.000000"), AnthropicProvider.Usd("0.0001"), AnthropicProvider.Usd("n/a")));

    [Fact]
    public void The_access_date_of_a_spend_limit_becomes_a_retry_after() =>
        Assert.Equal(3600, AnthropicProvider.Regains("You will regain access on 2027-01-01 at 00:00 UTC.", new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero)));

    [Fact]
    public void A_hint_matches_only_its_own_key()
    {
        const string secret = "sk-ant-api03-abcdefghijklmnopqrstuvwxyz-wxyz";
        Assert.True(AnthropicProvider.HintMatches("sk-ant-api03-a...wxyz", secret));
        Assert.False(AnthropicProvider.HintMatches("sk-ant-api03-b...wxyz", secret));
        Assert.False(AnthropicProvider.HintMatches("sk-ant-api03-a...wxya", secret));
        Assert.False(AnthropicProvider.HintMatches("no-separator", secret));
        Assert.False(AnthropicProvider.HintMatches(null, secret));
    }

    // =========================================================================================
    // reconcile
    // =========================================================================================

    [Fact]
    public async Task Reconcile_adopts_a_profile_whose_id_was_lost_and_deletes_this_instances_duplicates_only()
    {
        var (factory, c) = Platform(Seed(settings: ", \"reconcileSeconds\": \"0\""), adminKey: false);
        var (_, key) = await RegisterAllAsync(c);
        var provider = factory.Services.GetServices<INativeKeyProvider>().OfType<AnthropicProvider>().Single();
        var config = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("anthropic")!;
        var reference = provider.ReferenceFor(config, "an/app/dev");

        // A create whose answer never came back (the platform has no id), its duplicate, and another product's profile.
        JsonObject Make(string id, string created, string instance, string reference) => _org.Profiles[id] = new JsonObject
        {
            ["id"] = id, ["type"] = "user_profile", ["created_at"] = created, ["enforcement_status"] = "unrestricted",
            ["external_user_details"] = new JsonObject { ["reference_id"] = reference },
            ["metadata"] = new JsonObject { ["aip-platform"] = instance, ["aip-upstream"] = "anthropic" },
        };
        Make("uprof_01Oldest0000000000000000", "2026-12-01T00:00:00Z", Instance, reference);
        Make("uprof_01Duplicate000000000000", "2026-12-02T00:00:00Z", Instance, reference);
        Make("uprof_01SomeoneElses000000000", "2026-12-01T00:00:00Z", "another-platform", reference);
        foreach (var id in _org.Profiles.Keys) _org.EverMade[id] = true;

        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        Assert.Equal(["uprof_01Oldest0000000000000000", "uprof_01SomeoneElses000000000"], _org.Profiles.Keys.Order(StringComparer.Ordinal));

        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key, Body("chat-fast"))).Status);
        Assert.Equal("uprof_01Oldest0000000000000000", LastInference.Headers["anthropic-user-profile-id"]);
        Assert.Equal(0, _org.ProfileCreates);
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task An_organisation_out_of_credit_is_account_wide_and_parks_no_pool_key()
    {
        var provider = new AnthropicProvider(null!, new EmulatorConfig(), null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AnthropicProvider>.Instance);
        var upstream = new UpstreamConfig { Id = "x" };
        var refusal = provider.Classify(upstream, 402, """{"type":"error","error":{"type":"billing_error","message":"Your credit balance is too low."}}""");
        Assert.NotNull(refusal);
        Assert.Equal(UpstreamRefusalKind.CostCap, refusal!.Kind);
        Assert.True(refusal.AccountWide);
        // Credit is the organisation's: another pool key gets the same answer, so no key is skipped for it.
        Assert.False(await provider.KeyRefusedAsync(upstream, "k", refusal, CancellationToken.None));
        // A 402 of another kind is relayed as the service's own.
        Assert.Null(provider.Classify(upstream, 402, """{"type":"error","error":{"type":"other_error","message":"x"}}"""));
    }
}

[CollectionDefinition(nameof(AnthropicCollection), DisableParallelization = true)]
public sealed class AnthropicCollection;
