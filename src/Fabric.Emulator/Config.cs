using System.Text.Json.Nodes;

namespace Fabric.Emulator;

/// <summary>
/// What the emulator runs with. Written by <c>Aspire.Hosting.Fabric</c> as <c>FABRIC_EMULATOR_JSON</c>
/// (plus plain variables for values only known at start), or read from a file named by
/// <c>FABRIC_EMULATOR_CONFIG</c> when the emulator runs on its own.
/// </summary>
public sealed class EmulatorConfig
{
    public const string DefaultTenantId = "00000000-0000-4000-8000-0000000000aa";

    public string Name { get; init; } = "fabric";
    public string TenantId { get; init; } = DefaultTenantId;
    public string? PublicUrl { get; init; }
    /// <summary>
    /// Where the hosted Fabric apps are served (<c>FABRIC_EMULATOR_APPS_URL</c>), an origin of their own as in the real service.
    /// Without it they share the portal's origin, so an app's script could act with the portal session of whoever opens it.
    /// </summary>
    public string? AppsUrl { get; init; }
    /// <summary>Display names for app principals (client id → name), as the tenant's app registrations would show them.</summary>
    public Dictionary<string, string> AppNames { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A label the portal shows in its top bar instead of "Local emulator" (<c>FABRIC_EMULATOR_BANNER</c>).</summary>
    public string? Banner { get; init; }
    public string? DataDir { get; init; }
    /// <summary>The tenant emulator's authority, <c>{url}/{tenantId}</c>. With it, every API call needs a token.</summary>
    public string? Authority { get; init; }
    /// <summary>
    /// Where the emulator itself reaches the tenant (keys, code exchange). The same as <see cref="Authority"/>
    /// unless the emulator runs in a container, where the browser's <c>localhost</c> is not the tenant.
    /// </summary>
    public string? BackchannelAuthority { get; init; }
    public SignInConfig? SignIn { get; init; }
    public List<WorkspaceSeed> Workspaces { get; } = [];

    public bool RequiresAuth => Authority is not null;

    /// <summary>Whether a request came in on the apps origin (<see cref="AppsUrl"/>), by host name.</summary>
    public bool IsAppsHost(HttpContext http) =>
        AppsUrl is not null && Uri.TryCreate(AppsUrl, UriKind.Absolute, out var u) && u.Host.Equals(http.Request.Host.Host, StringComparison.OrdinalIgnoreCase);

    public static EmulatorConfig Load(IConfiguration configuration)
    {
        var json = configuration["FABRIC_EMULATOR_JSON"];
        if (string.IsNullOrWhiteSpace(json) && configuration["FABRIC_EMULATOR_CONFIG"] is { Length: > 0 } file)
            json = File.ReadAllText(file);
        var seed = string.IsNullOrWhiteSpace(json) ? new JsonObject() : JsonNode.Parse(json)!.AsObject();

        var authority = configuration["FABRIC_EMULATOR_TENANT_AUTHORITY"] is { Length: > 0 } a ? a.TrimEnd('/') : null;
        SignInConfig? signIn = null;
        if (authority is not null && configuration["FABRIC_EMULATOR_CLIENT_ID"] is { Length: > 0 } clientId)
            signIn = new SignInConfig(authority, clientId, configuration["FABRIC_EMULATOR_CLIENT_SECRET"] ?? "");

        var config = new EmulatorConfig
        {
            Name = (string?)seed["name"] ?? "fabric",
            TenantId = configuration["FABRIC_EMULATOR_TENANT_ID"] is { Length: > 0 } tid ? tid : (string?)seed["tenantId"] ?? DefaultTenantId,
            PublicUrl = configuration["FABRIC_EMULATOR_PUBLIC_URL"] is { Length: > 0 } pu ? pu.TrimEnd('/') : null,
            AppsUrl = configuration["FABRIC_EMULATOR_APPS_URL"] is { Length: > 0 } au ? au.TrimEnd('/') : null,
            Banner = configuration["FABRIC_EMULATOR_BANNER"] is { Length: > 0 } banner ? banner : null,
            DataDir = configuration["FABRIC_EMULATOR_DATA_DIR"] is { Length: > 0 } dd ? dd : null,
            Authority = authority,
            BackchannelAuthority = configuration["FABRIC_EMULATOR_TENANT_BACKCHANNEL"] is { Length: > 0 } bc ? bc.TrimEnd('/') : authority,
            SignIn = signIn,
        };

        foreach (var node in seed["apps"]?.AsArray() ?? [])
            if ((string?)node?["clientId"] is { Length: > 0 } clientIdOfApp && (string?)node["displayName"] is { Length: > 0 } appName)
                config.AppNames[clientIdOfApp] = appName;

        foreach (var node in seed["workspaces"]?.AsArray() ?? [])
        {
            var w = node!.AsObject();
            var workspace = new WorkspaceSeed
            {
                Id = (string?)w["id"] ?? throw new InvalidDataException("A workspace in the configuration has no id."),
                Name = (string?)w["name"] ?? "Workspace",
                Description = (string?)w["description"] ?? "",
            };
            foreach (var m in w["members"]?.AsArray() ?? [])
                workspace.Members.Add(new MemberSeed(
                    (string?)m!["principal"] ?? "",
                    (string?)m["objectId"],
                    (string?)m["role"] ?? "Viewer",
                    (string?)m["kind"] ?? "User",
                    (string?)m["displayName"]));
            foreach (var m in w["models"]?.AsArray() ?? [])
                workspace.Models.Add(new ModelSeed(
                    (string?)m!["id"] ?? throw new InvalidDataException("A model in the configuration has no id."),
                    (string?)m["name"] ?? "Model",
                    (string?)m["source"],
                    (string?)m["seedData"],
                    (int?)m["generatedRows"],
                    (int?)m["seed"] ?? 42));
            config.Workspaces.Add(workspace);
        }
        return config;
    }
}

/// <summary>Sign-in to the portal through a tenant emulator: OpenID Connect code flow, confidential client.</summary>
public sealed record SignInConfig(string Authority, string ClientId, string ClientSecret);

public sealed class WorkspaceSeed
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string Description { get; init; } = "";
    public List<MemberSeed> Members { get; } = [];
    public List<ModelSeed> Models { get; } = [];
}

/// <summary>
/// A workspace role. <c>Principal</c> is an email, an app's client id or a managed identity's client id;
/// <c>ObjectId</c> is the principal's oid in the tenant, which is what a token carries.
/// </summary>
public sealed record MemberSeed(string Principal, string? ObjectId, string Role, string Kind, string? DisplayName);

/// <summary>A semantic model to load at start: a definition on disk, optional CSVs, optional generated rows.</summary>
public sealed record ModelSeed(string Id, string Name, string? Source, string? SeedData, int? GeneratedRows, int Seed);
