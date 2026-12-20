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
    /// <summary>One IAM application and API key per registration, minted with an admin key. See
    /// <see cref="ScalewayUpstreamKeys.PerRegistration"/>.</summary>
    PerRegistration,
}

/// <summary>
/// How the platform holds keys at Scaleway Generative APIs: <see cref="Shared"/>, <see cref="Pool"/> or
/// <see cref="PerRegistration"/>. Whatever the mode, a Scaleway key is the platform's and never reaches a consumer;
/// consumers only ever get <c>aip_</c> keys.
/// </summary>
public sealed record ScalewayUpstreamKeys
{
    private ScalewayUpstreamKeys(ScalewayKeyMode mode, IReadOnlyList<IResourceBuilder<ParameterResource>> extra) => (Mode, ExtraKeys) = (mode, extra);

    /// <summary>Which of the three.</summary>
    public ScalewayKeyMode Mode { get; }

    /// <summary>Pool: the secret keys besides the upstream's own, which is always the pool's first.</summary>
    public IReadOnlyList<IResourceBuilder<ParameterResource>> ExtraKeys { get; }

    /// <summary>PerRegistration: how long after a mint the platform answers 503 <c>credential_not_ready</c> (spec
    /// §8.8.1). Measured 2026-12-14: a new key answered on its first call, 0.2–0.6 s after the mint.</summary>
    public int ReadySeconds { get; private init; } = 1;

    /// <summary>PerRegistration: how the IAM applications the platform makes are named, before the instance: they are
    /// recognised by it, and nothing else is ever touched.</summary>
    public string KeyPrefix { get; private init; } = "aipp-";

    /// <summary>PerRegistration: how long a minted key lives before Scaleway expires it, in hours. Null: the
    /// Organization's maximum (one year by default); the platform mints a new key when one has expired.</summary>
    public int? KeyLifetimeHours { get; private init; }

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

