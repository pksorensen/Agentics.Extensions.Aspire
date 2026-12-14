using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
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
/// Two hosted services behind the platform with ONE platform key each (architecture A), in both data-plane modes:
/// a hosted multi-provider gateway in the shape of Vercel AI Gateway (OpenAI paths and <c>/v1/messages</c>) and the
/// Anthropic API (Messages-native). The fakes answer in each service's documented response, error and header
/// shapes; the tests pin what reaches the caller when those flow back, per mode. Where a test pins something the
/// spec does not want (§9.7, §9.8), its name says so: it is a measurement, not an endorsement.
/// </summary>
public sealed class VercelAnthropicTests : IAsyncLifetime
{
    private const string VercelKey = "vck_platform-key-at-the-gateway";
    private const string AnthropicKey = "sk-ant-platform-key-at-the-provider";

    private WebApplication? _vercelApp, _anthropicApp;
    private readonly FakeVendorState _vercel = new() { ApiKey = VercelKey }, _anthropic = new() { ApiKey = AnthropicKey };
    private readonly List<IDisposable> _platforms = [];

    private static string Seed(string dataPlane, bool anthropicProvider = true, string policy = "[\"global\"]") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": {{policy}} },
          "upstreams": [
            { "id": "vercel", "kind": "openai-compatible", "baseUrl": "http://vercel.test/v1", "anthropicBaseUrl": "http://vercel.test",
              "apiKeyVariable": "VERCEL_KEY", "dataPlane": "{{dataPlane}}" },
            { "id": "anthropic", "kind": "openai-compatible", "baseUrl": "http://anthropic.test/v1", "anthropicBaseUrl": "http://anthropic.test",
              "apiKeyVariable": "ANTHROPIC_KEY", "dataPlane": "{{dataPlane}}", "native": {{(anthropicProvider ? "{ \"kind\": \"anthropic\" }" : "null")}} }
          ],
          "models": [
            { "id": "gw-claude", "family": "claude", "protocols": ["openai.chat", "anthropic.messages"], "geography": ["EU"], "upstream": "vercel", "deployment": "anthropic/claude-fake-large" },
            { "id": "claude", "family": "claude", "protocols": ["anthropic.messages"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-fake-large" }
          ]
        }
        """;

    private static async Task<WebApplication> StartAsync(Action<WebApplication> map)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        map(app);
        await app.StartAsync();
        return app;
    }

    public async ValueTask InitializeAsync()
    {
        _vercelApp = await StartAsync(a => FakeVercelApp.Map(a, _vercel));
        _anthropicApp = await StartAsync(a => FakeAnthropicApp.Map(a, _anthropic));
    }

    /// <summary>One "upstream" client for two services: the host of the request picks the fake.</summary>
    private sealed class ByHost(HttpMessageHandler vercel, HttpMessageHandler anthropic) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _vercel = new(vercel), _anthropic = new(anthropic);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (request.RequestUri!.Host == "anthropic.test" ? _anthropic : _vercel).SendAsync(request, ct);
    }

    private HttpClient Platform(string seed, string vercelKey = VercelKey, string anthropicKey = AnthropicKey)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("VERCEL_KEY", vercelKey);
            b.UseSetting("ANTHROPIC_KEY", anthropicKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() =>
                new ByHost(_vercelApp!.GetTestServer().CreateHandler(), _anthropicApp!.GetTestServer().CreateHandler())));
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        _platforms.Add(factory);
        return factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_vercelApp is not null) await _vercelApp.DisposeAsync();
        if (_anthropicApp is not null) await _anthropicApp.DisposeAsync();
    }

    private static async Task<(string Token, string Key)> RegisterAsync(HttpClient c, string boundary = "global")
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, _) = await PlatformFixture.RegisterAsync(c, token, "va", "app",
            new { roles = new object[] { new { name = "gw-claude" }, new { name = "claude" } }, dataBoundary = new[] { boundary } });
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key);
    }

    private static string Body(string model, string text = "Say hello.", bool stream = false) =>
        new JsonObject
        {
            ["model"] = model, ["max_tokens"] = 40, ["stream"] = stream,
            ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = text }),
        }.ToJsonString();

    /// <summary>A call as an SDK makes it: the OpenAI surface with a bearer, the Messages surface with <c>x-api-key</c>.</summary>
    private static async Task<(HttpStatusCode Status, string Text, JsonNode? Json, HttpResponseMessage Response)> Call(HttpClient c, string key, string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        if (path.StartsWith("/anthropic"))
        {
            request.Headers.TryAddWithoutValidation("x-api-key", key);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            request.Headers.TryAddWithoutValidation("anthropic-beta", "fine-grained-tool-streaming-2025-05-14");
        }
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        var response = await c.SendAsync(request, Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text, text.TrimStart().StartsWith('{') ? JsonNode.Parse(text) : null, response);
    }

    private const string Chat = "/openai/v1/chat/completions";
    private const string Messages = "/anthropic/v1/messages";

    private static string? Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;

    // ---- the hosted gateway (Vercel AI Gateway shape) ----

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_gateway_sees_the_platform_key_and_no_caller_context_and_its_own_headers_stay_behind(string mode)
    {
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var chat = await Call(c, key, Chat, Body("gw-claude"));
        Assert.Equal(HttpStatusCode.OK, chat.Status);

        var seen = _vercel.Last!;
        Assert.Equal("/v1/chat/completions", seen.Path);
        Assert.Equal("Bearer " + VercelKey, seen.Headers["authorization"]);
        Assert.DoesNotContain(seen.Headers.Values, v => v.Contains(key));                       // §9.2
        Assert.DoesNotContain(seen.Headers.Keys, h => h.StartsWith("ai-platform-"));            // a third party gets no caller context (§9.5 is not met)
        Assert.Contains("\"anthropic/claude-fake-large\"", Encoding.UTF8.GetString(seen.Body)); // the upstream's own model id

        Assert.Null(Header(chat.Response, "x-vercel-id"));                                      // §9.8: the built-in list
        Assert.Equal("EU", Header(chat.Response, "ai-platform-geography"));                     // §9.6
        Assert.Equal("va", Header(chat.Response, "ai-platform-project"));
        // §9.4 SHOULD: only the full data plane puts the caller's model name back.
        Assert.Equal(mode == "full" ? "gw-claude" : "anthropic/claude-fake-large", chat.Json!["model"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_gateway_names_the_serving_provider_inside_the_body_in_both_modes(string mode)
    {
        // Measurement (§9.8 "upstream identifiers removed", §10.1): the routing block is in the answer's body, and
        // neither data plane removes it. Full rewrites `model` only.
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var chat = await Call(c, key, Chat, Body("gw-claude"));
        var routing = chat.Json!["choices"]![0]!["message"]!["provider_metadata"]!["gateway"]!["routing"]!;
        Assert.Equal("anthropic", routing["resolvedProvider"]!.GetValue<string>());
        Assert.Equal("anthropic/claude-fake-large", routing["originalModelId"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_gateways_own_402_and_429_are_answered_by_their_meaning(string mode)
    {
        // Measured: 402 means the PLATFORM's account at the gateway is out of budget; 429 is the gateway's own
        // limit. Spec Draft 3 §9.7/§9.11: neither is relayed as it came. The budget is the operator's, so 503
        // upstream_budget_exhausted; the throttling is 429 upstream_rate_limited with the gateway's Retry-After.
        // Neither names a registration's limit.
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);

        var broke = await Call(c, key, Chat, Body("gw-claude", "[[fake:402]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, broke.Status);
        Assert.Equal("upstream_budget_exhausted", broke.Json!["error"]!["code"]!.GetValue<string>());
        Assert.DoesNotContain("budget for this team", broke.Json["error"]!["message"]!.GetValue<string>());
        Assert.NotNull(Header(broke.Response, "Retry-After"));
        Assert.Null(Header(broke.Response, "ai-platform-limit"));

        var limited = await Call(c, key, Chat, Body("gw-claude", "[[fake:429]]"));
        Assert.Equal((HttpStatusCode)429, limited.Status);
        Assert.Equal("upstream_rate_limited", limited.Json!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("9", Header(limited.Response, "Retry-After"));
        Assert.Null(Header(limited.Response, "ai-platform-limit"));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task On_the_gateways_Messages_path_the_platform_key_travels_in_both_headers(string mode)
    {
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var message = await Call(c, key, Messages, Body("gw-claude"));
        Assert.Equal(HttpStatusCode.OK, message.Status);
        var seen = _vercel.Last!;
        Assert.Equal("/v1/messages", seen.Path);
        Assert.Equal(("Bearer " + VercelKey, VercelKey), (seen.Headers["authorization"], seen.Headers["x-api-key"]));
        Assert.Equal(("2023-06-01", "fine-grained-tool-streaming-2025-05-14"), (seen.Headers["anthropic-version"], seen.Headers["anthropic-beta"]));   // §9.1
        // The platform's answer to the gateway's throttling is in the Messages shape (§9.8), with the protocol code first.
        var limited = await Call(c, key, Messages, Body("gw-claude", "[[fake:429]]"));
        Assert.Equal(("error", "rate_limit_error"), (limited.Json!["type"]!.GetValue<string>(), limited.Json["error"]!["type"]!.GetValue<string>()));
        Assert.StartsWith("upstream_rate_limited:", limited.Json["error"]!["message"]!.GetValue<string>());
    }

    // ---- the Anthropic API ----

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_provider_gets_the_platform_key_in_x_api_key_only_and_its_identifiers_and_the_organisations_limits_stay_behind(string mode)
    {
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var message = await Call(c, key, Messages, Body("claude"));
        Assert.Equal(HttpStatusCode.OK, message.Status);

        var seen = _anthropic.Last!;
        Assert.Equal("/v1/messages", seen.Path);
        Assert.Equal(AnthropicKey, seen.Headers["x-api-key"]);
        Assert.False(seen.Headers.ContainsKey("authorization"));                                 // the provider's KeyHeader
        Assert.DoesNotContain(seen.Headers.Values, v => v.Contains(key));                        // §9.2
        Assert.Equal(("2023-06-01", "fine-grained-tool-streaming-2025-05-14"), (seen.Headers["anthropic-version"], seen.Headers["anthropic-beta"]));   // §9.1
        Assert.DoesNotContain(seen.Headers.Keys, h => h.StartsWith("ai-platform-"));

        Assert.Null(Header(message.Response, "anthropic-organization-id"));                      // §9.8
        Assert.Null(Header(message.Response, "anthropic-workspace-id"));
        Assert.Equal("unknown", Header(message.Response, "ai-platform-geography"));               // §9.6
        // Decision (was a measurement before the provider classified answers): the request id is an upstream identifier
        // and the anthropic-ratelimit-* numbers are the whole ORGANISATION's, not the caller's, so neither reaches a
        // caller in either mode (§9.8). The platform's own limits are the caller's to see.
        Assert.Null(Header(message.Response, "request-id"));
        Assert.DoesNotContain(message.Response.Headers, h => h.Key.StartsWith("anthropic-ratelimit-", StringComparison.OrdinalIgnoreCase));
        // Attribution is on by default: the registration's user profile rides along, made by the platform.
        Assert.StartsWith("uprof_", seen.Headers["anthropic-user-profile-id"]);
        Assert.Equal(mode == "full" ? "claude" : "claude-fake-large", message.Json!["model"]!.GetValue<string>());   // §9.4 SHOULD

        var count = await Call(c, key, Messages + "/count_tokens", """{"model":"claude","messages":[{"role":"user","content":"Say hello."}]}""");
        Assert.Equal(HttpStatusCode.OK, count.Status);
        Assert.True(count.Json!["input_tokens"]!.GetValue<long>() > 0);
        Assert.Equal("/v1/messages/count_tokens", _anthropic.Last!.Path);
    }

    [Fact]
    public async Task Without_the_provider_the_key_also_travels_as_a_bearer_and_the_workspace_id_reaches_the_caller()
    {
        // The same upstream declared as a plain openai-compatible service: what `native.kind: anthropic` is for.
        var c = Platform(Seed("full", anthropicProvider: false));
        var (_, key) = await RegisterAsync(c);
        var message = await Call(c, key, Messages, Body("claude"));
        Assert.Equal(HttpStatusCode.OK, message.Status);
        Assert.Equal(("Bearer " + AnthropicKey, AnthropicKey), (_anthropic.Last!.Headers["authorization"], _anthropic.Last.Headers["x-api-key"]));
        Assert.Equal(FakeAnthropicApp.WorkspaceId, Header(message.Response, "anthropic-workspace-id"));
        Assert.Null(Header(message.Response, "anthropic-organization-id"));   // already on the built-in list
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_Messages_stream_keeps_its_events_and_only_full_puts_the_callers_model_back(string mode)
    {
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var stream = await Call(c, key, Messages, Body("claude", stream: true));
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        Assert.Equal("text/event-stream", stream.Response.Content.Headers.ContentType!.MediaType);
        foreach (var name in new[] { "message_start", "content_block_start", "ping", "content_block_delta", "content_block_stop", "message_delta", "message_stop" })
            Assert.Contains($"event: {name}\n", stream.Text);
        Assert.Contains(mode == "full" ? "\"model\":\"claude\"" : "\"model\":\"claude-fake-large\"", stream.Text);
        // Passthrough is the bytes the provider wrote (its spacing included); full re-serialises each event.
        Assert.Equal(mode == "passthrough", stream.Text.Contains("\"type\":\"message_start\",  \"message\""));
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_providers_own_errors_are_the_protocols_where_it_has_one_and_are_relayed_without_its_identifiers(string mode)
    {
        // Decision (these were measurements before the provider classified answers), the same in both modes.
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);

        // The organisation's rate limit: 429 in the Messages shape with the provider's Retry-After, and none of the
        // organisation's rate-limit numbers.
        var limited = await Call(c, key, Messages, Body("claude", "[[fake:429]]"));
        Assert.Equal((HttpStatusCode)429, limited.Status);
        Assert.Equal(("error", "rate_limit_error"), (limited.Json!["type"]!.GetValue<string>(), limited.Json["error"]!["type"]!.GetValue<string>()));
        Assert.Equal("17", Header(limited.Response, "Retry-After"));
        Assert.Null(Header(limited.Response, "anthropic-ratelimit-input-tokens-remaining"));
        Assert.Null(limited.Json["request_id"]);
        Assert.DoesNotContain("req_", limited.Text);

        // The tier's monthly cap (429 without Retry-After), a spend limit the organisation set itself (a 400 at this
        // provider) and an organisation out of credit (402) are the organisation's, not a registration's limit
        // (§9.7 limits are per registration): 503 upstream_budget_exhausted, no protocol limit named, with a Retry-After that runs
        // to the access date the provider names.
        foreach (var trigger in new[] { "spend-cap", "spend-limit" })
        {
            var capped = await Call(c, key, Messages, Body("claude", $"[[fake:{trigger}]]"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, capped.Status);
            Assert.StartsWith("upstream_budget_exhausted:", capped.Json!["error"]!["message"]!.GetValue<string>());
            Assert.Equal("overloaded_error", capped.Json["error"]!["type"]!.GetValue<string>());
            Assert.Null(Header(capped.Response, "ai-platform-limit"));
            var wait = int.Parse(Header(capped.Response, "Retry-After")!);
            Assert.InRange(wait, 1, (int)(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero) - DateTimeOffset.UtcNow).TotalSeconds + 1);
        }

        // The platform's billing problem is the operator's, not the caller's: 503 with Retry-After, never a 402.
        var broke = await Call(c, key, Messages, Body("claude", "[[fake:402]]"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, broke.Status);
        Assert.NotNull(Header(broke.Response, "Retry-After"));
        Assert.Null(broke.Json!["request_id"]);
        // The provider's overload passes in the provider's shape, without its request id.
        var overloaded = await Call(c, key, Messages, Body("claude", "[[fake:529]]"));
        Assert.Equal(((HttpStatusCode)529, "overloaded_error"), (overloaded.Status, overloaded.Json!["error"]!["type"]!.GetValue<string>()));
        // A 403 from the provider is taken for a refusal of the platform's key and becomes 502.
        Assert.Equal(HttpStatusCode.BadGateway, (await Call(c, key, Messages, Body("claude", "[[fake:403]]"))).Status);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_platform_key_the_provider_refuses_is_a_502_that_names_no_key(string mode)
    {
        var c = Platform(Seed(mode), anthropicKey: "sk-ant-wrong");
        var (_, key) = await RegisterAsync(c);
        var refused = await Call(c, key, Messages, Body("claude"));
        Assert.Equal(HttpStatusCode.BadGateway, refused.Status);
        Assert.Equal("error", refused.Json!["type"]!.GetValue<string>());
        Assert.DoesNotContain("x-api-key", refused.Text);
        Assert.DoesNotContain("sk-ant", refused.Text);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task The_platform_still_judges_the_model_and_lists_only_the_grant(string mode)
    {
        var c = Platform(Seed(mode));
        var (_, key) = await RegisterAsync(c);
        var before = _anthropic.Seen.Count + _vercel.Seen.Count;

        // The upstream model id is not a platform model: refused by the platform, never forwarded (§9.4).
        var raw = await Call(c, key, Messages, Body("claude-fake-small"));
        Assert.Equal(HttpStatusCode.Forbidden, raw.Status);
        Assert.StartsWith("model_not_allowed:", raw.Json!["error"]!["message"]!.GetValue<string>());
        // A Messages-only model is not reachable over the OpenAI surface (§10.3: no translation).
        var chat = await Call(c, key, Chat, Body("claude"));
        Assert.Equal((HttpStatusCode.Forbidden, "model_not_allowed"), (chat.Status, chat.Json!["error"]!["code"]!.GetValue<string>()));
        Assert.Equal(before, _anthropic.Seen.Count + _vercel.Seen.Count);

        // §9.3: the caller's grant, not the provider's catalogue.
        using var list = new HttpRequestMessage(HttpMethod.Get, "/anthropic/v1/models");
        list.Headers.TryAddWithoutValidation("x-api-key", key);
        var models = JsonNode.Parse(await (await c.SendAsync(list, Ct)).Content.ReadAsStringAsync(Ct))!;
        Assert.Equal(["claude", "gw-claude"], models["data"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_registration_bounded_to_the_EU_is_denied_the_direct_provider_model()
    {
        // The provider offers no EU geography, so its model is `global`, and §12.3 keeps it out of an EU boundary.
        var c = Platform(Seed("full", policy: "[\"EU\", \"global\"]"));
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, _) = await PlatformFixture.RegisterAsync(c, token, "va-eu", "app",
            new { roles = new object[] { new { name = "claude" } }, dataBoundary = new[] { "EU" } });
        Assert.Equal("denied", grant["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await Call(c, key, Messages, Body("claude"))).Status);
        Assert.Empty(_anthropic.Seen);
    }
}
