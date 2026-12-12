using System.Text.Json.Nodes;
using Aspire.Hosting.AI;

namespace Aspire.Hosting;

/// <summary>The platform's model catalogue: platform models backed by Foundry deployments (spec §10).</summary>
[AspireExport(ExposeMethods = true)]
public sealed class AIModelCatalogBuilder
{
    private readonly string _upstream;
    private readonly string[] _defaultProtocols;
    internal AIModelCatalogBuilder(string upstream, string[]? defaultProtocols = null)
    {
        _upstream = upstream;
        _defaultProtocols = defaultProtocols ?? ["openai.chat", "openai.responses"];
    }

    internal List<AIPlatformModel> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>Adds a platform model served by this upstream as <paramref name="deployment"/> (the upstream's own
    /// model id or deployment name). <paramref name="protocols"/> defaults to what the upstream speaks: <c>openai.chat</c>
    /// + <c>openai.responses</c> for Foundry and OpenAI, <c>openai.chat</c> for other OpenAI-compatible services, all three
    /// for the fake.</summary>
    [AspireExportIgnore(Reason = "An optional parameter before params is not representable in ATS; polyglot AppHosts use AddModel as 'model'.")]
    public AIModelCatalogBuilder Model(string platformModel, string deployment, string family,
        string[] geography, string attestation = "declared", params string[] protocols)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(deployment);
        ArgumentException.ThrowIfNullOrWhiteSpace(family);
        ArgumentNullException.ThrowIfNull(geography);
        if (!AIPlatformIds.IsValidRole(platformModel))
            throw new ArgumentException($"'{platformModel}' is not a valid platform model id (spec §5.4).", nameof(platformModel));
        if (geography.Length == 0) throw new ArgumentException("A model needs at least one geography.", nameof(geography));
        Models.Add(new AIPlatformModel(platformModel, family, ["chat"],
            protocols.Length == 0 ? _defaultProtocols : protocols,
            geography, attestation, _upstream, deployment));
        return this;
    }

    /// <summary>The same as <see cref="Model"/> with both protocols and attestation optional: the shape TypeScript and Go
    /// AppHosts see as <c>model(...)</c> / <c>Model(...)</c>. Empty or null protocols mean what the upstream speaks.</summary>
    [AspireExport("model", MethodName = "model")]
    public AIModelCatalogBuilder AddModel(string platformModel, string deployment, string family, string[] geography,
        string[]? protocols = null, string attestation = "declared") =>
        Model(platformModel, deployment, family, geography, attestation, protocols ?? []);

    /// <summary>The tier default for a model role (<c>tierDefaults</c>, step 4 of spec §10.2).</summary>
    public AIModelCatalogBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }
}

/// <summary>What an app asks the platform for (spec §8.6, §8.7) and how it is bound (spec §15).</summary>
public sealed class AIRegistrationBuilder
{
    internal string? AppId { get; private set; }
    internal string StageId { get; private set; } = "dev";
    internal string BindingName { get; private set; } = "ai";
    internal List<(string Name, string Kind, string[] Protocols)> Roles { get; } = [];
    internal string? DefaultRoleName { get; private set; }
    internal string[] DataBoundary { get; private set; } = ["EU"];
    internal Dictionary<string, string> ContextValues { get; } = new(StringComparer.Ordinal);
    internal List<string> SdkFamilies { get; } = [];

    /// <summary>The app id. Default: the resource name, slugged (contracts C§4.2).</summary>
    public AIRegistrationBuilder App(string appId)
    {
        if (!AIPlatformIds.IsValidId(appId)) throw new ArgumentException($"'{appId}' is not a valid app id (spec §5.4).", nameof(appId));
        AppId = appId;
        return this;
    }

    /// <summary>The stage. Default <c>dev</c>; slice 1 serves only <c>dev</c>.</summary>
    public AIRegistrationBuilder Stage(string stage)
    {
        if (!AIPlatformIds.IsValidId(stage)) throw new ArgumentException($"'{stage}' is not a valid stage id (spec §5.4).", nameof(stage));
        StageId = stage;
        return this;
    }

    /// <summary>The binding name; its upper-cased form prefixes the variables. Default <c>ai</c> → <c>AI_*</c>.</summary>
    public AIRegistrationBuilder Binding(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        BindingName = name;
        return this;
    }

