using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator;

/// <summary>
/// The domain extensions of port contract P§4.6-P§4.9 under <c>/x/agentics</c>: project attributes and
/// members, the directory, the catalogue (blueprints, initiatives, data products with snapshots, access
/// requests) and the activity feed. Usage and limits live in <see cref="Usage"/>.
/// </summary>
internal static partial class Domain
{
    /// <summary>Members of <c>agentics.project</c> the platform owns: never stored from a client.</summary>
    private static readonly string[] Reserved = ["members", "owner", "repo", "unknown"];

    [GeneratedRegex("^[A-Za-z_$][A-Za-z0-9_$]{0,63}$")]
    private static partial Regex JsIdentifier();

    public static void Map(RouteGroupBuilder x)
    {
        x.MapPut("/projects/{p}/attributes", PutAttributes);
        x.MapPut("/projects/{p}/members/{username}", PutMember);
        x.MapDelete("/projects/{p}/members/{username}", DeleteMember);
        x.MapGet("/directory", Directory);
        x.MapGet("/blueprints", Blueprints);
        x.MapGet("/initiatives", Initiatives);
        x.MapGet("/data-products", DataProducts);
        x.MapGet("/data-products/{id}/snapshot.json", (HttpContext c, string id) => Snapshot(c, id, js: false));
        x.MapGet("/data-products/{id}/snapshot.js", (HttpContext c, string id) => Snapshot(c, id, js: true));
        x.MapPost("/access-requests", (Delegate)CreateAccessRequest);
        x.MapGet("/access-requests", ListAccessRequests);
        x.MapPost("/access-requests/{id}/decide", Decide);
        x.MapGet("/activity", Activity);
        x.MapGet("/usage", (Delegate)Usage.Extended);
        x.MapGet("/limits", Usage.LimitsView);
    }

    // ---- helpers ----

    private static IResult Json(JsonNode node, int status = 200) =>
        Results.Content(node.ToJsonString(Wire.Options), "application/json", statusCode: status);

    private static (EmulatorConfig Config, PlatformStore Store) Services(HttpContext c) =>
        (c.RequestServices.GetRequiredService<EmulatorConfig>(), c.RequestServices.GetRequiredService<PlatformStore>());

