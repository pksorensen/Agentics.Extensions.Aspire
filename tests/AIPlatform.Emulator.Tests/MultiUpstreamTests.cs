using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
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
/// Several upstreams behind one platform: two in-process fakes and an OpenAI-compatible stub (standing in for
/// OpenAI, Vercel AI Gateway, Scaleway or Hetzner). Each platform model names its upstream; the data plane routes
/// by the model the caller asks for, the upstream only ever sees the platform's own key for it, and the
/// Anthropic surface is served for the models that speak Messages natively.
/// </summary>
public sealed class MultiUpstreamTests : IAsyncLifetime
{
    private const string StubKey = "stub-upstream-secret";
    private const string KeyVariable = "AIP_UPSTREAM_KEY_STUB";

    private WebApplication? _stub;
    private WebApplicationFactory<Program>? _platform;
    private HttpClient _c = null!;

    /// <summary>What the stub received: path → the request headers and body.</summary>
    private readonly ConcurrentQueue<(string Path, Dictionary<string, string> Headers, JsonObject Body)> _seen = new();
    private volatile int _stubStatus = 200;

    private static string Seed(bool withKey = true) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "fake-a", "kind": "fake" },
            { "id": "fake-b", "kind": "fake", "reply": "B says: {prompt}" },
            { "id": "stub", "kind": "openai-compatible", "baseUrl": "http://stub.test/v1", "anthropicBaseUrl": "http://stub.test/anthropic",
              "apiKeyVariable": {{(withKey ? $"\"{KeyVariable}\"" : "null")}} }
          ],
          "models": [
            { "id": "chat-a", "family": "fake", "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["SE"], "upstream": "fake-a", "deployment": "fake-small" },
            { "id": "chat-b", "family": "fake", "protocols": ["openai.chat", "anthropic.messages"], "geography": ["DE"], "upstream": "fake-b", "deployment": "fake-large" },
            { "id": "stub-chat", "family": "gpt-5-mini", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "stub", "deployment": "vendor/gpt-5-mini" },
            { "id": "stub-messages", "family": "claude", "protocols": ["openai.chat", "anthropic.messages"], "geography": ["SE"], "upstream": "stub", "deployment": "vendor/claude" }
          ],
          "tierDefaults": { "chat": "chat-a" }
        }
        """;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _stub = builder.Build();
        _stub.MapPost("/{**path}", async (HttpContext context) =>
        {
            var body = await JsonNode.ParseAsync(context.Request.Body) as JsonObject ?? [];
            _seen.Enqueue((context.Request.Path, context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()), body));
            if (_stubStatus != 200)
                return Results.Json(new { error = new { message = $"Incorrect API key provided: {StubKey}", type = "invalid_request_error" } }, statusCode: _stubStatus);
            context.Response.Headers["openai-organization"] = "org-vendor-internal";
            var model = body["model"]?.GetValue<string>();
            return context.Request.Path.StartsWithSegments("/anthropic")
                ? Results.Json(new { id = "msg_1", type = "message", role = "assistant", model, content = new[] { new { type = "text", text = "stub messages" } },
                    stop_reason = "end_turn", usage = new { input_tokens = 7, output_tokens = 3 } })
                : Results.Json(new { id = "c1", @object = "chat.completion", model,
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = "stub chat" }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 5, completion_tokens = 2, total_tokens = 7 } });
        });
        await _stub.StartAsync();
        (_platform, _c) = Platform(Seed());
    }

    private (WebApplicationFactory<Program>, HttpClient) Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting(KeyVariable, StubKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _stub!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    public async ValueTask DisposeAsync()
    {
        _platform?.Dispose();
        if (_stub is not null) await _stub.DisposeAsync();
    }

    private static readonly object AllRoles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "chat-b" }, new { name = "stub-chat" }, new { name = "stub-messages" } },
        dataBoundary = new[] { "EU" },
    };

    private async Task<string> KeyAsync(HttpClient client, string project = "routing")
    {
        var token = await TokenAsync(client, Mikkel);
        var (grant, key, _) = await RegisterAsync(client, token, project, "smoke", AllRoles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return key;
    }

    private Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Messages(string key, string model, bool stream = false, string? path = null) =>
        SendAsync(_c, HttpMethod.Post, path ?? "/anthropic/v1/messages", null,
            new { model, max_tokens = 64, stream, messages = new[] { new { role = "user", content = "Hej" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });

    [Fact]
    public async Task The_catalogue_and_discovery_cover_every_upstream()
    {
        var token = await TokenAsync(_c, Mikkel);
        var catalogue = await SendAsync(_c, HttpMethod.Get, "/api/v1/models", token);
        Assert.Equal(HttpStatusCode.OK, catalogue.Status);
        Assert.Equal(["chat-a", "chat-b", "stub-chat", "stub-messages"],
            catalogue.Body!["models"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
        // The upstream model id is the platform's configuration only (spec §10.1).
        Assert.DoesNotContain("vendor/", catalogue.Body.ToJsonString());

        var discovery = await SendAsync(_c, HttpMethod.Get, "/.well-known/ai-platform");
        Assert.Contains("anthropic.messages", discovery.Body!["models"]!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
    }

    [Fact]
    public async Task Each_model_is_answered_by_its_own_upstream()
    {
        var key = await KeyAsync(_c);
        var listed = await SendAsync(_c, HttpMethod.Get, "/openai/v1/models", key);
        Assert.Equal(["chat", "chat-a", "chat-b", "stub-chat", "stub-messages"],
            listed.Body!["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));

        var a = await ChatAsync(_c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, a.Status);
        Assert.Equal("Hello from fake-a (fake-small) over openai.chat.", a.Body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal("chat", a.Body["model"]!.GetValue<string>());
        Assert.Equal("SE", a.Response.Headers.GetValues("ai-platform-geography").Single());
        Assert.Equal("routing", a.Response.Headers.GetValues("ai-platform-project").Single());

        var b = await ChatAsync(_c, key, "chat-b");
        Assert.Equal("B says: Say hello.", b.Body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal("DE", b.Response.Headers.GetValues("ai-platform-geography").Single());

        var stub = await ChatAsync(_c, key, "stub-chat");
        Assert.Equal(HttpStatusCode.OK, stub.Status);
        Assert.Equal("stub chat", stub.Body!["choices"]![0]!["message"]!["content"]!.GetValue<string>());
        Assert.Equal("stub-chat", stub.Body["model"]!.GetValue<string>());
        Assert.False(stub.Response.Headers.Contains("openai-organization"));
    }

    [Fact]
    public async Task An_openai_compatible_upstream_sees_the_platform_key_and_never_the_callers()
    {
        var key = await KeyAsync(_c, "keys");
        _seen.Clear();
        var r = await SendAsync(_c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "stub-chat", messages = new[] { new { role = "user", content = "Hej" } } },
            m =>
            {
                m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                m.Headers.TryAddWithoutValidation("api-key", key);
                m.Headers.TryAddWithoutValidation("ai-platform-ticket", "T-1");
            });
        Assert.Equal(HttpStatusCode.OK, r.Status);
        var (path, headers, body) = Assert.Single(_seen);
        Assert.Equal("/v1/chat/completions", path);
        Assert.Equal("Bearer " + StubKey, headers["authorization"]);
        Assert.False(headers.ContainsKey("api-key"));
        Assert.DoesNotContain(headers.Values, v => v.Contains("aip_"));
        // Caller context stays inside: a third-party provider does not learn project or developer names.
        Assert.DoesNotContain(headers.Keys, h => h.StartsWith("ai-platform-"));
        Assert.Equal("vendor/gpt-5-mini", body["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_refused_platform_key_is_a_502_without_the_providers_body()
    {
        var key = await KeyAsync(_c, "refused");
        _stubStatus = 401;
        try
        {
            var r = await ChatAsync(_c, key, "stub-chat");
            Assert.Equal(HttpStatusCode.BadGateway, r.Status);
            Assert.DoesNotContain(StubKey, r.Body!.ToJsonString());
        }
        finally { _stubStatus = 200; }
    }

    [Fact]
    public async Task Without_its_key_an_openai_compatible_upstream_answers_502_and_the_fakes_still_work()
    {
        var (factory, client) = Platform(Seed(withKey: false));
        using (factory)
        {
            var key = await KeyAsync(client, "nokey");
            _seen.Clear();
            var r = await ChatAsync(client, key, "stub-chat");
            Assert.Equal(HttpStatusCode.BadGateway, r.Status);
            Assert.Empty(_seen);
            Assert.Equal(HttpStatusCode.OK, (await ChatAsync(client, key, "chat")).Status);
        }
    }

    [Fact]
    public async Task Messages_is_served_natively_by_fakes_and_by_an_upstream_that_speaks_it()
    {
        var key = await KeyAsync(_c, "messages");
        var fake = await Messages(key, "chat-b");
        Assert.Equal(HttpStatusCode.OK, fake.Status);
        Assert.Equal("message", fake.Body!["type"]!.GetValue<string>());
        Assert.Equal("chat-b", fake.Body["model"]!.GetValue<string>());
        Assert.Equal("B says: Hej", fake.Body["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("messages", fake.Response.Headers.GetValues("ai-platform-project").Single());

        _seen.Clear();
        var stub = await Messages(key, "stub-messages");
        Assert.True(HttpStatusCode.OK == stub.Status, await stub.Response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("stub-messages", stub.Body!["model"]!.GetValue<string>());
        var (path, headers, _) = Assert.Single(_seen);
        Assert.Equal("/anthropic/v1/messages", path);
        Assert.Equal(StubKey, headers["x-api-key"]);
        Assert.Equal("2023-06-01", headers["anthropic-version"]);

        var models = await SendAsync(_c, HttpMethod.Get, "/anthropic/v1/models?limit=2", key);
        Assert.Equal(HttpStatusCode.OK, models.Status);
        Assert.Equal(["chat", "chat-a"], models.Body!["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()));
        Assert.True(models.Body["has_more"]!.GetValue<bool>());

        var count = await Messages(key, "chat", path: "/anthropic/v1/messages/count_tokens");
        Assert.Equal(HttpStatusCode.OK, count.Status);
        Assert.True(count.Body!["input_tokens"]!.GetValue<int>() > 0);
    }

    [Fact]
    public async Task A_model_that_does_not_speak_messages_is_refused_in_the_messages_shape()
    {
        var key = await KeyAsync(_c, "refusal");
        var r = await Messages(key, "stub-chat");
        Assert.Equal(HttpStatusCode.Forbidden, r.Status);
        Assert.Equal("error", r.Body!["type"]!.GetValue<string>());
        Assert.Equal("permission_error", r.Body["error"]!["type"]!.GetValue<string>());
        Assert.StartsWith("model_not_allowed:", r.Body["error"]!["message"]!.GetValue<string>());

        var bad = await Messages("aip_nope", "chat");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.Status);
        Assert.StartsWith("invalid_credential:", bad.Body!["error"]!["message"]!.GetValue<string>());
    }

    /// <summary>Codex shows a text only inside an item it was told about; with bare deltas it answers nothing.</summary>
    [Fact]
    public async Task A_fake_responses_stream_opens_and_closes_its_message()
    {
        var key = await KeyAsync(_c, "items");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/responses") { Content = JsonContent.Create(new { model = "chat", stream = true, input = "Hej" }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _c.SendAsync(request, Ct);
        var events = (await response.Content.ReadAsStringAsync(Ct)).Split('\n').Where(l => l.StartsWith("data: ", StringComparison.Ordinal))
            .Select(l => JsonNode.Parse(l[6..])!).ToList();

        var types = events.Select(e => e["type"]!.GetValue<string>()).ToList();
        Assert.Equal(["response.created", "response.in_progress", "response.output_item.added", "response.content_part.added"], types.Take(4));
        Assert.Equal(["response.output_text.done", "response.content_part.done", "response.output_item.done", "response.completed"], types.TakeLast(4));
        Assert.All(types[4..^4], t => Assert.Equal("response.output_text.delta", t));
        Assert.Equal(Enumerable.Range(0, events.Count), events.Select(e => e["sequence_number"]!.GetValue<int>()));

        const string text = "Hello from fake-a (fake-small) over openai.responses.";
        Assert.Equal(text, string.Concat(events.Where(e => e["type"]!.GetValue<string>() == "response.output_text.delta").Select(e => e["delta"]!.GetValue<string>())));
        var item = events[^2]["item"]!;
        Assert.Equal(text, item["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("completed", item["status"]!.GetValue<string>());
        Assert.Single(events.Select(e => (e["item_id"] ?? e["item"]?["id"])?.GetValue<string>()).OfType<string>().Distinct());
    }

    [Fact]
    public async Task Fake_streams_carry_usage_into_the_tee()
    {
        var key = await KeyAsync(_c, "streams");
        var chat = await ChatAsync(_c, key, "chat", stream: true);
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        var text = await chat.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("data: [DONE]", text);
        Assert.False(text.Contains("\"usage\""), text);   // the caller did not ask for the usage chunk
        Assert.DoesNotContain("\"model\":\"fake-small\"", text);  // the model is the caller's
        Assert.Contains("\"model\":\"chat\"", text);

        var messages = await Messages(key, "chat-b", stream: true);
        var events = await messages.Response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("event: message_stop", events);
        Assert.Contains("\"model\":\"chat-b\"", events);

        var token = await TokenAsync(_c, Mikkel);
        var usage = await SendAsync(_c, HttpMethod.Get, "/api/v1/usage?project=streams&groupBy=platformModel", token);
        var rows = usage.Body!["rows"]!.AsArray();
        Assert.Contains(rows, r => r!["platformModel"]!.GetValue<string>() == "chat-b" && r["inputTokens"]!.GetValue<long>() > 0 && r["outputTokens"]!.GetValue<long>() > 0);
        Assert.Contains(rows, r => r!["platformModel"]!.GetValue<string>() == "chat-a" && r["outputTokens"]!.GetValue<long>() > 0);
    }
}
