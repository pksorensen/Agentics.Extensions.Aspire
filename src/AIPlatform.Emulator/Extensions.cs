using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>
/// <c>/x/agentics/…</c>: not protocol endpoints, and no protocol flow depends on them (contracts C§3.9,
/// protocol-gaps G-10, G-11).
/// </summary>
internal static class AgenticsExtensions
{
    public static void Map(WebApplication app)
    {
        var x = app.MapGroup("/x/agentics");
        x.MapPost("/demo/device/approve", Approve);
        x.MapGet("/demo/users", (EmulatorConfig c) => c.DemoApproval
            ? Results.Json(new JsonObject
            {
                ["users"] = new JsonArray(c.Users.Select(u => (JsonNode)new JsonObject
                {
                    ["username"] = u.Username, ["name"] = u.Name, ["admin"] = u.Admin,
                }).ToArray()),
            }, Wire.Options)
            : Results.NotFound());
        x.MapGet("/portal/summary", (Delegate)Summary);
        GitEndpoints.Map(x);
        PipelineEndpoints.Map(x);
        McpProxy.Map(x);
        Domain.Map(x);
    }

    /// <summary>Headless stand-in for the person approving a device code: the same effect as the picker form.</summary>
    private static async Task<IResult> Approve(HttpContext context, EmulatorConfig config, SignInState state,
        IdentityProvider provider, TokenService tokens)
    {
        if (!config.DemoApproval) return Results.NotFound();
        JsonObject? body;
        try { body = await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted) as JsonObject; }
        catch (JsonException) { body = null; }
        if (body is null) return Problem.Invalid(context, "Body {userCode, username} is required.");
        var device = state.FindUserCode(Grants.Str(body["userCode"]));
        if (device is null) return Problem.NotFound(context, "Unknown, used or expired user code.");
        if (config.Brokered) return await ApproveBrokered(context, config, state, provider, tokens, device, body);
        var user = config.FindUser(Grants.Str(body["username"]));
        if (user is null) return Problem.Invalid(context, $"Unknown person '{Grants.Str(body["username"])}'.");
        var approve = Grants.Str(body["decision"]) != "deny";
        state.Decide(device, user.Username, approve);
        return Results.NoContent();
    }

    /// <summary>
    /// Brokered (contracts C§3.5b): plays the person at the identity provider's own sign-in page,
    /// exactly as a browser would (authorize, pick the person, callback), so the device code ends up
    /// approved with the provider's real tokens. Nothing is minted here.
    /// </summary>
    private static async Task<IResult> ApproveBrokered(HttpContext context, EmulatorConfig config, SignInState state,
        IdentityProvider provider, TokenService tokens, DeviceAuthorization device, JsonObject body)
    {
        var username = Grants.Str(body["username"]);
        if (string.IsNullOrWhiteSpace(username)) return Problem.Invalid(context, "username is required.");
        if (Grants.Str(body["decision"]) == "deny")
        {
            state.Decide(device, username, approve: false);
            return Results.NoContent();
        }
        var ct = context.RequestAborted;
        var (url, key) = await provider.AuthorizeUrlAsync(state, device, ct);
        var (code, returned, error) = await provider.HeadlessSignInAsync(url, username, ct);
        if (code is null || returned != key || !state.Pending.TryRemove(key, out var pending))
        {
            state.Pending.TryRemove(key, out _);
            return Problem.Invalid(context, error ?? "The identity provider's answer did not match the sign-in.");
        }
        var (outcome, _) = await Broker.CompleteAsync(config, state, provider, tokens, device, pending, code, ct);
        return outcome switch
        {
            "approved" => Results.NoContent(),
            "denied" => Problem.Of(context, 403, "access_denied", $"{username} may not be granted the requested scope."),
            _ => Problem.Invalid(context, $"The sign-in for {username} did not complete."),
        };
    }

    /// <summary>One call for the portal's first paint: a convenience aggregation of §8.2, §8.4, §8.7 and §14.2,
    /// plus per project its attributes, repo, pipeline and 30-day usage, and the caller's profile (P§4.11).</summary>
    private static async Task<IResult> Summary(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var pipelines = context.RequestServices.GetRequiredService<Pipelines>();
        var now = DateTimeOffset.UtcNow;
        var monthStart = Time.MonthStart(now);
        var thirtyDays = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-29);
        var domain = Domain.Wired(config);

        // Pipelines are a git read: only for projects with a repo, in parallel, outside the lock.
        List<string> withRepo;
        lock (store.Gate)
            withRepo = config.Git.Enabled
                ? store.Doc.Projects.Where(p => p.Repo is not null && ControlPlane.Membership(p, caller) is not null).Select(p => p.Id).ToList()
                : [];
        var reads = await Task.WhenAll(withRepo.Select(async id => (Id: id, Read: await pipelines.CommitsAsync(id, Pipelines.CommitLimit, context.RequestAborted))));
        var commitsById = reads.ToDictionary(r => r.Id, r => r.Read, StringComparer.Ordinal);

        var usage = Usage.Records(config, store, thirtyDays < monthStart ? thirtyDays : monthStart, now.AddDays(1), now).ToList();
        var projects = new JsonArray();
        var visible = new HashSet<string>(StringComparer.Ordinal);
        lock (store.Gate)
        {
            foreach (var p in store.Doc.Projects.OrderBy(p => p.Id, StringComparer.Ordinal))
            {
                if (ControlPlane.Membership(p, caller) is not { } membership) continue;
                visible.Add(p.Id);
                var apps = new JsonArray();
                foreach (var a in store.Doc.Apps.Where(a => a.Project == p.Id).OrderBy(a => a.Id, StringComparer.Ordinal))
                {
                    var stages = new JsonObject();
                    foreach (var reg in store.Doc.Registrations.Where(r => r.Project == p.Id && r.App == a.Id))
                        stages[reg.Stage] = Grants.Render(config, reg);
                    apps.Add(new JsonObject { ["id"] = a.Id, ["displayName"] = a.DisplayName, ["stages"] = stages });
                }
                var item = new JsonObject
                {
                    ["id"] = p.Id, ["displayName"] = p.DisplayName, ["tier"] = p.Tier, ["membership"] = membership, ["apps"] = apps,
                };
                if (domain || p.Attributes is not null)
                {
                    item["attributes"] = Domain.ProjectMember(config, p, full: true);
                    item["repo"] = config.Git.Enabled && p.Repo is not null
                        ? new JsonObject { ["remote"] = config.Git.RemoteFor(config.PublicUrl, p.Id) } : null;
                    JsonObject? pipeline = null;
                    if (commitsById.TryGetValue(p.Id, out var read))
                    {
                        var view = pipelines.View(p, read.Commits, read.Ok, now);
                        pipeline = new JsonObject
                        {
                            ["demoState"] = view["environments"]!["demo"]!["state"]!.DeepClone(),
                            ["prodCommit"] = view["environments"]!["prod"]!["commit"]?.DeepClone(),
                            ["pendingChanges"] = view["pendingChanges"]!.DeepClone(),
                        };
                    }
                    item["pipeline"] = pipeline;
                    var mine = usage.Where(u => u.Project == p.Id && u.Ts >= thirtyDays).ToList();
                    item["usage30d"] = new JsonObject
                    {
                        ["requests"] = mine.Sum(u => u.Requests),
                        ["inputTokens"] = mine.Sum(u => u.InputTokens),
                        ["outputTokens"] = mine.Sum(u => u.OutputTokens),
                    };
                    if (config.SeedProjects.FirstOrDefault(s => s.Id == p.Id)?.Display is { } display)
                        item["display"] = new JsonObject
                        {
                            ["liveTokensPerMinute"] = display.LiveTokensPerMinute,
                            ["lastActiveAt"] = display.LastActiveHoursAgo is { } h ? Time.Iso(now.AddHours(-h)) : null,
                        };
                }
                projects.Add(item);
            }
        }
        var rows = usage
            .Where(u => u.Ts >= monthStart && visible.Contains(u.Project))
            .GroupBy(u => u.Project)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (JsonNode)new JsonObject
            {
                ["project"] = g.Key,
                ["requests"] = g.Sum(u => u.Requests),
                ["inputTokens"] = g.Sum(u => u.InputTokens),
                ["outputTokens"] = g.Sum(u => u.OutputTokens),
                ["cachedInputTokens"] = g.Sum(u => u.CachedInputTokens),
                ["myRequests"] = g.Where(u => string.Equals(u.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)).Sum(u => u.Requests),
                ["myTokens"] = g.Where(u => string.Equals(u.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)).Sum(u => u.InputTokens + u.OutputTokens),
            }).ToArray();
        var me = new JsonObject
        {
            ["subject"] = caller.Subject, ["issuer"] = config.Issuer, ["name"] = caller.Name, ["username"] = caller.Username,
            ["kind"] = "person", ["scopes"] = new JsonArray(caller.AbstractScopes.Select(s => (JsonNode)s).ToArray()),
        };
        if (Domain.Profile(config, caller.Username) is { } profile) me["profile"] = profile;
        var body = new JsonObject
        {
            ["me"] = me,
            ["projects"] = projects,
            ["usageThisMonth"] = new JsonObject { ["from"] = Time.Iso(monthStart), ["rows"] = new JsonArray(rows) },
        };
        return Results.Content(body.ToJsonString(Wire.Options), "application/json");
    }
}

