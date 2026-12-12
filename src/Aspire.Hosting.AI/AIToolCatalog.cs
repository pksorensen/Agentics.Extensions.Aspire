using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.AI;

/// <summary>
/// A tool catalog implementation an AI platform delegates its tool catalog and <c>/mcp</c> to
/// (ai-platform/1 Draft 2, toolgate contract T§10.2). The kit knows only this interface; an
/// implementation's own hosting package provides the resource.
/// </summary>
public interface IToolCatalogResource : IResourceWithEndpoints, IResourceWithEnvironment, IResourceWithWaitSupport
{
    /// <summary>The implementation's internal HTTP endpoint (never a public origin).</summary>
    EndpointReference CatalogEndpoint { get; }

    /// <summary>The secret the platform and the implementation share (<c>Toolgate-Platform-Key</c>).</summary>
    ParameterResource PlatformKey { get; }

    /// <summary>Connectors, groups and grants the AppHost declares; applied through the platform's public L2.</summary>
    AIToolCatalogDeclarations Declarations { get; }

    /// <summary>The platform's public URL, set by <see cref="AIToolCatalogExtensions.WithToolCatalog"/>.</summary>
    ReferenceExpression? PlatformUrl { get; set; }
}

/// <summary>What an AppHost declares about its tool catalog (T§6.1).</summary>
public sealed class AIToolCatalogDeclarations
{
    public List<AIToolConnector> Connectors { get; } = [];
    public List<AIToolGroup> Groups { get; } = [];
    public List<AIToolGrant> Grants { get; } = [];

    /// <summary>The identity claims membership rules may use; also what the platform passes on.</summary>
    public List<string> Claims { get; } = ["roles"];
}

/// <summary>A connector (T§4.6). Its MCP source is <see cref="Url"/>, or <see cref="Endpoint"/> plus <see cref="Path"/>.</summary>
public sealed class AIToolConnector
{
    public required string Id { get; init; }
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public List<string> Owners { get; } = [];
    public string? Url { get; set; }
    public EndpointReference? Endpoint { get; set; }
    public string? Path { get; set; }
    public List<string> OwnerGroups { get; } = [];

    /// <summary>Implementation-defined members merged into <c>source</c> (e.g. a secret header reference).</summary>
    public JsonObject? SourceExtras { get; set; }

    /// <summary>Upstream tool name (or <c>"*"</c>) → activation.</summary>
    public Dictionary<string, AIToolActivation> Tools { get; } = new(StringComparer.Ordinal);

    public string NewTools { get; set; } = "discovered";
    public bool Enabled { get; set; } = true;
}

public sealed record AIToolActivation(bool Active = true, string Policy = "direct");

/// <summary>A group (T§4.3).</summary>
public sealed class AIToolGroup
{
    public required string Id { get; init; }
    public string? DisplayName { get; set; }
    public string? Description { get; set; }
    public List<string> Owners { get; } = [];
    public List<string> OwnerGroups { get; } = [];
    public List<string> People { get; } = [];
    public List<(string Claim, string Value)> Claims { get; } = [];
    public List<(string Project, string? App, string? Stage, string Holder)> Workloads { get; } = [];
}

/// <summary>A grant (T§4.7): <paramref name="Tools"/> are upstream names or <c>["*"]</c>.</summary>
public sealed record AIToolGrant(string Group, string Kind, string Id, IReadOnlyList<string> Tools);

public sealed class AIToolCatalogOptions
{
    /// <summary>The admin username the reconciler signs in as on an emulated platform (demo approval).
    /// Without it, the reconciler waits for the "Sign in as admin" command.</summary>
    public string? ReconcileAs { get; set; }

    /// <summary>The <c>managedBy</c> marker (<c>kind:name</c>); default <c>aspire:&lt;AppHost name&gt;</c>.</summary>
    public string? ManagedBy { get; set; }

    /// <summary>Serve OAuth protected-resource metadata for <c>/mcp</c> (feature <c>mcpOAuth</c>).</summary>
    public bool McpOAuth { get; set; }
}

/// <summary>The reconciler that applies an AppHost's declarations (T§6.2). Child of the gateway.</summary>
public sealed class AIToolCatalogReconcilerResource : Resource
{
    internal AIToolCatalogReconcilerResource(string name, AIGatewayResource gateway, IToolCatalogResource catalog) : base(name)
    {
        Gateway = gateway;
        Catalog = catalog;
    }

