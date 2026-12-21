using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;

namespace AIPlatform.Emulator;

/// <summary>
/// Sends server-side calls for the issuer's origin to <c>signIn.backchannel</c> (a platform in a container
/// reaches the tenant by its container name, not by the browser's <c>localhost</c> address). The request
/// keeps the issuer's <c>Host</c>, so the provider builds the same issuer and endpoint URLs either way.
/// </summary>
public sealed class BackchannelHandler(string? backchannel, string? issuer) : DelegatingHandler
{
    private readonly Uri? _to = backchannel is null ? null : new Uri(backchannel);
    private readonly Uri? _from = issuer is null ? null : new Uri(issuer);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (_to is not null && _from is not null && request.RequestUri is { } uri
            && string.Equals(uri.Scheme, _from.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(uri.Authority, _from.Authority, StringComparison.OrdinalIgnoreCase))
        {
            request.Headers.Host = _from.Authority;
            request.RequestUri = new UriBuilder(uri) { Scheme = _to.Scheme, Host = _to.Host, Port = _to.Port }.Uri;
        }
        return base.SendAsync(request, ct);
    }
}

/// <summary>A brokered sign-in in flight: the provider round trip for one device code.</summary>
public sealed record PendingBrokeredLogin(string UserCode, string Verifier, string RedirectUri, DateTimeOffset ExpiresAt);

/// <summary>
/// Server-side calls to the external identity provider (spec §7.2, contracts C§3.5b): its OpenID
/// metadata and keys, the authorization code redemption, refresh, and the headless sign-in the demo
/// approval hook uses. Written against Entra's shapes, which the MicrosoftTenant emulator mirrors.
/// </summary>
public sealed class IdentityProvider(EmulatorConfig config, IHttpClientFactory http, ILogger<IdentityProvider> logger)
{
    /// <summary>Named client for provider calls. It must not follow redirects (headless sign-in reads the Location).</summary>
    public const string ClientName = "signin";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private JsonObject? _metadata;
    private Dictionary<string, RSA> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset _keysFetched = DateTimeOffset.MinValue;

    private SignInConfig SignIn => config.SignIn ?? throw new InvalidOperationException("Brokered sign-in is not configured.");

    private HttpClient Client() => http.CreateClient(ClientName);

    public async Task<JsonObject> MetadataAsync(CancellationToken ct)
    {
        if (_metadata is { } cached) return cached;
        using var response = await Client().GetAsync(SignIn.Issuer + "/.well-known/openid-configuration", ct);
        response.EnsureSuccessStatusCode();
        var doc = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject
            ?? throw new InvalidOperationException("The identity provider's metadata is not a JSON object.");
        if (Grants.Str(doc["issuer"])?.TrimEnd('/') != SignIn.Issuer)
            throw new InvalidOperationException($"The identity provider calls itself {Grants.Str(doc["issuer"])}, not {SignIn.Issuer}.");
        return _metadata = doc;
    }

    private async Task<string> EndpointAsync(string name, CancellationToken ct) =>
        Grants.Str((await MetadataAsync(ct))[name]) ?? throw new InvalidOperationException($"The identity provider's metadata has no {name}.");

    /// <summary>The provider's signing key for <paramref name="kid"/>. An unknown kid refetches the key set
    /// (at most every 10 s), so a provider restart, which rotates its key, needs no platform restart.</summary>
    public RSA? Key(string kid)
    {
        if (_keys.TryGetValue(kid, out var key)) return key;
        if (DateTimeOffset.UtcNow - _keysFetched < TimeSpan.FromSeconds(10)) return null;
        // Validation is synchronous on every L2 call; only a cache miss pays for this round trip.
        Task.Run(() => RefreshKeysAsync(CancellationToken.None)).GetAwaiter().GetResult();
        return _keys.GetValueOrDefault(kid);
    }

