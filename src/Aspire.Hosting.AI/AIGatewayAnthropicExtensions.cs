using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>The Anthropic API as a model source (.NET only).</summary>
public static class AIGatewayAnthropicExtensions
{
    /// <summary>The native-key provider kind the platform applies to this upstream (the key goes in <c>x-api-key</c>,
    /// the provider-side workspace id stays upstream). It keeps no key per credential.</summary>
    public const string ProviderKind = "anthropic";

    /// <summary>Where the API lives; the Messages paths are <c>{origin}/v1/messages</c>.</summary>
    public const string DefaultOrigin = "https://api.anthropic.com";

    private static readonly string[] MessagesOnly = ["anthropic.messages"];

    /// <summary>
    /// The model source: the Anthropic API (<c>https://api.anthropic.com</c>), Messages-native. Models are served
    /// over <c>anthropic.messages</c> and nothing else: the service's OpenAI compatibility endpoint is not meant
    /// for production, so a model that lists an <c>openai.*</c> protocol is refused here, at build (spec §10.3:
    /// no silent translation).
    /// <para>Architecture A: <paramref name="apiKey"/> is the platform's ONE key at the provider, made in the
    /// provider's console. The provider has no API that creates keys, so there is no key per platform credential;
    /// the platform alone enforces models, limits, suspension and revocation.</para>
    /// <para><paramref name="dataPlane"/>: <see cref="AIDataPlane.Passthrough"/> forwards request and answer as
    /// bytes. <paramref name="origin"/> replaces the API's address, for a private endpoint or a stand-in.</para>
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithAnthropic(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "anthropic",
        AIDataPlane dataPlane = AIDataPlane.Full, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        origin = (origin ?? DefaultOrigin).TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{origin}' is not an absolute http(s) URL.", nameof(origin));

        // The catalogue is collected first, with this upstream's own default protocol, and checked before anything is added.
        var catalog = new AIModelCatalogBuilder(name, MessagesOnly);
        models(catalog);
        foreach (var model in catalog.Models)
            if (model.Protocols.FirstOrDefault(p => p != MessagesOnly[0]) is { } other)
                throw new DistributedApplicationException(
                    $"Platform model '{model.PlatformModel}' lists {other}, but upstream '{name}' (Anthropic) serves anthropic.messages only.");

        // An openai-compatible upstream needs a base URL; no model here lists an OpenAI protocol, so it is never called.
        gateway.WithOpenAICompatible(name, origin + "/v1", apiKey, m =>
        {
            foreach (var model in catalog.Models)
                m.Model(model.PlatformModel, model.UpstreamModel, model.Family, [.. model.Geography], model.Attestation, [.. model.Protocols]);
            foreach (var (role, model) in catalog.Defaults) m.Default(role, model);
        }, o =>
        {
            o.AnthropicBaseUrl = origin;
            o.DataPlane = dataPlane;
            // A third party: the caller context of spec §9.5 (project, app, developer) is not sent to it.
            o.CallerContext = false;
        });
        return gateway.WithNativeKeys(name, ProviderKind);
    }
}
