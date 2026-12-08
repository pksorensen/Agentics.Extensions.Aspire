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
    public IReadOnlyList<AIPlatformSeedProject> SeedProjects { get; init; } = [];
    public int MirrorIntervalSeconds { get; init; } = 10;

    /// <summary>Brokered sign-in (contracts C§3.5b); null means the built-in <c>/idp</c>.</summary>
    public AIPlatformSignInConfig? SignIn { get; init; }

    /// <summary>The look of the platform's own pages (contracts C§3.4); null keeps the neutral look.</summary>
    public AIPlatformPageBranding? Branding { get; init; }

    /// <summary>The portal MCP server behind <c>/x/agentics/mcp</c> (port contract P§8.2); null leaves the defaults.</summary>
    public AIPlatformMcp? Mcp { get; init; }

    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

public sealed record AIPlatformInfo(string Name, string Operator, string Instance, string? Portal);

/// <summary>Accent, background and wordmark of the platform's own pages, and one note line under them.
/// Images are <c>data:</c> URIs.</summary>
public sealed record AIPlatformPageBranding(string? AccentColor, string? BackgroundColor, string? BackgroundImage, string? Logo, string? Note);

public sealed record AIPlatformUser(string Username, string Name, bool Admin);

/// <summary>The identity provider the platform brokers to (spec §7.2).</summary>
public sealed record AIPlatformSignInConfig(string Issuer, string ClientId, string PortalClientId, string? Audience, string AdminRole, string? DisplayName, string? Backchannel = null);

public sealed record AIPlatformClient(string ClientId, IReadOnlyList<string> Grants, IReadOnlyList<string>? RedirectUris = null);

public sealed record AIPlatformTier(long TokensPerMinute, long TokensPerMonth);

/// <param name="PlatformUrl">Where the upstream reaches the platform, when that is not the public URL
/// (a Foundry container reaches a host-side platform at <c>host.docker.internal</c>).</param>
public sealed record AIPlatformUpstream(string Id, string Kind, string BaseUrl, string Account, string AccountKey, string? PlatformUrl = null);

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
    bool Repo = false);

/// <summary>A seeded registration. <see cref="Request"/> is the spec §8.7 request body.</summary>
public sealed record AIPlatformSeedApp(string Id, string DisplayName, string Stage, JsonObject Request);