    /// <summary>
    /// One IAM application and API key per registration, minted with <see cref="ScalewayOptions.AdminKey"/> (an IAM
    /// API key with <c>IAMManager</c> on the Organization). The applications join one group whose one policy grants
    /// <c>GenerativeApisModelAccess</c> on the Project, which is required (<see cref="ScalewayOptions.ProjectId"/> or
    /// the resource's <c>WithProjectId</c>). <b>Scaleway has no spending cap per key</b>: the platform's own limits are
    /// the only cap per registration. Revoking deletes the application; the platform refuses at once, while Scaleway
    /// keeps answering the deleted key for about a minute (measured).
    /// </summary>
    /// <param name="readySeconds">Seconds before the platform presents a new key: 0 to 30, default 1.</param>
    /// <param name="keyPrefix">The start of every IAM name the platform makes: 2–24 lowercase letters, digits or hyphens.</param>
    /// <param name="keyLifetimeHours">A key's lifetime; null for the Organization's maximum.</param>
    public static ScalewayUpstreamKeys PerRegistration(int readySeconds = 1, string keyPrefix = "aipp-", int? keyLifetimeHours = null)
    {
        if (readySeconds is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(readySeconds), "0 to 30 seconds (spec §8.8.1 says at most 30).");
        if (keyPrefix is null || !Regex.IsMatch(keyPrefix, "^[a-z0-9][a-z0-9-]{1,23}$"))
            throw new ArgumentException("2–24 lowercase letters, digits or hyphens.", nameof(keyPrefix));
        if (keyLifetimeHours is < 1 or > 24 * 366) throw new ArgumentOutOfRangeException(nameof(keyLifetimeHours), "1 hour to one year.");
        return new(ScalewayKeyMode.PerRegistration, []) { ReadySeconds = readySeconds, KeyPrefix = keyPrefix, KeyLifetimeHours = keyLifetimeHours };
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

    /// <summary>Shared (default), Pool(extra keys) or PerRegistration(...).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys(), poolKey(...) and keyPerRegistration(...).")]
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

    /// <summary>An IAM API key's secret key (a secret parameter) that may manage IAM in the Organization (measured with
    /// <c>IAMManager</c>; narrower permission sets are untested). Needed by <see cref="ScalewayKeyMode.PerRegistration"/>.
    /// Given in another mode, the platform still deletes what an earlier per-registration run of the same
    /// <see cref="Instance"/> left behind. Never the data plane's key.</summary>
    [AspireExportIgnore(Reason = "Set with withAdminKey(...).")]
    public IResourceBuilder<ParameterResource>? AdminKey { get; set; }

    /// <summary>The Organization's id. Unset: read from the Project with the admin key.</summary>
    [AspireExportIgnore(Reason = "Set with inOrganization(...).")]
    public string? OrganizationId { get; set; }

    /// <summary>Which platform made an IAM application: part of every name, so two platforms (or a test and
    /// production) in one Organization never touch each other's. Default: derived from the platform's own secret.</summary>
    [AspireExportIgnore(Reason = "Set with withInstance(...).")]
    public string? Instance { get; set; }

    /// <summary>The IAM API's root, when not <c>https://api.scaleway.com</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake Scaleway.")]
    public string? AdminApiUrl { get; set; }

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
    /// <summary><see cref="ScalewayUpstreamKeys.PerRegistration"/>; <paramref name="keyLifetimeHours"/> 0 = the Organization's maximum.</summary>
    public ScalewayOptions KeyPerRegistration(int readySeconds = 1, string keyPrefix = "aipp-", int keyLifetimeHours = 0)
    {
        UpstreamKeys = ScalewayUpstreamKeys.PerRegistration(readySeconds, keyPrefix, keyLifetimeHours > 0 ? keyLifetimeHours : null);
        return this;
    }
    /// <summary>See <see cref="AdminKey"/>.</summary>
    public ScalewayOptions WithAdminKey(IResourceBuilder<ParameterResource> adminKey) { AdminKey = adminKey; return this; }
    /// <summary>See <see cref="OrganizationId"/>.</summary>
    public ScalewayOptions InOrganization(string organizationId) { OrganizationId = organizationId; return this; }
    /// <summary>See <see cref="Instance"/>.</summary>
    public ScalewayOptions WithInstance(string instance) { Instance = instance; return this; }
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

    /// <summary>The IAM and Account APIs' root.</summary>
    public const string AdminApiUrl = "https://api.scaleway.com";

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
        ScalewayOptions options, string name, bool projectFromResource = false)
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
        if (keys.Mode == ScalewayKeyMode.PerRegistration && options.AdminKey is null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' mints a Scaleway key per registration and needs an IAM admin key: s.AdminKey = builder.AddParameter(\"scaleway-admin-secret-key\", secret: true).");
        if (keys.Mode == ScalewayKeyMode.PerRegistration && options.ProjectId is null && !projectFromResource)
            throw new DistributedApplicationException(
                $"Upstream '{name}' mints a Scaleway key per registration and needs the Project the keys may use: s.ProjectId = \"…\" (or WithProjectId on the resource).");
        if (options.AdminKey is { Resource.Secret: false })
            throw new DistributedApplicationException($"The Scaleway admin key for upstream '{name}' must be a secret parameter: AddParameter(\"{options.AdminKey.Resource.Name}\", secret: true).");
        if (options.AdminKey is not null && all.Contains(options.AdminKey.Resource))
            throw new DistributedApplicationException($"Upstream '{name}': the IAM admin key and the data plane's keys are different secrets.");
        if (options.Instance is { } inst && !Regex.IsMatch(inst.Trim(), "^[A-Za-z0-9][A-Za-z0-9.-]{0,31}$"))
            throw new DistributedApplicationException($"Upstream '{name}': instance '{inst}' must be 1–32 letters, digits, dots or hyphens.");
        if (options.OrganizationId is { } org && !Guid.TryParse(org, out _))
            throw new DistributedApplicationException($"Upstream '{name}': Scaleway Organization ids are UUIDs, not '{org}'.");
        if (options.AdminApiUrl is not null && !Uri.TryCreate(options.AdminApiUrl, UriKind.Absolute, out _))
            throw new DistributedApplicationException($"'{options.AdminApiUrl}' is not an absolute URL.");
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
            ["upstreamKeys"] = keys.Mode switch { ScalewayKeyMode.Pool => "pool", ScalewayKeyMode.PerRegistration => "registration", _ => "shared" },
        };
        if (options.LockedRetrySeconds is { } locked) settings["lockedRetrySeconds"] = locked.ToString(CultureInfo.InvariantCulture);
        if (options.KeyRejectedSeconds is { } rejected) settings["keyRejectedSeconds"] = rejected.ToString(CultureInfo.InvariantCulture);
        if (keys.Mode == ScalewayKeyMode.PerRegistration)
        {
            settings["keyPrefix"] = keys.KeyPrefix;
            settings["readySeconds"] = keys.ReadySeconds.ToString(CultureInfo.InvariantCulture);
            if (keys.KeyLifetimeHours is { } hours) settings["keyLifetimeHours"] = hours.ToString(CultureInfo.InvariantCulture);
        }
        if (!string.IsNullOrWhiteSpace(options.Instance)) settings["instance"] = options.Instance.Trim();
        if (options.OrganizationId is { } organization) settings["organizationId"] = organization.ToLowerInvariant();

