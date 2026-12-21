using System.Globalization;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform holds keys at OpenAI. See <see cref="OpenAIUpstreamKeys"/>.</summary>
public enum OpenAIKeyMode
{
    /// <summary>One project key, the operator's, for every request (mode A). No admin key needed.</summary>
    Shared,
    /// <summary>A few service-account keys the platform mints in one project, spreads requests over, and rotates.</summary>
    Pool,
    /// <summary>One service account and key per registration (1:1, mode B), with a monthly hard spend limit that
    /// follows the registration's monthly token limit.</summary>
    PerRegistration,
    /// <summary>One OpenAI project per registration and one service account per credential, the project's model
    /// allowlist being the grant. Projects cannot be deleted, only archived.</summary>
    ProjectPerRegistration,
}

/// <summary>
/// How the platform holds keys at OpenAI: <see cref="Shared"/>, <see cref="Pool"/>, <see cref="PerRegistration"/> or
/// <see cref="ProjectPerRegistration"/>. Whatever the mode, an OpenAI key is the platform's: it is never returned to a
/// consumer (not by a credential mint, discovery, an error, a log or a header). Consumers only ever get <c>aip_</c>
/// keys. Whether a platform may hand out upstream keys is an open question for spec Draft 3 and is not implemented.
/// </summary>
public sealed record OpenAIUpstreamKeys
{
    private OpenAIUpstreamKeys(OpenAIKeyMode mode) => Mode = mode;

    /// <summary>Which of the four.</summary>
    public OpenAIKeyMode Mode { get; }

    /// <summary>Keys in a pool.</summary>
    public int PoolSize { get; private init; }

    /// <summary>A pool key older than this is replaced (the new one first). Null: only on demand
    /// (<c>POST /api/v1/admin/upstreams/{id}/rotate</c>).</summary>
    public TimeSpan? RotateEvery { get; private init; }

    /// <summary>How long a replaced pool key stays valid for requests already under way.</summary>
    public TimeSpan Grace { get; private init; } = TimeSpan.FromSeconds(60);

    /// <summary>The monthly hard spend limit in USD on each key the platform mints, when no price says otherwise.
    /// OpenAI counts it in whole US cents; the platform rounds up. Null in a pool: no limit on the keys.</summary>
    public decimal? SpendLimitUsd { get; private init; }

    /// <summary>Per-registration modes: the spend limit is the registration's <c>tokensPerMonth</c> at this price.</summary>
    public decimal? UsdPerMillionTokens { get; private init; }

    /// <summary>The operator's project key for everything (mode A).</summary>
    public static OpenAIUpstreamKeys Shared { get; } = new(OpenAIKeyMode.Shared);

    /// <summary><paramref name="size"/> service-account keys the platform mints and spreads requests over. A key at its
    /// spend limit or a rate limit is skipped until it may serve again; <paramref name="rotateEvery"/> replaces the
    /// oldest with no request failing.</summary>
    public static OpenAIUpstreamKeys Pool(int size, TimeSpan? rotateEvery = null, decimal? spendLimitUsd = null, TimeSpan? grace = null)
    {
        if (size is < 1 or > 50) throw new ArgumentOutOfRangeException(nameof(size), "A pool holds 1 to 50 keys.");
        if (rotateEvery is { } r && r < TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(rotateEvery), "Rotate at most once a minute.");
        if (grace is { } g && g < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(grace));
        return new(OpenAIKeyMode.Pool) { PoolSize = size, RotateEvery = rotateEvery, SpendLimitUsd = spendLimitUsd is { } l ? Limit(l) : null, Grace = grace ?? TimeSpan.FromSeconds(60) };
    }

    /// <summary>One service account and key per registration, deleted when its last credential is revoked and while the
    /// registration is suspended (OpenAI cannot disable a key), minted again on resume. Its monthly spend limit is the
    /// registration's monthly token limit × <paramref name="usdPerMillionTokens"/>, or <paramref name="spendLimitUsd"/>
    /// without a price.</summary>
    public static OpenAIUpstreamKeys PerRegistration(decimal? usdPerMillionTokens = null, decimal spendLimitUsd = 10.00m)
    {
        if (usdPerMillionTokens is <= 0) throw new ArgumentOutOfRangeException(nameof(usdPerMillionTokens), "A price must be positive.");
        return new(OpenAIKeyMode.PerRegistration) { UsdPerMillionTokens = usdPerMillionTokens, SpendLimitUsd = Limit(spendLimitUsd) };
    }

