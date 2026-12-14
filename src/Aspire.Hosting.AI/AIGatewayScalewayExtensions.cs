using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform holds keys at Scaleway. See <see cref="ScalewayUpstreamKeys"/>.</summary>
public enum ScalewayKeyMode
{
    /// <summary>One IAM API key's secret key, the operator's, for every request.</summary>
    Shared,
    /// <summary>Several secret keys the operator keeps, requests spread over them; a key Scaleway refuses (403) is
    /// skipped for a while and the request goes to the next. A 423 or 429 is not retried on another key: its documented
    /// causes apply to every key in the Project alike.</summary>
    Pool,
}

/// <summary>
/// How the platform holds keys at Scaleway Generative APIs: <see cref="Shared"/> or <see cref="Pool"/>. Whatever the
/// mode, a Scaleway key is the platform's and never reaches a consumer; consumers only ever get <c>aip_</c> keys. A key
/// per registration is not offered: minting one takes an IAM application, a group membership and an API key, which
/// need <c>IAMApplicationManager</c> and <c>IAMGroupManager</c> on the Organization.
/// </summary>
public sealed record ScalewayUpstreamKeys
{
    private ScalewayUpstreamKeys(ScalewayKeyMode mode, IReadOnlyList<IResourceBuilder<ParameterResource>> extra) => (Mode, ExtraKeys) = (mode, extra);

    /// <summary>Which of the two.</summary>
    public ScalewayKeyMode Mode { get; }

    /// <summary>Pool: the secret keys besides the upstream's own, which is always the pool's first.</summary>
    public IReadOnlyList<IResourceBuilder<ParameterResource>> ExtraKeys { get; }

    /// <summary>The operator's key for everything.</summary>
    public static ScalewayUpstreamKeys Shared { get; } = new(ScalewayKeyMode.Shared, []);

    /// <summary>The upstream's own key plus <paramref name="extraKeys"/> (secret parameters holding the secret keys of
    /// other IAM API keys with access to the same Project).</summary>
    public static ScalewayUpstreamKeys Pool(params IResourceBuilder<ParameterResource>[] extraKeys)
    {
        ArgumentNullException.ThrowIfNull(extraKeys);
        if (extraKeys.Length == 0) throw new ArgumentException("A pool needs at least one key besides the upstream's own.", nameof(extraKeys));
        if (extraKeys.Any(k => k is null)) throw new ArgumentNullException(nameof(extraKeys));
        return new(ScalewayKeyMode.Pool, extraKeys.ToList());
    }
}

/// <summary>The Scaleway Generative APIs models a platform offers: platform model id → Scaleway model id.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class ScalewayModelBuilder
{
    private static readonly string[] ChatProtocols = ["openai.chat"];
    private static readonly string[] Allowed = ["openai.chat", "openai.responses"];
    private static readonly string[] EmbeddingProtocols = ["openai.embeddings"];
    internal List<(string PlatformModel, string ScalewayModel, string Family, string[] Protocols)> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>A chat model, e.g. <c>Add("chat-eu", "mistral-small-3.2-24b-instruct-2506")</c>. Spoken as Chat
    /// Completions; pass <c>["openai.chat", "openai.responses"]</c> for a model Scaleway also serves on Responses.
    /// Scaleway has no Anthropic Messages API. <paramref name="family"/> defaults to the model id.</summary>
    public ScalewayModelBuilder Add(string platformModel, string scalewayModel, string? family = null, string[]? protocols = null)
    {
        var p = protocols is { Length: > 0 } ? protocols : ChatProtocols;
        foreach (var protocol in p.Where(x => !Allowed.Contains(x)))
            throw new DistributedApplicationException(
                $"Platform model '{platformModel}' asks for '{protocol}', which Scaleway Generative APIs does not serve for chat models: use openai.chat and openai.responses.");
        return Put(platformModel, scalewayModel, family, p);
    }

    /// <summary>An embedding model, e.g. <c>Embeddings("embed-eu", "bge-multilingual-gemma2")</c>.</summary>
    public ScalewayModelBuilder Embeddings(string platformModel, string scalewayModel, string? family = null) =>
        Put(platformModel, scalewayModel, family, EmbeddingProtocols);

    /// <summary>The tier default for a role (spec §10.2 step 4).</summary>
    public ScalewayModelBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }

    private ScalewayModelBuilder Put(string platformModel, string scalewayModel, string? family, string[] protocols)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(scalewayModel);
        Models.Add((platformModel, scalewayModel, string.IsNullOrWhiteSpace(family) ? scalewayModel.ToLowerInvariant() : family, protocols));
        return this;
    }
}

