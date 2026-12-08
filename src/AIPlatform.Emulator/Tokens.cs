using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>The identity source's RS256 key, persisted as <c>signing-key.json</c> so tokens survive restarts.</summary>
public sealed class SigningKey
{
    public SigningKey(EmulatorConfig config)
    {
        var path = Path.Combine(config.DataDir!, "signing-key.json");
        Rsa = RSA.Create();
        if (File.Exists(path))
        {
            var doc = JsonNode.Parse(File.ReadAllText(path))!;
            Rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(doc["pkcs8"]!.GetValue<string>()), out _);
        }
        else
        {
            Rsa.KeySize = 2048;
            Directory.CreateDirectory(config.DataDir!);
            var json = new JsonObject { ["alg"] = "RS256", ["pkcs8"] = Convert.ToBase64String(Rsa.ExportPkcs8PrivateKey()) };
            PlatformStore.WriteAtomic(path, Encoding.UTF8.GetBytes(json.ToJsonString()));
        }
        var p = Rsa.ExportParameters(false);
        N = Ids.Base64Url(p.Modulus);
        E = Ids.Base64Url(p.Exponent);
        Kid = Convert.ToHexString(SHA256.HashData(p.Modulus!)).ToLowerInvariant()[..8];
    }

    public RSA Rsa { get; }
    public string Kid { get; }
    public string N { get; }
    public string E { get; }

    public JsonObject Jwks() => new()
    {
        ["keys"] = new JsonArray(new JsonObject
        {
            ["kty"] = "RSA", ["use"] = "sig", ["alg"] = "RS256", ["kid"] = Kid, ["n"] = N, ["e"] = E,
        }),
    };
}

/// <summary>A validated L2 caller.</summary>
public sealed record Caller(string Subject, string Username, string Name, IReadOnlySet<string> Scopes, string ClientId)
{
    public bool IsAdmin => Scopes.Contains("ai.admin");

    /// <summary>Develop-level calls: an admin token also qualifies (it acts as a member everywhere, gap G-23).</summary>
    public bool CanDevelop => Scopes.Contains("ai.develop") || IsAdmin;

    /// <summary>Abstract scope names for <c>/me</c> (spec §8.2): <c>develop</c>, <c>deploy</c>, <c>admin</c>.</summary>
    public IEnumerable<string> AbstractScopes => Scopes.Where(s => s.StartsWith("ai.", StringComparison.Ordinal)).Select(s => s[3..]).Order();
}

public sealed class TokenService(EmulatorConfig config, SigningKey key, IdentityProvider provider)
{
    public const int AccessTokenSeconds = 3600;
    public static readonly TimeSpan RefreshLifetime = TimeSpan.FromDays(30);

