using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Foundry;
using Aspire.Hosting.Pipelines;
using Azure.Core;
using Azure.Provisioning;
using Azure.Provisioning.ApiManagement;
using Azure.Provisioning.Expressions;
using Azure.Provisioning.Primitives;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>What <see cref="AIGatewayAzurePublishExtensions.PublishAsAzureApiManagement"/> deploys.</summary>
public sealed class AIAzurePublishOptions
{
    /// <summary>API Management requires a publisher address. Use one you own, or a reserved <c>.test</c> one.</summary>
    public string? PublisherEmail { get; set; }

    /// <summary>Default: the emulator's <see cref="AIGatewayEmulatorOptions.Operator"/>.</summary>
    public string? PublisherName { get; set; }

    /// <summary>Default Basic v2: the smallest tier with <c>llm-token-limit</c> and backends with circuit breakers
    /// (Consumption has neither), deployed in minutes rather than the classic tiers' 30–40.</summary>
    public AzureApiManagementSku Sku { get; set; } = AzureApiManagementSku.BasicV2;

    public int Capacity { get; set; } = 1;

    /// <summary>Gateway diagnostics to a new Application Insights component. Default on.</summary>
    public bool ApplicationInsights { get; set; } = true;

    /// <summary>Tags written on every Azure resource of the app model that takes tags (not only these).</summary>
    public IDictionary<string, string> Tags { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    internal List<(string Name, FoundryModel Model, string SkuName, int Capacity)> Deployments { get; } = [];
    internal Action<AIModelCatalogBuilder>? ModelCatalog { get; private set; }
    internal Action<AIAzurePublishResources>? Customize { get; private set; }

    /// <summary>A model deployment in the Foundry account. <paramref name="name"/> is the deployment name, which is
    /// what the platform's models route to. <paramref name="capacity"/> is in thousands of tokens per minute.</summary>
    public AIAzurePublishOptions Deployment(string name, FoundryModel model, string skuName = "DataZoneStandard", int capacity = 50)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(skuName);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        Deployments.Add((name, model, skuName, capacity));
        return this;
    }

    /// <summary>The platform's catalogue: platform models routed to the deployments above by deployment name.</summary>
    public AIAzurePublishOptions Models(Action<AIModelCatalogBuilder> models)
    {
        ModelCatalog = models ?? throw new ArgumentNullException(nameof(models));
        return this;
    }

    /// <summary>Changes the generated resources further (another policy, a custom domain, a VNet, …).</summary>
    public AIAzurePublishOptions Configure(Action<AIAzurePublishResources> customize)
    {
        Customize = customize ?? throw new ArgumentNullException(nameof(customize));
        return this;
    }
}

/// <summary>The resources <see cref="AIGatewayAzurePublishExtensions.PublishAsAzureApiManagement"/> added.</summary>
public sealed class AIAzurePublishResources
{
    public required IResourceBuilder<AzureApiManagementResource> ApiManagement { get; init; }
    public required IResourceBuilder<ContainerResource> ControlPlane { get; init; }
    public required IReadOnlyList<IResourceBuilder<FoundryDeploymentResource>> Deployments { get; init; }
    public required IResourceBuilder<AzureApiManagementApiResource> InferenceApi { get; init; }
    public required IResourceBuilder<AzureApiManagementApiResource> PlatformApi { get; init; }
}

/// <summary>
/// The publish-mode counterpart of <c>RunAsEmulator</c>: the same platform, deployed to Azure with Azure API
/// Management as its public origin (topology C of <c>docs/specs/ai-platform-foundry-apim.md</c>).
/// </summary>
public static class AIGatewayAzurePublishExtensions
{
    /// <summary>The upstream id the published platform's models route to.</summary>
    public const string UpstreamId = "foundry-apim";
    /// <summary>The inference API. The emulator's azure-apim provider puts every product on it (setting <c>apis</c>).</summary>
    public const string InferenceApiName = "aip-openai";
    public const string PlatformApiName = "aip-platform";
    /// <summary>The fragment every product policy the provider writes includes.</summary>
    public const string RegistrationGateFragment = "aip-registration-gate";
    /// <summary>The fragment that judges request members and makes the body edits (fragment-aip-request-fields.xml).</summary>
    public const string RequestFieldsFragment = "aip-request-fields";
    public const string FoundryBackendName = "aip-foundry";