/// <summary>
/// CORS for the browser portal (contracts C§3.2): origins echoed from <c>allowedOrigins</c>, bearer
/// headers allowed, never credentials. L3 sends no CORS headers: browsers never hold keys.
/// </summary>
internal sealed class Cors(RequestDelegate next, EmulatorConfig config)
{
    private bool Covered(PathString path) =>
        path.Equals("/.well-known/ai-platform") || path.StartsWithSegments("/api/v1")
        || path.Equals("/idp/token") || path.Equals("/idp/jwks") || path.Equals("/idp/.well-known/openid-configuration")
        || ExtensionCovered(path)
        // The tool surface (toolgate contract T§7.2 item 6), only when a tool catalog is wired.
        || (config.ToolCatalogOn && (path.Equals(ToolCatalogProxy.McpPath) || path.Equals(ToolCatalogProxy.ResourceMetadataPath)));

    /// <summary>P§3: everything under <c>/x/agentics</c> except the paths no browser portal calls: the demo
    /// hooks, MCP, git smart HTTP, webhooks, setup scripts, <c>pipeline.json</c> and data snapshots.</summary>
    internal static bool ExtensionCovered(PathString path)
    {
        if (!path.StartsWithSegments("/x/agentics", out var rest)) return false;
        foreach (var excluded in new[] { "/demo", "/mcp", "/git", "/hooks", "/setup" })
            if (rest.StartsWithSegments(excluded)) return false;
        var value = rest.Value ?? "";
        if (value.StartsWith("/projects/", StringComparison.Ordinal) && value.EndsWith("/pipeline.json", StringComparison.Ordinal)) return false;
        if (value.StartsWith("/data-products/", StringComparison.Ordinal) && value.Contains("/snapshot.", StringComparison.Ordinal)) return false;
        return true;
    }

    public async Task Invoke(HttpContext context)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (origin.Length == 0 || !Covered(context.Request.Path))
        {
            await next(context);
            return;
        }
        var allowed = config.AllowedOrigins.Contains(Origin.Canonical(origin), StringComparer.OrdinalIgnoreCase);
        context.Response.Headers.Vary = "Origin";
        if (allowed)
        {
            context.Response.Headers.AccessControlAllowOrigin = origin;
            context.Response.Headers.AccessControlExposeHeaders = "etag, location, retry-after";
        }
        if (HttpMethods.IsOptions(context.Request.Method) && context.Request.Headers.ContainsKey("Access-Control-Request-Method"))
        {
            if (allowed)
            {
                context.Response.Headers.AccessControlAllowMethods = "GET, POST, PUT, DELETE";
                context.Response.Headers.AccessControlAllowHeaders = config.ToolCatalogOn
                    ? "authorization, content-type, if-none-match, if-match, mcp-protocol-version, api-key"
                    : "authorization, content-type, if-none-match";
                context.Response.Headers.AccessControlMaxAge = "600";
            }
            context.Response.StatusCode = allowed ? 204 : 403;
            return;
        }
        await next(context);
    }
}
