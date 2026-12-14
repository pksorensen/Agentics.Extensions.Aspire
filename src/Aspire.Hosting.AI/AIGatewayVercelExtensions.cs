using System.Text.RegularExpressions;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform holds keys at Vercel AI Gateway. See <see cref="VercelUpstreamKeys"/>.</summary>
public enum VercelKeyMode
{
    /// <summary>One AI Gateway key, the operator's, for every request.</summary>
    Shared,
    /// <summary>Several AI Gateway keys the operator keeps, requests spread over them; a key the gateway refuses (401),
    /// or whose budget is spent (402), is skipped for a while and the request goes to the next.</summary>
    Pool,
    /// <summary>One AI Gateway key per registration, minted, budgeted and deleted by the platform with a Vercel
    /// account access token (<see cref="VercelOptions.AccountToken"/>).</summary>
    PerRegistration,
}

/// <summary>
/// How the platform holds keys at Vercel AI Gateway: <see cref="Shared"/>, <see cref="Pool"/> or
/// <see cref="PerRegistration"/>. Whatever the mode, a Vercel key is the platform's: it is never returned to a
/// consumer (not by a credential mint, discovery, an error, a log or a header); consumers only ever get <c>aip_</c>
/// keys.
/// </summary>
public sealed record VercelUpstreamKeys
{
    private VercelUpstreamKeys(VercelKeyMode mode, IReadOnlyList<IResourceBuilder<ParameterResource>> extra) => (Mode, ExtraKeys) = (mode, extra);

    /// <summary>Which of the three.</summary>
    public VercelKeyMode Mode { get; }

    /// <summary>PerRegistration: with a price, each key's budget mirrors the registration's <c>tokensPerMonth</c> (a
    /// spent mirror is the registration's own limit: 429 <c>token_limit_exceeded</c>, spec §9.7). Null: every key gets
    /// <see cref="BudgetUsd"/>, an operator budget (spent: 503 <c>upstream_budget_exhausted</c>).</summary>
    public decimal? UsdPerMillionTokens { get; private init; }

    /// <summary>PerRegistration: the budget in USD of each key a month when no price is given. Vercel takes at least 1.</summary>
    public decimal BudgetUsd { get; private init; } = 10.00m;

    /// <summary>PerRegistration: how long after a mint the platform answers 503 <c>credential_not_ready</c> (spec
    /// §8.8.1 <c>readyAt</c>). Measured: a new key works at Vercel within about 1.3 s. 0–30, default 3.</summary>
    public int ReadySeconds { get; private init; } = 3;

    /// <summary>PerRegistration: how the keys the platform mints are named, before the instance: they are recognised
    /// as its own by it, and a key without it is never touched. Default <c>aipp-</c>.</summary>
    public string KeyPrefix { get; private init; } = "aipp-";

    /// <summary>Pool: the keys besides the upstream's own, which is always the pool's first.</summary>
    public IReadOnlyList<IResourceBuilder<ParameterResource>> ExtraKeys { get; }

    /// <summary>The operator's key for everything.</summary>
    public static VercelUpstreamKeys Shared { get; } = new(VercelKeyMode.Shared, []);

    /// <summary>The upstream's own key plus <paramref name="extraKeys"/> (secret parameters, AI Gateway keys of the
    /// same team, e.g. one per budget). Rotating one is the operator's: create the new key at Vercel, change the
    /// parameter, restart; the others serve meanwhile.</summary>
    public static VercelUpstreamKeys Pool(params IResourceBuilder<ParameterResource>[] extraKeys)
    {
        ArgumentNullException.ThrowIfNull(extraKeys);
        if (extraKeys.Length == 0) throw new ArgumentException("A pool needs at least one key besides the upstream's own.", nameof(extraKeys));
        if (extraKeys.Any(k => k is null)) throw new ArgumentNullException(nameof(extraKeys));
        return new(VercelKeyMode.Pool, extraKeys.ToList());
    }