    private static async Task<JsonObject?> ReadBody(HttpContext context)
    {
        try
        {
            using var reader = new StreamReader(context.Request.Body);
            var text = await reader.ReadToEndAsync(context.RequestAborted);
            if (string.IsNullOrWhiteSpace(text)) return [];
            return JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A client's <c>agentics.project</c> without the members the platform owns.</summary>
    public static JsonObject CleanAttributes(JsonObject attributes)
    {
        var clean = (JsonObject)attributes.DeepClone();
        foreach (var r in Reserved) clean.Remove(r);
        return clean;
    }

    /// <summary>Whether project reads carry <c>extensions["agentics.project"]</c> at all. A platform with
    /// none of the features keeps its §8.4 bodies unchanged.</summary>
    public static bool Wired(EmulatorConfig c) =>
        c.Git.Enabled || c.Departments.Count > 0 || c.Catalogue is not null || c.SeedProjects.Any(s => s.Attributes is not null);

    public static string? Owner(ProjectRecord p) => p.Members.FirstOrDefault(m => m.Value == "owner").Key;

    public static string? Attr(ProjectRecord p, string name) => Grants.Str(p.Attributes?[name]);

    /// <summary>The project's prompt: its own attribute, else its blueprint's.</summary>
    public static string? SuggestedPrompt(EmulatorConfig c, ProjectRecord p) =>
        Attr(p, "suggestedPrompt") ?? c.Catalogue?.FindBlueprint(Attr(p, "blueprintId"))?.SuggestedPrompt;

    /// <summary>
    /// <c>extensions["agentics.project"]</c> (P§4.6). <paramref name="full"/> adds <c>purpose</c> and
    /// <c>suggestedPrompt</c> (project reads); summaries leave them out. Values the config does not know
    /// (department, blueprint) are stored and flagged in <c>unknown</c> (O-30), never refused.
    /// </summary>
    public static JsonObject ProjectMember(EmulatorConfig c, ProjectRecord p, bool full)
    {
        var o = p.Attributes?.DeepClone() as JsonObject ?? new JsonObject();
        if (!full) { o.Remove("purpose"); o.Remove("suggestedPrompt"); }
        o["owner"] = Owner(p);
        o["repo"] = c.Git.Enabled ? GitEndpoints.RepoMember(c, p) : null;
        if (full) o["suggestedPrompt"] = SuggestedPrompt(c, p);
        var unknown = new JsonArray();
        if (Attr(p, "department") is { } d && c.Departments.Count > 0 && c.FindDepartment(d) is null) unknown.Add("department");
        if (Attr(p, "blueprintId") is { } b && c.Catalogue is { Blueprints.Count: > 0 } cat && cat.FindBlueprint(b) is null) unknown.Add("blueprintId");
        if (unknown.Count > 0) o["unknown"] = unknown;
        return o;
    }

    /// <summary>The <c>agentics.profile</c> member for a person in the directory (P§4.7); null otherwise.</summary>
    public static JsonObject? Profile(EmulatorConfig c, string username)
    {
        var user = c.FindUser(username);
        if (user is null || !user.HasProfile) return null;
        var dept = user.Department is { } key
            ? new JsonObject { ["key"] = key, ["name"] = c.FindDepartment(key)?.Name ?? key }
            : null;
        return new JsonObject { ["jobTitle"] = user.JobTitle, ["department"] = dept, ["site"] = user.Site, ["admin"] = user.Admin };
    }

    private static bool OwnerOrAdmin(ProjectRecord p, Caller caller) =>
        caller.IsAdmin || ControlPlane.Membership(p, caller) == "owner";

    /// <summary>Finds a project the caller can see. 404 otherwise, as on /api/v1.</summary>
    private static IResult? Visible(HttpContext context, PlatformStore store, Caller caller, string p, out ProjectRecord? project)
    {
        project = Ids.IsId(p) ? store.Project(p) : null;
        if (project is null || ControlPlane.Membership(project, caller) is null)
        {
            project = null;
            return Problem.NotFound(context, $"No project '{p}'.");
        }
        return null;
    }

    public static void Record(PlatformStore store, string actor, string kind, string? project, string text, string? link = null) =>
        store.AppendActivity(new ActivityRecord
        {
            At = DateTimeOffset.UtcNow, Actor = actor, Kind = kind, Project = project, Text = text,
            Link = link ?? (project is null ? null : $"#/projects/{project}"),
        });

    // ---- P§4.6 attributes and members ----

    /// <summary>Applies <c>extensions["agentics.project"]</c> of a §8.5 create (P§4.6). Call with the gate held.
    /// Members are known to exist (checked before create).</summary>
    public static void ApplyOnCreate(EmulatorConfig c, PlatformStore store, ProjectRecord project, JsonObject? member, Caller caller)
    {
        if (member is null) return;
        var attributes = CleanAttributes(member);
        if (attributes.Count > 0) project.Attributes = attributes;
        foreach (var username in Grants.Strings(member["members"]))
        {
            var user = c.FindUser(username);
            if (user is null || project.Members.ContainsKey(user.Username)) continue;
            project.Members[user.Username] = "member";
            Record(store, caller.Name, "member.added", project.Id, $"{caller.Name} added {user.Name} to {project.DisplayName}.");
        }
    }

    /// <summary>The first member of <c>members</c> no one can sign in as, or null.</summary>
    public static string? UnknownMember(EmulatorConfig c, JsonObject? member) =>
        member is null ? null : Grants.Strings(member["members"]).FirstOrDefault(u => c.FindUser(u) is null);

    private static async Task<IResult> PutAttributes(HttpContext context, string p)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        lock (store.Gate)
        {
            if (Visible(context, store, caller, p, out var project) is { } fail) return fail;
            if (!OwnerOrAdmin(project!, caller)) return Problem.Of(context, 403, "forbidden", $"Only the owner of {p} or an admin may change its attributes.");
            var merged = project!.Attributes?.DeepClone() as JsonObject ?? new JsonObject();
            foreach (var (name, value) in CleanAttributes(body))
            {
                if (value is null) merged.Remove(name);
                else merged[name] = value.DeepClone();
            }
            project.Attributes = merged.Count == 0 ? null : merged;
            store.Save();
            return Json(ProjectMember(config, project, full: true));
        }
    }

    private static async Task<IResult> PutMember(HttpContext context, string p, string username)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var body = await ReadBody(context) ?? [];
        var membership = Grants.Str(body["membership"]) ?? "member";
        if (membership != "member") return Problem.Invalid(context, "membership must be \"member\". Ownership is not transferred here.");
        lock (store.Gate)
        {
            if (Visible(context, store, caller, p, out var project) is { } fail) return fail;
            if (!OwnerOrAdmin(project!, caller)) return Problem.Of(context, 403, "forbidden", $"Only the owner of {p} or an admin may change its members.");
            var user = config.FindUser(username);
            if (user is null) return Problem.Of(context, 422, "unknown_user", $"No one called '{username}' can sign in to this platform.");
            var existing = project!.Members.TryGetValue(user.Username, out var current);
            if (!existing)
            {
                project.Members[user.Username] = "member";
                store.Save();
                Record(store, caller.Name, "member.added", p, $"{caller.Name} added {user.Name} to {project.DisplayName}.");
            }
            return Json(new JsonObject { ["project"] = p, ["username"] = user.Username, ["membership"] = existing ? current : "member" }, existing ? 200 : 201);
        }
    }

