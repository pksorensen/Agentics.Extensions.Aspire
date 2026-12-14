namespace Aspire.Hosting.VercelAIGateway;

/// <summary>
/// Everything the AppHost tells the emulator, serialised into <c>VERCEL_AI_GATEWAY_EMULATOR_JSON</c>. Records rather
/// than options, so the hosting package and the emulator process agree on one shape.
/// </summary>
/// <param name="Keys">AI Gateway keys that exist when the emulator starts.</param>
/// <param name="Behaviour">How the emulator behaves.</param>
/// <param name="AccountToken">The Vercel account access token the emulator's account API (<c>/v2/teams</c>,
/// <c>/v1/api-keys</c>) accepts. Null: that API answers 403 to everyone.</param>
/// <param name="TeamId">The one team the account token sees.</param>
public sealed record VercelAIGatewaySeed(
    IReadOnlyList<VercelAIGatewayKeySeed>? Keys = null,
    VercelAIGatewayBehaviour? Behaviour = null,
    string? AccountToken = null,
    string TeamId = "team_emulated0tangkraft0000");

/// <summary>An AI Gateway key that exists when the emulator starts: what a developer creates in the Vercel dashboard.</summary>
/// <param name="Name">The key's name, unique in the emulator. A later start with the same name keeps its spend.</param>
/// <param name="Key">The key, <c>vck_</c> + characters.</param>
/// <param name="BudgetUsd">The key's own budget in USD: once its spend reaches it, a call is 402
/// <c>quota_for_entity_exceeded</c>. Null: none (the account's credit still applies).</param>
public sealed record VercelAIGatewayKeySeed(string Name, string Key, decimal? BudgetUsd = null);

/// <summary>A model the catalogue lists, in the fields of <c>GET /v1/models</c>.</summary>
/// <param name="Id"><c>creator/model</c>.</param>
/// <param name="Type"><c>language</c>, <c>embedding</c>, <c>image</c>, …</param>
/// <param name="Regions">Inference regions (<c>eu</c>, <c>us</c>, <c>au</c>, <c>jp</c>). Null: the member is left out, as the real catalogue does for most models.</param>
/// <param name="Zdr"><c>all</c>, <c>some</c> or <c>none</c>.</param>
/// <param name="NoTraining"><c>all</c>, <c>some</c> or <c>none</c>.</param>
/// <param name="ContextWindow">Tokens of context; 0 for embeddings.</param>
/// <param name="MaxTokens">Tokens of output; 0 for embeddings.</param>
/// <param name="InputPrice">USD per input token, as a decimal string.</param>
/// <param name="Tags">Capability tags (<c>tool-use</c>, <c>vision</c>, …). Null: the member is left out.</param>
/// <param name="OutputPrice">USD per output token, as a decimal string; null for embeddings.</param>
/// <param name="PaidOnly">On the free tier this model answers 403 "Free tier users do not have access to this model".</param>
/// <param name="Provider">The provider the gateway says served it (<c>routing.resolvedProvider</c>). Default: the creator,
/// except <c>openai</c>, measured served by <c>azure</c>.</param>
public sealed record VercelAIGatewayModelSeed(
    string Id,
    string Type = "language",
    IReadOnlyList<string>? Regions = null,
    string Zdr = "all",
    string NoTraining = "all",
    long ContextWindow = 128000,
    long MaxTokens = 16384,
    string InputPrice = "0.00000025",
    string? OutputPrice = "0.000002",
    IReadOnlyList<string>? Tags = null,
    bool PaidOnly = false,
    string? Provider = null);

/// <summary>How the emulator behaves. Every default is a free-tier (hobby) account as measured 2026-12-13/14.</summary>
/// <param name="BalanceUsd">The account's credit in USD. A hobby account starts with 5.00. At or below zero every call is 402.</param>
/// <param name="FreeTier">A hobby account: paid-only models and ZDR answer 403, and the spend report needs a paid plan.</param>
/// <param name="RequestsPerMinutePerModel">Requests per model per minute, account-wide, before 429 with Retry-After.
/// Measured 5 on the free tier. 0: no limit.</param>
/// <param name="PaidOnlyModels">Model ids that answer 403 on the free tier. Null: the catalogue's own <c>PaidOnly</c> flags.</param>
/// <param name="Models">Models added to (or replacing, by id) the built-in catalogue.</param>
/// <param name="ReplaceCatalogue">True: <see cref="Models"/> is the whole catalogue.</param>
/// <param name="SpendReport"><c>GET /v1/report</c> answers with spend per user instead of 403 "requires a paid plan".</param>
/// <param name="AttributionWriteCostUsd">What one request with <c>ai-reporting-user</c>/<c>ai-reporting-tags</c> adds to its
/// cost (<c>surcharge_cost</c>, <c>reporting_tag_write_cost</c>). Measured 0.000075.</param>
/// <param name="GenerationLookupDelayMs">How long <c>GET /v1/generation?id=</c> answers 404 "Usage event not found" after the
/// call. Measured "a few seconds"; default 0.</param>
/// <param name="ChunkSize">Characters per streamed delta.</param>
/// <param name="ChunkDelayMs">Pause between streamed deltas.</param>
/// <param name="KeyActivationDelayMs">How long a key minted through <c>POST /v1/api-keys</c> answers 401 before it works.
/// Measured live 2026-12-14: usable at the first call, 0.9–1.3 s after the mint answered. Default 0.</param>
/// <param name="KeyRevocationDelayMs">How long a key deleted through <c>DELETE /v1/api-keys/{id}</c> keeps working.
/// Measured live 2026-12-14: 66–77 s (one 401 then 200 again before it settled). Default 0.</param>
public sealed record VercelAIGatewayBehaviour(
    decimal BalanceUsd = 5.00m,
    bool FreeTier = true,
    int RequestsPerMinutePerModel = 5,
    IReadOnlyList<string>? PaidOnlyModels = null,
    IReadOnlyList<VercelAIGatewayModelSeed>? Models = null,
    bool ReplaceCatalogue = false,
    bool SpendReport = false,
    decimal AttributionWriteCostUsd = 0.000075m,
    int GenerationLookupDelayMs = 0,
    int ChunkSize = 16,
    int ChunkDelayMs = 0,
    int KeyActivationDelayMs = 0,
    int KeyRevocationDelayMs = 0);
