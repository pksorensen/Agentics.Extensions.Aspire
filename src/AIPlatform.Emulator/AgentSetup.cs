using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator;

/// <summary>
/// The Agent Setup Protocol beside this one (spec §8.22): a client that knows only that protocol signs a person in,
/// lists the projects as profiles and gets a developer key for one of them. It grants nothing the same person could
/// not get on L2, and it uses the same registration, grant and mint code. Its documents are <c>snake_case</c>, as that
/// protocol defines them.
/// </summary>
internal static partial class AgentSetup
{
    public const string ServiceDocumentPath = "/.well-known/agent-setup";
    public const string MetadataPath = "/.well-known/oauth-protected-resource";
    public const string ProfilesPath = "/agent-setup/v1/profiles";

    /// <summary>The application id set aside in every project for keys fetched through agent setup.</summary>
    public const string App = "agent-setup";
    public const string Stage = ControlPlane.DevStage;

    /// <summary>What the published <c>wire_api: responses</c> needs a role's platform model to speak.</summary>
    private const string Protocol = "openai.responses";

    /// <summary>How long a client goes by a profile before it reads the list again. A key lives for hours, so without
    /// this a client with a good key would not notice that a project was withdrawn until it asked for the next one.</summary>
    private static readonly TimeSpan ProfileLifetime = TimeSpan.FromMinutes(5);

    private static string CredentialPath(string project) => $"/agent-setup/v1/{project}/credential";

    public static void Map(WebApplication app)
    {
        // Off, or nobody could sign in: the paths are as absent as on a platform without agent setup.
        if (!app.Services.GetRequiredService<EmulatorConfig>().AgentSetupOn) return;
        app.MapGet(ServiceDocumentPath, (HttpContext context, EmulatorConfig c) => Public(context, ServiceDocument(c)));
        app.MapGet(MetadataPath, (HttpContext context, EmulatorConfig c) => Public(context, Metadata(c)));
        app.MapGet(ProfilesPath, (Delegate)Profiles);
        app.MapPost(CredentialPath("{project}"), Credential);
    }

    // ---- the two public documents ----

    public static JsonObject ServiceDocument(EmulatorConfig c)
    {
        var platform = new JsonObject { ["name"] = c.Platform.Name };
        if (!string.IsNullOrEmpty(c.Platform.Portal)) platform["documentation"] = Origin.Canonical(c.Platform.Portal);
        return new JsonObject
        {
            ["v"] = 1,
            ["platform"] = platform,
            ["tools"] = new JsonArray("codex"),
            ["profiles"] = c.PublicUrl + ProfilesPath,
            ["authorization"] = c.PublicUrl + MetadataPath,
            ["loopback_redirect_uris"] = Array(c.AgentSetupRedirectUris),
            ["publishes_provider"] = true,
        };
    }

    /// <summary>RFC 9728 metadata for the platform itself, with the <c>client_id</c> member of the Agent Setup Protocol.
    /// Never the deploy or admin scope: a client asks for every scope it reads here.</summary>
    public static JsonObject Metadata(EmulatorConfig c) => new()
    {
        ["resource"] = c.PublicUrl,
        ["authorization_servers"] = new JsonArray(c.Issuer),
        ["client_id"] = c.CliClientId,
        ["scopes_supported"] = new JsonArray(c.ScopeValue("develop"), "offline_access"),
        ["bearer_methods_supported"] = new JsonArray("header"),
    };

    private static IResult Public(HttpContext context, JsonObject document)
    {
        context.Response.Headers.CacheControl = "max-age=300";
        return Json(document);
    }

    // ---- profiles ----

    /// <summary>One profile per project of the caller's <c>/me</c> with a model to offer. Reading it changes nothing.</summary>
    private static async Task<IResult> Profiles(HttpContext context)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        var store = services.GetRequiredService<PlatformStore>();
        var native = services.GetRequiredService<Native.NativeKeys>();
        var catalog = await services.GetRequiredService<ToolCatalogCapabilities>().EnsureAsync(context.RequestAborted);
        // What the platform's own discovery document says of MCP, so the two can never differ.
        var mcp = Discovery.Document(config, catalog)["inference"]?["mcp"] as JsonObject;

