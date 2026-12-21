using System.Globalization;
using System.Text.RegularExpressions;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

// With the other With* verbs, so an AppHost finds them without a using.
namespace Aspire.Hosting;

/// <summary>How the platform holds keys at Anthropic. See <see cref="AnthropicUpstreamKeys"/>.</summary>
public enum AnthropicKeyMode
{
    /// <summary>One key, the operator's, for every request (mode A).</summary>
    Shared,
    /// <summary>The operator's key and further keys the operator made in the Console; requests are spread over them.</summary>
    Pool,
}

/// <summary>
/// How the platform holds keys at Anthropic: <see cref="Shared"/> or <see cref="Pool"/>. The Anthropic API cannot
/// create keys (they are made in the Console), so there is no key per registration: that needs a key made per
/// workspace by hand, or workload identity federation (short-lived tokens per workspace through a federation rule
/// that trusts the platform's OIDC issuer), which is the spec Draft 3 path and is not implemented.
/// <para>Whatever the mode, an Anthropic key is the platform's: it is never returned to a consumer (not by a
/// credential mint, discovery, an error, a log or a header). Consumers only ever get <c>aip_</c> keys. Whether a
/// platform may hand out upstream keys is an open question for spec Draft 3 and is not implemented.</para>
/// </summary>
public sealed record AnthropicUpstreamKeys
{
    private AnthropicUpstreamKeys(AnthropicKeyMode mode, IReadOnlyList<IResourceBuilder<ParameterResource>> keys) => (Mode, Keys) = (mode, keys);

    /// <summary>Which of the two.</summary>
    public AnthropicKeyMode Mode { get; }

    /// <summary>The further keys of a pool (the upstream's own key is always its first member).</summary>
    public IReadOnlyList<IResourceBuilder<ParameterResource>> Keys { get; }

    /// <summary>The operator's key for everything.</summary>
    public static AnthropicUpstreamKeys Shared { get; } = new(AnthropicKeyMode.Shared, []);

    /// <summary>The upstream's key and <paramref name="keys"/>, each a secret parameter holding a key made in the
    /// Console, in one rotation. A key the API refuses is skipped; with an admin key the platform also reads each
    /// key's status and expiry (matching keys by their hint, never by sending them anywhere), warns before a key
    /// expires, and lets an admin take a key out of rotation and back
    /// (<c>POST /api/v1/admin/upstreams/{id}/keys/{member}/suspend|resume</c>). Rate and spend limits are the
    /// organisation's, so a 429 is never retried on another key.</summary>
    public static AnthropicUpstreamKeys Pool(params IResourceBuilder<ParameterResource>[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        if (keys.Length == 0) throw new ArgumentException("A pool needs at least one key besides the upstream's own.", nameof(keys));
        foreach (var key in keys) ArgumentNullException.ThrowIfNull(key, nameof(keys));
        return new(AnthropicKeyMode.Pool, keys);
    }
}

/// <summary>The Anthropic models a platform offers: platform model id → Anthropic model id.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class AnthropicModelBuilder
{
    private static readonly string[] Messages = ["anthropic.messages"];
    private static readonly string[] MessagesAndChat = ["anthropic.messages", "openai.chat"];
    internal List<(string PlatformModel, string AnthropicModel, string Family, string[] Protocols)> Models { get; } = [];
    internal Dictionary<string, string> Defaults { get; } = new(StringComparer.Ordinal);

    /// <summary>A model, e.g. <c>Add("chat-fast", "claude-haiku-5-5")</c>, spoken as the Messages API. With
    /// <paramref name="openAIChat"/> it is also served over Chat Completions, through Anthropic's OpenAI SDK
    /// compatibility endpoint (measured to work, but Anthropic does not recommend it for production: no
    /// <c>/v1/responses</c>, <c>n</c> must be 1, prompt caching and some fields are not supported).
    /// <paramref name="family"/> defaults to the model id without its version, e.g. <c>claude-haiku</c>.</summary>
    public AnthropicModelBuilder Add(string platformModel, string anthropicModel, string? family = null, bool openAIChat = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(anthropicModel);
        Models.Add((platformModel, anthropicModel, string.IsNullOrWhiteSpace(family) ? FamilyOf(anthropicModel) : family, openAIChat ? MessagesAndChat : Messages));
        return this;
    }

    /// <summary>The tier default for a role (spec §10.2 step 4).</summary>
    public AnthropicModelBuilder Default(string role, string platformModel)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        ArgumentException.ThrowIfNullOrWhiteSpace(platformModel);
        Defaults[role] = platformModel;
        return this;
    }