    /// <summary>One AI Gateway key per registration (shared by its credentials), deleted when the last of them is
    /// revoked and while the registration is suspended, minted again on resume with what the period already spent
    /// carried over. The platform refuses a revoked or suspended credential itself at once; the delete reaches
    /// Vercel's edge 66–77 s later (measured). Needs <see cref="VercelOptions.AccountToken"/>.</summary>
    public static VercelUpstreamKeys PerRegistration(decimal? usdPerMillionTokens = null, decimal budgetUsd = 10.00m, int readySeconds = 3, string keyPrefix = "aipp-")
    {
        if (usdPerMillionTokens is <= 0) throw new ArgumentOutOfRangeException(nameof(usdPerMillionTokens), "A price must be positive.");
        if (budgetUsd < 1.00m) throw new ArgumentOutOfRangeException(nameof(budgetUsd), "Vercel takes a key budget of at least 1 USD.");
        if (readySeconds is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(readySeconds), "0 to 30 seconds (spec §8.8.1 says at most 30).");
        if (!Regex.IsMatch(keyPrefix ?? "", "^[a-z0-9][a-z0-9-]{1,23}$"))
            throw new ArgumentException("2–24 lower-case letters, digits or hyphens, e.g. aipp-.", nameof(keyPrefix));
        return new(VercelKeyMode.PerRegistration, []) { UsdPerMillionTokens = usdPerMillionTokens, BudgetUsd = budgetUsd, ReadySeconds = readySeconds, KeyPrefix = keyPrefix! };
    }
}

/// <summary>What the platform says when a model id is not in the gateway's catalogue at start.</summary>
public enum VercelUnknownModels
{
    /// <summary>The platform does not start (default).</summary>
    Error,
    /// <summary>A warning; requests for the model answer 502 until the gateway lists it.</summary>
    Warn,
}

/// <summary>The Vercel AI Gateway models a platform offers: platform model id → gateway id (<c>creator/model</c>).</summary>
[AspireExport(ExposeMethods = true)]
public sealed class VercelModelBuilder
{
    private static readonly string[] ChatProtocols = ["openai.chat", "openai.responses", "anthropic.messages"];
    private static readonly string[] EmbeddingProtocols = ["openai.embeddings"];
    internal List<(string PlatformModel, string VercelModel, string Family, string[] Protocols)> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>A chat model, e.g. <c>Add("chat-fast", "openai/gpt-5-mini")</c>. Spoken as Chat Completions, Responses
    /// and Messages unless <paramref name="protocols"/> says less. <paramref name="family"/> defaults to the part of
    /// the gateway id after the slash.</summary>
    public VercelModelBuilder Add(string platformModel, string vercelModel, string? family = null, string[]? protocols = null) =>
        Put(platformModel, vercelModel, family, protocols is { Length: > 0 } ? protocols : ChatProtocols);

    /// <summary>An embedding model, e.g. <c>Embeddings("embed", "openai/text-embedding-3-small")</c>.</summary>
    public VercelModelBuilder Embeddings(string platformModel, string vercelModel, string? family = null) =>
        Put(platformModel, vercelModel, family, EmbeddingProtocols);

    /// <summary>The tier default for a role (spec §10.2 step 4).</summary>
    public VercelModelBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }

    private VercelModelBuilder Put(string platformModel, string vercelModel, string? family, string[] protocols)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(vercelModel);
        Models.Add((platformModel, vercelModel, string.IsNullOrWhiteSpace(family) ? vercelModel[(vercelModel.LastIndexOf('/') + 1)..].ToLowerInvariant() : family, protocols));
        return this;
    }
}

