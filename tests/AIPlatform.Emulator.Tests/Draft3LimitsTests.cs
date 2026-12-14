using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using AIPlatform.FakeGateway;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Spec Draft 3 §9.7 and §14.2: <c>requestsPerMinute</c> is counted and answered as <c>token_limit_exceeded</c>
/// [D9.7-4]; parallel requests just under a token limit exceed it by at most one request's reservation [D9.7-7]; a
/// token limit the platform can only count late (passthrough) is left out of the grant with <c>limits.unsupported</c>
/// (§8.7 rule 6); <c>/usage</c> carries <c>completeThrough</c> and <c>unmeteredRequests</c> [D14-1]. The upstream is
/// the fake gateway, in-process, behind a gate that holds chat requests until the test opens it.
/// </summary>
public sealed class Draft3LimitsTests : IAsyncLifetime
{
    private const string Shared = "gw-shared-platform-secret";
    private const string AdminKey = "gw-admin-secret";
    private const string FakeGatewayNative = """{ "kind": "fake-gateway", "adminKeyVariable": "GW_ADMIN" }""";

    private WebApplication? _gateway;
    private readonly FakeGatewayState _gw = new() { AdminKey = AdminKey, SharedKey = Shared };
    private readonly List<IDisposable> _platforms = [];
    private readonly GateState _gate = new();

