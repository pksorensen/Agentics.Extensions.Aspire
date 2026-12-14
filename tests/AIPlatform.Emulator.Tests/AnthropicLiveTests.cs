using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The Anthropic provider against the real Anthropic API, run only with <c>AIP_ANTHROPIC_LIVE=1</c>,
/// <c>ANTHROPIC_KEY</c> (an inference key of the developer role or higher) and, for the admin reads,
/// <c>ANTHROPIC_ADMIN_KEY</c> in the environment. Each run uses a run-unique instance label; every user profile with
/// that label is deleted in <c>finally</c>, and profiles without it are never touched.
/// <para>The pool test also needs <c>AIP_ANTHROPIC_LIVE_POOL=1</c> and <c>ANTHROPIC_POOL_KEY_NAME</c>: it suspends
/// and resumes the one key with exactly that name (the key in <c>ANTHROPIC_KEY</c>), asserts the name before it
/// changes anything, and sets that key active again in <c>finally</c>. No other key in the organisation is changed.</para>
/// </summary>
[Collection("AnthropicCollection")]
public sealed class AnthropicLiveTests
{
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;
    private static bool Live => Env("AIP_ANTHROPIC_LIVE") == "1" && Env("ANTHROPIC_KEY") is not null;
    private static bool LiveAdmin => Live && Env("ANTHROPIC_ADMIN_KEY") is not null;
    private static bool LivePool => LiveAdmin && Env("AIP_ANTHROPIC_LIVE_POOL") == "1" && Env("ANTHROPIC_POOL_KEY_NAME") is not null;
    private const string Api = "https://api.anthropic.com/v1/";

