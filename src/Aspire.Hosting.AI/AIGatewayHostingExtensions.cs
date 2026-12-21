using System.Collections.Immutable;
using System.Text.Json;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Foundry;
using Aspire.Hosting.MicrosoftTenant;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Hosting for an AI platform that speaks ai-platform/1 Draft 1: the platform itself
/// (<see cref="AddAIGateway"/> + <see cref="RunAsEmulator"/>), its model source
/// (<see cref="WithFoundry(IResourceBuilder{AIGatewayResource}, EndpointReference, string, string, Action{AIModelCatalogBuilder})"/>)
/// and the consumer verb <see cref="WithAIPlatform{T}(IResourceBuilder{T}, IResourceBuilder{AIGatewayResource}, string, Action{AIRegistrationBuilder}?)"/>.
/// Slice 1 is run mode only.
/// </summary>
public static class AIGatewayHostingExtensions
{
    internal const string DefaultImage = "ghcr.io/pksorensen/ai-platform-emulator";
    internal const string DefaultDockerfile = "src/AIPlatform.Emulator/Dockerfile";
    internal const string EnvConfig = "AIP_EMULATOR_JSON";

    /// <summary>Adds an AI platform. Call <see cref="RunAsEmulator"/> next.</summary>
    [AspireExport]
    public static IResourceBuilder<AIGatewayResource> AddAIGateway(this IDistributedApplicationBuilder builder, [ResourceName] string name)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var gateway = builder.AddResource(new AIGatewayResource(name))
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "AIGateway",
                State = KnownResourceStates.NotStarted,
                Properties = [],
            })
            .WithIconName("BrainCircuit")
            .ExcludeFromManifest();

        gateway.OnInitializeResource((resource, e, ct) =>
        {
            _ = Task.Run(() => MirrorEmulatorStateAsync(resource, e.Notifications, e.Logger, ct), ct);
            return Task.CompletedTask;
        });
        return gateway;
    }

    /// <summary>
    /// Runs the platform as the local emulator (<c>AIPlatform.Emulator</c>): from source as a .NET
    /// project when <see cref="AIGatewayEmulatorOptions.SourceProject"/> is set, otherwise as a
    /// container (<see cref="AIGatewayEmulatorOptions.DockerfileContext"/> or image + tag) with
    /// <see cref="AIGatewayEmulatorOptions.DataDir"/> bind-mounted at <c>/data</c>.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> RunAsEmulator(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AIGatewayEmulatorOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (gateway.Resource.Emulator is not null)
            throw new InvalidOperationException($"RunAsEmulator was already called on '{gateway.Resource.Name}'.");

        var options = new AIGatewayEmulatorOptions();
        configure?.Invoke(options);
        if (options.PublicUrl is not null) _ = AIPlatformTokenCache.Canonicalize(options.PublicUrl); // fail fast on a bad URL
        gateway.Resource.Options = options;

        var app = gateway.ApplicationBuilder;
        var name = gateway.Resource.Name;
        var dataDir = Path.GetFullPath(options.DataDir is { } d
            ? (Path.IsPathRooted(d) ? d : Path.Combine(app.AppHostDirectory, d))
            : Path.Combine(app.AppHostDirectory, ".local", "ai-platform", name));
        if (app.ExecutionContext.IsRunMode) Directory.CreateDirectory(dataDir);

        IResourceBuilder<IResourceWithEndpoints> runner;
        if (!string.IsNullOrWhiteSpace(options.SourceProject))
        {
            var path = Path.GetFullPath(Path.IsPathRooted(options.SourceProject)
                ? options.SourceProject
                : Path.Combine(app.AppHostDirectory, options.SourceProject));
            var project = app.AddDotnetProject($"{name}-emulator", path, o => o.ExcludeLaunchProfile = true)
                .WithHttpEndpoint(port: options.HostPort, targetPort: options.HostPort, name: AIGatewayResource.HttpEndpointName, isProxied: false)
                .WithHttpHealthCheck("/healthz", endpointName: AIGatewayResource.HttpEndpointName)
                .WithEnvironment("DOTNET_hostBuilder__reloadConfigOnChange", "false")
                .WithEnvironment(ctx => ConfigureEmulatorEnvironmentAsync(gateway.Resource, ctx, dataDir, container: false))
                .WithParentRelationship(gateway.Resource)
                .ExcludeFromManifest();
            runner = project;
        }
        else
        {
            IResourceBuilder<ContainerResource> container = !string.IsNullOrWhiteSpace(options.DockerfileContext)
                ? app.AddDockerfile($"{name}-emulator", Path.GetFullPath(Path.IsPathRooted(options.DockerfileContext)
                    ? options.DockerfileContext
                    : Path.Combine(app.AppHostDirectory, options.DockerfileContext)), DefaultDockerfile)
                : app.AddContainer($"{name}-emulator", options.Image ?? DefaultImage, options.Tag ?? AIGatewayResource.PackageVersion);
            container
                .WithHttpEndpoint(port: options.HostPort, targetPort: 8080, name: AIGatewayResource.HttpEndpointName,
                    isProxied: options.HostPort is null)
                .WithHttpHealthCheck("/healthz", endpointName: AIGatewayResource.HttpEndpointName)
                .WithBindMount(dataDir, "/data")
                .WithEnvironment(ctx => ConfigureEmulatorEnvironmentAsync(gateway.Resource, ctx, dataDir, container: true))
                .WithParentRelationship(gateway.Resource)
                .ExcludeFromManifest();
            runner = container;
        }

        gateway.Resource.EmulatorDataDir = dataDir;
        gateway.Resource.Emulator = runner.Resource;
        foreach (var dependency in gateway.Resource.Dependencies) AddWait(runner.Resource, app, dependency);

        // A custom resource's URLs come from its snapshot, not from WithUrls: see MirrorEmulatorStateAsync.
        return gateway;
    }

    /// <summary>The model source: a Foundry emulator run as a container by <c>Aspire.Hosting.Foundry</c>.
    /// The account key is read from the account's seeded keys.</summary>
    public static IResourceBuilder<AIGatewayResource> WithFoundry(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<FoundryResource> foundry, string account, Action<AIModelCatalogBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(foundry);
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        var resource = foundry.Resource;
        return AddUpstream(gateway, foundry.GetEndpoint(FoundryResource.HttpEndpointName), account, () =>
            resource.Accounts.FirstOrDefault(a => a.Name == account)?.Keys.FirstOrDefault()?.Value
            ?? throw new DistributedApplicationException(
                $"Foundry account '{account}' on '{resource.Name}' has no key. Add it with WithAccount(\"{account}\", a => a.WithKeys(...))."),
            models);
    }

    /// <summary>The model source: a Foundry emulator reached at an endpoint, e.g. one run from source as a project.</summary>
    public static IResourceBuilder<AIGatewayResource> WithFoundry(this IResourceBuilder<AIGatewayResource> gateway,
        EndpointReference foundryHttp, string account, string accountKey, Action<AIModelCatalogBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(foundryHttp);
        ArgumentException.ThrowIfNullOrWhiteSpace(account);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountKey);
        return AddUpstream(gateway, foundryHttp, account, () => accountKey, models);
    }

    private static IResourceBuilder<AIGatewayResource> AddUpstream(IResourceBuilder<AIGatewayResource> gateway,
        EndpointReference endpoint, string account, Func<string> accountKey, Action<AIModelCatalogBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(models);
        var foundries = gateway.Resource.Upstreams.Count(u => u.Kind == AIUpstreamKinds.Foundry);
        var id = foundries == 0 ? "foundry" : $"foundry-{foundries + 1}";
        AddCatalog(gateway, new AIUpstreamDefinition(id, AIUpstreamKinds.Foundry), FoundryProtocols, models);
        gateway.Resource.FoundryBindings[id] = new AIGatewayResource.FoundryBinding(endpoint, account, accountKey);

        gateway.Resource.Dependencies.Add(endpoint.Resource);
        if (gateway.Resource.Emulator is { } emulator) AddWait(emulator, gateway.ApplicationBuilder, endpoint.Resource);
        AIGatewayGitExtensions.AddUpstreamGitRead(gateway.Resource, endpoint.Resource);
        return gateway;
    }

    private static readonly string[] FoundryProtocols = ["openai.chat", "openai.responses"];
    private static readonly string[] ChatOnly = ["openai.chat"];
    private static readonly string[] FakeProtocols = ["openai.chat", "openai.responses", "anthropic.messages"];

    /// <summary>Adds the upstream and its models. A model that lists a protocol its upstream cannot serve fails
    /// here, at build, rather than as a denial at the first grant (spec §10.3: no silent translation).</summary>
    private static void AddCatalog(IResourceBuilder<AIGatewayResource> gateway, AIUpstreamDefinition upstream,
        string[] defaultProtocols, Action<AIModelCatalogBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        var resource = gateway.Resource;
        if (resource.Upstreams.Any(u => u.Id == upstream.Id))
            throw new DistributedApplicationException($"Upstream '{upstream.Id}' is added twice on '{resource.Name}'. Give the second one another name.");
        var catalog = new AIModelCatalogBuilder(upstream.Id, defaultProtocols);
        models(catalog);
        var anthropic = upstream.SpeaksAnthropic;
        foreach (var model in catalog.Models)
        {
            if (resource.Models.Any(m => m.PlatformModel == model.PlatformModel))
                throw new DistributedApplicationException($"Platform model '{model.PlatformModel}' is defined twice on '{resource.Name}'.");
            if (!anthropic && model.Protocols.Contains("anthropic.messages"))
                throw new DistributedApplicationException(
                    $"Platform model '{model.PlatformModel}' lists anthropic.messages, but upstream '{upstream.Id}' does not serve the Messages API.");
        }
        resource.Upstreams.Add(upstream);
        resource.Models.AddRange(catalog.Models);
        foreach (var (role, model) in catalog.Defaults) resource.TierDefaults[role] = model;
    }

    /// <summary>The emulator's variable that carries the state key (<see cref="WithStateKey"/>).</summary>
    internal const string StateKeyVariable = "AIP_STATE_KEY";

    /// <summary>
    /// The key the platform seals the upstream credentials it keeps in its state with (spec §8.8.1: an upstream
    /// credential kept per platform key is derived or stored encrypted): the values an upstream chose itself, such as
    /// a per-registration key. Pass a secret parameter; it reaches the emulator as an environment variable, never in
    /// its configuration document. Without it the emulator derives a key from a file in its data directory, which
    /// protects a copied state file but not a copied data directory. Changing the key later is safe: state sealed
    /// under the data-directory key is re-sealed at start. The key is stretched (PBKDF2-HMAC-SHA256) before use, but a
    /// generated random secret is still the right choice over a memorable one. Call after <see cref="RunAsEmulator"/>.
    /// </summary>
    [AspireExport]
    public static IResourceBuilder<AIGatewayResource> WithStateKey(this IResourceBuilder<AIGatewayResource> gateway, IResourceBuilder<ParameterResource> key)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(key);
        _ = gateway.Resource.Options ?? throw new InvalidOperationException($"Call RunAsEmulator on '{gateway.Resource.Name}' before WithStateKey.");
        gateway.Resource.StateKey = key.Resource;
        return gateway;
    }

    // ---- other model sources ------------------------------------------------------------------

    /// <summary>The project policy's data boundary (spec §12), the same as <see cref="AIGatewayEmulatorOptions.DataBoundary"/>.
    /// Call after <see cref="RunAsEmulator"/>.</summary>
    [AspireExport]
    public static IResourceBuilder<AIGatewayResource> WithDataBoundary(this IResourceBuilder<AIGatewayResource> gateway, params string[] geographies)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (geographies is not { Length: > 0 }) throw new ArgumentException("A boundary needs at least one geography.", nameof(geographies));
        var options = gateway.Resource.Options ?? throw new InvalidOperationException($"Call RunAsEmulator on '{gateway.Resource.Name}' before WithDataBoundary.");
        options.DataBoundary = geographies;
        return gateway;
    }

    /// <summary>The platform's <c>anthropic-beta</c> allow-list (spec §9.1), replacing the default one (see
    /// <see cref="AIGatewayEmulatorOptions.AnthropicBetas"/>); no values: none allowed. Each value is one beta name,
    /// without ',' or spaces. Call after <see cref="RunAsEmulator"/>.</summary>
    [AspireExport]
    public static IResourceBuilder<AIGatewayResource> WithAnthropicBetas(this IResourceBuilder<AIGatewayResource> gateway, params string[] betas)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(betas);
        foreach (var beta in betas)
            if (string.IsNullOrWhiteSpace(beta) || beta.Contains(',') || beta.Any(char.IsWhiteSpace))
                throw new ArgumentException($"Beta '{beta}' must be one value, without ',' or spaces.", nameof(betas));
        var options = gateway.Resource.Options ?? throw new InvalidOperationException($"Call RunAsEmulator on '{gateway.Resource.Name}' before WithAnthropicBetas.");
        options.AnthropicBetas = [.. betas.Distinct(StringComparer.Ordinal)];
        return gateway;
    }

    /// <summary>
    /// The model source: a scripted fake LLM inside the platform. No network, no key, and every protocol spoken
    /// natively (models default to <c>openai.chat</c>, <c>openai.responses</c> and <c>anthropic.messages</c>).
    /// The answer names the upstream and the upstream model unless <paramref name="reply"/> says otherwise; it may
    /// use <c>{upstream}</c>, <c>{model}</c>, <c>{platformModel}</c>, <c>{protocol}</c> and <c>{prompt}</c>.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithFakeLlm(this IResourceBuilder<AIGatewayResource> gateway,
        Action<AIModelCatalogBuilder> models, string name = "fake", string? reply = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AddCatalog(gateway, new AIUpstreamDefinition(name, AIUpstreamKinds.Fake, Reply: reply),
            FakeProtocols, models);
        return gateway;
    }

    /// <summary>
    /// The model source: any service that speaks the OpenAI API at <paramref name="baseUrl"/> (the part before
    /// <c>/chat/completions</c>) with a bearer key. The key is the platform's: it is passed to the platform in its
    /// own environment variable, used only towards this upstream, and never reaches a caller. Models default to
    /// <c>openai.chat</c>. Give <paramref name="anthropicBaseUrl"/> (the part before <c>/v1/messages</c>) when the
    /// service also speaks the Anthropic Messages API, so models may list <c>anthropic.messages</c>.
    /// </summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithOpenAICompatible(this IResourceBuilder<AIGatewayResource> gateway,
        string name, string baseUrl, IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models,
        string? anthropicBaseUrl = null) =>
        WithOpenAICompatible(gateway, name, baseUrl, apiKey, models, anthropicBaseUrl, ChatOnly);

    /// <summary>OpenAI (<c>https://api.openai.com/v1</c>). Models default to <c>openai.chat</c> + <c>openai.responses</c>.</summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithOpenAI(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "openai") =>
        WithOpenAICompatible(gateway, name, "https://api.openai.com/v1", apiKey, models, null, FoundryProtocols);

    /// <summary>Vercel AI Gateway (<c>https://ai-gateway.vercel.sh/v1</c>), which also serves the Anthropic Messages API
    /// at <c>https://ai-gateway.vercel.sh/v1/messages</c>. Upstream model ids are <c>provider/model</c>.</summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithVercelAIGateway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "vercel") =>
        WithOpenAICompatible(gateway, name, "https://ai-gateway.vercel.sh/v1", apiKey, models, "https://ai-gateway.vercel.sh", ChatOnly);

    /// <summary>Scaleway Generative APIs (<c>https://api.scaleway.ai/v1</c>) as a plain OpenAI-compatible upstream: the
    /// geography is what <paramref name="models"/> declares, and nothing Scaleway-specific is checked or mapped. The
    /// overload taking <c>Action&lt;ScalewayOptions&gt;</c> adds the platform's Scaleway provider (geography checked
    /// against Scaleway's documentation, its refusals mapped, its keys scrubbed by exact value, a key pool).</summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithScaleway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "scaleway") =>
        WithOpenAICompatible(gateway, name, "https://api.scaleway.ai/v1", apiKey, models, null, ChatOnly);

    /// <summary>Hetzner Inference API (<c>https://inference.hetzner.com/v1</c>). The catalogue is declared here, not read
    /// from the provider, so nothing depends on the provider listing its models.</summary>
    [AspireExport(RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithHetzner(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "hetzner") =>
        WithOpenAICompatible(gateway, name, "https://inference.hetzner.com/v1", apiKey, models, null, ChatOnly);

    private static IResourceBuilder<AIGatewayResource> WithOpenAICompatible(IResourceBuilder<AIGatewayResource> gateway,
        string name, string baseUrl, IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models,
        string? anthropicBaseUrl, string[] defaultProtocols)
    {
        ArgumentNullException.ThrowIfNull(apiKey);
        return AddOpenAICompatible(gateway, name, baseUrl, apiKey, models, anthropicBaseUrl, defaultProtocols);
    }

    /// <summary>An <c>openai-compatible</c> upstream whose shared key may be absent: for a provider that mints every
    /// key it presents (e.g. OpenAI with pool or per-registration keys), so no operator key has to exist.</summary>
    internal static IResourceBuilder<AIGatewayResource> AddOpenAICompatible(IResourceBuilder<AIGatewayResource> gateway,
        string name, string baseUrl, IResourceBuilder<ParameterResource>? apiKey, Action<AIModelCatalogBuilder> models,
        string? anthropicBaseUrl, string[] defaultProtocols)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{baseUrl}' is not an absolute http(s) URL.", nameof(baseUrl));
        if (anthropicBaseUrl is not null && !Uri.TryCreate(anthropicBaseUrl, UriKind.Absolute, out _))
            throw new ArgumentException($"'{anthropicBaseUrl}' is not an absolute URL.", nameof(anthropicBaseUrl));
        if (apiKey is { Resource.Secret: false })
            throw new DistributedApplicationException($"The key for upstream '{name}' must be a secret parameter: AddParameter(\"{apiKey.Resource.Name}\", secret: true).");
        AddCatalog(gateway, new AIUpstreamDefinition(name, AIUpstreamKinds.OpenAICompatible, baseUrl.TrimEnd('/'),
            anthropicBaseUrl?.TrimEnd('/'), apiKey?.Resource.Name) { ApiKey = apiKey?.Resource }, defaultProtocols, models);
        return gateway;
    }

    /// <summary>A fictional person who can sign in through the built-in identity source (contracts C§3.5).</summary>
    public static IResourceBuilder<AIGatewayResource> WithUser(this IResourceBuilder<AIGatewayResource> gateway,
        string username, string displayName, bool admin = false)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        if (gateway.Resource.SignIn is { } signIn)
            throw new InvalidOperationException(
                $"'{gateway.Resource.Name}' signs people in at '{signIn.Tenant.Name}' (WithSignIn); add '{username}' there with AddUser instead of WithUser.");
        gateway.Resource.Users.RemoveAll(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        gateway.Resource.Users.Add(new AIPlatformUser(username, displayName, admin));
        return gateway;
    }

    /// <summary>App roles and group ids a built-in person's access token carries when a tool catalog is wired
    /// (toolgate contract T§10.1), so claim-mapped groups can match them. With <c>WithSignIn</c> the roles come
    /// from the tenant (<c>AddUser(..., roles)</c>) instead.</summary>
    public static IResourceBuilder<AIGatewayResource> WithUserClaims(this IResourceBuilder<AIGatewayResource> gateway,
        string username, IEnumerable<string>? roles = null, IEnumerable<string>? groups = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        if (gateway.Resource.SignIn is { } signIn)
            throw new InvalidOperationException(
                $"'{gateway.Resource.Name}' signs people in at '{signIn.Tenant.Name}' (WithSignIn); give '{username}' roles there instead.");
        var index = gateway.Resource.Users.FindIndex(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidOperationException($"'{username}' is not a person on '{gateway.Resource.Name}'; add them with WithUser first.");
        var user = gateway.Resource.Users[index];
        gateway.Resource.Users[index] = user with
        {
            Roles = roles?.Distinct(StringComparer.Ordinal).ToList() ?? user.Roles,
            Groups = groups?.Distinct(StringComparer.Ordinal).ToList() ?? user.Groups,
        };
        return gateway;
    }

    /// <summary>A fictional person with a directory profile (P§4.7, P§7.2). With <c>WithSignIn</c>, use
    /// <see cref="AIGatewayDomainExtensions.WithUserProfile"/> instead: the people then come from the tenant.</summary>
    public static IResourceBuilder<AIGatewayResource> WithUser(this IResourceBuilder<AIGatewayResource> gateway,
        string username, string displayName, bool admin, string? department, string? jobTitle = null, string? site = null)
    {
        WithUser(gateway, username, displayName, admin);
        return gateway.WithUserProfile(username, department, jobTitle, site);
    }

    /// <summary>Adds or replaces a tier. <c>experiment</c> and <c>standard</c> exist by default.</summary>
    public static IResourceBuilder<AIGatewayResource> WithTier(this IResourceBuilder<AIGatewayResource> gateway,
        string name, long tokensPerMinute, long tokensPerMonth)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        gateway.Resource.Tiers[name] = new AIPlatformTier(tokensPerMinute, tokensPerMonth);
        return gateway;
    }

    /// <summary>
    /// Names the portal: <c>platform.portal</c> in discovery, an allowed CORS origin, and
    /// <c>{portal}/callback</c> as the <c>aip-portal</c> client's redirect. With <c>WithSignIn</c>, the
    /// portal also gets <c>AIP_PORTAL_CLIENT_ID</c>: the tenant app registration it signs people in with.
    /// Adds no wait: the portal waits on its own registration, which waits on the platform.
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithPortal(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<IResourceWithEndpoints> portal, string endpointName = "http")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(portal);
        gateway.Resource.Portals.Add((portal.Resource, endpointName));
        if (portal.Resource is IResourceWithEnvironment)
        {
            var resource = gateway.Resource;
            portal.Resource.Annotations.Add(new EnvironmentCallbackAnnotation(ctx =>
            {
                // Read at start, so WithSignIn may come after WithPortal.
                if (resource.SignIn is { } signIn) ctx.EnvironmentVariables["AIP_PORTAL_CLIENT_ID"] = signIn.PortalClientId;
            }));
        }
        return gateway;
    }

    /// <summary>An extra origin allowed to call discovery, <c>/api/v1</c> and the token endpoint from a browser.</summary>
    public static IResourceBuilder<AIGatewayResource> WithAllowedOrigin(this IResourceBuilder<AIGatewayResource> gateway, string origin)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        var canonical = AIPlatformTokenCache.Canonicalize(origin);
        if (!gateway.Resource.AllowedOrigins.Contains(canonical)) gateway.Resource.AllowedOrigins.Add(canonical);
        return gateway;
    }

    /// <summary>A project the platform creates if it is missing, at every start (spec §8.5).</summary>
    public static IResourceBuilder<AIGatewayResource> WithSeedProject(this IResourceBuilder<AIGatewayResource> gateway,
        string id, string displayName, Action<AISeedProjectBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        if (!AIPlatformIds.IsValidId(id)) throw new ArgumentException($"'{id}' is not a valid project id (spec §5.4).", nameof(id));
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        var seed = new AISeedProjectBuilder();
        configure?.Invoke(seed);
        var owner = seed.OwnerName ?? gateway.Resource.Users.FirstOrDefault()?.Username
            ?? gateway.Resource.SignIn?.Tenant.Users.FirstOrDefault()?.Email
            ?? throw new DistributedApplicationException($"Seed project '{id}' needs an owner: call Owner(...) or add a user first.");
        foreach (var app in seed.Apps)
            if (app.Request["context"] is System.Text.Json.Nodes.JsonObject context && context["projectName"] is null)
                context["projectName"] = displayName;
        gateway.Resource.SeedProjects.RemoveAll(p => p.Id == id);
        gateway.Resource.SeedProjects.Add(new AIPlatformSeedProject(id, displayName,
            seed.TierName ?? gateway.Resource.Options?.DefaultTier ?? "experiment", owner, seed.Members.ToList(),
            seed.RoleMappings.Count == 0 ? null : new Dictionary<string, string>(seed.RoleMappings),
            seed.Apps.Count == 0 ? null : seed.Apps.ToList(), seed.WantsRepo,
            seed.Attributes.Count == 0 ? null : (System.Text.Json.Nodes.JsonObject)seed.Attributes.DeepClone(),
            seed.DataProductIds.Count == 0 ? null : seed.DataProductIds.ToList(),
            seed.DisplayValue,
            seed.Usage.Count == 0 ? null : seed.Usage.ToList()));
        return gateway;
    }

    // ---- consumer verb ------------------------------------------------------------------------

    /// <summary>
    /// Registers the app in <paramref name="project"/> on a platform in this AppHost, and injects the
    /// spec §15 variables (<c>AI_*</c>, <c>OPENAI_*</c>, and <c>ANTHROPIC_*</c> set empty) when it starts.
    /// </summary>
    /// <remarks>
    /// Adds a child resource <c>{app}-ai</c> that the app waits for. It signs in with the cache
    /// <c>pks ai login</c> writes (<c>$PKS_AI_HOME</c>, default <c>~/.pks-cli/ai</c>), puts the app and
    /// stage, and reuses or mints a developer key. Until someone has signed in and created the
    /// project, it shows <c>Login required</c> or <c>Waiting</c>, and the app waits; a login in another
    /// terminal brings the app up with no command. Run mode only: in publish mode this does nothing.
    /// </remarks>
    public static IResourceBuilder<T> WithAIPlatform<T>(this IResourceBuilder<T> app,
        IResourceBuilder<AIGatewayResource> platform, string project, Action<AIRegistrationBuilder>? configure = null)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(platform);
        var gateway = platform.Resource;
        if (gateway.Emulator is null)
            throw new InvalidOperationException($"AI gateway '{gateway.Name}' has no emulator; call RunAsEmulator() before WithAIPlatform().");

        Func<string, object> appUrl;
        if (gateway.Options?.PublicUrl is { } publicUrl)
        {
            var origin = AIPlatformTokenCache.Canonicalize(publicUrl);
            if (app.Resource.IsContainer()) origin = AIPlatformBinding.ForContainer(origin);
            appUrl = suffix => origin + suffix;
        }
        else
        {
            var endpoint = gateway.Endpoint;
            appUrl = suffix => ReferenceExpression.Create($"{endpoint}{suffix}");
        }

        return AddRegistration(app, project, configure, async ct =>
            gateway.FixedPlatformUrl ?? AIPlatformTokenCache.Canonicalize((await gateway.Endpoint.GetValueAsync(ct).ConfigureAwait(false))!),
            gateway.Emulator, appUrl);
    }

    /// <summary>
    /// Registers the app in <paramref name="project"/> on a platform at <paramref name="platformUrl"/>
    /// (outside this AppHost). Loopback hosts are rewritten to <c>host.docker.internal</c> for containers.
    /// </summary>
    public static IResourceBuilder<T> WithAIPlatform<T>(this IResourceBuilder<T> app,
        string platformUrl, string project, Action<AIRegistrationBuilder>? configure = null)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        ArgumentNullException.ThrowIfNull(app);
        var origin = AIPlatformTokenCache.RequireSecureOrLoopback(platformUrl);
        var forApp = app.Resource.IsContainer() ? AIPlatformBinding.ForContainer(origin) : origin;
        return AddRegistration(app, project, configure, _ => Task.FromResult(origin), waitFor: null, suffix => forApp + suffix);
    }

    private static IResourceBuilder<T> AddRegistration<T>(IResourceBuilder<T> app, string project,
        Action<AIRegistrationBuilder>? configure, Func<CancellationToken, Task<string>> hostPlatformUrl,
        IResource? waitFor, Func<string, object> appUrl)
        where T : IResourceWithEnvironment, IResourceWithWaitSupport
    {
        if (!AIPlatformIds.IsValidId(project))
            throw new ArgumentException($"'{project}' is not a valid project id (spec §5.4).", nameof(project));
        var builder = new AIRegistrationBuilder();
        configure?.Invoke(builder);
        var appId = builder.AppId ?? AIPlatformIds.Slug(app.Resource.Name)
            ?? throw new ArgumentException($"Resource name '{app.Resource.Name}' gives no valid app id; set one with r => r.App(\"...\").");
        var spec = new RegistrationSpec(app.Resource.Name, project, appId, builder.StageId, builder.BindingName,
            builder.EffectiveRoles, builder.EffectiveDefaultRole, builder.EffectiveFamilies, builder);
        AIPlatformBinding.Validate(spec);

        // One binding per name and one writer per unprefixed family (spec §15.5).
        var existing = app.Resource.Annotations.OfType<AIPlatformBindingAnnotation>().ToList();
        if (existing.Any(b => b.Spec.BindingName.Equals(spec.BindingName, StringComparison.OrdinalIgnoreCase)))
            throw new DistributedApplicationException($"'{app.Resource.Name}' already has an AI binding named '{spec.BindingName}'.");
        foreach (var family in spec.Families)
            if (existing.Any(b => b.Spec.Families.Contains(family)))
                throw new DistributedApplicationException(
                    $"'{app.Resource.Name}' would get the {family} SDK variables twice (spec §15.5). Give the second binding Families(...) without '{family}'.");

        if (!app.ApplicationBuilder.ExecutionContext.IsRunMode) return app; // slice 1: run mode only

        var annotation = new AIPlatformBindingAnnotation(spec);
        app.WithAnnotation(annotation);

        var registration = new AIRegistrationResource($"{app.Resource.Name}-{AIPlatformIds.Slug(spec.BindingName) ?? "ai"}", app.Resource, spec);
        var reg = app.ApplicationBuilder.AddResource(registration)
            .WithInitialState(new CustomResourceSnapshot
            {
                ResourceType = "AIRegistration",
                State = KnownResourceStates.NotStarted,
                Properties =
                [
                    new("ai.project", spec.Project),
                    new("ai.app", spec.App),
                    new("ai.stage", spec.Stage),
                    new("ai.roles", string.Join(", ", spec.Roles.Select(r => r.Name))),
                ],
            })
            .WithIconName("Key")
            .WithParentRelationship(app.Resource)
            .ExcludeFromManifest();

        var loop = new RegistrationLoop(registration, hostPlatformUrl, waitFor);
        reg.OnInitializeResource((resource, e, ct) =>
        {
            loop.Start(e.Services, e.Logger, ct);
            return Task.CompletedTask;
        });
        reg.WithCommand("retry-login", "Retry after login",
            ctx => loop.RetryAsync(ctx.Services, ctx.CancellationToken),
            new CommandOptions
            {
                Description = "Repeat the registration (after pks ai login or pks ai project create), then restart the app.",
                IconName = "ArrowClockwise",
                IsHighlighted = true,
            });

        app.WaitFor(reg);
        app.WithEnvironment(async ctx =>
        {
            if (!ctx.ExecutionContext.IsRunMode) return;
            var result = await loop.EnsureFreshAsync(() => ctx.ExecutionContext.Services, ctx.CancellationToken).ConfigureAwait(false);
            foreach (var (name, value) in AIPlatformBinding.Variables(spec, result, appUrl))
                ctx.EnvironmentVariables[name] = value;
            AIPlatformBinding.BlankUnclaimedFamilies(ctx.EnvironmentVariables,
                ctx.Resource.Annotations.OfType<AIPlatformBindingAnnotation>().SelectMany(b => b.Spec.Families));
        });
        return app;
    }

    // ---- internals ----------------------------------------------------------------------------

    internal static void AddWait(IResource waiter, IDistributedApplicationBuilder app, IResource dependency)
    {
        if (ReferenceEquals(waiter, dependency)) return;
        if (waiter.Annotations.OfType<WaitAnnotation>().Any(w => ReferenceEquals(w.Resource, dependency))) return;
        waiter.Annotations.Add(new WaitAnnotation(dependency, WaitType.WaitUntilHealthy));
    }

    /// <summary>Serialises the options into <c>AIP_EMULATOR_JSON</c> at start, after every With* call.
    /// Upstream URLs stay endpoint expressions, so Aspire resolves them for the runner's network.</summary>
    internal static string UpstreamKeyVariable(int index) => $"AIP_UPSTREAM_KEY_{index}";
    internal static string UpstreamAdminKeyVariable(int index) => $"AIP_UPSTREAM_ADMIN_KEY_{index}";
    internal static string UpstreamPoolKeyVariable(int index, int member) => $"AIP_UPSTREAM_POOL_KEY_{index}_{member}";

    internal static async Task ConfigureEmulatorEnvironmentAsync(AIGatewayResource gateway, EnvironmentCallbackContext ctx,
        string dataDir, bool container)
    {
        var options = gateway.Options ?? new AIGatewayEmulatorOptions();
        var publicUrl = gateway.FixedPlatformUrl
            ?? AIPlatformTokenCache.Canonicalize((await gateway.Endpoint.GetValueAsync(ctx.CancellationToken).ConfigureAwait(false))!);

        var portals = new List<string>();
        foreach (var (resource, endpointName) in gateway.Portals)
            portals.Add(await PortalOriginAsync(resource, endpointName, ctx.CancellationToken).ConfigureAwait(false));
        var origins = portals.Concat(gateway.AllowedOrigins).Distinct(StringComparer.Ordinal).ToList();

        var users = AIGatewayDomainExtensions.WithProfiles(gateway,
            gateway.SignIn is { } signIn ? signIn.Users() : gateway.Users.Count > 0 ? gateway.Users.ToList() : DefaultUsers);
        var tokens = new List<(string Token, object Value)>();
        // A URL that is a string goes into the JSON as it is; an expression goes in as a token spliced back below.
        string? Url(object? value, string token)
        {
            switch (value)
            {
                case null: return null;
                case string literal: return container ? AIPlatformBinding.ForContainer(literal) : literal;
                default: tokens.Add((token, value)); return token;
            }
        }
        // Translate the neutral catalog (AIGatewayResource.Catalog) into the emulator's configuration.
        var neutral = gateway.Catalog;
        var upstreams = neutral.Upstreams.Select((u, i) =>
        {
            switch (u.Kind)
            {
                case AIUpstreamKinds.Fake:
                    return new AIPlatformUpstream(u.Id, u.Kind, "", "", "", Reply: u.Reply) { RequestFields = u.RequestFields };
                case AIUpstreamKinds.OpenAICompatible:
                    // An upstream backed by a resource (an emulator) is read now: its address may be an endpoint known
                    // only at start, and its keys may have been replaced by seeded ones after the verb ran.
                    gateway.UpstreamResourceBindings.TryGetValue(u.Id, out var bound);
                    // The key travels in its own variable, bound to the secret parameter, never in the JSON (spec §9.2).
                    // No key at all only for an upstream whose provider mints every key it presents (see AddOpenAICompatible).
                    string? variable = null;
                    if ((bound?.ApiKey() ?? u.ApiKey) is { } apiKey) ctx.EnvironmentVariables[variable = UpstreamKeyVariable(i)] = apiKey;
                    else if (u.ApiKeyParameter is not null || u.Native is null)
                        throw new DistributedApplicationException($"Upstream '{u.Id}' names key parameter '{u.ApiKeyParameter}' but carries none.");
                    // The same for the admin key of the upstream's own key API. Which provider `Native.Kind`
                    // names is the emulator's to know: nothing here changes when a provider is added.
                    var adminKey = u.Native is null ? null : bound is not null ? bound.AdminKey() : u.Native.AdminKey;
                    var adminVariable = adminKey is not null ? UpstreamAdminKeyVariable(i) : null;
                    if (adminVariable is not null) ctx.EnvironmentVariables[adminVariable] = adminKey!;
                    // A pool's further keys, each in its own variable; the JSON names the variables only.
                    var poolVariables = u.Native?.PoolKeys is { Count: > 0 } pool
                        ? pool.Select((p, j) => { var name = UpstreamPoolKeyVariable(i, j + 1); ctx.EnvironmentVariables[name] = p; return name; }).ToList()
                        : null;
                    var baseUrl = bound is null ? u.BaseUrl! : Url(bound.BaseUrl(), $"__AIP_UPSTREAM_{i}_BASE__")!;
                    var anthropicBaseUrl = bound is null ? u.AnthropicBaseUrl : Url(bound.AnthropicBaseUrl(), $"__AIP_UPSTREAM_{i}_ANTHROPIC__");
                    var adminUrl = bound is null ? u.Native?.AdminUrl : Url(bound.AdminUrl(), $"__AIP_UPSTREAM_{i}_ADMIN__");
                    return new AIPlatformUpstream(u.Id, u.Kind, baseUrl, "", "", ApiKeyVariable: variable, AnthropicBaseUrl: anthropicBaseUrl)
                    {
                        DataPlane = u.DataPlane == AIDataPlaneModes.Full ? null : u.DataPlane,
                        Native = u.Native is { } n ? new AIPlatformNativeKeys(n.Kind, n.Keys, adminUrl, adminVariable, n.Settings) { PoolKeyVariables = poolVariables } : null,
                        UpstreamOnlyHeaders = u.UpstreamOnlyHeaders,
                        CallerContext = u.CallerContext,
                        RequestFields = u.RequestFields,
                    };
                case AIUpstreamKinds.Foundry:
                    var foundry = gateway.FoundryBindings[u.Id];
                    var token = $"__AIP_UPSTREAM_{i}__";
                    tokens.Add((token, foundry.Endpoint));
                    // A Foundry container reaches a host-side platform at host.docker.internal (P§4.5 pipelineUrl).
                    return new AIPlatformUpstream(u.Id, "foundry-emulator", token, foundry.Account, foundry.AccountKey(),
                        foundry.Endpoint.Resource.IsContainer() ? AIPlatformBinding.ForContainer(publicUrl) : null) { RequestFields = u.RequestFields };
                default:
                    throw new DistributedApplicationException($"The emulator does not run upstream kind '{u.Kind}' ('{u.Id}').");
            }
        }).ToList();

        if (gateway.Plans.Any(p => !p.IsClaude))
            ctx.EnvironmentVariables["AIP_PLAN_CA_PATH"] = Path.Combine(container ? "/data" : dataDir, "plan-ca.pem");
        var config = new AIPlatformEmulatorConfig
        {
            PlanStorage = gateway.Plans.Count == 0 ? null : gateway.PlanStorage == PlanStorage.Sqlite ? "sqlite" : "file",
            Plans = await AIPlanExtensions.ConfigAsync(gateway, tokens, ctx.CancellationToken).ConfigureAwait(false),
            PublicUrl = publicUrl,
            DataDir = container ? "/data" : dataDir,
            Platform = new AIPlatformInfo(options.Name, options.Operator, "twin", portals.FirstOrDefault()),
            AllowedOrigins = origins,
            SelfServiceProjects = options.SelfServiceProjects,
            DefaultTier = options.DefaultTier,
            DemoApproval = options.DemoApproval,
            Users = users,
            Clients =
            [
                AIPlatformClient.Cli,
                new AIPlatformClient("aip-portal", ["authorization_code", "refresh_token"], portals.Select(p => $"{p}/callback").ToList()),
            ],
            Tiers = new Dictionary<string, AIPlatformTier>(gateway.Tiers),
            Upstreams = upstreams,
            Models = neutral.Models.Select(m => new AIPlatformModel(m.PlatformModel, m.Family,
                m.Protocols.All(p => p == "openai.embeddings") ? ["embedding"] : ["chat"], m.Protocols,
                Draft3Geography(m.Geography), m.Attestation, m.Upstream, m.UpstreamModel)).ToList(),
            TierDefaults = new Dictionary<string, string>(neutral.TierDefaults),
            ProjectPolicy = new AIPlatformProjectPolicy { DataBoundary = options.DataBoundary.Length == 0 ? ["EU"] : options.DataBoundary },
            AnthropicBetas = options.AnthropicBetas,
            SeedProjects = gateway.SeedProjects.ToList(),
            // A platform in a container reaches the tenant by its container address; the issuer stays public.
            SignIn = gateway.SignIn is { } bound && container
                ? bound.ToConfig() with { Backchannel = BackchannelToken(tokens, bound.Tenant) }
                : gateway.SignIn?.ToConfig(),
            AgentSetup = AIPlatformAgentSetup.From(options),
            Branding = PageBranding(gateway, options),
            Mcp = gateway.CardTheme is { } theme ? new AIPlatformMcp(theme) : null,
            Departments = gateway.Departments.Count == 0 ? null : gateway.Departments.ToList(),
            Catalogue = AIGatewayDomainExtensions.Catalogue(gateway, dataDir, copySnapshots: ctx.ExecutionContext.IsRunMode),
            SeedActivity = gateway.SeedActivity.Count == 0 ? null : gateway.SeedActivity.ToList(),
            ToolCatalog = ToolCatalogConfig(gateway, tokens),
        };
        WarnOutsideBoundary(ctx.Logger, gateway.Name, config.ProjectPolicy.DataBoundary, neutral.Models.Select(m => (m.PlatformModel, (IReadOnlyList<string>)m.Geography)));
        var json = JsonSerializer.Serialize(config, AIPlatformEmulatorConfig.JsonOptions);
        ctx.EnvironmentVariables[EnvConfig] = tokens.Count == 0 ? json : Splice(json, tokens);
        // The shared key: an env var bound to the secret parameter, never in the JSON above (T§10.2).
        if (gateway.ToolCatalog is { } catalog) ctx.EnvironmentVariables[AIToolCatalogExtensions.KeyVariable] = catalog.Catalog.PlatformKey;
        if (gateway.StateKey is { } stateKey) ctx.EnvironmentVariables[StateKeyVariable] = stateKey;
        await AIGatewayGitExtensions.AddEmulatorEnvironmentAsync(gateway, ctx, container).ConfigureAwait(false);
    }

    /// <summary>A model's geography as Draft 3 publishes it (spec §12.1 [D9.6-6]): never <c>global</c>, which Draft 2
    /// also used for a model whose processing location nothing pins; that is <c>unknown</c> now.</summary>
    internal static IReadOnlyList<string> Draft3Geography(IReadOnlyList<string> geography) =>
        geography.Select(g => string.Equals(g, "global", StringComparison.OrdinalIgnoreCase) ? "unknown" : g)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>A model of <c>unknown</c> geography (e.g. every Anthropic model by default) lies outside any boundary
    /// that does not include <c>global</c> (spec §12.1; the default boundary is EU), so every grant naming it is
    /// refused for its boundary. Legitimate in a multi-provider catalogue, so a warning at start, not a build error.</summary>
    internal static IReadOnlyList<string> WarnOutsideBoundary(ILogger logger, string gateway, IReadOnlyList<string> boundary,
        IEnumerable<(string Model, IReadOnlyList<string> Geography)> models)
    {
        if (boundary.Any(b => string.Equals(b, "global", StringComparison.OrdinalIgnoreCase))) return [];
        var outside = models.Where(m => Draft3Geography(m.Geography).Contains("unknown", StringComparer.OrdinalIgnoreCase)).Select(m => m.Model).ToList();
        if (outside.Count > 0)
            logger.LogWarning("AI gateway '{Gateway}': model(s) {Models} are declared unknown (nothing pins where they run), outside the data boundary {Boundary}; grants for them are refused until the boundary includes global (WithDataBoundary(\"global\")).",
                gateway, string.Join(", ", outside), string.Join(", ", boundary));
        return outside;
    }

    private static AIPlatformToolCatalog? ToolCatalogConfig(AIGatewayResource gateway, List<(string Token, object Value)> tokens)
    {
        if (gateway.ToolCatalog is not { } binding) return null;
        const string token = "__AIP_TOOL_CATALOG__";
        tokens.Add((token, binding.Catalog.CatalogEndpoint));
        return new AIPlatformToolCatalog(token, binding.Catalog.Declarations.Claims.ToList(), binding.Options.McpOAuth);
    }

    /// <summary>The platform's pages wear the sign-in tenant's company branding, read here (at start) so it
    /// does not matter whether <c>WithCompanyBranding</c> ran before or after <c>WithSignIn</c>.</summary>
    internal static AIPlatformPageBranding? PageBranding(AIGatewayResource gateway, AIGatewayEmulatorOptions options)
    {
        var tenant = gateway.SignIn?.Tenant.Branding;
        var note = string.IsNullOrWhiteSpace(options.PageNote) ? null : options.PageNote.Trim();
        if (tenant is null && note is null) return null;
        return new AIPlatformPageBranding(tenant?.AccentColor, tenant?.BackgroundColor, tenant?.BackgroundImageDataUri, tenant?.LogoDataUri, note);
    }

    internal static readonly IReadOnlyList<AIPlatformUser> DefaultUsers =
    [
        new("mikkel.lund@tangkraft.test", "Mikkel Lund", false),
        new("anders.berg@tangkraft.test", "Anders Berg", true),
    ];

    private static string BackchannelToken(List<(string Token, object Value)> tokens,
        MicrosoftTenantResource tenant)
    {
        const string token = "__AIP_SIGNIN_BACKCHANNEL__";
        tokens.Add((token, new EndpointReference(tenant, MicrosoftTenantResource.HttpEndpointName)));
        return token;
    }

    /// <summary>The JSON with each token replaced by its value: an <see cref="EndpointReference"/> or a
    /// <see cref="ReferenceExpression"/>, which Aspire resolves for the network of the resource that reads it.</summary>
    private static ReferenceExpression Splice(string json, List<(string Token, object Value)> tokens)
    {
        var builder = new ReferenceExpressionBuilder();
        var rest = json;
        while (rest.Length > 0)
        {
            var next = tokens.Select(t => (t, Index: rest.IndexOf(t.Token, StringComparison.Ordinal)))
                .Where(x => x.Index >= 0).OrderBy(x => x.Index).FirstOrDefault();
            if (next.t.Token is null)
            {
                builder.AppendLiteral(Escape(rest));
                break;
            }
            builder.AppendLiteral(Escape(rest[..next.Index]));
            builder.AppendValueProvider(next.t.Value);
            rest = rest[(next.Index + next.t.Token.Length)..];
        }
        return builder.Build();

        // AppendLiteral leaves an existing "{{" or "}}" alone as if already escaped, which eats a
        // brace of JSON such as {}}; doubling every brace first keeps them all.
        static string Escape(string literal) => literal.Replace("{", "{{").Replace("}", "}}");
    }

    private static Task<string> PortalOriginAsync(IResourceWithEndpoints resource, string endpointName, CancellationToken ct) =>
        HostOriginAsync(resource, endpointName, ct);

    internal static async Task<string> HostOriginAsync(IResourceWithEndpoints resource, string endpointName, CancellationToken ct)
    {
        // A browser origin is always the host-side address, never a container-network one.
        var annotation = resource.Annotations.OfType<EndpointAnnotation>().FirstOrDefault(a => a.Name == endpointName)
            ?? throw new DistributedApplicationException($"'{resource.Name}' has no endpoint named '{endpointName}'.");
        if (annotation.Port is { } port) return $"{annotation.UriScheme}://localhost:{port}";
        var url = await new EndpointReference(resource, endpointName).GetValueAsync(ct).ConfigureAwait(false);
        return AIPlatformTokenCache.Canonicalize(url!);
    }

    /// <summary>The gateway shows <c>Running</c> once its emulator is running and healthy, and mirrors its failures.</summary>
    private static async Task MirrorEmulatorStateAsync(AIGatewayResource gateway, ResourceNotificationService notifications,
        ILogger logger, CancellationToken ct)
    {
        if (gateway.Emulator is not { } emulator)
        {
            logger.LogError("AI gateway '{Name}' has no emulator; call RunAsEmulator().", gateway.Name);
            await notifications.PublishUpdateAsync(gateway, s => s with { State = KnownResourceStates.FailedToStart }).ConfigureAwait(false);
            return;
        }
        string? last = null;
        try
        {
            await notifications.PublishUpdateAsync(gateway, s => s with { State = new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info) }).ConfigureAwait(false);
            await foreach (var evt in notifications.WatchAsync(ct).ConfigureAwait(false))
            {
                if (!ReferenceEquals(evt.Resource, emulator)) continue;
                var state = evt.Snapshot.State?.Text;
                ResourceStateSnapshot mirrored = state == KnownResourceStates.Running && evt.Snapshot.HealthStatus == HealthStatus.Healthy
                    ? new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success)
                    : state is { } s && KnownResourceStates.TerminalStates.Contains(s)
                        ? new ResourceStateSnapshot(s, KnownResourceStateStyles.Error)
                        : new ResourceStateSnapshot("Starting", KnownResourceStateStyles.Info);
                if (mirrored.Text == last) continue;
                last = mirrored.Text;
                var urls = ImmutableArray<UrlSnapshot>.Empty;
                if (mirrored.Text == KnownResourceStates.Running)
                {
                    var url = gateway.FixedPlatformUrl
                        ?? AIPlatformTokenCache.Canonicalize((await gateway.Endpoint.GetValueAsync(ct).ConfigureAwait(false))!);
                    urls = [new UrlSnapshot($"{gateway.Options?.Name ?? "AI platform"} (ai-platform/1)", url, IsInternal: false),
                            new UrlSnapshot("Discovery", $"{url}/.well-known/ai-platform", IsInternal: false)];
                }
                await notifications.PublishUpdateAsync(gateway, s => s with
                {
                    State = mirrored,
                    StartTimeStamp = mirrored.Text == KnownResourceStates.Running ? DateTime.UtcNow : s.StartTimeStamp,
                    Properties = [.. s.Properties.Where(p => p.Name != "ai.emulator"), new("ai.emulator", emulator.Name)],
                    Urls = urls,
                }).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}

/// <summary>Marks an app as bound to an AI platform; one per binding name.</summary>
internal sealed class AIPlatformBindingAnnotation(RegistrationSpec spec) : IResourceAnnotation
{
    public RegistrationSpec Spec { get; } = spec;
}