/// <summary>What <see cref="AIGatewayVercelExtensions.WithVercelAIGateway(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{VercelOptions}, string)"/> lets an AppHost say.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class VercelOptions
{
    internal VercelModelBuilder ModelBuilder { get; } = new();

    /// <summary>Shared (default), Pool(extra keys) or PerRegistration(...).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys(), poolKey(...) and keyPerRegistration(...).")]
    public VercelUpstreamKeys UpstreamKeys { get; set; } = VercelUpstreamKeys.Shared;

    /// <summary>A Vercel account access token (a secret parameter; not an AI Gateway key), scoped to the gateway's team.
    /// Needed by <see cref="VercelKeyMode.PerRegistration"/>. Given in another mode, the platform still deletes the
    /// keys an earlier per-registration run of the same <see cref="Instance"/> left behind.</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use withAccountToken(...).")]
    public IResourceBuilder<ParameterResource>? AccountToken { get; set; }

    /// <summary>The name this platform puts in the keys it mints (after the key prefix), and the only keys it ever
    /// deletes. Default: derived from the platform's own secret, so a platform with a new data directory does not
    /// recognise its old keys; set it when that should not happen.</summary>
    [AspireExportIgnore(Reason = "Set with withInstance(...).")]
    public string? Instance { get; set; }

    /// <summary>The Vercel team id the keys belong to. Default: the token's one team.</summary>
    [AspireExportIgnore(Reason = "Set with withTeam(...).")]
    public string? TeamId { get; set; }

    /// <summary>The account API's root, when not <c>https://api.vercel.com</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake account API.")]
    public string? AccountApiUrl { get; set; }

    /// <summary>Send the registration id (<c>project/app/stage</c>, never a person) as <c>ai-reporting-user</c>, so
    /// Vercel's spend report can be grouped by registration. Off by default: Vercel bills each reporting write
    /// (USD 0.075 per 1,000 at the time of writing).</summary>
    [AspireExportIgnore(Reason = "Set with withAttribution().")]
    public bool Attribution { get; set; }

    /// <summary>Check every model against the gateway's catalogue when the platform starts (default on): an id the
    /// gateway does not list, a chat id that is not a language model, a pinned region or retention the model's
    /// providers do not offer stops the platform. The adopted metadata (context window, limits, price per token,
    /// availability on the account) is in the admin report, not in discovery.</summary>
    [AspireExportIgnore(Reason = "Set with withoutCatalogCheck().")]
    public bool AdoptCatalog { get; set; } = true;

    /// <summary>What an id the catalogue does not list does at start.</summary>
    [AspireExportIgnore(Reason = "Set with warnOnUnknownModels().")]
    public VercelUnknownModels UnknownModels { get; set; } = VercelUnknownModels.Error;

    /// <summary>Pin inference to one region: <c>eu</c>, <c>us</c>, <c>au</c> or <c>jp</c>. Every request carries it,
    /// and the models are published with that geography (<c>EU</c>, …). Unpinned: <c>unknown</c>.</summary>
    [AspireExportIgnore(Reason = "Set with pinRegion(...).")]
    public string? InferenceRegion { get; set; }

    /// <summary>Only providers that do not train on prompts (Vercel's <c>disallowPromptTraining</c>).</summary>
    [AspireExportIgnore(Reason = "Set with noPromptTraining().")]
    public bool DisallowPromptTraining { get; set; }

    /// <summary>Only providers with zero data retention (Vercel's <c>zeroDataRetention</c>; a paid Vercel plan).</summary>
    [AspireExportIgnore(Reason = "Set with requireZeroDataRetention().")]
    public bool ZeroDataRetention { get; set; }

    /// <summary>Ask Vercel's spend report (<c>/v1/report</c>, grouped by user) for the admin report. Off by default:
    /// it takes a Pro plan and Vercel bills each query.</summary>
    [AspireExportIgnore(Reason = "Set with withSpendReport().")]
    public bool SpendReport { get; set; }

    /// <summary>How long, in seconds, the platform waits after the gateway answers 402 (no credit left, or a key's
    /// budget spent) before it tries again: the <c>Retry-After</c> of its 503, and how long a pool skips that key.
    /// Default 300.</summary>
    [AspireExportIgnore(Reason = "Set with budgetRetry(...).")]
    public int? BudgetRetrySeconds { get; set; }

    /// <summary>How long, in seconds, a pool skips a key the gateway refused (401). Default 600.</summary>
    [AspireExportIgnore(Reason = "Set with keyRejectedRetry(...).")]
    public int? KeyRejectedSeconds { get; set; }

    /// <summary>The gateway's root (the part before <c>/v1</c>), when not <c>https://ai-gateway.vercel.sh</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake gateway.")]
    public string? BaseUrl { get; set; }

    /// <summary>The models, e.g. <c>m => m.Add("chat-fast", "openai/gpt-5-mini").Embeddings("embed", "openai/text-embedding-3-small")</c>.</summary>
    public VercelOptions Models(Action<VercelModelBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models(ModelBuilder);
        return this;
    }

    // ---- the same, for polyglot AppHosts ----

    /// <summary><see cref="VercelUpstreamKeys.Shared"/>.</summary>
    public VercelOptions SharedKeys() { UpstreamKeys = VercelUpstreamKeys.Shared; return this; }
    /// <summary><see cref="VercelUpstreamKeys.PerRegistration"/>; <paramref name="usdPerMillionTokens"/> 0 = an operator budget.</summary>
    public VercelOptions KeyPerRegistration(double usdPerMillionTokens = 0, double budgetUsd = 10.00, int readySeconds = 3, string keyPrefix = "aipp-")
    {
        UpstreamKeys = VercelUpstreamKeys.PerRegistration(usdPerMillionTokens > 0 ? (decimal)usdPerMillionTokens : null, (decimal)budgetUsd, readySeconds, keyPrefix);
        return this;
    }
    /// <summary>See <see cref="AccountToken"/>.</summary>
    public VercelOptions WithAccountToken(IResourceBuilder<ParameterResource> accountToken) { AccountToken = accountToken; return this; }
    /// <summary>See <see cref="Instance"/>.</summary>
    public VercelOptions WithInstance(string instance) { Instance = instance; return this; }
    /// <summary>See <see cref="TeamId"/>.</summary>
    public VercelOptions WithTeam(string teamId) { TeamId = teamId; return this; }
    /// <summary>Adds a key to the pool (and makes it a pool).</summary>
    public VercelOptions PoolKey(IResourceBuilder<ParameterResource> key) { UpstreamKeys = VercelUpstreamKeys.Pool([.. UpstreamKeys.ExtraKeys, key]); return this; }
    /// <summary>See <see cref="Attribution"/>.</summary>
    public VercelOptions WithAttribution() { Attribution = true; return this; }
    /// <summary>See <see cref="AdoptCatalog"/>.</summary>
    public VercelOptions WithoutCatalogCheck() { AdoptCatalog = false; return this; }
    /// <summary>See <see cref="UnknownModels"/>.</summary>
    public VercelOptions WarnOnUnknownModels() { UnknownModels = VercelUnknownModels.Warn; return this; }
    /// <summary>See <see cref="InferenceRegion"/>.</summary>
    public VercelOptions PinRegion(string region) { InferenceRegion = region; return this; }
    /// <summary>See <see cref="DisallowPromptTraining"/>.</summary>
    public VercelOptions NoPromptTraining() { DisallowPromptTraining = true; return this; }
    /// <summary>See <see cref="ZeroDataRetention"/>.</summary>
    public VercelOptions RequireZeroDataRetention() { ZeroDataRetention = true; return this; }
    /// <summary>See <see cref="SpendReport"/>.</summary>
    public VercelOptions WithSpendReport() { SpendReport = true; return this; }
    /// <summary>See <see cref="BudgetRetrySeconds"/>.</summary>
    public VercelOptions BudgetRetry(int seconds) { BudgetRetrySeconds = seconds; return this; }
    /// <summary>See <see cref="KeyRejectedSeconds"/>.</summary>
    public VercelOptions KeyRejectedRetry(int seconds) { KeyRejectedSeconds = seconds; return this; }
}