    public async Task RefreshKeysAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow - _keysFetched < TimeSpan.FromSeconds(10)) return;
            _keysFetched = DateTimeOffset.UtcNow;
            using var response = await Client().GetAsync(await EndpointAsync("jwks_uri", ct), ct);
            response.EnsureSuccessStatusCode();
            var keys = new Dictionary<string, RSA>(StringComparer.Ordinal);
            if (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["keys"] is JsonArray list)
            {
                foreach (var k in list.OfType<JsonObject>())
                {
                    if (Grants.Str(k["kty"]) != "RSA" || Grants.Str(k["kid"]) is not { } kid) continue;
                    var rsa = RSA.Create();
                    rsa.ImportParameters(new RSAParameters
                    {
                        Modulus = Ids.FromBase64Url(Grants.Str(k["n"])!),
                        Exponent = Ids.FromBase64Url(Grants.Str(k["e"])!),
                    });
                    keys[kid] = rsa;
                }
            }
            _keys = keys;
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or JsonException or FormatException)
        {
            logger.LogWarning("Could not read the identity provider's keys: {Message}", e.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The provider's authorize URL for a device code, with server-side PKCE.</summary>
    public async Task<(string Url, string State)> AuthorizeUrlAsync(SignInState state, DeviceAuthorization device, CancellationToken ct)
    {
        var verifier = Ids.Random(32);
        var challenge = Ids.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var key = Ids.Random(16);
        var redirect = config.PublicUrl + Broker.CallbackPath;
        state.Pending[key] = new PendingBrokeredLogin(device.UserCode, verifier, redirect, DateTimeOffset.UtcNow.AddMinutes(10));
        var url = QueryHelpers.AddQueryString(await EndpointAsync("authorization_endpoint", ct), new Dictionary<string, string?>
        {
            ["client_id"] = SignIn.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirect,
            ["scope"] = device.Scope,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = key,
            ["prompt"] = "select_account",
        });
        return (url, key);
    }

    /// <summary>Redeems the provider's code; the body is the provider's own token response.</summary>
    public async Task<(JsonObject? Body, string? Error)> RedeemAsync(PendingBrokeredLogin pending, string code, CancellationToken ct) =>
        await TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = SignIn.ClientId,
            ["code"] = code,
            ["redirect_uri"] = pending.RedirectUri,
            ["code_verifier"] = pending.Verifier,
        }, ct) is var (status, body) && status == HttpStatusCode.OK && body?["access_token"] is not null
            ? (body, null)
            : (null, Grants.Str(body?["error_description"]) ?? Grants.Str(body?["error"]) ?? "The identity provider refused the code.");

    /// <summary>Forwards a token request to the provider unchanged (refresh, spec §7.2).</summary>
    public async Task<(HttpStatusCode Status, JsonObject? Body)> TokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await Client().PostAsync(await EndpointAsync("token_endpoint", ct), content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonObject? body;
        try { body = JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { body = null; }
        return (response.StatusCode, body);
    }

    /// <summary>
    /// The demo hook's stand-in for a person at the provider's sign-in page (gap G-10): posts the
    /// page's own form for <paramref name="username"/> and returns the code from the redirect.
    /// </summary>
    public async Task<(string? Code, string? State, string? Error)> HeadlessSignInAsync(string authorizeUrl, string username, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["email"] = username });
        using var response = await Client().PostAsync(authorizeUrl, form, ct);
        var location = response.Headers.Location;
        if ((int)response.StatusCode is < 300 or >= 400 || location is null)
            return (null, null, $"The identity provider did not sign {username} in (HTTP {(int)response.StatusCode}). Is the person in its directory?");
        var query = QueryHelpers.ParseQuery((location.IsAbsoluteUri ? location : new Uri(new Uri(config.PublicUrl!), location)).Query);
        if (query.TryGetValue("error", out var error))
            return (null, null, $"The identity provider refused: {error} {query.GetValueOrDefault("error_description")}");
        return (query.GetValueOrDefault("code").ToString(), query.GetValueOrDefault("state").ToString(), null);
    }
}

/// <summary>
/// Brokered sign-in (spec §7.2, contracts C§3.5b), served when <c>signIn</c> is configured. The platform
/// issues device codes, sends the person to the identity provider (authorization code + PKCE, server
/// side) and hands the provider's own tokens to the polling client. It mints no L2 token for people.
/// </summary>
internal static class Broker
{
    public const string DeviceCodePath = "/oauth/device/code";
    public const string VerificationPath = "/oauth/device";
    public const string CallbackPath = "/oauth/callback";
    public const string TokenPath = "/oauth/token";

