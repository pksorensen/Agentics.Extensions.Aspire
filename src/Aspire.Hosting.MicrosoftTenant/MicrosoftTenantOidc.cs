using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Aspire.Hosting.MicrosoftTenant.Emulator;

/// <summary>
/// The sign-in half of the tenant emulator: enough OpenID Connect for a real
/// OIDC client library to complete an authorization-code flow against it.
///
/// What this deliberately is not: there is no password, no multi-factor prompt,
/// no consent screen and no conditional access. Signing in means picking a name
/// off a list. The point is to exercise *the application's* handling of an
/// identity — the roles claim, the object id, first-sign-in binding — without a
/// directory, a tenant administrator or a client secret that has to stay secret.
/// </summary>
public static class MicrosoftTenantOidc
{
    // Ten minutes is the Entra authorization-code lifetime. Nothing here depends
    // on the number; matching it means a test that sits on a breakpoint fails
    // the same way against both.
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);

    internal static IEndpointRouteBuilder MapOidc(this IEndpointRouteBuilder endpoints)
    {
        // Auth.js composes the discovery address by *string concatenation* —
        // `${issuer}/.well-known/openid-configuration` — so the document has to
        // sit directly under the issuer path. Entra also answers the tenant-root
        // form, and so do we, because half the OIDC libraries in the world use
        // one and half use the other.
        endpoints.MapGet("/{tenantId}/v2.0/.well-known/openid-configuration", Discovery);
        endpoints.MapGet("/{tenantId}/.well-known/openid-configuration", Discovery);
        endpoints.MapGet("/{tenantId}/discovery/v2.0/keys", Keys);

        endpoints.MapGet("/{tenantId}/oauth2/v2.0/authorize", AuthorizePage);
        endpoints.MapPost("/{tenantId}/oauth2/v2.0/authorize", AuthorizeSubmit);

        endpoints.MapGet("/{tenantId}/oauth2/v2.0/logout", Logout);
        endpoints.MapGet("/{tenantId}/openid/userinfo", UserInfo);
        endpoints.MapPost("/{tenantId}/openid/userinfo", UserInfo);

        return endpoints;
    }

    // ------------------------------------------------------------------
    // Metadata
    // ------------------------------------------------------------------

    private static IResult Discovery(string tenantId, HttpRequest request, MicrosoftTenantState tenant)
    {
        if (!tenant.IsThisTenant(tenantId)) return TenantNotFound(tenantId);

        var authority = tenant.Authority(request);
        return Results.Json(new
        {
            issuer = tenant.Issuer(request),
            authorization_endpoint = $"{authority}/oauth2/v2.0/authorize",
            token_endpoint = $"{authority}/oauth2/v2.0/token",
            jwks_uri = $"{authority}/discovery/v2.0/keys",
            userinfo_endpoint = $"{authority}/openid/userinfo",
            end_session_endpoint = $"{authority}/oauth2/v2.0/logout",
            response_modes_supported = new[] { "query", "fragment", "form_post" },
            response_types_supported = new[] { "code", "id_token", "code id_token" },
            grant_types_supported = new[] { "authorization_code", "client_credentials", "refresh_token" },
            subject_types_supported = new[] { "pairwise" },
            id_token_signing_alg_values_supported = new[] { "RS256" },
            scopes_supported = new[] { "openid", "profile", "email", "offline_access" },
            token_endpoint_auth_methods_supported = new[] { "client_secret_post", "client_secret_basic", "none" },
            code_challenge_methods_supported = new[] { "S256", "plain" },
            claims_supported = new[]
            {
                "sub", "oid", "tid", "iss", "aud", "exp", "iat", "nbf", "nonce",
                "name", "email", "preferred_username", "roles", "ver",
            },
        });
    }

    private static IResult Keys(string tenantId, MicrosoftTenantState tenant) =>
        tenant.IsThisTenant(tenantId)
            ? Results.Json(new { keys = new[] { tenant.SigningKey.PublicJwk() } })
            : TenantNotFound(tenantId);

    // ------------------------------------------------------------------
    // The sign-in page
    // ------------------------------------------------------------------

    private static IResult AuthorizePage(string tenantId, HttpRequest request, MicrosoftTenantState tenant)
    {
        if (!tenant.IsThisTenant(tenantId)) return TenantNotFound(tenantId);

        var clientId = request.Query["client_id"].ToString();
        if (string.IsNullOrWhiteSpace(clientId) || !tenant.KnowsClient(clientId))
            return OAuthError("unauthorized_client", $"AADSTS700016: application '{clientId}' not found in this tenant");

        var redirectUri = request.Query["redirect_uri"].ToString();
        if (string.IsNullOrWhiteSpace(redirectUri))
            return OAuthError("invalid_request", "AADSTS900971: no redirect_uri");

        // There is no session here to be silent with — every sign-in is a pick
        // off the list — so a silent request (MSAL's hidden iframe) is answered
        // the way Entra answers one without a session, instead of rendering a
        // page nobody will ever see and leaving the caller to time out.
        if (string.Equals(request.Query["prompt"].ToString(), "none", StringComparison.OrdinalIgnoreCase))
            return RedirectWithParameters(request, redirectUri, new()
            {
                ["error"] = "login_required",
                ["error_description"] = "AADSTS50058: the emulator keeps no sign-in session; an interactive sign-in is required",
            });

        return Results.Content(SignInPage(tenant, request), "text/html; charset=utf-8");
    }

    private static async Task<IResult> AuthorizeSubmit(
        string tenantId,
        HttpRequest request,
        MicrosoftTenantState tenant)
    {
        if (!tenant.IsThisTenant(tenantId)) return TenantNotFound(tenantId);

        var query = request.Query;
        var clientId = query["client_id"].ToString();
        var redirectUri = query["redirect_uri"].ToString();
        if (string.IsNullOrWhiteSpace(clientId) || !tenant.KnowsClient(clientId))
            return OAuthError("unauthorized_client", $"AADSTS700016: application '{clientId}' not found in this tenant");
        if (string.IsNullOrWhiteSpace(redirectUri))
            return OAuthError("invalid_request", "AADSTS900971: no redirect_uri");

        var form = await request.ReadFormAsync();

        // Two ways in: a seeded identity picked off the list, or an address typed
        // into the box. The second one is what makes "an administrator invites
        // somebody, and then that somebody signs in" testable — the invited
        // person does not exist in the directory until they arrive.
        var user = tenant.ResolveUser(
            objectId: form["subject"].ToString(),
            email: form["email"].ToString(),
            displayName: form["displayName"].ToString(),
            roles: form["roles"].Select(r => r ?? string.Empty).Where(r => r.Length > 0).ToArray());

        if (user is null)
            return Results.Content(SignInPage(tenant, request, error: "Pick a person, or type an email address."),
                "text/html; charset=utf-8");

        var code = tenant.Codes.Issue(new AuthorizationCode(
            ClientId: clientId,
            RedirectUri: redirectUri,
            Subject: user.ObjectId,
            Nonce: query["nonce"].ToString(),
            CodeChallenge: query["code_challenge"].ToString(),
            CodeChallengeMethod: query["code_challenge_method"].ToString(),
            Scope: query["scope"].ToString(),
            ExpiresAt: DateTimeOffset.UtcNow + CodeLifetime));

        return RedirectWithParameters(request, redirectUri, new() { ["code"] = code });
    }

    /// <summary>
    /// Send the authorization response back the way the client asked for it.
    ///
    /// <c>response_mode</c> matters: MSAL.js defaults to <c>fragment</c> and reads
    /// only <c>location.hash</c> on its redirect page, so a code in the query is a
    /// sign-in that silently never completes. <c>form_post</c> is the third mode
    /// Entra supports; it is answered with the self-submitting form Entra uses.
    /// </summary>
    private static IResult RedirectWithParameters(
        HttpRequest request,
        string redirectUri,
        Dictionary<string, string> parameters)
    {
        var state = request.Query["state"].ToString();
        if (!string.IsNullOrEmpty(state)) parameters["state"] = state;

        var mode = request.Query["response_mode"].ToString().ToLowerInvariant();
        if (mode == "form_post")
        {
            var fields = string.Concat(parameters.Select(p =>
                $"<input type=\"hidden\" name=\"{WebUtility.HtmlEncode(p.Key)}\" value=\"{WebUtility.HtmlEncode(p.Value)}\">"));
            return Results.Content(
                $"<!doctype html><html><body onload=\"document.forms[0].submit()\">"
                + $"<form method=\"post\" action=\"{WebUtility.HtmlEncode(redirectUri)}\">{fields}"
                + "<noscript><button type=\"submit\">Continue</button></noscript></form></body></html>",
                "text/html; charset=utf-8");
        }

        var encoded = string.Join("&", parameters.Select(p =>
            $"{WebUtility.UrlEncode(p.Key)}={WebUtility.UrlEncode(p.Value)}"));
        var destination = new UriBuilder(redirectUri);

        if (mode == "fragment")
        {
            destination.Fragment = encoded;
        }
        else
        {
            var existing = string.IsNullOrEmpty(destination.Query) ? string.Empty : destination.Query.TrimStart('?') + "&";
            destination.Query = existing + encoded;
        }

        return Results.Redirect(destination.Uri.ToString());
    }

    // ------------------------------------------------------------------
    // Tokens
    // ------------------------------------------------------------------

    internal static IResult ExchangeCode(
        HttpRequest request,
        IFormCollection form,
        MicrosoftTenantState tenant,
        string clientId,
        bool publicClient = false)
    {
        var code = form["code"].ToString();
        if (!tenant.Codes.TryRedeem(code, out var grant))
            return OAuthError("invalid_grant", "AADSTS70008: the authorization code is expired or already used");

        if (!string.Equals(grant.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            return OAuthError("invalid_grant", "AADSTS50148: the code was issued to a different client");

        var redirectUri = form["redirect_uri"].ToString();
        if (!string.IsNullOrEmpty(redirectUri) &&
            !string.Equals(redirectUri, grant.RedirectUri, StringComparison.OrdinalIgnoreCase))
            return OAuthError("invalid_grant", "AADSTS50011: redirect_uri does not match the one on the request");

        // Entra requires PKCE of every SPA redemption; without a secret, the
        // verifier is the only proof the redeemer is the one who asked.
        if (publicClient && string.IsNullOrEmpty(grant.CodeChallenge))
            return OAuthError("invalid_grant", "AADSTS9002325: Proof Key for Code Exchange is required for cross-origin authorization code redemption");

        if (!PkceHolds(grant, form["code_verifier"].ToString()))
            return OAuthError("invalid_grant", "AADSTS501481: the code_verifier does not match the code_challenge");

        var user = tenant.FindUser(grant.Subject);
        if (user is null)
            return OAuthError("invalid_grant", "AADSTS50034: the account no longer exists in this tenant");

        var now = DateTimeOffset.UtcNow;
        var issuer = tenant.Issuer(request);

        // `tid` is withheld over plain http, and only over plain http.
        //
        // Auth.js (`@auth/core` 0.41.3, lib/actions/callback/oauth/callback.js)
        // carries a conformance branch for the `microsoft-entra-id` provider:
        // when the id_token has a string `tid`, it re-runs OIDC discovery against
        // the tenant the token names, to follow a user home from `common`. That
        // second `discoveryRequest` is issued *without* `allowInsecureRequests`,
        // which the first one sets — so oauth4webapi's `checkProtocol` throws
        // "only requests to HTTPS are allowed" and every sign-in dies at the
        // callback. Nothing an application can pass in reaches it: the flag lives
        // behind a private `Symbol("conform-internal")`, and the check runs before
        // any `customFetch`.
        //
        // Over https the claim is emitted exactly as Entra emits it, so a
        // consumer that reads `tid` — or that re-discovers, as Auth.js does —
        // behaves identically to production. The deviation is scoped to the one
        // configuration where the alternative is that nothing works at all, and
        // disappears on its own the day this emulator serves TLS.
        //
        // MSAL.js has no such branch, so a tenant that serves one sets
        // AlwaysEmitTenantIdClaim and gets the claim over http as well.
        var emitTenantIdClaim = EmitsTenantId(tenant, issuer);

        var accessToken = tenant.SigningKey.Sign(AccessClaims(tenant, user, clientId, grant.Scope, issuer, now));

        var idClaims = new Dictionary<string, object?>
        {
            ["iss"] = issuer,
            ["aud"] = clientId,
            ["sub"] = user.ObjectId,
            ["oid"] = user.ObjectId,
            ["ver"] = "2.0",
            ["name"] = user.DisplayName,
            ["email"] = user.Email,
            ["preferred_username"] = user.Email,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(),
        };
        // Entra omits `roles` entirely when the account holds none. Emitting an
        // empty array instead would let an application that reads `roles?.length`
        // pass here and fail against the real directory.
        if (user.Roles.Count > 0) idClaims["roles"] = user.Roles;
        if (emitTenantIdClaim) idClaims["tid"] = tenant.TenantId;
        if (!string.IsNullOrEmpty(grant.Nonce)) idClaims["nonce"] = grant.Nonce;

        tenant.Sessions[accessToken] = user.ObjectId;

        var response = new Dictionary<string, object?>
        {
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)TokenLifetime.TotalSeconds,
            ["scope"] = string.IsNullOrEmpty(grant.Scope) ? "openid profile email" : grant.Scope,
            ["access_token"] = accessToken,
            ["id_token"] = tenant.SigningKey.Sign(idClaims),
        };
        AddClientInfo(response, form, tenant, user);
        if (Scopes(grant.Scope).Contains("offline_access"))
        {
            response["refresh_token"] = tenant.RefreshTokens.Issue(new RefreshGrant(
                clientId,
                user.ObjectId,
                grant.Scope,
                DateTimeOffset.UtcNow.AddDays(30)));
        }

        return Results.Json(response);
    }

    internal static IResult ExchangeRefreshToken(
        HttpRequest request,
        IFormCollection form,
        MicrosoftTenantState tenant,
        string clientId)
    {
        if (!tenant.RefreshTokens.TryUse(form["refresh_token"].ToString(), out var grant))
            return OAuthError("invalid_grant", "AADSTS700082: the refresh token is expired or invalid");
        if (!string.Equals(grant.ClientId, clientId, StringComparison.OrdinalIgnoreCase))
            return OAuthError("invalid_grant", "AADSTS50148: the refresh token was issued to a different client");

        var user = tenant.FindUser(grant.Subject);
        if (user is null)
            return OAuthError("invalid_grant", "AADSTS50034: the account no longer exists in this tenant");

        var now = DateTimeOffset.UtcNow;
        var issuer = tenant.Issuer(request);
        // A refresh may ask for a different resource than the original grant did —
        // MSAL renews an API token this way — so the requested scope wins when sent.
        var scope = form["scope"].ToString();
        if (string.IsNullOrWhiteSpace(scope)) scope = grant.Scope;

        var accessToken = tenant.SigningKey.Sign(AccessClaims(tenant, user, clientId, scope, issuer, now));
        tenant.Sessions[accessToken] = user.ObjectId;
        var response = new Dictionary<string, object?>
        {
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)TokenLifetime.TotalSeconds,
            ["scope"] = scope,
            ["access_token"] = accessToken,
        };
        AddClientInfo(response, form, tenant, user);
        return Results.Json(response);
    }

    private static bool EmitsTenantId(MicrosoftTenantState tenant, string issuer) =>
        tenant.AlwaysEmitTenantIdClaim || issuer.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The claims of an access token, shaped by what it was requested for.
    ///
    /// Entra decides the audience from the scope: <c>api://{app}/access</c> mints
    /// a token for that application, anything else (or nothing) one for Microsoft
    /// Graph. A token for a seeded application carries the person's app roles and
    /// <c>scp</c> as the bare scope names, the way an API registered in the tenant
    /// sees them; a Graph token carries neither roles nor a custom audience.
    /// </summary>
    private static Dictionary<string, object?> AccessClaims(
        MicrosoftTenantState tenant,
        MicrosoftTenantUser user,
        string clientId,
        string scope,
        string issuer,
        DateTimeOffset now)
    {
        var scopes = Scopes(scope);
        string? ResourceOfScope(string s) => ResourceOf(s) ?? tenant.Workloads.FindApiByScope(s)?.AppIdUri;
        var resource = scopes
            .Select(ResourceOfScope)
            .FirstOrDefault(r => r is not null);

        var claims = new Dictionary<string, object?>
        {
            ["iss"] = issuer,
            ["aud"] = resource ?? "00000003-0000-0000-c000-000000000000", // Microsoft Graph, as Entra does
            ["sub"] = user.ObjectId,
            ["oid"] = user.ObjectId,
            ["appid"] = clientId,
            ["azp"] = clientId,
            ["ver"] = "2.0",
            ["name"] = user.DisplayName,
            ["preferred_username"] = user.Email,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(),
        };

        if (resource is null)
        {
            claims["scp"] = string.IsNullOrEmpty(scope) ? "openid profile email" : scope;
        }
        else
        {
            var names = scopes
                .Where(s => string.Equals(ResourceOfScope(s), resource, StringComparison.OrdinalIgnoreCase))
                .Select(s => s[(resource.Length + 1)..])
                .Where(s => s.Length > 0 && s != ".default")
                .ToArray();
            if (names.Length > 0) claims["scp"] = string.Join(' ', names);

            // As with the id_token: absent rather than empty when there are none.
            if (user.Roles.Count > 0) claims["roles"] = user.Roles;
        }

        if (EmitsTenantId(tenant, issuer)) claims["tid"] = tenant.TenantId;
        return claims;
    }

    /// <summary><c>api://x/access</c> → <c>api://x</c>; anything that is not an
    /// application-URI scope → null.</summary>
    private static string? ResourceOf(string scope)
    {
        if (!scope.StartsWith("api://", StringComparison.OrdinalIgnoreCase)) return null;
        var slash = scope.LastIndexOf('/');
        return slash > "api://".Length ? scope[..slash] : scope;
    }

    /// <summary>
    /// Entra's <c>client_info</c>, sent when the client asks with
    /// <c>client_info=1</c>: base64url JSON of the object id and tenant id. MSAL
    /// builds its home-account id from it and only warns and guesses without it.
    /// </summary>
    private static void AddClientInfo(
        Dictionary<string, object?> response,
        IFormCollection form,
        MicrosoftTenantState tenant,
        MicrosoftTenantUser user)
    {
        if (form["client_info"].ToString() != "1") return;
        response["client_info"] = Base64Url(JsonSerializer.SerializeToUtf8Bytes(
            new { uid = user.ObjectId, utid = tenant.TenantId }));
    }

    private static HashSet<string> Scopes(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static bool PkceHolds(AuthorizationCode grant, string verifier)
    {
        if (string.IsNullOrEmpty(grant.CodeChallenge)) return true;
        if (string.IsNullOrEmpty(verifier)) return false;

        if (string.Equals(grant.CodeChallengeMethod, "plain", StringComparison.OrdinalIgnoreCase))
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(verifier), Encoding.UTF8.GetBytes(grant.CodeChallenge));

        var hashed = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(hashed), Encoding.UTF8.GetBytes(grant.CodeChallenge));
    }

    private static IResult UserInfo(string tenantId, HttpRequest request, MicrosoftTenantState tenant)
    {
        if (!tenant.IsThisTenant(tenantId)) return TenantNotFound(tenantId);

        var header = request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : string.Empty;
        if (token.Length == 0 || !tenant.Sessions.TryGetValue(token, out var subject))
            return Results.Json(new { error = "invalid_token" }, statusCode: 401);

        var user = tenant.FindUser(subject);
        if (user is null) return Results.Json(new { error = "invalid_token" }, statusCode: 401);

        return Results.Json(new
        {
            sub = user.ObjectId,
            oid = user.ObjectId,
            name = user.DisplayName,
            email = user.Email,
            preferred_username = user.Email,
        });
    }

    // ------------------------------------------------------------------
    // Sign-out
    // ------------------------------------------------------------------

    private static IResult Logout(string tenantId, HttpRequest request, MicrosoftTenantState tenant)
    {
        if (!tenant.IsThisTenant(tenantId)) return TenantNotFound(tenantId);

        // There is no browser session at the emulator to end — every sign-in
        // shows the picker — so honouring the redirect *is* the whole job.
        // Unlike Entra we do not validate it against a registered reply URL: the
        // application under test would otherwise have to register its post-logout
        // address twice, once for real and once here.
        var destination = request.Query["post_logout_redirect_uri"].ToString();
        return string.IsNullOrWhiteSpace(destination)
            ? Results.Content(MicrosoftTenantSignInPage.SignedOut(tenant), "text/html; charset=utf-8")
            : Results.Redirect(destination);
    }

    // ------------------------------------------------------------------
    // HTML — the markup lives in MicrosoftTenantSignInPage
    // ------------------------------------------------------------------

    private static string SignInPage(MicrosoftTenantState tenant, HttpRequest request, string? error = null) =>
        MicrosoftTenantSignInPage.Render(tenant, request.Query["client_id"].ToString(), error);

    // ------------------------------------------------------------------

    internal static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static IResult TenantNotFound(string tenantId) =>
        OAuthError("invalid_request", $"AADSTS90002: tenant '{tenantId}' not found");

    private static IResult OAuthError(string error, string description) =>
        Results.Json(new { error, error_description = description }, statusCode: 400);
}

