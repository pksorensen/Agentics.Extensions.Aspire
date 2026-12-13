using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator;

/// <summary>
/// The seam to a tool catalog implementation (toolgate contract T§7): the platform authenticates every
/// tool-catalog call and <c>/mcp</c>, resolves who is calling, and forwards to the implementation's
/// internal API with the shared key and a <c>Toolgate-Caller</c> header it builds itself. The
/// implementation owns all catalog state; the platform owns identity, the last observed claims and the
/// suspension checks. Off (no URL or key): every path here answers exactly what it answered before.
/// </summary>
internal static class ToolCatalogProxy
{
    public const string ClientName = "toolgate";
    public const string McpPath = "/mcp";
    public const string ResourceMetadataPath = "/.well-known/oauth-protected-resource/mcp";
    public const string KeyHeader = "Toolgate-Platform-Key";
    public const string CallerHeader = "Toolgate-Caller";
    public const string RequestIdHeader = "Toolgate-Request-Id";
    public const int MaxMcpBody = 1024 * 1024;

    /// <summary>The L2 resources the implementation answers (T§4.1), under <c>/api/v1</c>.</summary>
    public static readonly string[] Resources = ["groups", "catalog", "access-requests", "tool-approvals", "tool-activity"];

    /// <summary>The only request headers that travel to the implementation (T§7.2 item 4).</summary>
    private static readonly string[] ForwardedRequestHeaders = ["Accept", "If-Match", "If-None-Match", "MCP-Protocol-Version"];

    /// <summary>The only response headers copied back (T§7.2 item 5); Content-Type travels with the content.</summary>
    private static readonly string[] CopiedResponseHeaders = ["ETag", "Location", "Retry-After"];

    private static readonly string[] KeyHeaders = ["x-api-key", "api-key"];

    public static void Map(WebApplication app, RouteGroupBuilder api)
    {
        foreach (var resource in Resources) api.Map("/" + resource + "/{**rest}", ForwardL2);
        app.MapMethods(McpPath, ["POST", "GET", "DELETE"], Mcp);
        app.MapGet(ResourceMetadataPath, (EmulatorConfig c) => c.ToolCatalogOn && c.ToolCatalog!.McpOAuth
            ? Results.Content(ResourceMetadata(c).ToJsonString(Wire.Options), "application/json")
            : Results.NotFound());
    }

    /// <summary>RFC 9728 metadata for <c>/mcp</c> (T§5.1, feature <c>mcpOAuth</c>).</summary>
    public static JsonObject ResourceMetadata(EmulatorConfig c) => new()
    {
        ["resource"] = c.PublicUrl + McpPath,
        ["authorization_servers"] = new JsonArray(c.Issuer),
        ["scopes_supported"] = new JsonArray(c.ScopeValue("develop")),
        ["bearer_methods_supported"] = new JsonArray("header"),
    };

    // ---- discovery (T§3.1) ----

    /// <summary>Adds <c>inference.mcp</c> and <c>toolCatalog</c> to discovery, both or neither: only when a
    /// catalog is wired and its capabilities were read.</summary>
    public static void Describe(EmulatorConfig c, JsonObject? capabilities, JsonObject document)
    {
        if (!c.ToolCatalogOn || capabilities is null) return;
        var features = Strings(capabilities["features"]);
        if (c.ToolCatalog!.McpOAuth && !features.Contains("mcpOAuth")) features.Add("mcpOAuth");
        var serverName = Str(capabilities["serverName"]) is { Length: > 0 } n && n != McpProxy.ServerName ? n : "platform";
        var mcp = new JsonObject
        {
            ["url"] = c.PublicUrl + McpPath,
            ["transport"] = "streamable-http",
            ["serverName"] = serverName,
            ["credentials"] = new JsonArray("key", "bearer"),
        };
        if (c.ToolCatalog.McpOAuth) mcp["resourceMetadata"] = c.PublicUrl + ResourceMetadataPath;
        document["inference"]!["mcp"] = mcp;
        // What toolgate validates rules against, cut down to what the identity provider actually emits (T§7.4).
        var claims = Strings(capabilities["claims"]).Where(x => c.ToolCatalog.Claims!.Contains(x, StringComparer.Ordinal)).ToList();
        document["toolCatalog"] = new JsonObject
        {
            ["url"] = c.ControlPlane + "/catalog",
            ["kinds"] = Array(Strings(capabilities["kinds"])),
            ["features"] = Array(features),
            ["claims"] = Array(claims),
            ["sourceTypes"] = Array(Strings(capabilities["sourceTypes"])),
        };
    }