    /// <summary>One OpenAI project per registration (named <c>{projectName}:{project}/{app}/{stage}</c>) with the grant
    /// as its model allowlist and the registration's tokens per minute as its rate limits, and one service account
    /// per credential. A spend limit on each key only when a price or a limit is given. Each registration leaves an
    /// archived project behind: OpenAI projects cannot be deleted.</summary>
    public static OpenAIUpstreamKeys ProjectPerRegistration(decimal? usdPerMillionTokens = null, decimal? spendLimitUsd = null)
    {
        if (usdPerMillionTokens is <= 0) throw new ArgumentOutOfRangeException(nameof(usdPerMillionTokens), "A price must be positive.");
        return new(OpenAIKeyMode.ProjectPerRegistration) { UsdPerMillionTokens = usdPerMillionTokens, SpendLimitUsd = spendLimitUsd is { } l ? Limit(l) : null };
    }

    private static decimal Limit(decimal value) => value is >= 0.01m and <= 1_000_000m
        ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "A spend limit is 0.01 to 1,000,000 USD (OpenAI's minimum is one cent).");
}

/// <summary>The OpenAI models a platform offers: platform model id → OpenAI model id.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class OpenAIModelBuilder
{
    private static readonly string[] ChatProtocols = ["openai.chat", "openai.responses"];
    private static readonly string[] EmbeddingProtocols = ["openai.embeddings"];
    internal List<(string PlatformModel, string OpenAIModel, string Family, string[] Protocols)> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>A chat model, e.g. <c>Add("chat-fast", "gpt-6.1-terra")</c>. Spoken as Chat Completions and Responses
    /// unless <paramref name="protocols"/> says less. OpenAI has no Messages API. <paramref name="family"/> defaults
    /// to the OpenAI model id.</summary>
    public OpenAIModelBuilder Add(string platformModel, string openAIModel, string? family = null, string[]? protocols = null)
    {
        if (protocols?.Contains("anthropic.messages") == true)
            throw new ArgumentException("OpenAI does not serve the Anthropic Messages API.", nameof(protocols));
        return Put(platformModel, openAIModel, family, protocols is { Length: > 0 } ? protocols : ChatProtocols);
    }

    /// <summary>An embedding model, e.g. <c>Embeddings("embed", "text-embedding-3-small")</c>.</summary>
    public OpenAIModelBuilder Embeddings(string platformModel, string openAIModel, string? family = null) =>
        Put(platformModel, openAIModel, family, EmbeddingProtocols);

    /// <summary>The tier default for a role (spec §10.2 step 4).</summary>
    public OpenAIModelBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }

    private OpenAIModelBuilder Put(string platformModel, string openAIModel, string? family, string[] protocols)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(openAIModel);
        Models.Add((platformModel, openAIModel, string.IsNullOrWhiteSpace(family) ? openAIModel : family, protocols));
        return this;
    }
}

