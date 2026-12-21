using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Aspire.Hosting.AI;

/// <summary>
/// The document handed to the platform emulator as <c>AIP_EMULATOR_JSON</c> (contracts C§3.4).
/// camelCase on the wire. The hosting package writes it; <c>AIPlatform.Emulator</c> reads it.
/// </summary>
public sealed record AIPlatformEmulatorConfig
{
    public string? PlanStorage { get; init; }
    public IReadOnlyList<AIPlatformPlan>? Plans { get; init; }
    public required string PublicUrl { get; init; }
    public required string DataDir { get; init; }
    public required AIPlatformInfo Platform { get; init; }
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];
    public bool SelfServiceProjects { get; init; } = true;
    public string DefaultTier { get; init; } = "experiment";
    public bool DemoApproval { get; init; } = true;
    public IReadOnlyList<AIPlatformUser> Users { get; init; } = [];
    public IReadOnlyList<AIPlatformClient> Clients { get; init; } = [];
    public IReadOnlyDictionary<string, AIPlatformTier> Tiers { get; init; } = new Dictionary<string, AIPlatformTier>();
    public IReadOnlyList<AIPlatformUpstream> Upstreams { get; init; } = [];
    public IReadOnlyList<AIPlatformModel> Models { get; init; } = [];
    public IReadOnlyDictionary<string, string> TierDefaults { get; init; } = new Dictionary<string, string>();
    public AIPlatformProjectPolicy ProjectPolicy { get; init; } = new();

    /// <summary>The platform's <c>anthropic-beta</c> allow-list (spec §9.1); null: the emulator's default list.</summary>
    public IReadOnlyList<string>? AnthropicBetas { get; init; }
    public IReadOnlyList<AIPlatformSeedProject> SeedProjects { get; init; } = [];
    public int MirrorIntervalSeconds { get; init; } = 10;

    /// <summary>Brokered sign-in (contracts C§3.5b); null means the built-in <c>/idp</c>.</summary>
    public AIPlatformSignInConfig? SignIn { get; init; }

    /// <summary>The Agent Setup Protocol beside this one (spec §8.22); null leaves it on.</summary>
    public AIPlatformAgentSetup? AgentSetup { get; init; }

    /// <summary>The look of the platform's own pages (contracts C§3.4); null keeps the neutral look.</summary>
    public AIPlatformPageBranding? Branding { get; init; }

    /// <summary>The portal MCP server behind <c>/x/agentics/mcp</c> (port contract P§8.2); null leaves the defaults.</summary>
    public AIPlatformMcp? Mcp { get; init; }

    /// <summary>Departments (P§8.2); null when none were declared.</summary>
    public IReadOnlyList<AIPlatformDepartment>? Departments { get; init; }

    /// <summary>Blueprints, initiatives, data products and rules (P§8.2); null: no catalogue endpoints.</summary>
    public AIPlatformCatalogue? Catalogue { get; init; }

    /// <summary>Activity lines written once into a fresh state (P§4.9); null when none.</summary>
    public IReadOnlyList<AIPlatformSeedActivity>? SeedActivity { get; init; }

    /// <summary>The tool catalog implementation (toolgate contract T§10.1); null: none. Never carries the key.</summary>
    public AIPlatformToolCatalog? ToolCatalog { get; init; }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed record AIPlatformInfo(string Name, string Operator, string Instance, string? Portal);

/// <summary>Accent, background and wordmark of the platform's own pages, and one note line under them.
/// Images are <c>data:</c> URIs.</summary>
public sealed record AIPlatformPageBranding(string? AccentColor, string? BackgroundColor, string? BackgroundImage, string? Logo, string? Note);

/// <summary>A person. <paramref name="Department"/>, <paramref name="JobTitle"/> and <paramref name="Site"/>
/// are the directory profile (P§4.7) and are left out of the JSON when null.
/// <paramref name="Roles"/> and <paramref name="Groups"/> go into the person's built-in access token, only
/// when a tool catalog is wired (T§10.1).</summary>
public sealed record AIPlatformUser(string Username, string Name, bool Admin, string? Department = null, string? JobTitle = null, string? Site = null,
    IReadOnlyList<string>? Roles = null, IReadOnlyList<string>? Groups = null);

/// <summary><c>toolCatalog</c> in the emulator config: where the implementation answers, the claims the
/// identity source emits, and whether <c>/mcp</c> offers OAuth metadata. The key travels as
/// <c>AIPLATFORM_TOOLGATE_KEY</c>.</summary>
public sealed record AIPlatformToolCatalog(string Url, IReadOnlyList<string>? Claims, bool McpOAuth);

