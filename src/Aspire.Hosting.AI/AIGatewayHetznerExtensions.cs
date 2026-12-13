using System.Globalization;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform holds keys at Hetzner. See <see cref="HetznerUpstreamKeys"/>.</summary>
public enum HetznerKeyMode
{
    /// <summary>One inference token, the operator's, for every request (mode A). No Hetzner API token needed.</summary>
    Shared,
    /// <summary>A few inference tokens the platform mints, spreads requests over, and rotates.</summary>
    Pool,
    /// <summary>One inference token per registration (1:1, mode B), its cost cap following the registration's
    /// monthly limit. Hetzner allows 20 inference tokens per account unless support raises it.</summary>
    PerRegistration,
}

/// <summary>
/// How the platform holds keys at Hetzner: <see cref="Shared"/>, <see cref="Pool"/> or <see cref="PerRegistration"/>.
/// Whatever the mode, a Hetzner key is the platform's: it is never returned to a consumer (not by a credential
/// mint, discovery, an error, a log or a header). Consumers only ever get <c>aip_</c> keys. Whether a platform may
/// hand out upstream keys is an open question for spec Draft 3 and is not implemented.
/// </summary>
public sealed record HetznerUpstreamKeys
{
    private HetznerUpstreamKeys(HetznerKeyMode mode) => Mode = mode;

    /// <summary>Which of the three.</summary>
    public HetznerKeyMode Mode { get; }

    /// <summary>Tokens in a pool.</summary>
    public int PoolSize { get; private init; }

    /// <summary>A pool token older than this is replaced (the new one first). Null: only on demand
    /// (<c>POST /api/v1/admin/upstreams/{id}/rotate</c>).</summary>
    public TimeSpan? RotateEvery { get; private init; }

    /// <summary>How long a replaced pool token stays valid for requests already under way.</summary>
    public TimeSpan Grace { get; private init; } = TimeSpan.FromSeconds(60);

    /// <summary>The monthly cost cap in EUR of each pool token, or of each registration token when
    /// <see cref="EurPerMillionTokens"/> is not given. Hetzner accepts 1.00–20000.00; the platform clamps.</summary>
    public decimal CostCap { get; private init; } = 10.00m;

    /// <summary>Registration mode: the cap is the registration's <c>tokensPerMonth</c> at this price.</summary>
    public decimal? EurPerMillionTokens { get; private init; }

    /// <summary>The operator's inference token for everything (mode A).</summary>
    public static HetznerUpstreamKeys Shared { get; } = new(HetznerKeyMode.Shared);

    /// <summary><paramref name="size"/> tokens the platform mints and spreads requests over. A token that hits its
    /// cap or a rate limit is skipped until it may serve again; <paramref name="rotateEvery"/> replaces the oldest
    /// with no request failing.</summary>
    public static HetznerUpstreamKeys Pool(int size, TimeSpan? rotateEvery = null, decimal costCap = 10.00m, TimeSpan? grace = null)
    {
        if (size is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(size), "A pool holds 1 to 20 tokens (Hetzner's account limit is 20).");
        if (rotateEvery is { } r && r < TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(rotateEvery), "Rotate at most once a minute.");
        if (grace is { } g && g < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(grace));
        return new(HetznerKeyMode.Pool) { PoolSize = size, RotateEvery = rotateEvery, CostCap = Cap(costCap), Grace = grace ?? TimeSpan.FromSeconds(60) };
    }

    /// <summary>One token per registration, deleted when its last credential is revoked and while the registration
    /// is suspended (Hetzner cannot pause a token), minted again on resume. Its cap is the registration's monthly
    /// token limit × <paramref name="eurPerMillionTokens"/>, or <paramref name="costCap"/> without a price.</summary>
    public static HetznerUpstreamKeys PerRegistration(decimal? eurPerMillionTokens = null, decimal costCap = 10.00m)
    {
        if (eurPerMillionTokens is <= 0) throw new ArgumentOutOfRangeException(nameof(eurPerMillionTokens), "A price must be positive.");
        return new(HetznerKeyMode.PerRegistration) { EurPerMillionTokens = eurPerMillionTokens, CostCap = Cap(costCap) };
    }

    private static decimal Cap(decimal value) => value is >= 1.00m and <= 20000.00m
        ? value
        : throw new ArgumentOutOfRangeException(nameof(value), "Hetzner accepts a cost cap of 1.00 to 20000.00 EUR.");
}