    // API Management Service Contributor: the control plane writes products, product policies and subscriptions.
    private const string ApimContributorRoleId = "312a565d-c81f-4fd8-895a-4e21e48d571c";
    // The first api-version that knows subscriptionKeyParameterNames.bearer; Aspire writes the API with an older one.
    private const string BearerApiVersion = "2025-09-01-preview";
    private const string ClientIdToken = "__AIP_APIM_IDENTITY_CLIENT_ID__";
    // AddApi refuses an empty path; the platform API gets one here and loses it in ConfigureInfrastructure.
    private const string PlatformPathPlaceholder = "aip-platform-root";

    /// <summary>
    /// In publish mode (<c>aspire publish</c> / <c>aspire deploy</c>) the platform is deployed to Azure instead of
    /// run locally:
    /// <list type="bullet">
    /// <item>a Microsoft Foundry account with the <see cref="AIAzurePublishOptions.Deployment"/>s;</item>
    /// <item>Azure API Management as the platform origin: API <c>aip-openai</c> on <c>/openai</c> → Foundry with the
    /// gateway's managed identity, API <c>aip-platform</c> on the empty path → the control plane, the global policy,
    /// the <c>aip-registration-gate</c> fragment, and bearer subscription keys on <c>aip-openai</c>;</item>
    /// <item>the control plane (the emulator) on Azure Container Apps with a volume for its state, signing in to
    /// Resource Manager with its managed identity, which gets API Management Service Contributor on the service, so
    /// it mints a product per registration and a subscription per key at runtime (<c>azure-apim</c>, keys
    /// <c>caller</c>).</item>
    /// </list>
    /// In run mode this does nothing: <c>RunAsEmulator</c> and its model sources stay as they are.
    /// </summary>
    /// <remarks>Named after Aspire's <c>PublishAs*</c> verbs (<c>PublishAsAzureContainerApp</c>,
    /// <c>PublishAsConnectionString</c>): they change what a resource becomes when published and leave run mode alone,
    /// which is what this does to the platform. The service it names is the one that becomes the origin.</remarks>
    public static IResourceBuilder<AIGatewayResource> PublishAsAzureApiManagement(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AIAzurePublishOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(configure);
        var app = gateway.ApplicationBuilder;
        if (!app.ExecutionContext.IsPublishMode) return gateway;

        var emulator = gateway.Resource.Options
            ?? throw new InvalidOperationException($"Call RunAsEmulator on '{gateway.Resource.Name}' before PublishAsAzureApiManagement: the published platform is the same emulator.");
        if (gateway.Resource.SignIn is not null)
            throw new InvalidOperationException("PublishAsAzureApiManagement does not deploy brokered sign-in (WithSignIn): its tenant emulator runs locally only. Remove WithSignIn for publish.");
        var options = new AIAzurePublishOptions();
        configure(options);
        if (string.IsNullOrWhiteSpace(options.PublisherEmail))
            throw new InvalidOperationException("PublishAsAzureApiManagement needs PublisherEmail (API Management requires one).");
        if (options.Deployments.Count == 0)
            throw new InvalidOperationException("PublishAsAzureApiManagement needs at least one Deployment(...).");
        if (options.ModelCatalog is null)
            throw new InvalidOperationException("PublishAsAzureApiManagement needs Models(...): the platform models and the deployments they route to.");

        var catalog = new AIModelCatalogBuilder(UpstreamId);
        options.ModelCatalog(catalog);
        if (catalog.Models.Count == 0) throw new InvalidOperationException("Models(...) declared no model.");
        foreach (var model in catalog.Models)
            if (!options.Deployments.Any(d => d.Name == model.UpstreamModel))
                throw new InvalidOperationException($"Platform model '{model.PlatformModel}' routes to deployment '{model.UpstreamModel}', which is not one of the Deployment(...)s.");

        var name = gateway.Resource.Name;
        if (!app.Resources.OfType<IComputeEnvironmentResource>().Any())
            app.AddAzureContainerAppEnvironment($"{name}-aca");

        // ---- Foundry ----
        // Aspire adds an Agents capability host to every Foundry account (a preview resource with its own hosting
        // environment). The platform only calls the OpenAI surface, so the account goes without it.
        var foundry = app.AddFoundry($"{name}-foundry")
            .ConfigureInfrastructure(infra =>
            {
                foreach (var host in infra.GetProvisionableResources().Where(r => r.GetType().Name.Contains("CapabilityHost", StringComparison.Ordinal)).ToList())
                    infra.Remove(host);
            });
        var deployments = options.Deployments.Select(d => foundry
            .AddDeployment($"{name}-{d.Name.Replace('.', '-')}", d.Model)
            .WithProperties(r =>
            {
                r.DeploymentName = d.Name;
                r.SkuName = d.SkuName;
                r.SkuCapacity = d.Capacity;
            })).ToList();

        // ---- API Management ----
        var apim = app.AddAzureApiManagement($"{name}-apim", new AzureApiManagementOptions
        {
            PublisherEmail = options.PublisherEmail!,
            PublisherName = options.PublisherName ?? emulator.Operator,
            Sku = options.Sku,
            Capacity = options.Capacity,
        });
        apim.WithPolicy(Policy("global.policy.xml"));
        apim.AddPolicyFragment($"{name}-registration-gate", FragmentBody(Policy("fragment-aip-registration-gate.xml")),
            "ai-platform/1 data plane checks; included by every registration's product policy.", RegistrationGateFragment);
        apim.AddPolicyFragment($"{name}-request-fields", FragmentBody(Policy("fragment-aip-request-fields.xml")),
            "ai-platform/1 request member rules and body edits; included by every registration's product policy after the gate.", RequestFieldsFragment);

        // One backend for every deployment: the v1 surface takes the deployment in the body ("model"), and the gate
        // has rewritten it to the deployment name by the time the request is forwarded. AddFoundryBackend gives the
        // gateway's identity Cognitive Services User on the account and a 429 circuit breaker; its URL (one
        // deployment, the classic path) is replaced in ConfigureInfrastructure below.
        var foundryBackend = apim.AddFoundryBackend($"{name}-foundry-backend", deployments[0], FoundryBackendName);
        var inference = apim.AddApi($"{name}-openai-api", "openai", "ai-platform/1 OpenAI surface", subscriptionRequired: true, apiName: InferenceApiName)
            .WithBackend(foundryBackend)
            .WithPolicy(InferencePolicy());

        // ---- the control plane on Azure Container Apps ----
        var controlPlane = ControlPlane(app, $"{name}-platform", emulator)
            .WithHttpEndpoint(targetPort: 8080, name: AIGatewayResource.HttpEndpointName)
            .WithExternalHttpEndpoints()
            .WithVolume($"{name}-platform-data", "/data")
            .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
            .WithEnvironment(AIGatewayHostingExtensions.EnvConfig, ConfigExpression(gateway.Resource, emulator, catalog, apim.Resource))
            .WithAnnotation(new RoleAssignmentAnnotation(apim.Resource,
                new HashSet<RoleDefinition> { new(ApimContributorRoleId, "API Management Service Contributor") }))
            // One replica: the state is files on the volume, written by one process.
            .PublishAsAzureContainerApp((_, containerApp) =>
            {
                containerApp.Template.Scale.MinReplicas = 1;
                containerApp.Template.Scale.MaxReplicas = 1;
            });

        var platformResourceName = $"{name}-platform-api";
        var platformBackend = Infrastructure.NormalizeBicepIdentifier(platformResourceName) + "Backend";
        var platform = apim.AddApi(platformResourceName, controlPlane, PlatformPathPlaceholder, "ai-platform/1 control plane",
                subscriptionRequired: false, apiName: PlatformApiName)
            .WithPolicy(PlatformPolicy(platformBackend));

        if (options.ApplicationInsights)
            apim.WithApplicationInsights(app.AddAzureApplicationInsights($"{name}-insights"), new AzureApiManagementDiagnosticOptions());

        // The account's OpenAI host: the v1 surface (/openai/v1/...) is documented on {resource}.openai.azure.com,
        // and Aspire gives the account a custom subdomain equal to its name. The account's "endpoint" output is the
        // cognitiveservices.azure.com host, where only the classic /openai/deployments paths are documented.
        var foundryOpenAi = ReferenceExpression.Create($"https://{deployments[0].Resource.Parent.NameOutputReference}.openai.azure.com/openai");
        apim.ConfigureInfrastructure(infra => PatchApiManagement(infra, apim.Resource, inference.Resource, platform.Resource,
            foundryBackend.Resource, foundryOpenAi));

        if (options.Tags.Count > 0)
        {
            var tags = new Dictionary<string, string>(options.Tags, StringComparer.Ordinal);
            app.Services.Configure<AzureProvisioningOptions>(o => o.ProvisioningBuildOptions.InfrastructureResolvers.Add(new TagResolver(tags)));
        }

        AddBearerStep(app, apim.Resource, name);

        options.Customize?.Invoke(new AIAzurePublishResources
        {
            ApiManagement = apim,
            ControlPlane = controlPlane,
            Deployments = deployments,
            InferenceApi = inference,
            PlatformApi = platform,
        });
        return gateway;
    }