    public AIGatewayResource Gateway { get; }
    public IToolCatalogResource Catalog { get; }
}

public static class AIToolCatalogExtensions
{
    /// <summary>The environment variable that carries the shared key to the platform emulator. The key is
    /// never in <c>AIP_EMULATOR_JSON</c>, which the dashboard shows unmasked.</summary>
    public const string KeyVariable = "AIPLATFORM_TOOLGATE_KEY";

    /// <summary>
    /// Delegates the platform's tool catalog and <c>{platform}/mcp</c> to <paramref name="catalog"/>
    /// (toolgate contract T§10.2): the emulator gets <c>toolCatalog</c> in its config and the key in
    /// <see cref="KeyVariable"/>, waits for the implementation, and a reconciler resource
    /// <c>&lt;gateway&gt;-tool-catalog</c> applies the declarations through the platform's public API.
    /// Call <c>RunAsEmulator</c> first.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithToolCatalog(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<IToolCatalogResource> catalog, Action<AIToolCatalogOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(catalog);
        if (gateway.Resource.Emulator is null)
            throw new InvalidOperationException($"AI gateway '{gateway.Resource.Name}' has no emulator yet; call RunAsEmulator() before WithToolCatalog().");
        if (gateway.Resource.ToolCatalog is not null)
            throw new InvalidOperationException($"AI gateway '{gateway.Resource.Name}' already has a tool catalog.");

        var options = new AIToolCatalogOptions();
        configure?.Invoke(options);
        var app = gateway.ApplicationBuilder;
        options.ManagedBy ??= $"aspire:{app.Environment.ApplicationName}";
        if (!IsManagedBy(options.ManagedBy))
            throw new ArgumentException($"ManagedBy '{options.ManagedBy}' must be '<kind>:<name>', at most 128 characters.", nameof(configure));

        gateway.Resource.ToolCatalog = new AIGatewayResource.ToolCatalogBinding(catalog.Resource, options);
        catalog.Resource.PlatformUrl = gateway.Resource.PlatformUrl;

        // The emulator starts after the implementation is healthy, so its first discovery has the catalog.
        var runner = catalog.Resource.CatalogEndpoint.Resource;
        gateway.Resource.Dependencies.Add(runner);
        var emulator = gateway.Resource.Emulator;
        if (!emulator.Annotations.OfType<WaitAnnotation>().Any(w => ReferenceEquals(w.Resource, runner)))
            emulator.Annotations.Add(new WaitAnnotation(runner, WaitType.WaitUntilHealthy));

        if (!app.ExecutionContext.IsRunMode) return gateway;

