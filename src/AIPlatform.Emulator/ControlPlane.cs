using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>L2: <c>/api/v1</c> (spec §8, §14.2). Bearer JWT only, problem+json errors.</summary>
internal static class ControlPlane
{
    public const string DevStage = "dev";
    public static readonly TimeSpan DeveloperKeyTtl = TimeSpan.FromHours(12);

    /// <summary>The stages this twin serves (contracts C§3.1: dev only).</summary>
    public static readonly IReadOnlyDictionary<string, (bool DeveloperKeys, string Approval)> Stages =
        new Dictionary<string, (bool, string)> { [DevStage] = (true, "none") };

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1");
        api.MapGet("/me", Me);
        api.MapGet("/models", Models);
        api.MapGet("/projects", ListProjects);
        api.MapPost("/projects", (Delegate)CreateProject);
        api.MapGet("/projects/{p}", GetProject);
        api.MapPut("/projects/{p}/apps/{a}", PutApp);
        api.MapPut("/projects/{p}/apps/{a}/stages/{s}", PutStage);
        api.MapGet("/projects/{p}/apps/{a}/stages/{s}", GetStage);
        api.MapDelete("/projects/{p}/apps/{a}/stages/{s}", DeleteStage);
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/credentials", MintCredential);
        api.MapGet("/projects/{p}/apps/{a}/stages/{s}/credentials", ListCredentials);
        api.MapGet("/projects/{p}/apps/{a}/stages/{s}/credentials/{id}", GetCredential);
        api.MapDelete("/projects/{p}/apps/{a}/stages/{s}/credentials/{id}", RevokeCredential);
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/credentials/{id}/commit", Commit);
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/approve", (HttpContext c, string p, string a, string s) => AdminVerb(c, p, a, s, "approve"));
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/suspend", (HttpContext c, string p, string a, string s) => AdminVerb(c, p, a, s, "suspend"));
        api.MapPost("/projects/{p}/apps/{a}/stages/{s}/resume", (HttpContext c, string p, string a, string s) => AdminVerb(c, p, a, s, "resume"));
        api.MapGet("/projects/{p}/deployers", GetDeployers);
        api.MapPut("/projects/{p}/deployers", PutDeployers);
        api.MapGet("/usage", Usage.Query);
        // Not offered in slice 1 (contracts C§3.1): answer as protocol 404s rather than bare ones.
        api.Map("/projects/{p}/apps/{a}/stages/{s}/workloads/{id}", (HttpContext c) => Problem.NotFound(c, "Workload bindings are not offered by this platform."));
        api.Map("/projects/{p}/apps/{a}/stages/{s}/vault-target", (HttpContext c) => Problem.NotFound(c, "Secret-store targets are not offered by this platform."));
        // Groups, the tool catalog, access requests, tool approvals and activity: forwarded when a tool catalog is wired (T§7.2).
        ToolCatalogProxy.Map(app, api);
        // Operator verbs for upstreams with keys of their own (rotate, usage report): admin only, never a key value.
        Native.NativeAdmin.Map(api);
        api.Map("/{**rest}", (HttpContext c) => Problem.NotFound(c, $"No control-plane endpoint at {c.Request.Path}."));
    }

    // ---- helpers ----

    /// <summary>spec §5.6: a bearer JWT from <c>auth.issuer</c> for <c>auth.audience</c>; never a key, never a cookie.</summary>
    internal static (Caller? Caller, IResult? Error) Authenticate(HttpContext context, bool develop = true)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return (null, Problem.Unauthorized(context, "No bearer token."));
        var token = header[7..].Trim();
        if (token.StartsWith(context.RequestServices.GetRequiredService<EmulatorConfig>().KeyPrefix, StringComparison.Ordinal))
            return (null, Problem.Unauthorized(context, "Keys are for the data plane. Sign in to use the control plane."));
        var tokens = context.RequestServices.GetRequiredService<TokenService>();
        var (caller, error) = tokens.Validate(token, DateTimeOffset.UtcNow);
        if (caller is null) return (null, Problem.Unauthorized(context, error!));
        if (develop && !caller.CanDevelop) return (null, Problem.Scope(context, "ai.develop"));
        return (caller, null);
    }

    internal static string? Membership(ProjectRecord project, Caller caller) =>
        project.Members.TryGetValue(caller.Username, out var m) ? m : caller.IsAdmin ? "member" : null;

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

    private static IResult Json(JsonNode node, int status = 200) =>
        Results.Content(node.ToJsonString(Wire.Options), "application/json", statusCode: status);

    private static (EmulatorConfig Config, PlatformStore Store) Services(HttpContext c) =>
        (c.RequestServices.GetRequiredService<EmulatorConfig>(), c.RequestServices.GetRequiredService<PlatformStore>());

    /// <summary>Validates ids, the project's existence and the caller's membership. 404 for invisible projects.</summary>
    private static IResult? Scope(HttpContext context, Caller caller, PlatformStore store, string p, out ProjectRecord? project, string? a = null, string? s = null, bool forWrite = false)
    {
        project = null;
        if (!Ids.IsId(p)) return Problem.Invalid(context, $"'{p}' is not a valid project id.");
        if (a is not null && !Ids.IsId(a)) return Problem.Invalid(context, $"'{a}' is not a valid app id.");
        if (s is not null && !Ids.IsId(s)) return Problem.Invalid(context, $"'{s}' is not a valid stage name.");
        project = store.Project(p);
        if (project is null) return Problem.NotFound(context, $"No project '{p}'.");
        if (Membership(project, caller) is null)
            return forWrite ? Problem.NotMember(context, p) : Problem.NotFound(context, $"No project '{p}'.");
        if (s is not null && !Stages.ContainsKey(s))
            return Problem.Of(context, 404, "unknown_stage", $"Stage '{s}' is not offered by this platform. Stages: {string.Join(", ", Stages.Keys)}.");
        return null;
    }

    // ---- §8.2 /me ----

    /// <summary>The caller's projects (spec §8.2), in the order <c>/me</c> lists them. Call with the store's gate held.</summary>
    internal static IEnumerable<(ProjectRecord Project, string Membership)> ProjectsOf(PlatformStore store, Caller caller)
    {
        foreach (var p in store.Doc.Projects.OrderBy(p => p.Id, StringComparer.Ordinal))
            if (Membership(p, caller) is { } m)
                yield return (p, m);
    }

    private static IResult Me(HttpContext context)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var projects = new JsonArray();
        lock (store.Gate)
            foreach (var (p, m) in ProjectsOf(store, caller))
                projects.Add(new JsonObject { ["id"] = p.Id, ["displayName"] = p.DisplayName, ["membership"] = m });
        return Json(new JsonObject
        {
            ["subject"] = caller.Subject,
            ["issuer"] = config.Issuer,
            ["name"] = caller.Name,
            ["username"] = caller.Username,
            ["kind"] = "person",
            ["scopes"] = new JsonArray(caller.AbstractScopes.Select(s => (JsonNode)s).ToArray()),
            ["projects"] = projects,
        }.WithProfile(config, caller.Username));
    }

    /// <summary><c>extensions["agentics.profile"]</c> on /me when the directory has the person (P§4.7).</summary>
    private static JsonObject WithProfile(this JsonObject body, EmulatorConfig config, string username)
    {
        if (Domain.Profile(config, username) is { } profile)
            body["extensions"] = new JsonObject { ["agentics.profile"] = profile };
        return body;
    }

    // ---- §8.3 /models ----

    internal static JsonObject Catalogue(EmulatorConfig config) => new()
    {
        ["models"] = new JsonArray(config.Models.Select(m => (JsonNode)new JsonObject
        {
            ["id"] = m.Id,
            ["family"] = m.Family,
            ["kinds"] = new JsonArray(m.Kinds.Select(k => (JsonNode)k).ToArray()),
            ["protocols"] = new JsonArray(m.Protocols.Select(k => (JsonNode)k).ToArray()),
            ["geography"] = new JsonArray(m.Geography.Select(k => (JsonNode)k).ToArray()),
            ["attestation"] = m.Attestation,
            ["pins"] = new JsonArray(),
            ["deprecatedAfter"] = null,
        }).ToArray()),
    };

    /// <summary><c>"c-&lt;first 12 hex of sha256(catalogue json)&gt;"</c>, quoted (contracts C§3.3).</summary>
    internal static string CatalogueEtag(EmulatorConfig config) =>
        "\"c-" + Ids.Sha256Hex(Catalogue(config).ToJsonString(Wire.Options))[..12] + "\"";

    private static IResult Models(HttpContext context)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var config = context.RequestServices.GetRequiredService<EmulatorConfig>();
        var etag = CatalogueEtag(config);
        context.Response.Headers.ETag = etag;
        if (context.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Split(',').Select(x => x.Trim()).Contains(etag)))
            return Results.StatusCode(304);
        var body = Catalogue(config);
        var result = new JsonObject { ["etag"] = etag };
        result["models"] = body["models"]!.DeepClone();
        return Json(result);
    }

    // ---- §8.4 / §8.5 projects ----

    internal static JsonObject RenderProject(EmulatorConfig config, PlatformStore store, ProjectRecord p)
    {
        var tier = config.Tiers.GetValueOrDefault(p.Tier) ?? config.Tiers[config.DefaultTier];
        var policy = config.ProjectPolicy;
        var mapping = new JsonObject();
        foreach (var (k, v) in p.RoleMapping.OrderBy(k => k.Key, StringComparer.Ordinal)) mapping[k] = v?.DeepClone();
        return new JsonObject
        {
            ["id"] = p.Id,
            ["displayName"] = p.DisplayName,
            ["tier"] = p.Tier,
            ["policy"] = new JsonObject
            {
                ["limits"] = new Limits { TokensPerMinute = tier.TokensPerMinute, TokensPerMonth = tier.TokensPerMonth, RequestsPerMinute = tier.RequestsPerMinute }.Render(),
                ["dataBoundary"] = new JsonArray(policy.DataBoundary.Select(b => (JsonNode)b).ToArray()),
                ["attestationFloor"] = policy.AttestationFloor,
                ["recording"] = new JsonObject
                {
                    ["allowed"] = policy.Recording.Allowed,
                    ["stages"] = new JsonArray(policy.Recording.Stages.Select(s => (JsonNode)s).ToArray()),
                },
                ["approval"] = new JsonObject(),
            },
            ["roleMapping"] = mapping,
            ["members"] = new JsonArray(p.Members.OrderBy(m => m.Value == "owner" ? 0 : 1).ThenBy(m => m.Key, StringComparer.Ordinal)
                .Select(m => (JsonNode)new JsonObject { ["username"] = m.Key, ["membership"] = m.Value }).ToArray()),
            ["apps"] = new JsonArray(store.Doc.Apps.Where(a => a.Project == p.Id).Select(a => a.Id).Order(StringComparer.Ordinal).Select(a => (JsonNode)a).ToArray()),
        }.WithProjectExtensions(config, p);
    }

    /// <summary>§5.3 vendor member on project reads: <c>extensions["agentics.project"]</c> (P§4.6). Only
    /// written when a feature that fills it is wired, so a plain platform's projects are unchanged.</summary>
    private static JsonObject WithProjectExtensions(this JsonObject body, EmulatorConfig config, ProjectRecord p, bool full = true)
    {
        if (!Domain.Wired(config) && p.Attributes is null) return body;
        body["extensions"] = new JsonObject { ["agentics.project"] = Domain.ProjectMember(config, p, full) };
        return body;
    }

    private static IResult ListProjects(HttpContext context)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var list = new JsonArray();
        lock (store.Gate)
            foreach (var p in store.Doc.Projects.Where(p => Membership(p, caller) is not null).OrderBy(p => p.Id, StringComparer.Ordinal))
                list.Add(new JsonObject { ["id"] = p.Id, ["displayName"] = p.DisplayName, ["tier"] = p.Tier }.WithProjectExtensions(config, p, full: false));
        return Json(new JsonObject { ["projects"] = list });
    }

    private static IResult GetProject(HttpContext context, string p)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project) is { } fail) return fail;
            return Json(RenderProject(config, store, project!));
        }
    }

    private static async Task<IResult> CreateProject(HttpContext context)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        if (!caller.IsAdmin && !config.SelfServiceProjects) return Problem.Scope(context, "ai.admin");
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        var displayName = Grants.Str(body["displayName"])?.Trim();
        var id = Grants.Str(body["id"]) ?? Ids.Slug(displayName);
        if (string.IsNullOrEmpty(displayName)) displayName = id;
        if (!Ids.IsId(id)) return Problem.Invalid(context, $"'{id}' is not a valid project id (spec §5.4).");
        var tier = Grants.Str(body["tier"]) ?? config.DefaultTier;
        if (!config.Tiers.ContainsKey(tier)) return Problem.Invalid(context, $"Unknown tier '{tier}'. Tiers: {string.Join(", ", config.Tiers.Keys)}.");
        // P§4.6: the vendor member is optional and never required (§5.3); members must be people who can sign in.
        var agentics = body["extensions"]?["agentics.project"] as JsonObject;
        if (Domain.UnknownMember(config, agentics) is { } stranger)
            return Problem.Of(context, 422, "unknown_user", $"No one called '{stranger}' can sign in to this platform.");
        lock (store.Gate)
        {
            if (store.Project(id!) is not null) return Problem.Of(context, 409, "conflict", $"A project '{id}' already exists.");
            var project = new ProjectRecord
            {
                Id = id!, DisplayName = displayName!, Tier = tier, CreatedAt = DateTimeOffset.UtcNow,
                Members = new(StringComparer.OrdinalIgnoreCase) { [caller.Username] = "owner" },
            };
            // P§4.2: every created project gets a repo when git is wired; pending until the host made it.
            if (config.Git.Enabled) project.Repo = new RepoRecord { State = "pending", UpdatedAt = DateTimeOffset.UtcNow };
            store.Doc.Projects.Add(project);
            Domain.Record(store, caller.Name, "project.created", id, $"{caller.Name} created {displayName}.");
            Domain.ApplyOnCreate(config, store, project, agentics, caller);
            store.Save();
        }
        // Best effort, outside the lock: a git host that is down leaves the repo pending for the reconcile loop.
        if (config.Git.Enabled)
            await context.RequestServices.GetRequiredService<GitHost>().ProvisionAsync(id!, context.RequestAborted);
        lock (store.Gate)
        {
            context.Response.Headers.Location = $"/api/v1/projects/{id}";
            return Json(RenderProject(config, store, store.Project(id!)!), 201);
        }
    }

    // ---- §8.6 apps ----

    private static JsonObject RenderApp(AppRecord a) => new()
    {
        ["id"] = a.Id,
        ["displayName"] = a.DisplayName,
        ["source"] = a.Source?.DeepClone(),
        ["owner"] = a.Owner,
    };

    /// <summary>A new app record, owned by the person who registers it (spec §8.6). The caller adds and saves it.</summary>
    internal static AppRecord NewApp(string p, string a, Caller caller) =>
        new() { Project = p, Id = a, DisplayName = a, Owner = caller.Username, CreatedAt = DateTimeOffset.UtcNow };

    private static async Task<IResult> PutApp(HttpContext context, string p, string a)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        if (body["source"] is not null and not JsonObject) return Problem.Invalid(context, "'source' must be an object.");
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out _, a, forWrite: true) is { } fail) return fail;
            var app = store.App(p, a);
            var created = app is null;
            app ??= NewApp(p, a, caller);
            app.DisplayName = Grants.Str(body["displayName"]) ?? app.DisplayName;
            if (body["source"] is JsonObject source) app.Source = (JsonObject)source.DeepClone();
            if (created) store.Doc.Apps.Add(app);
            store.Save();
            return Json(RenderApp(app), created ? 201 : 200);
        }
    }

    // ---- §8.7 stages ----

    /// <summary>A new registration record without a grant yet: <see cref="Grants.Compute"/> fills it in.</summary>
    internal static RegistrationRecord NewRegistration(string p, string a, string s) =>
        new() { Project = p, App = a, Stage = s, CreatedAt = DateTimeOffset.UtcNow };

    private static async Task<IResult> PutStage(HttpContext context, string p, string a, string s)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var native = context.RequestServices.GetRequiredService<Native.NativeKeys>();
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        JsonObject grant;
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, a, s, forWrite: true) is { } fail) return fail;
            if (store.App(p, a) is null) return Problem.NotFound(context, $"No app '{a}' in project '{p}'. PUT /projects/{p}/apps/{a} first.");
            if (Grants.Validate(body) is { } invalid) return Problem.Invalid(context, invalid.Message);
            if (body["recording"] is JsonValue rec && rec.GetValueKind() == JsonValueKind.True
                && !(config.ProjectPolicy.Recording.Allowed && config.ProjectPolicy.Recording.Stages.Contains(s)))
                return Problem.Of(context, 403, "recording_not_allowed", $"Recording is not allowed for {p} at stage {s}.");
            var reg = store.Registration(p, a, s);
            if (reg is null)
            {
                reg = NewRegistration(p, a, s);
                store.Doc.Registrations.Add(reg);
            }
            Grants.Compute(config, project!, reg, body, native.CountedLimits);
            store.Save();
            grant = Grants.Render(config, reg);
        }
        // The grant's models and limits go to the native keys of the registration's live credentials.
        await context.RequestServices.GetRequiredService<Native.NativeKeys>().GrantChangedAsync($"{p}/{a}/{s}", context.RequestAborted);
        return Json(grant);
    }

    private static IResult GetStage(HttpContext context, string p, string a, string s)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out _, a, s) is { } fail) return fail;
            var reg = store.Registration(p, a, s);
            return reg is null ? Problem.NotFound(context, $"No registration {p}/{a} at stage {s}.") : Json(Grants.Render(config, reg));
        }
    }

    // ---- §8.8 credentials ----

    private static JsonObject RenderCredential(CredentialRecord c) => new()
    {
        ["id"] = c.Id,
        ["holder"] = c.Holder,
        ["developer"] = c.Developer,
        ["label"] = c.Label,
        // §8.8: state is staged or live only. Revoked and expired keys are not rendered at all:
        // they are absent from the list and GET answers 404 (contract-changes: credential states).
        ["state"] = c.State,
        ["masked"] = c.Masked,
        ["createdAt"] = Time.Iso(c.CreatedAt),
        ["expiresAt"] = Time.Iso(c.ExpiresAt),
        ["lastUsedAt"] = Time.Iso(c.LastUsedAt),
    };

    private static bool MaySee(CredentialRecord c, ProjectRecord project, Caller caller) =>
        caller.IsAdmin || string.Equals(c.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)
        || (c.Holder != "developer" && Membership(project, caller) == "owner");

    private static async Task<IResult> MintCredential(HttpContext context, string p, string a, string s)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (config, store) = Services(context);
        var body = await ReadBody(context);
        if (body is null) return Problem.Invalid(context, "The body must be a JSON object.");
        CredentialRecord credential;
        string key;
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out _, a, s, forWrite: true) is { } fail) return fail;
            if (store.Registration(p, a, s) is null)
                return Problem.NotFound(context, $"No registration {p}/{a} at stage {s}. PUT …/stages/{s} first.");
            if (!Stages[s].DeveloperKeys) return Problem.Of(context, 403, "stage_mismatch", $"Stage {s} does not issue developer keys.");
            if (Grants.Str(body["holder"]) is { } holder && holder != "developer")
                return Problem.Of(context, 422, "holder_mismatch", $"A develop token at stage {s} receives a developer key, not '{holder}'.");
            var now = DateTimeOffset.UtcNow;
            if (OverCap(context.RequestServices, store, $"{p}/{a}/{s}", caller.Username, now) is { } over)
                return Problem.Of(context, 429, "too_many_credentials", over.Holds + " Revoke one first.");
            (credential, key) = AddDeveloperKey(config, store, p, a, s, caller, Grants.Str(body["label"]), now);
        }
        var (readyAt, failure) = await DeliverAsync(context.RequestServices, credential, key, context.RequestAborted);
        if (failure is not null) return NativeProblem(context, failure);
        // The registration was removed while its upstream keys were made (spec §8.21): the key is already revoked and
        // must not be handed out; what the upstreams made for it is released.
        bool removed;
        lock (store.Gate) removed = credential.RevokedAt is not null;
        if (removed)
        {
            await ReleaseUpstreamAsync(context.RequestServices, credential, context.RequestAborted);
            return Problem.NotFound(context, $"No registration {p}/{a} at stage {s}: it was removed while the key was made.");
        }
        context.Response.Headers.Location = $"/api/v1/projects/{p}/apps/{a}/stages/{s}/credentials/{credential.Id}";
        var minted = new JsonObject
        {
            ["id"] = credential.Id,
            ["key"] = key,
            ["holder"] = credential.Holder,
            ["developer"] = credential.Developer,
            ["state"] = credential.State,
            ["createdAt"] = Time.Iso(credential.CreatedAt),
            ["expiresAt"] = Time.Iso(credential.ExpiresAt),
        };
        // An upstream that takes a moment to accept the new key (spec §8.8.1): usable from then on, 503
        // credential_not_ready with Retry-After before.
        if (readyAt is { } ready) minted["readyAt"] = Time.Iso(ready);
        return Json(minted, 201);
    }

    /// <summary>A new developer key of the caller, stored by its hash (spec §8.8.1). Call with the store's gate held,
    /// after every check; the key works upstream only after <see cref="DeliverAsync"/>.</summary>
    internal static (CredentialRecord Credential, string Key) AddDeveloperKey(EmulatorConfig config, PlatformStore store,
        string p, string a, string s, Caller caller, string? label, DateTimeOffset now)
    {
        var key = config.KeyPrefix + Ids.Random(32);
        var credential = new CredentialRecord
        {
            Id = "cred_" + Ids.Ulid(), Project = p, App = a, Stage = s,
            Hash = Ids.Sha256Hex(key), Prefix = key[..8], Last4 = key[^4..],
            Holder = "developer", Developer = caller.Username, Label = label,
            State = "live", CreatedAt = now, ExpiresAt = now.Add(DeveloperKeyTtl),
        };
        store.Doc.Credentials.Add(credential);
        store.Save();
        return (credential, key);
    }

    /// <summary>Makes a new key's credentials at the upstreams before the mint is answered. Returns the <c>readyAt</c> of
    /// the mint answer (null: usable now), in whole seconds, rounded up: a client that waits until then must not arrive
    /// before it. A key that cannot be delivered is not minted (spec §8.8.1 [D9.8-16]): on a failure, and when the
    /// caller went away, it is revoked at once, so it never works, is never listed and counts against no cap, and
    /// whatever an upstream made for it is removed.</summary>
    internal static async Task<(DateTimeOffset? ReadyAt, Native.NativeFailure? Failure)> DeliverAsync(IServiceProvider services,
        CredentialRecord credential, string key, CancellationToken ct)
    {
        var delivered = false;
        try
        {
            // Register the upstream key before answering, so the very next L3 call works.
            try { await services.GetRequiredService<UpstreamMirror>().PushAsync(credential, ct); }
            catch (HttpRequestException) { /* the mirror loop retries */ }
            // The Foundry emulator's mirrored key is not a reason to refuse the mint: the data plane registers it again on
            // the upstream's first 401 and retries, so the key works on its first request either way.
            // The credential's native key at every upstream that keeps keys of its own; `key` is known only here.
            var (readyAt, failure) = await services.GetRequiredService<Native.NativeKeys>().MintedAsync(credential, key, ct);
            if (failure is not null) return (null, failure);
            delivered = true;
            return (readyAt is { } at ? CeilingToSecond(at) : null, null);
        }
        finally
        {
            if (!delivered) await WithdrawAsync(services, credential);
        }
    }

    private static DateTimeOffset CeilingToSecond(DateTimeOffset at)
    {
        var rest = at.UtcTicks % TimeSpan.TicksPerSecond;
        return rest == 0 ? at : at.AddTicks(TimeSpan.TicksPerSecond - rest);
    }

    /// <summary>How long the release of a withdrawn key's upstream credentials may take; the loops retry the rest.</summary>
    private static readonly TimeSpan WithdrawTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Revokes a key that nobody will hold and releases what the upstreams made for it. It takes no
    /// cancellation token on purpose: the request it cleans up after is often cancelled already.</summary>
    internal static async Task WithdrawAsync(IServiceProvider services, CredentialRecord credential)
    {
        var store = services.GetRequiredService<PlatformStore>();
        lock (store.Gate) { credential.RevokedAt ??= DateTimeOffset.UtcNow; store.Save(); }
        using var timeout = new CancellationTokenSource(WithdrawTimeout);
        try { await ReleaseUpstreamAsync(services, credential, timeout.Token); }
        catch (OperationCanceledException) { /* the reconcile loops release it later */ }
    }

    /// <summary>The cap on live keys (spec §8.8.1) the registration or the developer has reached, in words, and the keys
    /// it counts; null below both. Call with the store's gate held.</summary>
    internal static (string Holds, IReadOnlyList<CredentialRecord> Keys)? OverCap(IServiceProvider services, PlatformStore store,
        string registration, string developer, DateTimeOffset now)
    {
        var config = services.GetRequiredService<EmulatorConfig>();
        var perKey = services.GetRequiredService<Native.NativeKeys>().Managed.Count > 0;
        var limits = config.CredentialLimits ?? new CredentialLimitsConfig();
        var perRegistration = limits.PerRegistration ?? (perKey ? CredentialLimitsConfig.DefaultPerRegistration : 0);
        var perDeveloper = limits.PerDeveloper ?? (perKey ? CredentialLimitsConfig.DefaultPerDeveloper : 0);
        var live = store.Doc.Credentials.Where(c => c.IsLive(now)).ToList();
        var ofRegistration = live.Where(c => c.RegistrationKey == registration).ToList();
        if (perRegistration > 0 && ofRegistration.Count >= perRegistration)
            return ($"Registration {registration} already holds {perRegistration} live keys, the most this platform allows.", ofRegistration);
        var ofDeveloper = live.Where(c => string.Equals(c.Developer, developer, StringComparison.OrdinalIgnoreCase)).ToList();
        if (perDeveloper > 0 && ofDeveloper.Count >= perDeveloper)
            return ($"You already hold {perDeveloper} live developer keys, the most this platform allows.", ofDeveloper);
        return null;
    }

    /// <summary>A mint or a resume that failed at an upstream (spec §8.8.1, §8.10), with <c>Retry-After</c> when known.</summary>
    internal static IResult NativeProblem(HttpContext context, Native.NativeFailure failure)
    {
        if (failure.RetryAfterSeconds is { } wait) context.Response.Headers.RetryAfter = wait.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Problem.Of(context, failure.Status, failure.Code, failure.Message);
    }

    private static IResult ListCredentials(HttpContext context, string p, string a, string s)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, a, s) is { } fail) return fail;
            var list = store.Doc.Credentials
                .Where(c => c.Project == p && c.App == a && c.Stage == s && c.RevokedAt is null && c.ExpiresAt > DateTimeOffset.UtcNow && MaySee(c, project!, caller))
                .OrderBy(c => c.CreatedAt)
                .Select(c => (JsonNode)RenderCredential(c)).ToArray();
            return Json(new JsonObject { ["credentials"] = new JsonArray(list) });
        }
    }

    private static IResult GetCredential(HttpContext context, string p, string a, string s, string id)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, a, s) is { } fail) return fail;
            var c = store.Credential(id);
            return c is null || c.RegistrationKey != $"{p}/{a}/{s}" || !MaySee(c, project!, caller)
                   || c.RevokedAt is not null || c.ExpiresAt <= DateTimeOffset.UtcNow
                ? Problem.NotFound(context, $"No credential '{id}'.")
                : Json(RenderCredential(c));
        }
    }

    private static async Task<IResult> RevokeCredential(HttpContext context, string p, string a, string s, string id)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        CredentialRecord? c;
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, a, s) is { } fail) return fail;
            c = store.Credential(id);
            var mayRevoke = c is not null && c.RegistrationKey == $"{p}/{a}/{s}"
                && (MaySee(c, project!, caller) || Membership(project!, caller) == "owner");
            if (!mayRevoke) return Problem.NotFound(context, $"No credential '{id}'.");
            c!.RevokedAt ??= DateTimeOffset.UtcNow;
            store.Save();
        }
        await ReleaseUpstreamAsync(context.RequestServices, c, context.RequestAborted);
        return Results.NoContent();
    }

    /// <summary>A revoked credential's keys at the upstreams: the mirrored key and every native key. A failure here
    /// does not undo the revoke: the platform refuses the credential itself, and the loops retry the release.</summary>
    private static async Task ReleaseUpstreamAsync(IServiceProvider services, CredentialRecord c, CancellationToken ct)
    {
        var store = services.GetRequiredService<PlatformStore>();
        var mirror = services.GetRequiredService<UpstreamMirror>();
        try
        {
            if (await mirror.RemoveAsync(c, ct))
                lock (store.Gate) { c.UpstreamRemoved = true; store.Save(); }
        }
        catch (HttpRequestException) { /* the mirror loop retries */ }
        await services.GetRequiredService<Native.NativeKeys>().RevokedAsync(c, ct);
    }

    // ---- §8.21 remove a registration ----

    /// <summary><c>DELETE …/stages/{s}</c> (spec §8.21 [D8.21-1]), owner or admin: every credential of the registration
    /// is revoked and the record removed in one step, so no key of it works after the answer; then each credential's
    /// upstream keys are released (a per-registration upstream key goes with the last of them; what fails here the
    /// reconcile loops release later). Usage stays recorded under <c>(project, app, stage)</c>, and limits are counted
    /// there too, so a later <c>PUT</c> of the stage starts a new registration without resetting its month. The app
    /// record stays.</summary>
    private static async Task<IResult> DeleteStage(HttpContext context, string p, string a, string s)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var store = context.RequestServices.GetRequiredService<PlatformStore>();
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.Admin");
        List<CredentialRecord> revoked;
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, a, s) is { } fail) return fail;
            var reg = store.Registration(p, a, s);
            if (reg is null) return Problem.NotFound(context, $"No registration {p}/{a} at stage {s}.");
            if (!caller.IsAdmin && Membership(project!, caller) != "owner")
                return Problem.Of(context, 403, "forbidden", $"Only an owner of project '{p}' or an admin removes a registration.");
            var now = DateTimeOffset.UtcNow;
            revoked = store.Doc.Credentials.Where(c => c.RegistrationKey == reg.Key && c.RevokedAt is null).ToList();
            foreach (var c in revoked) c.RevokedAt = now;
            store.Doc.Registrations.Remove(reg);
            store.Save();
            logger.LogInformation("removed registration {Registration} by {Caller}; {Count} credential(s) revoked", reg.Key, caller.Username, revoked.Count);
        }
        foreach (var c in revoked) await ReleaseUpstreamAsync(context.RequestServices, c, context.RequestAborted);
        return Results.NoContent();
    }

    private static IResult Commit(HttpContext context, string p, string a, string s, string id)
    {
        var (caller, error) = Authenticate(context, develop: false);
        if (caller is null) return error!;
        // No deploy token can exist in slice 1 (gap G-08).
        return Problem.Scope(context, "ai.deploy");
    }

    // ---- §8.10 approve, suspend, resume ----

    private static async Task<IResult> AdminVerb(HttpContext context, string p, string a, string s, string verb)
    {
        var (caller, error) = Authenticate(context, develop: false);
        if (caller is null) return error!;
        if (!caller.IsAdmin) return Problem.Scope(context, "ai.admin");
        var (config, store) = Services(context);
        var body = await ReadBody(context) ?? [];
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.Admin");
        var native = context.RequestServices.GetRequiredService<Native.NativeKeys>();
        if (verb == "resume")
        {
            bool suspended;
            lock (store.Gate)
            {
                if (Scope(context, caller, store, p, out _, a, s) is { } fail) return fail;
                var current = store.Registration(p, a, s);
                if (current is null) return Problem.NotFound(context, $"No registration {p}/{a} at stage {s}.");
                suspended = current.Suspended;
            }
            // Spec §8.10: the upstream credentials come back first, while the platform still refuses the registration;
            // if they cannot, the resume fails and the registration stays suspended, reason and all.
            // A registration that is not suspended has nothing to bring back: the resume stays a no-op.
            if (suspended && await native.ResumingAsync($"{p}/{a}/{s}", context.RequestAborted) is { } failure)
            {
                logger.LogWarning("resume {Registration} by {Admin} failed at an upstream: {Code}", $"{p}/{a}/{s}", caller.Username, failure.Code);
                return NativeProblem(context, failure);
            }
        }
        JsonObject grant;
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out _, a, s) is { } fail) return fail;
            var reg = store.Registration(p, a, s);
            if (reg is null) return Problem.NotFound(context, $"No registration {p}/{a} at stage {s}.");
            var reason = Grants.Str(body["reason"]);
            switch (verb)
            {
                case "suspend":
                    reg.Suspended = true;
                    reg.SuspendReason = reason;
                    break;
                case "resume":
                    reg.Suspended = false;
                    reg.SuspendReason = null;
                    break;
                // approve: dev needs no approval, so an active grant stays as it is.
            }
            reg.UpdatedAt = DateTimeOffset.UtcNow;
            store.Save();
            logger.LogInformation("{Verb} {Registration} by {Admin}: {Reason}", verb, reg.Key, caller.Username, reason);
            grant = Grants.Render(config, reg);
        }
        // The platform already refuses the registration on every request (§8.10); the native keys follow. A resumed
        // registration's keys were unblocked above: wait until the upstream accepts them.
        if (verb != "resume") await native.SuspensionChangedAsync($"{p}/{a}/{s}", context.RequestAborted);
        await native.ResumedAsync($"{p}/{a}/{s}", context.RequestAborted);
        return Json(grant);
    }

    // ---- §8.11 deployers ----

    private static IResult GetDeployers(HttpContext context, string p)
    {
        var (caller, error) = Authenticate(context);
        if (caller is null) return error!;
        var (_, store) = Services(context);
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project) is { } fail) return fail;
            if (!caller.IsAdmin && Membership(project!, caller) != "owner") return Problem.Scope(context, "ai.admin");
            var list = store.Doc.Deployers.GetValueOrDefault(p)?.DeepClone() ?? new JsonArray();
            return Json(new JsonObject { ["bindings"] = list });
        }
    }

    private static async Task<IResult> PutDeployers(HttpContext context, string p)
    {
        // §8.11 / §7.5: rebinding deployers needs an admin-scoped token; no day-to-day develop
        // credential can do it, even the project owner's. Membership is checked on top below.
        var (caller, error) = Authenticate(context, develop: false);
        if (caller is null) return error!;
        if (!caller.IsAdmin) return Problem.Scope(context, "ai.admin");
        var (_, store) = Services(context);
        var body = await ReadBody(context);
        if (body?["bindings"] is not JsonArray bindings) return Problem.Invalid(context, "'bindings' must be an array.");
        var clean = new JsonArray();
        foreach (var node in bindings)
        {
            if (node is not JsonObject b || Grants.Str(b["issuer"]) is not { Length: > 0 } issuer || Grants.Str(b["subject"]) is not { Length: > 0 } subject)
                return Problem.Invalid(context, "Each binding needs 'issuer' and 'subject'.");
            var stages = Grants.Strings(b["stages"]);
            if (stages.Count == 0 || stages.Any(s => !Ids.IsId(s))) return Problem.Invalid(context, "Each binding needs 'stages' of valid stage names.");
            var unknown = stages.FirstOrDefault(s => !Stages.ContainsKey(s));
            if (unknown is not null) return Problem.Of(context, 404, "unknown_stage", $"Stage '{unknown}' is not offered by this platform.");
            if (subject.EndsWith('*') && stages.Any(s => Stages[s].Approval == "required"))
                return Problem.Of(context, 422, "deployer_subject_not_exact", $"A wildcard subject cannot be bound to a stage that requires approval.");
            clean.Add(new JsonObject
            {
                ["issuer"] = issuer, ["subject"] = subject,
                ["stages"] = new JsonArray(stages.Select(s => (JsonNode)s).ToArray()),
            });
        }
        lock (store.Gate)
        {
            if (Scope(context, caller, store, p, out var project, forWrite: true) is { } fail) return fail;
            if (!caller.IsAdmin && Membership(project!, caller) != "owner") return Problem.Scope(context, "ai.admin");
            store.Doc.Deployers[p] = clean;
            store.Save();
            return Json(new JsonObject { ["bindings"] = clean.DeepClone() });
        }
    }
}