/// <summary>
/// Vercel AI Gateway as a model source, with its own provider in the platform: one key (or a pool of keys) the
/// operator keeps, hundreds of models behind it as <c>creator/model</c> ids, and the gateway's routing kept out of
/// the caller's reach.
/// <code>
/// ai.WithVercelAIGateway(vercelKey, v =>
/// {
///     v.UpstreamKeys = VercelUpstreamKeys.Pool(vercelKey2);
///     v.Attribution = true;
///     v.Models(m => m.Add("chat-fast", "openai/gpt-5-mini")
///                    .Embeddings("embed", "openai/text-embedding-3-small"));
/// });
/// </code>
/// <para>The data plane is always full: the gateway takes routing instructions from the request body
/// (<c>providerOptions.gateway</c>: fallback models, provider order, request-scoped keys), and only a platform that
/// reads the body can remove a caller's. Only <c>anthropic-version</c>, <c>anthropic-beta</c> and <c>accept</c> of
/// the caller's headers go to the gateway (it takes the model from an <c>ai-model-id</c> header). Answers lose the
/// gateway's routing metadata, its response headers, its billing members of <c>usage</c> (cost, gateway cost, BYOK
/// flag), its generation ids and anything shaped like a <c>vck_</c> key; token counts are relayed.</para>
/// <para>The Vercel keys are the platform's and are never returned to a consumer. With
/// <see cref="VercelUpstreamKeys.PerRegistration"/> the platform mints one per registration through Vercel's account
/// API, with a budget, and deletes it on revoke; that takes <see cref="VercelOptions.AccountToken"/>.</para>
/// </summary>
public static class AIGatewayVercelExtensions
{
    /// <summary>The value of <c>native.kind</c> the platform's Vercel provider answers to.</summary>
    public const string Kind = "vercel";