    // ---- L2 (T§7.2 item 2) ----

    private static async Task ForwardL2(HttpContext context)
    {
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        if (!config.ToolCatalogOn)
        {
            // Exactly the answer of the control plane's catch-all.
            await Problem.NotFound(context, $"No control-plane endpoint at {context.Request.Path}.").ExecuteAsync(context);
            return;
        }
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) { await error!.ExecuteAsync(context); return; }
        var store = services.GetRequiredService<PlatformStore>();
        Observe(config, store, caller);
        // Ask the capabilities once if they were never read, as discovery does (T§7.4); the path is forwarded either way.
        await services.GetRequiredService<ToolCatalogCapabilities>().EnsureAsync(context.RequestAborted);

        var rest = context.Request.Path.Value!["/api/v1".Length..];
        var target = config.ToolCatalog!.Url + "/v1" + rest + context.Request.QueryString.Value;
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), target);
        if (HasBody(context.Request))
        {
            request.Content = new StreamContent(context.Request.Body);
            if (context.Request.ContentType is { Length: > 0 } type) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        }
        AddHeaders(context, request, config, PersonCaller(config, store, caller, developerKeys: true));

        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.ToolCatalog");
        HttpResponseMessage response;
        try
        {
            response = await services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("Tool catalog unreachable for {Method} {Path}: {Message}", context.Request.Method, context.Request.Path, e.Message);
            await Problem.Of(context, 502, "upstream_unavailable", "The tool catalog is not reachable.").ExecuteAsync(context);
            return;
        }
        using (response) await CopyResponseAsync(context, response);
    }

    // ---- /mcp (T§7.2 item 3, T§5) ----

    private static async Task Mcp(HttpContext context)
    {
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        if (!config.ToolCatalogOn) { await Results.NotFound().ExecuteAsync(context); return; }
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            context.Response.Headers.Allow = "POST";
            await Refuse(context, 405, "invalid_request", "This MCP server is stateless: POST only.");
            return;
        }

        // Classify the credential (§9.2 precedence: Authorization wins). A key first, then a person token.
        var store = services.GetRequiredService<PlatformStore>();
        var authorization = context.Request.Headers.Authorization.ToString();
        var bearer = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : null;
        var presented = bearer is { Length: > 0 } ? bearer : KeyHeaders.Select(h => context.Request.Headers[h].ToString()).FirstOrDefault(v => v.Length > 0);
        var anyCredentialHeader = authorization.Length > 0 || KeyHeaders.Any(h => context.Request.Headers.ContainsKey(h));

        DataPlane.Holder? holder = null;
        Caller? person = null;
        if (presented is null)
        {
            await Refuse(context, 401, "invalid_credential", "A key or a person token is required.", challenge: !anyCredentialHeader);
            return;
        }
        if (presented.StartsWith(context.RequestServices.GetRequiredService<EmulatorConfig>().KeyPrefix, StringComparison.Ordinal))
        {
            holder = DataPlane.Authenticate(context);
            if (holder is null) { await Refuse(context, 401, "invalid_credential", "Missing, unknown, expired or revoked key."); return; }
            if (holder.Registration.Suspended)
            {
                await Refuse(context, 403, "registration_suspended", $"The registration {DataPlane.Name(holder)} is suspended.");
                return;
            }
            if (holder.Registration.Status == "pending")
            {
                await Refuse(context, 403, "registration_pending", $"The registration {DataPlane.Name(holder)} is waiting for approval.");
                return;
            }
        }
        else if (bearer is not null && presented.Split('.').Length == 3)
        {
            // A person token, validated exactly as on L2. Workload tokens are not offered here (open issue 25):
            // anything this platform did not issue to a person fails validation.
            var (caller, error) = services.GetRequiredService<TokenService>().Validate(presented, DateTimeOffset.UtcNow);
            if (caller is null) { await Refuse(context, 401, "invalid_credential", error!); return; }
            if (!caller.CanDevelop) { await Refuse(context, 403, "scope_required", "This call needs the 'develop' scope."); return; }
            person = caller;
            Observe(config, store, caller);
        }
        else
        {
            await Refuse(context, 401, "invalid_credential", "Missing, unknown, expired or revoked credential.");
            return;
        }

        // The body is read here (≤ 1 MiB) so a failing implementation can still be answered in JSON-RPC.
        if (context.Request.ContentLength > MaxMcpBody) { await Refuse(context, 413, "invalid_request", "The request body is larger than 1 MiB."); return; }
        byte[] body;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > MaxMcpBody) { await Refuse(context, 413, "invalid_request", "The request body is larger than 1 MiB."); return; }
            }
            body = ms.ToArray();
        }

        JsonObject callerJson = holder is not null ? KeyCaller(config, store, holder) : PersonCaller(config, store, person!, developerKeys: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, config.ToolCatalog!.Url + "/v1/mcp") { Content = new ByteArrayContent(body) };
        if (context.Request.ContentType is { Length: > 0 } type) request.Content.Headers.TryAddWithoutValidation("Content-Type", type);
        AddHeaders(context, request, config, callerJson);

        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.ToolCatalog");
        HttpResponseMessage response;
        try
        {
            response = await services.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            // Never an HTTP 502 on /mcp (T§5.6): the platform answers in JSON-RPC itself. Not recorded as activity.
            log.LogWarning("Tool catalog unreachable for /mcp: {Message}", e.Message);
            var answer = Unavailable(body);
            if (answer is null) { context.Response.StatusCode = 202; return; }
            McpHeaders(context, holder);
            await Results.Content(answer.ToJsonString(Wire.Options), "application/json").ExecuteAsync(context);
            return;
        }
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.OK) McpHeaders(context, holder);
            await CopyResponseAsync(context, response);
        }
    }

    /// <summary>§9.6 (D2): the geography on every 200; the registration's names for key callers only.</summary>
    private static void McpHeaders(HttpContext context, DataPlane.Holder? holder)
    {
        context.Response.Headers[DataPlane.GeographyHeader] = "local";
        if (holder is null) return;
        context.Response.Headers[DataPlane.ContextPrefix + "project"] = holder.Registration.Project;
        context.Response.Headers[DataPlane.ContextPrefix + "app"] = holder.Registration.App;
        context.Response.Headers[DataPlane.ContextPrefix + "stage"] = holder.Registration.Stage;
    }

    /// <summary>A refusal before JSON-RPC: problem+json, and a challenge only for a call with no credential
    /// header at all on a platform offering <c>mcpOAuth</c> (T§5.1). Keys are never pushed into OAuth.</summary>
    private static Task Refuse(HttpContext context, int status, string code, string detail, bool challenge = false)
    {
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var result = Problem.Of(context, status, code, detail);
        context.Response.Headers.Remove("WWW-Authenticate");
        if (challenge && status == 401 && config.ToolCatalog?.McpOAuth == true)
            context.Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{config.PublicUrl}{ResourceMetadataPath}\"";
        return result.ExecuteAsync(context);
    }

    /// <summary>
    /// The JSON-RPC answer when the implementation cannot be reached (T§5.6): <c>tools/call</c> gets a tool
    /// result, any other request <c>-32603</c>, junk <c>-32700</c>; notifications get nothing. Null: 202.
    /// </summary>
    internal static JsonNode? Unavailable(byte[] body)
    {
        JsonNode? parsed;
        try { parsed = JsonNode.Parse(body); }
        catch (JsonException) { return Error(null, -32700, "Parse error", null); }
        if (parsed is JsonArray batch)
        {
            var answers = new JsonArray();
            foreach (var item in batch) if (One(item) is { } a) answers.Add(a);
            return answers.Count == 0 ? null : answers;
        }
        return One(parsed);

        static JsonNode? One(JsonNode? message)
        {
            if (message is not JsonObject m || Str(m["method"]) is not { } method) return Error(null, -32600, "Invalid Request", null);
            if (!m.ContainsKey("id")) return null; // a notification
            var id = m["id"]?.DeepClone();
            if (method == "tools/call")
                return new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["result"] = new JsonObject
                    {
                        ["isError"] = true,
                        ["content"] = new JsonArray(new JsonObject
                        {
                            ["type"] = "text",
                            ["text"] = "upstream_unavailable: the platform's tool catalog is not reachable. Try again shortly.",
                        }),
                        ["_meta"] = new JsonObject { ["ai-platform/error"] = new JsonObject { ["code"] = "upstream_unavailable" } },
                    },
                };
            return Error(id, -32603, "upstream_unavailable: the platform's tool catalog is not reachable.", "upstream_unavailable");
        }

        static JsonObject Error(JsonNode? id, int code, string message, string? dataCode)
        {
            var error = new JsonObject { ["code"] = code, ["message"] = message };
            if (dataCode is not null) error["data"] = new JsonObject { ["code"] = dataCode };
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error };
        }
    }

    // ---- the caller (T§7.3) ----

    /// <summary>A person token's caller. On L2 it also lists the person's live developer keys (T§4.3 <c>?member=me</c>).</summary>
    internal static JsonObject PersonCaller(EmulatorConfig config, PlatformStore store, Caller caller, bool developerKeys)
    {
        var person = new JsonObject
        {
            ["username"] = caller.Username,
            ["name"] = caller.Name,
            ["subject"] = caller.Subject,
            ["issuer"] = config.Issuer,
            ["scopes"] = Array(caller.AbstractScopes.ToList()),
            ["claims"] = ClaimsObject(caller.Claims),
            ["claimsObservedAt"] = null,
            ["claimsOverage"] = caller.ClaimsOverage,
        };
        if (developerKeys)
        {
            var now = DateTimeOffset.UtcNow;
            var keys = new JsonArray();
            lock (store.Gate)
                foreach (var k in store.Doc.Credentials
                             .Where(c => c.Holder == "developer" && c.IsLive(now) && string.Equals(c.Developer, caller.Username, StringComparison.OrdinalIgnoreCase))
                             .Select(c => (c.Project, c.App, c.Stage)).Distinct()
                             .OrderBy(k => k.Project, StringComparer.Ordinal).ThenBy(k => k.App, StringComparer.Ordinal).ThenBy(k => k.Stage, StringComparer.Ordinal))
                    keys.Add(new JsonObject { ["project"] = k.Project, ["app"] = k.App, ["stage"] = k.Stage });
            person["developerKeys"] = keys;
        }
        return new JsonObject
        {
            ["via"] = "bearer",
            ["person"] = person,
            ["workload"] = null,
            ["contextPrefix"] = DataPlane.ContextPrefix,
        };
    }

    /// <summary>A key's caller: the registration as the workload, and for a developer key the developer
    /// with the claims last observed for them (T§5.2). A deployment key has no person.</summary>
    internal static JsonObject KeyCaller(EmulatorConfig config, PlatformStore store, DataPlane.Holder holder)
    {
        var credential = holder.Credential;
        var reg = holder.Registration;
        var isDeveloper = credential.Holder == "developer" && credential.Developer is not null;
        JsonObject? person = null;
        if (isDeveloper)
        {
            ObservedClaimsRecord? observed = null;
            lock (store.Gate) store.Doc.PersonClaims?.TryGetValue(credential.Developer!.ToLowerInvariant(), out observed);
            person = new JsonObject
            {
                ["username"] = credential.Developer,
                ["name"] = config.FindUser(credential.Developer)?.Name ?? credential.Developer,
                ["subject"] = observed?.Subject,
                ["issuer"] = config.Issuer,
                ["scopes"] = new JsonArray(),
                ["claims"] = observed?.Claims.DeepClone() ?? new JsonObject(),
                ["claimsObservedAt"] = observed is null ? null : Time.Iso(observed.ObservedAt),
                ["claimsOverage"] = observed?.Overage ?? false,
            };
        }
        var context = new JsonObject();
        foreach (var (k, v) in reg.Context.OrderBy(k => k.Key, StringComparer.Ordinal)) context[k] = v;
        return new JsonObject
        {
            ["via"] = "key",
            ["person"] = person,
            ["workload"] = new JsonObject
            {
                ["project"] = reg.Project,
                ["app"] = reg.App,
                ["stage"] = reg.Stage,
                ["credentialId"] = credential.Id,
                ["holder"] = isDeveloper ? "developer" : "deployment",
                ["context"] = context,
            },
            ["contextPrefix"] = DataPlane.ContextPrefix,
        };
    }

    /// <summary>Records a validated person token's catalog claims (T§5.2). Written to disk when they change,
    /// and at most every five minutes otherwise, so every L2 call does not rewrite the state file.</summary>
    internal static void Observe(EmulatorConfig config, PlatformStore store, Caller caller)
    {
        if (!config.ToolCatalogOn) return;
        var now = DateTimeOffset.UtcNow;
        var claims = ClaimsObject(caller.Claims);
        var key = caller.Username.ToLowerInvariant();
        lock (store.Gate)
        {
            var all = store.Doc.PersonClaims ??= new Dictionary<string, ObservedClaimsRecord>(StringComparer.Ordinal);
            var changed = !all.TryGetValue(key, out var record)
                          || !JsonNode.DeepEquals(record.Claims, claims) || record.Overage != caller.ClaimsOverage || record.Subject != caller.Subject;
            var stale = record is null || now - record.ObservedAt > TimeSpan.FromMinutes(5);
            all[key] = new ObservedClaimsRecord { Claims = claims, Overage = caller.ClaimsOverage, Subject = caller.Subject, ObservedAt = now };
            if (changed || stale) store.Save();
        }
    }

    private static JsonObject ClaimsObject(IReadOnlyDictionary<string, JsonNode> claims)
    {
        var o = new JsonObject();
        foreach (var (k, v) in claims.OrderBy(k => k.Key, StringComparer.Ordinal)) o[k] = v.DeepClone();
        return o;
    }

    // ---- plumbing ----

    private static bool HasBody(HttpRequest request) =>
        request.ContentLength > 0 || request.Headers.TransferEncoding.Count > 0;

    /// <summary>Only the whitelisted headers, then the seam's own. Incoming <c>Toolgate-*</c> headers, credentials,
    /// cookies and caller-context headers never travel: nothing is copied that is not listed.</summary>
    private static void AddHeaders(HttpContext context, HttpRequestMessage request, EmulatorConfig config, JsonObject caller)
    {
        foreach (var name in ForwardedRequestHeaders)
            if (context.Request.Headers.TryGetValue(name, out var values) && values.Count > 0)
                request.Headers.TryAddWithoutValidation(name, values.ToArray());
        request.Headers.TryAddWithoutValidation(KeyHeader, config.ToolCatalog!.Key);
        request.Headers.TryAddWithoutValidation(CallerHeader, Encode(caller));
        request.Headers.TryAddWithoutValidation(RequestIdHeader, Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);
    }

    internal static string Encode(JsonObject caller) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(caller.ToJsonString(Wire.Options))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static async Task CopyResponseAsync(HttpContext context, HttpResponseMessage response)
    {
        context.Response.StatusCode = (int)response.StatusCode;
        foreach (var name in CopiedResponseHeaders)
            if (response.Headers.TryGetValues(name, out var values) || response.Content.Headers.TryGetValues(name, out values))
                context.Response.Headers[name] = values.ToArray();
        if (response.Content.Headers.ContentType is { } contentType) context.Response.ContentType = contentType.ToString();
        if (response.Content.Headers.ContentLength is { } length) context.Response.ContentLength = length;
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await using var stream = await response.Content.ReadAsStreamAsync(context.RequestAborted);
        await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray a ? a.Select(Str).OfType<string>().Distinct(StringComparer.Ordinal).ToList() : [];

    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());
}