    public static void Map(WebApplication app)
    {
        app.MapPost(DeviceCodePath, DeviceCode).DisableAntiforgery();
        app.MapGet(VerificationPath, VerificationPage);
        app.MapPost(VerificationPath, VerificationDecision).DisableAntiforgery();
        app.MapGet(CallbackPath, Callback);
        app.MapPost(TokenPath, Token).DisableAntiforgery();
    }

    private static IResult OAuthError(string error, string description, int status = 400) =>
        Results.Json(new JsonObject { ["error"] = error, ["error_description"] = description }, Wire.Options, statusCode: status);

    private static bool ResourceOk(EmulatorConfig config, string? resource) =>
        string.IsNullOrEmpty(resource) || Origin.Canonical(resource) == config.PublicUrl;

    /// <summary>
    /// The scope to ask the provider for: the requested platform scopes the person may hold here
    /// (develop, admin; deploy is not offered, gap G-07), plus <c>openid profile offline_access</c>
    /// so the provider returns a refresh token.
    /// </summary>
    internal static (string? Scope, bool Admin, string? Error) ProviderScope(EmulatorConfig config, string? requested)
    {
        var prefix = config.Audience + "/";
        var asked = (string.IsNullOrWhiteSpace(requested) ? config.ScopeValue("develop") : requested)
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>();
        foreach (var s in asked)
        {
            if (s is "openid" or "profile" or "offline_access" or "email") continue;
            if (!s.StartsWith(prefix, StringComparison.Ordinal) || s[prefix.Length..] is not ("ai.develop" or "ai.deploy" or "ai.admin"))
                return (null, false, $"Unknown scope '{s}'. This platform's scopes are {config.ScopeValue("develop")} and {config.ScopeValue("admin")}.");
            if (s.EndsWith("/ai.deploy", StringComparison.Ordinal)) continue;
            kept.Add(s);
        }
        if (kept.Count == 0) return (null, false, $"Request {config.ScopeValue("develop")}.");
        var admin = kept.Any(s => s.EndsWith("/ai.admin", StringComparison.Ordinal));
        return (string.Join(' ', kept.Distinct().Append("openid").Append("profile").Append("offline_access")), admin, null);
    }

    private static async Task<IResult> DeviceCode(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        var form = await request.ReadFormAsync();
        if (form["client_id"] != config.CliClientId) return OAuthError("invalid_client", "Unknown client.", 401);
        if (!ResourceOk(config, form["resource"])) return OAuthError("invalid_target", $"resource must be {config.PublicUrl}.");
        var (scope, _, scopeError) = ProviderScope(config, form["scope"]);
        if (scopeError is not null) return OAuthError("invalid_scope", scopeError);
        string? challenge = form["code_challenge"];
        if (!string.IsNullOrEmpty(challenge) && form["code_challenge_method"] != "S256")
            return OAuthError("invalid_request", "Only code_challenge_method=S256 is supported.");

        string userCode;
        do userCode = Ids.UserCode(); while (state.ByUserCode.ContainsKey(userCode));
        var device = new DeviceAuthorization
        {
            DeviceCode = Ids.Random(32), UserCode = userCode, ClientId = config.CliClientId, Scope = scope!,
            CodeChallenge = string.IsNullOrEmpty(challenge) ? null : challenge,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(600),
        };
        state.ByDeviceCode[device.DeviceCode] = device;
        state.ByUserCode[device.UserCode] = device;
        var verification = config.PublicUrl + VerificationPath;
        return Results.Json(new JsonObject
        {
            ["device_code"] = device.DeviceCode,
            ["user_code"] = device.UserCode,
            ["verification_uri"] = verification,
            ["verification_uri_complete"] = verification + "?user_code=" + device.UserCode,
            ["expires_in"] = 600,
            ["interval"] = device.Interval,
        }, Wire.Options);
    }

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    private static string Provider(EmulatorConfig c) => c.SignIn?.DisplayName is { Length: > 0 } n ? n : "your organisation's sign-in";

