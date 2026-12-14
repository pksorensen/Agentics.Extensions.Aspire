using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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

    /// <summary>The test server does not abort a request when its client cancels, as Kestrel does when the caller's
    /// connection goes away. This stands in for it: every request's <c>RequestAborted</c> can be fired from the test.</summary>
    private readonly System.Collections.Concurrent.ConcurrentQueue<CancellationTokenSource> _callers = new();

    private sealed class CallerGoesAway(System.Collections.Concurrent.ConcurrentQueue<CancellationTokenSource> callers) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, inner) =>
            {
                using var aborted = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
                callers.Enqueue(aborted);
                context.RequestAborted = aborted.Token;
                await inner(context);
            });
            next(app);
        };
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
            b.ConfigureTestServices(s =>
            {
                s.AddHttpClient("upstream")
                    .ConfigurePrimaryHttpMessageHandler(() => _gateway!.GetTestServer().CreateHandler())
                    .AddHttpMessageHandler(() => new Gate(_gate));
                s.AddSingleton<IStartupFilter>(new CallerGoesAway(_callers));
            });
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

    // ---- overshoot [D9.7-7] ----

    [Fact]
    public async Task Parallel_requests_just_under_a_token_limit_exceed_it_by_at_most_one_reservation()
    {
        const long limit = 150;
        const int parallel = 8;
        var c = Platform(Seed(tokensPerMinute: limit));
        var (token, _, key) = await RegisterAsync(c, "burst");
        var body = Body(20);
        // What a request reserves: an estimate of its input plus its output budget.
        var reservation = Reservation.Of(Encoding.UTF8.GetBytes(body));
        // Admitted while settled + reserved is below the limit: the k-th is admitted while (k-1) reservations < limit.
        var admitted = (int)Math.Ceiling(limit / (double)reservation);
        Assert.InRange(admitted, 2, parallel - 2);   // the test means something only if some are refused

        _gate.Closed = true;
        var calls = Enumerable.Range(0, parallel).Select(_ => Raw(c, key, body)).ToArray();
        // Every call is either held at the gate, in flight, or refused by the platform.
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref _gate.Arrived) + calls.Count(t => t.IsCompleted) < parallel && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.Equal(admitted, Volatile.Read(ref _gate.Arrived));
        // Every admitted request started before this moment (on a starved machine admission can be well after the sends).
        var heldAt = DateTimeOffset.UtcNow;
        var refused = calls.Where(t => t.IsCompleted).Select(t => t.Result).ToList();
        Assert.Equal(parallel - admitted, refused.Count);
        Assert.All(refused, r =>
        {
            Assert.Equal((HttpStatusCode)429, r.Status);
            Assert.Equal("token_limit_exceeded", r.Body!["error"]!["code"]!.GetValue<string>());
            Assert.Equal("tokensPerMinute", r.Response.Headers.GetValues("ai-platform-limit").Single());
            // The window is not full: what holds it are requests in flight, which settle within their answer.
            Assert.Equal(1, r.Response.Headers.RetryAfter!.Delta!.Value.TotalSeconds);
        });

        // §14.2 [D14-1]: a request in flight is not in the ledger yet, so the report is complete only up to its start.
        // completeThrough is in whole seconds, so the requests are held past the next one.
        while (DateTimeOffset.UtcNow < heldAt.AddSeconds(1.2)) await Task.Delay(50, Ct);
        var during = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=burst", token);
        var completeDuring = DateTimeOffset.Parse(during.Body!["completeThrough"]!.GetValue<string>());
        Assert.True(completeDuring <= heldAt, $"{completeDuring:o} is after the requests in flight were all admitted at {heldAt:o}");

        _gate.Open.TrySetResult();
        var served = await Task.WhenAll(calls);
        Assert.Equal(admitted, served.Count(r => r.Status == HttpStatusCode.OK));

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=burst", token);
        var row = Assert.Single(usage.Body!["rows"]!.AsArray())!;
        Assert.Equal(admitted, row["requests"]!.GetValue<long>());
        var consumed = row["inputTokens"]!.GetValue<long>() + row["outputTokens"]!.GetValue<long>();
        Assert.True(consumed <= limit + reservation, $"consumed {consumed} with limit {limit} and reservation {reservation}");
        Assert.Null(row["unmeteredRequests"]);
        var completeAfter = DateTimeOffset.Parse(usage.Body!["completeThrough"]!.GetValue<string>());
        Assert.True(completeAfter > completeDuring, $"{completeAfter:o} after {completeDuring:o}");

        // The reservations were released when the answers settled them: the next request is admitted.
        _gate.Closed = false;
        Assert.Equal(HttpStatusCode.OK, (await Raw(c, key, body)).Status);
    }

    /// <summary>A body the size of Claude Code's first request (172 KB of text, <c>max_tokens</c> 32000).</summary>
    private static string AgentSized()
    {
        var text = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 172_000 / 45));
        return JsonSerializer.Serialize(new { model = "gw-chat", max_tokens = 32000, messages = new[] { new { role = "user", content = text } } });
    }

    [Fact]
    public async Task One_agent_sized_request_in_flight_does_not_refuse_the_next_on_the_default_tier()
    {
        // The experiment tier's 200,000 tokens per minute. Reserving the body's bytes plus max_tokens (204,000 here)
        // made one request in flight hold the whole minute, and every parallel request was 429 with nothing consumed.
        var c = Platform(Seed(tokensPerMinute: 200_000));
        var (_, _, key) = await RegisterAsync(c, "agent");
        var body = AgentSized();
        Assert.InRange(Encoding.UTF8.GetByteCount(body), 170_000, 175_000);
        var reservation = Reservation.Of(Encoding.UTF8.GetBytes(body));
        Assert.InRange(reservation, 100_000, 125_000);

        _gate.Closed = true;
        var first = Raw(c, key, body);
        var second = Raw(c, key, body);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref _gate.Arrived) + (first.IsCompleted ? 1 : 0) + (second.IsCompleted ? 1 : 0) < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.Equal(2, Volatile.Read(ref _gate.Arrived));   // both in flight together
        // A third is still refused: two reservations hold the minute, so the overshoot stays bounded.
        var third = await Raw(c, key, body);
        Assert.Equal((HttpStatusCode)429, third.Status);
        _gate.Open.TrySetResult();
        Assert.All(await Task.WhenAll(first, second), r => Assert.Equal(HttpStatusCode.OK, r.Status));
    }

    // ---- a caller that goes away [D9.7-7, D14-2] ----

    /// <summary>Sends <paramref name="json"/> and goes away once the platform has sent it upstream (it is held at the
    /// gate), before any answer.</summary>
    private async Task Abandon(HttpClient c, string key, string json)
    {
        var arrived = Volatile.Read(ref _gate.Arrived);
        _callers.Clear();
        var call = Raw(c, key, json);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref _gate.Arrived) == arrived && !call.IsCompleted && DateTime.UtcNow < deadline) await Task.Delay(10, Ct);
        Assert.False(call.IsCompleted, "the request was answered before it reached the upstream");
        // The chat request is the last one in: the caller's connection goes away.
        Assert.True(_callers.TryDequeue(out var caller));
        while (_callers.TryDequeue(out var later)) caller = later;
        caller!.Cancel();
        try { await call; } catch (Exception e) when (e is OperationCanceledException or HttpRequestException) { }
    }

    [Fact]
    public async Task A_request_the_caller_abandons_after_it_left_is_counted_and_charged_its_reservation()
    {
        const long limit = 150;
        var c = Platform(Seed(tokensPerMinute: limit));
        var (token, _, key) = await RegisterAsync(c, "abandon");
        var body = Body(20);
        var reservation = Reservation.Of(Encoding.UTF8.GetBytes(body));
        var room = (int)Math.Ceiling(limit / (double)reservation);
        Assert.InRange(room, 2, 6);

        // Every request goes away before the upstream answers: the upstream may bill each, the caller sees nothing.
        _gate.Closed = true;
        for (var i = 0; i < room; i++) await Abandon(c, key, body);

        // Spec §14.2 [D14-2]: each is counted, without tokens it never reported.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JsonNode? row = null;
        while (DateTime.UtcNow < deadline)
        {
            var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=abandon", token);
            row = usage.Body!["rows"]!.AsArray().SingleOrDefault();
            if (row?["requests"]?.GetValue<long>() == room) break;
            await Task.Delay(50, Ct);
        }
        Assert.NotNull(row);
        Assert.Equal(room, row!["requests"]!.GetValue<long>());
        Assert.Equal(room, row["unmeteredRequests"]!.GetValue<long>());

        // Spec §9.7 [D9.7-7]: each was charged its reservation, so the window is full with nothing in flight. Before,
        // only the reservations were released and a caller could consume without limit by never reading the end.
        _gate.Closed = false;
        var hit = await Raw(c, key, body);
        Assert.Equal((HttpStatusCode)429, hit.Status);
        Assert.Equal("tokensPerMinute", hit.Response.Headers.GetValues("ai-platform-limit").Single());
        Assert.True(hit.Response.Headers.RetryAfter!.Delta!.Value.TotalSeconds > 1, "the window, not a request in flight, holds the limit");
    }

    [Fact]
    public async Task A_passthrough_request_the_caller_abandons_is_counted_as_unmetered()
    {
        var c = Platform(Seed("passthrough"));
        var (token, _, key) = await RegisterAsync(c, "pt-abandon");
        _gate.Closed = true;
        await Abandon(c, key, Body(16));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        JsonNode? row = null;
        while (DateTime.UtcNow < deadline && row is null)
        {
            var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=pt-abandon", token);
            row = usage.Body!["rows"]!.AsArray().SingleOrDefault();
            if (row is null) await Task.Delay(50, Ct);
        }
        Assert.NotNull(row);
        Assert.Equal(1, row!["requests"]!.GetValue<long>());
        Assert.Equal(1, row["unmeteredRequests"]!.GetValue<long>());
    }

    // ---- passthrough: late tokens are not a limit [D9.7-7, §8.7 rule 6] ----

    [Fact]
    public async Task On_the_passthrough_plane_token_limits_no_component_counts_are_left_out_with_limits_unsupported()
    {
        var full = Platform(Seed("full"));
        var (_, fullGrant, _) = await RegisterAsync(full, "pt-full", new { tokensPerMinute = 500 });
        Assert.Equal(500, fullGrant["limits"]!["tokensPerMinute"]!.GetValue<long>());
        Assert.Equal(5_000_000, fullGrant["limits"]!["tokensPerMonth"]!.GetValue<long>());
        Assert.Empty(Codes(fullGrant));

        // Nothing in front of the upstream counts: the platform learns tokens late or never, so neither token limit
        // is granted. Requests are counted at admission, so requestsPerMinute is.
        var bare = Platform(Seed("passthrough"));
        var (_, bareGrant, bareKey) = await RegisterAsync(bare, "pt-bare", new { tokensPerMinute = 500, requestsPerMinute = 1 });
        var limits = bareGrant["limits"]!.AsObject();
        Assert.False(limits.ContainsKey("tokensPerMinute"));
        Assert.False(limits.ContainsKey("tokensPerMonth"));
        Assert.Equal(1, limits["requestsPerMinute"]!.GetValue<long>());
        Assert.Equal(["limits.unsupported", "limits.unsupported"], Codes(bareGrant));
        Assert.Equal(HttpStatusCode.OK, (await Raw(bare, bareKey, Body(16))).Status);
        var rpm = await Raw(bare, bareKey, Body(16));
        Assert.Equal((HttpStatusCode)429, rpm.Status);
        Assert.Equal("requestsPerMinute", rpm.Response.Headers.GetValues("ai-platform-limit").Single());

        // A gateway the operator runs counts tokensPerMinute on the key at the request; nothing counts the month.
        var gateway = Platform(Seed("passthrough", FakeGatewayNative));
        var (_, gwGrant, _) = await RegisterAsync(gateway, "pt-gw", new { tokensPerMinute = 500 });
        Assert.Equal(500, gwGrant["limits"]!["tokensPerMinute"]!.GetValue<long>());
        Assert.False(gwGrant["limits"]!.AsObject().ContainsKey("tokensPerMonth"));
        var reason = Assert.Single(gwGrant["reasons"]!.AsArray())!;
        Assert.Equal("limits.unsupported", reason["code"]!.GetValue<string>());
        Assert.Contains("tokensPerMonth", reason["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_token_limit_left_out_of_a_passthrough_grant_never_refuses_a_request()
    {
        // The tier's tokensPerMinute is far below what eight parallel reservations add up to; the grant does not
        // carry it, so no reservation may turn into a 429 naming it.
        var c = Platform(Seed("passthrough", tokensPerMinute: 300));
        var (_, grant, key) = await RegisterAsync(c, "pt-burst");
        Assert.False(grant["limits"]!.AsObject().ContainsKey("tokensPerMinute"));
        _gate.Closed = true;
        var calls = Enumerable.Range(0, 8).Select(_ => Raw(c, key, Body(200))).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (Volatile.Read(ref _gate.Arrived) + calls.Count(t => t.IsCompleted) < 8 && DateTime.UtcNow < deadline)
            await Task.Delay(20, Ct);
        Assert.Equal(8, Volatile.Read(ref _gate.Arrived));
        _gate.Open.TrySetResult();
        Assert.All(await Task.WhenAll(calls), r => Assert.Equal(HttpStatusCode.OK, r.Status));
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
