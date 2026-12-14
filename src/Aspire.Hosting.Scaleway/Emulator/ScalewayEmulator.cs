using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>Registers and maps the Scaleway emulator: the Generative APIs surface (<c>/v1</c> and
/// <c>/{project_id}/v1</c>) and the emulator's own control plane at <c>/_emulator</c>, in one ASP.NET Core host. No IAM
/// API: the platform's shared and pool key modes do not call it, so there is nothing of it to reproduce.</summary>
public static class ScalewayEmulatorExtensions
{
    /// <summary>The seed the hosting package writes: keys, Project and behaviour, as JSON.</summary>
    public const string SeedKey = "SCALEWAY_EMULATOR_JSON";

    /// <summary>Where usage persists between runs. Unset: in memory.</summary>
    public const string DataDirKey = "SCALEWAY_DATA_DIR";

    /// <summary>Registers the emulator's services from <c>SCALEWAY_EMULATOR_JSON</c> and <c>SCALEWAY_DATA_DIR</c>.</summary>
    public static IServiceCollection AddScalewayEmulator(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Read when first resolved, from the host's configuration, so a test host's settings count.
        services.AddSingleton(sp => ScalewayState.FromConfiguration(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
        // The real service answers "server: envoy"; Kestrel would add its own.
        services.Configure<KestrelServerOptions>(o => o.AddServerHeader = false);
        return services;
    }

    public static IEndpointRouteBuilder MapScalewayEmulator(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/healthz", (ScalewayState state) => Results.Ok(new { status = "ok", keys = state.Keys.Count, models = state.Models.Count }));
        ScalewayInference.Map(endpoints);
        MapControlPlane(endpoints.MapGroup("/_emulator"));
        // Authentication comes before routing (measured: 401/403 on every path tried); a known key on an unknown route
        // gets the documented 404 "Route Not Found".
        endpoints.MapFallback((HttpContext http, ScalewayState state) =>
        {
            ScalewayInference.Stamp(http);
            var auth = http.Request.Headers.Authorization.ToString();
            if (auth.Length == 0) return ScalewayInference.MissingAuthorization();
            if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || state.Authenticate(auth[7..].Trim()) is null)
                return ScalewayInference.Forbidden();
            return ScalewayInference.Error(404, "not_found", $"route {http.Request.Method} {http.Request.Path} not found");
        });
        return endpoints;
    }

    /// <summary>Things the real service offers only in its console, or not at all, but a test needs: inspect keys and
    /// requests, lock the models, set a Project rate limit or a model's user budget, reroute a model, revoke a key,
    /// inject failures.
    /// Unauthenticated: it is a local emulator.</summary>
    private static void MapControlPlane(RouteGroupBuilder api)
    {
        api.MapGet("/account", (ScalewayState state) => new
        {
            projectId = state.ProjectId, state.Behaviour.Locked, state.Behaviour.RequestsPerMinute, state.Behaviour.TokensPerMinute,
            userBudgets = state.Behaviour.UserBudgets, reroutes = state.Behaviour.Reroutes,
        });
        api.MapPost("/account", (AccountChange body, ScalewayState state) =>
        {
            state.SetAccount(body.Locked, body.RequestsPerMinute, body.TokensPerMinute, body.UserBudgets, body.Reroutes);
            return Results.Ok(new
            {
                state.Behaviour.Locked, state.Behaviour.RequestsPerMinute, state.Behaviour.TokensPerMinute,
                userBudgets = state.Behaviour.UserBudgets, reroutes = state.Behaviour.Reroutes,
            });
        });

        // Keys are listed by name and access key only: the secret key is in the AppHost's parameters.
        api.MapGet("/keys", (ScalewayState state) => state.Keys.Select(k => new
        {
            k.Name, k.AccessKey, used = k.TokensUsed, usedByModel = k.UsedByModel, k.Revoked, k.Requests,
        }));
        api.MapPost("/keys/{name}", (string name, KeyChange body, ScalewayState state) =>
            state.SetKey(name, body.Revoked, body.ResetUsage ?? false)
                ? Results.Ok() : Results.NotFound(new { error = $"no key named {name}" }));

        api.MapGet("/requests", (ScalewayState state) => state.Requests);
        api.MapDelete("/requests", (ScalewayState state) => { state.ClearRequests(); return Results.NoContent(); });

        api.MapGet("/faults", (ScalewayState state) => state.Faults);
        api.MapPost("/faults", (ScalewayFault fault, ScalewayState state) => { state.AddFault(fault); return Results.Ok(state.Faults); });
        api.MapDelete("/faults", (ScalewayState state) => { state.ClearFaults(); return Results.NoContent(); });
    }

    internal sealed record AccountChange(
        [property: JsonPropertyName("locked")] bool? Locked,
        [property: JsonPropertyName("requestsPerMinute")] int? RequestsPerMinute,
        [property: JsonPropertyName("tokensPerMinute")] int? TokensPerMinute,
        [property: JsonPropertyName("userBudgets")] Dictionary<string, long?>? UserBudgets = null,
        [property: JsonPropertyName("reroutes")] Dictionary<string, string?>? Reroutes = null);

    internal sealed record KeyChange(
        [property: JsonPropertyName("revoked")] bool? Revoked,
        [property: JsonPropertyName("resetUsage")] bool? ResetUsage);
}
