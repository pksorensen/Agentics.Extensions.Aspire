using System.Globalization;
using System.Text.Json.Serialization;
using Aspire.Hosting.Foundry.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Aspire.Hosting.Hetzner.Emulator;

/// <summary>Registers and maps the Hetzner emulator: the inference surface, the management surface and the
/// emulator's own control plane, in one ASP.NET Core host.</summary>
public static class HetznerEmulatorExtensions
{
    /// <summary>The seed the hosting package writes: tokens, API tokens and behaviour, as JSON.</summary>
    public const string SeedKey = "HETZNER_EMULATOR_JSON";

    /// <summary>Registers the emulator's services from <c>HETZNER_EMULATOR_JSON</c>,
    /// <c>HETZNER_SCENARIOS_DIR</c> and <c>HETZNER_DATA_DIR</c>.</summary>
    public static IServiceCollection AddHetznerEmulator(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Read when first resolved, from the host's configuration, so a test host's settings count.
        services.AddSingleton(sp => HetznerState.FromConfiguration(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton(sp => new FoundryScenarioStore(sp.GetRequiredService<HetznerState>().Behaviour.ScenarioDirectory));
        services.AddSingleton<FoundryPlayback>();
        services.AddSingleton<FoundryResponseCache>();
        // Kestrel stops at 30 MB on its own; Hetzner takes 32 MiB and answers 413 above it, so the emulator
        // reads past Kestrel's limit and enforces Hetzner's itself.
        services.Configure<KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = null);
        return services;
    }

    public static IEndpointRouteBuilder MapHetznerEmulator(this IEndpointRouteBuilder endpoints)
    {
        if (endpoints is IApplicationBuilder app)
        {
            var configuration = endpoints.ServiceProvider.GetRequiredService<IConfiguration>();
            var inferencePort = Port(configuration["HETZNER_INFERENCE_PORT"]);
            var managementPort = Port(configuration["HETZNER_MANAGEMENT_PORT"]);
            app.Use(async (context, next) =>
            {
                context.Response.Headers["x-request-id"] = Guid.NewGuid().ToString();
                // With a port per surface, each answers only its own routes, as the two real hosts do.
                var port = context.Connection.LocalPort;
                var path = context.Request.Path.Value ?? "";
                var management = path.StartsWith("/v1/inference_", StringComparison.Ordinal);
                var inference = path.StartsWith("/v1/", StringComparison.Ordinal) && !management;
                if ((inference && managementPort is { } mp && port == mp) || (management && inferencePort is { } ip && port == ip))
                {
                    await HetznerInference.RouteNotFound().ExecuteAsync(context);
                    return;
                }
                await next(context);
            });
        }

        endpoints.MapGet("/healthz", (HetznerState state, FoundryScenarioStore scenarios) => Results.Ok(new
        {
            status = "ok",
            tokens = state.Count,
            scenarios = scenarios.All.Count,
            scenarioErrors = scenarios.LoadErrors,
        }));
        HetznerInference.Map(endpoints);
        HetznerManagement.Map(endpoints);
        MapControlPlane(endpoints.MapGroup("/_emulator"));
        endpoints.MapFallback((HttpContext _) => HetznerInference.RouteNotFound());
        return endpoints;
    }

    private static int? Port(string? value) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;

    /// <summary>Things no real Hetzner endpoint offers but a test needs: inspect the account, inject
    /// failures, put usage on a token. Unauthenticated: it is a local emulator.</summary>
    private static void MapControlPlane(RouteGroupBuilder api)
    {
        api.MapGet("/tokens", (HetznerState state) => state.Tokens.Select(t => new
        {
            t.Id, t.Name, t.KeyPrefix, t.CostCap, t.Scenario, t.Created,
            monthCost = HetznerCatalog.Ceil4(state.MonthCost(t)),
            usage = HetznerCatalog.Models.ToDictionary(m => m.Name, m => state.MonthUsage(t, m)),
        }));

        api.MapGet("/faults", (HetznerState state) => state.Faults);
        api.MapPost("/faults", (HetznerFault fault, HetznerState state) =>
        {
            if (fault.Surface is not ("inference" or "management")) return Results.BadRequest(new { error = "surface must be inference or management" });
            state.AddFault(fault);
            return Results.Ok(state.Faults);
        });
        api.MapDelete("/faults", (HetznerState state) => { state.ClearFaults(); return Results.NoContent(); });

        api.MapPost("/usage", (UsageInjection body, HetznerState state) =>
        {
            var token = state.Tokens.FirstOrDefault(t => t.Id == body.TokenId || t.Name == body.Token);
            var model = HetznerCatalog.Find(body.Model);
            if (token is null || model is null) return Results.NotFound(new { error = "unknown token or model" });
            state.Record(token, model, body.Input, body.Cached, body.Output);
            return Results.Ok(new { token.Id, monthCost = HetznerCatalog.Ceil4(state.MonthCost(token)) });
        });

        api.MapGet("/scenarios", (FoundryScenarioStore scenarios) => scenarios.All.Select(s => new { s.Name, s.Description, steps = s.Steps.Count }));
    }

    internal sealed record UsageInjection(
        [property: JsonPropertyName("tokenId")] long? TokenId,
        [property: JsonPropertyName("token")] string? Token,
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] long Input,
        [property: JsonPropertyName("cached")] long Cached,
        [property: JsonPropertyName("output")] long Output);
}
