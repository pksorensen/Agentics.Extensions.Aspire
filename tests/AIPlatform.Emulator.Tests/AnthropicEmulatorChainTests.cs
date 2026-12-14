using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.AnthropicOrganization.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The whole chain with no Anthropic account: the platform in front of the real Anthropic emulator (the one
/// <c>AddAnthropicOrganization(...).RunAsEmulator()</c> runs), both in-process, in shared and pool key mode. Where
/// <see cref="AnthropicProviderTests"/> checks the provider against a hostile fake, this checks that the provider and
/// the emulator agree: profile made and attributed, key hints matched, a pool key suspended and resumed at the
/// organisation, and the usage and cost report in dollars — with no <c>sk-ant-</c> key in any answer.
/// </summary>
[Collection(nameof(AnthropicCollection))]
public sealed class AnthropicEmulatorChainTests : IAsyncLifetime
{
    private const string Instance = "aip-chain";

    // Generated per run in the emulator's own key shape; no real key has it.
    private readonly string _shared = AnthropicState.NewKey();
    private readonly string _second = AnthropicState.NewKey();
    private readonly string _foreign = AnthropicState.NewKey();
    private readonly string _admin = AnthropicState.NewAdminKey();

    private WebApplication? _anthropic;
    private readonly List<IDisposable> _platforms = [];
    private readonly List<string> _seen = [];
    private readonly List<string> _upstreamHeaders = [];
    private readonly List<string> _upstreamBodies = [];

    /// <summary>Records what the platform sent the emulator, and the header names it answered with.</summary>
    private sealed class UpstreamHeaders(List<string> names, List<string> bodies) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var sent = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (bodies) bodies.Add(request.RequestUri!.PathAndQuery + " " + sent);
            var response = await base.SendAsync(request, ct);
            lock (names) names.AddRange(response.Headers.Select(h => h.Key.ToLowerInvariant()));
            return response;
        }
    }
    private readonly TimeSpan _backoff = AnthropicProvider.ProfileBackoff, _refused = AnthropicProvider.RefusedFor, _young = AnthropicProvider.YoungProfile;

    private AnthropicState Org => _anthropic!.Services.GetRequiredService<AnthropicState>();

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var seed = new AnthropicSeed(
            [new AnthropicKeySeed("aipp-pool-1", _shared), new AnthropicKeySeed("aipp-pool-2", _second), new AnthropicKeySeed("another-product", _foreign)],
            [_admin]);
        builder.Configuration[AnthropicEmulatorExtensions.SeedKey] = JsonSerializer.Serialize(seed);
        builder.Configuration["ANTHROPIC_DATA_DIR"] = "";
        builder.Services.AddAnthropicEmulator(builder.Configuration);
        _anthropic = builder.Build();
        _anthropic.MapAnthropicEmulator();
        await _anthropic.StartAsync(Ct);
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

    private static string Seed(string mode, string attribution = "on", string plane = "full") => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["global"] },
          "upstreams": [
            { "id": "anthropic", "kind": "openai-compatible", "baseUrl": "http://anthropic-emulator.test/v1", "anthropicBaseUrl": "http://anthropic-emulator.test",
              "apiKeyVariable": "ANTHROPIC_KEY", "dataPlane": "{{plane}}",
              "native": { "kind": "anthropic", "keys": "mirrored", "adminUrl": "http://anthropic-emulator.test/v1/organizations", "adminKeyVariable": "ANTHROPIC_ADMIN_KEY",
                "poolKeyVariables": [{{(mode == "pool" ? "\"ANTHROPIC_KEY_2\"" : "")}}],
                "settings": { "upstreamKeys": "{{mode}}", "attribution": "{{attribution}}", "accessType": "application", "instance": "{{Instance}}" } } }
          ],
          "models": [
            { "id": "chat-fast", "family": "claude-haiku", "protocols": ["anthropic.messages", "openai.chat"], "geography": ["global"], "upstream": "anthropic", "deployment": "claude-haiku-5-5" },
            { "id": "chat-us", "family": "claude-haiku", "protocols": ["anthropic.messages"], "geography": ["US"], "upstream": "anthropic", "deployment": "claude-haiku-5-5" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    private HttpClient Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("ANTHROPIC_KEY", _shared);
            b.UseSetting("ANTHROPIC_KEY_2", _second);
            b.UseSetting("ANTHROPIC_ADMIN_KEY", _admin);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() =>
                new UpstreamHeaders(_upstreamHeaders, _upstreamBodies) { InnerHandler = _anthropic!.GetTestServer().CreateHandler() }));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        return factory.CreateDefaultClient(new Recorder(_seen));
    }

    private static readonly object Roles = new { roles = new object[] { new { name = "chat-fast" } }, dataBoundary = new[] { "global" } };

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Messages(HttpClient c, string key) =>
        SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "chat-fast", max_tokens = 64, messages = new[] { new { role = "user", content = "Hallo" } } },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });

    private string KeyId(string secret) => Org.Keys.Single(k => k.Secret == secret).Id;

    private void AssertNoKeyLeaked()
    {
        lock (_seen)
            foreach (var text in _seen)
            {
                Assert.DoesNotContain(AnthropicState.KeyPrefix, text);
                Assert.DoesNotContain(AnthropicState.AdminKeyPrefix, text);
            }
    }

    [Fact]
    public async Task Shared_mode_with_attribution_serves_through_the_emulator_and_reports_usage_per_key_and_profile_in_dollars()
    {
        var c = Platform(Seed("shared"));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "an", "app", Roles);

        var answer = await Messages(c, key);
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.Equal("You said: Hallo", answer.Body!["content"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("chat-fast", answer.Body!["model"]!.GetValue<string>());

        // The platform made one profile at the emulator with its inference key, and attributed the request to it.
        var profile = Assert.Single(Org.Profiles);
        Assert.Equal("application", profile.AccessType);
        Assert.StartsWith("aipreg_", (string?)profile.ExternalUserDetails["reference_id"]);
        Assert.Equal(Instance, (string?)profile.Metadata["aip-platform"]);
        var served = Assert.Single(Org.Ledger);
        Assert.Equal(KeyId(_shared), served.ApiKeyId);
        Assert.Equal(profile.Id, served.UserProfileId);
        Assert.Equal("claude-haiku-5-5", served.Model);

        // The second request reuses the profile.
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key)).Status);
        Assert.Single(Org.Profiles);
        Assert.All(Org.Ledger, r => Assert.Equal(profile.Id, r.UserProfileId));

        // The report runs from the start of the month to the last full hour (real time): put usage inside it,
        // as the reporting lag would have by then. 1M input + 0.1M output on Haiku 5.5 = $0.10 + $0.05.
        var now = DateTimeOffset.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var inWindow = monthStart.AddMinutes(1) < new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        var keyRecord = Org.Keys.Single(k => k.Secret == _shared);
        Org.Record(keyRecord, Org.Model("claude-haiku-5-5")!, profile.Id, 1_000_000, 100_000, at: monthStart.AddMinutes(1));

        var admin = await TokenAsync(c, Anders, "ai.admin");
        var report = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/native-usage", admin);
        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.NotNull(report.Body!["dataRefreshedAt"]);
        Assert.NotEmpty(report.Body["organisationRateLimits"]!.AsArray());
        if (inWindow)   // false only in the first hour of a month, when the window is empty
        {
            var byKey = Assert.Single(report.Body["usageByKey"]!.AsArray())!;
            Assert.Equal(KeyId(_shared), byKey["apiKeyId"]!.GetValue<string>());
            // At least: the live requests fall inside the window too when the hour turns between them and the report.
            Assert.True(byKey["requests"]!.GetValue<long>() >= 1);
            var cost = decimal.Parse(byKey["costUsd"]!.GetValue<string>(), CultureInfo.InvariantCulture);
            Assert.InRange(cost, 0.15m, 0.16m);
            var byRegistration = Assert.Single(report.Body["usageByRegistration"]!.AsArray())!;
            Assert.Equal("an/app/dev", byRegistration["registration"]!.GetValue<string>());
        }
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task The_compatibility_endpoints_openai_named_rate_limits_and_request_id_stop_at_the_platform()
    {
        var c = Platform(Seed("shared"));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "an", "app", Roles);

        var chat = await SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null,
            new { model = "chat-fast", max_tokens = 16, messages = new[] { new { role = "user", content = "Hallo" } } },
            r => r.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key));
        Assert.True(chat.Status == HttpStatusCode.OK, $"chat: {chat.Status} {chat.Body}");
        Assert.Equal("chat-fast", chat.Body!["model"]!.GetValue<string>());
        Assert.Single(Org.Ledger);

        // The emulator sent them, as the real compatibility endpoint does ...
        lock (_upstreamHeaders)
        {
            Assert.Contains("x-request-id", _upstreamHeaders);
            Assert.Equal(6, _upstreamHeaders.Distinct().Count(h => h.StartsWith("x-ratelimit-", StringComparison.Ordinal)));
        }
        // ... and none of them reaches the caller.
        var names = chat.Response.Headers.Concat(chat.Response.Content.Headers).Select(h => h.Key.ToLowerInvariant()).ToList();
        Assert.DoesNotContain(names, h => h.StartsWith("x-ratelimit-", StringComparison.Ordinal));
        Assert.DoesNotContain("x-request-id", names);
        Assert.DoesNotContain(names, h => h.StartsWith("anthropic-ratelimit-", StringComparison.Ordinal));
        AssertNoKeyLeaked();
    }

    /// <summary>The emulator, like the live API, uses a body <c>user_profile_id</c> when no header is present: a
    /// caller who sent one would choose whose profile the usage lands on. The platform removes it on either plane.</summary>
    [Theory]
    [InlineData("off", "full")]
    [InlineData("on", "full")]
    [InlineData("off", "passthrough")]
    [InlineData("on", "passthrough")]
    public async Task A_callers_body_user_profile_id_never_reaches_the_emulator_and_attributes_nothing(string attribution, string plane)
    {
        var victim = Org.CreateProfile("application", "someone else", new JsonObject(), new JsonObject());
        var c = Platform(Seed("shared", attribution, plane));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "an", "app", Roles);

        var spoof = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new JsonObject
            {
                ["model"] = "chat-fast", ["max_tokens"] = 64, ["user_profile_id"] = victim.Id,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hallo" }),
            },
            r => { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); });
        // Removed (spec §9.10 rule 3), so the request goes on attributed only as the platform attributes it.
        Assert.Equal(HttpStatusCode.OK, spoof.Status);
        Assert.DoesNotContain(victim.Id, spoof.Body!.ToJsonString());

        // An honest request still works, and the ledger never names the caller's choice.
        Assert.Equal(HttpStatusCode.OK, (await Messages(c, key)).Status);
        Assert.DoesNotContain(Org.Ledger, r => r.UserProfileId == victim.Id);
        lock (_upstreamBodies) Assert.DoesNotContain(_upstreamBodies, b => b.Contains(victim.Id, StringComparison.Ordinal));
        if (attribution == "on") Assert.All(Org.Ledger, r => Assert.NotNull(r.UserProfileId));
        else Assert.All(Org.Ledger, r => Assert.Null(r.UserProfileId));
        AssertNoKeyLeaked();
    }

    /// <summary>A model declared US carries <c>inference_geo: "us"</c> to the emulator, which (like the API) takes it
    /// on Messages and refuses it on count_tokens; the platform adds it to the one and not the other, on both planes.</summary>
    [Theory]
    [InlineData("full")]
    [InlineData("passthrough")]
    public async Task A_us_model_reaches_the_emulator_pinned_to_us_and_count_tokens_without_it(string plane)
    {
        var c = Platform(Seed("shared", "on", plane));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "us", "app", new { roles = new object[] { new { name = "chat-us" } }, dataBoundary = new[] { "global" } });
        void Headers(HttpRequestMessage r) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
        var messages = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "chat-us", max_tokens = 64, messages = new[] { new { role = "user", content = "Hallo" } } }, Headers);
        Assert.Equal(HttpStatusCode.OK, messages.Status);
        lock (_upstreamBodies)
        {
            var sent = _upstreamBodies.Last(b => b.StartsWith("/v1/messages ", StringComparison.Ordinal));
            Assert.Equal("us", JsonNode.Parse(sent[(sent.IndexOf(' ') + 1)..])!["inference_geo"]!.GetValue<string>());
        }
        var count = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages/count_tokens", null,
            new { model = "chat-us", messages = new[] { new { role = "user", content = "Hallo" } } }, Headers);
        Assert.Equal(HttpStatusCode.OK, count.Status);
        var fast = await SendAsync(c, HttpMethod.Post, "/anthropic/v1/messages", null,
            new { model = "chat-us", max_tokens = 64, speed = "fast", messages = new[] { new { role = "user", content = "Hallo" } } }, Headers);
        Assert.Equal(HttpStatusCode.BadRequest, fast.Status);
        Assert.StartsWith("field_not_allowed: speed:", fast.Body!["error"]!["message"]!.GetValue<string>());
        AssertNoKeyLeaked();
    }

    [Fact]
    public async Task Pool_mode_spreads_over_both_keys_and_a_suspended_key_is_inactive_at_the_organisation_until_resumed()
    {
        var c = Platform(Seed("pool"));
        var token = await TokenAsync(c, Mikkel);
        var (_, key, _) = await RegisterAsync(c, token, "an", "app", Roles);
        for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.OK, (await Messages(c, key)).Status);
        Assert.Equal(new HashSet<string> { KeyId(_shared), KeyId(_second) }, Org.Ledger.Select(r => r.ApiKeyId).ToHashSet());
        Assert.DoesNotContain(Org.Ledger, r => r.ApiKeyId == KeyId(_foreign));

        // The platform found its keys among the organisation's by their hints, and only those.
        var admin = await TokenAsync(c, Anders, "ai.admin");
        var list = await SendAsync(c, HttpMethod.Get, "/api/v1/admin/upstreams/anthropic/keys", admin);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        var keys = list.Body!["keys"]!.AsArray().ToDictionary(k => k!["member"]!.GetValue<string>(), k => k!);
        Assert.Equal(KeyId(_shared), keys["key-1"]["apiKeyId"]!.GetValue<string>());
        Assert.Equal(KeyId(_second), keys["key-2"]["apiKeyId"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/suspend", admin)).Status);
        Assert.Equal("inactive", Org.Keys.Single(k => k.Secret == _shared).Status);
        var before = Org.Ledger.Count;
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await Messages(c, key)).Status);
        Assert.All(Org.Ledger.Skip(before), r => Assert.Equal(KeyId(_second), r.ApiKeyId));

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/admin/upstreams/anthropic/keys/key-1/resume", admin)).Status);
        Assert.Equal("active", Org.Keys.Single(k => k.Secret == _shared).Status);
        Assert.Equal("active", Org.Keys.Single(k => k.Secret == _foreign).Status);
        AssertNoKeyLeaked();
    }

    private sealed class Recorder(List<string> seen) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            await response.Content.LoadIntoBufferAsync(ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            var headers = string.Join("\n", response.Headers.Concat(response.Content.Headers).Select(h => $"{h.Key}: {string.Join(",", h.Value)}"));
            lock (seen) seen.Add(headers + "\n\n" + text);
            return response;
        }
    }
}
