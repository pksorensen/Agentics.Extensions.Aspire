using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Aspire.Hosting.AI;

/// <summary>What one app registration asks for. Built at AppHost build time from <see cref="AIRegistrationBuilder"/>.</summary>
internal sealed record RegistrationSpec(
    string ResourceName,
    string Project,
    string App,
    string Stage,
    string BindingName,
    IReadOnlyList<(string Name, string Kind, string[] Protocols)> Roles,
    string DefaultRole,
    IReadOnlyList<string> Families,
    AIRegistrationBuilder Builder)
{
    public string KeyId => AIPlatformTokenCache.KeyId(Project, App, Stage);
    public string Label => $"{Project}/{App} ({Stage})";
}

internal enum RegistrationStatus
{
    /// <summary>The platform is not answering yet.</summary>
    WaitingForPlatform,
    /// <summary>No sign-in, or it expired or was revoked. Shown as "Login required".</summary>
    LoginRequired,
    /// <summary>The project does not exist (yet), or the person is not a member.</summary>
    ProjectMissing,
    /// <summary>The grant waits for approval.</summary>
    Pending,
    /// <summary>The grant was denied, or the binding cannot be satisfied.</summary>
    Denied,
    /// <summary>Anything else: protocol violations, unexpected answers.</summary>
    Failed,
    Active,
}

internal sealed record RegistrationResult(
    string PlatformId,
    string Key,
    string CredentialId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    IReadOnlyDictionary<string, string> RoleModels,
    IReadOnlyList<string> AnthropicRoles,
    string? Portal,
    bool KeyReused);

internal sealed record RegistrationOutcome(RegistrationStatus Status, string Message, RegistrationResult? Result = null);

