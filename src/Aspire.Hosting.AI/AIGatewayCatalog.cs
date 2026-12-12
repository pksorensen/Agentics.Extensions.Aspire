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
    [JsonIgnore] public bool SpeaksAnthropic => Kind == AIUpstreamKinds.Fake || AnthropicBaseUrl is not null;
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
