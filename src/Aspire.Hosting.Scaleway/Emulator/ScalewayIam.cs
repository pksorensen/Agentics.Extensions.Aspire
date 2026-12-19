using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Aspire.Hosting.Scaleway.Emulator;

/// <summary>
/// The IAM API (<c>https://api.scaleway.com/iam/v1alpha1</c>) and the one Account call a platform uses to find the
/// Organization of its Project, as far as minting a key per registration needs them. Shapes and errors measured
/// 2026-12-14: <c>X-Auth-Token</c> authentication (401 <c>denied_authentication</c> for a key that does not exist, 403
/// <c>permissions_denied</c> for one without IAM rights), names of 1–64 runes (400 <c>invalid_arguments</c>), a
/// duplicate application name 409, the <c>name</c> and <c>policy_name</c> filters exact, a missing object 404
/// <c>not_found</c>, a key's <c>secret_key</c> only in the create answer, and a key without <c>expires_at</c> expiring
/// at the Organization's maximum. Assumed: the 409 body and the quota answer's status (its <c>quotas_exceeded</c>
/// type and details are the Go SDK's).
/// </summary>
internal static class ScalewayIam
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var iam = endpoints.MapGroup("/iam/v1alpha1");

        endpoints.MapGet("/account/v3/projects/{id}", (HttpContext http, string id) => Call(http, s =>
            string.Equals(id, s.ProjectId, StringComparison.OrdinalIgnoreCase)
                ? Results.Json(new JsonObject { ["id"] = s.ProjectId, ["name"] = "default", ["organization_id"] = s.OrganizationId, ["description"] = "" }, Web)
                : throw NotFoundProject(id)));

        iam.MapGet("/applications", (HttpContext http) => Call(http, s =>
        {
            var q = http.Request.Query;
            var list = s.Applications.Where(a => Filter(q, "name", a.Name) && Filter(q, "tag", a.Tags)).OrderBy(a => a.CreatedAt);
            return Page(http, "applications", list.Select(a => Application(s, a)));
        }));
        iam.MapPost("/applications", (HttpContext http) => Call(http, async s =>
        {
            var b = await Body(http);
            return Results.Json(Application(s, s.CreateApplication(Str(b, "name"), Str(b, "description"), Strs(b, "tags"))), Web);
        }));
        iam.MapGet("/applications/{id}", (HttpContext http, string id) => Call(http, s => Results.Json(Application(s, s.Application(id)), Web)));
        iam.MapDelete("/applications/{id}", (HttpContext http, string id) => Call(http, s => { s.DeleteApplication(id); return Results.NoContent(); }));

        iam.MapGet("/groups", (HttpContext http) => Call(http, s =>
        {
            var q = http.Request.Query;
            var list = s.Groups.Where(g => Filter(q, "name", g.Name) && Filter(q, "tag", g.Tags)
                && (!q.ContainsKey("application_ids") || q["application_ids"].Any(id => id is not null && g.ApplicationIds.Contains(id)))).OrderBy(g => g.CreatedAt);
            return Page(http, "groups", list.Select(Group));
        }));
        iam.MapPost("/groups", (HttpContext http) => Call(http, async s =>
        {
            var b = await Body(http);
            return Results.Json(Group(s.CreateGroup(Str(b, "name"), Str(b, "description"), Strs(b, "tags"))), Web);
        }));
        iam.MapGet("/groups/{id}", (HttpContext http, string id) => Call(http, s => Results.Json(Group(s.Group(id)), Web)));
        iam.MapPost("/groups/{id}/add-member", (HttpContext http, string id) => Call(http, async s =>
            Results.Json(Group(s.AddMember(id, Str(await Body(http), "application_id"))), Web)));
        iam.MapDelete("/groups/{id}", (HttpContext http, string id) => Call(http, s => { s.DeleteGroup(id); return Results.NoContent(); }));

        iam.MapGet("/policies", (HttpContext http) => Call(http, s =>
        {
            var q = http.Request.Query;
            var list = s.Policies.Where(p => Filter(q, "policy_name", p.Name) && Filter(q, "tag", p.Tags)
                && (!q.ContainsKey("application_ids") || q["application_ids"].Contains(p.ApplicationId))
                && (!q.ContainsKey("group_ids") || q["group_ids"].Contains(p.GroupId))).OrderBy(p => p.CreatedAt);
            return Page(http, "policies", list.Select(p => Policy(s, p)));
        }));
        iam.MapPost("/policies", (HttpContext http) => Call(http, async s =>
        {
            var b = await Body(http);
            var rules = (b["rules"] as JsonArray ?? []).OfType<JsonObject>().Select(r => new ScalewayState.IamRule(
                Strs(r, "permission_set_names") ?? [], Strs(r, "project_ids"), Str(r, "organization_id"))).ToList();
            return Results.Json(Policy(s, s.CreatePolicy(Str(b, "name"), Str(b, "description"), Strs(b, "tags"),
                Str(b, "application_id"), Str(b, "group_id"), rules)), Web);
        }));
        iam.MapDelete("/policies/{id}", (HttpContext http, string id) => Call(http, s => { s.DeletePolicy(id); return Results.NoContent(); }));

        iam.MapGet("/api-keys", (HttpContext http) => Call(http, s =>
        {
            var app = http.Request.Query["application_id"].FirstOrDefault();
            return Page(http, "api_keys", s.KeysOf(app).OrderBy(k => k.CreatedAt).Select(k => Key(s, k, withSecret: false)));
        }));
        iam.MapPost("/api-keys", (HttpContext http) => Call(http, async s =>
        {
            var b = await Body(http);
            DateTimeOffset? expires = Str(b, "expires_at") is { } e
                ? DateTimeOffset.Parse(e, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal) : null;
            return Results.Json(Key(s, s.CreateKey(Str(b, "application_id"), Str(b, "description"), Str(b, "default_project_id"), expires), withSecret: true), Web);
        }));
        iam.MapDelete("/api-keys/{accessKey}", (HttpContext http, string accessKey) => Call(http, s => { s.DeleteKey(accessKey); return Results.NoContent(); }));
    }

    // ---- authentication and errors ----

    // Handlers that take only an HttpContext bind as a RequestDelegate, which discards a returned IResult: Call writes it.
    private static Task Call(HttpContext http, Func<ScalewayState, IResult> act) => Call(http, s => Task.FromResult(act(s)));

    private static async Task Call(HttpContext http, Func<ScalewayState, Task<IResult>> act) => await (await Answer(http, act)).ExecuteAsync(http);

    private static async Task<IResult> Answer(HttpContext http, Func<ScalewayState, Task<IResult>> act)
    {
        var state = http.RequestServices.GetRequiredService<ScalewayState>();
        ScalewayInference.Stamp(http);
        switch (state.AuthenticateAdmin(http.Request.Headers["X-Auth-Token"].ToString()))
        {
            case ScalewayState.AdminAuth.Unknown:
                return Results.Json(new JsonObject { ["message"] = "authentication is denied", ["method"] = "api_key", ["reason"] = "not_found", ["type"] = "denied_authentication" }, Web, statusCode: 401);
            case ScalewayState.AdminAuth.NoPermission:
                return Results.Json(new JsonObject
                {
                    ["details"] = new JsonArray(new JsonObject { ["action"] = http.Request.Method == "GET" ? "read" : "write", ["resource"] = "iam", ["service"] = "iam" }),
                    ["message"] = "insufficient permissions", ["type"] = "permissions_denied",
                }, Web, statusCode: 403);
        }
        try { return await act(state); }
        catch (ScalewayState.IamException e) { return Results.Json(e.Body, Web, statusCode: e.Status); }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            return Results.Json(new JsonObject { ["message"] = "invalid argument(s)", ["type"] = "invalid_arguments" }, Web, statusCode: 400);
        }
    }

    private static ScalewayState.IamException NotFoundProject(string id) =>
        new(404, new JsonObject { ["message"] = "resource is not found", ["resource"] = "project", ["resource_id"] = id, ["type"] = "not_found" });

    // ---- request and list helpers ----

    private static async Task<JsonObject> Body(HttpContext http) =>
        await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject ?? throw new FormatException("not a JSON object");

    private static string? Str(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static IReadOnlyList<string>? Strs(JsonObject o, string name) =>
        o[name] is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;

    /// <summary>Measured: <c>name</c> and <c>policy_name</c> match the whole name only; <c>tag</c> one tag exactly.</summary>
    private static bool Filter(IQueryCollection q, string key, string value) => q[key].FirstOrDefault() is not { Length: > 0 } wanted || wanted == value;
    private static bool Filter(IQueryCollection q, string key, IReadOnlyList<string> tags) => q[key].FirstOrDefault() is not { Length: > 0 } wanted || tags.Contains(wanted);

    /// <summary><c>page</c> from 1, <c>page_size</c> up to 100 (default 20), and <c>total_count</c>.</summary>
    private static IResult Page(HttpContext http, string member, IEnumerable<JsonObject> all)
    {
        var list = all.ToList();
        var page = int.TryParse(http.Request.Query["page"], out var p) && p > 0 ? p : 1;
        var size = int.TryParse(http.Request.Query["page_size"], out var z) && z > 0 ? Math.Min(z, 100) : 20;
        return Results.Json(new JsonObject
        {
            [member] = new JsonArray(list.Skip((page - 1) * size).Take(size).Select(o => (JsonNode)o).ToArray()),
            ["total_count"] = list.Count,
        }, Web);
    }

    private static string Iso(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture);
    private static JsonArray Tags(IEnumerable<string> tags) => new(tags.Select(t => (JsonNode)t).ToArray());

    private static JsonObject Application(ScalewayState s, ScalewayState.IamApplication a) => new()
    {
        ["id"] = a.Id, ["name"] = a.Name, ["description"] = a.Description, ["organization_id"] = s.OrganizationId,
        ["created_at"] = Iso(a.CreatedAt), ["updated_at"] = Iso(a.CreatedAt), ["editable"] = true, ["deletable"] = true,
        ["managed"] = false, ["nb_api_keys"] = s.KeyCount(a.Id), ["tags"] = Tags(a.Tags),
    };

    private static JsonObject Group(ScalewayState.IamGroup g) => new()
    {
        ["id"] = g.Id, ["name"] = g.Name, ["description"] = g.Description, ["created_at"] = Iso(g.CreatedAt), ["updated_at"] = Iso(g.CreatedAt),
        ["application_ids"] = Tags(g.ApplicationIds), ["user_ids"] = new JsonArray(), ["tags"] = Tags(g.Tags),
        ["editable"] = true, ["deletable"] = true, ["managed"] = false,
    };

    private static JsonObject Policy(ScalewayState s, ScalewayState.IamPolicy p) => new()
    {
        ["id"] = p.Id, ["name"] = p.Name, ["description"] = p.Description, ["organization_id"] = s.OrganizationId,
        ["created_at"] = Iso(p.CreatedAt), ["updated_at"] = Iso(p.CreatedAt), ["editable"] = true, ["deletable"] = true, ["managed"] = false,
        ["nb_rules"] = p.Rules.Count, ["nb_scopes"] = p.Rules.Count, ["nb_permission_sets"] = p.Rules.Sum(r => r.PermissionSets.Count),
        ["tags"] = Tags(p.Tags), ["application_id"] = p.ApplicationId, ["group_id"] = p.GroupId,
    };

    private static JsonObject Key(ScalewayState s, ScalewayState.IamKey k, bool withSecret) => new()
    {
        ["access_key"] = k.Key.AccessKey, ["secret_key"] = withSecret ? k.Key.SecretKey : null, ["application_id"] = k.ApplicationId,
        ["description"] = k.Description, ["created_at"] = Iso(k.CreatedAt), ["updated_at"] = Iso(k.CreatedAt), ["expires_at"] = Iso(k.ExpiresAt),
        ["default_project_id"] = k.DefaultProjectId ?? s.ProjectId, ["editable"] = true, ["deletable"] = true, ["managed"] = false,
    };
}