    private static readonly Regex Version = new(@"(-\d+)+(-\d{8})?$", RegexOptions.Compiled);

    internal static string FamilyOf(string model) => Version.Replace(model, "") is { Length: > 0 } family ? family : model;
}

/// <summary>What <see cref="AIGatewayAnthropicExtensions.WithAnthropic(IResourceBuilder{AIGatewayResource}, IResourceBuilder{ParameterResource}, Action{AnthropicOptions}, string)"/> lets an AppHost say.</summary>
[AspireExport(ExposeMethods = true)]
public sealed class AnthropicOptions
{
    internal List<SeatPlanBuilder> SeatPlans { get; } = [];
    internal AnthropicOrganizationResource? Organization { get; set; }

    /// <summary>Accept vendor seats on the platform's normal inference surface.</summary>
    [AspireExportIgnore(Reason = "C# seat plan builder.")]
    public AnthropicOptions SeatPlan(decimal seatPrice = 0, Action<SeatPlanBuilder>? configure = null)
    {
        if (SeatPlans.Count != 0) throw new InvalidOperationException("One SeatPlan per vendor.");
        var plan = new SeatPlanBuilder(seatPrice, "anthropic-seat");
        configure?.Invoke(plan);
        SeatPlans.Add(plan);
        return this;
    }

    internal AnthropicModelBuilder ModelBuilder { get; } = new();
    internal List<IResourceBuilder<ParameterResource>> PolyglotPool { get; } = [];

    /// <summary>An Admin API key (<c>sk-ant-admin…</c>), a secret parameter. Optional; used by the platform only,
    /// server-side: usage and cost reconciliation (Usage and Cost Analytics API, filtered to the keys the platform
    /// holds and the user profiles it made; per key is key-wide, so a key also used outside the platform includes
    /// that traffic), the organisation's rate limits, and the status of pool keys. It is never needed for
    /// <see cref="AnthropicUpstreamKeys.Shared"/>, and the platform changes no key with it except a pool member an
    /// admin suspends or resumes.</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use withAdminKey(...).")]
    public IResourceBuilder<ParameterResource>? AdminKey { get; set; }

    /// <summary>Shared (default) or Pool(keys).</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use sharedKeys() and addPoolKey(...).")]
    public AnthropicUpstreamKeys UpstreamKeys { get; set; } = AnthropicUpstreamKeys.Shared;

    /// <summary>One Anthropic user profile per registration (default on): created with the inference key
    /// (developer role or higher), carrying an opaque reference and never a person's name or email, sent as
    /// <c>anthropic-user-profile-id</c> on every request of that registration, so a safety restriction lands on the
    /// registration and not on the whole organisation. Off: no profile, and a caller's own header is still dropped.</summary>
    [AspireExportIgnore(Reason = "Polyglot AppHosts use withoutAttribution() and requireAttributionForEveryRequest().")]
    public bool Attribution { get; set; } = true;

    /// <summary>Refuse a request (502) when its registration's profile cannot be made, instead of sending it
    /// unattributed. Off by default; needs <see cref="Attribution"/> on (both set otherwise fails at build).</summary>
    [AspireExportIgnore(Reason = "Set with requireAttributionForEveryRequest().")]
    public bool RequireAttribution { get; set; }

