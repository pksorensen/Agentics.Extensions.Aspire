using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Fabric.Emulator.Data;

namespace Fabric.Emulator;

/// <summary>Who is calling: a person or an app, from a bearer token or a portal session.</summary>
/// <remarks>
/// A person's delegated token also carries <c>appid</c> — the client app they signed in through — so an app
/// member is matched by client id only when the caller is the app itself (<see cref="IsApp"/>). Otherwise every
/// user of the KPI app would inherit the app's own role.
/// </remarks>
public sealed record Caller(string? ObjectId, string? Upn, string? AppId, string Name, bool Anonymous = false, bool IsApp = false)
{
    public static readonly Caller Open = new(null, null, null, "Anyone", Anonymous: true);

    public string Display => Upn ?? Name;

    /// <summary>The caller's role in a workspace, or null. Without a tenant everyone is Admin everywhere.</summary>
    public string? RoleIn(Workspace workspace)
    {
        if (Anonymous) return Roles.Admin;
        string? best = null;
        foreach (var m in workspace.Members)
        {
            var match = (m.ObjectId is not null && string.Equals(m.ObjectId, ObjectId, StringComparison.OrdinalIgnoreCase))
                || (Upn is not null && string.Equals(m.Principal, Upn, StringComparison.OrdinalIgnoreCase))
                || (IsApp && AppId is not null && string.Equals(m.Principal, AppId, StringComparison.OrdinalIgnoreCase));
            if (match && Roles.Rank(m.Role) > Roles.Rank(best)) best = Roles.Normalize(m.Role);
        }
        return best;
    }

    public bool CanRead(Workspace w) => Roles.Rank(RoleIn(w)) >= 1;

    public bool CanQuery(Workspace w, Dataset d) => CanRead(w) || PermissionOn(d) is not null;

    /// <summary>A permission on the model itself (Read, Build …), for a caller with no role in its workspace.</summary>
    public string? PermissionOn(Dataset d)
    {
        if (Anonymous) return "ReadReshareExplore";
        return d.Users.FirstOrDefault(u => u.PrincipalType != "Group"
            && ((Upn is not null && string.Equals(u.Identifier, Upn, StringComparison.OrdinalIgnoreCase))
                || (ObjectId is not null && string.Equals(u.Identifier, ObjectId, StringComparison.OrdinalIgnoreCase))
                || (IsApp && AppId is not null && string.Equals(u.Identifier, AppId, StringComparison.OrdinalIgnoreCase))))?.AccessRight;
    }
    public bool CanWrite(Workspace w) => Roles.Rank(RoleIn(w)) >= 2;
}

/// <summary>
/// Validates bearer tokens the way the real service does where it matters for a demo: RS256 signed by the
/// tenant's keys (fetched from its JWKS), not expired, audience the Power BI or Fabric resource. The issuer
/// is not compared, because the tenant emulator derives it from the host it was reached on.
/// </summary>
public sealed class TokenValidator(EmulatorConfig config, IHttpClientFactory clients, ILogger<TokenValidator> log)
{
    public const string ClientName = "tenant";

    public static readonly string[] Audiences =
    [
        "https://analysis.windows.net/powerbi/api",
        "00000009-0000-0000-c000-000000000000",
        "https://api.fabric.microsoft.com",
    ];

    private readonly ConcurrentDictionary<string, RSA> _keys = new(StringComparer.Ordinal);
    private DateTimeOffset _fetched = DateTimeOffset.MinValue;
    private readonly SemaphoreSlim _fetch = new(1, 1);

    public async Task<(Caller? Caller, string? Error)> ValidateAsync(string token)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return (null, "The bearer token is not a JWT.");
        JsonObject header, claims;
        try
        {
            header = JsonNode.Parse(B64Decode(parts[0]))!.AsObject();
            claims = JsonNode.Parse(B64Decode(parts[1]))!.AsObject();
        }
        catch (Exception e) when (e is FormatException or System.Text.Json.JsonException) { return (null, "The bearer token could not be read."); }

