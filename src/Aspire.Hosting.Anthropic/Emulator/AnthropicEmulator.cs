using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting.AnthropicOrganization.Emulator;

/// <summary>Registers and maps the Anthropic emulator: the API (<c>/v1/messages</c>, <c>/v1/models</c>, the OpenAI
/// compatibility endpoint, <c>/v1/user_profiles</c>), the Admin API (<c>/v1/organizations/…</c>) and the emulator's
/// own control plane (<c>/_emulator</c>), on one origin as <c>api.anthropic.com</c>.</summary>
public static class AnthropicEmulatorExtensions
{
    /// <summary>The seed the hosting package writes: keys, admin keys, models, profiles and behaviour, as JSON.</summary>
    public const string SeedKey = "ANTHROPIC_EMULATOR_JSON";

    internal const string RequestIdItem = "anthropic-emulator-request-id";

    internal static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Registers the emulator's services from <c>ANTHROPIC_EMULATOR_JSON</c> and <c>ANTHROPIC_DATA_DIR</c>.</summary>
    public static IServiceCollection AddAnthropicEmulator(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Read when first resolved, from the host's configuration, so a test host's settings count.
        services.AddSingleton(sp => AnthropicState.FromConfiguration(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
        return services;
    }

    public static IEndpointRouteBuilder MapAnthropicEmulator(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints is IApplicationBuilder app)
        {
            app.Use(async (context, next) =>
            {
                // Every answer, error or not, carries a request id and the organisation (measured).
                var id = AnthropicState.NewId("req_01");
                context.Items[RequestIdItem] = id;
                var state = context.RequestServices.GetRequiredService<AnthropicState>();
                context.Response.Headers["request-id"] = id;
                context.Response.Headers["anthropic-organization-id"] = state.Behaviour.OrganizationId;
                await next(context);
            });
        }

        endpoints.MapGet("/healthz", (AnthropicState state) => Results.Ok(new
        {
            status = "ok",
            keys = state.Keys.Count,
            profiles = state.Profiles.Count,
            models = state.Models.Count,
        }));
        AnthropicApi.Map(endpoints);
        AnthropicAdmin.Map(endpoints);
        MapControlPlane(endpoints.MapGroup("/_emulator"));
        endpoints.MapFallback((HttpContext http) => Error(http, 404, "not_found_error", "Not Found"));
        return endpoints;
    }

    // ------------------------------------------------------------------ shared helpers

    /// <summary>Anthropic's error envelope, <c>{"type":"error","error":{"type","message"},"request_id"}</c>.</summary>
    internal static IResult Error(HttpContext http, int status, string type, string message)
    {
        var body = new JsonObject
        {
            ["type"] = "error",
            ["error"] = new JsonObject { ["type"] = type, ["message"] = message },
            ["request_id"] = http.Items[RequestIdItem] as string,
        };
        return Results.Json(body, Web, statusCode: status);
    }

    /// <summary>The error type Anthropic uses for a status.</summary>
    internal static string TypeFor(int status) => status switch
    {
        400 => "invalid_request_error",
        401 => "authentication_error",
        402 => "billing_error",
        403 => "permission_error",
        404 => "not_found_error",
        413 => "request_too_large",
        429 => "rate_limit_error",
        529 => "overloaded_error",
        _ => "api_error",
    };

    /// <summary>The credential a request presents, by the measured rules: <c>x-api-key</c> or
    /// <c>Authorization: Bearer</c>; two key-shaped credentials are refused whichever is valid; a Bearer that is not
    /// key-shaped is ignored beside an <c>x-api-key</c>.</summary>
    internal static (string? Key, bool Conflict) Presented(HttpContext http)
    {
        var header = http.Request.Headers["x-api-key"].ToString();
        var auth = http.Request.Headers.Authorization.ToString();
        var bearer = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..].Trim() : null;
        if (header.Length > 0 && bearer is { Length: > 0 } && KeyShaped(header) && KeyShaped(bearer)) return (null, true);
        if (header.Length > 0) return (header, false);
        return (bearer is { Length: > 0 } ? bearer : null, false);
    }

    internal static bool KeyShaped(string value) => value.StartsWith("sk-ant-", StringComparison.Ordinal);

    internal const string TwoCredentials =
        "This request carries more than one credential: an x-api-key header and an Authorization header. Send exactly one.";

    // ------------------------------------------------------------------ control plane

    /// <summary>Things no Anthropic endpoint offers but a test or an AppHost needs: inspect the organisation, add a
    /// key (the API cannot), put usage on the ledger, inject failures, set the credit balance. Unauthenticated: it is
    /// a local emulator.</summary>
    private static void MapControlPlane(RouteGroupBuilder api)
    {
        api.MapGet("/state", (AnthropicState state) => new
        {
            keys = state.Keys.Select(k => new { k.Id, k.Name, hint = k.Hint, k.Status, k.Role, workspaceId = state.WorkspaceOf(k), k.ExpiresAt }),
            profiles = state.Profiles.Select(p => new { p.Id, p.AccessType, referenceId = (string?)p.ExternalUserDetails["reference_id"], p.EnforcementStatus }),
            spentCents = state.SpentCents.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture),
            creditBalanceCents = state.CreditBalanceCents,
            models = state.Models.Select(m => m.Id),
        });