    /// <summary>The profiles' <c>access_type</c>: <c>application</c> (default: the platform's own app calls the
    /// model) or <c>passthrough</c> (the end user reaches the model directly).</summary>
    [AspireExportIgnore(Reason = "C# only; polyglot AppHosts keep application.")]
    public string AttributionAccessType { get; set; } = "application";

    /// <summary>Where the models run, as the platform declares them (spec §12): <c>unknown</c> by default, because
    /// nothing pins where Anthropic's API processes a request (Draft 3 never publishes <c>global</c> as a geography;
    /// a <c>global</c> given here is read as <c>unknown</c>). <c>US</c> pins <c>inference_geo</c>. The platform's own
    /// default data boundary is <c>EU</c>, and an <c>unknown</c> model lies outside every boundary but <c>global</c>,
    /// so with both defaults every grant that names one of these models is refused for its boundary. Widen the
    /// boundary (<c>ai.WithDataBoundary("global")</c>) when Anthropic is meant to serve; the AppHost logs a warning at
    /// start for a model outside the boundary.</summary>
    [AspireExportIgnore(Reason = "C# only; polyglot AppHosts keep the default, unknown.")]
    public string[] Geography { get; set; } = ["unknown"];

    /// <summary><see cref="AIDataPlane.Full"/> (default) or <see cref="AIDataPlane.Passthrough"/>.</summary>
    [AspireExportIgnore(Reason = "Set with passthrough().")]
    public AIDataPlane DataPlane { get; set; } = AIDataPlane.Full;

    /// <summary>Only these <c>anthropic-beta</c> values are offered for this upstream's models, in place of the
    /// platform's list (<c>WithAnthropicBetas</c>, or its default); empty: the platform's list. A request naming any
    /// other value is refused whole (400 <c>field_not_allowed</c>, nothing sent to Anthropic): the header itself is
    /// never edited, because spec §9.1 says an allowed list travels unchanged.</summary>
    [AspireExportIgnore(Reason = "Set with allowBeta(...).")]
    public List<string> AllowedBetas { get; } = [];

    /// <summary>The <c>anthropic-version</c> sent when the caller sends none.</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public string? DefaultVersion { get; set; }

    /// <summary>A pool key expiring within this is warned about (default 72 hours).</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public TimeSpan? ExpiryWarning { get; set; }

    /// <summary>How often key status, profiles and the model list are read again (default 5 minutes).</summary>
    [AspireExportIgnore(Reason = "C# only.")]
    public TimeSpan? Reconcile { get; set; }

    /// <summary>The <c>aip-platform</c> metadata value that marks this platform's user profiles. Default: derived from
    /// the platform's own secret, so a twin and production sharing one organisation never adopt each other's.</summary>
    [AspireExportIgnore(Reason = "Set with withInstance(...).")]
    public string? Instance { get; set; }

    /// <summary>The start of each user profile's <c>external_user_details.reference_id</c> (the rest is an opaque
    /// hash of the registration). Default <c>aipreg_</c>. Letters, digits, <c>-</c> and <c>_</c>, at most 32: set it
    /// when an organisation's own naming rule says what a profile made by a twin or a test must be called.</summary>
    [AspireExportIgnore(Reason = "Set with withReferencePrefix(...).")]
    public string? ReferencePrefix { get; set; }

    /// <summary>The API's origin, when not <c>https://api.anthropic.com</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for a private endpoint or a stand-in.")]
    public string? Origin { get; set; }

    /// <summary>The Admin API, when not <c>{origin}/v1/organizations</c>.</summary>
    [AspireExportIgnore(Reason = "C# only: for pointing a twin at a fake Anthropic.")]
    public string? AdminUrl { get; set; }

    /// <summary>The models, e.g. <c>m => m.Add("chat-fast", "claude-haiku-5-5").Add("chat", "claude-sonnet-5-5")</c>.</summary>
    public AnthropicOptions Models(Action<AnthropicModelBuilder> models)
    {
        ArgumentNullException.ThrowIfNull(models);
        models(ModelBuilder);
        return this;
    }

    // ---- the same, for polyglot AppHosts ----

