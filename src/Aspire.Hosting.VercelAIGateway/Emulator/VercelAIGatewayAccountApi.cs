using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Aspire.Hosting.VercelAIGateway.Emulator;

/// <summary>
/// The slice of Vercel's account API (<c>https://api.vercel.com</c>) that mints, budgets and deletes AI Gateway keys,
/// on the emulator's own host. Shapes as measured on 2026-12-14 with an account access token in team scope:
/// <list type="bullet">
/// <item><c>GET /v2/teams</c>: the token's teams.</item>
/// <item><c>GET /v1/api-keys?teamId=</c>: <c>{apiKeys:[…], quotaEnrichment:"ok"}</c>; each key with <c>id</c>, <c>name</c>,
/// <c>partialKey</c> (6 characters of the key), <c>purpose</c>, <c>teamId</c>, <c>projectId</c>, <c>expiresAt</c>,
/// <c>activeAt</c>, <c>createdAt</c> (milliseconds), <c>metadata.spendAttribution</c> and, when the key has a budget,
/// <c>quota</c> (<c>quotaEntityId</c>, <c>limitAmount</c>, <c>currentSpend</c>, <c>currentByokSpend</c>,
/// <c>includeByokInQuota</c>, <c>refreshPeriod</c>, <c>active</c>, <c>archived</c>). Deleted keys are gone at once.</item>
/// <item><c>POST /v1/api-keys?teamId=</c> <c>{purpose:"ai-gateway", name, aiGatewayQuota:{limitAmount, refreshPeriod?}}</c>:
/// <c>{apiKeyString, apiKey:{…}}</c>, the key shown once. purpose required; aiGatewayQuota an object; limitAmount a
/// number of at least 1 (USD); refreshPeriod daily, weekly, monthly or none (default).</item>
/// <item><c>PATCH /v1/api-keys/{id}/quota</c>: partial <c>{limitAmount, refreshPeriod, active}</c>; takes effect at the
/// next request (measured within about a second, both ways); <c>active:false</c> switches off the budget, not the key.</item>
/// <item><c>PATCH /v1/api-keys/{id}</c>: <c>name</c> and <c>metadata</c> only.</item>
/// <item><c>DELETE /v1/api-keys/{id}</c>: 204. The key keeps working for <c>KeyRevocationDelayMs</c> (live: 66–77 s).</item>
/// </list>
/// Error bodies are <c>{error:{code,message}}</c>; the auth and team ones are the measured wording, the 400 and 404
/// ones the emulator's own (not captured live).
/// </summary>
internal static class VercelAIGatewayAccountApi
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] RefreshPeriods = ["daily", "weekly", "monthly", "none"];

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/v2/teams", (HttpContext http, VercelAIGatewayState state) => Guard(http, state, false) ?? Results.Json(new JsonObject
        {
            ["teams"] = new JsonArray(new JsonObject { ["id"] = state.TeamId, ["slug"] = "tangkraft", ["name"] = "Tangkraft" }),
            ["pagination"] = new JsonObject { ["count"] = 1, ["next"] = null, ["prev"] = null },
        }, Web));

        endpoints.MapGet("/v1/api-keys", (HttpContext http, VercelAIGatewayState state) => Guard(http, state) ?? Results.Json(new JsonObject
        {
            ["apiKeys"] = new JsonArray(state.ListedKeys.Select(k => (JsonNode)Listed(k, state)).ToArray()),
            ["quotaEnrichment"] = "ok",
        }, Web));

        endpoints.MapPost("/v1/api-keys", async (HttpContext http, VercelAIGatewayState state) =>
        {
            if (Guard(http, state) is { } refused) return refused;
            var body = await BodyAsync(http);
            if (body is null) return Bad("Invalid JSON body.");
            if ((string?)(body["purpose"] as JsonValue) is not { Length: > 0 } purpose) return Bad("purpose is required.");
            if (purpose != "ai-gateway") return Bad("purpose must be ai-gateway.");
            var name = (string?)(body["name"] as JsonValue) ?? "";
            decimal? limit = null;
            var refresh = "none";
            if (body["aiGatewayQuota"] is { } quotaNode)
            {
                if (quotaNode is not JsonObject quota) return Bad("aiGatewayQuota must be an object.");
                if (quota["limitAmount"] is not JsonValue lv || !lv.TryGetValue<decimal>(out var amount)) return Bad("aiGatewayQuota.limitAmount is required and must be a number.");
                if (amount < 1) return Bad("aiGatewayQuota.limitAmount must be at least 1.");
                limit = amount;
                if (quota["refreshPeriod"] is JsonValue rv)
                {
                    refresh = (string?)rv ?? "";
                    if (!RefreshPeriods.Contains(refresh)) return Bad("aiGatewayQuota.refreshPeriod must be daily, weekly, monthly or none.");
                }
            }
            var key = state.Mint(name, limit, refresh);
            return Results.Json(new JsonObject { ["apiKeyString"] = key.Key, ["apiKey"] = Created(key, state) }, Web);
        });

        endpoints.MapPatch("/v1/api-keys/{id}/quota", async (string id, HttpContext http, VercelAIGatewayState state) =>
        {
            if (Guard(http, state) is { } refused) return refused;
            if (state.FindListed(id) is not { } key) return NotFound();
            var body = await BodyAsync(http);
            if (body is null) return Bad("Invalid JSON body.");
            decimal? limit = null;
            if (body["limitAmount"] is { } ln)
            {
                if (ln is not JsonValue lv || !lv.TryGetValue<decimal>(out var amount)) return Bad("limitAmount must be a number.");
                if (amount < 1) return Bad("limitAmount must be at least 1.");
                limit = amount;
            }
            string? refresh = null;
            if (body["refreshPeriod"] is JsonValue rv)
            {
                refresh = (string?)rv ?? "";
                if (!RefreshPeriods.Contains(refresh)) return Bad("refreshPeriod must be daily, weekly, monthly or none.");
            }
            bool? active = body["active"] is JsonValue av && av.TryGetValue<bool>(out var a) ? a : null;
            state.SetQuota(key, limit, refresh, active);
            return Results.Json(Quota(key), Web);
        });

        endpoints.MapPatch("/v1/api-keys/{id}", async (string id, HttpContext http, VercelAIGatewayState state) =>
        {
            if (Guard(http, state) is { } refused) return refused;
            if (state.FindListed(id) is not { } key) return NotFound();
            var body = await BodyAsync(http);
            if (body is null) return Bad("Invalid JSON body.");
            if (body.Select(p => p.Key).FirstOrDefault(p => p is not ("name" or "metadata")) is { } other) return Bad($"{other} cannot be changed here.");
            if ((string?)(body["name"] as JsonValue) is { } name) state.Rename(key, name);
            return Results.Json(new JsonObject { ["apiKey"] = Created(key, state) }, Web);
        });

        endpoints.MapDelete("/v1/api-keys/{id}", (string id, HttpContext http, VercelAIGatewayState state) =>
            Guard(http, state) ?? (state.Delete(id) ? Results.NoContent() : NotFound()));
    }

    /// <summary>The account token, and the token's team as <c>teamId</c> (a team-scoped token, as measured 2026-12-14:
    /// a wrong token is 403 <c>forbidden</c> with <c>invalidToken</c>, no <c>teamId</c> 401 <c>missing_team_param</c>, another
    /// team 403 <c>forbidden</c>).</summary>
    private static IResult? Guard(HttpContext http, VercelAIGatewayState state, bool teamScoped = true)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        var presented = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
        if (!state.AccountTokenMatches(presented))
            return Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "forbidden", ["message"] = "Not authorized", ["invalidToken"] = true } }, Web, statusCode: 403);
        if (!teamScoped) return null;
        var team = http.Request.Query["teamId"].ToString();
        if (team.Length == 0)
            return Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "missing_team_param", ["message"] = "You must supply a `teamId` query parameter." } }, Web, statusCode: 401);
        if (team != state.TeamId)
            return Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "forbidden", ["message"] = "Not authorized" } }, Web, statusCode: 403);
        return null;
    }

    private static JsonObject Listed(VercelAIGatewayKey key, VercelAIGatewayState state)
    {
        var o = Created(key, state);
        foreach (var gone in new[] { "createdBy", "createdByAppId", "leakedAt", "leakedUrl" }) o.Remove(gone);
        if (key.BudgetUsd is not null) o["quota"] = Quota(key);
        return o;
    }

    private static JsonObject Created(VercelAIGatewayKey key, VercelAIGatewayState state) => new()
    {
        ["id"] = key.Id,
        ["name"] = key.Name,
        ["partialKey"] = key.Key.Length >= 10 ? key.Key[4..10] : "",
        ["purpose"] = "ai-gateway",
        ["teamId"] = state.TeamId,
        ["projectId"] = null,
        ["expiresAt"] = null,
        // Measured: activeAt equals createdAt, whatever the gateway's own propagation.
        ["activeAt"] = key.CreatedAt.ToUnixTimeMilliseconds(),
        ["createdAt"] = key.CreatedAt.ToUnixTimeMilliseconds(),
        ["createdBy"] = "emulator",
        ["createdByAppId"] = null,
        ["leakedAt"] = null,
        ["leakedUrl"] = null,
        ["metadata"] = new JsonObject { ["spendAttribution"] = "user" },
    };

    private static JsonObject Quota(VercelAIGatewayKey key) => new()
    {
        ["quotaEntityId"] = "api_key_id_" + key.Id,
        ["limitAmount"] = key.BudgetUsd,
        ["currentSpend"] = key.SpentUsd,
        ["currentByokSpend"] = 0,
        ["includeByokInQuota"] = false,
        ["refreshPeriod"] = key.RefreshPeriod,
        ["active"] = key.QuotaActive,
        ["archived"] = false,
    };

    private static async Task<JsonObject?> BodyAsync(HttpContext http)
    {
        try { return await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static IResult Bad(string message) =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "bad_request", ["message"] = message } }, Web, statusCode: 400);

    private static IResult NotFound() =>
        Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "not_found", ["message"] = "API key not found." } }, Web, statusCode: 404);
}
