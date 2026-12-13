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
}

/// <summary>
/// How the platform holds keys at Vercel AI Gateway: <see cref="Shared"/> or <see cref="Pool"/>. Whatever the mode,
/// a Vercel key is the platform's: it is never returned to a consumer (not by a credential mint, discovery, an error,
/// a log or a header); consumers only ever get <c>aip_</c> keys. A key per registration is not offered: minting AI
/// Gateway keys takes a Vercel account access token (<c>api.vercel.com/v1/api-keys</c>), which an AI Gateway key is
/// not. Whether a platform may hand out upstream keys is an open question for spec Draft 3 and is not implemented.
/// </summary>
public sealed record VercelUpstreamKeys
{
    private VercelUpstreamKeys(VercelKeyMode mode, IReadOnlyList<IResourceBuilder<ParameterResource>> extra) => (Mode, ExtraKeys) = (mode, extra);

    /// <summary>Which of the two.</summary>
    public VercelKeyMode Mode { get; }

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

    /// <summary>Shared (default) or Pool(extra keys).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys() and poolKey(...).")]
    public VercelUpstreamKeys UpstreamKeys { get; set; } = VercelUpstreamKeys.Shared;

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
    /// and the models are published with that geography (<c>EU</c>, …). Unpinned: <c>global</c>.</summary>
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
/// <para>The Vercel keys are the platform's and are never returned to a consumer. Handing upstream keys out is an
/// open question for spec Draft 3 and is not implemented.</para>
/// </summary>
public static class AIGatewayVercelExtensions
{
    /// <summary>The value of <c>native.kind</c> the platform's Vercel provider answers to.</summary>
    public const string Kind = "vercel";

    /// <summary>The gateway's root; OpenAI clients use <c>{this}/v1</c>, Anthropic clients this.</summary>
    public const string GatewayUrl = "https://ai-gateway.vercel.sh";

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
        if (options.BudgetRetrySeconds is < 1 || options.KeyRejectedSeconds is < 1)
            throw new DistributedApplicationException($"Upstream '{name}': BudgetRetrySeconds and KeyRejectedSeconds are whole seconds, at least 1.");
        var root = (options.BaseUrl ?? GatewayUrl).TrimEnd('/');
        if (!Uri.TryCreate(root, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new DistributedApplicationException($"'{options.BaseUrl}' is not an absolute http(s) URL.");

        // Publish what is enforced (spec §12.1): the pinned region, else global.
        string[] geography = region is null ? ["global"] : [region.ToUpperInvariant()];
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
            ["upstreamKeys"] = keys.Mode == VercelKeyMode.Pool ? "pool" : "shared",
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

        gateway.WithNativeKeys(name, Kind, adminKey: null, adminUrl: null, AINativeKeys.Mirrored, settings);
        if (keys.Mode == VercelKeyMode.Pool)
        {
            // The pool's further keys: named in the catalogue, bound as their own variables at start (never in the JSON).
            var upstreams = gateway.Resource.Upstreams;
            var index = upstreams.FindIndex(u => u.Id == name);
            upstreams[index] = upstreams[index] with
            {
                Native = upstreams[index].Native! with
                {
                    PoolKeyParameters = keys.ExtraKeys.Select(k => k.Resource.Name).ToList(),
                    PoolKeys = keys.ExtraKeys.Select(k => k.Resource).ToList(),
                },
            };
        }
        return gateway;
    }
}