/// <summary>The Hetzner models a platform offers: platform model id → Hetzner model id.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class HetznerModelBuilder
{
    private static readonly string[] ChatProtocols = ["openai.chat", "openai.responses", "anthropic.messages"];
    private static readonly string[] EmbeddingProtocols = ["openai.embeddings"];
    internal List<(string PlatformModel, string HetznerModel, string Family, string[] Protocols)> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>A chat model, e.g. <c>Add("chat-eu", "zai-org/GLM-5.3-Flash")</c>. Spoken as Chat Completions, Responses
    /// and Messages unless <paramref name="protocols"/> says less. <paramref name="family"/> defaults to the part
    /// of the Hetzner id after the slash, lower-cased.</summary>
    public HetznerModelBuilder Add(string platformModel, string hetznerModel, string? family = null, string[]? protocols = null) =>
        Put(platformModel, hetznerModel, family, protocols is { Length: > 0 } ? protocols : ChatProtocols);

    /// <summary>An embedding model, e.g. <c>Embeddings("embed-eu", "BAAI/bge-m3")</c>: <c>POST /openai/v1/embeddings</c>.</summary>
    public HetznerModelBuilder Embeddings(string platformModel, string hetznerModel, string? family = null) =>
        Put(platformModel, hetznerModel, family, EmbeddingProtocols);

    /// <summary>The tier default for a role (spec §10.2 step 4).</summary>
    public HetznerModelBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }

    private HetznerModelBuilder Put(string platformModel, string hetznerModel, string? family, string[] protocols)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(hetznerModel);
        Models.Add((platformModel, hetznerModel, string.IsNullOrWhiteSpace(family) ? hetznerModel[(hetznerModel.LastIndexOf('/') + 1)..].ToLowerInvariant() : family, protocols));
        return this;
    }
}

/// <summary>What <see cref="AIGatewayHetznerExtensions.WithHetzner(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{HetznerOptions}, string)"/> lets an AppHost say.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class HetznerOptions
{
    internal HetznerModelBuilder ModelBuilder { get; } = new();

    /// <summary>A Hetzner (Console) API token with read/write access to the project, a secret parameter. Needed for
    /// <see cref="HetznerKeyMode.Pool"/> and <see cref="HetznerKeyMode.PerRegistration"/>, where the platform mints
    /// inference tokens. The platform only lists, changes and deletes tokens that carry its own labels.</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use withApiToken(...).")]
    public IResourceBuilder<ParameterResource>? ApiToken { get; set; }

    /// <summary>Shared (default), Pool(n) or PerRegistration(...).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys(), pooledKeys(...) and keyPerRegistration(...).")]
    public HetznerUpstreamKeys UpstreamKeys { get; set; } = HetznerUpstreamKeys.Shared;

    /// <summary>Where the models run: <c>EU</c> (Hetzner's own data centres in Germany and Finland).</summary>
    [AspireExportIgnore(Reason = "C# only; polyglot AppHosts keep the default, EU.")]
    public string[] Geography { get; set; } = ["EU"];

    /// <summary><see cref="AIDataPlane.Full"/> (default) or <see cref="AIDataPlane.Passthrough"/>.</summary>
    [AspireExportIgnore(Reason = "Set with passthrough().")]
    public AIDataPlane DataPlane { get; set; } = AIDataPlane.Full;

    /// <summary>Extra labels on every token the platform mints, e.g. <c>purpose=demo</c>.</summary>
    [AspireExportIgnore(Reason = "Set with label(...).")]
    public Dictionary<string, string> Labels { get; } = new(StringComparer.Ordinal);

    /// <summary>The <c>aip-platform</c> label that marks this platform's tokens. Default: derived from the platform's
    /// own secret, so a twin and production sharing one Hetzner project never touch each other's tokens.</summary>
    [AspireExportIgnore(Reason = "Set with withInstance(...).")]
    public string? Instance { get; set; }

    /// <summary>The Hetzner API, when not <c>https://api.hetzner.com/v1</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake Hetzner.")]
    public string? ApiUrl { get; set; }

    /// <summary>The Inference API (the part before <c>/v1/chat/completions</c>), when not <c>https://inference.hetzner.com</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake Hetzner.")]
    public string? InferenceUrl { get; set; }

    /// <summary>The models, e.g. <c>m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash").Embeddings("embed-eu", "BAAI/bge-m3")</c>.</summary>
    public HetznerOptions Models(Action<HetznerModelBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models(ModelBuilder);
        return this;
    }

    // ---- the same, for polyglot AppHosts ----

    /// <summary>The Hetzner API token (see <see cref="ApiToken"/>).</summary>
    public HetznerOptions WithApiToken(IResourceBuilder<ParameterResource> apiToken) { ApiToken = apiToken; return this; }
    /// <summary><see cref="HetznerUpstreamKeys.Shared"/>.</summary>
    public HetznerOptions SharedKeys() { UpstreamKeys = HetznerUpstreamKeys.Shared; return this; }
    /// <summary><see cref="HetznerUpstreamKeys.Pool"/>; <paramref name="rotateMinutes"/> 0 = only on demand.</summary>
    public HetznerOptions PooledKeys(int size, int rotateMinutes = 0, double costCap = 10.00)
    {
        UpstreamKeys = HetznerUpstreamKeys.Pool(size, rotateMinutes > 0 ? TimeSpan.FromMinutes(rotateMinutes) : null, (decimal)costCap);
        return this;
    }
    /// <summary><see cref="HetznerUpstreamKeys.PerRegistration"/>; <paramref name="eurPerMillionTokens"/> 0 = a fixed cap.</summary>
    public HetznerOptions KeyPerRegistration(double eurPerMillionTokens = 0, double costCap = 10.00)
    {
        UpstreamKeys = HetznerUpstreamKeys.PerRegistration(eurPerMillionTokens > 0 ? (decimal)eurPerMillionTokens : null, (decimal)costCap);
        return this;
    }
    /// <summary>A label on every token the platform mints.</summary>
    public HetznerOptions Label(string key, string value) { Labels[key] = value; return this; }
    /// <summary>The data plane forwards the bytes (<see cref="AIDataPlane.Passthrough"/>).</summary>
    public HetznerOptions Passthrough() { DataPlane = AIDataPlane.Passthrough; return this; }
    /// <summary>See <see cref="Instance"/>.</summary>
    public HetznerOptions WithInstance(string instance) { Instance = instance; return this; }
}