        var reconciler = new AIToolCatalogReconcilerResource($"{gateway.Resource.Name}-tool-catalog", gateway.Resource, catalog.Resource);
        var loop = new ToolCatalogReconcileLoop(reconciler, options);
        app.AddResource(reconciler)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "AIToolCatalog",
                State = KnownResourceStates.NotStarted,
                Properties = [new("ai.managedBy", options.ManagedBy)],
            })
            .WithIconName("Toolbox")
            .WithParentRelationship(gateway.Resource)
            .ExcludeFromManifest()
            .OnInitializeResource((resource, e, ct) =>
            {
                loop.Start(e.Services, e.Logger, ct);
                return Task.CompletedTask;
            })
            .WithCommand("sign-in-as-admin", "Sign in as admin",
                ctx => loop.SignInAsync(ctx.CancellationToken),
                new CommandOptions
                {
                    Description = "Run the device flow with the develop and admin scopes and apply the declarations once. The token is kept in memory for that pass only.",
                    IconName = "PersonKey",
                })
            .WithCommand("apply", "Apply again",
                ctx => loop.ApplyAgainAsync(ctx.CancellationToken),
                new CommandOptions { Description = "Apply the declarations again.", IconName = "ArrowClockwise" });
        return gateway;
    }

    internal static bool IsManagedBy(string value) =>
        value.Length is > 2 and <= 128 && value.IndexOf(':') is > 0 and var i && i < value.Length - 1;

    /// <summary>The T§6.1 document for the declarations; connector endpoints are resolved to their URLs here.</summary>
    public static async Task<JsonObject> DocumentAsync(AIToolCatalogDeclarations declarations, string managedBy,
        CancellationToken ct = default)
    {
        var connectors = new JsonObject();
        foreach (var c in declarations.Connectors)
        {
            var url = c.Url;
            if (url is null && c.Endpoint is { } endpoint)
            {
                var baseUrl = (await endpoint.GetValueAsync(ct).ConfigureAwait(false))!.TrimEnd('/');
                url = c.Path is { Length: > 0 } path ? baseUrl + "/" + path.TrimStart('/') : baseUrl;
            }
            connectors[c.Id] = ConnectorBody(c, url ?? throw new InvalidOperationException($"Connector '{c.Id}' has neither a URL nor an endpoint."));
        }
        var groups = new JsonObject();
        foreach (var g in declarations.Groups) groups[g.Id] = GroupBody(g);
        var grants = new JsonArray();
        foreach (var g in declarations.Grants)
            grants.Add(new JsonObject { ["group"] = g.Group, ["kind"] = g.Kind, ["id"] = g.Id, ["tools"] = Strings(g.Tools) });
        return new JsonObject { ["managedBy"] = managedBy, ["connectors"] = connectors, ["groups"] = groups, ["grants"] = grants };
    }

    /// <summary>The T§4.6 PUT body without <c>managedBy</c>.</summary>
    internal static JsonObject ConnectorBody(AIToolConnector c, string url)
    {
        var body = new JsonObject();
        if (c.DisplayName is not null) body["displayName"] = c.DisplayName;
        if (c.Description is not null) body["description"] = c.Description;
        body["owners"] = Strings(c.Owners);
        body["ownerGroups"] = Strings(c.OwnerGroups);
        var source = new JsonObject { ["type"] = "mcp", ["url"] = url };
        foreach (var (k, v) in c.SourceExtras ?? []) if (k is not "type" and not "url") source[k] = v?.DeepClone();
        body["source"] = source;
        var tools = new JsonObject();
        foreach (var (name, a) in c.Tools.OrderBy(t => t.Key, StringComparer.Ordinal))
            tools[name] = new JsonObject { ["active"] = a.Active, ["policy"] = a.Policy };
        body["tools"] = tools;
        body["newTools"] = c.NewTools;
        body["enabled"] = c.Enabled;
        return body;
    }

    /// <summary>The T§4.3 PUT body without <c>managedBy</c>.</summary>
    internal static JsonObject GroupBody(AIToolGroup g)
    {
        var body = new JsonObject();
        if (g.DisplayName is not null) body["displayName"] = g.DisplayName;
        if (g.Description is not null) body["description"] = g.Description;
        body["owners"] = Strings(g.Owners);
        body["ownerGroups"] = Strings(g.OwnerGroups);
        var workloads = new JsonArray();
        foreach (var (project, app, stage, holder) in g.Workloads)
        {
            var w = new JsonObject { ["project"] = project };
            if (app is not null) w["app"] = app;
            if (stage is not null) w["stage"] = stage;
            w["holder"] = holder;
            workloads.Add(w);
        }
        body["members"] = new JsonObject
        {
            ["people"] = Strings(g.People),
            ["claims"] = new JsonArray(g.Claims.Select(c => (JsonNode)new JsonObject { ["claim"] = c.Claim, ["value"] = c.Value }).ToArray()),
            ["workloads"] = workloads,
        };
        return body;
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());
}

/// <summary>What one apply pass did (T§6.2).</summary>
internal sealed record ToolCatalogApplied(int Connectors, int Groups, int Grants, int Pruned, IReadOnlyList<string> Skipped)
{
    public string Text
    {
        get
        {
            var text = $"Applied {Connectors} connectors, {Groups} groups, {Grants} grants";
            if (Pruned > 0) text += $"; removed {Pruned}";
            if (Skipped.Count > 0) text += $"; skipped (managed elsewhere): {string.Join(", ", Skipped)}";
            return text;
        }
    }
}

/// <summary>A pass that should be retried in 10 s: a network error, a 5xx, a 429 (T§6.2 step 5).</summary>
internal sealed class ToolCatalogTransientException(string message) : Exception(message);

/// <summary>A pass that stops and is reported once: a 4xx on a write, or no catalog after the window.</summary>
internal sealed class ToolCatalogStopException(string message) : Exception(message);

