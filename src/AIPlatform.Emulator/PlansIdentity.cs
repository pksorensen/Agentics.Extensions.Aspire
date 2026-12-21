using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AIPlatform.Emulator;

internal static class PlanJson
{
    public static JsonElement Get(this JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;

    public static string? Text(this JsonElement node, params string[]? path)
    {
        if (path is null) return null;
        foreach (var key in path) node = node.Get(key);
        var text = node.ValueKind == JsonValueKind.String ? node.GetString() : null;
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}

internal sealed record PlanPrincipal(string? PrincipalId, string? Email, string? Workspace, string? PlanType, string Confidence, string? Tier = null)
{
    // Verification only labels observations. No failure here may prevent a relay or replace a vendor response.
    public static async Task<PlanPrincipal> Identify(PlanIdentityProfile profile, JsonElement metadata,
        string authorization, HttpClient client, CancellationToken ct)
    {
        var verify = profile.JwksUrl is not null || profile.IntrospectionUrl is not null;
        var principal = new PlanPrincipal(null, null, null, null, verify ? "invalid" : "client-asserted");
        var token = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim() : "";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (profile.Kind == "jwt")
            {
                var parts = token.Split('.');
                if (parts.Length != 3) return principal;
                metadata = JsonSerializer.Deserialize<JsonElement>(Ids.FromBase64Url(parts[1]));
            }
            principal = principal with
            {
                PrincipalId = metadata.Text(profile.Subject), Email = metadata.Text(profile.Email),
                Workspace = metadata.Text(profile.Workspace), PlanType = metadata.Text(profile.PlanType), Tier = metadata.Text(profile.Tier),
            };
            if (profile.JwksUrl is { } url && principal.PrincipalId is not null)
            {
                var keys = new JsonWebKeySet(await client.GetStringAsync(url, timeout.Token));
                var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
                {
                    IssuerSigningKeys = keys.GetSigningKeys(), ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                    ValidateIssuerSigningKey = true, ClockSkew = TimeSpan.Zero,
                    ValidateIssuer = profile.Issuer is not null, ValidIssuer = profile.Issuer,
                    ValidateAudience = profile.Audience is not null, ValidAudience = profile.Audience,
                });
                if (result.IsValid) return principal with { Confidence = "verified" };
            }
            if (profile.IntrospectionUrl is { } endpoint && token.Length > 0)
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await client.SendAsync(request, timeout.Token);
                response.EnsureSuccessStatusCode();
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(timeout.Token);
                if (result.Get("active").ValueKind == JsonValueKind.True && result.Text("sub") is { } id)
                    return new(id, result.Text("email"), result.Text("workspace"), result.Text("planType"), "verified", result.Text("seatTier"));
            }
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException or
            FormatException or ArgumentException or SecurityTokenException or NotSupportedException or InvalidOperationException)
        {
            // Do not log exceptions that might contain credentials or untrusted claims.
        }
        return principal;
    }
}