/// <summary>What <see cref="AIGatewayScalewayExtensions.WithScaleway(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{ScalewayOptions}, string)"/> lets an AppHost say.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class ScalewayOptions
{
    internal ScalewayModelBuilder ModelBuilder { get; } = new();

    /// <summary>Shared (default) or Pool(extra keys).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys() and poolKey(...).")]
    public ScalewayUpstreamKeys UpstreamKeys { get; set; } = ScalewayUpstreamKeys.Shared;

    /// <summary>A Project id (a UUID): requests go to <c>/{project}/v1</c>, which a key whose policy is scoped to one
    /// Project needs. Unset: <c>/v1</c>, billed to the key's default Project. Not a secret, but the platform keeps it
    /// out of what it relays.</summary>
    [AspireExportIgnore(Reason = "Set with inProject(...).")]
    public string? ProjectId { get; set; }

    /// <summary>How long, in seconds, the platform waits after Scaleway answers 423 (Model Locked: no payment method,
    /// a Project rate limit or a user budget of 0): the <c>Retry-After</c> of its 503. Default 300.</summary>
    [AspireExportIgnore(Reason = "Set with lockedRetry(...).")]
    public int? LockedRetrySeconds { get; set; }

    /// <summary>How long, in seconds, a pool skips a key Scaleway refused (403). Default 600.</summary>
    [AspireExportIgnore(Reason = "Set with keyRejectedRetry(...).")]
    public int? KeyRejectedSeconds { get; set; }

    /// <summary>The service's root (the part before <c>/v1</c>), when not <c>https://api.scaleway.ai</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake Scaleway.")]
    public string? BaseUrl { get; set; }

    /// <summary>The models, e.g. <c>m => m.Add("chat-eu", "mistral-small-3.2-24b-instruct-2506").Embeddings("embed-eu", "bge-multilingual-gemma2")</c>.</summary>
    public ScalewayOptions Models(Action<ScalewayModelBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models(ModelBuilder);
        return this;
    }

    // ---- the same, for polyglot AppHosts ----

    /// <summary><see cref="ScalewayUpstreamKeys.Shared"/>.</summary>
    public ScalewayOptions SharedKeys() { UpstreamKeys = ScalewayUpstreamKeys.Shared; return this; }
    /// <summary>Adds a key to the pool (and makes it a pool).</summary>
    public ScalewayOptions PoolKey(IResourceBuilder<ParameterResource> key) { UpstreamKeys = ScalewayUpstreamKeys.Pool([.. UpstreamKeys.ExtraKeys, key]); return this; }
    /// <summary>See <see cref="ProjectId"/>.</summary>
    public ScalewayOptions InProject(string projectId) { ProjectId = projectId; return this; }
    /// <summary>See <see cref="LockedRetrySeconds"/>.</summary>
    public ScalewayOptions LockedRetry(int seconds) { LockedRetrySeconds = seconds; return this; }
    /// <summary>See <see cref="KeyRejectedSeconds"/>.</summary>
    public ScalewayOptions KeyRejectedRetry(int seconds) { KeyRejectedSeconds = seconds; return this; }
}

/// <summary>
/// Scaleway Generative APIs as a model source, with its own provider in the platform: OpenAI Chat Completions,
/// Responses and Embeddings. Every model is published with geography <c>FR</c> (<c>declared</c>): Scaleway documents its
/// Serverless models as hosted in Paris, and the platform pins nothing on the request. Scaleway reserves adding other
/// European locations with notice; re-check the geography then.
/// <code>
/// ai.WithScaleway(scalewaySecretKey, s =>
/// {
///     s.UpstreamKeys = ScalewayUpstreamKeys.Pool(secondKey);
///     s.Models(m => m.Add("chat-eu", "mistral-small-3.2-24b-instruct-2506")
///                    .Embeddings("embed-eu", "bge-multilingual-gemma2"));
/// });
/// </code>
/// <para>The Scaleway keys are the platform's: never returned to a consumer, removed by exact value from relayed
/// errors and headers. The service's rate-limit headers (<c>x-ratelimit-*</c>) describe the operator's Project and do
/// not reach the caller; neither do <c>server</c> and <c>x-request-id</c>.</para>
/// </summary>
public static class AIGatewayScalewayExtensions
{
    /// <summary>The value of <c>native.kind</c> the platform's Scaleway provider answers to.</summary>
    public const string Kind = "scaleway";