    /// <summary>A model role the app calls by name (spec §10.1).</summary>
    public AIRegistrationBuilder Role(string name, string kind = "chat", params string[] protocols)
    {
        if (!AIPlatformIds.IsValidRole(name)) throw new ArgumentException($"'{name}' is not a valid model role (spec §5.4).", nameof(name));
        if (Roles.Any(r => r.Name == name)) throw new ArgumentException($"Role '{name}' is requested twice.", nameof(name));
        Roles.Add((name, kind, protocols));
        return this;
    }

    /// <summary>The role written to <c>AI_MODELNAME</c>. Default: the first <see cref="Role"/>.</summary>
    public AIRegistrationBuilder DefaultRole(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        DefaultRoleName = name;
        return this;
    }

    /// <summary>The registration's data boundary. Default <c>["EU"]</c>.</summary>
    public AIRegistrationBuilder Boundary(params string[] geographies)
    {
        if (geographies.Length == 0) throw new ArgumentException("A boundary needs at least one geography.", nameof(geographies));
        DataBoundary = geographies;
        return this;
    }

    /// <summary>A caller-context value forwarded upstream as <c>ai-platform-&lt;key&gt;</c> (spec §9.5).</summary>
    public AIRegistrationBuilder Context(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ContextValues[key] = value;
        return this;
    }

    /// <summary>SDK families to bind: <c>openai</c> (default), <c>anthropic</c>, <c>azure</c> (spec §15.2–§15.4).</summary>
    public AIRegistrationBuilder Families(params string[] familySdkFamilies)
    {
        foreach (var family in familySdkFamilies)
        {
            var f = family.Trim().ToLowerInvariant();
            if (f is not ("openai" or "anthropic" or "azure"))
                throw new ArgumentException($"Unknown SDK family '{family}'. Use openai, anthropic or azure.", nameof(familySdkFamilies));
            if (!SdkFamilies.Contains(f)) SdkFamilies.Add(f);
        }
        return this;
    }

    internal IReadOnlyList<(string Name, string Kind, string[] Protocols)> EffectiveRoles =>
        Roles.Count == 0 ? [("chat", "chat", [])] : Roles;

    internal string EffectiveDefaultRole => DefaultRoleName ?? EffectiveRoles[0].Name;

    internal IReadOnlyList<string> EffectiveFamilies => SdkFamilies.Count == 0 ? ["openai"] : SdkFamilies;

    /// <summary>The spec §8.7 request body.</summary>
    internal JsonObject BuildStageRequest(string? projectDisplayName, string? component)
    {
        var roles = new JsonArray();
        foreach (var (name, kind, protocols) in EffectiveRoles)
        {
            var role = new JsonObject { ["name"] = name, ["kind"] = kind };
            if (protocols.Length > 0) role["protocols"] = new JsonArray(protocols.Select(p => (JsonNode)p).ToArray());
            roles.Add(role);
        }
        var context = new JsonObject();
        if (projectDisplayName is not null) context["projectName"] = projectDisplayName;
        foreach (var (k, v) in ContextValues) context[k] = v;
        var body = new JsonObject
        {
            ["roles"] = roles,
            ["dataBoundary"] = new JsonArray(DataBoundary.Select(g => (JsonNode)g).ToArray()),
            ["recording"] = false,
            ["context"] = context,
        };
        if (component is not null) body["source"] = new JsonObject { ["component"] = component };
        body["extensions"] = new JsonObject();
        return body;
    }
}

/// <summary>A project the platform creates if it is missing, at every start (spec §8.5).</summary>
public sealed class AISeedProjectBuilder
{
    internal string? TierName { get; private set; }
    internal string? OwnerName { get; private set; }
    internal List<string> Members { get; } = [];
    internal Dictionary<string, string> RoleMappings { get; } = new(StringComparer.Ordinal);
    internal List<AIPlatformSeedApp> Apps { get; } = [];
    internal bool WantsRepo { get; private set; }

    internal System.Text.Json.Nodes.JsonObject Attributes { get; } = [];
    internal List<string> DataProductIds { get; } = [];
    internal AIPlatformSeedDisplay? DisplayValue { get; private set; }
    internal List<AIPlatformSeedUsage> Usage { get; } = [];