        if ((string?)header["alg"] != "RS256") return (null, "The token must be signed with RS256.");
        var kid = (string?)header["kid"] ?? "";
        var key = await KeyAsync(kid);
        if (key is null) return (null, $"The token's signing key '{kid}' is not one of the tenant's keys.");
        var valid = key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), B64DecodeBytes(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (!valid) return (null, "The token's signature is not valid.");

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (claims["exp"] is { } exp && exp.GetValue<long>() < now - 300) return (null, "The token has expired.");
        if (claims["nbf"] is { } nbf && nbf.GetValue<long>() > now + 300) return (null, "The token is not valid yet.");

        var audiences = claims["aud"] switch
        {
            JsonArray a => a.Select(x => (string?)x).ToList(),
            JsonNode n => [(string?)n],
            _ => [],
        };
        if (!audiences.Any(a => a is not null && Audiences.Any(x => string.Equals(x, a.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))))
            return (null, $"The token's audience ({string.Join(", ", audiences)}) is not the Power BI service. Request a token for https://analysis.windows.net/powerbi/api/.default.");

        var upn = (string?)claims["upn"] ?? (string?)claims["preferred_username"] ?? (string?)claims["unique_name"];
        var appId = (string?)claims["appid"] ?? (string?)claims["azp"];
        var isApp = (string?)claims["idtyp"] == "app" || (claims["scp"] is null && upn is null);
        return (new Caller(
            (string?)claims["oid"] ?? (string?)claims["sub"],
            isApp ? null : upn,
            appId,
            (string?)claims["name"] ?? (string?)claims["app_displayname"] ?? (appId is not null && config.AppNames.TryGetValue(appId, out var appName) ? appName : null) ?? upn ?? appId ?? "unknown",
            IsApp: isApp), null);
    }

    private async Task<RSA?> KeyAsync(string kid)
    {
        if (_keys.TryGetValue(kid, out var key)) return key;
        if (DateTimeOffset.UtcNow - _fetched < TimeSpan.FromSeconds(10)) return null;
        await _fetch.WaitAsync();
        try
        {
            if (_keys.TryGetValue(kid, out key)) return key;
            var url = $"{config.BackchannelAuthority}/discovery/v2.0/keys";
            try
            {
                var jwks = JsonNode.Parse(await clients.CreateClient(ClientName).GetStringAsync(url))!;
                foreach (var k in jwks["keys"]?.AsArray() ?? [])
                {
                    if ((string?)k?["kty"] != "RSA" || (string?)k["kid"] is not { } id) continue;
                    var rsa = RSA.Create();
                    rsa.ImportParameters(new RSAParameters { Modulus = B64DecodeBytes((string)k["n"]!), Exponent = B64DecodeBytes((string)k["e"]!) });
                    _keys[id] = rsa;
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
            {
                log.LogWarning("Could not fetch the tenant's keys from {Url}: {Message}", url, e.Message);
            }
            _fetched = DateTimeOffset.UtcNow;
            return _keys.TryGetValue(kid, out key) ? key : null;
        }
        finally { _fetch.Release(); }
    }

    public static string B64Decode(string s) => Encoding.UTF8.GetString(B64DecodeBytes(s));

    public static byte[] B64DecodeBytes(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}

/// <summary>
/// Portal sessions: cookie → person, in memory. A restart signs everyone out. With an apps origin
/// (<see cref="EmulatorConfig.AppsUrl"/>) the apps get sessions of their own there, handed over from the portal's
/// with a one-time code, so no cookie that an app's script can send is ever accepted by the APIs.
/// </summary>
public sealed class Sessions
{
    public const string Cookie = "fabric_emulator_session";
    public const string AppCookie = "fabric_emulator_app_session";
    private readonly ConcurrentDictionary<string, Caller> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Caller> _appSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (Caller Caller, DateTimeOffset Expires)> _handoffs = new(StringComparer.Ordinal);
    public readonly ConcurrentDictionary<string, (string Nonce, string ReturnTo, DateTimeOffset Expires)> Pending = new(StringComparer.Ordinal);

    public Caller? Current(HttpContext http) =>
        http.Request.Cookies.TryGetValue(Cookie, out var id) && _sessions.TryGetValue(id, out var c) ? c : null;

    /// <summary>The app session on the apps origin, or null.</summary>
    public Caller? CurrentApp(HttpContext http) =>
        http.Request.Cookies.TryGetValue(AppCookie, out var id) && _appSessions.TryGetValue(id, out var c) ? c : null;

    public void SignIn(HttpContext http, Caller caller)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _sessions[id] = caller;
        http.Response.Cookies.Append(Cookie, id, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/" });
    }

    public void SignOut(HttpContext http)
    {
        if (http.Request.Cookies.TryGetValue(Cookie, out var id)) _sessions.TryRemove(id, out _);
        http.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/" });
    }

    /// <summary>A code that turns into an app session once, within a minute.</summary>
    public string Handoff(Caller caller)
    {
        foreach (var (k, v) in _handoffs) if (v.Expires < DateTimeOffset.UtcNow) _handoffs.TryRemove(k, out _);
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _handoffs[code] = (caller, DateTimeOffset.UtcNow.AddMinutes(1));
        return code;
    }

    /// <summary>Redeems a handoff code (once) into an app session cookie, bound to /apps on the apps origin.</summary>
    public bool Redeem(HttpContext http, string? code)
    {
        if (code is null || !_handoffs.TryRemove(code, out var h) || h.Expires < DateTimeOffset.UtcNow) return false;
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        _appSessions[id] = h.Caller;
        http.Response.Cookies.Append(AppCookie, id, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Path = "/apps" });
        return true;
    }

    /// <summary>
    /// Whether a portal cookie may stand for its owner on this request: from the portal's own pages (same-origin), typed or
    /// bookmarked (none), a non-browser client (no header), or a plain page navigation. Never from another origin's
    /// script or form — a sibling host such as the apps origin is "same-site", and that is not enough.
    /// </summary>
    public static bool CookieAllowed(HttpContext http)
    {
        var site = http.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site is "" or "same-origin" or "none") return true;
        return http.Request.Headers["Sec-Fetch-Mode"].ToString() == "navigate" && (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method));
    }
}

/// <summary>Resolves the caller of an API request: bearer token first, then a portal session.</summary>
public sealed class Callers(EmulatorConfig config, TokenValidator tokens, Sessions sessions)
{
    public async Task<(Caller? Caller, string? Error)> ResolveAsync(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            if (!config.RequiresAuth) return (Caller.Open, null);
            return await tokens.ValidateAsync(header["Bearer ".Length..].Trim());
        }
        if (config.IsAppsHost(http))
        {
            // The apps origin knows only app sessions, and only for the apps (everything else there is a 404).
            if (http.Request.Path.StartsWithSegments("/apps") && sessions.CurrentApp(http) is { } app) return (app, null);
        }
        else if (Sessions.CookieAllowed(http) && sessions.Current(http) is { } session) return (session, null);
        if (!config.RequiresAuth) return (Caller.Open, null);
        return (null, "Authorization header with a bearer token is required.");
    }
}