/// <summary>What <see cref="AIGatewayOpenAIExtensions.WithOpenAI(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}?, Action{OpenAIOptions}, string)"/> lets an AppHost say.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class OpenAIOptions
{
    internal List<SeatPlanBuilder> SeatPlans { get; } = [];
    internal OpenAIOrganizationResource? Organization { get; set; }

    /// <summary>Accept vendor seats on the platform's normal inference surface.</summary>
    [AspireExportIgnore(Reason = "C# seat plan builder.")]
    public OpenAIOptions SeatPlan(decimal seatPrice = 0, Action<SeatPlanBuilder>? configure = null)
    {
        if (SeatPlans.Count != 0) throw new InvalidOperationException("One SeatPlan per vendor.");
        var plan = new SeatPlanBuilder(seatPrice, "chatgpt-seat");
        configure?.Invoke(plan);
        SeatPlans.Add(plan);
        return this;
    }

    internal OpenAIModelBuilder ModelBuilder { get; } = new();

    /// <summary>An OpenAI admin key (<c>sk-admin-…</c>), a secret parameter. Needed for every mode but
    /// <see cref="OpenAIKeyMode.Shared"/>. It is organisation-wide; the platform only changes and deletes the projects
    /// and service accounts it created and recorded, and never touches users, invites, admin keys or organisation
    /// settings.</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use withAdminKey(...).")]
    public IResourceBuilder<ParameterResource>? AdminKey { get; set; }

    /// <summary>Shared (default), Pool(n), PerRegistration(...) or ProjectPerRegistration(...).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys(), pooledKeys(...), keyPerRegistration(...) and projectPerRegistration(...).")]
    public OpenAIUpstreamKeys UpstreamKeys { get; set; } = OpenAIUpstreamKeys.Shared;

    /// <summary>Pool and per-registration modes: mint in this existing project (<c>proj_…</c>) instead of one the
    /// platform creates. The platform then never changes the project's model permissions or rate limits.</summary>
    [AspireExportIgnore(Reason = "Set with inProject(...).")]
    public string? ProjectId { get; set; }

    /// <summary>The name of the project the platform creates. Default <c>aipp-{instance}-{upstream}</c>; in
    /// <see cref="OpenAIKeyMode.ProjectPerRegistration"/> the prefix of each registration's project.</summary>
    [AspireExportIgnore(Reason = "Set with withProjectName(...).")]
    public string? ProjectName { get; set; }

    /// <summary>What marks this platform's service accounts (<c>aipp-{instance}-…</c>). Default: derived from the
    /// platform's own secret, so a twin and production sharing one organisation never touch each other's.</summary>
    [AspireExportIgnore(Reason = "Set with withInstance(...).")]
    public string? Instance { get; set; }

    /// <summary>The data residency a project is created with, e.g. <c>EU_STORAGE_PROCESSING</c>. Fixed for the
    /// project's lifetime; <see cref="ApiUrl"/> must then be the matching regional one.</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public string? Residency { get; set; }

    /// <summary>Where the models run, as the catalogue declares it. Default <c>unknown</c>: nothing pins where the
    /// request is processed (spec §12.3; a <c>global</c> given here is read as <c>unknown</c>).</summary>
    [AspireExportIgnore(Reason = "C# only; polyglot AppHosts keep the default, unknown.")]
    public string[] Geography { get; set; } = ["unknown"];

    /// <summary><see cref="AIDataPlane.Full"/> (default) or <see cref="AIDataPlane.Passthrough"/>.</summary>
    [AspireExportIgnore(Reason = "Set with passthrough().")]
    public AIDataPlane DataPlane { get; set; } = AIDataPlane.Full;

    /// <summary>The API, when not <c>https://api.openai.com/v1</c> (a regional host, or a fake). The Admin API is
    /// under its <c>/organization</c> unless <see cref="AdminUrl"/> says otherwise.</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public string? ApiUrl { get; set; }

    /// <summary>Where the Admin API is (the part before <c>/organization</c>), when not <see cref="ApiUrl"/>.</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public string? AdminUrl { get; set; }

    /// <summary>Project-per-registration mode: how often usage is read per credential, in seconds. Default 60.</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public int? UsageIntervalSeconds { get; set; }

    /// <summary>The models, e.g. <c>m => m.Add("chat-fast", "gpt-6.1-terra").Embeddings("embed", "text-embedding-3-small")</c>.</summary>
    public OpenAIOptions Models(Action<OpenAIModelBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models(ModelBuilder);
        return this;
    }

    // ---- the same, for polyglot AppHosts ----

    /// <summary>The admin key (see <see cref="AdminKey"/>).</summary>
    public OpenAIOptions WithAdminKey(IResourceBuilder<ParameterResource> adminKey) { AdminKey = adminKey; return this; }
    /// <summary><see cref="OpenAIUpstreamKeys.Shared"/>.</summary>
    public OpenAIOptions SharedKeys() { UpstreamKeys = OpenAIUpstreamKeys.Shared; return this; }
    /// <summary><see cref="OpenAIUpstreamKeys.Pool"/>; <paramref name="rotateMinutes"/> 0 = only on demand,
    /// <paramref name="spendLimitUsd"/> 0 = no limit on the keys.</summary>
    public OpenAIOptions PooledKeys(int size, int rotateMinutes = 0, double spendLimitUsd = 0)
    {
        UpstreamKeys = OpenAIUpstreamKeys.Pool(size, rotateMinutes > 0 ? TimeSpan.FromMinutes(rotateMinutes) : null, spendLimitUsd > 0 ? (decimal)spendLimitUsd : null);
        return this;
    }
    /// <summary><see cref="OpenAIUpstreamKeys.PerRegistration"/>; <paramref name="usdPerMillionTokens"/> 0 = a fixed limit.</summary>
    public OpenAIOptions KeyPerRegistration(double usdPerMillionTokens = 0, double spendLimitUsd = 10.00)
    {
        UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens > 0 ? (decimal)usdPerMillionTokens : null, (decimal)spendLimitUsd);
        return this;
    }
    /// <summary><see cref="OpenAIUpstreamKeys.ProjectPerRegistration"/>.</summary>
    public OpenAIOptions ProjectPerRegistration() { UpstreamKeys = OpenAIUpstreamKeys.ProjectPerRegistration(); return this; }
    /// <summary>See <see cref="ProjectId"/>.</summary>
    public OpenAIOptions InProject(string projectId) { ProjectId = projectId; return this; }
    /// <summary>See <see cref="ProjectName"/>.</summary>
    public OpenAIOptions WithProjectName(string projectName) { ProjectName = projectName; return this; }
    /// <summary>See <see cref="Instance"/>.</summary>
    public OpenAIOptions WithInstance(string instance) { Instance = instance; return this; }
    /// <summary>The data plane forwards the bytes (<see cref="AIDataPlane.Passthrough"/>).</summary>
    public OpenAIOptions Passthrough() { DataPlane = AIDataPlane.Passthrough; return this; }
}

