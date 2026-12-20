namespace Aspire.Hosting.OpenAIOrganization.Emulator;

/// <summary>What the hosting package hands the emulator in <c>OPENAI_EMULATOR_JSON</c>: the organisation's admin
/// keys, the projects that exist before anyone calls the Admin API (with their user-owned project keys), and how the
/// emulator behaves. Every value is a local emulator's; none is or resembles a real OpenAI key.</summary>
public sealed record OpenAIEmulatorSeed(
    List<string>? AdminKeys = null,
    List<OpenAIProjectSeed>? Projects = null,
    OpenAIBehaviour? Behaviour = null)
{
    public OpenAISeatPlan? SeatPlan { get; init; }
}

/// <summary>One ChatGPT workspace. Each seat has its own rolling capacities in weighted output tokens.</summary>
public sealed record OpenAISeatPlan(
    string PlanType = "team",
    string WorkspaceName = "Emulator",
    IReadOnlyList<OpenAISeatSeed>? Seats = null,
    Guid WorkspaceId = default,
    decimal Primary5h = 100_000, decimal Secondary7d = 1_000_000,
    IReadOnlyDictionary<string, decimal>? ModelWeights = null);

/// <summary>Omit the user id to generate one on first creation.</summary>
public sealed record OpenAISeatSeed(string Email, string Name, string UserId = "");

/// <summary>A project present from the start. <paramref name="Protected"/> marks one the platform must never touch:
/// every write to it is logged as a warning and recorded (<c>GET /_emulator/protected-writes</c>), and refused when
/// <see cref="OpenAIBehaviour.RefuseProtectedWrites"/> is set.</summary>
public sealed record OpenAIProjectSeed(
    string Id,
    string Name,
    string? Residency = null,
    bool Protected = false,
    List<OpenAIKeySeed>? Keys = null,
    List<string>? AllowList = null);

/// <summary>A user-owned project key (<c>sk-proj-…</c>) that exists from the start: the operator's shared key.</summary>
public sealed record OpenAIKeySeed(string Name, string Value, long? SpendLimitCents = null);

/// <summary>A model the organisation can reach, with its list prices and the organisation's rate limits for it.</summary>
public sealed record OpenAIModelSeed(
    string Id,
    bool Reasoning = true,
    bool Embedding = false,
    int Dimensions = 1536,
    decimal InputUsdPerMillion = 1.00m,
    decimal CachedInputUsdPerMillion = 0.10m,
    decimal OutputUsdPerMillion = 5.00m,
    long TokensPerMinute = 1_000_000,
    long RequestsPerMinute = 5_000);

/// <summary>How the emulator behaves. Defaults are what was measured on 2026-12-13 where something was measured, and
/// test-friendly (no lag) where the real figure is a delay.</summary>
public sealed record OpenAIBehaviour(
    string Organization = "org-tangkraftemulator00000",
    List<OpenAIModelSeed>? Models = null,
    List<string>? RetiredModels = null,
    int UsageLagSeconds = 0,
    int ProjectListLagMs = 0,
    bool AllowListReachesExistingKeys = false,
    decimal? CreditUsd = null,
    bool RefuseProtectedWrites = false,
    int ChunkSize = 16,
    string? DataDirectory = null)
{
    /// <summary>The current models, as a minted key's <c>/v1/models</c> listed them on 2026-12-13 (the three the platform
    /// examples use). Prices: terra $1/M in and $5/M out, as implied by the costs API; sol's output $10/M as implied,
    /// its input not measured; text-embedding-3-small at its published $0.02/M.</summary>
    public static IReadOnlyList<OpenAIModelSeed> DefaultModels { get; } =
    [
        new("gpt-6.1-terra", InputUsdPerMillion: 1.00m, CachedInputUsdPerMillion: 0.10m, OutputUsdPerMillion: 5.00m),
        new("gpt-6.2-sol", InputUsdPerMillion: 2.00m, CachedInputUsdPerMillion: 0.20m, OutputUsdPerMillion: 10.00m),
        new("text-embedding-3-small", Reasoning: false, Embedding: true, Dimensions: 1536, InputUsdPerMillion: 0.02m,
            CachedInputUsdPerMillion: 0m, OutputUsdPerMillion: 0m, TokensPerMinute: 5_000_000),
    ];

    /// <summary>Retired: <c>404 model_not_found</c> "has been deprecated" (measured for gpt-5-mini; gpt-5 per the task's
    /// measurement round).</summary>
    public static IReadOnlyList<string> DefaultRetiredModels { get; } = ["gpt-5", "gpt-5-mini"];
}