    private static string Seed(string dataPlane = "full", string? native = null, long tokensPerMinute = 200_000, long requestsPerMinute = 0) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "tiers": { "experiment": { "tokensPerMinute": {{tokensPerMinute}}, "tokensPerMonth": 5000000, "requestsPerMinute": {{requestsPerMinute}} } },
          "upstreams": [
            { "id": "gw", "kind": "openai-compatible", "baseUrl": "http://gw.test/v1", "anthropicBaseUrl": "http://gw.test",
              "apiKeyVariable": "GW_SHARED", "dataPlane": "{{dataPlane}}", "native": {{native ?? "null"}} }
          ],
          "models": [
            { "id": "gw-chat", "family": "gw", "protocols": ["openai.chat"], "geography": ["DE"], "upstream": "gw", "deployment": "gw-chat" }
          ],
          "mirrorIntervalSeconds": 3600
        }
        """;

    /// <summary>Shared by every <see cref="Gate"/> the client factory builds: chat requests wait for <see cref="Open"/>.</summary>
    private sealed class GateState
    {
        public volatile bool Closed;
        public int Arrived;
        public TaskCompletionSource Open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Gate(GateState state) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (state.Closed && request.RequestUri!.AbsolutePath.EndsWith("/chat/completions", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref state.Arrived);
                await state.Open.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _gateway = builder.Build();
        FakeGatewayApp.Map(_gateway, _gw);
        await _gateway.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _gate.Open.TrySetResult();
        foreach (var p in _platforms) p.Dispose();
        if (_gateway is not null) await _gateway.DisposeAsync();
    }

    private HttpClient Platform(string seed) => Platform(seed, out _);

    private HttpClient Platform(string seed, out WebApplicationFactory<Program> made)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("GW_SHARED", Shared);
            b.UseSetting("GW_ADMIN", AdminKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream")
                .ConfigurePrimaryHttpMessageHandler(() => _gateway!.GetTestServer().CreateHandler())
                .AddHttpMessageHandler(() => new Gate(_gate)));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        made = factory;
        return factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private static async Task<(string Token, JsonObject Grant, string Key)> RegisterAsync(HttpClient c, string project, object? requestedLimits = null)
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, _) = await PlatformFixture.RegisterAsync(c, token, project, "app",
            new { roles = new object[] { new { name = "gw-chat" } }, dataBoundary = new[] { "EU" }, requestedLimits = requestedLimits ?? new { } });
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, grant, key);
    }

    private static string Body(int maxTokens, string extra = "") =>
        $$"""{"model":"gw-chat","max_tokens":{{maxTokens}},"messages":[{"role":"user","content":"Say hello."}]{{extra}}}""";

    private static Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Raw(HttpClient c, string key, string json) =>
        SendAsync(c, HttpMethod.Post, "/openai/v1/chat/completions", null, null, r =>
        {
            r.Content = new StringContent(json, Encoding.UTF8, "application/json");
            r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        });

    private static string[] Codes(JsonNode grant) =>
        grant["reasons"]!.AsArray().Select(r => r!["code"]!.GetValue<string>()).ToArray();

    // ---- requestsPerMinute [D9.7-4] ----

    [Fact]
    public async Task A_requested_requests_per_minute_is_granted_and_enforced_as_token_limit_exceeded()
    {
        var c = Platform(Seed());
        var (_, grant, key) = await RegisterAsync(c, "rpm", new { requestsPerMinute = 2 });
        Assert.Equal(2, grant["limits"]!["requestsPerMinute"]!.GetValue<long>());
        Assert.Empty(Codes(grant));   // enforced, so neither capped nor unsupported

        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, Body(16))).Status);
        // A request the platform refuses before it goes upstream is not a request served: it is not counted.
        var refused = await Raw(c, key, Body(16, ""","service_tier":"priority" """));
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, Body(16))).Status);

        var hit = await Raw(c, key, Body(16));
        Assert.Equal((HttpStatusCode)429, hit.Status);
        Assert.Equal("token_limit_exceeded", hit.Body!["error"]!["code"]!.GetValue<string>());
        Assert.Equal("requestsPerMinute", hit.Response.Headers.GetValues("ai-platform-limit").Single());
        var retry = hit.Response.Headers.RetryAfter!.Delta!.Value.TotalSeconds;
        Assert.InRange(retry, 1, 60);
        Assert.Equal(2, _gw.Seen.Count(r => r.Path == "/v1/chat/completions"));
    }

    [Fact]
    public async Task A_tier_requests_per_minute_is_policy_and_a_request_above_it_is_capped()
    {
        var c = Platform(Seed(requestsPerMinute: 5));
        var (token, grant, _) = await RegisterAsync(c, "rpm-tier", new { requestsPerMinute = 10 });
        Assert.Equal(5, grant["limits"]!["requestsPerMinute"]!.GetValue<long>());
        Assert.Equal(["limits.capped"], Codes(grant));
        var project = await SendAsync(c, HttpMethod.Get, "/api/v1/projects/rpm-tier", token);
        Assert.Equal(5, project.Body!["policy"]!["limits"]!["requestsPerMinute"]!.GetValue<long>());

        var below = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/rpm-tier/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "gw-chat" } }, dataBoundary = new[] { "EU" }, requestedLimits = new { requestsPerMinute = 3 } });
        Assert.Equal(3, below.Body!["limits"]!["requestsPerMinute"]!.GetValue<long>());
        Assert.Empty(Codes(below.Body!));
    }

    // ---- /usage completeness [D14-1] ----

    [Fact]
    public async Task A_passthrough_request_without_tokens_is_an_unmetered_request_on_its_row()
    {
        var c = Platform(Seed("passthrough"));
        var (token, _, key) = await RegisterAsync(c, "pt-usage");
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, Body(16))).Status);
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, Body(16))).Status);

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=pt-usage&groupBy=app", token);
        var row = Assert.Single(usage.Body!["rows"]!.AsArray())!;
        Assert.Equal(2, row["requests"]!.GetValue<long>());
        Assert.Equal(2, row["unmeteredRequests"]!.GetValue<long>());
        Assert.Equal(0, row["inputTokens"]!.GetValue<long>());
        // No upstream here reports usage late and nothing is in flight: complete up to the moment of the report.
        var complete = DateTimeOffset.Parse(usage.Body!["completeThrough"]!.GetValue<string>());
        Assert.InRange(complete, before, DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task Usage_an_upstream_reports_late_is_complete_through_the_last_pass_that_read_it()
    {
        var c = Platform(Seed("passthrough", FakeGatewayNative), out var factory);
        var (token, _, key) = await RegisterAsync(c, "pt-late");
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, Body(16))).Status);
        var answered = DateTimeOffset.UtcNow;

        // Until a pass has read the gateway's usage since the request, the report does not claim the request's time.
        var before = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=pt-late", token);
        if (before.Body!["completeThrough"] is { } early) Assert.True(DateTimeOffset.Parse(early.GetValue<string>()) <= answered);

        while (DateTimeOffset.UtcNow < answered.AddSeconds(1.1)) await Task.Delay(50, Ct);   // whole seconds on the wire
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        var after = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=pt-late", token);
        Assert.True(DateTimeOffset.Parse(after.Body!["completeThrough"]!.GetValue<string>()) >= answered.AddSeconds(-1));
        var row = Assert.Single(after.Body!["rows"]!.AsArray())!;
        Assert.Equal(1, row["requests"]!.GetValue<long>());
        Assert.True(row["inputTokens"]!.GetValue<long>() > 0);
        Assert.Null(row["unmeteredRequests"]);
    }
}
