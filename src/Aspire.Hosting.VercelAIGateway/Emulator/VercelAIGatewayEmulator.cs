using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting.VercelAIGateway.Emulator;

/// <summary>Registers and maps the Vercel AI Gateway emulator: the gateway's <c>/v1</c> surface and the emulator's own
/// control plane at <c>/_emulator</c>, in one ASP.NET Core host.</summary>
public static class VercelAIGatewayEmulatorExtensions
{
    /// <summary>The seed the hosting package writes: keys and behaviour, as JSON.</summary>
    public const string SeedKey = "VERCEL_AI_GATEWAY_EMULATOR_JSON";

    /// <summary>Where spend persists between runs. Unset: in memory.</summary>
    public const string DataDirKey = "VERCEL_AI_GATEWAY_DATA_DIR";

    /// <summary>Registers the emulator's services from <c>VERCEL_AI_GATEWAY_EMULATOR_JSON</c> and <c>VERCEL_AI_GATEWAY_DATA_DIR</c>.</summary>
    public static IServiceCollection AddVercelAIGatewayEmulator(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Read when first resolved, from the host's configuration, so a test host's settings count.
        services.AddSingleton(sp => VercelAIGatewayState.FromConfiguration(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
        // The real gateway answers "Server: Vercel"; Kestrel would add its own.
        services.Configure<KestrelServerOptions>(o => o.AddServerHeader = false);
        return services;
    }

    public static IEndpointRouteBuilder MapVercelAIGatewayEmulator(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/healthz", (VercelAIGatewayState state) => Results.Ok(new { status = "ok", keys = state.Keys.Count, models = state.Catalogue.Count }));
        VercelAIGatewayInference.Map(endpoints);
        VercelAIGatewayAccountApi.Map(endpoints);
        MapControlPlane(endpoints.MapGroup("/_emulator"));
        endpoints.MapFallback((HttpContext http) =>
        {
            VercelAIGatewayInference.Stamp(http);
            return VercelAIGatewayInference.Error(404, "not_found_error", $"Route {http.Request.Method} {http.Request.Path} not found.");
        });
        return endpoints;
    }

    /// <summary>Things the real gateway offers only in its dashboard, or not at all, but a test needs: inspect keys
    /// and requests, top up or drain credit, switch plan, set a key's budget, inject failures. Unauthenticated: it
    /// is a local emulator.</summary>
    private static void MapControlPlane(RouteGroupBuilder api)
    {
        api.MapGet("/account", (VercelAIGatewayState state) => new
        {
            balance = state.Balance, totalUsed = state.TotalUsed, state.Behaviour.FreeTier, state.Behaviour.SpendReport,
            state.Behaviour.RequestsPerMinutePerModel,
        });
        api.MapPost("/account", (AccountChange body, VercelAIGatewayState state) =>
        {
            state.SetAccount(body.Balance, body.FreeTier, body.SpendReport, body.RequestsPerMinutePerModel);
            return Results.Ok(new { balance = state.Balance, totalUsed = state.TotalUsed, state.Behaviour.FreeTier, state.Behaviour.SpendReport });
        });

        // Keys are listed by name and prefix only: the full key is in the AppHost's parameters.
        api.MapGet("/keys", (VercelAIGatewayState state) => state.Keys.Select(k => new
        {
            k.Name, k.Prefix, budget = k.BudgetUsd, spent = k.SpentUsd, k.Revoked, k.Requests, k.Id, k.Minted, k.Deleted,
        }));
        api.MapPost("/keys/{name}", (string name, KeyChange body, VercelAIGatewayState state) =>
            state.SetKey(name, body.Budget, body.ClearBudget ?? false, body.Revoked, body.ResetSpend ?? false)
                ? Results.Ok() : Results.NotFound(new { error = $"no key named {name}" }));

        api.MapGet("/requests", (VercelAIGatewayState state) => state.Requests);
        api.MapDelete("/requests", (VercelAIGatewayState state) => { state.ClearRequests(); return Results.NoContent(); });
        api.MapGet("/generations", (VercelAIGatewayState state) => state.Generations.Select(g => new
        {
            g.Id, g.At, g.Model, g.Provider, key = g.KeyName, g.Streamed, g.Input, g.Output, cost = g.MarketCost + g.Surcharge,
            user = g.ReportingUser, tags = g.ReportingTags,
        }));

        api.MapGet("/faults", (VercelAIGatewayState state) => state.Faults);
        api.MapPost("/faults", (VercelAIGatewayFault fault, VercelAIGatewayState state) => { state.AddFault(fault); return Results.Ok(state.Faults); });
        api.MapDelete("/faults", (VercelAIGatewayState state) => { state.ClearFaults(); return Results.NoContent(); });
    }

    internal sealed record AccountChange(
        [property: JsonPropertyName("balance")] decimal? Balance,
        [property: JsonPropertyName("freeTier")] bool? FreeTier,
        [property: JsonPropertyName("spendReport")] bool? SpendReport,
        [property: JsonPropertyName("requestsPerMinutePerModel")] int? RequestsPerMinutePerModel);

    internal sealed record KeyChange(
        [property: JsonPropertyName("budget")] decimal? Budget,
        [property: JsonPropertyName("clearBudget")] bool? ClearBudget,
        [property: JsonPropertyName("revoked")] bool? Revoked,
        [property: JsonPropertyName("resetSpend")] bool? ResetSpend);
}