/// <summary>
/// The implementation's capabilities (T§7.4): read at start, every 2 s until the first success, then every
/// 60 s. A discovery or tool-catalog request before the first success asks once more, synchronously,
/// with a 2 s budget; only when that fails too does discovery leave both members out.
/// </summary>
internal sealed class ToolCatalogCapabilities(EmulatorConfig config, IHttpClientFactory http, ILogger<ToolCatalogCapabilities> log) : BackgroundService
{
    private volatile JsonObject? _current;

    public JsonObject? Current => _current;

    public async Task<JsonObject?> EnsureAsync(CancellationToken ct)
    {
        if (_current is not null || !config.ToolCatalogOn) return _current;
        await FetchAsync(TimeSpan.FromSeconds(2), ct);
        return _current;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!config.ToolCatalogOn) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var ok = await FetchAsync(TimeSpan.FromSeconds(10), stoppingToken);
            try { await Task.Delay(ok ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task<bool> FetchAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, config.ToolCatalog!.Url + "/v1/capabilities");
            request.Headers.TryAddWithoutValidation(ToolCatalogProxy.KeyHeader, config.ToolCatalog.Key);
            using var response = await http.CreateClient(ToolCatalogProxy.ClientName).SendAsync(request, cts.Token);
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("Tool catalog capabilities answered {Status}", (int)response.StatusCode);
                return false;
            }
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token)) is not JsonObject caps) return false;
            if (_current is null) log.LogInformation("Tool catalog {Implementation} at {Url}", caps["implementation"]?.ToString() ?? "?", config.ToolCatalog.Url);
            _current = caps;
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