    /// <summary>The Admin API key (see <see cref="AdminKey"/>).</summary>
    public AnthropicOptions WithAdminKey(IResourceBuilder<ParameterResource> adminKey) { AdminKey = adminKey; return this; }
    /// <summary><see cref="AnthropicUpstreamKeys.Shared"/>.</summary>
    public AnthropicOptions SharedKeys() { UpstreamKeys = AnthropicUpstreamKeys.Shared; PolyglotPool.Clear(); return this; }
    /// <summary>Adds a key to the pool (<see cref="AnthropicUpstreamKeys.Pool"/>).</summary>
    public AnthropicOptions AddPoolKey(IResourceBuilder<ParameterResource> key)
    {
        PolyglotPool.Add(key);
        UpstreamKeys = AnthropicUpstreamKeys.Pool([.. PolyglotPool]);
        return this;
    }
    /// <summary><see cref="Attribution"/> off.</summary>
    public AnthropicOptions WithoutAttribution() { Attribution = false; RequireAttribution = false; return this; }
    /// <summary><see cref="RequireAttribution"/>.</summary>
    public AnthropicOptions RequireAttributionForEveryRequest() { Attribution = true; RequireAttribution = true; return this; }
    /// <summary>The data plane forwards the bytes (<see cref="AIDataPlane.Passthrough"/>).</summary>
    public AnthropicOptions Passthrough() { DataPlane = AIDataPlane.Passthrough; return this; }
    /// <summary>Lets one <c>anthropic-beta</c> value through (see <see cref="AllowedBetas"/>).</summary>
    public AnthropicOptions AllowBeta(string beta) { ArgumentException.ThrowIfNullOrWhiteSpace(beta); AllowedBetas.Add(beta.Trim()); return this; }
    /// <summary>See <see cref="Instance"/>.</summary>
    public AnthropicOptions WithInstance(string instance) { Instance = instance; return this; }
    /// <summary>See <see cref="ReferencePrefix"/>.</summary>
    public AnthropicOptions WithReferencePrefix(string prefix) { ReferencePrefix = prefix; return this; }
}

/// <summary>
/// The Anthropic API as a model source (<c>https://api.anthropic.com</c>), Messages-native.
/// <code>
/// ai.WithAnthropic(anthropicKey, a =>
/// {
///     a.AdminKey = anthropicAdminKey;
///     a.UpstreamKeys = AnthropicUpstreamKeys.Pool(anthropicKey2);
///     a.Attribution = true;
///     a.Models(m => m.Add("chat-fast", "claude-haiku-5-5")
///                    .Add("chat", "claude-sonnet-5-5")
///                    .Add("chat-deep", "claude-opus-5-5"));
/// });
/// </code>
/// <para>The Anthropic keys are the platform's and are never returned to a consumer: a credential mint, discovery,
/// an error body, a log line or a response header carries an <c>aip_</c> key at most, and anything shaped like
/// <c>sk-ant-…</c> is scrubbed from what the API answers. Handing upstream keys out is an open question for spec
/// Draft 3 and is not implemented.</para>
/// </summary>
public static class AIGatewayAnthropicExtensions
{
    /// <summary>The native-key provider kind the platform applies to this upstream.</summary>
    public const string ProviderKind = "anthropic";

    /// <summary>Where the API lives; the Messages paths are <c>{origin}/v1/messages</c>.</summary>
    public const string DefaultOrigin = "https://api.anthropic.com";

    private static readonly string[] MessagesOnly = ["anthropic.messages"];