/// <summary>
/// Hetzner as a model source: the Inference API (<c>https://inference.hetzner.com</c>, OpenAI Chat Completions,
/// Responses and Embeddings, and the Anthropic Messages API, in Hetzner's own EU data centres), and its inference
/// tokens as the platform's upstream keys.
/// <code>
/// ai.WithHetzner(hetznerKey, h =>
/// {
///     h.ApiToken = hetznerApi;
///     h.UpstreamKeys = HetznerUpstreamKeys.Pool(2);
///     h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")
///                    .Add("chat-de", "Aleph-Alpha/Kolibri-1")
///                    .Embeddings("embed-eu", "BAAI/bge-m3"));
/// });
/// </code>
/// <para>The Hetzner keys are the platform's and are never returned to a consumer: a credential mint, discovery,
/// an error body, a log line or a response header carries an <c>aip_</c> key at most. Handing upstream keys out
/// is an open question for spec Draft 3 and is not implemented.</para>
/// </summary>
public static class AIGatewayHetznerExtensions
{
    /// <summary>The value of <c>native.kind</c> the platform's Hetzner provider answers to.</summary>
    public const string Kind = "hetzner";

    /// <summary>The Inference API's root; OpenAI clients use <c>{this}/v1</c>, Anthropic clients this.</summary>
    public const string InferenceUrl = "https://inference.hetzner.com";