/// <summary>
/// The T§6.2 algorithm against a platform's public L2. One instance per pass; the token is only held here.
/// </summary>
internal sealed class ToolCatalogApplier(HttpClient http, string platformUrl, TimeProvider? time = null)
{
    internal TimeSpan DiscoveryWindow { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan DiscoveryRetry { get; init; } = TimeSpan.FromSeconds(2);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Step 1: discovery with the catalog, waiting out a transient absence.</summary>
    public async Task<JsonObject> DiscoverAsync(CancellationToken ct)
    {
        var until = _time.GetUtcNow() + DiscoveryWindow;
        for (;;)
        {
            var (status, body, _) = await SendAsync(HttpMethod.Get, platformUrl + "/.well-known/ai-platform", null, null, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.OK && body is JsonObject d && d["toolCatalog"] is JsonObject) return d;
            if (_time.GetUtcNow() >= until)
                throw new ToolCatalogStopException("The platform has no tool catalog (no toolCatalog in discovery).");
            await Task.Delay(DiscoveryRetry, _time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Steps 2–4.</summary>
    public async Task<ToolCatalogApplied> ApplyAsync(JsonObject discovery, JsonObject document, string token, CancellationToken ct)
    {
        var cp = discovery["controlPlane"]?["url"]?.GetValue<string>()?.TrimEnd('/') ?? platformUrl + "/api/v1";
        var managedBy = document["managedBy"]!.GetValue<string>();
        var skipped = new List<string>();
        var connectors = (JsonObject)document["connectors"]!;
        var groups = (JsonObject)document["groups"]!;
        var grants = (JsonArray)document["grants"]!;

        async Task Put(string path, JsonObject body, string what)
        {
            var payload = (JsonObject)body.DeepClone();
            payload["managedBy"] = managedBy;
            var (status, problem, text) = await SendAsync(HttpMethod.Put, cp + path, token, payload, ct).ConfigureAwait(false);
            Check(status, problem, text, what, skipped);
        }

        foreach (var (id, body) in connectors) await Put($"/catalog/connectors/{Uri.EscapeDataString(id)}", (JsonObject)body!, $"connector {id}").ConfigureAwait(false);
        foreach (var (id, body) in groups) await Put($"/groups/{Uri.EscapeDataString(id)}", (JsonObject)body!, $"group {id}").ConfigureAwait(false);
        foreach (var g in grants)
        {
            var group = g!["group"]!.GetValue<string>();
            var id = g["id"]!.GetValue<string>();
            var kind = g["kind"]?.GetValue<string>() ?? "connector";
            await Put($"/groups/{Uri.EscapeDataString(group)}/grants/{kind}s/{Uri.EscapeDataString(id)}",
                new JsonObject { ["tools"] = g["tools"]!.DeepClone() }, $"grant {group} → {id}").ConfigureAwait(false);
        }

        // Prune what this manager made earlier and no longer declares: grants, then groups, then connectors.
        var q = "?managedBy=" + Uri.EscapeDataString(managedBy);
        var pruned = 0;
        var liveGroups = await ListAsync(cp + "/groups", "groups", token, ct).ConfigureAwait(false);
        var declaredGrants = grants.Select(g => (g!["group"]!.GetValue<string>(), g["id"]!.GetValue<string>())).ToHashSet();
        foreach (var group in liveGroups)
        {
            var gid = group["id"]!.GetValue<string>();
            foreach (var grant in await ListAsync(cp + $"/groups/{Uri.EscapeDataString(gid)}/grants", "grants", token, ct).ConfigureAwait(false))
            {
                if (!Mine(grant, managedBy) || grant["declared"]?.GetValue<bool>() == false) continue;
                var cid = grant["id"]!.GetValue<string>();
                if (declaredGrants.Contains((gid, cid))) continue;
                var kind = grant["kind"]?.GetValue<string>() ?? "connector";
                pruned += await DeleteAsync(cp + $"/groups/{Uri.EscapeDataString(gid)}/grants/{kind}s/{Uri.EscapeDataString(cid)}{q}", token, $"grant {gid} → {cid}", skipped, ct).ConfigureAwait(false);
            }
        }
        foreach (var group in liveGroups.Where(g => Mine(g, managedBy) && !groups.ContainsKey(g["id"]!.GetValue<string>())))
            pruned += await DeleteAsync(cp + $"/groups/{Uri.EscapeDataString(group["id"]!.GetValue<string>())}{q}", token, $"group {group["id"]}", skipped, ct).ConfigureAwait(false);
        var liveConnectors = await ListAsync(cp + "/catalog", "entries", token, ct).ConfigureAwait(false);
        foreach (var c in liveConnectors.Where(c => c["kind"]?.GetValue<string>() is null or "connector" && Mine(c, managedBy) && !connectors.ContainsKey(c["id"]!.GetValue<string>())))
            pruned += await DeleteAsync(cp + $"/catalog/connectors/{Uri.EscapeDataString(c["id"]!.GetValue<string>())}{q}", token, $"connector {c["id"]}", skipped, ct).ConfigureAwait(false);

        return new ToolCatalogApplied(connectors.Count, groups.Count, grants.Count, pruned, skipped);
    }

    private static bool Mine(JsonNode node, string managedBy) =>
        node["managedBy"] is JsonValue v && v.TryGetValue<string>(out var m) && m == managedBy;

    private async Task<List<JsonObject>> ListAsync(string url, string member, string token, CancellationToken ct)
    {
        var (status, body, text) = await SendAsync(HttpMethod.Get, url, token, null, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK) Check(status, body, text, "GET " + url, []);
        var items = body?[member] as JsonArray ?? [];
        return items.OfType<JsonObject>().ToList();
    }

    private async Task<int> DeleteAsync(string url, string token, string what, List<string> skipped, CancellationToken ct)
    {
        var (status, body, text) = await SendAsync(HttpMethod.Delete, url, token, null, ct).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound) return 0;
        Check(status, body, text, "remove " + what, skipped);
        return status is HttpStatusCode.NoContent or HttpStatusCode.OK ? 1 : 0;
    }

    private static void Check(HttpStatusCode status, JsonNode? body, string text, string what, List<string> skipped)
    {
        var code = (int)status;
        if (code < 300) return;
        if (code == 409 && body?["code"]?.GetValue<string>() == "managed_elsewhere")
        {
            skipped.Add(what);
            return;
        }
        if (code >= 500 || code == 429) throw new ToolCatalogTransientException($"{what}: {code}");
        throw new ToolCatalogStopException($"{what}: {code} {(text.Length > 400 ? text[..400] : text)}");
    }

    private async Task<(HttpStatusCode Status, JsonNode? Body, string Text)> SendAsync(HttpMethod method, string url, string? token,
        JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        try
        {
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonNode? node = null;
            try { if (text.Length > 0) node = JsonNode.Parse(text); } catch (JsonException) { /* not JSON */ }
            return (response.StatusCode, node, text);
        }
        catch (HttpRequestException e) { throw new ToolCatalogTransientException($"{method} {url}: {e.Message}"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ToolCatalogTransientException($"{method} {url}: timed out"); }
    }

    // ---- admin token (T§6.3) ----

    /// <summary>The device flow endpoints from discovery, or the issuer's OIDC document for the built-in source.</summary>
    public async Task<(string Device, string Token, string ClientId, string Scope, string Resource)> DeviceFlowAsync(JsonObject discovery, CancellationToken ct)
    {
        var auth = discovery["auth"]!;
        var scopes = auth["scopes"]!;
        var scope = $"{scopes["develop"]!.GetValue<string>()} {scopes["admin"]!.GetValue<string>()}";
        var clientId = auth["clientId"]!.GetValue<string>();
        var resource = auth["resource"]?.GetValue<string>() ?? platformUrl;
        if (auth["deviceAuthorizationEndpoint"]?.GetValue<string>() is { } device && auth["tokenEndpoint"]?.GetValue<string>() is { } tokenUrl)
            return (device, tokenUrl, clientId, scope, resource);
        var issuer = auth["issuer"]!.GetValue<string>().TrimEnd('/');
        var (_, oidc, _) = await SendAsync(HttpMethod.Get, issuer + "/.well-known/openid-configuration", null, null, ct).ConfigureAwait(false);
        return (oidc!["device_authorization_endpoint"]!.GetValue<string>(), oidc["token_endpoint"]!.GetValue<string>(), clientId, scope, resource);
    }

    public async Task<JsonObject> DeviceCodeAsync((string Device, string Token, string ClientId, string Scope, string Resource) flow, CancellationToken ct)
    {
        var (status, body, text) = await PostFormAsync(flow.Device, new() { ["client_id"] = flow.ClientId, ["scope"] = flow.Scope, ["resource"] = flow.Resource }, ct).ConfigureAwait(false);
        if (status != HttpStatusCode.OK || body is not JsonObject code)
            throw new ToolCatalogTransientException($"device code: {(int)status} {text}");
        return code;
    }

    /// <summary>Polls the token endpoint until the person (or the demo approval) has approved.</summary>
    public async Task<string> PollTokenAsync((string Device, string Token, string ClientId, string Scope, string Resource) flow, JsonObject code, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, code["interval"]?.GetValue<int>() ?? 1));
        var until = _time.GetUtcNow() + TimeSpan.FromSeconds(code["expires_in"]?.GetValue<int>() ?? 600);
        while (_time.GetUtcNow() < until)
        {
            var (status, body, text) = await PostFormAsync(flow.Token, new()
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["device_code"] = code["device_code"]!.GetValue<string>(),
                ["client_id"] = flow.ClientId,
                ["resource"] = flow.Resource,
            }, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.OK && body?["access_token"]?.GetValue<string>() is { } token) return token;
            var error = body?["error"]?.GetValue<string>();
            if (error == "slow_down") interval += TimeSpan.FromSeconds(5);
            else if (error != "authorization_pending") throw new ToolCatalogStopException($"admin sign-in: {(int)status} {text}");
            await Task.Delay(interval, _time, ct).ConfigureAwait(false);
        }
        throw new ToolCatalogStopException("admin sign-in: the device code expired.");
    }

    /// <summary>The emulator path: device code approved through the demo hook as <paramref name="username"/>.</summary>
    public async Task<string> DemoTokenAsync(JsonObject discovery, string username, CancellationToken ct)
    {
        var flow = await DeviceFlowAsync(discovery, ct).ConfigureAwait(false);
        var code = await DeviceCodeAsync(flow, ct).ConfigureAwait(false);
        var (status, _, text) = await SendAsync(HttpMethod.Post, platformUrl + "/x/agentics/demo/device/approve", null,
            new JsonObject { ["userCode"] = code["user_code"]!.GetValue<string>(), ["username"] = username }, ct).ConfigureAwait(false);
        if ((int)status >= 300) throw new ToolCatalogStopException($"demo approval as {username}: {(int)status} {text}");
        return await PollTokenAsync(flow, code, ct).ConfigureAwait(false);
    }

    private async Task<(HttpStatusCode, JsonNode?, string)> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsync(url, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonNode? node = null;
            try { if (text.Length > 0) node = JsonNode.Parse(text); } catch (JsonException) { /* not JSON */ }
            return (response.StatusCode, node, text);
        }
        catch (HttpRequestException e) { throw new ToolCatalogTransientException($"POST {url}: {e.Message}"); }
    }
}

