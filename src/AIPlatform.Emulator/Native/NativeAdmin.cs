using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Operator verbs for upstreams whose provider owns keys of its own (<see cref="INativeKeyAdmin"/>), outside the
/// protocol, admin-scoped like the §8.10 verbs. Never a key value in an answer: ids, names, counts and usage.
/// <list type="bullet">
/// <item><c>POST /api/v1/admin/upstreams/{id}/rotate</c> — rotate the provider-owned keys now (zero downtime).</item>
/// <item><c>GET /api/v1/admin/upstreams/{id}/native-usage</c> — what the upstream metered per key, for reconciliation.</item>
/// <item><c>GET /api/v1/admin/upstreams/{id}/keys</c>, <c>POST …/keys/{member}/suspend|resume</c> — a pool of
/// operator-made keys (<see cref="INativeKeyPoolAdmin"/>).</item>
/// </list>
/// </summary>
internal static class NativeAdmin
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/admin/upstreams/{id}/rotate", async (HttpContext c, string id) =>
        {
            if (Admin(c, id, out var upstream, out var admin) is { } fail) return fail;
            var rotated = await admin!.RotateAsync(upstream!, c.RequestAborted);
            return Results.Json(new JsonObject { ["upstream"] = upstream!.Id, ["rotated"] = rotated });
        });
        api.MapGet("/admin/upstreams/{id}/native-usage", async (HttpContext c, string id) =>
        {
            if (Admin(c, id, out var upstream, out var admin) is { } fail) return fail;
            var report = await admin!.ReportAsync(upstream!, c.RequestAborted);
            return report is null ? Problem.NotFound(c, $"Upstream '{id}' keeps no keys of its own to report on.") : Results.Json(report);
        });
        api.MapGet("/admin/upstreams/{id}/keys", async (HttpContext c, string id) =>
        {
            if (Pool(c, id, out var upstream, out var pool) is { } fail) return fail;
            var keys = await pool!.KeysAsync(upstream!, c.RequestAborted);
            return keys is null ? Problem.NotFound(c, $"Upstream '{id}' has no key pool.") : Results.Json(keys);
        });
        api.MapPost("/admin/upstreams/{id}/keys/{member}/suspend", (HttpContext c, string id, string member) => SetAsync(c, id, member, true));
        api.MapPost("/admin/upstreams/{id}/keys/{member}/resume", (HttpContext c, string id, string member) => SetAsync(c, id, member, false));
    }

    private static async Task<IResult> SetAsync(HttpContext c, string id, string member, bool suspended)
    {
        if (Pool(c, id, out var upstream, out var pool) is { } fail) return fail;
        try
        {
            var state = await pool!.SetSuspendedAsync(upstream!, member, suspended, c.RequestAborted);
            return state is null ? Problem.NotFound(c, $"Upstream '{id}' has no key '{member}'.") : Results.Json(state);
        }
        catch (NativeKeyUnavailableException e) { return Results.Json(new JsonObject { ["error"] = e.Message }, statusCode: 409); }
        catch (HttpRequestException e) { return Results.Json(new JsonObject { ["error"] = e.Message }, statusCode: 502); }
    }

    private static IResult? Pool(HttpContext context, string id, out UpstreamConfig? upstream, out INativeKeyPoolAdmin? pool)
    {
        pool = null;
        if (Admin(context, id, out upstream, out _, any: true) is { } fail) return fail;
        pool = context.RequestServices.GetRequiredService<NativeKeys>().ProviderOf(upstream!) as INativeKeyPoolAdmin;
        return pool is null ? Problem.NotFound(context, $"Upstream '{id}' has no key pool.") : null;
    }

    private static IResult? Admin(HttpContext context, string id, out UpstreamConfig? upstream, out INativeKeyAdmin? admin, bool any = false)
    {
        (upstream, admin) = (null, null);
        var (caller, error) = ControlPlane.Authenticate(context, develop: false);
        if (caller is null) return error!;
        if (!caller.IsAdmin) return Problem.Scope(context, "ai.admin");
        upstream = context.RequestServices.GetRequiredService<EmulatorConfig>().FindUpstream(id);
        if (upstream is null) return Problem.NotFound(context, $"No upstream '{id}'.");
        admin = context.RequestServices.GetRequiredService<NativeKeys>().ProviderOf(upstream) as INativeKeyAdmin;
        return admin is null && !any ? Problem.NotFound(context, $"Upstream '{id}' keeps no keys of its own.") : null;
    }
}