/// <summary>One issued authorization code, redeemable exactly once.</summary>
internal sealed record AuthorizationCode(
    string ClientId,
    string RedirectUri,
    string Subject,
    string Nonce,
    string CodeChallenge,
    string CodeChallengeMethod,
    string Scope,
    DateTimeOffset ExpiresAt);

internal sealed class AuthorizationCodeStore
{
    private readonly ConcurrentDictionary<string, AuthorizationCode> _codes = new(StringComparer.Ordinal);

    public string Issue(AuthorizationCode code)
    {
        var value = MicrosoftTenantOidc.Base64Url(RandomNumberGenerator.GetBytes(32));
        _codes[value] = code;
        Sweep();
        return value;
    }

    /// <summary>Redemption removes the code — replaying one is the attack the
    /// single-use rule exists for, and a test that accidentally replays should
    /// see the same failure a real client would.</summary>
    public bool TryRedeem(string value, out AuthorizationCode code)
    {
        code = default!;
        if (string.IsNullOrEmpty(value) || !_codes.TryRemove(value, out var found)) return false;
        if (found.ExpiresAt <= DateTimeOffset.UtcNow) return false;
        code = found;
        return true;
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _codes)
            if (value.ExpiresAt <= now) _codes.TryRemove(key, out _);
    }
}

