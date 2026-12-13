using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The Hetzner provider against the real Hetzner, run only with <c>AIP_HETZNER_LIVE=1</c>, <c>HETZNER_KEY</c> (an
/// inference token) and <c>HETZNER_API_TOKEN</c> (a read/write API token) in the environment. Every token it mints
/// carries <c>purpose=aipp-test</c>, a run-unique <c>aip-platform</c> label and a 1.00 EUR cap, and every token with
/// that run's label is deleted in <c>finally</c>, whatever happened. Tokens without it are never touched.
/// </summary>
public sealed class HetznerLiveTests
{
    private static bool Live => Environment.GetEnvironmentVariable("AIP_HETZNER_LIVE") == "1"
        && Environment.GetEnvironmentVariable("HETZNER_KEY") is { Length: > 0 }
        && Environment.GetEnvironmentVariable("HETZNER_API_TOKEN") is { Length: > 0 };

    private static string Seed(string mode, string instance) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true, "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": { "experiment": { "tokensPerMinute": 200000, "tokensPerMonth": 1000000 } },
          "upstreams": [
            { "id": "hetzner", "kind": "openai-compatible", "baseUrl": "https://inference.hetzner.com/v1", "anthropicBaseUrl": "https://inference.hetzner.com",
              "apiKeyVariable": "HETZNER_KEY", "upstreamOnlyHeaders": ["x-llm-d-"],
              "native": { "kind": "hetzner", "adminKeyVariable": "HETZNER_API_TOKEN",
                "settings": { "upstreamKeys": "{{mode}}", "poolSize": "1", "costCap": "1.00", "eurPerMillionTokens": "0.01",
                              "graceSeconds": "0", "instance": "{{instance}}", "labels": "purpose=aipp-test" } } }
          ],
          "models": [
            { "id": "chat-eu", "family": "glm-5.3-flash", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["EU"], "upstream": "hetzner", "deployment": "zai-org/GLM-5.3-Flash" },
            { "id": "embed-eu", "family": "bge-m3", "kinds": ["embedding"], "protocols": ["openai.embeddings"], "geography": ["EU"], "upstream": "hetzner", "deployment": "BAAI/bge-m3" },
            { "id": "chat-gone", "family": "gone", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["EU"], "upstream": "hetzner", "deployment": "vendor/not-served" }
          ],
          "tierDefaults": { "chat": "chat-eu" },
          "projectPolicy": { "dataBoundary": ["EU"] }
        }
        """;

    private static readonly object Roles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "chat-gone" }, new { name = "embed-eu", kind = "embedding", protocols = new[] { "openai.embeddings" } } },
        dataBoundary = new[] { "EU" },
    };

    private static HttpClient Admin()
    {
        var client = new HttpClient { BaseAddress = new Uri("https://api.hetzner.com/v1/") };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Environment.GetEnvironmentVariable("HETZNER_API_TOKEN"));
        return client;
    }

    private static async Task<List<long>> OursAsync(HttpClient admin, string instance)
    {
        var list = JsonNode.Parse(await admin.GetStringAsync($"inference_tokens?per_page=50&label_selector={Uri.EscapeDataString($"aip-platform={instance},purpose=aipp-test")}", Ct))!;
        return list["inference_tokens"]!.AsArray().Select(t => t!["id"]!.GetValue<long>()).ToList();
    }

    private static async Task CleanUpAsync(HttpClient admin, string instance)
    {
        foreach (var id in await OursAsync(admin, instance)) await admin.DeleteAsync($"inference_tokens/{id}", Ct);
        Assert.Empty(await OursAsync(admin, instance));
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

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body, bool xApiKey = false) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            if (xApiKey) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
            else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    private static void NoKey(List<string> seen, IEnumerable<string> keys)
    {
        foreach (var key in keys.Where(k => k.Length > 12).Distinct())
            Assert.DoesNotContain(seen, s => s.Contains(key, StringComparison.Ordinal) || s.Contains(key[..12], StringComparison.Ordinal));
    }

    [Fact]
    public async Task Registration_mode_against_hetzner()
    {
        Assert.SkipUnless(Live, "Set AIP_HETZNER_LIVE=1, HETZNER_KEY and HETZNER_API_TOKEN to run against Hetzner.");
        var instance = "aipp-live-" + Guid.NewGuid().ToString("n")[..8];
        using var admin = Admin();
        var seen = new List<string>();
        var keys = new List<string> { Environment.GetEnvironmentVariable("HETZNER_KEY")! };
        try
        {
            var (factory, c) = Platform(Seed("registration", instance), seen);
            using (factory)
            {
                var token = await TokenAsync(c, Mikkel);
                var (_, key, id) = await RegisterAsync(c, token, "hz", "app", Roles);
                var minted = Assert.Single(await OursAsync(admin, instance));
                var detail = JsonNode.Parse(await admin.GetStringAsync($"inference_tokens/{minted}", Ct))!["inference_token"]!;
                Assert.Equal("1.00", detail["cost_cap"]!["net"]!.GetValue<string>());
                Assert.Equal("aipp-test", detail["labels"]!["purpose"]!.GetValue<string>());
                var store = factory.Services.GetRequiredService<PlatformStore>();
                lock (store.Gate) keys.Add(store.Doc.Credentials.Single(x => x.Id == id).Native!["hetzner"].Secret!);

                var chat = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 16, messages = new[] { new { role = "user", content = "Say hi." } } });
                Assert.True(chat.Status == HttpStatusCode.OK, $"chat: {chat.Status} {chat.Body}");
                Assert.Equal("chat", chat.Body!["model"]!.GetValue<string>());
                var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat", max_tokens = 64, messages = new[] { new { role = "user", content = "Say hi." } } }, xApiKey: true);
                Assert.True(messages.Status == HttpStatusCode.OK, $"messages: {messages.Status} {messages.Body}");
                Assert.Equal("chat", messages.Body!["model"]!.GetValue<string>());
                var embeddings = await Post(c, key, "/openai/v1/embeddings", new { model = "embed-eu", input = "Hej" });
                Assert.True(embeddings.Status == HttpStatusCode.OK, $"embeddings: {embeddings.Status} {embeddings.Body}");
                var stream = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", stream = true, max_tokens = 16, messages = new[] { new { role = "user", content = "Say hi." } } });
                Assert.Equal(HttpStatusCode.OK, stream.Status);
                var gone = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-gone", messages = new[] { new { role = "user", content = "x" } } });
                Assert.Equal(HttpStatusCode.BadGateway, gone.Status);
                Assert.Equal(minted, Assert.Single(await OursAsync(admin, instance)));   // an unknown-model 401 drops nothing

                var boss = await TokenAsync(c, Anders, "ai.develop ai.admin");
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/suspend", boss, new { reason = "live test" })).Status);
                Assert.Empty(await OursAsync(admin, instance));
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/hz/apps/app/stages/dev/resume", boss, new { })).Status);
                var again = Assert.Single(await OursAsync(admin, instance));
                Assert.NotEqual(minted, again);
                lock (store.Gate) keys.Add(store.Doc.Credentials.Single(x => x.Id == id).Native!["hetzner"].Secret!);
                Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 8, messages = new[] { new { role = "user", content = "Hi" } } })).Status);

                var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/hetzner/native-usage", boss);
                Assert.Equal(HttpStatusCode.OK, report.Status);

                Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/hz/apps/app/stages/dev/credentials/{id}", token)).Status);
                Assert.Empty(await OursAsync(admin, instance));
            }
            NoKey(seen, keys);
        }
        finally { await CleanUpAsync(admin, instance); }
    }

    [Fact]
    public async Task Pool_mode_against_hetzner()
    {
        Assert.SkipUnless(Live, "Set AIP_HETZNER_LIVE=1, HETZNER_KEY and HETZNER_API_TOKEN to run against Hetzner.");
        var instance = "aipp-live-" + Guid.NewGuid().ToString("n")[..8];
        using var admin = Admin();
        var seen = new List<string>();
        var keys = new List<string> { Environment.GetEnvironmentVariable("HETZNER_KEY")! };
        try
        {
            var (factory, c) = Platform(Seed("pool", instance), seen);
            using (factory)
            {
                var token = await TokenAsync(c, Mikkel);
                var (_, key, _) = await RegisterAsync(c, token, "hz", "app", Roles);
                var chat = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 8, messages = new[] { new { role = "user", content = "Hi" } } });
                Assert.True(chat.Status == HttpStatusCode.OK, $"chat: {chat.Status} {chat.Body}");
                var first = Assert.Single(await OursAsync(admin, instance));
                var store = factory.Services.GetRequiredService<PlatformStore>();
                lock (store.Gate) keys.AddRange(store.Doc.NativePools!["hetzner"].Select(p => p.Secret));

                var boss = await TokenAsync(c, Anders, "ai.develop ai.admin");
                Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/hetzner/rotate", boss)).Status);
                await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
                var second = Assert.Single(await OursAsync(admin, instance));
                Assert.NotEqual(first, second);
                lock (store.Gate) keys.AddRange(store.Doc.NativePools!["hetzner"].Select(p => p.Secret));
                Assert.Equal(HttpStatusCode.OK, (await Post(c, key, "/openai/v1/chat/completions", new { model = "chat", max_tokens = 8, messages = new[] { new { role = "user", content = "Hi" } } })).Status);
            }
            NoKey(seen, keys);
        }
        finally { await CleanUpAsync(admin, instance); }
    }
}
