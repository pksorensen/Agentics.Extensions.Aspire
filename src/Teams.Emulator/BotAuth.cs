using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Teams.Emulator;

/// <summary>
/// The emulator's side of Bot Framework authentication.
///
/// Teams signs each activity it posts to a bot with a JWT (issuer <c>https://api.botframework.com</c>,
/// audience = the bot's app id, a <c>serviceurl</c> claim) whose keys are published at the Bot
/// Framework OpenID metadata document. The emulator does the same with its own key and its own
/// issuer, <c>{emulator}/botframework</c>, and publishes the metadata at
/// <c>{emulator}/botframework/v1/.well-known/openidconfiguration</c>. A bot validates against that
/// document instead of the public one; see the package README for the settings per SDK.
///
/// The other direction — the bot calling the connector — is not checked: the emulator issues a
/// token to whoever asks at <c>/botframework/oauth2/v2.0/token</c> and accepts any bearer.
/// </summary>
public sealed class BotAuth
{
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly string _kid = "teams-emulator-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    public static string Issuer(string publicUrl) => $"{publicUrl}/botframework";

    public JsonObject Jwk()
    {
        var p = _rsa.ExportParameters(false);
        return new JsonObject
        {
            ["kty"] = "RSA",
            ["use"] = "sig",
            ["alg"] = "RS256",
            ["kid"] = _kid,
            ["n"] = B64(p.Modulus!),
            ["e"] = B64(p.Exponent!),
            // Bot Framework keys carry the channels they may sign for.
            ["endorsements"] = new JsonArray("msteams", "emulator"),
        };
    }

    /// <summary>The token on an activity posted to a bot.</summary>
    public string ChannelToken(string publicUrl, string botAppId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Sign(new JsonObject
        {
            ["iss"] = Issuer(publicUrl),
            ["aud"] = botAppId,
            ["serviceurl"] = publicUrl + "/",
            ["nbf"] = now - 5,
            ["iat"] = now - 5,
            ["exp"] = now + 3600,
        });
    }

    /// <summary>The token a bot gets to call the connector with.</summary>
    public string ConnectorToken(string publicUrl, string? clientId)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Sign(new JsonObject
        {
            ["iss"] = Issuer(publicUrl),
            ["aud"] = "https://api.botframework.com",
            ["appid"] = clientId,
            ["nbf"] = now - 5,
            ["iat"] = now - 5,
            ["exp"] = now + 3600,
        });
    }

    private string Sign(JsonObject claims)
    {
        var header = new JsonObject { ["alg"] = "RS256", ["typ"] = "JWT", ["kid"] = _kid, ["x5t"] = _kid };
        var signingInput = B64(Encoding.UTF8.GetBytes(header.ToJsonString())) + "." + B64(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var signature = _rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return signingInput + "." + B64(signature);
    }

    internal static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/botframework/v1/.well-known/openidconfiguration", (HttpContext http, EmulatorConfig config) =>
        {
            var url = Urls.Public(http, config);
            return Results.Json(new
            {
                issuer = Issuer(url),
                authorization_endpoint = $"{url}/botframework/oauth2/v2.0/authorize",
                token_endpoint = $"{url}/botframework/oauth2/v2.0/token",
                jwks_uri = $"{url}/botframework/v1/keys",
                id_token_signing_alg_values_supported = new[] { "RS256" },
                token_endpoint_auth_methods_supported = new[] { "private_key_jwt", "client_secret_post" },
            });
        });
        app.MapGet("/botframework/v1/keys", (BotAuth auth) => Results.Json(new { keys = new[] { auth.Jwk() } }));
        app.MapPost("/botframework/oauth2/v2.0/token", async (HttpContext http, EmulatorConfig config, BotAuth auth) =>
        {
            var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync() : null;
            var token = auth.ConnectorToken(Urls.Public(http, config), form?["client_id"].ToString());
            return Results.Json(new { token_type = "Bearer", expires_in = 3600, ext_expires_in = 3600, access_token = token });
        });
    }
}

internal static class Urls
{
    /// <summary>The address bots and browsers reach the emulator on: configured, or this request's origin.</summary>
    public static string Public(HttpContext http, EmulatorConfig config) =>
        config.PublicUrl ?? $"{http.Request.Scheme}://{http.Request.Host}";
}