    private static IResourceBuilder<ContainerResource> ControlPlane(IDistributedApplicationBuilder app, string name, AIGatewayEmulatorOptions emulator)
    {
        // From the same checkout the AppHost runs the emulator from, when it does; otherwise the released image.
        if (KitRoot(app, emulator) is { } root)
            return app.AddDockerfile(name, root, AIGatewayHostingExtensions.DefaultDockerfile);
        return app.AddContainer(name, emulator.Image ?? AIGatewayHostingExtensions.DefaultImage, emulator.Tag ?? AIGatewayResource.PackageVersion);
    }

    private static string? KitRoot(IDistributedApplicationBuilder app, AIGatewayEmulatorOptions emulator)
    {
        string Full(string p) => Path.GetFullPath(Path.IsPathRooted(p) ? p : Path.Combine(app.AppHostDirectory, p));
        string? candidate = emulator.DockerfileContext is { Length: > 0 } context ? Full(context)
            : emulator.SourceProject is { Length: > 0 } project ? Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Full(project))))
            : null;
        return candidate is not null && File.Exists(Path.Combine(candidate, AIGatewayHostingExtensions.DefaultDockerfile)) ? candidate : null;
    }

    // ---- the control plane's configuration ----

    private const string GatewayUrlToken = "__AIP_APIM_GATEWAY_URL__";
    private const string ServiceToken = "__AIP_APIM_SERVICE__";
    private const string SubscriptionToken = "__AIP_APIM_SUBSCRIPTION__";
    private const string ResourceGroupToken = "__AIP_APIM_RESOURCE_GROUP__";

    /// <summary>The emulator config, with the service's address and coordinates as deployment outputs. The demo
    /// sign-in stays on (the conformance probe signs in with it) but only for the configured users, by default the
    /// one non-admin fictional test user; no client other than the CLI is registered.</summary>
    internal static ReferenceExpression ConfigExpression(AIGatewayResource gateway, AIGatewayEmulatorOptions emulator,
        AIModelCatalogBuilder catalog, AzureApiManagementResource apim)
    {
        var settings = new Dictionary<string, string>
        {
            ["subscriptionId"] = SubscriptionToken,
            ["resourceGroup"] = ResourceGroupToken,
            ["service"] = ServiceToken,
            ["auth"] = "managed-identity", // client id: AZURE_CLIENT_ID, set by Container Apps for the app's identity
            ["apis"] = InferenceApiName,
        };
        var config = new AIPlatformEmulatorConfig
        {
            PublicUrl = GatewayUrlToken,
            DataDir = "/data",
            Platform = new AIPlatformInfo(emulator.Name, emulator.Operator, "twin", null),
            SelfServiceProjects = emulator.SelfServiceProjects,
            DefaultTier = emulator.DefaultTier,
            DemoApproval = emulator.DemoApproval,
            // Users the AppHost declared (WithUser), else only the non-admin test user of the examples: the demo
            // device page lets anyone holding the URL act as a listed user, so a public deployment lists no admin
            // unless asked to.
            Users = gateway.Users.Count > 0 ? gateway.Users.ToList() : AIGatewayHostingExtensions.DefaultUsers.Where(u => !u.Admin).ToList(),
            Clients = [AIPlatformClient.Cli],
            AgentSetup = AIPlatformAgentSetup.From(emulator),
            Tiers = new Dictionary<string, AIPlatformTier>(gateway.Tiers),
            Upstreams =
            [
                new AIPlatformUpstream(UpstreamId, AIUpstreamKinds.OpenAICompatible, GatewayUrlToken + "/openai/v1", "", "")
                {
                    DataPlane = AIDataPlaneModes.Passthrough,
                    Native = new AIPlatformNativeKeys(AIGatewayAzureApimExtensions.NativeKind, AINativeKeyModes.Caller, null, null, settings),
                },
            ],
            Models = catalog.Models.Select(m => new AIPlatformModel(m.PlatformModel, m.Family, ["chat"], m.Protocols,
                m.Geography, m.Attestation, m.Upstream, m.UpstreamModel)).ToList(),
            TierDefaults = new Dictionary<string, string>(catalog.Defaults),
            ProjectPolicy = new AIPlatformProjectPolicy { DataBoundary = emulator.DataBoundary.Length == 0 ? ["EU"] : emulator.DataBoundary },
            SeedProjects = gateway.SeedProjects.ToList(),
        };
        var json = JsonSerializer.Serialize(config, AIPlatformEmulatorConfig.JsonOptions);
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            [GatewayUrlToken] = apim.GatewayUrl,
            [ServiceToken] = apim.NameOutputReference,
            [SubscriptionToken] = new BicepOutputReference("subscriptionId", apim),
            [ResourceGroupToken] = new BicepOutputReference("resourceGroup", apim),
        };
        var builder = new ReferenceExpressionBuilder();
        var at = 0;
        while (at < json.Length)
        {
            var next = values.Keys.Select(t => (Token: t, Index: json.IndexOf(t, at, StringComparison.Ordinal)))
                .Where(x => x.Index >= 0).OrderBy(x => x.Index).FirstOrDefault();
            if (next.Token is null) { builder.AppendLiteral(Escape(json[at..])); break; }
            builder.AppendLiteral(Escape(json[at..next.Index]));
            builder.AppendValueProvider(values[next.Token]);
            at = next.Index + next.Token.Length;
        }
        return builder.Build();

        // AppendLiteral treats an existing "{{" or "}}" as already escaped and so eats a brace of JSON such as
        // {"a":{}}; doubling every brace first keeps them all (as Splice in the base kit does).
        static string Escape(string literal) => literal.Replace("{", "{{").Replace("}", "}}");
    }

    // ---- policies ----

    internal static string Policy(string file)
    {
        using var stream = typeof(AIGatewayAzurePublishExtensions).Assembly.GetManifestResourceStream("aip-apim/" + file)
            ?? throw new InvalidOperationException($"Policy '{file}' is not embedded.");
        using var reader = new StreamReader(stream);
        return WithoutLeadingComment(reader.ReadToEnd());
    }

    /// <summary>The files open with a comment explaining them to a reader of the repository; the copy sent to
    /// API Management starts at the root element.</summary>
    internal static string WithoutLeadingComment(string document)
    {
        var text = document.TrimStart();
        while (text.StartsWith("<!--", StringComparison.Ordinal))
        {
            var end = text.IndexOf("-->", StringComparison.Ordinal);
            if (end < 0) break;
            text = text[(end + 3)..].TrimStart();
        }
        return text;
    }

    /// <summary>The fragment file is a <c>&lt;fragment&gt;</c> document; AddPolicyFragment wants what is inside it.</summary>
    internal static string FragmentBody(string fragmentDocument)
    {
        var root = XDocument.Parse(fragmentDocument, LoadOptions.PreserveWhitespace).Root
            ?? throw new InvalidOperationException("The fragment has no root element.");
        if (root.Name.LocalName != "fragment") throw new InvalidOperationException($"The fragment's root is <{root.Name.LocalName}>, not <fragment>.");
        return string.Concat(root.Nodes().Select(n => n.ToString(SaveOptions.DisableFormatting))).Trim();
    }

    /// <summary>The inference policy as written, plus what the file leaves to the deployment: the client id of the
    /// gateway's user-assigned identity (spliced in as a Bicep value) and the backend.</summary>
    internal static string InferencePolicy()
    {
        const string identity = "<authentication-managed-identity resource=\"https://cognitiveservices.azure.com\" />";
        var policy = Policy("api-inference.policy.xml");
        if (!policy.Contains(identity, StringComparison.Ordinal))
            throw new InvalidOperationException("api-inference.policy.xml no longer has the authentication-managed-identity line this verb completes.");
        return policy.Replace(identity,
            $"<authentication-managed-identity resource=\"https://cognitiveservices.azure.com\" client-id=\"{ClientIdToken}\" />\n" +
            $"        <set-backend-service backend-id=\"{FoundryBackendName}\" />", StringComparison.Ordinal);
    }

    /// <summary>The platform policy as written, plus the backend Aspire made for the control plane.</summary>
    internal static string PlatformPolicy(string backendId)
    {
        var policy = Policy("api-platform.policy.xml");
        var end = policy.IndexOf("</inbound>", StringComparison.Ordinal);
        if (end < 0) throw new InvalidOperationException("api-platform.policy.xml has no </inbound>.");
        return policy[..end] + $"    <set-backend-service backend-id=\"{backendId}\" />\n    " + policy[end..];
    }

    private static void PatchApiManagement(AzureResourceInfrastructure infra, AzureApiManagementResource apim,
        AzureApiManagementApiResource inference, AzureApiManagementApiResource platform,
        AzureApiManagementBackendResource foundryBackend, ReferenceExpression foundryOpenAi)
    {
        var resources = infra.GetProvisionableResources().ToList();
        ApiManagementApi Api(AzureApiManagementApiResource api) => resources.OfType<ApiManagementApi>()
            .Single(a => a.BicepIdentifier == Infrastructure.NormalizeBicepIdentifier(api.Name));

        // The platform owns the origin's root: /.well-known/ai-platform, /api/v1, sign-in, /mcp. API Management
        // picks the longest matching path, so /openai still goes to the inference API.
        Api(platform).Path = "";

        // The inference policy names the gateway's user-assigned identity.
        var inferenceApi = Api(inference);
        var policy = resources.OfType<ApiPolicy>().Single(p => ReferenceEquals(p.Parent, inferenceApi));
        var document = InferencePolicy();
        var split = document.IndexOf(ClientIdToken, StringComparison.Ordinal);
        var clientId = apim.Identity.ClientId.AsProvisioningParameter(infra);
        var before = document[..split];
        var after = document[(split + ClientIdToken.Length)..];
        policy.Value = BicepFunction.Interpolate($"{before}{clientId}{after}");

        // The account's OpenAI root: {endpoint}openai, so /openai/v1/... reaches the v1 surface.
        var backend = resources.OfType<ApiManagementBackend>()
            .Single(b => b.BicepIdentifier == Infrastructure.NormalizeBicepIdentifier(foundryBackend.Name));
        var url = foundryOpenAi.AsProvisioningParameter(infra, "aipFoundryOpenAIUrl");
        backend.Uri = new BicepValue<Uri>(new IdentifierExpression(url.BicepIdentifier));

        // The files are well-formed XML with escaped policy expressions (&quot; inside attributes), which is format
        // "xml". Aspire writes "rawxml", which takes the text as it stands and would leave the entities in the C#.
        foreach (var p in resources.OfType<ApiPolicy>()) p.Format = PolicyContentFormat.Xml;
        foreach (var p in resources.OfType<ApiManagementPolicy>()) p.Format = PolicyContentFormat.Xml;
        foreach (var f in resources.OfType<PolicyFragmentContract>()) f.Format = PolicyFragmentContentFormat.Xml;

        // Where the control plane finds the service in Resource Manager.
        infra.Add(new ProvisioningOutput("subscriptionId", typeof(string))
        {
            Value = new BicepValue<object>(new MemberExpression(new FunctionCallExpression(new IdentifierExpression("subscription")), "subscriptionId")),
        });
        infra.Add(new ProvisioningOutput("resourceGroup", typeof(string))
        {
            Value = new BicepValue<object>(new MemberExpression(new FunctionCallExpression(new IdentifierExpression("resourceGroup")), "name")),
        });
    }

    // ---- bearer keys ----

    /// <summary>
    /// OpenAI SDKs send the key as <c>Authorization: Bearer</c>. API Management reads a subscription key from there
    /// only with <c>subscriptionKeyParameterNames.bearer = enabled</c>, which Aspire's API Management version and the
    /// published Bicep types do not know. So after the service is provisioned, a deploy step reads the API back with
    /// a newer api-version and sets it when it is missing. It runs on every deploy, since a redeploy of the API may
    /// reset it.
    /// </summary>
    private static void AddBearerStep(IDistributedApplicationBuilder app, AzureApiManagementResource apim, string name)
    {
        app.Pipeline.AddStep($"{name}-apim-bearer-keys", async context =>
        {
            var ct = context.CancellationToken;
            var log = context.Logger;
            var id = await apim.Id.GetValueAsync(ct).ConfigureAwait(false);
            var url = $"https://management.azure.com{id}/apis/{InferenceApiName}?api-version={BearerApiVersion}";
            var provider = context.Services.GetService<ITokenCredentialProvider>();
            if (provider is null || string.IsNullOrEmpty(id))
            {
                log.LogWarning("Could not set bearer subscription keys on {Api}: no Azure credential or no service id. Set it by hand: " +
                    "az rest -m patch -u '{Url}' --headers If-Match='*' -b '{{\"properties\":{{\"subscriptionKeyParameterNames\":{{\"bearer\":\"enabled\"}}}}}}'",
                    InferenceApiName, url);
                return;
            }
            try
            {
                var token = await provider.TokenCredential.GetTokenAsync(new TokenRequestContext(["https://management.azure.com/.default"]), ct).ConfigureAwait(false);
                using var http = new HttpClient();
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

                async Task<JsonObject?> ReadNames()
                {
                    using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
                    var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GET {InferenceApiName} answered {(int)response.StatusCode}: {text}");
                    return JsonNode.Parse(text)?["properties"]?["subscriptionKeyParameterNames"] as JsonObject;
                }

                var names = await ReadNames().ConfigureAwait(false);
                if ((string?)names?["bearer"] == "enabled")
                {
                    log.LogInformation("Bearer subscription keys are enabled on {Api}.", InferenceApiName);
                    return;
                }
                var patched = new JsonObject
                {
                    ["header"] = (string?)names?["header"] ?? "Ocp-Apim-Subscription-Key",
                    ["query"] = (string?)names?["query"] ?? "subscription-key",
                    ["bearer"] = "enabled",
                };
                using var request = new HttpRequestMessage(HttpMethod.Patch, url)
                {
                    Content = new StringContent(new JsonObject { ["properties"] = new JsonObject { ["subscriptionKeyParameterNames"] = patched } }.ToJsonString(),
                        Encoding.UTF8, "application/json"),
                };
                request.Headers.TryAddWithoutValidation("If-Match", "*");
                using (var response = await http.SendAsync(request, ct).ConfigureAwait(false))
                {
                    if (!response.IsSuccessStatusCode)
                        throw new InvalidOperationException($"PATCH {InferenceApiName} answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false)}");
                }
                names = await ReadNames().ConfigureAwait(false);
                if ((string?)names?["bearer"] == "enabled") log.LogInformation("Enabled bearer subscription keys on {Api}.", InferenceApiName);
                else log.LogWarning("Set bearer subscription keys on {Api}, but it reads back as '{Value}'. OpenAI SDK clients will get 401.", InferenceApiName, (string?)names?["bearer"]);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Everything else is deployed by now; a missing bearer setting costs OpenAI SDK clients a 401, not
                // the deployment. Say how to set it by hand.
                log.LogWarning(e, "Could not set bearer subscription keys on {Api}. OpenAI SDK clients will get 401 until it is set: " +
                    "az rest -m patch -u '{Url}' --headers If-Match='*' -b '{{\"properties\":{{\"subscriptionKeyParameterNames\":{{\"header\":\"Ocp-Apim-Subscription-Key\",\"query\":\"subscription-key\",\"bearer\":\"enabled\"}}}}}}'",
                    InferenceApiName, url);
            }
        }, dependsOn: $"provision-{apim.Name}", requiredBy: WellKnownPipelineSteps.Deploy);
    }

    /// <summary>Puts the given tags on every resource in every generated Bicep module that has tags.</summary>
    private sealed class TagResolver(IReadOnlyDictionary<string, string> tags) : InfrastructureResolver
    {
        public override IEnumerable<Provisionable> ResolveResources(IEnumerable<Provisionable> resources, ProvisioningBuildOptions options)
        {
            foreach (var resource in resources)
            {
                // The Container Apps environment module tags its resources from a "tags" parameter with an empty
                // default; nothing passes it, so the default is where these go.
                if (resource is ProvisioningParameter { BicepIdentifier: "tags" } parameter)
                {
                    parameter.Value = new BicepValue<object>(new ObjectExpression(
                        tags.Select(t => new PropertyExpression(t.Key, new StringLiteralExpression(t.Value))).ToArray()));
                }
                // Not the resource group: the deployment only ever targets one that exists, and is not its owner.
                if (resource is ProvisionableResource { IsExistingResource: false } r && r.GetType().Name != "ResourceGroup"
                    && r.GetType().GetProperty("Tags", BindingFlags.Public | BindingFlags.Instance)?.GetValue(r) is BicepDictionary<string> existing
                    // Aspire sets some resources' tags to a parameter (the Container Apps environment's "tags"):
                    // an expression that cannot take keys. Those keep what the parameter gives them.
                    && ((IBicepValue)existing).Kind != BicepValueKind.Expression)
                {
                    foreach (var (key, value) in tags) existing[key] = value;
                }
                yield return resource;
            }
        }
    }
}