public sealed record AIPlatformDepartment(string Key, string Name);

public sealed record AIPlatformBlueprint(string Id, string Name, string? Description, JsonNode? YouGet, string? SuggestedPrompt);

public sealed record AIPlatformInitiative(
    string Id,
    string Name,
    string? Description,
    string? Department,
    IReadOnlyList<string>? Departments,
    bool CompanyWide,
    string? Origin,
    string? BlueprintId,
    string? ProjectId,
    IReadOnlyList<string>? Projects,
    bool Builtin,
    string? Href);

/// <summary>A data product. <c>Snapshot</c> is relative to the emulator's data directory (<c>snapshots/&lt;id&gt;.json</c>).</summary>
public sealed record AIPlatformDataProduct(
    string Id,
    string Name,
    string? Kind,
    string? Owner,
    string? Department,
    string? Description,
    string? Sensitivity,
    string Access,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> OwnerUsernames,
    string? Snapshot,
    string? JsGlobal);

public sealed record AIPlatformRule(string Id, string Title, string Text);

public sealed record AIPlatformCatalogue(
    IReadOnlyList<AIPlatformBlueprint> Blueprints,
    IReadOnlyList<AIPlatformInitiative> Initiatives,
    IReadOnlyList<AIPlatformDataProduct> DataProducts,
    IReadOnlyList<AIPlatformRule> Rules,
    IReadOnlyDictionary<string, string>? StageByStatus);

public sealed record AIPlatformSeedActivity(string Text, string? Link, string? Project, double HoursAgo);

public sealed record AIPlatformSeedDisplay(long? LiveTokensPerMinute, double? LastActiveHoursAgo);

public sealed record AIPlatformSeedUsage(
    string App,
    string Stage,
    string? Developer,
    string PlatformModel,
    int Days,
    long DailyInputTokens,
    long DailyOutputTokens,
    long DailyRequests,
    double CachedRatio,
    int RandomSeed);

/// <summary>The identity provider the platform brokers to (spec §7.2).</summary>
public sealed record AIPlatformSignInConfig(string Issuer, string ClientId, string PortalClientId, string? Audience, string AdminRole, string? DisplayName, string? Backchannel = null,
    IReadOnlyList<string>? LoopbackRedirectUris = null);

/// <summary><c>agentSetup</c> in the emulator config: whether the Agent Setup Protocol is served (spec §8.22).</summary>
public sealed record AIPlatformAgentSetup(bool Enabled)
{
    /// <summary>What the option writes: nothing while it is on, which is the emulator's own default.</summary>
    internal static AIPlatformAgentSetup? From(AIGatewayEmulatorOptions options) => options.AgentSetup ? null : new(false);
}

public sealed record AIPlatformClient(string ClientId, IReadOnlyList<string> Grants, IReadOnlyList<string>? RedirectUris = null)
{
    /// <summary>The public client of the developer tools at the built-in sign-in (discovery <c>auth.clientId</c>): the device
    /// grant, and the code grant with PKCE on three loopback addresses for agent setup (spec §8.22). Three, so that a
    /// client finds one whose port is free. An emulator without a configured client defines the same one.</summary>
    internal static AIPlatformClient Cli { get; } = new("aip-cli", ["device_code", "authorization_code", "refresh_token"],
        ["http://127.0.0.1:51789/callback", "http://127.0.0.1:51790/callback", "http://127.0.0.1:51791/callback"]);
}

public sealed record AIPlatformTier(long TokensPerMinute, long TokensPerMonth);