    private static IResult VerificationPage(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        string? userCode = request.Query["user_code"];
        if (string.IsNullOrEmpty(userCode))
            return Identity.Page(config, "Sign in a device", """
                <form method="get"><p>Enter the code your terminal shows.</p>
                <input type="text" name="user_code" autocomplete="off" placeholder="BCDF-GHJK" autofocus>
                <button type="submit" class="primary">Continue</button></form>
                """, demo: false);
        var device = state.FindUserCode(userCode);
        if (device is null)
            return Identity.Page(config, "Code not found", "<p>The code is unknown, used or expired. Start the sign-in again in your terminal.</p><p><a href=\"device\">Enter another code</a></p>", 404, demo: false);
        var hidden = $"<input type=\"hidden\" name=\"user_code\" value=\"{H(device.UserCode)}\">";
        return Identity.Page(config, "Sign in a device", $"""
            {Identity.DeviceRequest(device)}
            <p>Check that your terminal shows this code:</p><p><code class="uc">{H(device.UserCode)}</code></p>
            <form method="post">{hidden}<input type="hidden" name="decision" value="continue">
            <button type="submit" class="primary" data-action="continue">Continue to {H(Provider(config))}</button></form>
            <form method="post">{hidden}<input type="hidden" name="decision" value="deny"><button class="deny" type="submit">This is not my code — deny</button></form>
            """, demo: false);
    }

    private static async Task<IResult> VerificationDecision(HttpRequest request, EmulatorConfig config, SignInState state, IdentityProvider idp)
    {
        var form = await request.ReadFormAsync();
        var device = state.FindUserCode(form["user_code"]);
        if (device is null) return Identity.Page(config, "Code not found", "<p>The code is unknown, used or expired.</p>", 404, demo: false);
        if (form["decision"] != "continue")
        {
            state.Decide(device, "", approve: false);
            return Identity.Page(config, "Sign-in denied", "<p>The device was not signed in. You can close this page.</p>", demo: false);
        }
        var (url, _) = await idp.AuthorizeUrlAsync(state, device, request.HttpContext.RequestAborted);
        return Results.Redirect(url);
    }

    private static async Task<IResult> Callback(HttpRequest request, EmulatorConfig config, SignInState state, IdentityProvider idp, TokenService tokens)
    {
        var key = request.Query["state"].ToString();
        if (!state.Pending.TryRemove(key, out var pending) || pending.ExpiresAt <= DateTimeOffset.UtcNow)
            return Identity.Page(config, "Sign-in expired", "<p>This sign-in is unknown or has expired. Start again in your terminal.</p>", 400, demo: false);
        var device = state.FindUserCode(pending.UserCode);
        if (device is null) return Identity.Page(config, "Code not found", "<p>The code is used or expired. Start again in your terminal.</p>", 404, demo: false);
        if (request.Query["error"].ToString() is { Length: > 0 } error)
        {
            if (error == "access_denied") state.Decide(device, "", approve: false);
            return Identity.Page(config, "Sign-in stopped", $"<p>{H(Provider(config))} answered: {H(request.Query["error_description"].ToString() is { Length: > 0 } d ? d : error)}</p>", 400, demo: false);
        }
        var (outcome, page) = await CompleteAsync(config, state, idp, tokens, device, pending, request.Query["code"].ToString(), request.HttpContext.RequestAborted);
        return Identity.Page(config, outcome == "approved" ? "Signed in" : "Sign-in failed", page, outcome == "approved" ? 200 : 403, demo: false);
    }