    /// <summary>
    /// Adds Hetzner as upstream <paramref name="name"/>. <paramref name="inferenceKey"/> is an inference token (a
    /// secret parameter): in <see cref="HetznerKeyMode.Shared"/> mode the one every request uses; the other modes
    /// mint their own with <see cref="HetznerOptions.ApiToken"/>.
    /// </summary>
    [AspireExport("withHetznerKeys", MethodName = "withHetznerKeys", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithHetzner(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> inferenceKey, Action<HetznerOptions> configure, string name = "hetzner")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(configure);
        var options = new HetznerOptions();
        configure(options);
        var keys = options.UpstreamKeys ?? HetznerUpstreamKeys.Shared;
        if (options.ModelBuilder.Models.Count == 0)
            throw new DistributedApplicationException($"Upstream '{name}' offers no models: add them with h.Models(m => m.Add(\"chat-eu\", \"zai-org/GLM-5.3-Flash\")).");
        if (keys.Mode != HetznerKeyMode.Shared && options.ApiToken is null)
            throw new DistributedApplicationException(
                $"Upstream '{name}' mints its own inference tokens ({keys.Mode}) and needs a Hetzner API token: h.ApiToken = builder.AddParameter(\"hetzner-api-token\", secret: true).");
        if (options.ApiToken is { Resource.Secret: false })
            throw new DistributedApplicationException($"The Hetzner API token for upstream '{name}' must be a secret parameter: AddParameter(\"{options.ApiToken.Resource.Name}\", secret: true).");
        if (options.Geography is not { Length: > 0 })
            throw new DistributedApplicationException($"Upstream '{name}' needs at least one geography.");
        foreach (var (key, value) in options.Labels)
        {
            if (key.StartsWith("aip-", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(key) || key.Contains('=') || key.Contains(',') || value.Contains(','))
                throw new DistributedApplicationException($"Label '{key}' on upstream '{name}' is not allowed: aip-* is the platform's own, and keys and values cannot hold ',' or '='.");
            // Hetzner refuses a token whose label key breaks its syntax; found here, not at the first mint.
            if (!IsHetznerLabelKey(key))
                throw new DistributedApplicationException(
                    $"Label key '{key}' on upstream '{name}' is not one Hetzner accepts: an optional DNS-subdomain prefix and '/', then a name of at most 63 characters of [A-Za-z0-9._-] that begins and ends alphanumeric; hetzner.cloud/ is reserved.");
        }

        var root = (options.InferenceUrl ?? InferenceUrl).TrimEnd('/');
        var geography = options.Geography;
        gateway.WithOpenAICompatible(name, root + "/v1", inferenceKey, m =>
        {
            foreach (var model in options.ModelBuilder.Models)
                m.Model(model.PlatformModel, model.HetznerModel, model.Family, geography, "declared", model.Protocols);
            foreach (var (role, model) in options.ModelBuilder.Defaults) m.Default(role, model);
        }, o =>
        {
            o.AnthropicBaseUrl = root;
            o.DataPlane = options.DataPlane;
            // The serving stack names itself in these; they are not the caller's business (spec §9.8).
            o.UpstreamOnlyHeaders.Add("x-llm-d-");
        });

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = keys.Mode switch { HetznerKeyMode.Pool => "pool", HetznerKeyMode.PerRegistration => "registration", _ => "shared" },
        };
        string Money(decimal value) => value.ToString("0.00", CultureInfo.InvariantCulture);
        if (keys.Mode == HetznerKeyMode.Pool)
        {
            settings["poolSize"] = keys.PoolSize.ToString(CultureInfo.InvariantCulture);
            settings["costCap"] = Money(keys.CostCap);
            settings["graceSeconds"] = ((long)keys.Grace.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            if (keys.RotateEvery is { } rotate) settings["rotateMinutes"] = ((long)rotate.TotalMinutes).ToString(CultureInfo.InvariantCulture);
        }
        else if (keys.Mode == HetznerKeyMode.PerRegistration)
        {
            settings["costCap"] = Money(keys.CostCap);
            if (keys.EurPerMillionTokens is { } price) settings["eurPerMillionTokens"] = price.ToString("0.######", CultureInfo.InvariantCulture);
        }
        if (options.Labels.Count > 0) settings["labels"] = string.Join(",", options.Labels.Select(l => $"{l.Key}={l.Value}"));
        if (!string.IsNullOrWhiteSpace(options.Instance)) settings["instance"] = options.Instance.Trim();

        // Shared mode needs no API token. Given anyway, the admin report works and the platform deletes the tokens it
        // minted in an earlier pool or registration run (same instance label), so flipping back to shared strands none.
        return gateway.WithNativeKeys(name, Kind, options.ApiToken, options.ApiUrl, AINativeKeys.Mirrored, settings);
    }

    /// <summary>
    /// Adds Hetzner as upstream <paramref name="name"/>, with the address and credentials of an
    /// <c>AddHetzner(...)</c> resource: the real service, or under <c>RunAsEmulator</c> the local emulator with its
    /// seeded inference key and API token, so the whole chain runs with no Hetzner account and no money.
    /// <code>
    /// var hetzner = builder.AddHetzner("hetzner").RunAsEmulator();
    /// ai.WithHetzner(hetzner, h => { h.UpstreamKeys = HetznerUpstreamKeys.Pool(2); h.Models(m => m.Add("chat-eu", "zai-org/GLM-5.3-Flash")); });
    /// </code>
    /// <para>The URLs and keys are read from the resource when the platform starts, as endpoint expressions, so the
    /// platform reaches an emulator on a dynamic port and from a container. The neutral catalog carries the URLs as
    /// strings only where they are known up front: the real service, or an emulator on pinned ports (null otherwise).
    /// <see cref="HetznerOptions.ApiToken"/> defaults to the resource's API token whenever the platform mints, and
    /// in shared mode against an emulator (so the admin usage report works). The platform waits for the emulator.</para>
    /// </summary>
    [AspireExport("withHetznerResource", MethodName = "withHetznerResource", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithHetzner(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<HetznerResource> hetzner, Action<HetznerOptions> configure, string name = "hetzner")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(hetzner);
        ArgumentNullException.ThrowIfNull(configure);
        var resource = hetzner.Resource;
        var app = gateway.ApplicationBuilder;
        string? Root(string? v1) => v1 is null ? null : v1.EndsWith("/v1", StringComparison.Ordinal) ? v1[..^3] : v1;
        var inferenceRoot = Root(resource.InferenceUrlLiteral);
        var managementUrl = resource.ManagementUrlLiteral;
        IResourceBuilder<ParameterResource>? ownApiToken = null;

        gateway.WithHetzner(app.CreateResourceBuilder(resource.InferenceKey), h =>
        {
            configure(h);
            if (h.InferenceUrl is not null || h.ApiUrl is not null)
                throw new DistributedApplicationException(
                    $"Upstream '{name}' takes its URLs from Hetzner resource '{resource.Name}': leave InferenceUrl and ApiUrl unset.");
            ownApiToken = h.ApiToken;
            if (h.ApiToken is null && ((h.UpstreamKeys ?? HetznerUpstreamKeys.Shared).Mode != HetznerKeyMode.Shared || resource.IsEmulated))
                h.ApiToken = app.CreateResourceBuilder(resource.ApiToken);
            // A stand-in only until the binding below takes over: the verb wants absolute URLs.
            h.InferenceUrl = inferenceRoot ?? InferenceUrl;
            h.ApiUrl = managementUrl ?? HetznerResource.ManagementApiUrl;
        }, name);

        var upstreams = gateway.Resource.Upstreams;
        var withAdmin = upstreams.Single(u => u.Id == name).Native?.AdminKey is not null;
        // The neutral catalog, from the resource as it is now; stamped again before start, in case RunAsEmulator came
        // after the verb. Unknown until start (an emulator on a dynamic port): null, as for Foundry.
        void Stamp()
        {
            var index = upstreams.FindIndex(u => u.Id == name);
            var declared = upstreams[index];
            var root = Root(resource.InferenceUrlLiteral);
            var admin = withAdmin ? ownApiToken?.Resource ?? resource.ApiToken : null;
            upstreams[index] = declared with
            {
                BaseUrl = root is null ? null : root + "/v1",
                AnthropicBaseUrl = root,
                AnthropicAtStart = root is null,
                ApiKeyParameter = resource.InferenceKey.Name,
                ApiKey = resource.InferenceKey,
                Native = declared.Native! with { AdminUrl = resource.ManagementUrlLiteral?.TrimEnd('/'), AdminKeyParameter = admin?.Name, AdminKey = admin },
            };
        }
        Stamp();

        gateway.Resource.UpstreamResourceBindings[name] = new AIGatewayResource.UpstreamResourceBinding(
            BaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.InferenceEndpoint}/v1") : HetznerResource.InferenceApiUrl,
            AnthropicBaseUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.InferenceEndpoint}") : InferenceUrl,
            AdminUrl: () => resource.Emulator is { } e ? ReferenceExpression.Create($"{e.ManagementEndpoint}/v1") : HetznerResource.ManagementApiUrl,
            ApiKey: () => resource.InferenceKey,
            AdminKey: () => withAdmin ? ownApiToken?.Resource ?? resource.ApiToken : null);

        // The platform waits for the emulator, whichever of RunAsEmulator was called first.
        app.Eventing.Subscribe<BeforeStartEvent>((_, _) =>
        {
            Stamp();
            if (resource.Emulator is { } emulator && gateway.Resource.Emulator is { } platform)
                AIGatewayHostingExtensions.AddWait(platform, app, emulator.Runner.Resource);
            return Task.CompletedTask;
        });
        return gateway;
    }

    private static readonly System.Text.RegularExpressions.Regex LabelName = new(@"^[A-Za-z0-9]([A-Za-z0-9._-]{0,61}[A-Za-z0-9])?$");
    private static readonly System.Text.RegularExpressions.Regex DnsSubdomain = new(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*$");

    /// <summary>Hetzner's label-key syntax (its API documentation, "Labels").</summary>
    internal static bool IsHetznerLabelKey(string key)
    {
        var slash = key.LastIndexOf('/');
        if (slash < 0) return LabelName.IsMatch(key);
        var prefix = key[..slash];
        return prefix.Length is > 0 and <= 253 && DnsSubdomain.IsMatch(prefix) && prefix != "hetzner.cloud" && LabelName.IsMatch(key[(slash + 1)..]);
    }
}