    /// <summary>The service's root; OpenAI clients use <c>{this}/v1</c> or <c>{this}/{project}/v1</c>.</summary>
    public const string ServiceUrl = "https://api.scaleway.ai";

    private static readonly Regex ModelId = new(@"^[a-z0-9][a-z0-9._:-]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Adds Scaleway Generative APIs as upstream <paramref name="name"/>. <paramref name="key"/> is the secret key of an
    /// IAM API key (a secret parameter): the one every request uses in <see cref="ScalewayKeyMode.Shared"/> mode, the
    /// pool's first in <see cref="ScalewayKeyMode.Pool"/> mode. The older
    /// <see cref="AIGatewayHostingExtensions.WithScaleway(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{AIModelCatalogBuilder}, string)"/>
    /// declares Scaleway as a plain OpenAI-compatible upstream and stays as it is: none of this provider's checks
    /// (geography, protocols, data plane), error mapping or exact-value scrubbing apply there, and its geography is
    /// whatever the AppHost declares.
    /// </summary>
    [AspireExport("withScalewayKeys", MethodName = "withScalewayKeys", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithScaleway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> key, Action<ScalewayOptions> configure, string name = "scaleway")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new ScalewayOptions();
        configure(options);
        return Add(gateway, key, options, name);
    }

    internal static IResourceBuilder<AIGatewayResource> Add(IResourceBuilder<AIGatewayResource> gateway, IResourceBuilder<ParameterResource> key,
        ScalewayOptions options, string name)
    {
        var keys = options.UpstreamKeys ?? ScalewayUpstreamKeys.Shared;
        if (options.ModelBuilder.Models.Count == 0)
            throw new DistributedApplicationException($"Upstream '{name}' offers no models: add them with s.Models(m => m.Add(\"chat-eu\", \"mistral-small-3.2-24b-instruct-2506\")).");
        foreach (var model in options.ModelBuilder.Models.Where(m => !ModelId.IsMatch(m.ScalewayModel)))
            throw new DistributedApplicationException(
                $"Platform model '{model.PlatformModel}' names '{model.ScalewayModel}', which is not a Scaleway model id: those are lower-case, e.g. mistral-small-3.2-24b-instruct-2506.");
        if (!key.Resource.Secret)
            throw new DistributedApplicationException($"The Scaleway secret key for upstream '{name}' must be a secret parameter: AddParameter(\"{key.Resource.Name}\", secret: true).");
        foreach (var extra in keys.ExtraKeys.Where(k => !k.Resource.Secret))
            throw new DistributedApplicationException($"Pool key '{extra.Resource.Name}' for upstream '{name}' must be a secret parameter: AddParameter(\"{extra.Resource.Name}\", secret: true).");
        var all = keys.ExtraKeys.Select(k => k.Resource).Prepend(key.Resource).ToList();
        if (all.Distinct().Count() != all.Count)
            throw new DistributedApplicationException($"Upstream '{name}' names the same key parameter twice in its pool.");
        if (options.LockedRetrySeconds is < 1 || options.KeyRejectedSeconds is < 1)
            throw new DistributedApplicationException($"Upstream '{name}': LockedRetrySeconds and KeyRejectedSeconds are whole seconds, at least 1.");
        if (options.ProjectId is { } project && !Guid.TryParse(project, out _))
            throw new DistributedApplicationException($"Upstream '{name}': Scaleway Project ids are UUIDs, not '{project}'.");
        var root = (options.BaseUrl ?? ServiceUrl).TrimEnd('/');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new DistributedApplicationException($"'{options.BaseUrl}' is not an absolute http(s) URL.");

        // Scaleway documents Serverless as hosted in Paris; the provider checks at start that a geography contains FR.
        string[] geography = ["FR"];
        var baseUrl = options.ProjectId is { } p ? $"{root}/{p.ToLowerInvariant()}/v1" : root + "/v1";
        gateway.WithOpenAICompatible(name, baseUrl, key, m =>
        {
            foreach (var model in options.ModelBuilder.Models)
                m.Model(model.PlatformModel, model.ScalewayModel, model.Family, geography, "declared", model.Protocols);
            foreach (var (role, model) in options.ModelBuilder.Defaults) m.Default(role, model);
        }, o => o.DataPlane = AIDataPlane.Full);   // the provider refuses passthrough at start

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = keys.Mode == ScalewayKeyMode.Pool ? "pool" : "shared",
        };
        if (options.LockedRetrySeconds is { } locked) settings["lockedRetrySeconds"] = locked.ToString(CultureInfo.InvariantCulture);
        if (options.KeyRejectedSeconds is { } rejected) settings["keyRejectedSeconds"] = rejected.ToString(CultureInfo.InvariantCulture);

        gateway.WithNativeKeys(name, Kind, adminKey: null, adminUrl: null, AINativeKeys.Mirrored, settings);
        if (keys.Mode == ScalewayKeyMode.Pool) gateway.WithNativePoolKeys(name, [.. keys.ExtraKeys]);
        return gateway;
    }

