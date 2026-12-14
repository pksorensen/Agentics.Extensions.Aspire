using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using AIPlatform.Emulator.Native;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// Spec Draft 3 §9.7, §9.8 and §9.11: an upstream's refusal is answered by what it means, each case with its
/// protocol code (null is not a code [D9.8-1]): <c>429 upstream_rate_limited</c> for throttling [D9.7-5],
/// <c>503 upstream_budget_exhausted</c> for the operator's credit or budget [D9.7-6], <c>502 upstream_unavailable</c>
/// for a refused platform credential or an unreachable service [D9.8-12] and <c>502 model_unavailable</c> [D9.8-13].
/// (<c>credential_not_ready</c> is tested with the Vercel emulator, whose keys carry a <c>readyAt</c>.) The upstream here is a stub in the place
/// of a Foundry emulator, so every status can be provoked.
/// </summary>
public sealed class UpstreamRefusalTests : IDisposable
{
    private readonly List<IDisposable> _platforms = [];
    private readonly Stub _stub = new();

    public void Dispose()
    {
        foreach (var p in _platforms) p.Dispose();
    }

    /// <summary>A Foundry emulator that takes every mirrored key and answers inference as told.</summary>
    private sealed class Stub : HttpMessageHandler
    {
        public int Status { get; set; } = 200;
        public string Body { get; set; } = "";
        public string? RetryAfter { get; set; }
        public bool Unreachable { get; set; }
        public int Inference;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.StartsWith("/_emulator/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}", Encoding.UTF8, "application/json") });
            Interlocked.Increment(ref Inference);
            if (Unreachable) throw new HttpRequestException("connection refused");
            var body = Status == 200
                ? """{"id":"chatcmpl-1","object":"chat.completion","created":1,"model":"gpt-5.1","choices":[{"index":0,"message":{"role":"assistant","content":"Hej"},"finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":1,"total_tokens":4}}"""
                : Body;
            var response = new HttpResponseMessage((HttpStatusCode)Status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (RetryAfter is not null) response.Headers.TryAddWithoutValidation("Retry-After", RetryAfter);
            return Task.FromResult(response);
        }
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed());
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _stub));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private async Task<(WebApplicationFactory<Program> Factory, HttpClient Client, string Key, string Id)> RegisteredAsync()
    {
        var (factory, c) = Platform();
        var (_, key, id) = await RegisterAsync(c, await TokenAsync(c, Mikkel), "refusals", "app");
        return (factory, c, key, id);
    }

    private static string? Code(JsonNode? body) => body?["error"]?["code"]?.GetValue<string>();
    private static string? Type(JsonNode? body) => body?["error"]?["type"]?.GetValue<string>();
    private static string? Header(HttpResponseMessage r, string name) =>
        r.Headers.TryGetValues(name, out var v) || r.Content.Headers.TryGetValues(name, out v) ? v.Single() : null;

    private static string E(string code, string message, string type = "invalid_request_error") =>
        new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = null, ["code"] = code } }.ToJsonString();

    // ---- what an unclassified refusal means (§9.7, §9.11) ----

    public static TheoryData<int, string, string?> Meanings => new()
    {
        // The operator's account: 402 always; 429/403/422 when they name a quota, a spend limit, a budget or credit.
        { 402, E("quota_for_entity_exceeded", "API key budget exceeded."), "budget" },
        { 402, "", "budget" },
        { 429, E("insufficient_quota", "You exceeded your current quota, please check your plan and billing details.", "insufficient_quota"), "budget" },
        { 429, E("credit_balance_exhausted", "Your credit balance is too low."), "budget" },
        { 429, E("organization_spend_limit_exceeded", "Spend limit reached."), "budget" },
        { 403, E("quota_exceeded", "Out of call volume quota. Quota will be replenished in 00:00:05."), "budget" },
        { 422, E("budget_exceeded", "Budget has been exceeded! Current cost: 5.01, Max budget: 5.0"), "budget" },
        // Throttling: any other 429, also one that links to a quota page.
        { 429, E("rate_limit_exceeded", "Rate limit reached for gpt-5-mini on tokens per min (TPM)."), "rate" },
        { 429, E("429", "Requests have exceeded token rate limit of your current pricing tier. Please go here: https://aka.ms/oai/quotaincrease if you would like to further increase the default rate limit."), "rate" },
        { 429, "<html>too many</html>", "rate" },
        // Not this table's: the platform's credential (403), a request the caller got wrong (422), a failure (500).
        { 403, E("PermissionDenied", "Access denied due to invalid subscription key."), null },
        { 422, E("unprocessable_entity", "messages: field required"), null },
        { 500, E("server_error", "boom"), null },
        // A model the upstream does not serve, in the OpenAI convention (§9.11, D9.8-13); any other 404 is not this table's.
        { 404, E("model_not_found", "The model `retired-model` does not exist or you do not have access to it."), "model" },
        { 404, E("unknown_url", "Unknown request URL: GET /v1/files."), null },
    };

    [Theory]
    [MemberData(nameof(Meanings))]
    public void An_unclassified_refusal_is_read_by_its_meaning_not_its_status(int status, string body, string? meaning)
    {
        var refusal = UpstreamExchange.ByMeaning(status, Encoding.UTF8.GetBytes(body));
        switch (meaning)
        {
            case "budget":
                Assert.Equal(UpstreamRefusalKind.CostCap, refusal!.Kind);
                Assert.True(refusal.AccountWide);   // no registration's limit
                break;
            case "rate":
                Assert.Equal(UpstreamRefusalKind.RateLimit, refusal!.Kind);
                break;
            case "model":
                Assert.Equal(UpstreamRefusalKind.ModelNotServed, refusal!.Kind);
                break;
            default:
                Assert.Null(refusal);
                break;
        }
    }

    [Theory]
    [InlineData("Invalid value (request req_fixtureplanted0001, organization org-fixtureplanted0001).", "Invalid value (request [redacted], organization [redacted]).")]
    [InlineData("Project proj_abc123def456 has no access.", "Project [redacted] has no access.")]
    [InlineData("request_validation_error: an org-specific setting is wrong", null)]
    [InlineData("req_validation_error in organization_settings", null)]
    public void Common_upstream_identifier_shapes_leave_a_relayed_error_body_and_words_stay(string body, string? expected)
    {
        var scrubbed = Encoding.UTF8.GetString(UpstreamExchange.ScrubIds(Encoding.UTF8.GetBytes(body)));
        Assert.Equal(expected ?? body, scrubbed);
    }

    // ---- on the wire ----

    [Fact]
    public async Task Throttling_is_429_upstream_rate_limited_with_the_upstreams_wait_and_no_limit_named()
    {
        var (_, c, key, _) = await RegisteredAsync();
        (_stub.Status, _stub.Body, _stub.RetryAfter) = (429, E("too_many_requests", "Simulated rate limit"), "7");
        var r = await ChatAsync(c, key, "chat");
        Assert.Equal((HttpStatusCode)429, r.Status);
        Assert.Equal(("upstream_rate_limited", "rate_limit_error"), (Code(r.Body), Type(r.Body)));
        Assert.Equal("7", Header(r.Response, "Retry-After"));
        Assert.Null(Header(r.Response, "ai-platform-limit"));   // never token_limit_exceeded (D9.7-5)
    }

    [Fact]
    public async Task The_operators_budget_is_503_upstream_budget_exhausted_with_retry_after_and_no_limit_named()
    {
        var (_, c, key, _) = await RegisteredAsync();
        (_stub.Status, _stub.Body) = (402, E("billing", "No credit left on the account acct_9f8e7d."));
        var r = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.Status);
        Assert.Equal(("upstream_budget_exhausted", "server_error"), (Code(r.Body), Type(r.Body)));
        Assert.NotNull(Header(r.Response, "Retry-After"));
        Assert.Null(Header(r.Response, "ai-platform-limit"));
        Assert.DoesNotContain("acct_9f8e7d", r.Body!.ToJsonString());   // the upstream's words are not relayed

        // A 429 that names the quota means the same, whatever its status says (§9.7: by meaning).
        (_stub.Status, _stub.Body) = (429, E("insufficient_quota", "You exceeded your current quota.", "insufficient_quota"));
        var quota = await ChatAsync(c, key, "chat");
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "upstream_budget_exhausted"), (quota.Status, Code(quota.Body)));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task A_refused_platform_credential_is_502_upstream_unavailable_never_invalid_credential(int status)
    {
        var (_, c, key, _) = await RegisteredAsync();
        (_stub.Status, _stub.Body) = (status, E("invalid_api_key", "Incorrect API key provided: aipu_secret."));
        var r = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.BadGateway, r.Status);
        Assert.Equal(("upstream_unavailable", "server_error"), (Code(r.Body), Type(r.Body)));
        Assert.DoesNotContain("aipu_", r.Body!.ToJsonString());
    }

    [Fact]
    public async Task An_unreachable_service_is_502_upstream_unavailable_and_a_5xx_is_relayed_in_the_native_shape()
    {
        var (_, c, key, _) = await RegisteredAsync();
        _stub.Unreachable = true;
        var down = await ChatAsync(c, key, "chat");
        Assert.Equal((HttpStatusCode.BadGateway, "upstream_unavailable"), (down.Status, Code(down.Body)));

        _stub.Unreachable = false;
        (_stub.Status, _stub.Body) = (500, E("server_error", "The server had an error while processing your request.", "server_error"));
        var failed = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.Status);   // §9.11: the upstream's 5xx may be relayed
        Assert.Equal("server_error", Code(failed.Body));

        // A 4xx about the request body is the caller's, relayed (§9.11, D9.8-7).
        (_stub.Status, _stub.Body) = (400, E("invalid_value", "messages[0].role is invalid"));
        var bad = await ChatAsync(c, key, "chat");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_value"), (bad.Status, Code(bad.Body)));
    }
}