        api.MapGet("/ledger", (AnthropicState state) => state.Ledger);

        api.MapGet("/seats", (AnthropicState state) => state.Seats);
        // Optional plan-lane verification. Only the bearer presented to this endpoint identifies the seat.
        api.MapPost("/seats/introspect", (HttpContext http, AnthropicState state) =>
            http.Request.Headers["x-api-key"].ToString().Length == 0 &&
            Presented(http).Key is { } token && state.FindSeat(token) is { } seat
                ? Results.Ok(new { active = true, sub = seat.AccountUuid, seat.Email,
                    workspace = state.Behaviour.OrganizationId, planType = state.SeatPlan.PlanType, seat.SeatTier })
                : Results.Ok(new { active = false }));
        api.MapGet("/seat-calls", (AnthropicState state) => state.SeatCalls);
        api.MapPost("/seats", (AnthropicSeatSeed body, AnthropicState state) =>
        {
            if (AnthropicState.SeatProblem(body) is { } problem) return Results.BadRequest(new { error = problem });
            return state.CreateSeat(body) is { } seat ? SeatCredentials(state, seat)
                : Results.Conflict(new { error = "seat already exists" });
        });
        api.MapPost("/seats/{accountUuid:guid}/token", (Guid accountUuid, AnthropicState state) =>
            state.Seats.FirstOrDefault(s => s.AccountUuid == accountUuid) is { } seat ? SeatCredentials(state, seat) : Results.NotFound());
        api.MapDelete("/seats/{accountUuid:guid}/token", (Guid accountUuid, AnthropicState state) =>
            state.RevokeToken(accountUuid) ? Results.NoContent() : Results.NotFound());

        api.MapPost("/keys", (KeyInjection body, AnthropicState state) =>
        {
            if (string.IsNullOrWhiteSpace(body.Name)) return Results.BadRequest(new { error = "name is required" });
            var secret = string.IsNullOrWhiteSpace(body.Secret) ? AnthropicState.NewKey() : body.Secret;
            var key = state.SeedKey(new AnthropicKeySeed(body.Name, secret, body.Status ?? "active", body.Role ?? "developer", body.WorkspaceId, body.ExpiresAt));
            // The secret is returned once, here, as the Console shows a new key once.
            return Results.Ok(new { key.Id, key.Name, secret, hint = key.Hint, key.Status });
        });

        api.MapPost("/usage", (UsageInjection body, AnthropicState state) =>
        {
            var key = state.Keys.FirstOrDefault(k => k.Id == body.KeyId || k.Name == body.Key);
            var model = state.Model(body.Model);
            if (key is null || model is null) return Results.NotFound(new { error = "unknown key or model" });
            var record = state.Record(key, model, body.UserProfileId, body.Input, body.Output, body.CacheRead, 0, body.At);
            return Results.Ok(record);
        });

        api.MapPut("/credits", (CreditSetting body, AnthropicState state) =>
        {
            state.CreditBalanceCents = body.BalanceCents;
            return Results.Ok(new { state.CreditBalanceCents });
        });

        api.MapGet("/faults", (AnthropicState state) => state.Faults);
        api.MapPost("/faults", (AnthropicFault fault, AnthropicState state) =>
        {
            if (fault.Status is < 400 or > 599) return Results.BadRequest(new { error = "status must be 4xx or 5xx" });
            state.AddFault(fault);
            return Results.Ok(state.Faults);
        });
        api.MapDelete("/faults", (AnthropicState state) => { state.ClearFaults(); return Results.NoContent(); });
    }

    private static IResult SeatCredentials(AnthropicState state, AnthropicSeatSeed seat) => Results.Ok(new
    {
        accessToken = state.IssueToken(seat),
        oauthAccount = new
        {
            seat.AccountUuid,
            emailAddress = seat.Email,
            organizationUuid = state.Behaviour.OrganizationId,
            state.SeatPlan.OrganizationName,
            organizationType = "claude_" + state.SeatPlan.PlanType,
            seat.SeatTier,
            billingType = "stripe_subscription",
            seat.DisplayName,
            fullName = seat.DisplayName,
            profileFetchedAt = state.Now.ToUnixTimeMilliseconds(),
            organizationRole = "user",
        },
    });

    internal sealed record KeyInjection(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("secret")] string? Secret,
        [property: JsonPropertyName("status")] string? Status,
        [property: JsonPropertyName("role")] string? Role,
        [property: JsonPropertyName("workspaceId")] string? WorkspaceId,
        [property: JsonPropertyName("expiresAt")] DateTimeOffset? ExpiresAt);

    internal sealed record UsageInjection(
        [property: JsonPropertyName("keyId")] string? KeyId,
        [property: JsonPropertyName("key")] string? Key,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] long Input,
        [property: JsonPropertyName("output")] long Output,
        [property: JsonPropertyName("cacheRead")] long CacheRead,
        [property: JsonPropertyName("userProfileId")] string? UserProfileId,
        [property: JsonPropertyName("at")] DateTimeOffset? At);

    internal sealed record CreditSetting([property: JsonPropertyName("balanceCents")] long? BalanceCents);
}
