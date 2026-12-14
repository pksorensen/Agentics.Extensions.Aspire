using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Native keys in Azure API Management, in front of model deployments in Azure AI Foundry. Foundry alone has two
/// resource-wide keys and nothing per caller, so the per-credential key lives one layer out:
/// <list type="bullet">
/// <item>a platform <b>registration</b> (project, app, stage) is an API Management <b>product</b>
/// <c>aip-{project}.{app}.{stage}</c>, whose policy carries the grant: models, limits, context, blocked or not
/// (<see cref="AzureApimPolicy"/>);</item>
/// <item>a platform <b>credential</b> is a <b>subscription</b> to that product, named after the credential id, with
/// the key value the platform chose as its primary key.</item>
/// </list>
/// Everything goes through Azure Resource Manager. Nothing here was run against Azure: the tests use a stand-in
/// for ARM, and every statement about API Management's behaviour comes from Microsoft Learn (see
/// <c>docs/specs/ai-platform-foundry-apim.md</c>).
/// <para>Config:</para>
/// <code>
/// "native": { "kind": "azure-apim", "keys": "caller", "adminKeyVariable": "AIP_ARM_SECRET",
///   "settings": { "subscriptionId": "…", "resourceGroup": "rg-ai", "service": "apim-tangkraft",
///                 "auth": "client-secret", "tenantId": "…", "clientId": "…",
///                 "apis": "aip-openai,aip-anthropic", "logAnalyticsWorkspace": "…" } }
/// </code>
/// <para><c>auth</c>: <c>token</c> (default: <c>adminKeyVariable</c> holds a bearer token for ARM, for an emulator or
/// a test), <c>client-secret</c> (<c>adminKeyVariable</c> holds the secret of <c>clientId</c> in <c>tenantId</c>) or
/// <c>managed-identity</c> (the <c>IDENTITY_ENDPOINT</c> / <c>IDENTITY_HEADER</c> pair of the hosting service).
/// <c>adminUrl</c> defaults to <c>https://management.azure.com</c>.</para>
/// <para>A blocked registration is refused by its product policy, not by suspending the subscription: a suspended
/// subscription is answered like an unknown key (401), and spec §9.8 wants <c>403 registration_suspended</c>.
/// So <see cref="NativeCapabilities.Suspend"/> is false and the platform calls <see cref="EnsureAsync"/> with
/// <c>Blocked</c>.</para>
/// </summary>
public sealed class AzureApimProvider : INativeKeyProvider
{
    public const string ProviderKind = "azure-apim";
    public const string DefaultApis = "aip-openai,aip-anthropic";
    public const string DefaultApiVersion = "2024-05-01";
    private const string ArmResource = "https://management.azure.com";
    private const string LogAnalyticsResource = "https://api.loganalytics.azure.com";