        var sourceId = SourceId(config);
        var envVar = EnvVar(sourceId);
        var profiles = new JsonArray();
        lock (store.Gate)
            foreach (var (project, _) in ControlPlane.ProjectsOf(store, caller))
            {
                var roles = Roles(config, project, store.Registration(project.Id, App, Stage), native.CountedLimits);
                if (roles.Count > 0) profiles.Add(Profile(config, project, roles, mcp, envVar));
            }

        var document = new JsonObject
        {
            ["v"] = 1,
            ["source"] = new JsonObject { ["id"] = sourceId, ["display_name"] = config.Platform.Name, ["origin"] = config.PublicUrl },
            ["subject"] = new JsonObject { ["handle"] = caller.Username, ["display_name"] = caller.Name },
        };
        if (profiles.Count == 1) document["default"] = profiles[0]!["id"]!.DeepClone();
        document["profiles"] = profiles;
        context.Response.Headers.CacheControl = "no-store";
        return Json(document);
    }

    private static JsonObject Profile(EmulatorConfig config, ProjectRecord project, List<string> roles, JsonObject? mcp, string envVar)
    {
        var profile = new JsonObject
        {
            ["id"] = project.Id,
            ["display_name"] = project.DisplayName,
            // No `header`: `authorization` is one of credentials.keyHeaders.
            ["provider"] = new JsonObject
            {
                ["base_url"] = config.OpenAIBase, ["wire_api"] = "responses", ["auth"] = new JsonObject { ["env_var"] = envVar },
            },
            ["model"] = new JsonObject
            {
                ["default"] = roles.Contains("code") ? "code" : roles.Contains("chat") ? "chat" : roles[0],
                ["allow"] = Array(roles),
            },
        };
        if (mcp is not null && Grants.Strings(mcp["credentials"]).Contains("key") && Grants.Str(mcp["serverName"]) is { } server && NamePattern().IsMatch(server))
            profile["mcp_servers"] = new JsonArray(new JsonObject
            {
                ["name"] = server, ["url"] = mcp["url"]!.DeepClone(), ["auth"] = new JsonObject { ["env_var"] = envVar },
            });
        profile["credential"] = config.PublicUrl + CredentialPath(project.Id);
        profile["expires_at"] = Time.Iso(DateTimeOffset.UtcNow + ProfileLifetime);
        profile["ai_platform"] = new JsonObject
        {
            ["platform"] = config.PublicUrl, ["project"] = project.Id, ["app"] = App, ["stage"] = Stage,
        };
        return profile;
    }

    /// <summary>The model roles the person can use through agent setup, in ordinal order. With a registration: those it
    /// grants. Without: those a registration would be granted. Every candidate is tried alone, because one denied role
    /// denies a whole registration.</summary>
    private static List<string> Roles(EmulatorConfig config, ProjectRecord project, RegistrationRecord? registration,
        Func<UpstreamConfig, IReadOnlyCollection<string>?> counted)
    {
        if (registration is not null)
            return registration.Status == "denied" ? [] : registration.Roles
                .Where(r => Publishable(r.Key) && config.FindModel(r.Value.Model)?.Protocols.Contains(Protocol) == true)
                .Select(r => r.Key).Order(StringComparer.Ordinal).ToList();
        return config.TierDefaults.Keys.Concat(project.RoleMapping.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Where(role => Publishable(role) && Registration(config, project, [role], counted).Status == "active").ToList();
    }

    /// <summary>A registration of the setup application for these roles, with its grant, that is in no store yet.</summary>
    private static RegistrationRecord Registration(EmulatorConfig config, ProjectRecord project, IEnumerable<string> roles,
        Func<UpstreamConfig, IReadOnlyCollection<string>?> counted)
    {
        var request = new JsonObject
        {
            ["roles"] = new JsonArray(roles.Select(r => (JsonNode)new JsonObject { ["name"] = r, ["protocols"] = new JsonArray(Protocol) }).ToArray()),
        };
        var registration = ControlPlane.NewRegistration(project.Id, App, Stage);
        Grants.Compute(config, project, registration, request, counted);
        return registration;
    }

    // ---- the credential ----

    /// <summary>A developer key for the project's setup application, registered on the first call. It answers when the key
    /// works; a key it does not hand out is revoked.</summary>
    private static async Task<IResult> Credential(HttpContext context, string project)
    {
        var (caller, error) = ControlPlane.Authenticate(context);
        if (caller is null) return error!;
        var services = context.RequestServices;
        var config = services.GetRequiredService<EmulatorConfig>();
        var store = services.GetRequiredService<PlatformStore>();
        // The claims the tool catalog judges this person's keys by: a client that knows only agent setup makes no L2 call
        // that would record them.
        ToolCatalogProxy.Observe(config, store, caller);
        CredentialRecord credential;
        string key;
        lock (store.Gate)
        {
            if (NotInMe(context, store, caller, project, out var record) is { } absent) return absent;
            var registration = store.Registration(project, App, Stage);
            if (registration is not null && Refusal(context, config, registration) is { } refused) return refused;
            // The registration that exists is never changed. A new one is stored only after every check, so a refused
            // call leaves nothing behind.
            var counted = services.GetRequiredService<Native.NativeKeys>().CountedLimits;
            var roles = Roles(config, record!, registration, counted);
            if (roles.Count == 0)
                return Problem.Of(context, 403, "model_not_allowed",
                    $"Project '{project}' has no model on this platform that a coding agent can use. Ask the platform's operator.");
            var created = registration is null ? Registration(config, record!, roles, counted) : null;
            if (created is not null && Refusal(context, config, created) is { } denied) return denied;
            var now = DateTimeOffset.UtcNow;
            if (ControlPlane.OverCap(services, store, $"{project}/{App}/{Stage}", caller.Username, now) is { } over)
                return Problem.Of(context, 429, "too_many_credentials", over.Holds + " " + Room(over.Keys, caller));
            if (created is not null)
            {
                if (store.App(project, App) is null)
                {
                    var app = ControlPlane.NewApp(project, App, caller);
                    app.DisplayName = "Agent setup";
                    store.Doc.Apps.Add(app);
                }
                store.Doc.Registrations.Add(created);
            }
            (credential, key) = ControlPlane.AddDeveloperKey(config, store, project, App, Stage, caller, "Agent setup", now);
        }
        try
        {
            var (readyAt, failure) = await ControlPlane.DeliverAsync(services, credential, key, context.RequestAborted);
            if (failure is not null) return ControlPlane.NativeProblem(context, failure);
            return await HandOut(context, caller, credential, key, readyAt);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty; // nobody is listening
        }
    }

    /// <summary>Answers a delivered key once it works. In every other case, a client that went away among them, the key is
    /// revoked: nobody will ever hold it.</summary>
    private static async Task<IResult> HandOut(HttpContext context, Caller caller, CredentialRecord credential, string key, DateTimeOffset? readyAt)
    {
        var services = context.RequestServices;
        var store = services.GetRequiredService<PlatformStore>();
        var handedOut = false;
        try
        {
            // The answer has no `readyAt`, so it waits as long as that would have told the client to.
            while (readyAt - DateTimeOffset.UtcNow is { } left && left > TimeSpan.Zero) await Task.Delay(left, context.RequestAborted);
            lock (store.Gate)
                if (Withdrawn(context, services.GetRequiredService<EmulatorConfig>(), store, caller, credential) is { } withdrawn) return withdrawn;
            // Written here, not returned: a client that is gone before the answer is out has no key.
            context.Response.Headers.CacheControl = "no-store";
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(
                new JsonObject { ["value"] = key, ["expires_at"] = Time.Iso(credential.ExpiresAt) }.ToJsonString(Wire.Options), context.RequestAborted);
            context.RequestAborted.ThrowIfCancellationRequested();
            handedOut = true;
            return Results.Empty;
        }
        finally
        {
            if (!handedOut) await ControlPlane.WithdrawAsync(services, credential);
        }
    }

    /// <summary>404 for every project outside the caller's <c>/me</c>, whether it exists or not. Call with the gate held.</summary>
    private static IResult? NotInMe(HttpContext context, PlatformStore store, Caller caller, string id, out ProjectRecord? project)
    {
        project = ControlPlane.ProjectsOf(store, caller).Select(p => p.Project).FirstOrDefault(p => p.Id == id);
        return project is null ? Problem.NotFound(context, $"You have no project '{id}' on this platform. It may have been withdrawn.") : null;
    }

    /// <summary>Why this registration gets no key; null when it may. <c>detail</c> is all the client shows.</summary>
    private static IResult? Refusal(HttpContext context, EmulatorConfig config, RegistrationRecord registration)
    {
        if (registration.Suspended)
            return Problem.Of(context, 403, "registration_suspended",
                $"Agent setup is suspended for project '{registration.Project}'{(string.IsNullOrWhiteSpace(registration.SuspendReason) ? "" : $" ({registration.SuspendReason})")}. Ask the platform's operator.");
        if (registration.Status == "pending")
        {
            // This platform has no approval page of its own: its portal if it has one, otherwise its own address.
            var url = string.IsNullOrEmpty(config.Platform.Portal) ? config.PublicUrl! : Origin.Canonical(config.Platform.Portal);
            return Problem.Of(context, 403, "registration_pending",
                $"Agent setup for project '{registration.Project}' is waiting for approval: {url}", b => b["approvalUrl"] = url);
        }
        if (registration.Status == "denied")
            return Problem.Of(context, 403, "model_not_allowed",
                $"The models of project '{registration.Project}' are not granted to agent setup: {string.Join("; ", registration.Reasons.Select(r => r.Message))}.");
        return null;
    }

    /// <summary>What changed while the key was made ready; null when it may still be handed out. Call with the gate held.</summary>
    private static IResult? Withdrawn(HttpContext context, EmulatorConfig config, PlatformStore store, Caller caller, CredentialRecord credential)
    {
        if (NotInMe(context, store, caller, credential.Project, out _) is { } absent) return absent;
        var registration = store.Registration(credential.Project, App, Stage);
        if (registration is not null && Refusal(context, config, registration) is { } refused) return refused;
        if (registration is not null && credential.RevokedAt is null) return null;
        // The person still has the project, so a new call makes a new key, and the registration if that was removed.
        context.Response.Headers.RetryAfter = "1";
        return Problem.Of(context, 503, "credential_not_ready", $"The key for project '{credential.Project}' was revoked while it was made. Try again.");
    }

    /// <summary>When a full cap has room again: the person's own next expiry, or that of any counted key if none is theirs.</summary>
    private static string Room(IReadOnlyList<CredentialRecord> keys, Caller caller)
    {
        var own = keys.Where(k => string.Equals(k.Developer, caller.Username, StringComparison.OrdinalIgnoreCase)).ToList();
        return own.Count > 0
            ? $"Your next key expires at {Time.Iso(own.Min(k => k.ExpiresAt))}."
            : $"The next of them expires at {Time.Iso(keys.Min(k => k.ExpiresAt))}.";
    }

    // ---- names (a client writes them into file names and configuration files) ----

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex NamePattern();

    private static bool Publishable(string role) => Ids.IsModelName(role) && role.Length <= 128;

    private static string SourceId(EmulatorConfig config) => Ids.Slug(config.Platform.Name) is { Length: > 0 } slug ? slug : "ai-platform";

    /// <summary>A label, not a variable on the person's machine: <c>tangkraft-ai</c> gives <c>TANGKRAFT_AI_KEY</c>.</summary>
    private static string EnvVar(string sourceId)
    {
        var name = sourceId.Replace('-', '_').ToUpperInvariant();
        return (name.Length > 60 ? name[..60] : name) + "_KEY";
    }

    private static JsonArray Array(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static IResult Json(JsonObject document) => Results.Content(document.ToJsonString(Wire.Options), "application/json");
}
