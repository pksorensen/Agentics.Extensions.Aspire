using System.Reflection;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// An AI platform that speaks ai-platform/1 (an "AI gateway"). In slice 1 it always runs as the
/// local emulator (<see cref="AIGatewayHostingExtensions.RunAsEmulator"/>).
/// </summary>
/// <remarks>
/// This is a logical resource. The process that serves the platform is its child
/// <see cref="Emulator"/> (<c>{name}-emulator</c>): a .NET project run from source or a container.
/// DCP only launches projects, executables and containers, so the gateway itself mirrors the
/// emulator's state: it shows <c>Running</c> once the emulator's <c>/healthz</c> is healthy, which
/// is what <c>WaitFor(gateway)</c> waits on. Use <see cref="Endpoint"/> or <see cref="PlatformUrl"/>
/// for the address; the gateway has no endpoints of its own.
/// </remarks>
[AspireExport]
public sealed class AIGatewayResource : Resource
{
    public const string HttpEndpointName = "http";

    internal AIGatewayResource(string name) : base(name) { }

    /// <summary>The resource that runs the platform. Set by <c>RunAsEmulator</c>.</summary>
    public IResourceWithEndpoints? Emulator { get; internal set; }

    /// <summary>The emulator's <c>http</c> endpoint.</summary>
    public EndpointReference Endpoint => Emulator is null
        ? throw new InvalidOperationException($"AI gateway '{Name}' has no emulator yet; call RunAsEmulator() first.")
        : new EndpointReference(Emulator, HttpEndpointName);

    /// <summary>The platform origin (<c>platform.id</c>), e.g. <c>http://localhost:7300</c>.</summary>
    public ReferenceExpression PlatformUrl => FixedPlatformUrl is { } fixedUrl
        ? ReferenceExpression.Create($"{fixedUrl}")
        : ReferenceExpression.Create($"{Endpoint}");

    /// <summary>Set when the origin is known before start: a fixed host port or an explicit public URL.</summary>
    public string? FixedPlatformUrl => Options?.PublicUrl is { } publicUrl
        ? AIPlatformTokenCache.Canonicalize(publicUrl)
        : Options?.HostPort is { } port ? $"http://localhost:{port}" : null;

    internal AIGatewayEmulatorOptions? Options { get; set; }

    internal List<SeatPlanBuilder> Plans { get; } = [];
    internal Dictionary<string, string> Repositories { get; } = [];
    internal PlanStorage PlanStorage { get; set; }
    internal PlanTelemetryBuilder? PlanTelemetry { get; set; }
    internal string? EmulatorDataDir { get; set; }

    internal List<AIPlatformUser> Users { get; } = [];
    internal Dictionary<string, AIPlatformTier> Tiers { get; } = new(StringComparer.Ordinal)
    {
        ["experiment"] = new(200_000, 5_000_000),
        ["standard"] = new(60_000, 10_000_000),
    };
    internal List<AIUpstreamDefinition> Upstreams { get; } = [];
    internal List<AIModelRoute> Models { get; } = [];
    internal Dictionary<string, string> TierDefaults { get; } = new(StringComparer.Ordinal);
    /// <summary>How the emulator reaches each Foundry upstream, by upstream id. Not part of the neutral catalog.</summary>
    internal Dictionary<string, FoundryBinding> FoundryBindings { get; } = new(StringComparer.Ordinal);
    /// <summary>OpenAI-compatible upstreams whose address and keys are another resource's, read at start (an emulator
    /// on a dynamic port, or one added after the verb), by upstream id. Not part of the neutral catalog.</summary>
    internal Dictionary<string, UpstreamResourceBinding> UpstreamResourceBindings { get; } = new(StringComparer.Ordinal);

