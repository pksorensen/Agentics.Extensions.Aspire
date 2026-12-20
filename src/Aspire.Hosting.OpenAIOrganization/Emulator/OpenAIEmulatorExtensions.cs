using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

/// <summary>Registers and maps the OpenAI organisation emulator: the data plane, the organisation Admin API and the
/// emulator's own control plane, in one ASP.NET Core host on one port, as the real API sits under one <c>/v1</c>.</summary>
public static class OpenAIEmulatorExtensions
{
    /// <summary>The seed the hosting package writes: admin keys, projects and behaviour, as JSON.</summary>
    public const string SeedKey = "OPENAI_EMULATOR_JSON";

    /// <summary>Registers the emulator's state from <c>OPENAI_EMULATOR_JSON</c> and <c>OPENAI_DATA_DIR</c>.</summary>
    public static IServiceCollection AddOpenAIOrganizationEmulator(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Read when first resolved, from the host's configuration, so a test host's settings count.
        services.AddSingleton(sp => OpenAIEmulatorState.FromConfiguration(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ILoggerFactory>()?.CreateLogger("OpenAIOrganization.Emulator")));
        return services;
    }

    public static IEndpointRouteBuilder MapOpenAIOrganizationEmulator(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/healthz", (OpenAIEmulatorState state) =>
        {
            lock (state.Gate) return Results.Ok(new { status = "ok", projects = state.Projects.Count, models = state.Models.Count });
        });
        OpenAIAdminApi.Map(endpoints);
        OpenAIDataPlane.Map(endpoints);
        var control = endpoints.MapGroup("/_emulator");
        MapControlPlane(control);
        OpenAICodexApi.Map(endpoints, control);
        // OpenAI's answer for a route it does not have, e.g. DELETE on a project (projects are archive-only).
        endpoints.MapFallback((HttpContext http) =>
            OpenAIErrors.Error(http, 404, null, $"Invalid URL ({http.Request.Method} {http.Request.Path})"));
        return endpoints;
    }

    /// <summary>Things no real OpenAI endpoint offers but a test needs. Unauthenticated: it is a local emulator.
    /// Key values never appear here, only ids and the masked form.</summary>
    private static void MapControlPlane(RouteGroupBuilder api)
    {
        api.MapGet("/projects", (OpenAIEmulatorState state) =>
        {
            lock (state.Gate)
                return Results.Ok(state.Projects.Values.Select(p => new
                {
                    p.Id, p.Name, p.Residency, p.Protected, archived = p.ArchivedAt is not null,
                    policy = p.Policy,
                    serviceAccounts = p.ServiceAccounts.Values.Select(a => new { a.Id, a.Name }),
                    keys = p.Keys.Values.Select(k => new
                    {
                        k.Id, k.Name, masked = OpenAIEmulatorState.Mask(k.Value), k.ServiceAccountId, deleted = k.DeletedAt is not null,
                        k.SpendLimitCents, spentUsd = k.SpentMicroUsd / 1_000_000m, k.Enforcing,
                    }),
                }).ToList());
        });

        api.MapGet("/protected-writes", (OpenAIEmulatorState state) =>
        {
            lock (state.Gate) return Results.Ok(state.ProtectedWrites.ToList());
        });

        api.MapGet("/requests", (OpenAIEmulatorState state) =>
        {
            lock (state.Gate) return Results.Ok(state.Seen.ToList());
        });

        api.MapGet("/admin-calls", (OpenAIEmulatorState state) =>
        {
            lock (state.Gate) return Results.Ok(state.AdminCalls.ToList());
        });

        // Spend on a key, e.g. to bring it to its spend limit without sending a dollar's worth of requests.
        api.MapPost("/usage", (UsageInjection body, OpenAIEmulatorState state) =>
        {
            lock (state.Gate)
            {
                var found = state.AllKeys.FirstOrDefault(x => x.Key.Id == body.KeyId);
                if (found.Key is null || !state.Models.TryGetValue(body.Model ?? "gpt-6.1-terra", out var model))
                    return Results.NotFound(new { error = "unknown key or model" });
                OpenAIDataPlane.Record(state, found.Project, found.Key, model, body.Api ?? (model.Embedding ? "embeddings" : "completions"), body.Input, 0, body.Output);
                state.Save();
                return Results.Ok(new { found.Key.Id, spentUsd = found.Key.SpentMicroUsd / 1_000_000m, found.Key.Enforcing });
            }
        });

        // The organisation's prepaid credit: null = unlimited, 0 = out of credit now.
        api.MapPost("/credit", (CreditSetting body, OpenAIEmulatorState state) =>
        {
            lock (state.Gate)
            {
                state.CreditMicroUsd = body.Usd is { } usd ? (long)(usd * 1_000_000m) : null;
                return Results.Ok(new { creditUsd = body.Usd, state.OutOfCredit });
            }
        });
    }

    internal sealed record UsageInjection(
        [property: JsonPropertyName("keyId")] string KeyId,
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("api")] string? Api,
        [property: JsonPropertyName("input")] long Input,
        [property: JsonPropertyName("output")] long Output);

    internal sealed record CreditSetting([property: JsonPropertyName("usd")] decimal? Usd);
}

/// <summary>OpenAI's error envelope, <c>{"error":{"message","type","param","code"}}</c>, and the odd ones out.</summary>
internal static class OpenAIErrors
{
    public static IResult Error(HttpContext http, int status, string? code, string message, string? param = null, string? type = "invalid_request_error")
    {
        Stamp(http);
        return Results.Json(new JsonObject
        {
            ["error"] = new JsonObject { ["message"] = message, ["type"] = type, ["param"] = param, ["code"] = code },
        }, statusCode: status);
    }

    /// <summary>Every answer carries a request id.</summary>
    public static void Stamp(HttpContext http) =>
        http.Response.Headers["x-request-id"] = OpenAIEmulatorState.NewId("req_", 32);
}