internal sealed record RefreshGrant(
    string ClientId,
    string Subject,
    string Scope,
    DateTimeOffset ExpiresAt);

internal sealed class RefreshTokenStore
{
    private readonly ConcurrentDictionary<string, RefreshGrant> _tokens = new(StringComparer.Ordinal);

    public string Issue(RefreshGrant grant)
    {
        var value = MicrosoftTenantOidc.Base64Url(RandomNumberGenerator.GetBytes(48));
        _tokens[value] = grant;
        Sweep();
        return value;
    }

    public bool TryUse(string value, out RefreshGrant grant)
    {
        grant = default!;
        if (string.IsNullOrEmpty(value) || !_tokens.TryGetValue(value, out var found)) return false;
        if (found.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _tokens.TryRemove(value, out _);
            return false;
        }
        grant = found;
        return true;
    }

    private void Sweep()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (key, value) in _tokens)
            if (value.ExpiresAt <= now) _tokens.TryRemove(key, out _);
    }
}

/// <summary>
/// The tenant's token-signing key: RSA, generated on startup and never
/// persisted. A restart rotates it, which invalidates every token the emulator
/// has issued — the same thing a key rollover does, and cheap to reason about
/// because nothing here is meant to outlive the process.
/// </summary>
internal sealed class TenantSigningKey
{
    private readonly RSA _rsa = RSA.Create(2048);

    public string KeyId { get; } = MicrosoftTenantOidc.Base64Url(RandomNumberGenerator.GetBytes(16));

    public object PublicJwk()
    {
        var parameters = _rsa.ExportParameters(includePrivateParameters: false);
        return new
        {
            kty = "RSA",
            use = "sig",
            alg = "RS256",
            kid = KeyId,
            n = MicrosoftTenantOidc.Base64Url(parameters.Modulus!),
            e = MicrosoftTenantOidc.Base64Url(parameters.Exponent!),
        };
    }

    public string Sign(IDictionary<string, object?> claims)
    {
        var header = MicrosoftTenantOidc.Base64Url(JsonSerializer.SerializeToUtf8Bytes(
            new { typ = "JWT", alg = "RS256", kid = KeyId }));
        var payload = MicrosoftTenantOidc.Base64Url(JsonSerializer.SerializeToUtf8Bytes(claims));
        var signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");
        var signature = MicrosoftTenantOidc.Base64Url(
            _rsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        return $"{header}.{payload}.{signature}";
    }
}