    /// <summary>
    /// Adds the Anthropic API as upstream <paramref name="name"/>. <paramref name="apiKey"/> is a key made in the
    /// Console (a secret parameter) with the developer role or higher, so it can make user profiles: in
    /// <see cref="AnthropicKeyMode.Shared"/> mode the one every request uses, in a pool its first member.
    /// </summary>
    [AspireExport("withAnthropicKeys", MethodName = "withAnthropicKeys", RunSyncOnBackgroundThread = true)]
    public static IResourceBuilder<AIGatewayResource> WithAnthropic(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AnthropicOptions> configure, string name = "anthropic")
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(apiKey);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var options = new AnthropicOptions();
        configure(options);
        if (options.SeatPlans.Count > 0)
        {
            gateway.AddPlans(options.SeatPlans, options.Organization);
            if (options.ModelBuilder.Models.Count == 0) return gateway;
        }
        var keys = options.UpstreamKeys ?? AnthropicUpstreamKeys.Shared;
        var origin = Origin(options.Origin);
        if (options.ModelBuilder.Models.Count == 0)
            throw new DistributedApplicationException($"Upstream '{name}' offers no models: add them with a.Models(m => m.Add(\"chat-fast\", \"claude-haiku-5-5\")).");
        if (!apiKey.Resource.Secret)
            throw new DistributedApplicationException($"The Anthropic key for upstream '{name}' must be a secret parameter: AddParameter(\"{apiKey.Resource.Name}\", secret: true).");
        if (options.AdminKey is { Resource.Secret: false })
            throw new DistributedApplicationException($"The Anthropic admin key for upstream '{name}' must be a secret parameter: AddParameter(\"{options.AdminKey.Resource.Name}\", secret: true).");
        if (options.AdminKey is not null && ReferenceEquals(options.AdminKey.Resource, apiKey.Resource))
            throw new DistributedApplicationException($"Upstream '{name}': the admin key and the inference key are the same parameter. The Admin API cannot serve requests or make user profiles; give it an inference key.");
        foreach (var key in keys.Keys)
            if (ReferenceEquals(key.Resource, apiKey.Resource) || ReferenceEquals(key.Resource, options.AdminKey?.Resource))
                throw new DistributedApplicationException($"Upstream '{name}': pool key '{key.Resource.Name}' is already the upstream's key or the admin key.");
        if (keys.Keys.Select(k => k.Resource).Distinct().Count() != keys.Keys.Count)
            throw new DistributedApplicationException($"Upstream '{name}': a pool key is listed twice.");
        if (options.Geography is not { Length: > 0 })
            throw new DistributedApplicationException($"Upstream '{name}' needs at least one geography.");
        if (options.RequireAttribution && !options.Attribution)
            throw new DistributedApplicationException($"Upstream '{name}': RequireAttribution needs Attribution on; with Attribution off no request carries a profile.");
        if (options.AttributionAccessType is not ("application" or "passthrough"))
            throw new DistributedApplicationException($"Upstream '{name}': AttributionAccessType is application or passthrough, not '{options.AttributionAccessType}'.");
        if (options.AdminUrl is not null && !Uri.TryCreate(options.AdminUrl, UriKind.Absolute, out _))
            throw new DistributedApplicationException($"Upstream '{name}': AdminUrl '{options.AdminUrl}' is not an absolute URL.");
        foreach (var beta in options.AllowedBetas)
            if (beta.Contains(',') || beta.Any(char.IsWhiteSpace))
                throw new DistributedApplicationException($"Upstream '{name}': beta '{beta}' must be one value, without ',' or spaces.");
        if (options.ReferencePrefix is { } prefix
            && (prefix.Length is 0 or > 32 || !prefix.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new DistributedApplicationException($"Upstream '{name}': ReferencePrefix '{prefix}' must be 1-32 letters, digits, '-' or '_'.");
        var duplicate = options.ModelBuilder.Models.GroupBy(m => m.PlatformModel).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) throw new DistributedApplicationException($"Upstream '{name}': platform model '{duplicate.Key}' is declared twice.");

        var geography = options.Geography;
        gateway.WithOpenAICompatible(name, origin + "/v1", apiKey, m =>
        {
            foreach (var model in options.ModelBuilder.Models)
                m.Model(model.PlatformModel, model.AnthropicModel, model.Family, geography, "declared", model.Protocols);
            foreach (var (role, model) in options.ModelBuilder.Defaults) m.Default(role, model);
        }, o =>
        {
            o.AnthropicBaseUrl = origin;
            o.DataPlane = options.DataPlane;
            // A third party: the caller context of spec §9.5 (project, app, developer) is not sent to it.
            o.CallerContext = false;
        });

        var settings = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["upstreamKeys"] = keys.Mode == AnthropicKeyMode.Pool ? "pool" : "shared",
            ["attribution"] = !options.Attribution ? "off" : options.RequireAttribution ? "required" : "on",
            ["accessType"] = options.AttributionAccessType,
        };
        if (options.AllowedBetas.Count > 0) settings["betas"] = string.Join(",", options.AllowedBetas.Distinct(StringComparer.Ordinal));
        if (!string.IsNullOrWhiteSpace(options.DefaultVersion)) settings["anthropicVersion"] = options.DefaultVersion.Trim();
        if (options.ExpiryWarning is { } warning)
            settings["expiryWarningHours"] = ((long)Math.Max(0, warning.TotalHours)).ToString(CultureInfo.InvariantCulture);
        if (options.Reconcile is { } reconcile)
            settings["reconcileSeconds"] = ((long)Math.Max(0, reconcile.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(options.Instance)) settings["instance"] = options.Instance.Trim();
        if (options.ReferencePrefix is { } referencePrefix) settings["referencePrefix"] = referencePrefix;

        gateway.WithNativeKeys(name, ProviderKind, options.AdminKey, options.AdminUrl ?? origin + "/v1/organizations", AINativeKeys.Mirrored, settings);
        if (keys.Mode == AnthropicKeyMode.Pool) gateway.WithNativePoolKeys(name, [.. keys.Keys]);
        return gateway;
    }

