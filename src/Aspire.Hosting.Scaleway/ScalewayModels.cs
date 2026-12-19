namespace Aspire.Hosting.Scaleway;

/// <summary>
/// Everything the AppHost tells the emulator, serialised into <c>SCALEWAY_EMULATOR_JSON</c>. Records rather than
/// options, so the hosting package and the emulator process agree on one shape.
/// </summary>
/// <param name="Keys">The IAM API keys that exist when the emulator starts.</param>
/// <param name="ProjectId">The Project the keys belong to. Requests to <c>/{project_id}/v1/…</c> must name it; a
/// request to another Project answers 403, as measured with a made-up Project id. Null: any Project id is refused.</param>
/// <param name="Behaviour">Limits, models and streaming.</param>
/// <param name="AdminKeys">IAM API keys that hold <c>IAMManager</c> on the Organization: they authenticate on the IAM
/// API (<c>X-Auth-Token</c>) and nowhere on the Generative APIs surface. What a platform that mints a key per
/// registration holds.</param>
/// <param name="OrganizationId">The Organization the Project belongs to. Null: the Project id (an Organization's
/// default Project has the Organization's id, measured).</param>
public sealed record ScalewaySeed(
    IReadOnlyList<ScalewayKeySeed>? Keys = null,
    string? ProjectId = null,
    ScalewayBehaviour? Behaviour = null,
    IReadOnlyList<ScalewayKeySeed>? AdminKeys = null,
    string? OrganizationId = null);

/// <summary>An IAM API key with access to Generative APIs: what an operator creates for an IAM application in the
/// Scaleway console.</summary>
/// <param name="Name">The key's name in the emulator. A later start with the same name keeps its usage.</param>
/// <param name="AccessKey">The access key, <c>SCW</c> + 17 characters: an identifier, not sent on the data plane.</param>
/// <param name="SecretKey">The secret key, a UUID: what <c>Authorization: Bearer</c> carries.</param>
public sealed record ScalewayKeySeed(string Name, string AccessKey, string SecretKey);

/// <summary>A model the emulator serves, as <c>GET /v1/models</c> lists it.</summary>
/// <param name="Id">The model string, e.g. <c>mistral-small-3.2-24b-instruct-2506</c>.</param>
/// <param name="Type"><c>chat</c> or <c>embedding</c>.</param>
/// <param name="Dimensions">Embedding size; ignored for chat models.</param>
/// <param name="Responses">The model is served on <c>/v1/responses</c> as well as chat. Otherwise 422
/// <c>route_not_supported</c> there.</param>
/// <param name="LegacyErrors">The model's errors use the legacy shape <c>{"object":"error",…}</c> instead of
/// <c>{"error":{…}}</c> (documented for older models such as Llama 3.3 and Gemma 3).</param>
public sealed record ScalewayModelSeed(
    string Id,
    string Type = "chat",
    int Dimensions = 0,
    bool Responses = true,
    bool LegacyErrors = false);

/// <summary>How the emulator behaves. Measured where the live key allowed it (2026-12-14: authentication only); the
/// rest follows Scaleway's documentation and is marked so in the README.</summary>
/// <param name="RequestsPerMinute">Requests per minute for the Project, across keys and models, before 429. 0: no
/// limit (default). Documented example header: 600.</param>
/// <param name="TokensPerMinute">Tokens (input + output) per minute for the Project before 429. 0: no limit.</param>
/// <param name="Locked">Every model answers 423 "Model Locked": what an account without a valid payment method, or a
/// Project rate limit of 0, gets (documented).</param>
/// <param name="Models">Models added to (or replacing, by id) the built-in list.</param>
/// <param name="ReplaceModels">True: <see cref="Models"/> is the whole list.</param>
/// <param name="ChunkSize">Characters per streamed delta.</param>
/// <param name="ChunkDelayMs">Pause between streamed deltas.</param>
/// <param name="UserBudgets">User budgets in tokens (input + output) per model id, as the console sets them: per
/// Project and model, one value that applies to every key, each key counting its own use (documented). A budget of 0
/// answers 423 "Model Locked" (documented). The answer once a budget above 0 is used up is not documented; the
/// emulator answers the same 423, an assumption. The console sets budgets per day or month; the emulator keeps one
/// running total.</param>
/// <param name="Reroutes">Model ids Scaleway answers from another model (id → the model that answers), as it
/// documents it may do for a retired id; the answer's <c>model</c> names the one that answered, which is not
/// documented.</param>
/// <param name="PropagationSeconds">How long after its creation a key minted through the IAM API is refused (403)
/// before it works. Measured 2026-12-14: none observable (the first call, 0.2–0.6 s after the mint, answered 200 in 4
/// of 4 runs, and 15 of 15 over the next 14 s). Default 0.</param>
/// <param name="RevocationLagSeconds">How long a deleted key (or a key of a deleted application) keeps working on the
/// Generative APIs surface. Measured 2026-12-14: chat flapped between 200 and 403 until the last 200 at 57.8 and
/// 59.5 s, then 403 for good; the emulator answers 200 until the lag is over. Default 60; tests set it short.</param>
/// <param name="ApplicationQuota">IAM applications the Organization may hold (documented default 100). Over it:
/// <c>quotas_exceeded</c> (the type is the SDK's; the status, 403, is assumed).</param>
/// <param name="ApiKeyQuota">IAM API keys the Organization may hold, seeded keys included (documented default 100).</param>
/// <param name="PolicyQuota">IAM policies (documented default 50).</param>
/// <param name="GroupQuota">IAM groups (documented default 50).</param>
/// <param name="MaxKeyLifetimeSeconds">The Organization's <c>max_api_key_expiration_duration</c> (measured: one
/// year). A key created without <c>expires_at</c> expires then; a later <c>expires_at</c> is 400.</param>
public sealed record ScalewayBehaviour(
    int RequestsPerMinute = 0,
    int TokensPerMinute = 0,
    bool Locked = false,
    IReadOnlyList<ScalewayModelSeed>? Models = null,
    bool ReplaceModels = false,
    int ChunkSize = 16,
    int ChunkDelayMs = 0,
    IReadOnlyDictionary<string, long>? UserBudgets = null,
    IReadOnlyDictionary<string, string>? Reroutes = null,
    double PropagationSeconds = 0,
    double RevocationLagSeconds = 60,
    int ApplicationQuota = 100,
    int ApiKeyQuota = 100,
    int PolicyQuota = 50,
    int GroupQuota = 50,
    long MaxKeyLifetimeSeconds = 31536000);