/// <summary>One model source behind the platform.</summary>
/// <param name="Id">The name models refer to in their <c>upstream</c> field.</param>
/// <param name="BaseUrl">Foundry: the emulator's root. <c>openai-compatible</c>: the OpenAI base URL (ends in <c>/v1</c>). Fake: empty.</param>
/// <param name="Account">Foundry: the account the deployments live in. Otherwise empty.</param>
/// <param name="AccountKey">Foundry: the account key the platform mirrors keys with. Otherwise empty.</param>
/// <param name="AnthropicBaseUrl"><c>openai-compatible</c>: where the same service answers the Messages API, if it does.</param>
/// <param name="Reply">Fake: the reply template (<c>{upstream}</c>, <c>{model}</c>, <c>{platformModel}</c>, <c>{protocol}</c>, <c>{prompt}</c>).</param>
/// <param name="PlatformUrl">Where the upstream reaches the platform, when that is not the public URL
/// (a Foundry container reaches a host-side platform at <c>host.docker.internal</c>).</param>
/// <param name="Kind"><c>foundry-emulator</c>, <c>openai-compatible</c> or <c>fake</c>.</param>
/// <param name="ApiKeyVariable"><c>openai-compatible</c>: the environment variable holding the upstream key; the key
/// itself is never in the config JSON.</param>
public sealed record AIPlatformUpstream(string Id, string Kind, string BaseUrl, string Account, string AccountKey, string? PlatformUrl = null,
    string? ApiKeyVariable = null, string? AnthropicBaseUrl = null, string? Reply = null)
{
    /// <summary><c>full</c> (default when absent) or <c>passthrough</c>.</summary>
    public string? DataPlane { get; init; }
    /// <summary>The upstream's own key API; null for one shared key.</summary>
    public AIPlatformNativeKeys? Native { get; init; }
    /// <summary>Response-header prefixes the platform removes for this upstream.</summary>
    public IReadOnlyList<string>? UpstreamOnlyHeaders { get; init; }
    /// <summary>Whether caller-context headers (spec §9.5) go to this upstream; null keeps the emulator's default.</summary>
    public bool? CallerContext { get; init; }
    /// <summary>The operator's rules for compliance-affecting request members, by member path; null for the platform's own.</summary>
    public IReadOnlyDictionary<string, AIPlatformRequestField>? RequestFields { get; init; }
}

/// <summary><c>upstreams[].requestFields.&lt;path&gt;</c> in the emulator config.</summary>
public sealed record AIPlatformRequestField(string Action)
{
    public IReadOnlyList<System.Text.Json.Nodes.JsonNode?>? Values { get; init; }
    public System.Text.Json.Nodes.JsonNode? Value { get; init; }
    public IReadOnlyList<string>? Protocols { get; init; }
    public string? Reason { get; init; }
}

/// <summary><c>upstreams[].native</c> in the emulator config: the admin key is named by its environment variable.</summary>
public sealed record AIPlatformNativeKeys(string Kind, string Keys, string? AdminUrl, string? AdminKeyVariable, IReadOnlyDictionary<string, string>? Settings)
{
    /// <summary>The environment variables holding the pool's further upstream keys; never the keys.</summary>
    public IReadOnlyList<string>? PoolKeyVariables { get; init; }
}

/// <summary><c>mcp</c> in the emulator config (P§8.2).</summary>
public sealed record AIPlatformMcp(AIMcpCardTheme? CardTheme);

public sealed record AIPlatformModel(
    string Id,
    string Family,
    IReadOnlyList<string> Kinds,
    IReadOnlyList<string> Protocols,
    IReadOnlyList<string> Geography,
    string Attestation,
    string Upstream,
    string Deployment);

public sealed record AIPlatformRecordingPolicy
{
    public bool Allowed { get; init; }
    public IReadOnlyList<string> Stages { get; init; } = [];
}

public sealed record AIPlatformProjectPolicy
{
    public IReadOnlyList<string> DataBoundary { get; init; } = ["EU"];
    public string AttestationFloor { get; init; } = "declared";
    public AIPlatformRecordingPolicy Recording { get; init; } = new();
}

public sealed record AIPlatformSeedProject(
    string Id,
    string DisplayName,
    string Tier,
    string Owner,
    IReadOnlyList<string> Members,
    IReadOnlyDictionary<string, string>? RoleMapping = null,
    IReadOnlyList<AIPlatformSeedApp>? Apps = null,
    bool Repo = false,
    JsonObject? Attributes = null,
    IReadOnlyList<string>? DataProducts = null,
    AIPlatformSeedDisplay? Display = null,
    IReadOnlyList<AIPlatformSeedUsage>? SeedUsage = null);

/// <summary>A seeded registration. <see cref="Request"/> is the spec §8.7 request body.</summary>
public sealed record AIPlatformSeedApp(string Id, string DisplayName, string Stage, JsonObject Request);

public sealed record AIPlatformPlan(string Id, string Profile, string Upstream, decimal PricePerSeat, string Currency,
    bool Emulated, AIPlanTelemetry Telemetry, AIPlanPolicy? Policy, string[] Organizations, Dictionary<string, decimal> Prices);
public sealed record AIPlanTelemetry(AIPlanSource[] Sources, bool Required, string Content, Dictionary<string, string> Repositories);
public sealed record AIPlanSource(string Id, string[] Profiles, string TokenHash);
public sealed record AIPlanPolicy(string[]? SandboxModes, string? ReasoningEffort, string? TelemetryOrigin);