    private string Sign(JsonObject header, JsonObject payload)
    {
        var h = Ids.Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()));
        var p = Ids.Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString(Wire.Options)));
        var input = Encoding.ASCII.GetBytes(h + "." + p);
        var sig = key.Rsa.SignData(input, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return h + "." + p + "." + Ids.Base64Url(sig);
    }

    /// <summary>An RFC 9068 access token (contracts C§3.5).</summary>
    public string AccessToken(UserConfig user, string clientId, string scope, DateTimeOffset now)
    {
        var iat = now.ToUnixTimeSeconds();
        return Sign(
            new JsonObject { ["alg"] = "RS256", ["typ"] = "at+jwt", ["kid"] = key.Kid },
            new JsonObject
            {
                ["iss"] = config.Issuer,
                ["sub"] = Ids.SubjectOf(user.Username),
                ["aud"] = config.Audience,
                ["client_id"] = clientId,
                ["scope"] = scope,
                ["name"] = user.Name,
                ["preferred_username"] = user.Username,
                ["iat"] = iat, ["nbf"] = iat, ["exp"] = iat + AccessTokenSeconds,
                ["jti"] = Ids.Random(16),
            });
    }

    public string IdToken(UserConfig user, string clientId, DateTimeOffset now, string? nonce)
    {
        var iat = now.ToUnixTimeSeconds();
        var payload = new JsonObject
        {
            ["iss"] = config.Issuer,
            ["sub"] = Ids.SubjectOf(user.Username),
            ["aud"] = clientId,
            ["name"] = user.Name,
            ["preferred_username"] = user.Username,
            ["iat"] = iat, ["exp"] = iat + AccessTokenSeconds,
        };
        if (nonce is not null) payload["nonce"] = nonce;
        return Sign(new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = key.Kid }, payload);
    }

    /// <summary>Validates an L2 bearer: signature, issuer, audience, lifetime (spec §5.6). Returns the
    /// caller or an explanation.</summary>
    public (Caller? Caller, string? Error) Validate(string token, DateTimeOffset now)
    {
        // Every malformed shape answers 401 invalid_credential, never a 500 (spec §5.5): a part that
        // decodes to JSON but not to an object, or a claim of the wrong JSON type, is malformed too.
        try { return ValidateCore(token, now); }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException or ArgumentException or CryptographicException)
        {
            return (null, "The bearer token is malformed.");
        }
    }

    private static string? Str(JsonObject o, string name) =>
        o.TryGetPropertyValue(name, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static long? Num(JsonObject o, string name) =>
        o.TryGetPropertyValue(name, out var n) && n is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

    private (Caller? Caller, string? Error) ValidateCore(string token, DateTimeOffset now)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) return (null, "The bearer is not a JWT. Keys are not accepted on the control plane.");
        if (JsonNode.Parse(Ids.FromBase64Url(parts[0])) is not JsonObject header
            || JsonNode.Parse(Ids.FromBase64Url(parts[1])) is not JsonObject payload)
            return (null, "The bearer token is malformed.");
        if (Str(header, "alg") != "RS256") return (null, "Unsupported token algorithm.");
        var signature = Ids.FromBase64Url(parts[2]);
        if (config.SignIn is { } signIn) return ValidateBrokered(signIn, parts, header, payload, signature, now);
        if (!key.Rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            return (null, "The bearer token's signature is not valid.");
        if (Str(payload, "iss") != config.Issuer) return (null, "The bearer token was issued by another issuer.");
        payload.TryGetPropertyValue("aud", out var aud);
        var audOk = aud switch
        {
            JsonValue v => v.TryGetValue<string>(out var one) && one == config.Audience,
            JsonArray a => a.Any(x => x is JsonValue xv && xv.TryGetValue<string>(out var s) && s == config.Audience),
            _ => false,
        };
        if (!audOk) return (null, "The bearer token is for another audience.");
        var exp = Num(payload, "exp") ?? 0;
        if (exp <= now.ToUnixTimeSeconds()) return (null, "The bearer token has expired.");
        var nbf = Num(payload, "nbf") ?? 0;
        if (nbf > now.ToUnixTimeSeconds() + 60) return (null, "The bearer token is not valid yet.");

        var scopes = (Str(payload, "scope") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var username = Str(payload, "preferred_username") ?? "";
        var user = config.FindUser(username);
        if (user is null) return (null, "The bearer token names an unknown person.");
        if (Str(payload, "sub") is not { Length: > 0 } sub) return (null, "The bearer token has no subject.");
        if (!user.Admin) scopes.Remove("ai.admin");
        return (new Caller(sub, user.Username, user.Name, scopes, Str(payload, "client_id") ?? ""), null);
    }

    /// <summary>
    /// Brokered (spec §7.2, contracts C§3.5b): the identity provider's own access token, in Entra's v2
    /// shape. <c>scp</c> carries the bare scope names, <c>roles</c> the app roles; admin needs both the
    /// <c>ai.admin</c> scope and the admin role. Anyone the provider signs in may develop.
    /// </summary>
    private (Caller? Caller, string? Error) ValidateBrokered(SignInConfig signIn, string[] parts, JsonObject header, JsonObject payload,
        byte[] signature, DateTimeOffset now)
    {
        if (Str(header, "kid") is not { } kid || provider.Key(kid) is not { } rsa)
            return (null, "The bearer token is signed with a key the identity provider does not publish.");
        if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            return (null, "The bearer token's signature is not valid.");
        if (Str(payload, "iss")?.TrimEnd('/') != signIn.Issuer) return (null, "The bearer token was issued by another issuer.");
        payload.TryGetPropertyValue("aud", out var aud);
        var audOk = aud switch
        {
            JsonValue v => v.TryGetValue<string>(out var one) && one.TrimEnd('/') == config.Audience,
            JsonArray a => a.Any(x => x is JsonValue xv && xv.TryGetValue<string>(out var s) && s.TrimEnd('/') == config.Audience),
            _ => false,
        };
        if (!audOk) return (null, "The bearer token is for another audience.");
        var exp = Num(payload, "exp") ?? 0;
        if (exp <= now.ToUnixTimeSeconds()) return (null, "The bearer token has expired.");
        var nbf = Num(payload, "nbf") ?? 0;
        if (nbf > now.ToUnixTimeSeconds() + 60) return (null, "The bearer token is not valid yet.");

        var scopes = (Str(payload, "scp") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s is "ai.develop" or "ai.admin")
            .ToHashSet(StringComparer.Ordinal);
        var roles = payload["roles"] is JsonArray r
            ? r.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : [];
        if (!roles.Contains(signIn.AdminRole)) scopes.Remove("ai.admin");
        var username = Str(payload, "preferred_username") ?? Str(payload, "upn") ?? Str(payload, "email");
        if (string.IsNullOrEmpty(username)) return (null, "The bearer token names no person (preferred_username).");
        var subject = Str(payload, "oid") ?? Str(payload, "sub");
        if (string.IsNullOrEmpty(subject)) return (null, "The bearer token has no subject.");
        var name = Str(payload, "name") ?? config.FindUser(username)?.Name ?? username;
        return (new Caller(subject, username, name, scopes, Str(payload, "azp") ?? Str(payload, "appid") ?? ""), null);
    }
}