    private static async Task<IResult> DeleteMember(HttpContext context, string p, string username)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var mirror = context.RequestServices.GetRequiredService<UpstreamMirror>();
        List<CredentialRecord> revoked;
        lock (store.Gate)
        {
            if (Visible(context, store, caller, p, out var project) is { } fail) return fail;
            if (!OwnerOrAdmin(project!, caller)) return Problem.Of(context, 403, "forbidden", $"Only the owner of {p} or an admin may change its members.");
            var key = project!.Members.Keys.FirstOrDefault(k => string.Equals(k, username, StringComparison.OrdinalIgnoreCase));
            if (key is null) return Problem.NotFound(context, $"{username} is not a member of {p}.");
            if (project.Members[key] == "owner")
                return Problem.Of(context, 409, "owner_cannot_be_removed", $"{key} owns {p} and cannot be removed.");
            project.Members.Remove(key);
            // The person's developer keys on every registration of p stop working now.
            var now = DateTimeOffset.UtcNow;
            revoked = store.Doc.Credentials
                .Where(c => c.Project == p && c.RevokedAt is null && string.Equals(c.Developer, key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var c in revoked) c.RevokedAt = now;
            store.Save();
            var name = config.FindUser(key)?.Name ?? key;
            Record(store, caller.Name, "member.removed", p, $"{caller.Name} removed {name} from {project.DisplayName}.");
        }
        foreach (var c in revoked)
        {
            try
            {
                if (await mirror.RemoveAsync(c, context.RequestAborted))
                    lock (store.Gate) { c.UpstreamRemoved = true; store.Save(); }
            }
            catch (HttpRequestException) { /* the mirror loop retries */ }
            await context.RequestServices.GetRequiredService<Native.NativeKeys>().RevokedAsync(c, context.RequestAborted);
        }
        return Results.NoContent();
    }

    // ---- P§4.7 directory ----

    private static IResult Directory(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var departments = new JsonArray();
        lock (store.Gate)
            foreach (var d in config.Departments)
                departments.Add(new JsonObject
                {
                    ["key"] = d.Key, ["name"] = d.Name,
                    ["projectCount"] = store.Doc.Projects.Count(p => string.Equals(Attr(p, "department"), d.Key, StringComparison.OrdinalIgnoreCase)),
                });
        var people = new JsonArray(config.Users.Select(u => (JsonNode)new JsonObject
        {
            ["username"] = u.Username, ["name"] = u.Name, ["department"] = u.Department, ["jobTitle"] = u.JobTitle,
            ["site"] = u.Site, ["admin"] = u.Admin,
        }).ToArray());
        return Json(new JsonObject { ["departments"] = departments, ["people"] = people });
    }

    // ---- P§4.8 catalogue ----

    private static (Caller? Caller, IResult? Error, EmulatorConfig Config, PlatformStore Store, CatalogueConfig? Catalogue) Catalogue(HttpContext context)
    {
        var (config, store) = Services(context);
        if (config.Catalogue is null) return (null, Results.NotFound(), config, store, null);
        var (caller, error) = ControlPlane.Authenticate(context);
        return (caller, error, config, store, config.Catalogue);
    }