/// <summary>
/// The whole L2 dance for one registration (contracts C§6): discovery checks, token refresh, GET
/// project, PUT app, PUT stage, reuse or mint the developer key. Plain HTTP; no Aspire types, so it
/// is tested against an in-process fake platform.
/// </summary>
internal sealed class AIPlatformRegistrar(HttpClient http, AIPlatformTokenCache cache, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public AIPlatformTokenCache Cache => cache;

    public async Task<RegistrationOutcome> RegisterAsync(string platformUrl, RegistrationSpec spec, CancellationToken cancellationToken)
    {
        string origin;
        try { origin = AIPlatformTokenCache.RequireSecureOrLoopback(platformUrl); }
        catch (ArgumentException error) { return new(RegistrationStatus.Failed, error.Message); }

        // ---- discovery (spec §6, contracts C§4.1) ------------------------------------------------
        JsonObject discovery;
        try
        {
            using var response = await http.GetAsync($"{origin}/.well-known/ai-platform", cancellationToken).ConfigureAwait(false);
            // §6.1: discovery is never followed through a redirect; the client's handler does not
            // follow one either, so a 3xx is a refusal that names where it pointed.
            if ((int)response.StatusCode is >= 300 and < 400)
                return new(RegistrationStatus.Failed, $"Discovery at {origin} redirected to '{response.Headers.Location}'. A platform's discovery document is not followed through a redirect (spec §6.1).");
            if (!response.IsSuccessStatusCode)
                return new(RegistrationStatus.WaitingForPlatform, $"Waiting for the AI platform ({origin} answered {(int)response.StatusCode})");
            discovery = await ReadObjectAsync(response, cancellationToken).ConfigureAwait(false)
                ?? throw new JsonException("not an object");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return new(RegistrationStatus.WaitingForPlatform, $"Waiting for the AI platform at {origin}");
        }

        var contract = Str(discovery, "contract");
        if (!IsContractMajorOne(contract))
            return new(RegistrationStatus.Failed, $"{origin} speaks '{contract ?? "nothing"}', not ai-platform/1.");
        var platformId = Str(discovery, "platform", "id");
        if (platformId is null || !SameOrigin(platformId, origin))
            return new(RegistrationStatus.Failed, $"Discovery at {origin} names platform.id '{platformId}', which is not the fetched origin.");
        var controlPlane = Str(discovery, "controlPlane", "url")?.TrimEnd('/');
        var openAI = Str(discovery, "inference", "openai", "baseUrl")?.TrimEnd('/');
        if (controlPlane is null || !IsUnder(controlPlane, origin))
            return new(RegistrationStatus.Failed, $"Discovery at {origin}: controlPlane.url '{controlPlane}' is not same-origin.");
        if (openAI is not null && !IsUnder(openAI, origin))
            return new(RegistrationStatus.Failed, $"Discovery at {origin}: inference.openai.baseUrl '{openAI}' is not same-origin.");
        // §6.3: auth.resource, when present, MUST equal platform.id; §6.4 rule 5 then sends the origin.
        if (Str(discovery, "auth", "resource") is { } resource && !SameOrigin(resource, origin))
            return new(RegistrationStatus.Failed, $"Discovery at {origin}: auth.resource '{resource}' is not platform.id.");
        var portal = Str(discovery, "platform", "portal");
        var loginHint = $"pks ai login {origin}";

        // ---- the person's sign-in (contracts C§7) ------------------------------------------------
        var document = cache.Read(origin);
        var login = AIPlatformTokenCache.GetLogin(document);
        if (login is null)
            return new(RegistrationStatus.LoginRequired, $"Sign in: {loginHint}");
        var pinned = AIPlatformTokenCache.GetPinned(document);
        var issuer = Str(discovery, "auth", "issuer");
        var audience = Str(discovery, "auth", "audience");
        if (pinned is not null && ((pinned.Issuer is not null && issuer is not null && pinned.Issuer != issuer)
                                   || (pinned.Audience is not null && audience is not null && pinned.Audience != audience)))
            return new(RegistrationStatus.LoginRequired, $"The platform's issuer or audience changed since sign-in. Sign in again: {loginHint}");

        var accessToken = login.AccessToken;
        if (login.AccessTokenExpiresAt - _clock.GetUtcNow() < TimeSpan.FromSeconds(60))
        {
            var refreshed = await RefreshAsync(origin, discovery, login, pinned, cancellationToken).ConfigureAwait(false);
            if (refreshed is null) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
            accessToken = refreshed;
        }

        // ---- project, app, stage (spec §8.4, §8.6, §8.7) -----------------------------------------
        var projectUrl = $"{controlPlane}/projects/{spec.Project}";
        var (status, project) = await SendAsync(HttpMethod.Get, projectUrl, accessToken, null, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized)
        {
            // An access token can be revoked before it expires; one refresh, then give up.
            var refreshed = await RefreshAsync(origin, discovery, login, pinned, cancellationToken).ConfigureAwait(false);
            if (refreshed is null) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
            accessToken = refreshed;
            (status, project) = await SendAsync(HttpMethod.Get, projectUrl, accessToken, null, cancellationToken).ConfigureAwait(false);
            if (status == HttpStatusCode.Unauthorized) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
        }
        if (status == HttpStatusCode.NotFound)
            return new(RegistrationStatus.ProjectMissing, $"Create the project: pks ai project create \"{TitleCase(spec.Project)}\" --id {spec.Project}");
        if (status == HttpStatusCode.Forbidden)
            return new(RegistrationStatus.ProjectMissing, $"{login.Username ?? "You"} is not a member of project '{spec.Project}'. {Detail(project)}".TrimEnd());
        if (status != HttpStatusCode.OK || project is null)
            return Unexpected("GET", projectUrl, status, project);
        var projectDisplayName = Str(project, "displayName") ?? spec.Project;

        var appUrl = $"{controlPlane}/projects/{spec.Project}/apps/{spec.App}";
        var appBody = new JsonObject { ["displayName"] = spec.ResourceName, ["source"] = new JsonObject { ["component"] = spec.ResourceName } };
        (status, var app) = await SendAsync(HttpMethod.Put, appUrl, accessToken, appBody, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Created)) return Unexpected("PUT", appUrl, status, app);

        var stageUrl = $"{appUrl}/stages/{spec.Stage}";
        var stageBody = spec.Builder.BuildStageRequest(projectDisplayName, spec.ResourceName);
        (status, var grant) = await SendAsync(HttpMethod.Put, stageUrl, accessToken, stageBody, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
        // §8.7: 202 Accepted means pending, or active with a pendingRevision; the body is the grant either way.
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Created or HttpStatusCode.Accepted) || grant is null) return Unexpected("PUT", stageUrl, status, grant);
        var revisionApproval = grant["pendingRevision"] is JsonObject revision
            ? Str(revision, "approvalUrl") ?? Str(grant, "approvalUrl") ?? "(no approval URL)"
            : null;

        switch (Str(grant, "status"))
        {
            case "denied":
                var reasons = (grant["reasons"] as JsonArray)?.Select(r => Str(r as JsonObject, "message") ?? Str(r as JsonObject, "code")).Where(m => m is not null).ToList() ?? [];
                return new(RegistrationStatus.Denied, reasons.Count == 0 ? $"{spec.Label}: the grant was denied" : string.Join("; ", reasons));
            case "pending":
                return new(RegistrationStatus.Pending, $"Waiting for approval: {Str(grant, "approvalUrl") ?? "(no approval URL)"}");
            case "active":
                break;
            default:
                return new(RegistrationStatus.Failed, $"{spec.Label}: unexpected grant status '{Str(grant, "status")}'.");
        }
        if (grant["suspended"]?.GetValueKind() == JsonValueKind.True)
            return new(RegistrationStatus.Pending, $"{spec.Label} is suspended by a platform admin.");

        var roleModels = new Dictionary<string, string>(StringComparer.Ordinal);
        var anthropicRoles = new List<string>();
        if (grant["roles"] is JsonObject roles)
        {
            foreach (var (name, value) in roles)
            {
                if (value is not JsonObject role) continue;
                roleModels[name] = Str(role, "model") ?? "?";
                if ((role["protocols"] as JsonArray)?.Any(p => p?.GetValue<string>() == "anthropic.messages") == true)
                    anthropicRoles.Add(name);
            }
        }

        // ---- binding feasibility (spec §15, contracts C§6.1) ---------------------------------------
        if (spec.Families.Contains("azure") && origin.StartsWith("http://", StringComparison.Ordinal))
            return new(RegistrationStatus.Denied, "AZURE_OPENAI_* needs HTTPS; this platform is served over http (spec §15.4).");
        if (spec.Families.Contains("anthropic") && anthropicRoles.Count == 0)
            return new(RegistrationStatus.Denied, "anthropic.messages is not offered by this platform.");

        // ---- the developer key (spec §8.8.1) ------------------------------------------------------
        var now = _clock.GetUtcNow();
        var cached = AIPlatformTokenCache.GetKey(document, spec.KeyId);
        if (cached is not null && AIPlatformTokenCache.IsReusable(cached, now)
            && await KeyAcceptedAsync(openAI ?? $"{origin}/openai/v1", cached.Key, cancellationToken).ConfigureAwait(false))
        {
            return new(RegistrationStatus.Active, Describe(spec, roleModels, revisionApproval),
                new RegistrationResult(origin, cached.Key, cached.CredentialId, cached.CreatedAt, cached.ExpiresAt, roleModels, anthropicRoles, portal, KeyReused: true));
        }

        var credentialsUrl = $"{stageUrl}/credentials";
        (status, var credential) = await SendAsync(HttpMethod.Post, credentialsUrl, accessToken,
            new JsonObject { ["label"] = $"aspire {spec.ResourceName}" }, cancellationToken).ConfigureAwait(false);
        if (status == HttpStatusCode.Unauthorized) return new(RegistrationStatus.LoginRequired, $"Sign-in expired: {loginHint}");
        if (status is not (HttpStatusCode.OK or HttpStatusCode.Created) || credential is null) return Unexpected("POST", credentialsUrl, status, credential);
        var key = Str(credential, "key");
        var id = Str(credential, "id");
        if (key is null || id is null) return new(RegistrationStatus.Failed, $"POST {credentialsUrl} returned no key.");
        var createdAt = AIPlatformTokenCache.ParseTime(credential["createdAt"]) ?? now;
        var expiresAt = AIPlatformTokenCache.ParseTime(credential["expiresAt"]) ?? now.AddHours(12);
        var holder = Str(credential, "holder") ?? "developer";
        await cache.UpdateAsync(origin, d => AIPlatformTokenCache.SetKey(d, spec.KeyId, id, key, holder, createdAt, expiresAt), cancellationToken).ConfigureAwait(false);

        return new(RegistrationStatus.Active, Describe(spec, roleModels, revisionApproval),
            new RegistrationResult(origin, key, id, createdAt, expiresAt, roleModels, anthropicRoles, portal, KeyReused: false));
    }

    // ---- helpers --------------------------------------------------------------------------------

    private async Task<string?> RefreshAsync(string origin, JsonObject discovery, AIPlatformTokenCache.Login login,
        AIPlatformTokenCache.Pinned? pinned, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(login.RefreshToken)) return null;
        var tokenEndpoint = await TokenEndpointAsync(origin, discovery, cancellationToken).ConfigureAwait(false);
        if (tokenEndpoint is null) return null;
        var clientId = pinned?.ClientId ?? Str(discovery, "auth", "clientId") ?? "aip-cli";
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = login.RefreshToken,
            ["client_id"] = clientId,
            ["resource"] = origin, // §6.4 rule 5: resource is the platform id, the canonical fetched origin
        });
        try
        {
            using var response = await http.PostAsync(tokenEndpoint, form, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            var body = await ReadObjectAsync(response, cancellationToken).ConfigureAwait(false);
            var accessToken = Str(body, "access_token");
            if (accessToken is null) return null;
            var expiresIn = body?["expires_in"] is JsonValue v && v.TryGetValue<long>(out var s) ? s : 3600;
            var refreshToken = Str(body, "refresh_token");
            var expiresAt = _clock.GetUtcNow().AddSeconds(expiresIn);
            await cache.UpdateAsync(origin, d =>
            {
                if (d["login"] is not JsonObject l) { l = []; d["login"] = l; }
                l["accessToken"] = accessToken;
                l["accessTokenExpiresAt"] = AIPlatformTokenCache.Format(expiresAt);
                if (refreshToken is not null) l["refreshToken"] = refreshToken;
            }, cancellationToken).ConfigureAwait(false);
            return accessToken;
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<string?> TokenEndpointAsync(string origin, JsonObject discovery, CancellationToken cancellationToken)
    {
        var brokered = discovery["auth"]?["brokered"]?.GetValueKind() == JsonValueKind.True;
        if (brokered)
        {
            // §6.3: a brokered platform names its token endpoint; rule 3 keeps it on the platform's origin.
            var named = Str(discovery, "auth", "tokenEndpoint") ?? $"{origin}/oauth/token";
            return IsUnder(named, origin) ? named : null;
        }
        var issuer = Str(discovery, "auth", "issuer")?.TrimEnd('/');
        if (issuer is null) return null;
        try
        {
            using var response = await http.GetAsync($"{issuer}/.well-known/openid-configuration", cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return Str(await ReadObjectAsync(response, cancellationToken).ConfigureAwait(false), "token_endpoint");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<bool> KeyAcceptedAsync(string openAIBase, string key, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{openAIBase}/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return true; // cannot tell; the app will see the platform's own answer
        }
    }

    private async Task<(HttpStatusCode Status, JsonObject? Body)> SendAsync(HttpMethod method, string url, string bearer,
        JsonObject? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        JsonObject? parsed = null;
        try { parsed = await ReadObjectAsync(response, cancellationToken).ConfigureAwait(false); }
        catch (JsonException) { }
        return (response.StatusCode, parsed);
    }

    private static async Task<JsonObject?> ReadObjectAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text) as JsonObject;
    }

    private static RegistrationOutcome Unexpected(string method, string url, HttpStatusCode status, JsonObject? problem) =>
        new(RegistrationStatus.Failed, $"{method} {url} answered {(int)status}. {Detail(problem)}".TrimEnd());

    private static string Detail(JsonObject? problem)
    {
        if (problem is null) return "";
        var title = Str(problem, "title");
        var detail = Str(problem, "detail");
        var code = Str(problem, "code");
        return string.Join(" ", new[] { title, detail, code is null ? null : $"({code})" }.Where(s => !string.IsNullOrEmpty(s)));
    }

    private static string Describe(RegistrationSpec spec, IReadOnlyDictionary<string, string> roleModels, string? revisionApproval = null) =>
        $"{spec.Label}: " + string.Join(", ", spec.Roles.Select(r => $"{r.Name} → {(roleModels.TryGetValue(r.Name, out var m) ? m : "?")}"))
        + (revisionApproval is null ? "" : $" (a changed request waits for approval: {revisionApproval})");

    /// <summary>"ai-platform/1" or "ai-platform/1.x" — the major exactly, so "ai-platform/10" is refused.</summary>
    internal static bool IsContractMajorOne(string? contract)
    {
        const string prefix = "ai-platform/";
        if (contract is null || !contract.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var version = contract[prefix.Length..];
        var major = version.Split('.', 2)[0];
        return major == "1";
    }

    // "visit-insight" → "Visit Insight": a readable name for the hint; the id is passed with --id.
    private static string TitleCase(string id) => string.Join(' ', id.Split('-', StringSplitOptions.RemoveEmptyEntries)
        .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    private static bool SameOrigin(string a, string b)
    {
        try { return AIPlatformTokenCache.Canonicalize(a) == b && !new Uri(a).AbsolutePath.Trim('/').Any(); }
        catch (ArgumentException) { return false; }
    }

    private static bool IsUnder(string url, string origin) =>
        url == origin || url.StartsWith(origin + "/", StringComparison.Ordinal);

    internal static string? Str(JsonObject? node, params string[] path)
    {
        JsonNode? current = node;
        foreach (var segment in path)
        {
            if (current is not JsonObject obj || !obj.TryGetPropertyValue(segment, out current)) return null;
        }
        return current is JsonValue value && value.TryGetValue<string>(out var s) ? s : null;
    }
}
