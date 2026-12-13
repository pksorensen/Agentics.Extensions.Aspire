using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The Vercel provider against the real Vercel AI Gateway, run only with <c>AIP_VERCEL_LIVE=1</c> and
/// <c>VERCEL_KEY</c> (an AI Gateway key) in the environment. It creates nothing at Vercel; it spends a few cents of
/// credit at most. Written for a free-tier account (five requests a minute per model, paid-only models refused): four
/// requests on <c>openai/gpt-5-mini</c> and one on a paid-only model.
/// </summary>
public sealed class VercelLiveTests
{
    private static bool Live => Environment.GetEnvironmentVariable("AIP_VERCEL_LIVE") == "1"
        && Environment.GetEnvironmentVariable("VERCEL_KEY") is { Length: > 0 };

    private const string Seed = $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true, "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "vercel", "kind": "openai-compatible", "baseUrl": "https://ai-gateway.vercel.sh/v1", "anthropicBaseUrl": "https://ai-gateway.vercel.sh",
              "apiKeyVariable": "VERCEL_KEY",
              "native": { "kind": "vercel", "settings": { "attribution": "true", "disallowPromptTraining": "true" } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "gpt-5-mini", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["global"], "upstream": "vercel", "deployment": "openai/gpt-5-mini" },
            { "id": "claude-paid", "family": "claude-haiku", "kinds": ["chat"], "protocols": ["openai.chat"], "geography": ["global"], "upstream": "vercel", "deployment": "anthropic/claude-haiku-5.5" }
          ],
          "projectPolicy": { "dataBoundary": ["global"] }
        }
        """;

    private sealed class Capture(List<string> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            var text = string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"))
                + "\n" + await response.Content.ReadAsStringAsync(ct);
            lock (seen) seen.Add(text);
            return response;
        }
    }

    private static Task<(HttpStatusCode Status, System.Text.Json.Nodes.JsonNode? Body, HttpResponseMessage Response)> Post(HttpClient c, string key, string path, object body, bool xApiKey = false,
        Action<HttpRequestMessage>? tweak = null) =>
        SendAsync(c, HttpMethod.Post, path, null, body, r =>
        {
            tweak?.Invoke(r);
            if (xApiKey) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
            else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    [Fact]
    public async Task Shared_key_against_the_real_gateway()
    {
        Assert.SkipUnless(Live, "Set AIP_VERCEL_LIVE=1 and VERCEL_KEY to run against Vercel AI Gateway.");
        var vercelKey = Environment.GetEnvironmentVariable("VERCEL_KEY")!;
        var seen = new List<string>();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.ConfigureLogging(l => l.ClearProviders());
        });
        var c = factory.CreateDefaultClient(new Capture(seen));   // starts the platform: the catalogue is checked here

        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "kundeservice", "assistent",
            new { roles = new object[] { new { name = "chat-fast" }, new { name = "claude-paid" } }, dataBoundary = new[] { "global" } });

        var chat = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-fast", max_completion_tokens = 64, messages = new[] { new { role = "user", content = "Svar med ét ord: hej." } } });
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());
        Assert.Null(chat.Body["choices"]![0]!["message"]!["provider_metadata"]);
        Assert.Null(chat.Body["usage"]!["cost"]);                                            // billing is the admin report's
        Assert.DoesNotContain("gen_", chat.Body["id"]!.GetValue<string>());
        Assert.False(chat.Response.Headers.Contains("X-Matched-Path"));
        Assert.DoesNotContain(chat.Response.Headers, h => h.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));

        // Measured: the gateway takes the model from ai-model-id over the body. Forwarded, this paid-only model would
        // answer 403 (a 502 here); dropped, the granted model answers.
        var steered = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-fast", max_completion_tokens = 64, messages = new[] { new { role = "user", content = "Hej" } } },
            tweak: r => r.Headers.TryAddWithoutValidation("ai-model-id", "anthropic/claude-haiku-5.5"));
        Assert.Equal(HttpStatusCode.OK, steered.Status);

        var stream = await Post(c, key, "/openai/v1/chat/completions", new { model = "chat-fast", stream = true, max_completion_tokens = 64, messages = new[] { new { role = "user", content = "Sig hej." } } });
        var text = await stream.Response.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, stream.Status);
        Assert.Contains("\"model\":\"chat-fast\"", text);
        Assert.DoesNotContain("provider_metadata", text);

        var responses = await Post(c, key, "/openai/v1/responses", new { model = "chat-fast", input = "Sig hej.", max_output_tokens = 64, stream = true });
        text = await responses.Response.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, responses.Status);
        Assert.DoesNotContain("gpt-5-mini", text);
        Assert.DoesNotContain("provider_metadata", text);

        var messages = await Post(c, key, "/anthropic/v1/messages", new { model = "chat-fast", max_tokens = 64, messages = new[] { new { role = "user", content = "Sig hej." } } }, xApiKey: true);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        Assert.Equal("chat-fast", messages.Body!["model"]!.GetValue<string>());

        // A free-tier account: the paid-only model is "not served", not a credential problem.
        var paid = await Post(c, key, "/openai/v1/chat/completions", new { model = "claude-paid", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } });
        Assert.True(paid.Status is HttpStatusCode.OK or HttpStatusCode.BadGateway, $"{paid.Status} {paid.Body}");

        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/vercel/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.NotNull(report.Body!["keys"]![0]!["credits"]!["balanceUsd"]);
        Assert.NotEmpty(report.Body["catalogue"]!.AsArray());

        lock (seen)
        {
            Assert.DoesNotContain(seen, s => s.Contains("vck_", StringComparison.Ordinal));
            Assert.DoesNotContain(seen, s => s.Contains(vercelKey[..12], StringComparison.Ordinal));
            Assert.DoesNotContain(seen, s => s.Contains("x-vercel-id", StringComparison.OrdinalIgnoreCase));
        }
    }
}