    /// <summary>Any member of <c>extensions["agentics.project"]</c> (P§4.6). The verbs below are shortcuts.</summary>
    public AISeedProjectBuilder Attribute(string name, JsonNode? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name is "members" or "owner" or "repo")
            throw new ArgumentException($"'{name}' is owned by the platform; use Owner/Member/Repo.", nameof(name));
        Attributes[name] = value?.DeepClone();
        return this;
    }

    public AISeedProjectBuilder Department(string key) => Attribute("department", key);
    public AISeedProjectBuilder Purpose(string purpose) => Attribute("purpose", purpose);
    /// <summary>The risk level, a free string (P§4.6 <c>riskLevel</c>).</summary>
    public AISeedProjectBuilder Risk(string riskLevel) => Attribute("riskLevel", riskLevel);
    public AISeedProjectBuilder HumanApproval(bool required = true) => Attribute("humanApproval", required);
    /// <summary>The status, a free string; <c>WithInitiativeStage</c> maps it to an initiative stage.</summary>
    public AISeedProjectBuilder Status(string status) => Attribute("status", status);
    public AISeedProjectBuilder Blueprint(string blueprintId) => Attribute("blueprintId", blueprintId);
    public AISeedProjectBuilder Initiative(string initiativeId) => Attribute("initiativeId", initiativeId);
    public AISeedProjectBuilder SuggestedPrompt(string prompt) => Attribute("suggestedPrompt", prompt);

    /// <summary>Grant the project a data product from the start (P§8.2).</summary>
    public AISeedProjectBuilder DataProduct(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!DataProductIds.Contains(id)) DataProductIds.Add(id);
        return this;
    }

    /// <summary>Display-only load (O-10): shown in limits and the portal summary, never enforced.</summary>
    public AISeedProjectBuilder DisplayLoad(long liveTokensPerMinute, double lastActiveHoursAgo)
    {
        DisplayValue = new AIPlatformSeedDisplay(liveTokensPerMinute, lastActiveHoursAgo);
        return this;
    }

    /// <summary>
    /// History generated deterministically when usage is read, one row per day ending yesterday (P§8.2).
    /// It is never written to the platform's ledger and never counts against a limit.
    /// </summary>
    public AISeedProjectBuilder SeededUsage(string app, string platformModel, string? developer, int days,
        long dailyInputTokens, long dailyOutputTokens, long dailyRequests, double cachedRatio = 0, int randomSeed = 1, string stage = "dev")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        Usage.Add(new AIPlatformSeedUsage(app, stage, developer, platformModel, days, dailyInputTokens, dailyOutputTokens,
            dailyRequests, cachedRatio, randomSeed));
        return this;
    }

    /// <summary>Give the seeded project a git repo too (needs <c>WithGit</c>). Seeded projects have none by default.</summary>
    public AISeedProjectBuilder Repo(bool repo = true) { WantsRepo = repo; return this; }

    public AISeedProjectBuilder Tier(string tier) { ArgumentException.ThrowIfNullOrWhiteSpace(tier); TierName = tier; return this; }

    public AISeedProjectBuilder Owner(string username) { ArgumentException.ThrowIfNullOrWhiteSpace(username); OwnerName = username; return this; }

    public AISeedProjectBuilder Member(string username)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        if (!Members.Contains(username)) Members.Add(username);
        return this;
    }

    public AISeedProjectBuilder RoleMapping(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        RoleMappings[role] = platformModel;
        return this;
    }

    /// <summary>A seeded app registration. It gets no key: keys are only ever returned to a caller.</summary>
    public AISeedProjectBuilder App(string appId, string displayName, Action<AIRegistrationBuilder> request)
    {
        if (!AIPlatformIds.IsValidId(appId)) throw new ArgumentException($"'{appId}' is not a valid app id (spec §5.4).", nameof(appId));
        ArgumentNullException.ThrowIfNull(request);
        var registration = new AIRegistrationBuilder();
        request(registration);
        Apps.Add(new AIPlatformSeedApp(appId, displayName, registration.StageId,
            registration.BuildStageRequest(null, appId)));
        return this;
    }
}
