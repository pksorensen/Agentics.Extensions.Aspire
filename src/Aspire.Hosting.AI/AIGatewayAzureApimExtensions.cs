using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>Where the Azure API Management service is, and how the platform signs in to Azure Resource Manager.</summary>
public sealed class AIAzureApimOptions
{
    /// <summary>The Azure subscription (a GUID) that holds the API Management service.</summary>
    public string? SubscriptionId { get; set; }
    public string? ResourceGroup { get; set; }
    /// <summary>The name of the API Management service.</summary>
    public string? Service { get; set; }

    /// <summary><c>client-secret</c> (default: the ARM credential is the secret of <see cref="ClientId"/> in
    /// <see cref="TenantId"/>), <c>managed-identity</c> (the hosting service's identity; the ARM credential is not
    /// used) or <c>token</c> (the ARM credential is a bearer token, for an emulator of Resource Manager).</summary>
    public string Auth { get; set; } = "client-secret";
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }

    /// <summary>The ids of the two inference APIs in the service. Default <c>aip-openai</c> and <c>aip-anthropic</c>.</summary>
    public List<string> Apis { get; } = [];

    /// <summary>The Log Analytics workspace (its id, a GUID) that the service's gateway and LLM logs go to. With it,
    /// usage per key is read from the logs; without it the platform reports no usage for this upstream.</summary>
    public string? LogAnalyticsWorkspace { get; set; }

    /// <summary><see cref="AINativeKeys.Caller"/> when API Management is the platform's public origin and inference
    /// never passes the platform (the platform key is the subscription key); <see cref="AINativeKeys.Mirrored"/>
    /// when the platform stands in front and swaps in a subscription key of its own.</summary>
    public AINativeKeys Keys { get; set; } = AINativeKeys.Mirrored;

    /// <summary>Resource Manager's address. Leave unset for Azure; set for another cloud or an emulator.</summary>
    public string? ResourceManagerUrl { get; set; }
}

/// <summary>
/// Azure API Management in front of model deployments in Azure AI Foundry, as an upstream with keys of its own:
/// one API Management product per registration and one subscription per credential, written through Azure Resource
/// Manager by the <c>azure-apim</c> provider. The policies the service needs are in
/// <c>samples/ai-platform/apim/policies</c>; the design is in <c>docs/specs/ai-platform-foundry-apim.md</c>.
/// </summary>
public static class AIGatewayAzureApimExtensions
{
    public const string NativeKind = "azure-apim";

    /// <summary>
    /// <paramref name="gatewayUrl"/> is the service's gateway address, e.g. <c>https://apim-tangkraft.azure-api.net</c>:
    /// the OpenAI surface is read at <c>{gatewayUrl}/openai/v1</c> and the Anthropic one at <c>{gatewayUrl}/anthropic</c>.
    /// <paramref name="platformKey"/> is a subscription key for calls the platform makes for itself, never a caller's.
    /// <paramref name="armCredential"/> is what <see cref="AIAzureApimOptions.Auth"/> says: a client secret or a token;
    /// null with <c>managed-identity</c>.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithAzureApiManagement(this IResourceBuilder<AIGatewayResource> gateway,
        string name, string gatewayUrl, IResourceBuilder<ParameterResource> platformKey, IResourceBuilder<ParameterResource>? armCredential,
        Action<AIAzureApimOptions> configure, Action<AIModelCatalogBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new AIAzureApimOptions();
        configure(options);
        string Required(string? value, string what) =>
            string.IsNullOrWhiteSpace(value) ? throw new DistributedApplicationException($"Upstream '{name}' (Azure API Management) needs {what}.") : value;

        var settings = new Dictionary<string, string>
        {
            ["subscriptionId"] = Required(options.SubscriptionId, nameof(options.SubscriptionId)),
            ["resourceGroup"] = Required(options.ResourceGroup, nameof(options.ResourceGroup)),
            ["service"] = Required(options.Service, nameof(options.Service)),
            ["auth"] = options.Auth,
        };
        switch (options.Auth)
        {
            case "client-secret":
                settings["tenantId"] = Required(options.TenantId, nameof(options.TenantId));
                settings["clientId"] = Required(options.ClientId, nameof(options.ClientId));
                if (armCredential is null) throw new DistributedApplicationException($"Upstream '{name}': auth client-secret needs the client secret as armCredential.");
                break;
            case "managed-identity":
                if (options.ClientId is { Length: > 0 }) settings["clientId"] = options.ClientId;
                break;
            case "token":
                if (armCredential is null) throw new DistributedApplicationException($"Upstream '{name}': auth token needs the token as armCredential.");
                break;
            default:
                throw new DistributedApplicationException($"Upstream '{name}': auth '{options.Auth}' is not one of client-secret, managed-identity, token.");
        }
        if (options.Apis.Count > 0) settings["apis"] = string.Join(',', options.Apis);
        if (options.LogAnalyticsWorkspace is { Length: > 0 }) settings["logAnalyticsWorkspace"] = options.LogAnalyticsWorkspace;

        var root = gatewayUrl.TrimEnd('/');
        return gateway
            .WithOpenAICompatible(name, root + "/openai/v1", platformKey, models, o =>
            {
                o.AnthropicBaseUrl = root + "/anthropic";
                o.DataPlane = AIDataPlane.Passthrough;
            })
            .WithNativeKeys(name, NativeKind, armCredential, options.ResourceManagerUrl, options.Keys, settings);
    }
}
