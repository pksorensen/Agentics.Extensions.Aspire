using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>A pending RFC 8628 device authorization.</summary>
public sealed class DeviceAuthorization
{
    public string DeviceCode { get; init; } = "";
    public string UserCode { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string Scope { get; init; } = "";
    public string? CodeChallenge { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public int Interval { get; set; } = 2;
    public DateTimeOffset? LastPoll { get; set; }
    /// <summary><c>pending</c>, <c>approved</c>, <c>denied</c> or <c>used</c>.</summary>
    public string Status { get; set; } = "pending";
    public string? Username { get; set; }
    /// <summary>Brokered sign-in (spec §7.2): the identity provider's token response, handed out once.</summary>
    public JsonObject? ProviderTokens { get; set; }
}

public sealed class AuthorizationCode
{
    public string Code { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string RedirectUri { get; init; } = "";
    public string Scope { get; init; } = "";
    public string CodeChallenge { get; init; } = "";
    public string Username { get; init; } = "";
    public string? Nonce { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>In-memory, short-lived sign-in state. Refresh tokens live in <see cref="PlatformStore"/>.</summary>
public sealed class SignInState
{
    public ConcurrentDictionary<string, DeviceAuthorization> ByDeviceCode { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, DeviceAuthorization> ByUserCode { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, AuthorizationCode> Codes { get; } = new(StringComparer.Ordinal);
    /// <summary>Brokered sign-ins waiting for the identity provider's callback, by <c>state</c>.</summary>
    public ConcurrentDictionary<string, PendingBrokeredLogin> Pending { get; } = new(StringComparer.Ordinal);

    public DeviceAuthorization? FindUserCode(string? userCode) =>
        ByUserCode.TryGetValue(Ids.NormaliseUserCode(userCode), out var d) && d.ExpiresAt > DateTimeOffset.UtcNow && d.Status == "pending" ? d : null;

    /// <summary>The effect of the picker form (and of the demo approval hook).</summary>
    public bool Decide(DeviceAuthorization device, string username, bool approve)
    {
        lock (device)
        {
            if (device.Status != "pending") return false;
            device.Status = approve ? "approved" : "denied";
            device.Username = username;
            return true;
        }
    }
}

/// <summary>
/// The built-in identity source at <c>{platform}/idp</c> (contracts C§3.5): a small OpenID provider for
/// fictional people, offering the device grant (RFC 8628), authorization code + PKCE and refresh.
/// Discovery says <c>brokered: false</c>, so clients find these endpoints through
/// <c>{issuer}/.well-known/openid-configuration</c> (spec §6.4 rule 4).
/// </summary>
internal static class Identity
{
    public const string DeviceGrant = "urn:ietf:params:oauth:grant-type:device_code";

    public static void Map(WebApplication app)
    {
        var idp = app.MapGroup("/idp");
        idp.MapGet("/.well-known/openid-configuration", (EmulatorConfig c) => Results.Json(new JsonObject
        {
            ["issuer"] = c.Issuer,
            ["authorization_endpoint"] = c.Issuer + "/authorize",
            ["token_endpoint"] = c.Issuer + "/token",
            ["device_authorization_endpoint"] = c.Issuer + "/device/code",
            ["jwks_uri"] = c.Issuer + "/jwks",
            ["grant_types_supported"] = new JsonArray(DeviceGrant, "authorization_code", "refresh_token"),
            ["response_types_supported"] = new JsonArray("code"),
            ["subject_types_supported"] = new JsonArray("public"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("none"),
            ["code_challenge_methods_supported"] = new JsonArray("S256"),
            ["authorization_response_iss_parameter_supported"] = true,
            ["scopes_supported"] = new JsonArray("ai.develop", "ai.deploy", "ai.admin", "openid", "profile", "offline_access"),
        }, Wire.Options));
        idp.MapGet("/jwks", (SigningKey key) => Results.Json(key.Jwks(), Wire.Options));
        idp.MapPost("/device/code", DeviceCode).DisableAntiforgery();
        idp.MapGet("/device", DevicePage);
        idp.MapPost("/device", DeviceDecision).DisableAntiforgery();
        idp.MapGet("/authorize", AuthorizePage);
        idp.MapPost("/authorize", AuthorizeDecision).DisableAntiforgery();
        idp.MapPost("/token", Token).DisableAntiforgery();
    }

    private static IResult OAuthError(string error, string description, int status = 400) =>
        Results.Json(new JsonObject { ["error"] = error, ["error_description"] = description }, Wire.Options, statusCode: status);

    /// <summary>The token's scopes: requested ∩ what the person may hold (C§3.5). Non-<c>ai.*</c> scopes pass.</summary>
    internal static (string? AiScope, bool OpenId, string? Error) GrantScopes(string? requested, UserConfig? user)
    {
        var asked = (requested ?? "ai.develop").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var openId = asked.Contains("openid");
        var unknown = asked.FirstOrDefault(s => s is not ("ai.develop" or "ai.deploy" or "ai.admin" or "openid" or "profile" or "offline_access"));
        if (unknown is not null) return (null, openId, $"Unknown scope '{unknown}'.");
        var ai = asked.Where(s => s.StartsWith("ai.", StringComparison.Ordinal)).ToList();
        if (user is not null)
        {
            ai = ai.Where(s => s == "ai.develop" || (s == "ai.admin" && user.Admin)).ToList();
            if (ai.Count == 0) return (null, openId, "None of the requested scopes may be granted to this person.");
        }
        else if (ai.Count == 0) return (null, openId, "Request at least one of ai.develop, ai.admin.");
        return (string.Join(' ', ai.Distinct().Order(StringComparer.Ordinal)), openId, null);
    }

    /// <summary><see cref="GrantScopes"/> for the code grant. The developer tools' client gets no deploy or admin scope
    /// there (spec §8.22): its loopback sign-in can be started by any document that names this issuer, and only the
    /// issuer can refuse a scope such a document asks for. The portal keeps them, and so does this client's device grant,
    /// which administrators' scripts and samples sign in with. That leaves a risk: a hostile host can start a device
    /// sign-in with this public client id and send the browser to <see cref="DevicePage"/>, where neither <c>iss</c> nor
    /// <c>resource</c> helps (spec §17). An administrator who approves it gives that host an admin token. What stops it is
    /// <see cref="DeviceRequest"/>; an operator of a real platform keeps administration on a separate client.</summary>
    private static string? CodeScopeError(EmulatorConfig config, string? clientId, string? requested, UserConfig? user)
    {
        if (clientId == config.CliClientId
            && (requested ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(s => s is "ai.admin" or "ai.deploy") is { } privileged)
            return $"'{privileged}' is not granted to {clientId} with an authorization code. Use the device sign-in.";
        return GrantScopes(requested, user).Error;
    }

    private static bool ResourceOk(EmulatorConfig config, string? resource) =>
        string.IsNullOrEmpty(resource) || Origin.Canonical(resource) == config.PublicUrl;

    private static async Task<IResult> DeviceCode(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        var form = await request.ReadFormAsync();
        var client = config.FindClient(form["client_id"]);
        if (client is null || !client.Allows("device_code")) return OAuthError("invalid_client", "Unknown client or the device grant is not allowed for it.", 401);
        if (!ResourceOk(config, form["resource"])) return OAuthError("invalid_target", $"resource must be {config.PublicUrl}.");
        var (scope, _, scopeError) = GrantScopes(form["scope"], null);
        if (scopeError is not null) return OAuthError("invalid_scope", scopeError);
        string? challenge = form["code_challenge"];
        if (!string.IsNullOrEmpty(challenge) && form["code_challenge_method"] != "S256")
            return OAuthError("invalid_request", "Only code_challenge_method=S256 is supported.");

        string userCode;
        do userCode = Ids.UserCode(); while (state.ByUserCode.ContainsKey(userCode));
        var device = new DeviceAuthorization
        {
            DeviceCode = Ids.Random(32), UserCode = userCode, ClientId = client.ClientId,
            Scope = form["scope"].ToString() is { Length: > 0 } s ? s : "ai.develop",
            CodeChallenge = string.IsNullOrEmpty(challenge) ? null : challenge,
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(600),
        };
        state.ByDeviceCode[device.DeviceCode] = device;
        state.ByUserCode[device.UserCode] = device;
        return Results.Json(new JsonObject
        {
            ["device_code"] = device.DeviceCode,
            ["user_code"] = device.UserCode,
            ["verification_uri"] = config.Issuer + "/device",
            ["verification_uri_complete"] = config.Issuer + "/device?user_code=" + device.UserCode,
            ["expires_in"] = 600,
            ["interval"] = device.Interval,
        }, Wire.Options);
    }

    private static async Task<IResult> Token(HttpRequest request, EmulatorConfig config, SignInState state,
        PlatformStore store, TokenService tokens)
    {
        var form = await request.ReadFormAsync();
        var grant = form["grant_type"].ToString();
        var client = config.FindClient(form["client_id"]);
        if (client is null) return OAuthError("invalid_client", "Unknown client_id.", 401);
        if (!ResourceOk(config, form["resource"])) return OAuthError("invalid_target", $"resource must be {config.PublicUrl}.");
        var now = DateTimeOffset.UtcNow;

        switch (grant)
        {
            case DeviceGrant:
            {
                if (!client.Allows("device_code")) return OAuthError("unauthorized_client", "The device grant is not allowed for this client.");
                if (!state.ByDeviceCode.TryGetValue(form["device_code"].ToString(), out var device) || device.ClientId != client.ClientId)
                    return OAuthError("invalid_grant", "Unknown device_code.");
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
                        return OAuthError("authorization_pending", "Waiting for the person to approve.");
                    }
                    if (device.CodeChallenge is not null && !PkceOk(device.CodeChallenge, form["code_verifier"]))
                        return OAuthError("invalid_grant", "code_verifier does not match the code_challenge.");
                    device.Status = "used";
                }
                state.ByUserCode.TryRemove(device.UserCode, out _);
                var user = config.FindUser(device.Username);
                if (user is null) return OAuthError("invalid_grant", "The approving person is unknown.");
                var (scope, openId, error) = GrantScopes(device.Scope, user);
                if (error is not null) return OAuthError("invalid_scope", error);
                return Issue(config, store, tokens, user, client.ClientId, scope!, openId, null, refresh: null, now);
            }
            case "authorization_code":
            {
                if (!client.Allows("authorization_code")) return OAuthError("unauthorized_client", "The code grant is not allowed for this client.");
                if (!state.Codes.TryRemove(form["code"].ToString(), out var code) || code.ClientId != client.ClientId || code.ExpiresAt <= now)
                    return OAuthError("invalid_grant", "Unknown, used or expired code.");
                if (code.RedirectUri != form["redirect_uri"].ToString()) return OAuthError("invalid_grant", "redirect_uri does not match.");
                if (string.IsNullOrEmpty(form["code_verifier"])) return OAuthError("invalid_request", "code_verifier is required.");
                if (!PkceOk(code.CodeChallenge, form["code_verifier"])) return OAuthError("invalid_grant", "code_verifier does not match the code_challenge.");
                var user = config.FindUser(code.Username);
                if (user is null) return OAuthError("invalid_grant", "The person is unknown.");
                var (scope, openId, error) = GrantScopes(code.Scope, user);
                if (error is not null) return OAuthError("invalid_scope", error);
                return Issue(config, store, tokens, user, client.ClientId, scope!, openId, code.Nonce, refresh: null, now);
            }
            case "refresh_token":
            {
                if (!client.Allows("refresh_token")) return OAuthError("unauthorized_client", "Refresh is not allowed for this client.");
                var presented = form["refresh_token"].ToString();
                var hash = Ids.Sha256Hex(presented);
                RefreshTokenRecord? record;
                lock (store.Gate) record = store.Doc.RefreshTokens.FirstOrDefault(r => r.Hash == hash);
                if (record is null || record.ClientId != client.ClientId || record.ExpiresAt <= now)
                    return OAuthError("invalid_grant", "The refresh token is unknown, expired or for another client.");
                var user = config.FindUser(record.Username);
                if (user is null) return OAuthError("invalid_grant", "The person is unknown.");
                var scope = record.Scope;
                if (form["scope"].ToString() is { Length: > 0 } narrower)
                {
                    var held = scope.Split(' ').ToHashSet();
                    var asked = narrower.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(s => s.StartsWith("ai.", StringComparison.Ordinal)).ToList();
                    if (asked.Any(s => !held.Contains(s))) return OAuthError("invalid_scope", "A refresh cannot widen the scope.");
                    if (asked.Count > 0) scope = string.Join(' ', asked);
                }
                var (granted, _, error) = GrantScopes(scope, user);
                if (error is not null) return OAuthError("invalid_scope", error);
                return Issue(config, store, tokens, user, client.ClientId, granted!, false, null, refresh: presented, now);
            }
            default:
                return OAuthError("unsupported_grant_type", $"grant_type '{grant}' is not supported.");
        }
    }

    internal static bool PkceOk(string challenge, string? verifier)
    {
        if (string.IsNullOrEmpty(verifier)) return false;
        var computed = Ids.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    /// <summary>Access token (1 h) plus a refresh token that is not rotated (gap G-17).</summary>
    private static IResult Issue(EmulatorConfig config, PlatformStore store, TokenService tokens, UserConfig user,
        string clientId, string scope, bool openId, string? nonce, string? refresh, DateTimeOffset now)
    {
        if (refresh is null)
        {
            refresh = "aipr_" + Ids.Random(32);
            lock (store.Gate)
            {
                store.Doc.RefreshTokens.RemoveAll(r => r.ExpiresAt <= now);
                store.Doc.RefreshTokens.Add(new RefreshTokenRecord
                {
                    Hash = Ids.Sha256Hex(refresh), Username = user.Username, ClientId = clientId, Scope = scope,
                    ExpiresAt = now.Add(TokenService.RefreshLifetime),
                });
                store.Save();
            }
        }
        var body = new JsonObject
        {
            ["access_token"] = tokens.AccessToken(user, clientId, scope, now),
            ["token_type"] = "Bearer",
            ["expires_in"] = TokenService.AccessTokenSeconds,
            ["refresh_token"] = refresh,
            ["scope"] = scope,
        };
        if (openId) body["id_token"] = tokens.IdToken(user, clientId, now, nonce);
        return Results.Json(body, Wire.Options, statusCode: 200);
    }

    // ---- pages ----

    private static string H(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>The platform's own sign-in pages. Always light: the pages are read in a browser whose
    /// colour scheme is the person's, and a dark list of names read as broken (gap G-09).</summary>
    internal static IResult Page(EmulatorConfig config, string title, string body, int status = 200, bool demo = true)
    {
        var b = config.Branding;
        var accent = PageBrandingConfig.Color(b?.AccentColor) ?? "#2f5d8a";
        var bgColor = PageBrandingConfig.Color(b?.BackgroundColor);
        var bgImage = PageBrandingConfig.Image(b?.BackgroundImage);
        var logo = PageBrandingConfig.Image(b?.Logo);
        var note = b?.Note is { Length: > 0 } n ? n.Trim() : null;
        var backdrop = (bgColor ?? "#f6f7f9") + (bgImage is null ? "" : $" url(\"{bgImage}\") center / cover no-repeat");
        var branded = bgColor is not null || bgImage is not null;
        return Results.Content($$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>{{H(title)}} · {{H(config.Platform.Name)}}</title>
        <style>
          :root { color-scheme: light; --fg:#1b1f24; --bg:#f6f7f9; --card:#fff; --line:#d8dde3; --accent:{{accent}}; --muted:#5b6470; }
          html { background: var(--bg); }
          body { font: 16px/1.5 system-ui, sans-serif; color: var(--fg); margin: 0; min-height: 100vh; box-sizing: border-box;
                 background: {{backdrop}}; display: flex; flex-direction: column; align-items: center; justify-content: center; padding: 2rem 1rem; }
          main { width: 100%; max-width: 30rem; box-sizing: border-box; background: var(--card); border: 1px solid var(--line); border-radius: 12px;
                 padding: 1.75rem 2rem; {{(branded ? "box-shadow: 0 12px 40px rgba(0,0,0,.18); border-color: transparent;" : "")}} }
          .logo { display: block; max-height: 34px; max-width: 70%; margin: 0 0 1.1rem; }
          h1 { font-size: 1.35rem; margin: 0 0 .25rem; } .muted { color: var(--muted); font-size: .9rem; }
          a { color: var(--accent); }
          .demo { margin: 1rem 0; padding: .5rem .75rem; border-left: 3px solid var(--accent); font-size: .9rem; }
          .warn { margin: 1rem 0; padding: .6rem .75rem; border: 1px solid #c77700; border-radius: 8px; background: #fff6e5; }
          code.uc { font-size: 1.5rem; letter-spacing: .14em; font-weight: 600; }
          button { display: block; width: 100%; text-align: left; margin: .5rem 0; padding: .7rem .9rem; border-radius: 8px;
                   border: 1px solid var(--line); background: transparent; color: inherit; font: inherit; cursor: pointer; }
          button:hover { border-color: var(--accent); } button.deny { text-align: center; color: var(--muted); border-color: transparent; }
          button.primary { text-align: center; background: var(--accent); border-color: var(--accent); color: #fff; font-weight: 600; }
          button.primary:hover { filter: brightness(.92); }
          input[type=text] { color: var(--fg); background: #fff; border: 1px solid var(--line); border-radius: 8px; }
          input[type=text] { font: inherit; font-size: 1.2rem; letter-spacing: .1em; padding: .5rem; width: 100%; box-sizing: border-box; text-transform: uppercase; }
          input[type=text]:focus { outline: 2px solid var(--accent); outline-offset: 1px; }
          .who { font-weight: 600; } .tag { font-size: .8rem; color: var(--muted); }
          .note { margin: 1.1rem 0 0; font-size: .85rem; color: var(--muted); text-align: center; }
          .note.pill { background: rgba(255,255,255,.9); color: #3b4048; padding: .3rem .9rem; border-radius: 999px; }
        </style></head>
        <body><main>
        {{(logo is null ? "" : $"<img class=\"logo\" src=\"{logo}\" alt=\"{H(config.Platform.Name)}\">")}}
        <h1>{{H(title)}}</h1>
        <p class="muted">{{H(config.Platform.Name)}} · {{H(config.Platform.Operator)}}</p>
        {{(demo ? "<p class=\"demo\" data-aip-demo-signin=\"1\">Demo sign-in, fictional people only.</p>" : "")}}
        {{body}}
        </main>
        {{(note is null ? "" : $"<p class=\"note{(branded ? " pill" : "")}\" data-aip-page-note=\"1\">{H(note)}</p>")}}
        </body></html>
        """, "text/html; charset=utf-8", statusCode: status);
    }

    private static string Picker(EmulatorConfig config, string hidden) =>
        string.Concat(config.Users.Select(u => $"""
            <form method="post">{hidden}<input type="hidden" name="username" value="{H(u.Username)}"><input type="hidden" name="decision" value="approve">
            <button type="submit" data-username="{H(u.Username)}"><span class="who">{H(u.Name)}</span><br><span class="tag">{H(u.Username)}{(u.Admin ? " · platform admin" : "")}</span></button></form>
            """));

    /// <summary>Who asks for what on a device page, and when to stop (spec §8.22). Anyone can start a device sign-in with a
    /// public client id and send somebody the link, so this text is what protects the person.</summary>
    internal static string DeviceRequest(DeviceAuthorization device) => $"""
        <p><strong>{H(device.ClientId)}</strong> asks to sign in as you, with the scopes <code>{H(device.Scope)}</code>.</p>
        <p class="warn" role="note"><strong>If you did not start a device sign-in yourself, stop here and deny it.</strong>
        Whoever sent you to this page would get access in your name.</p>
        """;

    private static IResult DevicePage(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        string? userCode = request.Query["user_code"];
        if (string.IsNullOrEmpty(userCode))
            return Page(config, "Sign in a device", """
                <form method="get"><p>Enter the code your terminal shows.</p>
                <input type="text" name="user_code" autocomplete="off" placeholder="BCDF-GHJK" autofocus>
                <button type="submit">Continue</button></form>
                """);
        var device = state.FindUserCode(userCode);
        if (device is null)
            return Page(config, "Code not found", "<p>The code is unknown, used or expired. Start the sign-in again in your terminal.</p><p><a href=\"device\">Enter another code</a></p>", 404);
        var hidden = $"<input type=\"hidden\" name=\"user_code\" value=\"{H(device.UserCode)}\">";
        return Page(config, "Sign in a device", $"""
            {DeviceRequest(device)}
            <p>Confirm that your terminal shows this code:</p><p><code class="uc">{H(device.UserCode)}</code></p>
            <p>Continue as:</p>
            {Picker(config, hidden)}
            <form method="post">{hidden}<input type="hidden" name="decision" value="deny"><button class="deny" type="submit">This is not my code — deny</button></form>
            """);
    }

    private static async Task<IResult> DeviceDecision(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        var form = await request.ReadFormAsync();
        var device = state.FindUserCode(form["user_code"]);
        if (device is null) return Page(config, "Code not found", "<p>The code is unknown, used or expired.</p>", 404);
        var approve = form["decision"] == "approve";
        var user = config.FindUser(form["username"]);
        if (approve && user is null) return Page(config, "Unknown person", "<p>Pick one of the listed people.</p>", 422);
        state.Decide(device, user?.Username ?? "", approve);
        return approve
            ? Page(config, "Signed in", $"<p>You are signed in as <span class=\"who\">{H(user!.Name)}</span>. Return to your terminal.</p>")
            : Page(config, "Sign-in denied", "<p>The device was not signed in. You can close this page.</p>");
    }

    private static (ClientConfig? Client, string? Error) CheckAuthorize(EmulatorConfig config, string? clientId, string? redirectUri)
    {
        var client = config.FindClient(clientId);
        if (client is null || !client.Allows("authorization_code")) return (null, "Unknown client, or it may not use the code grant.");
        if (string.IsNullOrEmpty(redirectUri) || !client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
            return (null, "redirect_uri is not registered for this client.");
        return (client, null);
    }

    private static string WithQuery(string uri, params (string Key, string? Value)[] pairs)
    {
        var sb = new StringBuilder(uri);
        var sep = uri.Contains('?') ? '&' : '?';
        foreach (var (k, v) in pairs.Where(p => p.Value is not null))
        {
            sb.Append(sep).Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v!));
            sep = '&';
        }
        return sb.ToString();
    }

    private static IResult AuthorizePage(HttpRequest request, EmulatorConfig config)
    {
        var q = request.Query;
        var (_, error) = CheckAuthorize(config, q["client_id"], q["redirect_uri"]);
        if (error is not null) return Page(config, "Sign-in error", $"<p>{H(error)}</p>", 400);
        string redirect = q["redirect_uri"]!;
        if (q["response_type"] != "code")
            return Results.Redirect(WithQuery(redirect, ("error", "unsupported_response_type"), ("state", q["state"]), ("iss", config.Issuer)));
        if (string.IsNullOrEmpty(q["code_challenge"]) || q["code_challenge_method"] != "S256")
            return Results.Redirect(WithQuery(redirect, ("error", "invalid_request"), ("error_description", "PKCE with S256 is required."), ("state", q["state"]), ("iss", config.Issuer)));
        if (!ResourceOk(config, q["resource"]))
            return Results.Redirect(WithQuery(redirect, ("error", "invalid_target"), ("state", q["state"]), ("iss", config.Issuer)));
        if (CodeScopeError(config, q["client_id"], q["scope"], null) is { } scopeError)
            return Results.Redirect(WithQuery(redirect, ("error", "invalid_scope"), ("error_description", scopeError), ("state", q["state"]), ("iss", config.Issuer)));

        var hidden = string.Concat(new[] { "client_id", "redirect_uri", "scope", "state", "code_challenge", "code_challenge_method", "resource", "nonce" }
            .Where(k => !string.IsNullOrEmpty(q[k]))
            .Select(k => $"<input type=\"hidden\" name=\"{k}\" value=\"{H(q[k])}\">"));
        return Page(config, "Sign in", $"""
            <p>Sign in to <strong>{H(config.Platform.Name)}</strong> as:</p>
            {Picker(config, hidden)}
            """);
    }

    private static async Task<IResult> AuthorizeDecision(HttpRequest request, EmulatorConfig config, SignInState state)
    {
        var form = await request.ReadFormAsync();
        var (client, error) = CheckAuthorize(config, form["client_id"], form["redirect_uri"]);
        if (error is not null) return Page(config, "Sign-in error", $"<p>{H(error)}</p>", 400);
        string redirect = form["redirect_uri"]!;
        var user = config.FindUser(form["username"]);
        if (user is null) return Page(config, "Unknown person", "<p>Pick one of the listed people.</p>", 422);
        if (string.IsNullOrEmpty(form["code_challenge"]) || form["code_challenge_method"] != "S256")
            return Results.Redirect(WithQuery(redirect, ("error", "invalid_request"), ("state", form["state"]), ("iss", config.Issuer)));
        if (CodeScopeError(config, client!.ClientId, form["scope"], user) is { } scopeError)
            return Results.Redirect(WithQuery(redirect, ("error", "invalid_scope"), ("error_description", scopeError), ("state", form["state"]), ("iss", config.Issuer)));
        var code = new AuthorizationCode
        {
            Code = Ids.Random(32), ClientId = client!.ClientId, RedirectUri = redirect,
            Scope = form["scope"].ToString() is { Length: > 0 } s ? s : "ai.develop",
            CodeChallenge = form["code_challenge"]!, Username = user.Username,
            Nonce = string.IsNullOrEmpty(form["nonce"]) ? null : form["nonce"].ToString(),
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        state.Codes[code.Code] = code;
        return Results.Redirect(WithQuery(redirect, ("code", code.Code), ("state", form["state"]), ("iss", config.Issuer)));
    }
}