    /// <summary>The gateway's root; OpenAI clients use <c>{this}/v1</c>, Anthropic clients this.</summary>
    public const string GatewayUrl = "https://ai-gateway.vercel.sh";

    /// <summary>Vercel's account API, where per-registration keys are minted and deleted.</summary>
    public const string AccountApiUrl = "https://api.vercel.com";

    /// <summary>The regions Vercel's <c>inferenceRegion</c> takes.</summary>
    public static IReadOnlyList<string> Regions { get; } = ["eu", "us", "au", "jp"];

    private static readonly Regex ModelId = new(@"^[a-z0-9][a-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._:-]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Adds Vercel AI Gateway as upstream <paramref name="name"/>. <paramref name="key"/> is an AI Gateway key (a
    /// secret parameter): the one every request uses in <see cref="VercelKeyMode.Shared"/> mode, the pool's first in
    /// <see cref="VercelKeyMode.Pool"/> mode. The older
    /// <see cref="AIGatewayHostingExtensions.WithVercelAIGateway(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{AIModelCatalogBuilder}, string)"/>
    /// declares the gateway as a plain OpenAI-compatible upstream and stays as it is.
    /// </summary>
    [AspireExport("withVercelAIGatewayKeys", MethodName = "withVercelAIGatewayKeys", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithVercelAIGateway(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> key, Action<VercelOptions> configure, string name = "vercel")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new VercelOptions();
        configure(options);
        var keys = options.UpstreamKeys ?? VercelUpstreamKeys.Shared;

        if (options.ModelBuilder.Models.Count == 0)
            throw new DistributedApplicationException($"Upstream '{name}' offers no models: add them with v.Models(m => m.Add(\"chat-fast\", \"openai/gpt-5-mini\")).");
        foreach (var model in options.ModelBuilder.Models.Where(m => !ModelId.IsMatch(m.VercelModel)))
            throw new DistributedApplicationException(
                $"Platform model '{model.PlatformModel}' names '{model.VercelModel}', which is not a Vercel AI Gateway id: those are creator/model, e.g. openai/gpt-5-mini.");
        if (!key.Resource.Secret)
            throw new DistributedApplicationException($"The Vercel AI Gateway key for upstream '{name}' must be a secret parameter: AddParameter(\"{key.Resource.Name}\", secret: true).");
        foreach (var extra in keys.ExtraKeys)
        {
            if (!extra.Resource.Secret)
                throw new DistributedApplicationException($"Pool key '{extra.Resource.Name}' for upstream '{name}' must be a secret parameter: AddParameter(\"{extra.Resource.Name}\", secret: true).");
        }
        var all = keys.ExtraKeys.Select(k => k.Resource).Prepend(key.Resource).ToList();
        if (all.Distinct().Count() != all.Count)
            throw new DistributedApplicationException($"Upstream '{name}' names the same key parameter twice in its pool.");
        var region = options.InferenceRegion?.Trim().ToLowerInvariant();
        if (region is not null && !Regions.Contains(region))
            throw new DistributedApplicationException($"Upstream '{name}' pins inference region '{options.InferenceRegion}'. Vercel AI Gateway takes {string.Join(", ", Regions)}.");
        if (keys.Mode == VercelKeyMode.PerRegistration && options.AccountToken is null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' mints a Vercel key per registration and needs a Vercel account access token: v.AccountToken = builder.AddParameter(\"vercel-account-token\", secret: true).");
        if (options.AccountToken is { Resource.Secret: false })
            throw new DistributedApplicationException($"The Vercel account token for upstream '{name}' must be a secret parameter: AddParameter(\"{options.AccountToken.Resource.Name}\", secret: true).");
        if (options.AccountToken is not null && ReferenceEquals(options.AccountToken.Resource, key.Resource))
            throw new DistributedApplicationException($"Upstream '{name}': the account token and the AI Gateway key are different secrets.");
        if (options.Instance is { } inst && !Regex.IsMatch(inst.Trim(), "^[A-Za-z0-9][A-Za-z0-9.-]{0,31}$"))
            throw new DistributedApplicationException($"Upstream '{name}': instance '{inst}' must be 1–32 letters, digits, dots or hyphens.");
        if (options.AccountApiUrl is not null && !Uri.TryCreate(options.AccountApiUrl, UriKind.Absolute, out _))
            throw new DistributedApplicationException($"'{options.AccountApiUrl}' is not an absolute URL.");
        if (options.BudgetRetrySeconds is < 1 || options.KeyRejectedSeconds is < 1)
            throw new DistributedApplicationException($"Upstream '{name}': BudgetRetrySeconds and KeyRejectedSeconds are whole seconds, at least 1.");
        var root = (options.BaseUrl ?? GatewayUrl).TrimEnd('/');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new DistributedApplicationException($"'{options.BaseUrl}' is not an absolute http(s) URL.");

        // Publish what is enforced (spec §12.1, §12.3): the pinned region, else unknown.
        string[] geography = region is null ? ["unknown"] : [region.ToUpperInvariant()];
        gateway.WithOpenAICompatible(name, root + "/v1", key, m =>
        {
            foreach (var model in options.ModelBuilder.Models)
                m.Model(model.PlatformModel, model.VercelModel, model.Family, geography, "declared", model.Protocols);
            foreach (var (role, model) in options.ModelBuilder.Defaults) m.Default(role, model);
        }, o =>
        {
            o.AnthropicBaseUrl = root;
            o.DataPlane = AIDataPlane.Full;   // the provider refuses passthrough at start; say so here as well
        });

        string Flag(bool value) => value ? "true" : "false";
        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = keys.Mode switch { VercelKeyMode.Pool => "pool", VercelKeyMode.PerRegistration => "registration", _ => "shared" },
            ["attribution"] = Flag(options.Attribution),
            ["adoptCatalog"] = Flag(options.AdoptCatalog),
            ["unknownModels"] = options.UnknownModels == VercelUnknownModels.Warn ? "warn" : "error",
            ["disallowPromptTraining"] = Flag(options.DisallowPromptTraining),
            ["zeroDataRetention"] = Flag(options.ZeroDataRetention),
            ["spendReport"] = Flag(options.SpendReport),
        };
        if (region is not null) settings["inferenceRegion"] = region;
        if (options.BudgetRetrySeconds is { } budget) settings["budgetRetrySeconds"] = budget.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (options.KeyRejectedSeconds is { } rejected) settings["keyRejectedSeconds"] = rejected.ToString(System.Globalization.CultureInfo.InvariantCulture);

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (keys.Mode == VercelKeyMode.PerRegistration)
        {
            settings["keyPrefix"] = keys.KeyPrefix;
            settings["readySeconds"] = keys.ReadySeconds.ToString(inv);
            if (keys.UsdPerMillionTokens is { } price) settings["usdPerMillionTokens"] = price.ToString("0.######", inv);
            else settings["budgetUsd"] = keys.BudgetUsd.ToString("0.00", inv);
        }
        if (!string.IsNullOrWhiteSpace(options.Instance)) settings["instance"] = options.Instance.Trim();
        if (!string.IsNullOrWhiteSpace(options.TeamId)) settings["teamId"] = options.TeamId.Trim();

        gateway.WithNativeKeys(name, Kind, options.AccountToken, options.AccountToken is null ? null : (options.AccountApiUrl ?? AccountApiUrl).TrimEnd('/'), AINativeKeys.Mirrored, settings);
        // The pool's further keys: named in the catalogue, bound as their own variables at start (never in the JSON),
        // and handed to the provider as native.poolKeyVariables, the same seam every pooled provider reads.
        if (keys.Mode == VercelKeyMode.Pool) gateway.WithNativePoolKeys(name, [.. keys.ExtraKeys]);
        return gateway;
    }
}