    /// <summary>
    /// Adds Scaleway Generative APIs as upstream <paramref name="name"/>, with the address, keys and Project of an
    /// <c>AddScaleway(...)</c> resource: the real service, or under <c>RunAsEmulator</c> the local emulator with its
    /// seeded keys, so the whole chain runs with no Scaleway account and no spend.
    /// <code>
    /// var scaleway = builder.AddScaleway("scaleway").RunAsEmulator();
    /// ai.WithScaleway(scaleway, s =>
    /// {
    ///     s.UpstreamKeys = ScalewayUpstreamKeys.Pool(scaleway.AddKey("pool-b"));
    ///     s.Models(m => m.Add("chat-eu", "mistral-small-3.2-24b-instruct-2506"));
    /// });
    /// </code>
    /// <para>The URL and keys are read from the resource when the platform starts, as expressions, so the platform
    /// reaches an emulator on a dynamic port and from a container. A Project id comes from the resource
    /// (<c>WithProjectId</c>); leave <see cref="ScalewayOptions.ProjectId"/> and <see cref="ScalewayOptions.BaseUrl"/>
    /// unset. The platform waits for the emulator.</para>
    /// </summary>
    [AspireExport("withScalewayResource", MethodName = "withScalewayResource", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithScaleway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ScalewayResource> scaleway, Action<ScalewayOptions> configure, string name = "scaleway")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(scaleway);
        ArgumentNullException.ThrowIfNull(configure);
        var resource = scaleway.Resource;
        var app = gateway.ApplicationBuilder;

        var options = new ScalewayOptions();
        configure(options);
        if (options.BaseUrl is not null || options.ProjectId is not null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' takes its URL and Project from Scaleway resource '{resource.Name}': leave BaseUrl and ProjectId unset (use WithProjectId on the resource).");
        // A stand-in only until the binding below takes over: the verb wants an absolute URL.
        options.BaseUrl = resource.RootUrlLiteral ?? ServiceUrl;
        Add(gateway, app.CreateResourceBuilder(resource.SecretKey), options, name);

        var upstreams = gateway.Resource.Upstreams;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator,
        // WithProjectId or AddKey came after the verb. Unknown until start: null.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var native = declared.Native!;
            var pool = native.PoolKeys?.Select(p => resource.Keys.Values.FirstOrDefault(k => k.Name == p.Name) ?? p).ToList();
            upstreams[index] = declared with
            {
                BaseUrl = resource.BaseUrlLiteral,
                AnthropicBaseUrl = null,
                AnthropicAtStart = false,
                ApiKeyParameter = resource.SecretKey.Name,
                ApiKey = resource.SecretKey,
                Native = native with { PoolKeys = pool, PoolKeyParameters = pool?.Select(p => p.Name).ToList() },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            // The real service without a Project parameter is a plain string; an emulator or a Project parameter an expression.
            BaseUrl: () => resource.Emulator is null && resource.BaseUrlLiteral is { } literal ? literal : resource.BaseUrl,
            AnthropicBaseUrl: () => null,
            AdminUrl: () => null,
            ApiKey: () => resource.SecretKey,
            AdminKey: () => null);

        app.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            Stamp();
            if (resource.Emulator is { } emulator && gateway.Resource.Emulator is { } platform)
                AIGatewayHostingExtensions.AddWait(platform, app, emulator.Runner.Resource);
            return Task.CompletedTask;
        });
        return gateway;
    }
}
