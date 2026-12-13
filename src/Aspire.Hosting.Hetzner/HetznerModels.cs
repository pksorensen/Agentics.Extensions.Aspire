namespace Aspire.Hosting.Hetzner;

/// <summary>
/// Everything the AppHost tells the emulator, serialised into <c>HETZNER_EMULATOR_JSON</c>. Records rather
/// than options, so the hosting package and the emulator process agree on one shape.
/// </summary>
public sealed record HetznerSeed(
    IReadOnlyList<HetznerTokenSeed>? Tokens = null,
    IReadOnlyList<string>? ApiTokens = null,
    HetznerBehaviour? Behaviour = null);

/// <summary>
/// An inference token that exists when the emulator starts: what a developer would have created in the
/// Hetzner console. Seeded by name — a later start with the same name keeps the token's id and usage, and
/// takes the key given here.
/// </summary>
/// <param name="Name">The token's name (lower case, digits, <c>.-_</c>), unique per project.</param>
/// <param name="Key">The key, <c>hit_</c> + 48 characters.</param>
/// <param name="CostCap">Monthly cap without VAT, in EUR. Hetzner applies 10.00 when it is not given.</param>
/// <param name="Labels">Labels, as the management API shows them.</param>
/// <param name="Scenario">A playback scenario every call with this token plays, unless the request names one.</param>
public sealed record HetznerTokenSeed(
    string Name,
    string Key,
    decimal CostCap = 10.00m,
    IReadOnlyDictionary<string, string>? Labels = null,
    string? Scenario = null);

/// <summary>How the emulator behaves. Every default is Hetzner's, measured 2026-12-13.</summary>
/// <param name="TokenLimit">Inference tokens one account may hold; the 21st create is 403 <c>resource_limit_exceeded</c>.</param>
/// <param name="Vat">VAT rate for <c>gross</c> amounts: gross = net × (1 + Vat). Default 0: a business account is
/// billed with reverse charge, and the real API shows gross == net (measured 2026-12-13).</param>
/// <param name="RequestsPerMinute">Requests per model per token per minute before 429 (Hetzner's <c>request_limit</c>).</param>
/// <param name="PropagationDelayMs">How long a new key answers 401 before it works.</param>
/// <param name="ScenarioDirectory">Where playback scenarios (<c>*.yaml</c>, <c>*.json</c>) are read from.</param>
/// <param name="ModelScenarios">A scenario per model id: every call to that model plays it.</param>
/// <param name="ChunkSize">Characters per streamed delta.</param>
/// <param name="ChunkDelayMs">Pause between streamed deltas.</param>
public sealed record HetznerBehaviour(
    int TokenLimit = 20,
    decimal Vat = 0m,
    int RequestsPerMinute = 100,
    int PropagationDelayMs = 0,
    string? ScenarioDirectory = null,
    IReadOnlyDictionary<string, string>? ModelScenarios = null,
    int ChunkSize = 24,
    int ChunkDelayMs = 0);
