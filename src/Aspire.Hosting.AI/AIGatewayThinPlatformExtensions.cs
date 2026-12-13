using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>What <c>WithOpenAICompatible(…, configure)</c> lets an AppHost say about one upstream beyond its address.</summary>
public sealed class AIUpstreamOptions
{
    /// <summary>Where the service speaks the Anthropic Messages API (the part before <c>/v1/messages</c>), if it does.</summary>
    public string? AnthropicBaseUrl { get; set; }

    /// <summary><see cref="AIDataPlane.Full"/> (default) or <see cref="AIDataPlane.Passthrough"/>.</summary>
    public AIDataPlane DataPlane { get; set; } = AIDataPlane.Full;

    /// <summary>The upstream's own key API; see <see cref="AIGatewayThinPlatformExtensions.WithNativeKeys"/>.</summary>
    public AIUpstreamNativeKeys? Native { get; set; }

    /// <summary>Prefixes of response headers by which the upstream identifies itself (e.g. <c>x-gateway-</c>).</summary>
    public List<string> UpstreamOnlyHeaders { get; } = [];

    /// <summary>Send the caller-context headers of spec §9.5 (project, app, stage, developer, the registration's
    /// context) to this upstream. Off by default for an OpenAI-compatible service; turn it on for a gateway the
    /// organisation runs itself.</summary>
    public bool? CallerContext { get; set; }
}

/// <summary>How much of a request the platform handles itself, per upstream.</summary>
public enum AIDataPlane
{
    /// <summary>Parse, enforce, translate model names both ways, read usage from the answer.</summary>
    Full,
    /// <summary>Judge the credential, the registration, the model and the limits; then forward the bytes, replacing
    /// only the credential and the model name. The answer is not read.</summary>
    Passthrough,
}

/// <summary>Which key an upstream with keys of its own sees for a platform credential.</summary>
public enum AINativeKeys
{
    /// <summary>A second key the platform keeps at the upstream and swaps in (<see cref="AINativeKeyModes.Mirrored"/>).</summary>
    Mirrored,
    /// <summary>The caller's own key value, registered at the upstream; no credential header is rewritten
    /// (<see cref="AINativeKeyModes.Caller"/>). Not what spec §9.2 says.</summary>
    Caller,
}

/// <summary>
/// The platform as a thin proxy in front of what an organisation already runs: a data-plane mode per upstream and
/// the upstream's own keys. Everything lands in <see cref="AIGatewayResource.Catalog"/>, so another implementation
/// reads the same declaration. A provider package wraps these in a verb of its own, e.g.
/// <c>WithSomeGateway(name, url, masterKey, models)</c> = <c>WithOpenAICompatible</c> + <c>WithNativeKeys(name, "some-gateway", masterKey)</c>.
/// </summary>
public static class AIGatewayThinPlatformExtensions
{
    /// <summary><see cref="AIGatewayHostingExtensions.WithOpenAICompatible(IResourceBuilder{AIGatewayResource}, string, string, IResourceBuilder{ParameterResource}, Action{AIModelCatalogBuilder}, string?)"/>
    /// with options: <c>o => o.DataPlane = AIDataPlane.Passthrough</c>.</summary>
    public static IResourceBuilder<AIGatewayResource> WithOpenAICompatible(this IResourceBuilder<AIGatewayResource> gateway,
        string name, string baseUrl, IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models,
        Action<AIUpstreamOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AIUpstreamOptions();
        configure(options);
        gateway.WithOpenAICompatible(name, baseUrl, apiKey, models, options.AnthropicBaseUrl);
        Update(gateway, name, u => u with
        {
            DataPlane = options.DataPlane == AIDataPlane.Passthrough ? AIDataPlaneModes.Passthrough : AIDataPlaneModes.Full,
            Native = options.Native,
            UpstreamOnlyHeaders = options.UpstreamOnlyHeaders.Count == 0 ? null : options.UpstreamOnlyHeaders.ToList(),
            CallerContext = options.CallerContext,
        });
        return gateway;
    }