    /// <summary>The upstreams, model routes and tier defaults the With* verbs declared: implementation-neutral and
    /// serialisable. <c>RunAsEmulator</c> translates it into the emulator's configuration; another implementation
    /// (a LiteLLM <c>model_list</c>, a Go gateway) can read the same snapshot.</summary>
    public AIGatewayCatalog Catalog => new(Upstreams.ToList(), Models.ToList(), new Dictionary<string, string>(TierDefaults, StringComparer.Ordinal));
    internal List<(IResourceWithEndpoints Resource, string EndpointName)> Portals { get; } = [];
    internal List<string> AllowedOrigins { get; } = [];
    internal List<AIPlatformSeedProject> SeedProjects { get; } = [];
    internal List<IResource> Dependencies { get; } = [];
    internal AIPlatformSignInBinding? SignIn { get; set; }

    internal GitHost? Git { get; set; }

    /// <summary>The MCP card theme from <c>WithMcp</c>.</summary>
    internal AIMcpCardTheme? CardTheme { get; set; }

    /// <summary>Directory and catalogue (P§7.2), serialised at start.</summary>
    internal List<AIPlatformDepartment> Departments { get; } = [];
    internal Dictionary<string, (string? Department, string? JobTitle, string? Site)> Profiles { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<AIPlatformBlueprint> Blueprints { get; } = [];
    internal List<AIPlatformInitiative> Initiatives { get; } = [];
    /// <summary>Data products, each with the AppHost-side file its snapshot is copied from at start.</summary>
    internal List<(AIPlatformDataProduct Product, string? SourceFile)> DataProducts { get; } = [];
    internal List<AIPlatformRule> Rules { get; } = [];
    internal Dictionary<string, string> StageByStatus { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal List<AIPlatformSeedActivity> SeedActivity { get; } = [];
    internal bool HasCatalogue { get; set; }

    /// <summary>project → DEMO/PROD addresses from <c>WithPipeline</c>.</summary>
    internal Dictionary<string, AIPipelineBuilder> Pipelines { get; } = new(StringComparer.Ordinal);

    /// <summary>The git host bound by <c>WithGit</c>, and the two secrets the platform shares with its readers and the git host.</summary>
    internal sealed record GitHost(GitHostResource Host, ParameterResource Reader, ParameterResource HookSecret)
    {
        /// <summary>The pks-agent-git container; null under a real provider.</summary>
        public ContainerResource? Container => Host.Emulator?.Container;
        public string Owner => Host.Owner!;
        public ParameterResource? AdminToken => Host.Emulator?.AdminToken;
        /// <summary>True when clients go through the platform's proxy (an emulated host).</summary>
        public bool Proxied => Host.IsEmulated;

        /// <summary>R: <c>aipgr_</c> + the generated reader secret (port contract P§2).</summary>
        public ReferenceExpression ReaderValue => ReferenceExpression.Create($"aipgr_{Reader}");
    }

    /// <summary>The key the platform seals the upstream credentials in its state with (WithStateKey); null: a key
    /// derived from the data directory.</summary>
    internal ParameterResource? StateKey { get; set; }

    /// <summary>The tool catalog the platform delegates to (WithToolCatalog); null: none.</summary>
    internal ToolCatalogBinding? ToolCatalog { get; set; }

    internal sealed record ToolCatalogBinding(IToolCatalogResource Catalog, AIToolCatalogOptions Options);

    /// <summary>Emulator-side binding of a Foundry upstream: its Aspire endpoint, account and account key.</summary>
    internal sealed record FoundryBinding(EndpointReference Endpoint, string Account, Func<string> AccountKey);

    /// <summary>Emulator-side binding of an OpenAI-compatible upstream backed by a resource. Each URL is a string or a
    /// <see cref="ReferenceExpression"/> (Aspire resolves it for the platform's network); everything is read at start,
    /// so it does not matter whether the resource's <c>RunAsEmulator</c> ran before or after the verb.</summary>
    internal sealed record UpstreamResourceBinding(
        Func<object> BaseUrl,
        Func<object?> AnthropicBaseUrl,
        Func<object?> AdminUrl,
        Func<ParameterResource> ApiKey,
        Func<ParameterResource?> AdminKey);

    internal static string PackageVersion { get; } =
        (typeof(AIGatewayResource).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "latest")
        .Split('+')[0];
}

/// <summary>Options for <c>RunAsEmulator</c> (contracts C§5).</summary>
[AspireExport(ExposeProperties = true)]
public sealed class AIGatewayEmulatorOptions
{
    /// <summary>A fixed host port, unproxied, so tools outside the AppHost (pks, Codex, curl) can reach it.</summary>
    public int? HostPort { get; set; }

    /// <summary>The platform origin clients use. Default <c>http://localhost:{HostPort}</c>.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Container image. Default <c>ghcr.io/pksorensen/ai-platform-emulator</c>.</summary>
    public string? Image { get; set; }

    /// <summary>Image tag. Default: this package's version.</summary>
    public string? Tag { get; set; }

    /// <summary>Build the image from a checkout of this repository (the directory holding <c>src/</c>).</summary>
    public string? DockerfileContext { get; set; }

    /// <summary>Run <c>AIPlatform.Emulator.csproj</c> from source as a .NET project instead of a container.
    /// Relative paths are resolved against the AppHost directory.</summary>
    public string? SourceProject { get; set; }

    /// <summary>Where the platform keeps its state. Default <c>{AppHostDir}/.local/ai-platform/{resourceName}</c>.
    /// Delete it for a clean demo.</summary>
    public string? DataDir { get; set; }

    public string Name { get; set; } = "AI Platform";
    public string Operator { get; set; } = "IT";
    public bool SelfServiceProjects { get; set; } = true;

    /// <summary>Serves the demo-only headless device approval under <c>/x/agentics/demo/</c>.</summary>
    public bool DemoApproval { get; set; } = true;

    /// <summary>Serves the Agent Setup Protocol beside this one (spec §8.22): a client that knows only that protocol can
    /// set up a coding agent for one of the person's projects. With <c>WithSignIn</c> it also needs
    /// <see cref="AIPlatformSignInOptions.LoopbackRedirectUris"/>. False: neither advertised nor served.</summary>
    public bool AgentSetup { get; set; } = true;

    public string DefaultTier { get; set; } = "experiment";

    /// <summary>The project policy's data boundary (spec §12): a model is granted only if its geography lies within
    /// it. Default <c>["EU"]</c>. A platform in front of a provider that processes outside the EU, or that does not say
    /// where (a routing gateway: <c>global</c>), must widen it, or those models are denied with a reason.</summary>
    public string[] DataBoundary { get; set; } = ["EU"];

    /// <summary>The <c>anthropic-beta</c> values the platform allows on <c>/anthropic</c> (spec §9.1). Null: the
    /// platform's default list (Claude Code's marker, interleaved thinking, fine-grained tool streaming,
    /// token-efficient tools: values that touch no location, retention, price or data access). Empty: none. A request
    /// naming any other value is refused whole with <c>400 field_not_allowed</c>; an allowed list travels unchanged.
    /// An Anthropic upstream's own <c>AllowBeta</c> list replaces this one for that upstream's models.</summary>
    public string[]? AnthropicBetas { get; set; }

    /// <summary>One line under every page the platform serves itself (device code, callback, picker),
    /// e.g. "Fictional demo". With <c>WithSignIn</c> those pages also take the tenant's company branding
    /// (accent, wordmark, background), so the person sees one look from the code page to the sign-in.</summary>
    public string? PageNote { get; set; }
}

/// <summary>
/// The registration of one app in one project and stage (contracts C§6). Shown under the app in the
/// dashboard as <c>{app}-ai</c>; the app waits for it. Its state says what is missing: a sign-in, the
/// project, an approval, or nothing.
/// </summary>
public sealed class AIRegistrationResource : Resource
{
    internal AIRegistrationResource(string name, IResource app, RegistrationSpec spec) : base(name)
    {
        App = app;
        Spec = spec;
    }

    /// <summary>The app this registration belongs to. Not <c>IResourceWithParent</c>: the app waits
    /// for this resource, and Aspire forbids waiting on one's own child.</summary>
    public IResource App { get; }

    public string Project => Spec.Project;
    public string AppId => Spec.App;
    public string Stage => Spec.Stage;

    internal RegistrationSpec Spec { get; }
    internal RegistrationResult? Result { get; set; }
}
