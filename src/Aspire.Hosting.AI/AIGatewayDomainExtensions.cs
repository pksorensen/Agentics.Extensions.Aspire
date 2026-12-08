using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// The directory and catalogue of the platform emulator (port contract P§4.6-P§4.9, P§7.2): departments,
/// people's profiles, blueprints, initiatives, data products with snapshots, rules and seed activity.
/// Everything is serialised into <c>AIP_EMULATOR_JSON</c> at start; snapshot files are copied into the
/// emulator's data directory, so the same config works for a source project and a container.
/// </summary>
public static class AIGatewayDomainExtensions
{
    /// <summary>A department: the <c>department</c> attribute of projects and people, and usage by department.</summary>
    public static IResourceBuilder<AIGatewayResource> WithDepartment(this IResourceBuilder<AIGatewayResource> gateway, string key, string name)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        gateway.Resource.Departments.RemoveAll(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));
        gateway.Resource.Departments.Add(new AIPlatformDepartment(key, name));
        return gateway;
    }

    /// <summary>
    /// A person's directory profile (P§4.7): department key, job title and site. Works with the built-in
    /// identity source and with <c>WithSignIn</c>, where the people come from the tenant; the profile is
    /// matched by username at start, in either call order.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithUserProfile(this IResourceBuilder<AIGatewayResource> gateway,
        string username, string? department, string? jobTitle = null, string? site = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        gateway.Resource.Profiles[username] = (Blank(department), Blank(jobTitle), Blank(site));
        return gateway;
    }

    /// <summary>A blueprint: a starting point a new project can be made from.</summary>
    public static IResourceBuilder<AIGatewayResource> WithBlueprint(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string name, string description, string youGet, string? suggestedPrompt = null) =>
        AddBlueprint(gateway, id, name, description, JsonValue.Create(youGet), suggestedPrompt);

    /// <summary>A blueprint whose "you get" is a list of points.</summary>
    public static IResourceBuilder<AIGatewayResource> WithBlueprint(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string name, string description, IEnumerable<string> youGet, string? suggestedPrompt = null) =>
        AddBlueprint(gateway, id, name, description, new JsonArray(youGet.Select(y => (JsonNode)y).ToArray()), suggestedPrompt);

    private static IResourceBuilder<AIGatewayResource> AddBlueprint(IResourceBuilder<AIGatewayResource> gateway,
        string id, string name, string? description, JsonNode? youGet, string? suggestedPrompt)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        gateway.Resource.HasCatalogue = true;
        gateway.Resource.Blueprints.RemoveAll(b => b.Id == id);
        gateway.Resource.Blueprints.Add(new AIPlatformBlueprint(id, name, description, youGet, suggestedPrompt));
        return gateway;
    }

    /// <summary>An initiative: an idea or a wish that becomes a project. Its stage is computed from the
    /// projects linked to it (see <see cref="WithInitiativeStage"/>).</summary>
    public static IResourceBuilder<AIGatewayResource> WithInitiative(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string name, Action<AIInitiativeBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var b = new AIInitiativeBuilder();
        configure?.Invoke(b);
        gateway.Resource.HasCatalogue = true;
        gateway.Resource.Initiatives.RemoveAll(i => i.Id == id);
        gateway.Resource.Initiatives.Add(new AIPlatformInitiative(id, name, b.DescriptionValue, b.DepartmentValue,
            b.DepartmentList.Count == 0 ? null : b.DepartmentList.ToList(), b.IsCompanyWide, b.OriginValue, b.BlueprintValue,
            b.ProjectValue, b.ProjectList.Count == 0 ? null : b.ProjectList.ToList(), b.IsBuiltin, b.HrefValue));
        return gateway;
    }

    /// <summary>Maps a project <c>status</c> to an initiative stage, <c>pilot</c> or <c>production</c>. The kit
    /// has no status words of its own; a PROD approval always counts as production.</summary>
    public static IResourceBuilder<AIGatewayResource> WithInitiativeStage(this IResourceBuilder<AIGatewayResource> gateway,
        string status, string stage)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        if (stage is not ("pilot" or "production")) throw new ArgumentException("stage must be \"pilot\" or \"production\".", nameof(stage));
        gateway.Resource.HasCatalogue = true;
        gateway.Resource.StageByStatus[status] = stage;
        return gateway;
    }

    /// <summary>A data product. With <c>Snapshot(path)</c>, the file is copied into the emulator's data
    /// directory at start and served at <c>/x/agentics/data-products/{id}/snapshot.json|.js</c>.</summary>
    public static IResourceBuilder<AIGatewayResource> WithDataProduct(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string name, Action<AIDataProductBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (!AIPlatformIds.IsValidId(id)) throw new ArgumentException($"'{id}' is not a valid data product id (lower-case letters, digits, '-').", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var b = new AIDataProductBuilder();
        configure?.Invoke(b);
        string? source = null;
        if (b.SnapshotPath is { } path)
            source = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(gateway.ApplicationBuilder.AppHostDirectory, path));
        AddDataProduct(gateway.Resource, new AIPlatformDataProduct(id, name, b.KindValue, b.OwnerValue, b.DepartmentValue ?? b.OwnerValue,
            b.DescriptionValue, b.SensitivityValue, b.AccessValue, b.TagList.ToList(), b.OwnerUsernameList.ToList(),
            source is null ? null : SnapshotPath(id), b.JsGlobalValue), source);
        return gateway;
    }

    private static void AddDataProduct(AIGatewayResource resource, AIPlatformDataProduct product, string? source)
    {
        resource.HasCatalogue = true;
        resource.DataProducts.RemoveAll(d => d.Product.Id == product.Id);
        resource.DataProducts.Add((product, source));
    }

    /// <summary>A rule shown with the data catalogue (P§4.8 <c>rules</c>).</summary>
    public static IResourceBuilder<AIGatewayResource> WithCatalogueRule(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string title, string text)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        gateway.Resource.HasCatalogue = true;
        gateway.Resource.Rules.RemoveAll(r => r.Id == id);
        gateway.Resource.Rules.Add(new AIPlatformRule(id, title, text));
        return gateway;
    }

    /// <summary>A line in the activity feed, written once into a fresh platform state, dated
    /// <paramref name="hoursAgo"/> before that first start.</summary>
    public static IResourceBuilder<AIGatewayResource> WithSeedActivity(this IResourceBuilder<AIGatewayResource> gateway,
        string text, string? link, double hoursAgo, string? project = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        gateway.Resource.SeedActivity.Add(new AIPlatformSeedActivity(text, link, project, hoursAgo));
        return gateway;
    }

    /// <summary>
    /// Loads a whole catalogue from JSON: <c>{"departments", "blueprints", "initiatives", "dataProducts",
    /// "rules", "stageByStatus", "activity"}</c>, each in the P§8.2 shape. A data product's <c>snapshot</c>
    /// is a file path relative to the JSON file. Entries replace earlier ones with the same id.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithCatalogue(this IResourceBuilder<AIGatewayResource> gateway, string jsonPath)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(jsonPath);
        var path = Path.GetFullPath(Path.IsPathRooted(jsonPath) ? jsonPath : Path.Combine(gateway.ApplicationBuilder.AppHostDirectory, jsonPath));
        var root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
        }) as JsonObject ?? throw new InvalidOperationException($"{path} is not a JSON object.");
        var dir = Path.GetDirectoryName(path)!;
        var resource = gateway.Resource;
        resource.HasCatalogue = true;

        foreach (var d in Items(root, "departments"))
            gateway.WithDepartment(Str(d, "key")!, Str(d, "name") ?? Str(d, "key")!);
        foreach (var b in Items(root, "blueprints"))
            AddBlueprint(gateway, Str(b, "id")!, Str(b, "name") ?? Str(b, "id")!, Str(b, "description"), b["youGet"]?.DeepClone(), Str(b, "suggestedPrompt"));
        foreach (var i in Items(root, "initiatives"))
        {
            var id = Str(i, "id")!;
            resource.Initiatives.RemoveAll(x => x.Id == id);
            resource.Initiatives.Add(new AIPlatformInitiative(id, Str(i, "name") ?? id, Str(i, "description"), Str(i, "department"),
                Strs(i, "departments"), Bool(i, "companyWide"), Str(i, "origin"), Str(i, "blueprintId"), Str(i, "projectId"),
                Strs(i, "projects"), Bool(i, "builtin"), Str(i, "href")));
        }
        foreach (var d in Items(root, "dataProducts"))
        {
            var id = Str(d, "id")!;
            string? source = Str(d, "snapshot") is { } s ? Path.GetFullPath(Path.IsPathRooted(s) ? s : Path.Combine(dir, s)) : null;
            var tags = Strs(d, "tags")?.ToList() ?? [];
            AddDataProduct(resource, new AIPlatformDataProduct(id, Str(d, "name") ?? id, Str(d, "kind"), Str(d, "owner"),
                Str(d, "department") ?? Str(d, "owner"), Str(d, "description"), Str(d, "sensitivity"), Str(d, "access") ?? "requestable",
                tags, Strs(d, "ownerUsernames") ?? [], source is null ? null : SnapshotPath(id), Str(d, "jsGlobal")), source);
        }
        foreach (var r in Items(root, "rules"))
            gateway.WithCatalogueRule(Str(r, "id")!, Str(r, "title") ?? "", Str(r, "text") ?? "");
        if (root["stageByStatus"] is JsonObject map)
            foreach (var (status, stage) in map)
                if (stage?.GetValue<string>() is { } st) gateway.WithInitiativeStage(status, st);
        foreach (var a in Items(root, "activity"))
            resource.SeedActivity.Add(new AIPlatformSeedActivity(Str(a, "text") ?? "", Str(a, "link"), Str(a, "project"),
                a["hoursAgo"]?.GetValue<double>() ?? 0));
        return gateway;
    }

    // ---- internals ----------------------------------------------------------------------------

    internal static string SnapshotPath(string id) => $"snapshots/{id}.json";

    /// <summary>People with their profiles merged in by username (built-in users or the tenant's).</summary>
    internal static IReadOnlyList<AIPlatformUser> WithProfiles(AIGatewayResource gateway, IReadOnlyList<AIPlatformUser> users)
    {
        if (gateway.Profiles.Count == 0) return users;
        return users.Select(u => gateway.Profiles.TryGetValue(u.Username, out var p)
            ? u with { Department = p.Department ?? u.Department, JobTitle = p.JobTitle ?? u.JobTitle, Site = p.Site ?? u.Site }
            : u).ToList();
    }

    /// <summary>The catalogue for <c>AIP_EMULATOR_JSON</c>, null when none was declared. Copies each snapshot
    /// into <c>{dataDir}/snapshots/</c> first; the config names it relative to the data directory.</summary>
    internal static AIPlatformCatalogue? Catalogue(AIGatewayResource gateway, string dataDir, bool copySnapshots = true)
    {
        if (!gateway.HasCatalogue) return null;
        foreach (var (product, source) in gateway.DataProducts)
        {
            if (source is null || !copySnapshots) continue;
            if (!File.Exists(source))
                throw new DistributedApplicationException($"The snapshot of data product '{product.Id}' is missing: {source}");
            var target = Path.Combine(dataDir, product.Snapshot!);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite: true);
        }
        return new AIPlatformCatalogue(gateway.Blueprints.ToList(), gateway.Initiatives.ToList(),
            gateway.DataProducts.Select(d => d.Product).ToList(), gateway.Rules.ToList(),
            gateway.StageByStatus.Count == 0 ? null : new Dictionary<string, string>(gateway.StageByStatus));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static IEnumerable<JsonObject> Items(JsonObject root, string name) =>
        (root[name] as JsonArray ?? []).OfType<JsonObject>();

    private static string? Str(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static bool Bool(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static IReadOnlyList<string>? Strs(JsonObject o, string name) =>
        o[name] is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;
}

/// <summary>Options of <see cref="AIGatewayDomainExtensions.WithInitiative"/>.</summary>
public sealed class AIInitiativeBuilder
{
    internal string? DescriptionValue { get; private set; }
    internal string? DepartmentValue { get; private set; }
    internal List<string> DepartmentList { get; } = [];
    internal bool IsCompanyWide { get; private set; }
    internal string? OriginValue { get; private set; }
    internal string? BlueprintValue { get; private set; }
    internal string? ProjectValue { get; private set; }
    internal List<string> ProjectList { get; } = [];
    internal bool IsBuiltin { get; private set; }
    internal string? HrefValue { get; private set; }

    public AIInitiativeBuilder Description(string text) { DescriptionValue = text; return this; }

    /// <summary>The owning department; more departments may follow.</summary>
    public AIInitiativeBuilder Department(string key, params string[] more)
    {
        DepartmentValue ??= key;
        foreach (var k in more.Prepend(key)) if (!DepartmentList.Contains(k)) DepartmentList.Add(k);
        return this;
    }

    /// <summary>Where the idea came from, e.g. <c>wish</c> or <c>blueprint</c>.</summary>
    public AIInitiativeBuilder Origin(string origin) { OriginValue = origin; return this; }
    public AIInitiativeBuilder Blueprint(string blueprintId) { BlueprintValue = blueprintId; return this; }

    /// <summary>The project this initiative becomes; it counts only once that project exists.</summary>
    public AIInitiativeBuilder Project(string projectId)
    {
        ProjectValue ??= projectId;
        if (!ProjectList.Contains(projectId)) ProjectList.Add(projectId);
        return this;
    }

    public AIInitiativeBuilder CompanyWide(bool companyWide = true) { IsCompanyWide = companyWide; return this; }

    /// <summary>Already in production outside the platform; <paramref name="href"/> is where it lives.</summary>
    public AIInitiativeBuilder Builtin(string? href = null) { IsBuiltin = true; HrefValue = href; return this; }
}

/// <summary>Options of <see cref="AIGatewayDomainExtensions.WithDataProduct"/>.</summary>
public sealed class AIDataProductBuilder
{
    internal string? KindValue { get; private set; }
    internal string? OwnerValue { get; private set; }
    internal string? DepartmentValue { get; private set; }
    internal List<string> OwnerUsernameList { get; } = [];
    internal string? DescriptionValue { get; private set; }
    internal string? SensitivityValue { get; private set; }
    internal string AccessValue { get; private set; } = "requestable";
    internal List<string> TagList { get; } = [];
    internal string? SnapshotPath { get; private set; }
    internal string? JsGlobalValue { get; private set; }

    public AIDataProductBuilder Kind(string kind) { KindValue = kind; return this; }

    /// <summary>The owning department, and the people who may decide access requests besides admins.</summary>
    public AIDataProductBuilder Owner(string department, params string[] usernames)
    {
        OwnerValue = department;
        foreach (var u in usernames) if (!OwnerUsernameList.Contains(u, StringComparer.OrdinalIgnoreCase)) OwnerUsernameList.Add(u);
        return this;
    }

    public AIDataProductBuilder Department(string key) { DepartmentValue = key; return this; }
    public AIDataProductBuilder Description(string text) { DescriptionValue = text; return this; }
    public AIDataProductBuilder Sensitivity(string sensitivity) { SensitivityValue = sensitivity; return this; }

    /// <summary><c>granted</c> (every project may read it) or <c>requestable</c> (the default).</summary>
    public AIDataProductBuilder Access(string access)
    {
        if (access is not ("granted" or "requestable")) throw new ArgumentException("access must be \"granted\" or \"requestable\".", nameof(access));
        AccessValue = access;
        return this;
    }

    public AIDataProductBuilder Tag(string tag) { if (!TagList.Contains(tag)) TagList.Add(tag); return this; }

    /// <summary>A JSON file (relative to the AppHost) served as the product's snapshot; <paramref name="jsGlobal"/>
    /// is the global <c>snapshot.js</c> assigns.</summary>
    public AIDataProductBuilder Snapshot(string path, string? jsGlobal = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        SnapshotPath = path;
        JsGlobalValue = jsGlobal;
        return this;
    }
}