    /// <summary>Sets the data-plane mode of an upstream that is already declared.</summary>
    public static IResourceBuilder<AIGatewayResource> WithDataPlane(this IResourceBuilder<AIGatewayResource> gateway, string upstream, AIDataPlane mode)
    {
        Update(gateway, upstream, u => u with { DataPlane = mode == AIDataPlane.Passthrough ? AIDataPlaneModes.Passthrough : AIDataPlaneModes.Full });
        return gateway;
    }

    /// <summary>
    /// Says that an upstream keeps keys of its own and names the key API (<paramref name="kind"/>): the platform then
    /// keeps one native key per credential there, scoped to the grant, and blocks and deletes it with the credential.
    /// <paramref name="adminKey"/> is the secret the key API takes. With <see cref="AINativeKeys.Caller"/> the
    /// caller's own key value is registered at the upstream and no credential header is rewritten.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithNativeKeys(this IResourceBuilder<AIGatewayResource> gateway, string upstream, string kind,
        IResourceBuilder<ParameterResource>? adminKey = null, string? adminUrl = null, AINativeKeys keys = AINativeKeys.Mirrored,
        IReadOnlyDictionary<string, string>? settings = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (adminUrl is not null && !Uri.TryCreate(adminUrl, UriKind.Absolute, out _))
            throw new ArgumentException($"'{adminUrl}' is not an absolute URL.", nameof(adminUrl));
        if (adminKey is { Resource.Secret: false })
            throw new DistributedApplicationException($"The admin key for upstream '{upstream}' must be a secret parameter: AddParameter(\"{adminKey.Resource.Name}\", secret: true).");
        Update(gateway, upstream, u => u with
        {
            Native = new AIUpstreamNativeKeys(kind, keys == AINativeKeys.Caller ? AINativeKeyModes.Caller : AINativeKeyModes.Mirrored, adminUrl?.TrimEnd('/'), adminKey?.Resource.Name, settings) { AdminKey = adminKey?.Resource },
        });
        return gateway;
    }

    /// <summary>
    /// Further upstream keys for an upstream that already has native keys (<see cref="WithNativeKeys"/>): keys the
    /// operator made by hand, which the upstream's provider spreads requests over (a pool). Each must be a secret
    /// parameter; its value reaches the platform in an environment variable of its own and never in the
    /// configuration. Whether the provider uses them is its own setting.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithNativePoolKeys(this IResourceBuilder<AIGatewayResource> gateway, string upstream,
        params IResourceBuilder<ParameterResource>[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        foreach (var key in keys)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (!key.Resource.Secret)
                throw new DistributedApplicationException($"Pool key '{key.Resource.Name}' for upstream '{upstream}' must be a secret parameter: AddParameter(\"{key.Resource.Name}\", secret: true).");
        }
        Update(gateway, upstream, u => u.Native is null
            ? throw new DistributedApplicationException($"Upstream '{upstream}' has no native keys: call WithNativeKeys first.")
            : u with
            {
                Native = u.Native with
                {
                    PoolKeyParameters = keys.Length == 0 ? null : keys.Select(k => k.Resource.Name).ToList(),
                    PoolKeys = keys.Length == 0 ? null : keys.Select(k => k.Resource).ToList(),
                },
            });
        return gateway;
    }

    private static void Update(IResourceBuilder<AIGatewayResource> gateway, string upstream, Func<AIUpstreamDefinition, AIUpstreamDefinition> change)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var upstreams = gateway.Resource.Upstreams;
        var index = upstreams.FindIndex(u => u.Id == upstream);
        if (index < 0)
            throw new DistributedApplicationException($"'{gateway.Resource.Name}' has no upstream '{upstream}'. Declare it first (WithOpenAICompatible, …).");
        var changed = change(upstreams[index]);
        // Both need a network upstream the platform does not have to understand: a body it only forwards, keys the upstream keeps.
        if (changed.Kind != AIUpstreamKinds.OpenAICompatible && (changed.DataPlane != AIDataPlaneModes.Full || changed.Native is not null))
            throw new DistributedApplicationException(
                $"Upstream '{upstream}' is of kind '{changed.Kind}': passthrough and native keys are for {AIUpstreamKinds.OpenAICompatible} upstreams.");
        upstreams[index] = changed;
    }
}