    private readonly IHttpClientFactory _http;
    private readonly EmulatorConfig _config;
    private readonly PlatformStore _store;
    private readonly IConfiguration _configuration;
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Until)> _tokens = new(StringComparer.Ordinal);

    public AzureApimProvider(IHttpClientFactory http, EmulatorConfig config, PlatformStore store, IConfiguration configuration)
    {
        _http = http;
        _config = config;
        _store = store;
        _configuration = configuration;
        // Usage is read from Log Analytics, which is optional. Claiming it without a workspace would leave a
        // passthrough upstream with no usage rows at all, so the capability follows the configuration.
        var usage = config.Upstreams.Any(u => u.Native is { } n && string.Equals(n.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase)
            && n.Settings.Any(s => string.Equals(s.Key, "logAnalyticsWorkspace", StringComparison.OrdinalIgnoreCase) && s.Value.Length > 0));
        Capabilities = new NativeCapabilities(
            PerCredentialKeys: true,
            CallerChosenKey: true,      // properties.primaryKey may be set by the caller of ARM, 1–256 characters
            ModelScope: true,           // by the product policy, not by the subscription
            Limits: true,               // llm-token-limit: tokens per minute and a monthly token quota
            Suspend: false,             // see the class remarks
            Usage: usage,
            DerivedKeyPrefix: "aipu_",
            UpstreamOnlyHeaderPrefixes: ["apim-", "ocp-apim-", "x-ms-", "azureml-"],
            KeyHeader: null,            // both APIs accept Authorization: Bearer (subscriptionKeyParameterNames.bearer)
            CountedLimits: ["tokensPerMinute", "tokensPerMonth"]);   // llm-token-limit counts both at the gateway
    }

    public string Kind => ProviderKind;

    /// <summary>
    /// The product's <c>llm-token-limit</c> carries the registration's own limits (<see cref="AzureApimPolicy"/>), so
    /// its refusals are a mirror's (spec §9.7: <c>429 token_limit_exceeded</c> with <c>{prefix}limit</c>): per
    /// Microsoft Learn a token rate over its limit is a <c>429</c> and a token quota over its limit a <c>403</c>.
    /// The gateway's own answer is told from the backend's by its shape (<c>{"statusCode": …, "message": …}</c>,
    /// not an <c>error</c> object) and by naming tokens, since the operator's own <c>rate-limit</c> and <c>quota</c>
    /// policies answer in the same shape; not captured live. Anything else is left to the platform's reading by meaning.
    /// </summary>
    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        if (status is not (429 or 403)) return null;
        JsonObject? answer = null;
        try { answer = JsonNode.Parse(body) as JsonObject; }
        catch (System.Text.Json.JsonException) { }
        if (answer is null || answer["error"] is not null || answer["statusCode"] is null) return null;
        var message = answer["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : "";
        // Only llm-token-limit's own answers name tokens ("Token limit is exceeded…", "Token quota is exceeded…").
        // An operator's rate-limit or rate-limit-by-key in the same product answers in the same shape ("Rate limit
        // is exceeded. Try again in 5 seconds."), and quota/quota-by-key with "Out of call volume quota…": those are
        // not the registration's token limits, and are left to the reading by meaning (upstream_rate_limited, or
        // the operator's budget).
        if (!message.Contains("token", StringComparison.OrdinalIgnoreCase)) return null;
        if (status == 429) return new UpstreamRefusal(UpstreamRefusalKind.LimitReached, Limit: "tokensPerMinute");
        return message.Contains("quota", StringComparison.OrdinalIgnoreCase)
            ? new UpstreamRefusal(UpstreamRefusalKind.LimitReached, Limit: "tokensPerMonth")
            : null;
    }

    public NativeCapabilities Capabilities { get; }

    // ---- settings ----

    private static string Setting(UpstreamConfig upstream, string name, string? fallback = null) =>
        upstream.Native?.Settings.FirstOrDefault(s => string.Equals(s.Key, name, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } value
            ? value
            : fallback ?? throw new InvalidOperationException($"Upstream '{upstream.Id}' (native.kind {ProviderKind}) needs native.settings.{name}.");

    private static string? Optional(UpstreamConfig upstream, string name) =>
        upstream.Native?.Settings.FirstOrDefault(s => string.Equals(s.Key, name, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } value ? value : null;

    private static string Service(UpstreamConfig upstream) =>
        $"{upstream.Native?.AdminUrl ?? ArmResource}/subscriptions/{Uri.EscapeDataString(Setting(upstream, "subscriptionId"))}" +
        $"/resourceGroups/{Uri.EscapeDataString(Setting(upstream, "resourceGroup"))}" +
        $"/providers/Microsoft.ApiManagement/service/{Uri.EscapeDataString(Setting(upstream, "service"))}";

    private static string Version(UpstreamConfig upstream) => "?api-version=" + Setting(upstream, "apiVersion", DefaultApiVersion);

    private static string[] Apis(UpstreamConfig upstream) =>
        Setting(upstream, "apis", DefaultApis).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The subscription's display name. Policies read the developer from it
    /// (<c>context.Subscription.Name</c>), because a product policy is per registration and cannot know which of
    /// its keys belongs to whom. At most 100 characters.</summary>
    internal static string DisplayName(NativeKeyRequest request)
    {
        var name = request.Developer is { Length: > 0 } developer ? $"dev={developer}" : $"{request.Holder}={request.Project}/{request.App}/{request.Stage}";
        return name.Length <= 100 ? name : name[..100];
    }

    // ---- the provider ----

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        var service = Service(upstream);
        var version = Version(upstream);
        var productId = AzureApimPolicy.ProductId(request.Project, request.App, request.Stage);
        var product = $"{service}/products/{Uri.EscapeDataString(productId)}";
        var subscription = $"{service}/subscriptions/{Uri.EscapeDataString(request.KeyId ?? request.CredentialId)}{version}";

        // Without the value (keys: caller, after the mint) the subscription may only be updated. Creating one would
        // give the credential a key nobody holds. Checked first, so nothing else is written for a key that is gone.
        if (request.Key.Length == 0)
        {
            using var existing = await SendAsync(upstream, HttpMethod.Get, subscription, null, ArmResource, ct);
            if (existing.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidOperationException($"API Management no longer has the subscription of {request.CredentialId}, and its key is not known to the platform. Mint a new key.");
            existing.EnsureSuccessStatusCode();
        }

        // 1. The registration: a product, the APIs it reaches, and its policy (the grant).
        await PutAsync(upstream, product + version, new JsonObject
        {
            ["properties"] = new JsonObject
            {
                ["displayName"] = $"AI platform: {request.Project}/{request.App} ({request.Stage})",
                ["description"] = "Managed by the AI platform. One product per registration; edits are overwritten.",
                ["subscriptionRequired"] = true,
                ["approvalRequired"] = false,
                ["state"] = "published",
            },
        }, ct);
        foreach (var api in Apis(upstream))
            await PutAsync(upstream, $"{product}/apis/{Uri.EscapeDataString(api)}{version}", null, ct);
        await PutAsync(upstream, $"{product}/policies/policy{version}", new JsonObject
        {
            ["properties"] = new JsonObject { ["format"] = "xml", ["value"] = AzureApimPolicy.Product(Describe(request), DataPlane.ContextPrefix) },
        }, ct);

        // 2. The credential: a subscription to that product. The state is always given: ARM's default is
        //    "submitted", which does not authenticate. A blocked registration stays "active" here and is refused by
        //    the product policy with the protocol's own code.
        var properties = new JsonObject
        {
            ["scope"] = $"/products/{productId}",
            ["displayName"] = DisplayName(request),
            ["state"] = "active",
        };
        if (request.Key.Length > 0)
        {
            properties["primaryKey"] = request.Key;
            await PutAsync(upstream, subscription, new JsonObject { ["properties"] = properties }, ct);
        }
        else
        {
            using var patched = await SendAsync(upstream, HttpMethod.Patch, subscription, new JsonObject { ["properties"] = properties }, ArmResource, ct, ifMatch: true);
            patched.EnsureSuccessStatusCode();
        }
        return new NativeKey(request.KeyId ?? request.CredentialId, request.Key);
    }

    /// <summary>The registration as the product policy states it. The seam gives the granted models as two flat
    /// lists; the role names, the protocols and why the registration is blocked are read from the platform's own
    /// state, which is the source of truth anyway.</summary>
    private AzureApimRegistration Describe(NativeKeyRequest request)
    {
        var models = new List<AzureApimModel>();
        string? blocked = null;
        var created = DateTimeOffset.UnixEpoch;
        lock (_store.Gate)
        {
            var reg = _store.Registration(request.Project, request.App, request.Stage);
            if (reg is not null) created = reg.CreatedAt;
            if (request.Blocked) blocked = reg is { Suspended: false, Status: "pending" } ? "registration_pending" : "registration_suspended";
            // A blocked registration is refused before any model is looked up; it is also granted none.
            if (reg is { Status: "active" } && !request.Blocked)
            {
                void Add(string name, ModelConfig model, IReadOnlyList<string> protocols)
                {
                    if (models.Any(m => m.Name == name)) return;
                    var served = protocols.Count > 0 ? protocols : model.Protocols;
                    // The gateway enforces the same member rules as the platform's own data plane (fragment
                    // aip-request-fields): the policy carries what differs from the baseline for this model.
                    var rules = served.Where(RequestFields.Protocols.Contains).Distinct()
                        .ToDictionary(p => p, p => NativeKeys.RulesFor(this, request.Upstream, p, model));
                    models.Add(new AzureApimModel(name, model.Deployment, model.Id, string.Join(",", model.Geography), served, rules));
                }
                foreach (var (role, granted) in reg.Roles.OrderBy(r => r.Key, StringComparer.Ordinal))
                {
                    if (_config.FindModel(granted.Model) is not { } model || _config.FindUpstream(model.Upstream) != request.Upstream) continue;
                    Add(role, model, granted.Protocols);
                }
                foreach (var granted in reg.Roles.Values.OrderBy(r => r.Model, StringComparer.Ordinal))
                {
                    if (_config.FindModel(granted.Model) is not { } model || _config.FindUpstream(model.Upstream) != request.Upstream) continue;
                    Add(model.Id, model, model.Protocols);
                }
            }
        }
        return new AzureApimRegistration(request.Project, request.App, request.Stage, _config.PublicUrl ?? "", created, blocked,
            request.TokensPerMinute, request.TokensPerMonth, models, request.Context,
            Optional(request.Upstream, "betas") is { } betas ? betas.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null);
    }

    /// <summary>Not used by the platform (<see cref="NativeCapabilities.Suspend"/> is false). Kept working for a host
    /// that prefers the subscription state: the key is then refused as invalid (401), not as suspended (403).</summary>
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => SetStateAsync(key, "suspended", ct);

    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => SetStateAsync(key, "active", ct);

    private async Task SetStateAsync(NativeKeyRef key, string state, CancellationToken ct)
    {
        var url = $"{Service(key.Upstream)}/subscriptions/{Uri.EscapeDataString(key.KeyId)}{Version(key.Upstream)}";
        using var response = await SendAsync(key.Upstream, HttpMethod.Patch, url, new JsonObject { ["properties"] = new JsonObject { ["state"] = state } }, ArmResource, ct, ifMatch: true);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Deletes the subscription. The product stays: other credentials of the registration use it, and an
    /// empty product serves nobody.</summary>
    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        var url = $"{Service(key.Upstream)}/subscriptions/{Uri.EscapeDataString(key.KeyId)}{Version(key.Upstream)}";
        using var response = await SendAsync(key.Upstream, HttpMethod.Delete, url, null, ArmResource, ct, ifMatch: true);
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    /// <summary>
    /// Tokens per deployment for one subscription, from the gateway's own logs in Log Analytics:
    /// <c>ApiManagementGatewayLlmLog</c> (tokens and deployment per request) joined to
    /// <c>ApiManagementGatewayLogs</c> (the subscription per request) on <c>CorrelationId</c>. Null without
    /// <c>logAnalyticsWorkspace</c>. The totals are only as old as the workspace keeps logs: retention must be at
    /// least the lifetime of a key, or usage stops being counted when the oldest rows age out.
    /// </summary>
    public async Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct)
    {
        if (Optional(key.Upstream, "logAnalyticsWorkspace") is not { } workspace) return null;
        var from = since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var query = UsageQuery(key.KeyId, from);
        var url = $"{Optional(key.Upstream, "logAnalyticsUrl") ?? LogAnalyticsResource}/v1/workspaces/{Uri.EscapeDataString(workspace)}/query";
        using var response = await SendAsync(key.Upstream, HttpMethod.Post, url, new JsonObject { ["query"] = query }, LogAnalyticsResource, ct);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        var table = answer?["tables"]?.AsArray().FirstOrDefault()?.AsObject();
        if (table is null) return [];
        var columns = table["columns"]!.AsArray().Select(c => (string)c!["name"]!).ToList();
        int Column(string name) => columns.FindIndex(c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        int model = Column("Model"), requests = Column("Requests"), input = Column("InputTokens"), output = Column("OutputTokens");
        if (model < 0 || requests < 0 || input < 0 || output < 0)
            throw new InvalidOperationException("The Log Analytics answer lacks one of the columns Model, Requests, InputTokens, OutputTokens.");
        return table["rows"]!.AsArray().Select(r => r!.AsArray())
            .Where(r => (string?)r[model] is { Length: > 0 })
            .Select(r => new NativeUsage((string)r[model]!, Number(r[requests]), Number(r[input]), Number(r[output])))
            .ToList();
    }

    /// <summary>The usage query. A request whose messages are logged appears as several rows with one
    /// <c>CorrelationId</c>, so tokens are first reduced to one row per request.</summary>
    internal static string UsageQuery(string subscriptionId, string fromUtc)
    {
        var id = subscriptionId.Replace("\\", "\\\\").Replace("'", "\\'");
        return $"""
            ApiManagementGatewayLlmLog
            | where TimeGenerated >= datetime({fromUtc})
            | summarize PromptTokens = max(PromptTokens), CompletionTokens = max(CompletionTokens), Model = take_any(iff(isempty(DeploymentName), ModelName, DeploymentName)) by CorrelationId
            | join kind=inner (ApiManagementGatewayLogs | where TimeGenerated >= datetime({fromUtc}) | where ApimSubscriptionId == '{id}' | distinct CorrelationId) on CorrelationId
            | summarize Requests = count(), InputTokens = sum(PromptTokens), OutputTokens = sum(CompletionTokens) by Model
            """;
    }

    private static long Number(JsonNode? node) => node is null ? 0 : node.GetValueKind() switch
    {
        System.Text.Json.JsonValueKind.Number => (long)node.GetValue<double>(),
        System.Text.Json.JsonValueKind.String => long.TryParse(node.GetValue<string>(), out var n) ? n : 0,
        _ => 0,
    };

    // ---- HTTP ----

    /// <summary>Create or update. ARM asks for <c>If-Match</c> when the entity exists and not when it is new, so
    /// the write is tried as an update first and as a create when API Management says there was nothing to match.</summary>
    private async Task PutAsync(UpstreamConfig upstream, string url, JsonObject? body, CancellationToken ct)
    {
        using var update = await SendAsync(upstream, HttpMethod.Put, url, body, ArmResource, ct, ifMatch: true);
        if (update.StatusCode is not (HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound))
        {
            await EnsureAsync(update, ct);
            return;
        }
        using var create = await SendAsync(upstream, HttpMethod.Put, url, body, ArmResource, ct);
        await EnsureAsync(create, ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        // ARM's error body says which entity and why; it holds no key.
        var detail = await response.Content.ReadAsStringAsync(ct);
        throw new HttpRequestException($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.AbsolutePath} answered {(int)response.StatusCode}: {(detail.Length > 400 ? detail[..400] : detail)}", null, response.StatusCode);
    }

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string url, JsonObject? body, string resource, CancellationToken ct, bool ifMatch = false)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        else if (method == HttpMethod.Put) request.Content = new StringContent("", System.Text.Encoding.UTF8, "application/json");
        if (ifMatch) request.Headers.TryAddWithoutValidation("If-Match", "*");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(upstream, resource, ct));
        return await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    /// <summary>A token for <paramref name="resource"/>, kept until five minutes before it expires.</summary>
    private async Task<string> TokenAsync(UpstreamConfig upstream, string resource, CancellationToken ct)
    {
        var auth = Setting(upstream, "auth", "token").ToLowerInvariant();
        if (auth == "token")
            return upstream.Native?.AdminKey ?? throw new InvalidOperationException($"Upstream '{upstream.Id}': native.adminKeyVariable holds no token (auth: token).");
        var cacheKey = $"{upstream.Id}\n{resource}";
        if (_tokens.TryGetValue(cacheKey, out var cached) && cached.Until > DateTimeOffset.UtcNow) return cached.Token;

        using var request = auth switch
        {
            "client-secret" => new HttpRequestMessage(HttpMethod.Post,
                $"{Setting(upstream, "authority", "https://login.microsoftonline.com").TrimEnd('/')}/{Uri.EscapeDataString(Setting(upstream, "tenantId"))}/oauth2/v2.0/token")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = Setting(upstream, "clientId"),
                    ["client_secret"] = upstream.Native?.AdminKey ?? throw new InvalidOperationException($"Upstream '{upstream.Id}': native.adminKeyVariable holds no client secret."),
                    ["scope"] = resource + "/.default",
                }),
            },
            "managed-identity" => ManagedIdentityRequest(upstream, resource),
            _ => throw new InvalidOperationException($"Upstream '{upstream.Id}' has native.settings.auth '{auth}'. Use token, client-secret or managed-identity."),
        };
        using var response = await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        var token = (string?)answer?["access_token"] ?? throw new InvalidOperationException("The token endpoint answered without an access_token.");
        // expires_in is a number from Entra ID and a string from the managed-identity endpoint.
        var lifetime = Number(answer!["expires_in"]);
        _tokens[cacheKey] = (token, DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, (lifetime > 0 ? lifetime : 600) - 300)));
        return token;
    }

    private HttpRequestMessage ManagedIdentityRequest(UpstreamConfig upstream, string resource)
    {
        var endpoint = Optional(upstream, "identityEndpoint") ?? _configuration["IDENTITY_ENDPOINT"]
            ?? throw new InvalidOperationException($"Upstream '{upstream.Id}': auth is managed-identity, but IDENTITY_ENDPOINT is not set in this process.");
        var url = $"{endpoint}{(endpoint.Contains('?') ? '&' : '?')}api-version=2019-08-01&resource={Uri.EscapeDataString(resource)}";
        // A user-assigned identity must be named. Azure Container Apps (and Aspire's deployment of them) put the
        // identity's client id in AZURE_CLIENT_ID; a clientId setting wins over it.
        if ((Optional(upstream, "clientId") ?? (_configuration["AZURE_CLIENT_ID"] is { Length: > 0 } envClientId ? envClientId : null)) is { } clientId)
            url += $"&client_id={Uri.EscapeDataString(clientId)}";
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", _configuration["IDENTITY_HEADER"] ?? "");
        return request;
    }
}
