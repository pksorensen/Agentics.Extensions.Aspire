using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Operator verbs for upstreams whose provider owns keys of its own (<see cref="INativeKeyAdmin"/>), outside the
/// protocol, admin-scoped like the §8.10 verbs. Never a key value in an answer: ids, names, counts and usage.
/// <list type="bullet">
/// <item><c>POST /api/v1/admin/upstreams/{id}/rotate</c> — rotate the provider-owned keys now (zero downtime).</item>
/// <item><c>GET /api/v1/admin/upstreams/{id}/native-usage</c> — what the upstream metered per key, for reconciliation.</item>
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
    }

    private static IResult? Admin(HttpContext context, string id, out UpstreamConfig? upstream, out INativeKeyAdmin? admin)
    {
        (upstream, admin) = (null, null);
        var (caller, error) = ControlPlane.Authenticate(context, develop: false);
        if (caller is null) return error!;
        if (!caller.IsAdmin) return Problem.Scope(context, "ai.admin");
        upstream = context.RequestServices.GetRequiredService<EmulatorConfig>().FindUpstream(id);
        if (upstream is null) return Problem.NotFound(context, $"No upstream '{id}'.");
        admin = context.RequestServices.GetRequiredService<NativeKeys>().ProviderOf(upstream) as INativeKeyAdmin;
        return admin is null ? Problem.NotFound(context, $"Upstream '{id}' keeps no keys of its own.") : null;
    }
}