    /// <summary>
    /// The model source: the Anthropic API, Messages only, one shared key, attribution on. A model that lists an
    /// <c>openai.*</c> protocol is refused here, at build (spec §10.3: no silent translation); use the
    /// <see cref="AnthropicOptions"/> overload to offer <c>openai.chat</c> through the compatibility endpoint.
    /// <para><paramref name="dataPlane"/>: <see cref="AIDataPlane.Passthrough"/> forwards request and answer as
    /// bytes. <paramref name="origin"/> replaces the API's address, for a private endpoint or a stand-in.</para>
    /// </summary>
    public static IResourceBuilder<AIGatewayResource> WithAnthropic(this IResourceBuilder<AIGatewayResource> gateway,
        IResourceBuilder<ParameterResource> apiKey, Action<AIModelCatalogBuilder> models, string name = "anthropic",
        AIDataPlane dataPlane = AIDataPlane.Full, string? origin = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        origin = Origin(origin);

        // The catalogue is collected first, with this upstream's own default protocol, and checked before anything is added.
        var catalog = new AIModelCatalogBuilder(name, MessagesOnly);
        models(catalog);
        foreach (var model in catalog.Models)
            if (model.Protocols.FirstOrDefault(p => p != MessagesOnly[0]) is { } other)
                throw new DistributedApplicationException(
                    $"Platform model '{model.PlatformModel}' lists {other}, but upstream '{name}' (Anthropic) serves anthropic.messages only.");

        gateway.WithOpenAICompatible(name, origin + "/v1", apiKey, m =>
        {
            foreach (var model in catalog.Models)
                m.Model(model.PlatformModel, model.UpstreamModel, model.Family, [.. model.Geography], model.Attestation, [.. model.Protocols]);
            foreach (var (role, model) in catalog.Defaults) m.Default(role, model);
        }, o =>
        {
            o.AnthropicBaseUrl = origin;
            o.DataPlane = dataPlane;
            o.CallerContext = false;
        });
        return gateway.WithNativeKeys(name, ProviderKind);
    }

    private static string Origin(string? origin)
    {
        origin = (origin ?? DefaultOrigin).TrimEnd('/');
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
            throw new ArgumentException($"'{origin}' is not an absolute http(s) URL.", nameof(origin));
        return origin;
    }
}