    /// <summary>Redeems the code, checks the token, and approves (or denies) the device code. Shared by the
    /// callback and the headless demo approval.</summary>
    internal static async Task<(string Outcome, string Html)> CompleteAsync(EmulatorConfig config, SignInState state, IdentityProvider idp,
        TokenService tokens, DeviceAuthorization device, PendingBrokeredLogin pending, string code, CancellationToken ct)
    {
        var (body, error) = await idp.RedeemAsync(pending, code, ct);
        if (body is null) return ("failed", $"<p>{H(error)}</p>");
        var (caller, problem) = tokens.Validate(Grants.Str(body["access_token"])!, DateTimeOffset.UtcNow);
        if (caller is null) return ("failed", $"<p>The identity provider's token is not usable here: {H(problem)}</p>");
        var (_, admin, _) = ProviderScope(config, device.Scope);
        if (admin && !caller.IsAdmin)
        {
            state.Decide(device, caller.Username, approve: false);
            return ("denied", $"<p><span class=\"who\">{H(caller.Name)}</span> does not hold the role <code>{H(config.SignIn!.AdminRole)}</code>, so the admin scope cannot be granted. The device was not signed in.</p>");
        }
        lock (device) device.ProviderTokens = body;
        if (!state.Decide(device, caller.Username, approve: true))
            return ("failed", "<p>The code was already used or denied. Start again in your terminal.</p>");
        return ("approved", $"<p>You are signed in as <span class=\"who\" data-username=\"{H(caller.Username)}\">{H(caller.Name)}</span>. Return to your terminal.</p>");
    }

    private static async Task<IResult> Token(HttpRequest request, EmulatorConfig config, SignInState state, IdentityProvider idp)
    {
        var form = await request.ReadFormAsync();
        var grant = form["grant_type"].ToString();
        var clientId = form["client_id"].ToString();
        if (clientId != config.CliClientId && clientId != config.SignIn!.PortalClientId)
            return OAuthError("invalid_client", "Unknown client_id.", 401);
        if (!ResourceOk(config, form["resource"])) return OAuthError("invalid_target", $"resource must be {config.PublicUrl}.");
        var now = DateTimeOffset.UtcNow;

        switch (grant)
        {
            case Identity.DeviceGrant:
            {
                if (!state.ByDeviceCode.TryGetValue(form["device_code"].ToString(), out var device) || device.ClientId != clientId)
                    return OAuthError("invalid_grant", "Unknown device_code.");
                JsonObject tokens;
                lock (device)
                {
                    if (device.ExpiresAt <= now) return OAuthError("expired_token", "The device code has expired. Start again.");
                    if (device.Status == "used") return OAuthError("invalid_grant", "The device code has already been used.");
                    if (device.Status == "denied") return OAuthError("access_denied", "The person declined the sign-in.");
                    if (device.Status == "pending")
                    {
                        var tooFast = device.LastPoll is { } last && now - last < TimeSpan.FromSeconds(device.Interval) - TimeSpan.FromMilliseconds(250);
                        device.LastPoll = now;
                        if (tooFast)
                        {
                            device.Interval += 5;
                            return OAuthError("slow_down", $"Poll at most every {device.Interval} seconds.");
                        }
                        return OAuthError("authorization_pending", "Waiting for the person to sign in.");
                    }
                    if (device.CodeChallenge is not null && !Identity.PkceOk(device.CodeChallenge, form["code_verifier"]))
                        return OAuthError("invalid_grant", "code_verifier does not match the code_challenge.");
                    device.Status = "used";
                    tokens = device.ProviderTokens!;
                    device.ProviderTokens = null;
                }
                state.ByUserCode.TryRemove(device.UserCode, out _);
                state.ByDeviceCode.TryRemove(device.DeviceCode, out _);
                // spec §7.2: the identity provider's own tokens, unchanged.
                return Results.Json(tokens, Wire.Options);
            }
            case "refresh_token":
            {
                var presented = form["refresh_token"].ToString();
                if (string.IsNullOrEmpty(presented)) return OAuthError("invalid_request", "refresh_token is required.");
                var forward = new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = clientId,
                    ["refresh_token"] = presented,
                };
                if (form["scope"].ToString() is { Length: > 0 } scope) forward["scope"] = scope;
                var (status, body) = await idp.TokenAsync(forward, request.HttpContext.RequestAborted);
                if (body is null) return OAuthError("temporarily_unavailable", "The identity provider did not answer.", 502);
                // Entra keeps the refresh token valid and may not repeat it; hand it back so a client that
                // replaces its cached token wholesale does not lose it (gap G-17).
                if (status == HttpStatusCode.OK && body["refresh_token"] is null) body["refresh_token"] = presented;
                return Results.Json(body, Wire.Options, statusCode: (int)status);
            }
            default:
                return OAuthError("unsupported_grant_type", $"grant_type '{grant}' is not supported by this broker.");
        }
    }
}