/// <summary>
/// Drives the reconciler resource: waits for the platform and the implementation, signs in (demo approval
/// on an emulator, or the "Sign in as admin" command), applies once, and retries only transient failures.
/// </summary>
internal sealed class ToolCatalogReconcileLoop(AIToolCatalogReconcilerResource resource, AIToolCatalogOptions options)
{
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(10);
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };

    private readonly SemaphoreSlim _pass = new(1, 1);
    private IServiceProvider? _services;
    private ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private CancellationToken _stopping;

    public void Start(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        _services = services;
        _logger = logger;
        _stopping = ct;
        _ = Task.Run(() => RunAsync(interactiveToken: null, ct), ct);
    }

    public async Task<ExecuteCommandResult> ApplyAgainAsync(CancellationToken ct)
    {
        _ = Task.Run(() => RunAsync(interactiveToken: null, _stopping), _stopping);
        await Task.CompletedTask.ConfigureAwait(false);
        return CommandResults.Success();
    }

    public async Task<ExecuteCommandResult> SignInAsync(CancellationToken ct)
    {
        try
        {
            var applier = new ToolCatalogApplier(SharedHttp, await PlatformUrlAsync(ct).ConfigureAwait(false));
            var discovery = await applier.DiscoverAsync(ct).ConfigureAwait(false);
            var flow = await applier.DeviceFlowAsync(discovery, ct).ConfigureAwait(false);
            var code = await applier.DeviceCodeAsync(flow, ct).ConfigureAwait(false);
            var where = code["verification_uri_complete"]?.GetValue<string>() ?? code["verification_uri"]?.GetValue<string>();
            await PublishAsync($"Sign in as an admin at {where} with code {code["user_code"]}", KnownResourceStateStyles.Info).ConfigureAwait(false);
            _logger.LogInformation("Tool catalog: sign in as an admin at {Url} with code {Code}", where, code["user_code"]?.GetValue<string>());
            // The token lives in this task for one pass and is dropped (§7.5: no admin token is stored).
            _ = Task.Run(async () =>
            {
                try
                {
                    var token = await applier.PollTokenAsync(flow, code, _stopping).ConfigureAwait(false);
                    await RunAsync(token, _stopping).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    await PublishAsync(e.Message, KnownResourceStateStyles.Error).ConfigureAwait(false);
                }
            }, _stopping);
            return CommandResults.Success();
        }
        catch (Exception e) when (e is ToolCatalogStopException or ToolCatalogTransientException)
        {
            return CommandResults.Failure(e.Message);
        }
    }

    private async Task RunAsync(string? interactiveToken, CancellationToken ct)
    {
        if (!await _pass.WaitAsync(0, ct).ConfigureAwait(false)) return;
        try
        {
            var notifications = _services!.GetRequiredService<ResourceNotificationService>();
            await PublishAsync("Waiting for the platform and the tool catalog", KnownResourceStateStyles.Info).ConfigureAwait(false);
            await notifications.WaitForResourceHealthyAsync(resource.Gateway.Emulator!.Name, ct).ConfigureAwait(false);
            await notifications.WaitForResourceHealthyAsync(resource.Catalog.CatalogEndpoint.Resource.Name, ct).ConfigureAwait(false);
            var platformUrl = await PlatformUrlAsync(ct).ConfigureAwait(false);
            var document = await AIToolCatalogExtensions.DocumentAsync(resource.Catalog.Declarations, options.ManagedBy!, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var applier = new ToolCatalogApplier(SharedHttp, platformUrl);
                    var discovery = await applier.DiscoverAsync(ct).ConfigureAwait(false);
                    var token = interactiveToken;
                    if (token is null)
                    {
                        var demo = discovery["extensions"]?["agentics"]?["demo"] is JsonValue d && d.TryGetValue<bool>(out var isDemo) && isDemo;
                        if (!demo || options.ReconcileAs is null)
                        {
                            await PublishAsync("Waiting for an admin sign-in (command: Sign in as admin)", KnownResourceStateStyles.Info).ConfigureAwait(false);
                            return;
                        }
                        token = await applier.DemoTokenAsync(discovery, options.ReconcileAs, ct).ConfigureAwait(false);
                    }
                    var applied = await applier.ApplyAsync(discovery, document, token, ct).ConfigureAwait(false);
                    _logger.LogInformation("Tool catalog: {Text}", applied.Text);
                    await PublishAsync(applied.Text, applied.Skipped.Count > 0 ? KnownResourceStateStyles.Warn : KnownResourceStateStyles.Success).ConfigureAwait(false);
                    return;
                }
                catch (ToolCatalogTransientException e)
                {
                    _logger.LogWarning("Tool catalog: {Message}; retrying in {Seconds} s", e.Message, RetryInterval.TotalSeconds);
                    await PublishAsync($"{e.Message} (retrying)", KnownResourceStateStyles.Warn).ConfigureAwait(false);
                    await Task.Delay(RetryInterval, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (ToolCatalogStopException e)
        {
            _logger.LogError("Tool catalog: {Message}", e.Message);
            await PublishAsync(e.Message, KnownResourceStateStyles.Error).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Tool catalog reconciler stopped: {Message}", e.Message);
            await PublishAsync(e.Message, KnownResourceStateStyles.Error).ConfigureAwait(false);
        }
        finally
        {
            _pass.Release();
        }
    }

    private async Task<string> PlatformUrlAsync(CancellationToken ct) =>
        resource.Gateway.FixedPlatformUrl
        ?? AIPlatformTokenCache.Canonicalize((await resource.Gateway.Endpoint.GetValueAsync(ct).ConfigureAwait(false))!);

    private Task PublishAsync(string text, string style)
    {
        if (_services is null) return Task.CompletedTask;
        var notifications = _services.GetRequiredService<ResourceNotificationService>();
        return notifications.PublishUpdateAsync(resource, s => s with
        {
            // T§10.2: the state text is "Applied N connectors, M groups, K grants", or the last error.
            State = new ResourceStateSnapshot(text, style),
            Properties = [.. s.Properties.Where(p => p.Name != "ai.toolCatalog.status"), new("ai.toolCatalog.status", text)],
        });
    }
}
