namespace Aspire.Hosting.AnthropicOrganization;

/// <summary>
/// Everything the AppHost tells the emulator, serialised into <c>ANTHROPIC_EMULATOR_JSON</c>. Records rather than
/// options, so the hosting package and the emulator process agree on one shape.
/// </summary>
/// <param name="Keys">API keys that exist when the emulator starts: what a developer made in the Console. The Anthropic
/// API cannot create keys, so this (and <c>POST /_emulator/keys</c>) is the only way a key comes to exist.</param>
/// <param name="AdminKeys">Admin API keys (<c>sk-ant-admin01-…</c>): the Admin API only, never inference.</param>
/// <param name="Models">The model catalogue; null: <see cref="AnthropicCatalogDefaults"/>.</param>
/// <param name="Profiles">User profiles that exist at start (matched by reference id: seeding twice makes no second one).</param>
/// <param name="Behaviour">How the emulator behaves; null: the defaults.</param>
public sealed record AnthropicSeed(
    IReadOnlyList<AnthropicKeySeed>? Keys = null,
    IReadOnlyList<string>? AdminKeys = null,
    IReadOnlyList<AnthropicModelSeed>? Models = null,
    IReadOnlyList<AnthropicProfileSeed>? Profiles = null,
    AnthropicBehaviour? Behaviour = null)
{
    public AnthropicSeatPlan? SeatPlan { get; init; }
}

/// <summary>Claude subscription seats and rolling capacities in weighted output tokens.</summary>
public sealed record AnthropicSeatPlan(
    string PlanType = "team",
    string OrganizationName = "Emulator",
    IReadOnlyList<AnthropicSeatSeed>? Seats = null,
    decimal Standard5h = 100_000, decimal Standard7d = 1_000_000,
    decimal Premium5h = 500_000, decimal Premium7d = 5_000_000,
    IReadOnlyDictionary<string, decimal>? ModelWeights = null);

/// <summary>Omit the account UUID to generate one on first creation.</summary>
public sealed record AnthropicSeatSeed(string Email, string DisplayName, string SeatTier = "standard", Guid AccountUuid = default);

/// <summary>
/// An API key of the organisation. Seeded by name: a later start with the same name keeps the key's id, status and
/// usage, and takes the secret given here.
/// </summary>
/// <param name="Name">The key's name as the Console shows it.</param>
/// <param name="Secret">The key itself, <c>sk-ant-api03-…</c>.</param>
/// <param name="Status"><c>active</c>, <c>inactive</c> or <c>archived</c>.</param>
/// <param name="Role"><c>developer</c> (default) or higher may make user profiles; <c>user</c> may not (403).</param>
/// <param name="WorkspaceId">Null: the default workspace.</param>
/// <param name="ExpiresAt">After this the key is a 401, as an expired Console key.</param>
public sealed record AnthropicKeySeed(
    string Name,
    string Secret,
    string Status = "active",
    string Role = "developer",
    string? WorkspaceId = null,
    DateTimeOffset? ExpiresAt = null);

/// <summary>A model of the catalogue: <c>GET /v1/models</c>, the rate-limit groups and the list price per million
/// tokens (USD) that usage is costed at.</summary>
public sealed record AnthropicModelSeed(
    string Id,
    string DisplayName,
    decimal InputUsdPerMTok,
    decimal OutputUsdPerMTok,
    decimal CacheReadUsdPerMTok,
    long MaxInputTokens = 1_000_000,
    long MaxTokens = 128_000,
    string? Group = null);

/// <summary>A user profile that exists at start.</summary>
public sealed record AnthropicProfileSeed(
    string ReferenceId,
    string AccessType = "application",
    IReadOnlyDictionary<string, string>? Metadata = null);

/// <summary>How the emulator behaves. Defaults are Anthropic's where measured (2026-12-13), else the emulator's own.</summary>
/// <param name="ReportingLagSeconds">How far the Usage and Cost Analytics API (and the legacy reports) run behind:
/// usage younger than this is not reported yet, and <c>data_refreshed_at</c> is now minus this. The real API was
/// 30–70 minutes behind when measured (docs: up to about 4 hours); the emulator defaults to 0 so a test sees its
/// usage at once.</param>
/// <param name="OrganizationId">The <c>anthropic-organization-id</c> every answer carries.</param>
/// <param name="WorkspaceId">The default workspace's id.</param>
/// <param name="CreditBalanceCents">Prepaid credit in US cents; once spent, every inference request of the
/// organisation is <c>402 billing_error</c>. Null: unlimited.</param>
/// <param name="ChunkSize">Characters per streamed text delta.</param>
/// <param name="ChunkDelayMs">Pause between streamed deltas.</param>
public sealed record AnthropicBehaviour(
    int ReportingLagSeconds = 0,
    string OrganizationId = AnthropicCatalogDefaults.OrganizationId,
    string WorkspaceId = AnthropicCatalogDefaults.WorkspaceId,
    long? CreditBalanceCents = null,
    int ChunkSize = 24,
    int ChunkDelayMs = 0);

/// <summary>The emulator's defaults: its organisation, its workspace and its model catalogue.</summary>
public static class AnthropicCatalogDefaults
{
    /// <summary>Made up, in the shape of an organisation id.</summary>
    public const string OrganizationId = "7a1c0e55-0000-4e00-a000-7a9c1a6e0001";

    /// <summary>Made up, in the shape of a workspace id.</summary>
    public const string WorkspaceId = "wrkspc_01EmulatorDefault0000000";

    /// <summary>List prices in USD per million tokens (input, output, cache read), as published for these models.</summary>
    public static IReadOnlyList<AnthropicModelSeed> Models { get; } =
    [
        new("claude-opus-5-5", "Claude Opus 5.5", 4.00m, 20.00m, 0.20m, Group: "Claude Opus 5.5"),
        new("claude-sonnet-5-5", "Claude Sonnet 5.5", 2.00m, 10.00m, 0.20m, Group: "Claude Sonnet 5.5"),
        new("claude-haiku-5-5", "Claude Haiku 5.5", 0.10m, 0.50m, 0.01m, Group: "Claude Haiku 5.5"),
        new("claude-opus-5", "Claude Opus 5", 5.00m, 25.00m, 0.50m, Group: "Claude Opus 5"),
        new("claude-sonnet-5", "Claude Sonnet 5", 2.00m, 10.00m, 0.20m, Group: "Claude Sonnet 5"),
        new("claude-haiku-4-5", "Claude Haiku 4.5", 1.00m, 5.00m, 0.10m, MaxInputTokens: 200_000, MaxTokens: 64_000, Group: "Claude Haiku 4.5"),
    ];
}