    private static IResult Blueprints(HttpContext context)
    {
        var (caller, error, _, _, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        return Json(new JsonObject
        {
            ["blueprints"] = new JsonArray(catalogue!.Blueprints.Select(b => (JsonNode)new JsonObject
            {
                ["id"] = b.Id, ["name"] = b.Name, ["description"] = b.Description, ["youGet"] = b.YouGet?.DeepClone(),
                ["suggestedPrompt"] = b.SuggestedPrompt,
            }).ToArray()),
        });
    }

    /// <summary>
    /// The stage rule (P§4.8, O-07): <c>builtin</c> → production; a linked project with a PROD approval,
    /// or whose <c>status</c> maps to production in <c>catalogue.stageByStatus</c> → production; one that
    /// maps to pilot → pilot; any linked project → project; none → idea. Linked projects are the ones that
    /// exist, so a configured <c>projectId</c> stays <c>idea</c> until someone creates it.
    /// </summary>
    internal static string Stage(CatalogueConfig catalogue, bool builtin, IReadOnlyCollection<ProjectRecord> linked)
    {
        if (builtin) return "production";
        string? Mapped(ProjectRecord p) => Attr(p, "status") is { } s && catalogue.StageByStatus.TryGetValue(s, out var stage) ? stage : null;
        if (linked.Any(p => p.Pipeline?.Prod is not null || Mapped(p) == "production")) return "production";
        if (linked.Any(p => Mapped(p) == "pilot")) return "pilot";
        return linked.Count > 0 ? "project" : "idea";
    }

    private static IResult Initiatives(HttpContext context)
    {
        var (caller, error, config, store, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        var list = new JsonArray();
        lock (store.Gate)
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var i in catalogue!.Initiatives)
            {
                var ids = new List<string>();
                if (i.ProjectId is { Length: > 0 } pid) ids.Add(pid);
                ids.AddRange(i.Projects ?? []);
                ids.AddRange(store.Doc.Projects.Where(p => Attr(p, "initiativeId") == i.Id).Select(p => p.Id));
                var linked = ids.Distinct(StringComparer.Ordinal).Select(store.Project).OfType<ProjectRecord>().ToList();
                foreach (var p in linked) covered.Add(p.Id);
                var first = linked.FirstOrDefault();
                var departments = i.Departments is { Count: > 0 } ds ? ds : i.Department is { } d ? [d] : [];
                list.Add(new JsonObject
                {
                    ["id"] = i.Id, ["name"] = i.Name, ["description"] = i.Description,
                    ["department"] = i.Department ?? departments.FirstOrDefault(),
                    ["departments"] = new JsonArray(departments.Select(x => (JsonNode)x).ToArray()),
                    ["companyWide"] = i.CompanyWide, ["origin"] = i.Origin, ["blueprintId"] = i.BlueprintId,
                    ["stage"] = Stage(catalogue, i.Builtin, linked),
                    ["projectId"] = first?.Id,
                    ["projects"] = new JsonArray(linked.Select(p => (JsonNode)p.Id).ToArray()),
                    ["projectStatus"] = first is null ? null : Attr(first, "status"),
                    ["builtin"] = i.Builtin, ["href"] = i.Href,
                });
            }
            // Projects built from a blueprint that no initiative covers, when the caller can see them.
            foreach (var p in store.Doc.Projects.OrderBy(p => p.CreatedAt))
            {
                if (covered.Contains(p.Id) || Attr(p, "blueprintId") is not { } blueprint) continue;
                if (ControlPlane.Membership(p, caller) is null) continue;
                var dept = Attr(p, "department");
                list.Add(new JsonObject
                {
                    ["id"] = p.Id, ["name"] = p.DisplayName, ["description"] = Attr(p, "purpose"),
                    ["department"] = dept, ["departments"] = dept is null ? new JsonArray() : new JsonArray(dept),
                    ["companyWide"] = false, ["origin"] = "blueprint", ["blueprintId"] = blueprint,
                    ["stage"] = Stage(catalogue, false, [p]), ["projectId"] = p.Id, ["projects"] = new JsonArray(p.Id),
                    ["projectStatus"] = Attr(p, "status"), ["builtin"] = false, ["href"] = null,
                });
            }
        }
        return Json(new JsonObject { ["initiatives"] = list });
    }

    /// <summary>Whether a project may read a data product: open to all, or granted (seed or approved request).</summary>
    internal static bool Granted(PlatformStore store, DataProductConfig product, string project) =>
        product.OpenToAll || store.Doc.DataGrants.Any(g => g.Project == project && g.DataProduct == product.Id);