        gateway.WithNativeKeys(name, Kind, options.AdminKey, options.AdminKey is null ? null : (options.AdminApiUrl ?? AdminApiUrl).TrimEnd('/'),
            AINativeKeys.Mirrored, settings);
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
    /// <para>Per registration, the admin key is the resource's (<c>AddAdminKey</c>), added when missing; under
    /// <c>RunAsEmulator</c> it is seeded into the emulator's IAM API, so minting, readiness, revocation and reconcile
    /// all run locally.</para>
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
        if (options.BaseUrl is not null || options.ProjectId is not null || options.AdminApiUrl is not null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' takes its URLs and Project from Scaleway resource '{resource.Name}': leave BaseUrl, AdminApiUrl and ProjectId unset (use WithProjectId on the resource).");
        var perRegistration = (options.UpstreamKeys ?? ScalewayUpstreamKeys.Shared).Mode == ScalewayKeyMode.PerRegistration;
        // The admin key: the options' own, else the resource's; per registration without either, the resource gets one.
        var ownAdmin = options.AdminKey;
        if (options.AdminKey is null && (options.UpstreamKeys ?? ScalewayUpstreamKeys.Shared).Mode == ScalewayKeyMode.PerRegistration && resource.AdminKey is null)
            scaleway.AddAdminKey();
        if (options.AdminKey is null && resource.AdminKey is { } adminKey) options.AdminKey = app.CreateResourceBuilder(adminKey);
        if (options.AdminKey is not null) options.AdminApiUrl = resource.AdminRootUrlLiteral ?? ScalewayResource.RealAdminRootUrl;
        // A stand-in only until the binding below takes over: the verb wants an absolute URL.
        options.BaseUrl = resource.RootUrlLiteral ?? ServiceUrl;
        // The Project is checked before start: WithProjectId may come after this verb.
        Add(gateway, app.CreateResourceBuilder(resource.SecretKey), options, name, projectFromResource: true);
        var withAdmin = options.AdminKey is not null;
        ParameterResource? Admin() => withAdmin ? ownAdmin?.Resource ?? resource.AdminKey : null;

        var upstreams = gateway.Resource.Upstreams;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator,
        // WithProjectId or AddKey came after the verb. Unknown until start: null.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var native = declared.Native!;
            var pool = native.PoolKeys?.Select(p => resource.Keys.Values.FirstOrDefault(k => k.Name == p.Name) ?? p).ToList();
            var admin = Admin();
            upstreams[index] = declared with
            {
                BaseUrl = resource.BaseUrlLiteral,
                AnthropicBaseUrl = null,
                AnthropicAtStart = false,
                ApiKeyParameter = resource.SecretKey.Name,
                ApiKey = resource.SecretKey,
                Native = native with
                {
                    PoolKeys = pool, PoolKeyParameters = pool?.Select(p => p.Name).ToList(),
                    AdminUrl = admin is null ? null : resource.AdminRootUrlLiteral?.TrimEnd('/'), AdminKeyParameter = admin?.Name, AdminKey = admin,
                },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            // The real service without a Project parameter is a plain string; a Project parameter an expression. An
            // emulator goes in by its endpoint, never by a pinned localhost URL: a platform in a container resolves the
            // endpoint to the emulator's address on the container network, and could not reach localhost.
            BaseUrl: () => resource.Emulator is { } e
                ? resource.ProjectId is { } project ? ReferenceExpression.Create($"{e.Endpoint}/{project}/v1") : ReferenceExpression.Create($"{e.Endpoint}/v1")
                : resource.BaseUrlLiteral is { } literal ? literal : resource.BaseUrl,
            AnthropicBaseUrl: () => null,
            AdminUrl: () => Admin() is null ? null : resource.Emulator is { } e ? ReferenceExpression.Create($"{e.Endpoint}") : (object)ScalewayResource.RealAdminRootUrl,
            ApiKey: () => resource.SecretKey,
            AdminKey: () => Admin());

        app.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            if (perRegistration && resource.ProjectId is null)
                throw new DistributedApplicationException(
                    $"Upstream '{name}' mints a Scaleway key per registration and needs the Project the keys may use: call WithProjectId() on Scaleway resource '{resource.Name}'.");
            Stamp();
            if (resource.Emulator is { } emulator && gateway.Resource.Emulator is { } platform)
                AIGatewayHostingExtensions.AddWait(platform, app, emulator.Runner.Resource);
            return Task.CompletedTask;
        });
        return gateway;
    }
}
