using System.Text.Json.Serialization;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI;

/// <summary>The upstream kinds the With* verbs produce.</summary>
public static class AIUpstreamKinds
{
    /// <summary>An Azure AI Foundry account. Its address is known only at start (an Aspire endpoint), so
    /// <see cref="AIUpstreamDefinition.BaseUrl"/> is null and the implementation resolves it.</summary>
    public const string Foundry = "foundry";
    /// <summary>Any service that speaks the OpenAI API at <see cref="AIUpstreamDefinition.BaseUrl"/> with a bearer key.</summary>
    public const string OpenAICompatible = "openai-compatible";
    /// <summary>A scripted fake LLM inside the gateway: no network, no key.</summary>
    public const string Fake = "fake";
}

/// <summary>
/// One model source, as the With* verbs declare it. Implementation-neutral: the emulator, a LiteLLM adapter
/// (one <c>model_list</c> entry per <see cref="AIModelRoute"/>, <c>api_base</c> = <see cref="BaseUrl"/>) or another
/// gateway reads the same record. The key is named, never carried: <see cref="ApiKeyParameter"/> is the name of the
/// secret Aspire parameter, and <see cref="ApiKey"/> (not serialised) is the parameter itself for the implementation
/// to bind to its own environment.
/// </summary>
/// <param name="Id">Unique per gateway; models refer to it.</param>
/// <param name="Kind">One of <see cref="AIUpstreamKinds"/>.</param>
/// <param name="BaseUrl">The OpenAI-compatible base (the part before <c>/chat/completions</c>); null when only known at start.</param>
/// <param name="AnthropicBaseUrl">Where the service speaks the Anthropic Messages API (the part before <c>/v1/messages</c>), if it does.</param>
/// <param name="ApiKeyParameter">The name of the secret parameter that holds the key; null for keyless kinds.</param>
/// <param name="Reply">Fake only: the scripted answer template.</param>
public sealed record AIUpstreamDefinition(
    string Id,
    string Kind,
    string? BaseUrl = null,
    string? AnthropicBaseUrl = null,
    string? ApiKeyParameter = null,
    string? Reply = null)
{
    /// <summary>The secret parameter named by <see cref="ApiKeyParameter"/>. Not serialised.</summary>
    [JsonIgnore] public ParameterResource? ApiKey { get; init; }

    /// <summary>True when the upstream serves the Anthropic Messages API.</summary>
    [JsonIgnore] public bool SpeaksAnthropic => Kind == AIUpstreamKinds.Fake || AnthropicBaseUrl is not null || AnthropicAtStart;

    /// <summary>The upstream serves the Anthropic Messages API at an address known only at start (an emulator on a
    /// dynamic port), so <see cref="AnthropicBaseUrl"/> is null like <see cref="BaseUrl"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnthropicAtStart { get; init; }

    /// <summary>How much of a request the platform handles itself: <see cref="AIDataPlaneModes.Full"/> (parse,
    /// enforce, translate, meter) or <see cref="AIDataPlaneModes.Passthrough"/> (judge credential, model and limits,
    /// then forward the bytes with only the credential and the model name replaced).</summary>
    public string DataPlane { get; init; } = AIDataPlaneModes.Full;

    /// <summary>Keys of its own that this upstream keeps, one per platform credential; null when the platform
    /// presents one shared key (<see cref="ApiKeyParameter"/>).</summary>
    public AIUpstreamNativeKeys? Native { get; init; }

    /// <summary>Prefixes of response headers by which the upstream identifies itself; the platform removes them (spec §9.8).</summary>
    public IReadOnlyList<string>? UpstreamOnlyHeaders { get; init; }

    /// <summary>Whether the caller-context headers of spec §9.5 go to this upstream. Null: the implementation's
    /// default (the emulator sends them to Foundry and the fake, not to a third-party OpenAI-compatible service).
    /// True for a gateway the organisation runs itself and wants the project, app and stage in.</summary>
    public bool? CallerContext { get; init; }

    /// <summary>The operator's rules for request members that change where a request is processed, what the model
    /// service keeps, what it costs, how it is routed or who it is attributed to, by member path; they replace the
    /// platform's rule of the same path unless the platform sets that member itself. Null: the platform's own rules.
    /// Set with <see cref="AIGatewayThinPlatformExtensions.WithRequestField"/>.</summary>
    public IReadOnlyDictionary<string, AIPlatformRequestField>? RequestFields { get; init; }
}

