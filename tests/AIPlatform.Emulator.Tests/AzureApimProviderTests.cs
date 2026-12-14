using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AIPlatform.Emulator.Native;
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
/// The <c>azure-apim</c> native-key provider against a stand-in for Azure Resource Manager (in-process): what it
/// writes to API Management when a credential is minted, its grant changes, its registration is suspended and it
/// is revoked. Nothing here talks to Azure, and nothing here proves how API Management <i>executes</i> the
/// policies: the tests cover the calls and the text of the generated policy.
/// </summary>
public sealed class AzureApimProviderTests : IAsyncLifetime
{
    private const string ArmSecret = "arm-client-secret";
    private const string Service = "/subscriptions/00000000-0000-0000-0000-000000000001/resourceGroups/rg-ai/providers/Microsoft.ApiManagement/service/apim-tangkraft";

    private WebApplication? _azure;
    private readonly FakeAzure _arm = new();
    private readonly List<IDisposable> _platforms = [];

    private static string Seed(string keys = "caller", string auth = "client-secret", bool logs = false) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "upstreams": [
            { "id": "fake", "kind": "fake" },
            { "id": "apim", "kind": "openai-compatible", "baseUrl": "http://azure.test/openai/v1", "anthropicBaseUrl": "http://azure.test/anthropic",
              "apiKeyVariable": "APIM_SHARED", "dataPlane": "passthrough",
              "native": { "kind": "azure-apim", "keys": "{{keys}}", "adminUrl": "http://azure.test", "adminKeyVariable": "ARM_SECRET",
                "settings": { "subscriptionId": "00000000-0000-0000-0000-000000000001", "resourceGroup": "rg-ai", "service": "apim-tangkraft",
                  "auth": "{{auth}}", "tenantId": "tangkraft.test", "clientId": "aip-control-plane", "authority": "http://azure.test/login"
                  {{(logs ? """, "logAnalyticsWorkspace": "ws-1", "logAnalyticsUrl": "http://azure.test/logs" """ : "")}} } } }
          ],
          "models": [
            { "id": "chat-a", "family": "fake", "protocols": ["openai.chat"], "geography": ["SE"], "upstream": "fake", "deployment": "fake-small" },
            { "id": "gpt-5-mini", "family": "gpt", "protocols": ["openai.chat", "openai.responses"], "geography": ["SE"], "upstream": "apim", "deployment": "gpt-5-mini" },
            { "id": "sonnet", "family": "claude", "protocols": ["anthropic.messages"], "geography": ["SE", "DE"], "upstream": "apim", "deployment": "claude-sonnet-eu" }
          ],
          "tierDefaults": { "chat": "gpt-5-mini", "code": "sonnet" }
        }
        """;

    private static readonly object Roles = new
    {
        roles = new object[] { new { name = "chat" }, new { name = "code" }, new { name = "chat-a" } },
        dataBoundary = new[] { "EU" },
        context = new Dictionary<string, string> { ["costCenter"] = "4711" },
    };

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _azure = builder.Build();
        _arm.Map(_azure);
        await _azure.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var p in _platforms) p.Dispose();
        if (_azure is not null) await _azure.DisposeAsync();
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client) Platform(string seed)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", seed);
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("APIM_SHARED", "unused-shared-key");
            b.UseSetting("ARM_SECRET", ArmSecret);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _azure!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => { l.ClearProviders(); if (Environment.GetEnvironmentVariable("AIP_TEST_LOG") is not null) l.AddConsole(); });
        });
        _platforms.Add(factory);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    }

    private static async Task<(string Token, string Key, string CredentialId)> RegisterAsync(HttpClient c, string project = "apim", object? request = null)
    {
        var token = await TokenAsync(c, Mikkel);
        var (grant, key, id) = await PlatformFixture.RegisterAsync(c, token, project, "app", request ?? Roles);
        Assert.Equal("active", grant["status"]!.GetValue<string>());
        return (token, key, id);
    }

    private static JsonObject Registration(XElement policy) =>
        JsonNode.Parse(policy.Element("inbound")!.Elements("set-variable").Single(e => (string)e.Attribute("name")! == "aip-registration").Attribute("value")!.Value)!.AsObject();

    private XElement Policy(string? product = null) => XElement.Parse(_arm.Policies[product ?? AzureApimPolicy.ProductId("apim", "app", "dev")]);

    // ---- the life of a credential ----

    [Fact]
    public async Task The_operators_request_field_rules_and_betas_reach_the_gateway_per_model()
    {
        var seed = Seed()
            .Replace("\"dataPlane\": \"passthrough\",", """
                "dataPlane": "passthrough",
                "requestFields": {
                  "tools[*]{type=web_search_*}": { "action": "allow", "reason": "Tangkraft pays for search", "protocols": ["anthropic.messages"] },
                  "service_tier": { "action": "allow", "values": ["auto", "default", "flex"], "protocols": ["openai.responses"] }
                },
                """)
            .Replace("\"service\": \"apim-tangkraft\",", "\"service\": \"apim-tangkraft\", \"betas\": \"context-1m-2025-08-07, interleaved-thinking-2025-05-14\",");
        Assert.Contains("requestFields", seed);
        Assert.Contains("betas", seed);
        var (_, c) = Platform(seed);
        await RegisterAsync(c);
        var reg = Registration(Policy());
        Assert.Equal(["context-1m-2025-08-07", "interleaved-thinking-2025-05-14"], reg["betas"]!.AsArray().Select(b => b!.GetValue<string>()));
        var models = reg["models"]!.AsObject();
        // Only what differs from the baseline, per protocol of each name the registration may send.
        var code = models["code"]!["fields"]!.AsObject();
        Assert.Equal(["anthropic.messages"], code.Select(p => p.Key));
        Assert.Equal(["tools[*]{type=web_search_*}"], code["anthropic.messages"]!["set"]!.AsArray().Select(r => r!["p"]!.GetValue<string>()));
        Assert.Equal("allow", code["anthropic.messages"]!["set"]![0]!["a"]!.GetValue<string>());
        var chat = models["chat"]!["fields"]!.AsObject();
        Assert.Equal(["openai.responses"], chat.Select(p => p.Key));
        Assert.Equal(["auto", "default", "flex"], chat["openai.responses"]!["set"]![0]!["v"]!.AsArray().Select(v => v!.GetValue<string>()));
        // The interpreter reads the same thing back: an allowed search tool passes, a flex tier passes on Responses only.
        var route = Newtonsoft.Json.Linq.JObject.Parse(Policy().Element("inbound")!.Elements("set-variable").Single().Attribute("value")!.Value)["models"]!;
        string Verdict(string name, string path, string body) => AIPlatform.ApimExpressions.RequestFieldsExpression.Verdict(path, path.StartsWith("/anthropic") ? "anthropic" : "openai", body,
            Policy().Element("inbound")!.Elements("set-variable").Single().Attribute("value")!.Value, route[name]!.ToString(Newtonsoft.Json.Formatting.None), name,
            "", AzureApimPolicy.BaselineJson());
        Assert.DoesNotContain("\"code\"", Verdict("code", "/anthropic/v1/messages", """{"model":"code","messages":[],"tools":[{"type":"web_search_20250305","name":"web_search"}]}"""));
        Assert.Contains("field_not_allowed", Verdict("code", "/anthropic/v1/messages", """{"model":"code","messages":[],"tools":[{"type":"web_fetch_20250910","name":"web_fetch"}]}"""));
        Assert.DoesNotContain("\"code\"", Verdict("chat", "/openai/v1/responses", """{"model":"chat","input":"Hej","service_tier":"flex"}"""));
        Assert.Contains("field_not_allowed", Verdict("chat", "/openai/v1/chat/completions", """{"model":"chat","messages":[],"service_tier":"flex"}"""));
    }

    [Fact]
    public async Task A_minted_credential_is_a_subscription_to_its_registrations_product()
    {
        var (_, c) = Platform(Seed());
        var (_, key, id) = await RegisterAsync(c);

        // The registration: a published product that requires a subscription, reaching the two inference APIs.
        var product = _arm.Products[AzureApimPolicy.ProductId("apim", "app", "dev")];
        Assert.Equal("published", product["state"]!.GetValue<string>());
        Assert.True(product["subscriptionRequired"]!.GetValue<bool>());
        Assert.False(product["approvalRequired"]!.GetValue<bool>());
        Assert.Equal([AzureApimPolicy.ProductId("apim", "app", "dev") + "/aip-anthropic", AzureApimPolicy.ProductId("apim", "app", "dev") + "/aip-openai"], _arm.ProductApis.Keys.Order(StringComparer.Ordinal));

        // The credential: named after the credential id, active, scoped to the product, holding the caller's own key.
        var subscription = Assert.Single(_arm.Subscriptions);
        Assert.Equal(id, subscription.Key);
        Assert.Equal("active", subscription.Value["state"]!.GetValue<string>());
        Assert.Equal("/products/" + AzureApimPolicy.ProductId("apim", "app", "dev"), subscription.Value["scope"]!.GetValue<string>());
        Assert.Equal(key, subscription.Value["primaryKey"]!.GetValue<string>());
        Assert.Equal("dev=" + Mikkel, subscription.Value["displayName"]!.GetValue<string>());

        // The grant: what the product policy tells the gateway. Roles and platform models on this upstream only.
        Assert.Equal("xml", _arm.PolicyFormats[AzureApimPolicy.ProductId("apim", "app", "dev")]);
        var policy = Policy();
        var reg = Registration(policy);
        Assert.Equal(("apim", "app", "dev", ""), (reg["project"]!.GetValue<string>(), reg["app"]!.GetValue<string>(), reg["stage"]!.GetValue<string>(), reg["blocked"]!.GetValue<string>()));
        var models = reg["models"]!.AsObject();
        Assert.Equal(["chat", "code", "gpt-5-mini", "sonnet"], models.Select(m => m.Key).Order(StringComparer.Ordinal));
        Assert.Equal(("claude-sonnet-eu", "sonnet", "SE,DE"), (models["code"]!["d"]!.GetValue<string>(), models["code"]!["p"]!.GetValue<string>(), models["code"]!["g"]!.GetValue<string>()));
        Assert.Equal(["anthropic.messages"], models["sonnet"]!["protocols"]!.AsArray().Select(p => p!.GetValue<string>()));
        Assert.Equal("4711", reg["context"]!["costCenter"]!.GetValue<string>());

        var inbound = policy.Element("inbound")!;
        Assert.Equal(["base", "set-variable", "include-fragment", "set-header", "llm-token-limit"], inbound.Elements().Select(e => e.Name.LocalName).Distinct());
        Assert.Equal(reg["context"]!.AsObject().Select(k => "ai-platform-" + k.Key).Order(StringComparer.Ordinal), inbound.Elements("set-header").Select(h => (string)h.Attribute("name")!));
        Assert.Equal(AzureApimPolicy.GateFragment, (string)inbound.Element("include-fragment")!.Attribute("fragment-id")!);
        Assert.Contains(inbound.Elements("set-header"), h => (string)h.Attribute("name")! == "ai-platform-costCenter");
        var limit = inbound.Element("llm-token-limit")!;
        Assert.Equal(AzureApimPolicy.ProductId("apim", "app", "dev"), (string)limit.Attribute("counter-key")!);
        Assert.True((long)limit.Attribute("tokens-per-minute")! > 0);
        Assert.True((long)limit.Attribute("token-quota")! > 0);
        Assert.Equal("Monthly", (string)limit.Attribute("token-quota-period")!);

        // Every call carried a token from the directory, asked for once and for Resource Manager.
        var token = Assert.Single(_arm.TokenRequests);
        Assert.Equal(("client_credentials", "aip-control-plane", ArmSecret, "https://management.azure.com/.default"),
            (token["grant_type"], token["client_id"], token["client_secret"], token["scope"]));
        Assert.All(_arm.Calls.Where(call => call.Path.StartsWith("/subscriptions/")), call => Assert.Equal("Bearer arm-token-1", call.Authorization));
        Assert.All(_arm.Calls.Where(call => call.Path.StartsWith("/subscriptions/")), call => Assert.Equal("2024-05-01", call.ApiVersion));
    }

    [Fact]
    public async Task A_grant_change_rewrites_the_policy_and_never_sends_a_key_the_platform_does_not_hold()
    {
        var (_, c) = Platform(Seed());
        var (token, key, id) = await RegisterAsync(c);
        _arm.Calls.Clear();

        var put = await SendAsync(c, HttpMethod.Put, "/api/v1/projects/apim/apps/app/stages/dev", token,
            new { roles = new object[] { new { name = "chat" } }, requestedLimits = new { tokensPerMinute = 500, tokensPerMonth = 9000 } });
        Assert.Equal(HttpStatusCode.OK, put.Status);

        var policy = Policy();
        Assert.Equal(["chat", "gpt-5-mini"], Registration(policy)["models"]!.AsObject().Select(m => m.Key).Order(StringComparer.Ordinal));
        var limit = policy.Element("inbound")!.Element("llm-token-limit")!;
        Assert.Equal((500, 9000), ((long)limit.Attribute("tokens-per-minute")!, (long)limit.Attribute("token-quota")!));

        // keys: caller. The platform kept only a hash, so the subscription is patched and its key left alone.
        var write = Assert.Single(_arm.Calls, call => call.Path.EndsWith("/subscriptions/" + id) && call.Method != "GET");
        Assert.Equal("PATCH", write.Method);
        Assert.Equal("*", write.IfMatch);
        Assert.DoesNotContain("primaryKey", write.Body);
        Assert.Equal(key, _arm.Subscriptions[id]["primaryKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_suspended_registration_is_refused_by_its_policy_and_its_subscription_stays_active()
    {
        var (_, c) = Platform(Seed());
        var (token, _, id) = await RegisterAsync(c);
        var admin = await TokenAsync(c, Anders, "ai.develop ai.admin");

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/apim/apps/app/stages/dev/suspend", admin, new { reason = "test" })).Status);
        var reg = Registration(Policy());
        // The gate answers 403 registration_suspended (spec §9.8). A suspended subscription would be a 401.
        Assert.Equal("registration_suspended", reg["blocked"]!.GetValue<string>());
        Assert.Empty(reg["models"]!.AsObject());
        Assert.Equal("active", _arm.Subscriptions[id]["state"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(c, HttpMethod.Post, "/api/v1/projects/apim/apps/app/stages/dev/resume", admin, new { })).Status);
        reg = Registration(Policy());
        Assert.Equal("", reg["blocked"]!.GetValue<string>());
        Assert.NotEmpty(reg["models"]!.AsObject());

        // Revoke: the subscription goes, the product stays for the registration's other keys.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(c, HttpMethod.Delete, $"/api/v1/projects/apim/apps/app/stages/dev/credentials/{id}", token)).Status);
        Assert.Empty(_arm.Subscriptions);
        Assert.Single(_arm.Products);
    }

    [Fact]
    public async Task Two_credentials_of_one_registration_share_one_product_and_one_counter()
    {
        var (_, c) = Platform(Seed());
        var (token, first, firstId) = await RegisterAsync(c);
        var mint = await SendAsync(c, HttpMethod.Post, "/api/v1/projects/apim/apps/app/stages/dev/credentials", token, new { label = "second" });
        Assert.Equal(HttpStatusCode.Created, mint.Status);

        Assert.Single(_arm.Products);
        Assert.Equal(2, _arm.Subscriptions.Count);
        Assert.All(_arm.Subscriptions.Values, s => Assert.Equal("/products/" + AzureApimPolicy.ProductId("apim", "app", "dev"), s["scope"]!.GetValue<string>()));
        Assert.NotEqual(first, mint.Body!["key"]!.GetValue<string>());
        Assert.Equal(mint.Body["key"]!.GetValue<string>(), _arm.Subscriptions[mint.Body["id"]!.GetValue<string>()]["primaryKey"]!.GetValue<string>());
        Assert.Equal(first, _arm.Subscriptions[firstId]["primaryKey"]!.GetValue<string>());
    }

    // ---- in front of the gateway, with keys of the platform's own ----

    [Fact]
    public async Task Mirrored_the_subscription_key_is_derived_and_is_what_the_gateway_is_called_with()
    {
        var (_, c) = Platform(Seed(keys: "mirrored", auth: "token"));
        var (_, key, id) = await RegisterAsync(c);

        var native = _arm.Subscriptions[id]["primaryKey"]!.GetValue<string>();
        Assert.StartsWith("aipu_", native);
        Assert.NotEqual(key, native);
        // auth: token. The configured value is the bearer; no directory is asked.
        Assert.Empty(_arm.TokenRequests);
        Assert.All(_arm.Calls.Where(call => call.Path.StartsWith("/subscriptions/")), call => Assert.Equal("Bearer " + ArmSecret, call.Authorization));

        var chat = await ChatAsync(c, key, "chat");
        Assert.Equal(HttpStatusCode.OK, chat.Status);
        var seen = Assert.Single(_arm.Calls, call => call.Path == "/openai/v1/chat/completions");
        Assert.Equal("Bearer " + native, seen.Authorization);
    }

    // ---- compliance-affecting members: Azure OpenAI stores Responses by default too ----

    [Fact]
    public async Task Through_the_gateway_a_response_is_never_stored_and_premium_or_stored_state_is_refused()
    {
        var (_, c) = Platform(Seed(keys: "mirrored", auth: "token"));
        var (_, key, _) = await RegisterAsync(c);
        Task<(HttpStatusCode Status, JsonNode? Body, HttpResponseMessage Response)> Post(string path, JsonObject body, bool anthropic = false) =>
            SendAsync(c, HttpMethod.Post, path, null, body, r =>
            {
                if (anthropic) { r.Headers.TryAddWithoutValidation("x-api-key", key); r.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01"); }
                else r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            });

        Assert.Equal(HttpStatusCode.OK, (await Post("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej" })).Status);
        var sent = Assert.Single(_arm.Calls, call => call.Path == "/openai/v1/responses");
        Assert.False(JsonNode.Parse(sent.Body)!["store"]!.GetValue<bool>());   // passthrough: inserted as bytes

        foreach (var (path, body, field, anthropic) in new (string, JsonObject, string, bool)[]
        {
            ("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej", ["store"] = true }, "store", false),
            ("/openai/v1/responses", new JsonObject { ["model"] = "chat", ["input"] = "Hej", ["previous_response_id"] = "resp_0" }, "previous_response_id", false),
            ("/openai/v1/chat/completions", new JsonObject { ["model"] = "chat", ["data_sources"] = new JsonArray(new JsonObject { ["type"] = "azure_search" }), ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }) }, "data_sources", false),
            ("/openai/v1/chat/completions", new JsonObject { ["model"] = "chat", ["service_tier"] = "priority", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }) }, "service_tier", false),
            ("/anthropic/v1/messages", new JsonObject { ["model"] = "code", ["max_tokens"] = 16, ["speed"] = "fast", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }) }, "speed", true),
            ("/anthropic/v1/messages", new JsonObject { ["model"] = "code", ["max_tokens"] = 16, ["inference_geo"] = "us", ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Hej" }) }, "inference_geo", true),
        })
        {
            var answer = await Post(path, body, anthropic);
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Contains(field + ":", answer.Body!.ToJsonString());
        }
        Assert.Single(_arm.Calls, call => call.Path is "/openai/v1/responses" or "/openai/v1/chat/completions" || call.Path.StartsWith("/anthropic/"));
    }

    // ---- usage ----

    [Fact]
    public async Task Usage_is_read_from_the_gateways_logs_by_subscription_and_lands_in_the_platforms_ledger()
    {
        var (factory, c) = Platform(Seed(logs: true));
        var (token, _, id) = await RegisterAsync(c);
        Assert.True(factory.Services.GetServices<INativeKeyProvider>().Single(p => p.Kind == "azure-apim").Capabilities.Usage);
        _arm.UsageRows = [["gpt-5-mini", 3, 1200, 340], ["claude-sonnet-eu", 1, 50, 20]];

        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);

        var query = Assert.Single(_arm.Queries);
        Assert.Contains($"ApimSubscriptionId == '{id}'", query);
        Assert.Contains("ApiManagementGatewayLlmLog", query);
        var logs = Assert.Single(_arm.Calls, call => call.Path == "/logs/v1/workspaces/ws-1/query");
        Assert.Equal("Bearer arm-token-2", logs.Authorization);   // a second token, for Log Analytics
        Assert.Equal("https://api.loganalytics.azure.com/.default", _arm.TokenRequests.Last()["scope"]);

        var usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=apim&groupBy=platformModel", token);
        var rows = usage.Body!["rows"]!.AsArray().ToDictionary(r => r!["platformModel"]!.GetValue<string>(), r => (r!["requests"]!.GetValue<long>(), r["inputTokens"]!.GetValue<long>(), r["outputTokens"]!.GetValue<long>()));
        Assert.Equal((3, 1200, 340), rows["gpt-5-mini"]);
        Assert.Equal((1, 50, 20), rows["sonnet"]);

        // Totals are cumulative: a second pass with the same totals adds nothing.
        await factory.Services.GetRequiredService<NativeKeys>().SyncAsync(Ct);
        usage = await SendAsync(c, HttpMethod.Get, "/api/v1/usage?project=apim&groupBy=platformModel", token);
        Assert.Equal(3, usage.Body!["rows"]!.AsArray().Single(r => r!["platformModel"]!.GetValue<string>() == "gpt-5-mini")!["requests"]!.GetValue<long>());
    }

    [Fact]
    public void The_gateways_own_token_limit_refusals_are_the_registrations_limits_and_the_backends_are_not()
    {
        // The product's llm-token-limit mirrors the registration's limits (spec Draft 3 §9.7): a rate over its
        // limit is a 429, a quota a 403 (Microsoft Learn). The backend's answers, relayed by the gateway, carry an
        // `error` object and are left to the platform's reading by meaning.
        var (factory, _) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().Single(p => p.Kind == "azure-apim");
        var apim = factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("apim")!;
        var rate = provider.Classify(apim, 429, """{ "statusCode": 429, "message": "Token limit is exceeded. Try again in 12 seconds." }""");
        Assert.Equal((UpstreamRefusalKind.LimitReached, "tokensPerMinute"), (rate!.Kind, rate.Limit));
        var quota = provider.Classify(apim, 403, """{ "statusCode": 403, "message": "Token quota is exceeded. Try again in 3:00:00:00." }""");
        Assert.Equal((UpstreamRefusalKind.LimitReached, "tokensPerMonth"), (quota!.Kind, quota.Limit));
        Assert.Null(provider.Classify(apim, 429, """{ "error": { "code": "429", "message": "Requests have exceeded the token rate limit of your pricing tier." } }"""));
        Assert.Null(provider.Classify(apim, 403, """{ "statusCode": 403, "message": "Forbidden" }"""));
        // An operator's rate-limit / rate-limit-by-key and quota policies answer in the same shape, but they are not
        // the registration's token limits (Microsoft Learn: "Rate limit is exceeded. Try again in 5 seconds.").
        Assert.Null(provider.Classify(apim, 429, """{ "statusCode": 429, "message": "Rate limit is exceeded. Try again in 5 seconds." }"""));
        Assert.Null(provider.Classify(apim, 403, """{ "statusCode": 403, "message": "Out of call volume quota. Quota will be replenished in 00:00:05." }"""));
        Assert.Null(provider.Classify(apim, 401, """{ "statusCode": 401, "message": "Access denied due to invalid subscription key." }"""));
    }

    [Fact]
    public void Without_a_log_workspace_the_provider_does_not_claim_usage()
    {
        var (factory, _) = Platform(Seed());
        var provider = factory.Services.GetServices<INativeKeyProvider>().Single(p => p.Kind == "azure-apim");
        Assert.False(provider.Capabilities.Usage);
        Assert.False(provider.Capabilities.Suspend);
        Assert.True(provider.Capabilities is { PerCredentialKeys: true, CallerChosenKey: true, ModelScope: true, Limits: true, KeyHeader: null });
    }

    // ---- the provider on its own ----

    private (AzureApimProvider Provider, UpstreamConfig Upstream) Provider(string seed)
    {
        var (factory, _) = Platform(seed);
        var config = factory.Services.GetRequiredService<EmulatorConfig>();
        return ((AzureApimProvider)factory.Services.GetServices<INativeKeyProvider>().Single(p => p.Kind == "azure-apim"), config.FindUpstream("apim")!);
    }

    private static NativeKeyRequest Request(UpstreamConfig upstream, string key, bool blocked = false, Dictionary<string, string>? context = null) =>
        new(upstream, "cred_1", key, null, "solo", "app", "dev", "developer", "mikkel@tangkraft.test", ["gpt-5-mini"], ["gpt-5-mini"], 100, 0, DateTimeOffset.MaxValue, blocked, context ?? []);

    [Fact]
    public async Task Without_the_key_a_missing_subscription_is_an_error_and_nothing_is_created()
    {
        var (provider, upstream) = Provider(Seed(auth: "token"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => provider.EnsureAsync(Request(upstream, ""), Ct));
        Assert.Contains("cred_1", error.Message);
        Assert.Empty(_arm.Subscriptions);
        Assert.Empty(_arm.Products);
    }

    [Fact]
    public async Task Create_and_update_both_work_whichever_way_resource_manager_reads_if_match()
    {
        foreach (var strict in new[] { false, true })
        {
            _arm.Reset();
            _arm.RefuseIfMatchOnCreate = strict;
            var (provider, upstream) = Provider(Seed(auth: "token"));
            Assert.Equal(new NativeKey("cred_1", "key-one"), await provider.EnsureAsync(Request(upstream, "key-one"), Ct));
            await provider.EnsureAsync(Request(upstream, "key-one"), Ct);
            Assert.Single(_arm.Subscriptions);
            Assert.Equal("key-one", _arm.Subscriptions["cred_1"]["primaryKey"]!.GetValue<string>());
            // Not registered with the platform: no roles are known, so the policy grants nothing. Only a 1/min limit.
            var limit = XElement.Parse(_arm.Policies[AzureApimPolicy.ProductId("solo", "app", "dev")]).Element("inbound")!.Element("llm-token-limit")!;
            Assert.Equal("100", (string)limit.Attribute("tokens-per-minute")!);
            Assert.Null(limit.Attribute("token-quota"));

            await provider.RevokeAsync(new NativeKeyRef(upstream, "cred_1", "cred_1", ""), Ct);
            await provider.RevokeAsync(new NativeKeyRef(upstream, "cred_1", "cred_1", ""), Ct);   // already gone: not an error
            Assert.Empty(_arm.Subscriptions);
        }
    }

    [Fact]
    public async Task A_refusal_from_resource_manager_surfaces_with_its_reason_and_without_the_key()
    {
        var (provider, upstream) = Provider(Seed(auth: "token"));
        _arm.Refuse = "AuthorizationFailed";
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => provider.EnsureAsync(Request(upstream, "key-secret-value"), Ct));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Contains("AuthorizationFailed", error.Message);
        Assert.DoesNotContain("key-secret-value", error.Message);
    }

    [Fact]
    public async Task Suspend_and_resume_set_the_subscription_state_for_a_host_that_wants_them()
    {
        var (provider, upstream) = Provider(Seed(auth: "token"));
        await provider.EnsureAsync(Request(upstream, "key-one"), Ct);
        var key = new NativeKeyRef(upstream, "cred_1", "cred_1", "");
        await provider.SuspendAsync(key, Ct);
        Assert.Equal("suspended", _arm.Subscriptions["cred_1"]["state"]!.GetValue<string>());
        await provider.ResumeAsync(key, Ct);
        Assert.Equal("active", _arm.Subscriptions["cred_1"]["state"]!.GetValue<string>());
        Assert.Equal("key-one", _arm.Subscriptions["cred_1"]["primaryKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_managed_identity_token_is_asked_of_the_hosting_service()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(auth: "managed-identity"));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("APIM_SHARED", "unused");
            b.UseSetting("IDENTITY_ENDPOINT", "http://azure.test/msi/token");
            b.UseSetting("IDENTITY_HEADER", "msi-header-secret");
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _azure!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _platforms.Add(factory);
        var provider = factory.Services.GetServices<INativeKeyProvider>().Single(p => p.Kind == "azure-apim");
        await provider.EnsureAsync(Request(factory.Services.GetRequiredService<EmulatorConfig>().FindUpstream("apim")!, "key-one"), Ct);
        var token = Assert.Single(_arm.TokenRequests);
        Assert.Equal(("https://management.azure.com", "msi-header-secret", "aip-control-plane"), (token["resource"], token["x-identity-header"], token["client_id"]));
        Assert.Single(_arm.Subscriptions);
    }

    // ---- the policy text ----

    [Fact]
    public void Text_from_a_registration_is_never_policy_syntax()
    {
        var registration = new AzureApimRegistration("p", "a", "dev", "https://ai.tangkraft.test", DateTimeOffset.UnixEpoch, null, 10, 20,
            [new AzureApimModel("chat", "gpt-5-mini", "gpt-5-mini", "SE", ["openai.chat"])],
            new Dictionary<string, string>
            {
                ["costCenter"] = "@(context.Subscription.Key) {{arm-secret}} \"quoted\" <tag> & \\ @{ return 1; }",
                ["not-a-key\"/><evil"] = "dropped",
            });
        var text = AzureApimPolicy.Product(registration, "ai-platform-");
        var policy = XElement.Parse(text);
        var value = policy.Element("inbound")!.Element("set-variable")!.Attribute("value")!.Value;

        // No expression and no named-value reference anywhere in what the gateway is handed as the variable's value.
        Assert.DoesNotContain("@", value);
        Assert.DoesNotContain("{{", value);
        Assert.DoesNotContain("}}", value);
        // And the value is still what the registration said.
        var context = JsonNode.Parse(value)!["context"]!.AsObject();
        Assert.Equal("@(context.Subscription.Key) {{arm-secret}} \"quoted\" <tag> & \\ @{ return 1; }", context["costCenter"]!.GetValue<string>());
        Assert.Single(context);
        // The only expressions in the document are the ones the generator wrote: one per valid context key.
        var header = Assert.Single(policy.Element("inbound")!.Elements("set-header"));
        Assert.Equal("ai-platform-costCenter", (string)header.Attribute("name")!);
        Assert.Equal("@((string)((JObject)context.Variables[\"aip-reg\"])[\"context\"][\"costCenter\"])", header.Element("value")!.Value);
        Assert.DoesNotContain("evil", text);
    }

    [Fact]
    public void A_registration_without_limits_gets_no_limit_statement_and_ids_are_safe_entity_names()
    {
        var registration = new AzureApimRegistration("p", "a", "dev", "", DateTimeOffset.UnixEpoch, "registration_pending", 0, 0, [], new Dictionary<string, string>());
        var policy = XElement.Parse(AzureApimPolicy.Product(registration, "ai-platform-"));
        Assert.Null(policy.Element("inbound")!.Element("llm-token-limit"));
        Assert.Equal("registration_pending", Registration(policy)["blocked"]!.GetValue<string>());
        Assert.Equal(["inbound", "backend", "outbound", "on-error"], policy.Elements().Select(e => e.Name.LocalName));
        Assert.Matches("^aip-a-b--c--d-e-[0-9a-f]{8}$", AzureApimPolicy.ProductId("a:b", "c", "d?e"));
        Assert.NotEqual(AzureApimPolicy.ProductId("a:b", "c", "d"), AzureApimPolicy.ProductId("a?b", "c", "d"));
        Assert.Matches("^[A-Za-z0-9][A-Za-z0-9-]*[A-Za-z0-9]$", AzureApimPolicy.ProductId("probe", "probe-main", "dev"));
        var long_ = new NativeKeyRequest(null!, "c", "", null, new string('p', 120), "app", "dev", "workload", null, [], [], 0, 0, DateTimeOffset.MaxValue, false, new Dictionary<string, string>());
        Assert.Equal(100, AzureApimProvider.DisplayName(long_).Length);
    }

    // ---- the files under samples/ ----

    internal static string Samples()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "samples", "ai-platform", "apim", "policies")))
                return Path.Combine(dir.FullName, "samples", "ai-platform", "apim", "policies");
        throw new DirectoryNotFoundException("samples/ai-platform/apim/policies");
    }

    /// <summary>The registration the sample product policy was written for.</summary>
    internal static AzureApimRegistration SampleRegistration => new("invoice-bot", "api", "prod", "https://ai.tangkraft.test",
        new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), null, 200_000, 50_000_000,
        [
            new AzureApimModel("chat", "gpt-5-mini", "gpt-5-mini", "SE", ["openai.chat", "openai.responses"]),
            new AzureApimModel("code", "claude-sonnet-eu", "sonnet", "SE,DE", ["anthropic.messages"]),
            new AzureApimModel("gpt-5-mini", "gpt-5-mini", "gpt-5-mini", "SE", ["openai.chat", "openai.responses"]),
            new AzureApimModel("sonnet", "claude-sonnet-eu", "sonnet", "SE,DE", ["anthropic.messages"]),
        ],
        new Dictionary<string, string> { ["costCenter"] = "4711", ["team"] = "finance" });

    [Fact]
    public void The_sample_product_policy_is_what_the_generator_writes()
    {
        var path = Path.Combine(Samples(), "product-registration.sample.xml");
        var expected = AzureApimPolicy.Product(SampleRegistration, "ai-platform-");
        if (Environment.GetEnvironmentVariable("AIP_WRITE_SAMPLES") is not null) File.WriteAllText(path, SampleHeader + expected + "\n");
        var document = XDocument.Load(path);
        Assert.True(XNode.DeepEquals(XElement.Parse(expected), document.Root), "samples/ai-platform/apim/policies/product-registration.sample.xml is stale. Run the tests once with AIP_WRITE_SAMPLES=1.");
    }

    private const string SampleHeader = """
        <!--
          Product policy of ONE registration (project invoice-bot, app api, stage prod). An example of what the platform's
          azure-apim provider writes through Resource Manager; never edit one by hand, the next grant change replaces it.
          It holds data only: the registration as JSON, one header per context key, and the token limits as numbers.
          The logic is in fragment-aip-registration-gate.xml, fragment-aip-request-fields.xml and api-inference.policy.xml.

          This file is checked against the generator by the test suite (AzureApimProviderTests).
          Its earlier form, without the aip-request-fields include, was loaded into a live API Management Basic v2
          instance on 2026-12-13 (conformance probe: 19 of 21 MUST rows pass). This form has not been loaded.
        -->

        """;

    [Fact]
    public void The_static_policies_are_well_formed_and_agree_with_the_generator()
    {
        var dir = Samples();
        var files = Directory.GetFiles(dir, "*.xml").Select(Path.GetFileName).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["api-inference.policy.xml", "api-platform.policy.xml", "fragment-aip-registration-gate.xml", "fragment-aip-request-fields.xml", "global.policy.xml", "product-registration.sample.xml"], files);
        foreach (var file in files.Where(f => f!.EndsWith(".policy.xml")))
        {
            var root = XDocument.Load(Path.Combine(dir, file!)).Root!;
            Assert.Equal("policies", root.Name.LocalName);
            Assert.Equal(["inbound", "backend", "outbound", "on-error"], root.Elements().Select(e => e.Name.LocalName));
        }
        var gate = XDocument.Load(Path.Combine(dir, "fragment-aip-registration-gate.xml")).Root!;
        Assert.Equal("fragment", gate.Name.LocalName);
        // The names the generated policy and the static ones share.
        var parsed = gate.Elements("set-variable").Single(e => (string)e.Attribute("name")! == "aip-reg");
        Assert.Contains($"context.Variables[\"{AzureApimPolicy.RegistrationVariable}\"]", parsed.Attribute("value")!.Value);
        var inference = XDocument.Load(Path.Combine(dir, "api-inference.policy.xml")).Root!;
        // llm-emit-token-metric takes at most five custom dimensions.
        Assert.InRange(inference.Descendants("dimension").Count(), 1, 5);
        // The credential headers of both APIs and the bearer are removed or replaced before the model is called (spec §9.2).
        var deleted = inference.Element("inbound")!.Elements("set-header").Where(h => (string)h.Attribute("exists-action")! == "delete").Select(h => (string)h.Attribute("name")!).ToList();
        Assert.Superset(new HashSet<string> { "api-key", "x-api-key" }, deleted.ToHashSet());
        Assert.Equal(("subscription-key", "delete"), ((string)inference.Element("inbound")!.Element("set-query-parameter")!.Attribute("name")!, (string)inference.Element("inbound")!.Element("set-query-parameter")!.Attribute("exists-action")!));
        Assert.NotNull(inference.Element("inbound")!.Element("authentication-managed-identity"));
        // A product policy that does not include aip-request-fields (written by an older platform) is refused, not relayed.
        Assert.Contains(inference.Element("inbound")!.Element("choose")!.Elements("when"), w => ((string)w.Attribute("condition")!).Contains("!context.Variables.ContainsKey(\"aip-fields\")"));
        Assert.Equal("false", (string)inference.Element("backend")!.Element("forward-request")!.Attribute("buffer-response")!);
        // The retry-after variable the product's llm-token-limit writes is the one the global policy reads.
        Assert.Contains("aip-retry-after", XDocument.Load(Path.Combine(dir, "global.policy.xml")).ToString());
        Assert.Contains("retry-after-variable-name=\"aip-retry-after\"", AzureApimPolicy.Product(SampleRegistration, "ai-platform-"));
        // Every expression is C# the gateway compiles; the one cheap check available here is balanced brackets. The
        // request-fields interpreter is compiled for real instead (ApimRequestFieldsTests), and holds brackets and
        // quotes inside character and string literals that this count cannot tell apart.
        foreach (var file in files)
            foreach (var expression in XDocument.Load(Path.Combine(dir, file!)).Descendants()
                .Where(e => !(e.Name.LocalName == "set-variable" && (string?)e.Attribute("name") == "aip-fields"))
                .SelectMany(e => e.Attributes().Select(a => a.Value).Append(e.HasElements ? "" : e.Value)).Where(v => v.TrimStart().StartsWith('@')))
            {
                Assert.Equal(expression.Count(ch => ch == '('), expression.Count(ch => ch == ')'));
                Assert.Equal(expression.Count(ch => ch == '{'), expression.Count(ch => ch == '}'));
                Assert.Equal(0, expression.Count(ch => ch == '"') % 2);
            }
    }

    // ---- the stand-in for Azure ----

    private sealed record Call(string Method, string Path, string? ApiVersion, string? Authorization, string? IfMatch, string Body);

    /// <summary>Resource Manager for one API Management service, the directory's token endpoint, the managed
    /// identity endpoint, the Log Analytics query API, and (for the mirrored test) the gateway's chat endpoint.</summary>
    private sealed class FakeAzure
    {
        public ConcurrentDictionary<string, JsonObject> Products { get; } = new();
        public ConcurrentDictionary<string, bool> ProductApis { get; } = new();
        public ConcurrentDictionary<string, string> Policies { get; } = new();
        public ConcurrentDictionary<string, string> PolicyFormats { get; } = new();
        public ConcurrentDictionary<string, JsonObject> Subscriptions { get; } = new();
        public ConcurrentQueue<Call> Calls { get; } = new();
        public ConcurrentQueue<Dictionary<string, string>> TokenRequests { get; } = new();
        public ConcurrentQueue<string> Queries { get; } = new();
        public object[][] UsageRows { get; set; } = [];
        /// <summary>When set, a PUT with If-Match on an entity that does not exist is refused with 412.</summary>
        public bool RefuseIfMatchOnCreate { get; set; }
        public string? Refuse { get; set; }
        private int _tokens;

        public void Reset()
        {
            Products.Clear(); ProductApis.Clear(); Policies.Clear(); PolicyFormats.Clear(); Subscriptions.Clear();
            Calls.Clear(); TokenRequests.Clear(); Queries.Clear();
        }

        private IResult? Precondition<T>(HttpContext context, ConcurrentDictionary<string, T> entities, string id) =>
            RefuseIfMatchOnCreate && context.Request.Headers.IfMatch.Count > 0 && !entities.ContainsKey(id)
                ? Results.Json(new { error = new { code = "PreconditionFailed", message = "Entity does not exist." } }, statusCode: 412)
                : null;

        public void Map(WebApplication app)
        {
            app.Use(async (context, next) =>
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
                var body = await reader.ReadToEndAsync();
                context.Request.Body.Position = 0;
                Calls.Enqueue(new Call(context.Request.Method, context.Request.Path, context.Request.Query["api-version"],
                    context.Request.Headers.Authorization, context.Request.Headers.IfMatch, body));
                if (Refuse is not null && context.Request.Path.StartsWithSegments("/subscriptions"))
                {
                    context.Response.StatusCode = 403;
                    await context.Response.WriteAsJsonAsync(new { error = new { code = Refuse, message = "The client does not have authorization to perform the action." } });
                    return;
                }
                await next();
            });

            app.MapPost("/login/{tenant}/oauth2/v2.0/token", async (HttpContext context) =>
            {
                var form = await context.Request.ReadFormAsync();
                TokenRequests.Enqueue(form.ToDictionary(f => f.Key, f => f.Value.ToString()));
                return Results.Json(new { token_type = "Bearer", expires_in = 3600, access_token = $"arm-token-{Interlocked.Increment(ref _tokens)}" });
            });
            app.MapGet("/msi/token", (HttpContext context) =>
            {
                TokenRequests.Enqueue(new Dictionary<string, string>
                {
                    ["resource"] = context.Request.Query["resource"].ToString(), ["client_id"] = context.Request.Query["client_id"].ToString(),
                    ["x-identity-header"] = context.Request.Headers["X-IDENTITY-HEADER"].ToString(),
                });
                return Results.Json(new { token_type = "Bearer", expires_in = "3600", access_token = $"arm-token-{Interlocked.Increment(ref _tokens)}" });
            });

            var service = app.MapGroup(Service);
            service.MapPut("/products/{id}", async (HttpContext context, string id) =>
            {
                if (Precondition(context, Products, id) is { } refused) return refused;
                Products[id] = (await context.Request.ReadFromJsonAsync<JsonObject>())!["properties"]!.AsObject();
                return Results.Json(new { id, properties = Products[id] });
            });
            service.MapPut("/products/{id}/apis/{api}", (HttpContext context, string id, string api) =>
            {
                if (Precondition(context, ProductApis, $"{id}/{api}") is { } refused) return refused;
                if (!Products.ContainsKey(id)) return Results.NotFound();
                ProductApis[$"{id}/{api}"] = true;
                return Results.Json(new { id = api });
            });
            service.MapPut("/products/{id}/policies/policy", async (HttpContext context, string id) =>
            {
                if (Precondition(context, Policies, id) is { } refused) return refused;
                var properties = (await context.Request.ReadFromJsonAsync<JsonObject>())!["properties"]!;
                XElement.Parse(properties["value"]!.GetValue<string>());   // format xml: a well-formed document, or ARM refuses it
                Policies[id] = properties["value"]!.GetValue<string>();
                PolicyFormats[id] = properties["format"]!.GetValue<string>();
                return Results.Json(new { id = "policy" });
            });
            service.MapGet("/subscriptions/{sid}", (string sid) =>
                Subscriptions.TryGetValue(sid, out var s) ? Results.Json(new { id = sid, properties = new { scope = s["scope"], state = s["state"], displayName = s["displayName"] } }) : Results.NotFound());
            service.MapPut("/subscriptions/{sid}", async (HttpContext context, string sid) =>
            {
                if (Precondition(context, Subscriptions, sid) is { } refused) return refused;
                var properties = (await context.Request.ReadFromJsonAsync<JsonObject>())!["properties"]!.AsObject();
                if (properties["displayName"] is null || properties["scope"] is null)
                    return Results.Json(new { error = new { code = "ValidationError" } }, statusCode: 400);
                // As Resource Manager: a subscription created without a state is "submitted" and does not authenticate.
                properties["state"] ??= "submitted";
                properties["primaryKey"] ??= Guid.NewGuid().ToString("n");
                Subscriptions[sid] = properties;
                return Results.Json(new { id = sid }, statusCode: 201);
            });
            service.MapPatch("/subscriptions/{sid}", async (HttpContext context, string sid) =>
            {
                if (context.Request.Headers.IfMatch.Count == 0) return Results.Json(new { error = new { code = "MissingIfMatch" } }, statusCode: 400);
                if (!Subscriptions.TryGetValue(sid, out var existing)) return Results.NotFound();
                foreach (var (name, value) in (await context.Request.ReadFromJsonAsync<JsonObject>())!["properties"]!.AsObject())
                    existing[name] = value?.DeepClone();
                return Results.NoContent();
            });
            service.MapDelete("/subscriptions/{sid}", (HttpContext context, string sid) =>
                context.Request.Headers.IfMatch.Count == 0 ? Results.Json(new { error = new { code = "MissingIfMatch" } }, statusCode: 400)
                : Subscriptions.TryRemove(sid, out _) ? Results.Ok() : Results.NotFound());

            app.MapPost("/logs/v1/workspaces/{workspace}/query", async (HttpContext context) =>
            {
                Queries.Enqueue((await context.Request.ReadFromJsonAsync<JsonObject>())!["query"]!.GetValue<string>());
                return Results.Json(new
                {
                    tables = new[]
                    {
                        new
                        {
                            name = "PrimaryResult",
                            columns = new[] { new { name = "Model", type = "string" }, new { name = "Requests", type = "long" }, new { name = "InputTokens", type = "long" }, new { name = "OutputTokens", type = "long" } },
                            rows = UsageRows,
                        },
                    },
                });
            });

            app.MapPost("/openai/v1/responses", () => Results.Json(new
            {
                id = "resp_1", @object = "response", model = "gpt-5-mini", status = "completed",
                output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Hej" } } } },
                usage = new { input_tokens = 3, output_tokens = 1, total_tokens = 4 },
            }));
            app.MapPost("/openai/v1/chat/completions", () => Results.Json(new
            {
                id = "chatcmpl-1", @object = "chat.completion", model = "gpt-5-mini",
                choices = new[] { new { index = 0, message = new { role = "assistant", content = "Hej" }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 3, completion_tokens = 1, total_tokens = 4 },
            }));
        }
    }
}