/// <summary>
/// OpenAI as a model source (<c>https://api.openai.com/v1</c>: Chat Completions, Responses, Embeddings), with the way
/// the platform holds OpenAI keys as a feature toggle:
/// <code>
/// ai.WithOpenAI(openAiKey, o =>
/// {
///     o.AdminKey = openAiAdminKey;
///     o.UpstreamKeys = OpenAIUpstreamKeys.PerRegistration(usdPerMillionTokens: 2.00m);
///     o.Models(m => m.Add("chat-fast", "gpt-6.1-terra")
///                    .Add("chat-big", "gpt-6.2-sol")
///                    .Embeddings("embed", "text-embedding-3-small"));
/// });
/// </code>
/// <para>The OpenAI keys are the platform's and are never returned to a consumer: a credential mint, discovery, an
/// error body, a log line or a response header carries an <c>aip_</c> key at most. Handing upstream keys out is an
/// open question for spec Draft 3 and is not implemented.</para>
/// </summary>
public static class AIGatewayOpenAIExtensions
{
    /// <summary>The OpenAI API.</summary>
    public const string ApiUrl = "https://api.openai.com/v1";

    /// <summary>
    /// Adds OpenAI as upstream <paramref name="name"/>. <paramref name="apiKey"/> is an OpenAI project key (a secret
    /// parameter): in <see cref="OpenAIKeyMode.Shared"/> mode the one every request uses; the other modes mint their
    /// own with <see cref="OpenAIOptions.AdminKey"/> and need none (pass null).
    /// </summary>
    [AspireExport("withOpenAIKeys", MethodName = "withOpenAIKeys", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithOpenAI(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource>? apiKey, Action<OpenAIOptions> configure, string name = "openai")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new OpenAIOptions();
        configure(options);
        if (options.SeatPlans.Count > 0)
        {
            gateway.AddPlans(options.SeatPlans, options.Organization);
            if (options.ModelBuilder.Models.Count == 0) return gateway;
        }
        var keys = options.UpstreamKeys ?? OpenAIUpstreamKeys.Shared;
        if (options.ModelBuilder.Models.Count == 0)
            throw new DistributedApplicationException($"Upstream '{name}' offers no models: add them with o.Models(m => m.Add(\"chat-fast\", \"gpt-6.1-terra\")).");
        if (keys.Mode == OpenAIKeyMode.Shared && apiKey is null)
            throw new DistributedApplicationException($"Upstream '{name}' uses one shared OpenAI key and needs it: WithOpenAI(builder.AddParameter(\"openai-key\", secret: true), …).");
        if (keys.Mode != OpenAIKeyMode.Shared && options.AdminKey is null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' mints its own OpenAI keys ({keys.Mode}) and needs an admin key: o.AdminKey = builder.AddParameter(\"openai-admin-key\", secret: true).");
        if (options.AdminKey is { Resource.Secret: false })
            throw new DistributedApplicationException($"The OpenAI admin key for upstream '{name}' must be a secret parameter: AddParameter(\"{options.AdminKey.Resource.Name}\", secret: true).");
        if (options.Geography is not { Length: > 0 })
            throw new DistributedApplicationException($"Upstream '{name}' needs at least one geography.");
        if (options.ProjectId is { } projectId)
        {
            if (!projectId.StartsWith("proj_", StringComparison.Ordinal) || projectId.Length < 6)
                throw new DistributedApplicationException($"ProjectId '{projectId}' on upstream '{name}' is not an OpenAI project id (proj_…).");
            if (keys.Mode == OpenAIKeyMode.ProjectPerRegistration)
                throw new DistributedApplicationException($"Upstream '{name}' makes a project per registration and cannot also use ProjectId '{projectId}'.");
            if (keys.Mode == OpenAIKeyMode.Shared)
                throw new DistributedApplicationException($"Upstream '{name}' uses the shared key; ProjectId only applies when the platform mints keys.");
        }
        if (options.UsageIntervalSeconds is < 0)
            throw new DistributedApplicationException($"UsageIntervalSeconds on upstream '{name}' cannot be negative.");

        var baseUrl = (options.ApiUrl ?? ApiUrl).TrimEnd('/');
        var geography = options.Geography;
        AIGatewayHostingExtensions.AddOpenAICompatible(gateway, name, baseUrl, apiKey, m =>
        {
            foreach (var model in options.ModelBuilder.Models)
                m.Model(model.PlatformModel, model.OpenAIModel, model.Family, geography, "declared", model.Protocols);
            foreach (var (role, model) in options.ModelBuilder.Defaults) m.Default(role, model);
        }, null, ["openai.chat", "openai.responses"]);
        if (options.DataPlane == AIDataPlane.Passthrough) gateway.WithDataPlane(name, AIDataPlane.Passthrough);

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = keys.Mode switch
            {
                OpenAIKeyMode.Pool => "pool",
                OpenAIKeyMode.PerRegistration => "registration",
                OpenAIKeyMode.ProjectPerRegistration => "project",
                _ => "shared",
            },
        };
        static string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        static string Whole(long value) => value.ToString(CultureInfo.InvariantCulture);
        if (keys.Mode == OpenAIKeyMode.Pool)
        {
            settings["poolSize"] = Whole(keys.PoolSize);
            settings["graceSeconds"] = Whole((long)keys.Grace.TotalSeconds);
            if (keys.RotateEvery is { } rotate) settings["rotateMinutes"] = Whole((long)rotate.TotalMinutes);
        }
        if (keys.SpendLimitUsd is { } limit) settings["spendLimitUsd"] = Money(limit);
        if (keys.UsdPerMillionTokens is { } price) settings["usdPerMillionTokens"] = price.ToString("0.############################", CultureInfo.InvariantCulture);   // every digit: a tiny price must not print as 0
        if (!string.IsNullOrWhiteSpace(options.ProjectId)) settings["projectId"] = options.ProjectId.Trim();
        if (!string.IsNullOrWhiteSpace(options.ProjectName)) settings["projectName"] = options.ProjectName.Trim();
        if (!string.IsNullOrWhiteSpace(options.Instance)) settings["instance"] = options.Instance.Trim();
        if (!string.IsNullOrWhiteSpace(options.Residency)) settings["residency"] = options.Residency.Trim();
        if (options.UsageIntervalSeconds is { } seconds) settings["usageIntervalSeconds"] = Whole(seconds);

        // Shared mode needs no admin key. Given anyway, the platform deletes the service accounts it made in an
        // earlier pool or registration run (same instance), so flipping back to shared strands none.
        return gateway.WithNativeKeys(name, AIGatewayOpenAIProjectsExtensions.Kind, options.AdminKey, options.AdminUrl, AINativeKeys.Mirrored, settings);
    }
}
