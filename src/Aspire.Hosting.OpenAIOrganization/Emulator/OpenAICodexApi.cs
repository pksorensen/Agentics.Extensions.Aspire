using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using ZstdSharp;

namespace Aspire.Hosting.OpenAIOrganization.Emulator;

internal static class OpenAICodexApi
{
    public static void Map(IEndpointRouteBuilder endpoints, RouteGroupBuilder control)
    {
        endpoints.MapGet("/.well-known/jwks.json", (OpenAIEmulatorState state) => Results.Ok(state.Jwks()));
        control.MapGet("/workspace", (OpenAIEmulatorState state) => Workspace(state));
        control.MapPut("/workspace", (OpenAISeatPlan plan, OpenAIEmulatorState state) =>
        {
            if (OpenAIEmulatorState.PlanProblem(plan) is { } problem) return Results.BadRequest(new { error = problem });
            return state.ConfigureWorkspace(plan) ? Workspace(state) : Results.Conflict(new { error = "workspace already has seats" });
        });
        control.MapGet("/seats", (OpenAIEmulatorState state) => state.Seats);
        control.MapGet("/seat-calls", (OpenAIEmulatorState state) => state.SeatCalls);
        control.MapPost("/seats", (OpenAISeatSeed body, OpenAIEmulatorState state) =>
        {
            if (OpenAIEmulatorState.SeatProblem(body) is { } problem) return Results.BadRequest(new { error = problem });
            return state.CreateSeat(body) is { } seat ? Results.Ok(state.IssueToken(seat))
                : Results.Conflict(new { error = "seat already exists" });
        });
        control.MapPost("/seats/{userId}/token", (string userId, OpenAIEmulatorState state) =>
            state.Seats.FirstOrDefault(s => s.UserId == userId) is { } seat ? Results.Ok(state.IssueToken(seat)) : Results.NotFound());
        control.MapDelete("/seats/{userId}/token", (string userId, OpenAIEmulatorState state) =>
            state.RevokeToken(userId) ? Results.NoContent() : Results.NotFound());
        control.MapPut("/config/bundle", (CodexBundle bundle, OpenAIEmulatorState state) =>
        {
            if (bundle.ConfigToml?.EnterpriseManaged is null || bundle.RequirementsToml?.EnterpriseManaged is null)
                return Results.BadRequest(new { error = "config_toml and requirements_toml must contain enterprise_managed arrays" });
            state.SetBundle(bundle);
            return Results.NoContent();
        });

        var api = endpoints.MapGroup("/backend-api");
        api.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var state = http.RequestServices.GetState();
            if (state.FindSeat(OpenAIDataPlane.Bearer(http)) is not { } seat)
                return OpenAIErrors.Error(http, 401, "invalid_token", "Invalid or expired ChatGPT access token.");
            http.Items[typeof(OpenAISeatSeed)] = seat;
            OpenAIErrors.Stamp(http);
            return await next(context);
        });
        api.MapGet("/wham/accounts/check", (OpenAIEmulatorState state) => Results.Ok(new
        {
            accounts = new[] { new { id = state.SeatPlan.WorkspaceId, name = state.SeatPlan.WorkspaceName,
                workspace_backend_origin = "NO_CONSTRAINT", account_routing_override = "NO_CONSTRAINT" } },
        }));
        api.MapGet("/wham/config/bundle", (OpenAIEmulatorState state) =>
            state.FetchBundle() is { } bundle ? Results.Ok(bundle) : Results.NotFound());
        api.MapGet("/codex/models", () => Results.Ok(new { models = Array.Empty<object>() }));
        api.MapPost("/codex/responses", Responses);
        // WebSocket upgrades and optional settings, plugin, MCP and analytics calls are unsupported.
        api.MapGet("/codex/responses", () => Results.NotFound());
        api.MapGet("/wham/settings/user", () => Results.NotFound());
        api.MapGet("/ps/plugins/{**path}", () => Results.NotFound());
        api.MapGet("/ps/mcp", () => Results.NotFound());
        api.MapPost("/codex/analytics-events/events", () => Results.NotFound());
    }

    private static IResult Workspace(OpenAIEmulatorState state) => Results.Ok(new
    {
        id = state.SeatPlan.WorkspaceId, name = state.SeatPlan.WorkspaceName, state.SeatPlan.PlanType, state.Seats,
    });

    private static async Task<IResult> Responses(HttpContext http, OpenAIEmulatorState state)
    {
        var headers = http.Request.Headers;
        var seat = (OpenAISeatSeed)http.Items[typeof(OpenAISeatSeed)]!;
        var call = new SeatCall(state.Time.GetUtcNow(), state.SeatPlan.WorkspaceId, seat.UserId, null,
            headers["x-client-request-id"].FirstOrDefault(), headers["conversation_id"].FirstOrDefault(),
            headers["session-id"].FirstOrDefault() ?? headers["session_id"].FirstOrDefault(), headers["thread-id"].FirstOrDefault(),
            400, 0, 0);

        IResult Invalid(string message, string? param = null)
        {
            var (primary, secondary, _) = state.RecordSeat(call);
            SeatHeaders(http, state.SeatPlan.PlanType, primary, secondary);
            return OpenAIErrors.Error(http, 400, param is null ? null : "missing_required_parameter", message, param);
        }

        JsonObject? body;
        try
        {
            // ChatGPT-authenticated Codex compresses the Responses body by default.
            using var decoded = headers.ContentEncoding == "zstd" ? new DecompressionStream(http.Request.Body, leaveOpen: true) : null;
            body = await JsonNode.ParseAsync(decoded ?? http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ZstdException or InvalidDataException)
        {
            return Invalid("Could not parse the Responses request.");
        }
        if (body?["model"] is not JsonValue value || !value.TryGetValue<string>(out var model) || string.IsNullOrWhiteSpace(model))
            return Invalid("you must provide a model parameter", "model");
        call = call with { Model = model };
        if (body["input"] is null)
            return Invalid("Missing required parameter: 'input'.", "input");

        var (text, input, output) = OpenAIDataPlane.CodexReply(model, body);
        var (primary, secondary, limited) = state.RecordSeat(call with { Status = 200, InputTokens = input, OutputTokens = output });
        SeatHeaders(http, state.SeatPlan.PlanType, primary, secondary);
        if (limited is not null)
            return Results.Json(new
            {
                error = new { type = "usage_limit_reached", message = "You have reached your Codex usage limit.",
                    plan_type = state.SeatPlan.PlanType, resets_at = limited.Reset, limit_window_minutes = limited.Minutes },
            }, statusCode: 429);

        var events = OpenAIDataPlane.ResponseStream(model, text, (input, 0, output, 0), false, body, state.Behaviour.ChunkSize);
        return Results.Text(events, "text/event-stream", Encoding.UTF8);
    }

    private static void SeatHeaders(HttpContext http, string planType, SeatWindow primary, SeatWindow secondary)
    {
        var headers = http.Response.Headers;
        headers["x-codex-plan-type"] = planType;
        foreach (var (name, window) in new[] { ("primary", primary), ("secondary", secondary) })
        {
            headers[$"x-codex-{name}-used-percent"] = window.Percent.ToString(CultureInfo.InvariantCulture);
            headers[$"x-codex-{name}-window-minutes"] = window.Minutes.ToString(CultureInfo.InvariantCulture);
            headers[$"x-codex-{name}-reset-at"] = window.Reset.ToString(CultureInfo.InvariantCulture);
        }
        headers["x-codex-credits-has-credits"] = "false";
        headers["x-codex-credits-unlimited"] = "false";
        headers["x-codex-credits-balance"] = "0";
    }
}