/// <summary>The values of <see cref="AIUpstreamDefinition.DataPlane"/>.</summary>
public static class AIDataPlaneModes
{
    public const string Full = "full";
    public const string Passthrough = "passthrough";
}

/// <summary>The values of <see cref="AIUpstreamNativeKeys.Keys"/>.</summary>
public static class AINativeKeyModes
{
    /// <summary>The platform keeps a second key at the upstream for each credential and swaps it in.</summary>
    public const string Mirrored = "mirrored";
    /// <summary>The platform registers the caller's own key value at the upstream and forwards the caller's
    /// credential header untouched (zero-rewrite). Not what spec §9.2 says; see the kit's thin-platform notes.</summary>
    public const string Caller = "caller";
}

/// <summary>
/// The key-management API of an upstream that keeps keys of its own. Implementation-neutral like the rest of the
/// catalog: <see cref="Kind"/> names the product's key API (the emulator resolves it to a provider), and the admin
/// key is named, never carried.
/// </summary>
/// <param name="Kind">The key API, e.g. <c>fake-gateway</c>.</param>
/// <param name="Keys">One of <see cref="AINativeKeyModes"/>.</param>
/// <param name="AdminUrl">Where the key API is, when it is not at the root of the upstream's base URL.</param>
/// <param name="AdminKeyParameter">The name of the secret parameter that holds the admin key.</param>
/// <param name="Settings">Free-form settings for the provider of that kind.</param>
public sealed record AIUpstreamNativeKeys(
    string Kind,
    string Keys = AINativeKeyModes.Mirrored,
    string? AdminUrl = null,
    string? AdminKeyParameter = null,
    IReadOnlyDictionary<string, string>? Settings = null)
{
    /// <summary>The secret parameter named by <see cref="AdminKeyParameter"/>. Not serialised.</summary>
    [JsonIgnore] public ParameterResource? AdminKey { get; init; }

    /// <summary>The names of further secret parameters, each an upstream key of the same account, that the provider
    /// spreads requests over besides the upstream's own key (a key pool the operator keeps). Null: none.</summary>
    public IReadOnlyList<string>? PoolKeyParameters { get; init; }

    /// <summary>The secret parameters named by <see cref="PoolKeyParameters"/>, in order. Not serialised.</summary>
    [JsonIgnore] public IReadOnlyList<ParameterResource>? PoolKeys { get; init; }
}

/// <summary>
/// One platform model (spec §10) and where it is routed: <see cref="PlatformModel"/> → <see cref="Upstream"/> +
/// <see cref="UpstreamModel"/>. The rest is what the platform advertises for it in its catalogue.
/// </summary>
public sealed record AIModelRoute(
    string PlatformModel,
    string Upstream,
    string UpstreamModel,
    string Family,
    IReadOnlyList<string> Geography,
    IReadOnlyList<string> Protocols,
    string Attestation = "declared");

/// <summary>A snapshot of everything the With* verbs declared on a gateway: upstreams, model routes and the
/// tier defaults per role (spec §10.2 step 4). Plain data, safe to serialise: no key values.</summary>
public sealed record AIGatewayCatalog(
    IReadOnlyList<AIUpstreamDefinition> Upstreams,
    IReadOnlyList<AIModelRoute> Models,
    IReadOnlyDictionary<string, string> TierDefaults);