    private static string Seed(string mode, string instance, bool admin) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["global"] },
          "upstreams": [
            { "id": "anthropic", "kind": "openai-compatible", "baseUrl": "https://api.anthropic.com/v1", "anthropicBaseUrl": "https://api.anthropic.com",
              "apiKeyVariable": "ANTHROPIC_KEY",
              "native": { "kind": "anthropic", {{(admin ? "\"adminKeyVariable\": \"ANTHROPIC_ADMIN_KEY\"," : "")}}
                "settings": { "upstreamKeys": "{{mode}}", "attribution": "required", "instance": "{{instance}}", "referencePrefix": "aipp-test-" } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "claude-haiku", "protocols": ["anthropic.messages", "openai.chat"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-haiku-5-5" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    private static readonly object Roles = new { roles = new object[] { new { name = "chat-fast" } }, dataBoundary = new[] { "global" } };

    private static HttpClient Anthropic(string key)
    {
        var client = new HttpClient { BaseAddress = new Uri(Api) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("x-api-key", key);
        client.DefaultRequestHeaders.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        return client;
    }

    private static async Task<List<JsonNode>> OurProfilesAsync(HttpClient api, string instance)
    {
        var ours = new List<JsonNode>();
        string? page = null;
        for (var i = 0; i < 100; i++)
        {
            var answer = JsonNode.Parse(await api.GetStringAsync("user_profiles?limit=100" + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)), Ct))!;
            ours.AddRange(answer["data"]!.AsArray().Where(p => (string?)p!["metadata"]?["aip-platform"] == instance).Select(p => p!));
            page = (string?)answer["next_page"];
            if (page is null) break;
        }
        return ours;
    }

    private static async Task CleanUpAsync(string instance)
    {
        using var api = Anthropic(Env("ANTHROPIC_KEY")!);
        foreach (var p in await OurProfilesAsync(api, instance)) await api.DeleteAsync("user_profiles/" + (string)p["id"]!, Ct);
        Assert.Empty(await OurProfilesAsync(api, instance));
    }

    private static (WebApplicationFactory<Program>, HttpClient) Platform(string seed, List<string> seen)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.ConfigureLogging(l => l.ClearProviders());
        });
        return (factory, factory.CreateDefaultClient(new Capture(seen)));
    }

    private sealed class Capture(List<string> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            seen.Add(string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"))
                + "\n" + await response.Content.ReadAsStringAsync(ct));
            return response;
        }
    }

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            r.Headers.TryAddWithoutValidation("x-api-key", key);
            r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        });

    private static void NoUpstreamSecrets(List<string> seen)
    {
        Assert.DoesNotContain(seen, s => s.Contains("sk-ant-", StringComparison.Ordinal));
        foreach (var secret in new[] { Env("ANTHROPIC_KEY"), Env("ANTHROPIC_ADMIN_KEY") })
            if (secret is { Length: > 12 })
                Assert.DoesNotContain(seen, s => s.Contains(secret[^8..], StringComparison.Ordinal));
        foreach (var header in new[] { "anthropic-organization-id", "anthropic-workspace-id", "anthropic-ratelimit-", "x-ratelimit-", "request-id:", "cf-ray" })
            Assert.False(seen.Any(s => s.Contains(header, StringComparison.OrdinalIgnoreCase)), $"'{header.Trim()}' reached the consumer in response {seen.FindIndex(s => s.Contains(header, StringComparison.OrdinalIgnoreCase))}.");
    }

    [Fact]
    public async Task Shared_key_with_attribution_against_anthropic()
    {
        Assert.SkipUnless(Live, "Set AIP_ANTHROPIC_LIVE=1 and ANTHROPIC_KEY to run against Anthropic.");
        var instance = "aipp-test-live-" + Guid.NewGuid().ToString("n")[..8];
        var seen = new List<string>();
        try
        {
            var (factory, c) = Platform(Seed("shared", instance, LiveAdmin), seen);
            using (factory)
            {
                var token = await TokenAsync(c, Mikkel);
                var (_, key, _) = await RegisterAsync(c, token, "an", "app", Roles);

                var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 32, messages = new[] { new { role = "user", content = "Say hi." } } });
                Assert.True(messages.Status == HttpStatusCode.OK, $"messages: {messages.Status} {messages.Body}");
                Assert.Equal("chat-fast", messages.Body!["model"]!.GetValue<string>());

                var stream = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
                    new { model = "chat-fast", max_tokens = 32, stream = true, messages = new[] { new { role = "user", content = "Say hi." } } },
                    r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
                Assert.Equal(HttpStatusCode.OK, stream.Status);
                var text = await stream.Response.Content.ReadAsStringAsync(Ct);
                Assert.Contains("\"model\":\"chat-fast\"", text);
                Assert.DoesNotContain("claude-haiku-5-5", text);

                var count = await Post(c, key, "/anthropic/v1/messages/count_tokens", new { model = "chat-fast", messages = new[] { new { role = "user", content = "Hej" } } });
                Assert.True(count.Status == HttpStatusCode.OK, $"count_tokens: {count.Status} {count.Body}");
                Assert.True(count.Body!["input_tokens"]!.GetValue<int>() > 0);

                var chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
                    new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Say hi." } } },
                    r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key));
                Assert.True(chat.Status == HttpStatusCode.OK, $"chat: {chat.Status} {chat.Body}");
                Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());

                // One profile for the registration, with an opaque reference and the run's label.
                using var api = Anthropic(Env("ANTHROPIC_KEY")!);
                var profile = Assert.Single(await OurProfilesAsync(api, instance));
                Assert.StartsWith("aipp-test-", (string)profile["external_user_details"]!["reference_id"]!);
                Assert.StartsWith("uprof_", (string)profile["id"]!);

                if (LiveAdmin)
                {
                    var boss = await TokenAsync(c, Anders, "ai.develop ai.admin");
                    var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/native-usage", boss);
                    Assert.True(report.Status == HttpStatusCode.OK, $"native-usage: {report.Status} {report.Body}");
                    seen.Add(report.Body?.ToJsonString() ?? "");
                }
            }
            NoUpstreamSecrets(seen);
        }
        finally { await CleanUpAsync(instance); }
    }

    [Fact]
    public async Task One_pool_key_suspended_and_resumed_against_anthropic()
    {
        Assert.SkipUnless(LivePool, "Set AIP_ANTHROPIC_LIVE=1, AIP_ANTHROPIC_LIVE_POOL=1, ANTHROPIC_KEY, ANTHROPIC_ADMIN_KEY and ANTHROPIC_POOL_KEY_NAME.");
        var instance = "aipp-test-live-" + Guid.NewGuid().ToString("n")[..8];
        var name = Env("ANTHROPIC_POOL_KEY_NAME")!;
        var seen = new List<string>();
        string? apiKeyId = null;
        using var admin = new HttpClient { BaseAddress = new Uri(Api + "organizations/") };
        admin.DefaultRequestHeaders.TryAddWithoutValidation("x-api-key", Env("ANTHROPIC_ADMIN_KEY"));
        admin.DefaultRequestHeaders.TryAddWithoutValidation("anthropic-version", "2023-06-01");
        try
        {
            var (factory, c) = Platform(Seed("pool", instance, admin: true), seen);
            using (factory)
            {
                var boss = await TokenAsync(c, Anders, "ai.develop ai.admin");
                var keys = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", boss);
                Assert.True(keys.Status == HttpStatusCode.OK, $"keys: {keys.Status} {keys.Body}");
                var member = Assert.Single(keys.Body!["keys"]!.AsArray())!;
                // Nothing changes unless the platform matched the key to exactly the one named.
                Assert.Equal((name, "active"), ((string?)member["name"], (string?)member["status"]));
                apiKeyId = (string)member["apiKeyId"]!;
                var before = JsonNode.Parse(await admin.GetStringAsync("api_keys/" + apiKeyId, Ct))!;
                Assert.Equal((name, "active"), ((string?)before["name"], (string?)before["status"]));

                var suspend = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/suspend", boss);
                Assert.True(suspend.Status == HttpStatusCode.OK, $"suspend: {suspend.Status} {suspend.Body}");
                Assert.Equal("inactive", (string?)JsonNode.Parse(await admin.GetStringAsync("api_keys/" + apiKeyId, Ct))!["status"]);

                var resume = await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/resume", boss);
                Assert.True(resume.Status == HttpStatusCode.OK, $"resume: {resume.Status} {resume.Body}");
                Assert.Equal("active", (string?)JsonNode.Parse(await admin.GetStringAsync("api_keys/" + apiKeyId, Ct))!["status"]);
                seen.Add(keys.Body.ToJsonString());
            }
            NoUpstreamSecrets(seen);
        }
        finally
        {
            if (apiKeyId is not null)
            {
                var now = JsonNode.Parse(await admin.GetStringAsync("api_keys/" + apiKeyId, CancellationToken.None))!;
                if ((string?)now["name"] == name && (string?)now["status"] != "active")
                    await admin.PostAsync("api_keys/" + apiKeyId, new StringContent("{\"status\":\"active\"}", System.Text.Encoding.UTF8, "application/json"), CancellationToken.None);
                Assert.Equal("active", (string?)JsonNode.Parse(await admin.GetStringAsync("api_keys/" + apiKeyId, CancellationToken.None))!["status"]);
            }
            await CleanUpAsync(instance);
        }
    }
}