    private static IResult DataProducts(HttpContext context)
    {
        var (caller, error, _, store, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        var products = new JsonArray();
        lock (store.Gate)
            foreach (var d in catalogue!.DataProducts)
            {
                var granted = store.Doc.DataGrants.Where(g => g.DataProduct == d.Id)
                    .Select(g => store.Project(g.Project)).OfType<ProjectRecord>()
                    .Where(p => ControlPlane.Membership(p, caller) is not null)
                    .Select(p => (JsonNode)p.Id).ToArray();
                products.Add(new JsonObject
                {
                    ["id"] = d.Id, ["name"] = d.Name, ["kind"] = d.Kind, ["owner"] = d.Owner, ["department"] = d.Department ?? d.Owner,
                    ["description"] = d.Description, ["sensitivity"] = d.Sensitivity,
                    ["access"] = d.OpenToAll ? "granted" : "requestable",
                    ["tags"] = new JsonArray(d.Tags.Select(t => (JsonNode)t).ToArray()),
                    ["grantedToProjects"] = new JsonArray(granted),
                    ["snapshot"] = !string.IsNullOrWhiteSpace(d.Snapshot),
                });
            }
        var rules = new JsonArray(catalogue!.Rules.Select(r => (JsonNode)new JsonObject { ["id"] = r.Id, ["title"] = r.Title, ["text"] = r.Text }).ToArray());
        return Json(new JsonObject { ["dataProducts"] = products, ["rules"] = rules });
    }

    /// <summary>
    /// <c>…/snapshot.json</c> and <c>…/snapshot.js</c> (P§4.8, O-08): the L3 key of a project that may read
    /// the product, or the L2 sign-in of a member of one. No CORS. 401, 403 <c>access_required</c>, 404.
    /// </summary>
    private static async Task<IResult> Snapshot(HttpContext context, string id, bool js)
    {
        var (config, store) = Services(context);
        if (config.Catalogue is null) return Results.NotFound();
        var who = GitEndpoints.Identify(context, GitEndpoints.Presented(context.Request));
        if (who.Kind is GitEndpoints.Kind.None or GitEndpoints.Kind.Reader)
            return Problem.Unauthorized(context, "Use a project's key, or sign in.");
        var product = config.Catalogue.FindDataProduct(id);
        if (product is null) return Problem.NotFound(context, $"No data product '{id}'.");
        lock (store.Gate)
        {
            var allowed = who.Kind == GitEndpoints.Kind.Key
                ? Granted(store, product, who.KeyProject!)
                : product.OpenToAll || who.Caller!.IsAdmin
                  || store.Doc.Projects.Any(p => ControlPlane.Membership(p, who.Caller!) is not null && Granted(store, product, p.Id));
            if (!allowed)
                return Problem.Of(context, 403, "access_required", $"No project of yours has access to {product.Name}. Ask for it in the data catalogue.");
        }
        if (string.IsNullOrWhiteSpace(product.Snapshot)) return Problem.NotFound(context, $"{product.Name} has no snapshot.");
        var root = Path.GetFullPath(store.DataDir);
        var path = Path.GetFullPath(Path.Combine(root, product.Snapshot));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) || !File.Exists(path))
            return Problem.NotFound(context, $"The snapshot of {product.Name} is not there.");
        var json = await File.ReadAllTextAsync(path, context.RequestAborted);
        context.Response.Headers.CacheControl = "no-store";
        if (!js) return Results.Content(json, "application/json");
        var global = product.JsGlobal is { } g && JsIdentifier().IsMatch(g) ? g : Regex.Replace(product.Id.ToUpperInvariant(), "[^A-Z0-9_]", "_");
        return Results.Content($"window.{global} = {json.Trim()};\n", "application/javascript");
    }

    // ---- P§4.8 access requests ----

    private static JsonObject Render(AccessRequestRecord r) => new()
    {
        ["id"] = r.Id, ["dataProduct"] = r.DataProduct, ["project"] = r.Project, ["username"] = r.Username, ["reason"] = r.Reason,
        ["status"] = r.Status, ["createdAt"] = Time.Iso(r.CreatedAt), ["decidedBy"] = r.DecidedBy, ["decidedAt"] = Time.Iso(r.DecidedAt),
        ["note"] = r.Note,
    };

    private static async Task<IResult> CreateAccessRequest(HttpContext context)
    {
        var (caller, error, config, store, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        var productId = Grants.Str(body["dataProduct"]);
        if (string.IsNullOrWhiteSpace(productId)) return Problem.Invalid(context, "dataProduct is required.");
        var product = catalogue!.FindDataProduct(productId);
        if (product is null) return Problem.Invalid(context, $"No data product '{productId}'.");
        var projectId = Grants.Str(body["project"]);
        lock (store.Gate)
        {
            if (projectId is not null && Visible(context, store, caller, projectId, out _) is { } fail) return fail;
            var record = new AccessRequestRecord
            {
                Id = "ar-" + Ids.Ulid().ToLowerInvariant(), DataProduct = product.Id, Project = projectId, Username = caller.Username,
                Reason = Grants.Str(body["reason"]), Status = "pending", CreatedAt = DateTimeOffset.UtcNow,
            };
            store.Doc.AccessRequests.Add(record);
            store.Save();
            Record(store, caller.Name, "access.requested", projectId,
                $"{caller.Name} asked for access to {product.Name}{(projectId is null ? "" : $" for {projectId}")}.", "#/data");
            return Json(Render(record), 202);
        }
    }

    private static bool MayDecide(Caller caller, DataProductConfig? product) =>
        caller.IsAdmin || (product?.OwnerUsernames.Contains(caller.Username, StringComparer.OrdinalIgnoreCase) ?? false);

    private static IResult ListAccessRequests(HttpContext context)
    {
        var (caller, error, _, store, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        lock (store.Gate)
        {
            var list = store.Doc.AccessRequests
                .Where(r => string.Equals(r.Username, caller.Username, StringComparison.OrdinalIgnoreCase)
                            || MayDecide(caller, catalogue!.FindDataProduct(r.DataProduct)))
                .OrderByDescending(r => r.CreatedAt)
                .Select(r => (JsonNode)Render(r)).ToArray();
            return Json(new JsonObject { ["accessRequests"] = new JsonArray(list) });
        }
    }

    private static async Task<IResult> Decide(HttpContext context, string id)
    {
        var (caller, error, _, store, catalogue) = Catalogue(context);
        if (caller is null) return error!;
        var body = await ReadBody(context);
        var decision = Grants.Str(body?["decision"]);
        if (decision is not ("approve" or "deny")) return Problem.Invalid(context, "decision must be \"approve\" or \"deny\".");
        lock (store.Gate)
        {
            var record = store.Doc.AccessRequests.FirstOrDefault(r => r.Id == id);
            var product = record is null ? null : catalogue!.FindDataProduct(record.DataProduct);
            if (record is null) return Problem.NotFound(context, $"No access request '{id}'.");
            if (!MayDecide(caller, product)) return Problem.Of(context, 403, "forbidden", "Only an admin or the data product's owner may decide.");
            if (record.Status != "pending") return Problem.Of(context, 409, "conflict", $"{id} was already {record.Status}.");
            var now = DateTimeOffset.UtcNow;
            record.Status = decision == "approve" ? "approved" : "denied";
            record.DecidedBy = caller.Username;
            record.DecidedAt = now;
            record.Note = Grants.Str(body?["note"]);
            if (decision == "approve" && record.Project is { } project
                && !store.Doc.DataGrants.Any(g => g.Project == project && g.DataProduct == record.DataProduct))
                store.Doc.DataGrants.Add(new DataGrantRecord { Project = project, DataProduct = record.DataProduct, GrantedAt = now, GrantedBy = caller.Username });
            store.Save();
            Record(store, caller.Name, "access.decided", record.Project,
                $"{caller.Name} {record.Status} access to {product?.Name ?? record.DataProduct}{(record.Project is null ? "" : $" for {record.Project}")}.", "#/data");
            return Json(Render(record));
        }
    }

    // ---- P§4.9 activity ----

    private static IResult Activity(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        var limit = int.TryParse(context.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 200) : 20;
        var all = store.ActivitySnapshot();
        var items = new JsonArray();
        lock (store.Gate)
            foreach (var a in all.OrderByDescending(a => a.At).ThenByDescending(a => a.Id, StringComparer.Ordinal))
            {
                // Lines without a project are company news: everyone who can sign in sees them.
                if (a.Project is { } p && !caller.IsAdmin && (store.Project(p) is not { } project || ControlPlane.Membership(project, caller) is null)) continue;
                items.Add(new JsonObject
                {
                    ["id"] = a.Id, ["at"] = Time.Iso(a.At), ["actor"] = a.Actor, ["kind"] = a.Kind, ["project"] = a.Project,
                    ["text"] = a.Text, ["link"] = a.Link,
                });
                if (items.Count >= limit) break;
            }
        return Json(new JsonObject { ["items"] = items });
    }
}
