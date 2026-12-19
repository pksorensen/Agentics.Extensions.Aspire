using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Scaleway Generative APIs as an upstream (<c>https://api.scaleway.ai/v1</c>, or <c>https://api.scaleway.ai/{project_id}/v1</c>
/// for a key whose policy is scoped to one Project): OpenAI Chat Completions, Responses (stateless, function tools
/// only) and Embeddings, served in Paris. There is no Anthropic Messages API, so a model on this upstream cannot list
/// <c>anthropic.messages</c>.
/// <para>
/// <b>How upstream keys are held is a feature toggle of this provider</b> (<c>settings.upstreamKeys</c>):
/// </para>
/// <list type="bullet">
/// <item><c>shared</c> (default): one IAM API key's secret key (a UUID), the operator's, in the upstream's
/// <c>apiKeyVariable</c>, for every request.</item>
/// <item><c>pool</c>: the shared key plus the secret keys named in <c>native.poolKeyVariables</c>. Requests are spread
/// round-robin; a key the service refuses (403, which is a bad key and a missing permission alike) is skipped for
/// <c>keyRejectedSeconds</c> and the request is sent once more with another key. A 423 and a 429 are not retried on
/// another key and park none: the documented causes (no payment method, a Project rate limit or a budget of 0, the
/// Organization's quota, the Project's rate limit) apply to every key in the Project alike, so another key would only
/// be refused again. The keys are the operator's: the platform does not mint, rotate or delete them.</item>
/// <item><c>registration</c>: one IAM application and API key per registration (project, app, stage), minted with an
/// admin key (<c>native.adminKeyVariable</c>; <c>X-Auth-Token</c> on <c>https://api.scaleway.com</c>, measured with
/// <c>IAMManager</c>). Every application is a member of ONE group per platform and upstream whose ONE policy grants
/// <c>GenerativeApisModelAccess</c> on the Project of the base URL (<c>/{project_id}/v1</c>, required): an
/// Organization holds at most 50 policies but 100 applications and 100 API keys (documented defaults), so a policy per
/// registration would run out first. Ownership rests on the name (IAM names are unique per Organization, 1–64 runes;
/// the <c>name</c> filter is exact, so the platform lists and filters itself): applications are named
/// <c>{keyPrefix}{instance}-{upstream}-{project}.{app}.{stage}-{time}</c> (a long registration is shortened with a
/// hash), the group and policy <c>{keyPrefix}{instance}-{upstream}-group</c>, and nothing whose name does not start
/// with <c>{keyPrefix}{instance}-{upstream}-</c> is read, changed or deleted. Order: application, membership, key, so
/// the key is never presented before it may work (measured: a 403 seen before the permission existed was cached and
/// came back for seconds). A mint that fails half-way deletes the application it made. Measured 2026-12-14: a new
/// key answered on its first call, 0.2–0.6 s after the mint (19 of 19 calls over 14 s), so <c>readyAt</c> is
/// <c>readySeconds</c> on (default 1). A key without <c>keyLifetimeHours</c> expires at the Organization's maximum
/// (measured: one year); a key that has expired is minted again on its first refusal. Suspending a registration or
/// revoking its last live credential deletes its application, which deletes its key and membership (measured; a
/// policy would stay). The platform refuses suspended and revoked credentials on its own state at once: a deleted key
/// keeps answering for about a minute (measured: last 200 at 57.8 and 59.5 s). Reconcile (<c>reconcileSeconds</c>,
/// default 300) deletes applications of this platform that no credential refers to, once older than two minutes, and
/// outside registration mode (with an admin key) every application, the group and the policy left from it.
/// <b>No cap per key</b>: Scaleway has no spending limit per key or application, only alerts on the account and, per
/// Project and model, a rate limit and a daily/monthly "user budget" in tokens that applies to every key alike. The
/// platform's own limits are the only per-registration cap; a refusal Scaleway's account-wide limits cause stays
/// <c>503 upstream_budget_exhausted</c>. An IAM quota reached is <c>503 upstream_capacity_exhausted</c>.</item>
/// </list>
/// <para>
/// <b>HARD RULE: a Scaleway key never reaches a consumer.</b> Not in a credential mint, discovery, an error body, a log
/// line or a response header. The secret key is a bare UUID, a shape too common to scrub by pattern (it would take
/// request ids with it), so the exact values this provider holds, and the Project id, are removed from relayed error
/// bodies and response headers. Logs name pool members by ordinal (<c>pool-1</c>).
/// </para>
/// <para>
/// <b>Wire facts</b> (measured 2026-12-14 with a key that authenticates but holds no Generative APIs permission): no
/// <c>Authorization</c> header answers 401 <c>{"error":{"code":401,"message":"missing 'Authorization' header","type":"unauthorized","param":""}}</c>;
/// a key that does not exist and a key without the permission both answer 403
/// <c>{"error":{"code":403,"message":"insufficient permissions to access the resource","type":"forbidden","param":""}}</c>,
/// with only <c>server: envoy</c> and <c>x-request-id</c> as headers. Documented, and not told apart by the live run
/// (its key had no Generative APIs permission at all): the same 403 for a Project the key cannot use. A 403 is
/// therefore read as the key's
/// (<see cref="UpstreamRefusalKind.KeyRejected"/>): the platform answers 502, never <c>invalid_credential</c>, because
/// the caller's own key was good. Documented, not measured: 422 "Model Not Found" and "Missing Model", and 422
/// <c>route_not_supported</c> for a route the model is not served on, the only 422 whose body the docs show
/// (<see cref="UpstreamRefusalKind.ModelNotServed"/>); 423 "Model Locked" for an account
/// without a valid payment method or a Project rate limit or user budget of 0 (<see cref="UpstreamRefusalKind.CostCap"/>,
/// account-wide: 503 with <c>Retry-After</c>); 429 for requests, tokens or concurrency per minute
/// (<see cref="UpstreamRefusalKind.RateLimit"/>); <c>x-ratelimit-*</c> headers on answers (removed: they describe the
/// operator's Project); and two error body shapes (<c>{"error":{…}}</c>, and <c>{"object":"error",…}</c> for older models).
/// The <c>type</c> strings of the other 422s, of 423 and of 429 are not documented, so this provider reads those by
/// status and the documented wording, not by a <c>type</c> it would have to guess.
/// </para>
/// <para>
/// <b>Geography.</b> Scaleway documents its Serverless models as hosted in Paris today, and reserves adding "other
/// European regions" with notice while guaranteeing only that they stay "in Europe", which is not a zone token (it
/// is wider than the EU). The platform pins nothing on the request, so a model's geography is that documentation
/// (<c>declared</c>): <c>FR</c>, a zone containing it (<c>EU</c>, <c>EEA</c>), or <c>unknown</c>. A geography that does
/// not contain France stops the platform at start. Any of them holds only until Scaleway's notice; the operator
/// re-checks then. <b>Request fields:</b> the protocol's baseline only (Responses <c>store</c> pinned false, stored
/// state refused, end-user ids removed); Scaleway documents no routing, region or retention member of its own.
/// <b>Rerouting.</b> Scaleway documents that it may send a retired model id to an alternative model instead of
/// removing it. The answer's <c>model</c> is compared with the id asked for (<see cref="ServedModels"/>): a
/// non-streamed answer from another model is refused with 502, and so is a stream whose first event names one (a later
/// event ends the stream with <c>model_unavailable</c>, spec §9.4). Documented answers echo the
/// id asked for; whether a rerouted answer names the alternative is not documented.
/// </para>
/// <para>Config:</para>
/// <code>
/// { "id": "scaleway", "kind": "openai-compatible", "baseUrl": "https://api.scaleway.ai/v1", "apiKeyVariable": "SCW_SECRET_KEY",
///   "native": { "kind": "scaleway", "poolKeyVariables": ["SCW_SECRET_KEY_2"], "settings": { "upstreamKeys": "pool" } } }
/// </code>
/// </summary>
public sealed class ScalewayProvider : INativeKeyProvider, INativeKeyAdmin
{
    public const string ProviderKind = "scaleway";

    public enum KeyMode { Shared, Pool, Registration }

    /// <summary>Scaleway's IAM and Account APIs.</summary>
    public const string DefaultAdminUrl = "https://api.scaleway.com";

    /// <summary>What a minted application's policy grants, and nothing more: inference on the Project.</summary>
    public const string PermissionSet = "GenerativeApisModelAccess";

    /// <summary>Response headers that describe the operator's Project (documented rate-limit headers).</summary>
    private static readonly string[] ServiceHeaders = ["x-ratelimit-"];

    /// <summary>The only response headers that reach the caller. The rest name the service (<c>server: envoy</c>,
    /// <c>x-request-id</c>) or the operator's limits.</summary>
    private static readonly string[] RelayedHeaders = ["Content-Type", "Retry-After", "Cache-Control"];

    private static readonly NativeCapabilities SharedCaps = new(UpstreamOnlyHeaderPrefixes: ServiceHeaders, BearerOnly: true,
        RelayedResponseHeaders: RelayedHeaders);
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true };
    /// <summary>With an admin key outside registration mode: nothing is minted, but reconcile deletes what an earlier
    /// registration mode left, so flipping the toggle strands nothing.</summary>
    private static readonly NativeCapabilities SharedCleanupCaps = SharedCaps with { Maintained = true };
    private static readonly NativeCapabilities PoolCleanupCaps = PoolCaps with { Maintained = true };
    /// <summary>A key per registration. No <c>Limits</c>: Scaleway has no cap per key to mirror a registration's limit into.</summary>
    private static readonly NativeCapabilities RegistrationCaps = SharedCaps with { PerCredentialKeys = true, Maintained = true };

    /// <summary>Geography tokens that contain France, where Scaleway documents its Serverless models today.</summary>
    private static readonly string[] ContainsFrance = ["FR", "EU", "EEA", "unknown"];

    /// <summary>A Project id in the base URL path: <c>/{uuid}/v1</c>.</summary>
    private static readonly Regex ProjectPath = new(@"/(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/v1/?$", RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _http;
    private readonly PlatformStore _store;
    private readonly ILogger<ScalewayProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _parked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Minted> _registrations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reconciled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _confirmed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _groups = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _organizations = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>A registration's key as the platform holds it: the application's id, the key's secret.</summary>
    private sealed record Minted(string Id, string Secret, DateTimeOffset? ReadyAt);

    /// <summary>How long a key the IAM API confirmed to exist is not looked up again after a 403.</summary>
    internal static TimeSpan ConfirmedFor { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>An application of this platform that no credential refers to is deleted only once it is older than
    /// this: its mint may still be on its way to the platform's state.</summary>
    internal static TimeSpan OrphanGrace { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>A key that expires within this is treated as gone and minted again.</summary>
    internal static TimeSpan ExpiryMargin { get; set; } = TimeSpan.FromHours(1);

    public ScalewayProvider(IHttpClientFactory http, EmulatorConfig config, IConfiguration configuration, PlatformStore store, ILogger<ScalewayProvider> log)
    {
        (_http, _store, _log) = (http, store, log);
        foreach (var upstream in config.Upstreams)
            if (string.Equals(upstream.Native?.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase))
                _settings[upstream.Id] = Settings.Read(upstream, configuration, config, store);
    }

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities => SharedCaps;

    public NativeCapabilities CapabilitiesFor(UpstreamConfig upstream) => S(upstream) switch
    {
        { Mode: KeyMode.Registration } => RegistrationCaps,
        { Mode: KeyMode.Pool, HasAdmin: true } => PoolCleanupCaps,
        { Mode: KeyMode.Pool } => PoolCaps,
        { HasAdmin: true } => SharedCleanupCaps,
        _ => SharedCaps,
    };

    public KeyMode ModeOf(UpstreamConfig upstream) => S(upstream).Mode;

    private Settings S(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s
        : throw new InvalidOperationException($"Upstream '{upstream.Id}' is not a Scaleway upstream.");

    // Registration mode: see "registration mode" below. Suspension re-scopes with Blocked, as a key cannot be paused.
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Not reported through the seam: the platform meters every request itself (full data plane only).</summary>
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

    // =============================================================================================
    // settings
    // =============================================================================================

    private sealed record Settings(KeyMode Mode, IReadOnlyList<(string Name, string? Secret)> PoolKeys, string? ProjectId,
        int KeyRejectedSeconds, int LockedRetrySeconds,
        string KeyPrefix, string Instance, int ReadySeconds, int? KeyLifetimeHours, string? OrganizationId,
        string AdminUrl, bool HasAdmin, TimeSpan Reconcile)
    {
        /// <summary>The start of every IAM name this platform may touch at this upstream.</summary>
        public string OwnPrefix(UpstreamConfig upstream) => $"{KeyPrefix}{Instance}-{Safe(upstream.Id)}-";

        /// <summary>The name of the platform's one group, and of its one policy, at this upstream.</summary>
        public string GroupName(UpstreamConfig upstream) => OwnPrefix(upstream) + "group";

        public static Settings Read(UpstreamConfig upstream, IConfiguration configuration, EmulatorConfig config, PlatformStore? store)
        {
            var raw = upstream.Native!.Settings;
            string? Get(string key) => raw.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            int Seconds(string key, int fallback) => Get(key) is not { } v ? fallback
                : int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1 ? n
                : throw new InvalidOperationException($"Upstream '{upstream.Id}' setting '{key}' must be a whole number of seconds, at least 1, not '{v}'.");

            int? Whole(string key, int min, int max) => Get(key) is not { } v ? null
                : int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n
                : throw new InvalidOperationException($"Upstream '{upstream.Id}' setting '{key}' must be a whole number from {min} to {max}, not '{v}'.");

            var known = new[] { "upstreamKeys", "keyRejectedSeconds", "lockedRetrySeconds",
                "keyPrefix", "instance", "readySeconds", "keyLifetimeHours", "organizationId", "reconcileSeconds" };
            foreach (var key in raw.Keys)
                if (!known.Contains(key, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' has an unknown Scaleway setting '{key}'. Known: {string.Join(", ", known)}.");
            if (upstream.Native.IsCaller)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' (scaleway) cannot use native.keys 'caller': Scaleway keys are the operator's.");
            if (upstream.AnthropicBaseUrl is not null)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' (scaleway) names an anthropicBaseUrl, but Scaleway Generative APIs has no Anthropic Messages API.");

            var mode = (Get("upstreamKeys") ?? "shared").ToLowerInvariant() switch
            {
                "shared" => KeyMode.Shared,
                "pool" => KeyMode.Pool,
                "registration" or "per-registration" => KeyMode.Registration,
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}' has upstreamKeys '{other}'. Use shared, pool or registration."),
            };

            var names = (upstream.Native.PoolKeyVariables ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToArray();
            var pool = new List<(string, string?)>();
            if (mode == KeyMode.Pool)
            {
                if (names.Length == 0)
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' pools Scaleway keys but names none in native.poolKeyVariables.");
                pool.Add(("pool-0", upstream.ApiKey));
                for (var i = 0; i < names.Length; i++)
                    pool.Add(($"pool-{i + 1}", configuration[names[i]] is { Length: > 0 } v ? v : null));
                if (pool.All(p => p.Item2 is null))
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' pools Scaleway keys, but none of them has a value.");
            }
            else if (names.Length > 0)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' names native.poolKeyVariables but upstreamKeys is not pool.");

            if (upstream.IsPassthrough)
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}' (scaleway) cannot use the passthrough data plane: it relays Scaleway's own model id in the answer instead of the one the caller sent; use the full data plane.");

            // What the platform publishes must agree with what the upstream documents: Serverless runs in Paris today.
            foreach (var model in config.Models.Where(m => m.Upstream == upstream.Id))
            {
                if (!model.Geography.Any(g => ContainsFrance.Contains(g, StringComparer.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(
                        $"Platform model '{model.Id}' on upstream '{upstream.Id}' declares geography [{string.Join(", ", model.Geography)}], but Scaleway documents its Serverless models as hosted in Paris: declare FR, or a zone containing it (EU, EEA).");
                if (model.Protocols.Contains(DataPlane.Anthropic))
                    throw new InvalidOperationException(
                        $"Platform model '{model.Id}' on upstream '{upstream.Id}' lists anthropic.messages, which Scaleway Generative APIs does not speak.");
            }

            var projectId = ProjectPath.Match(upstream.BaseUrl ?? "") is { Success: true } m ? m.Groups["id"].Value : null;

            // ---- a key per registration ----
            var native = upstream.Native;
            var hasAdmin = !string.IsNullOrEmpty(native.AdminKey);
            if (mode == KeyMode.Registration)
            {
                if (!hasAdmin)
                    throw new InvalidOperationException(
                        $"Upstream '{upstream.Id}' mints a Scaleway key per registration and needs an IAM admin key (IAMManager on the Organization) in {native.AdminKeyVariable ?? "native.adminKeyVariable"}.");
                if (projectId is null)
                    throw new InvalidOperationException(
                        $"Upstream '{upstream.Id}' mints a Scaleway key per registration and needs the Project in its base URL (https://api.scaleway.ai/{{project_id}}/v1): the minted keys' policy grants Generative APIs on that Project only.");
            }
            if (hasAdmin && (native.AdminKey == upstream.ApiKey || pool.Any(p => p.Item2 == native.AdminKey)))
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}': the IAM admin key and the data plane's key must be different keys; the admin key may manage IAM and must never be presented to Generative APIs.");
            var prefix = (Get("keyPrefix") ?? "aipp-").ToLowerInvariant();
            if (!Regex.IsMatch(prefix, "^[a-z0-9][a-z0-9-]{1,23}$"))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' setting 'keyPrefix' must be 2–24 lowercase letters, digits or hyphens, not '{prefix}'.");
            var instance = Get("instance") is { } named ? Safe(named)
                : store is null ? "aip" : "i" + Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(store.UpstreamSecret, Encoding.UTF8.GetBytes("scaleway-instance")))[..8];
            if (instance.Length is 0 or > 32)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' setting 'instance' must be 1–32 letters, digits, dots or hyphens.");
            // IAM names are at most 64 runes: room for a registration and the 15-character time must be left.
            var ownLength = $"{prefix}{instance}-{Safe(upstream.Id)}-".Length;
            if (ownLength > 40)
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}': keyPrefix, instance and the upstream id make IAM names start with {ownLength} characters; Scaleway allows 64 in all, so keep them to 40.");
            var ready = Whole("readySeconds", 0, 30);
            var lifetime = Whole("keyLifetimeHours", 1, 24 * 366);
            var organization = Get("organizationId");
            if (organization is not null && !Guid.TryParse(organization, out _))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' setting 'organizationId' must be the Organization's id (a UUID).");
            if (mode != KeyMode.Registration && (ready ?? lifetime) is not null)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' sets readySeconds or keyLifetimeHours, but upstreamKeys is not registration.");

            return new Settings(mode, pool, projectId, Seconds("keyRejectedSeconds", 600), Seconds("lockedRetrySeconds", 300),
                prefix, instance, ready ?? 1, lifetime, organization, native.AdminUrl ?? DefaultAdminUrl, hasAdmin,
                TimeSpan.FromSeconds(Whole("reconcileSeconds", 0, 86400) ?? 300));
        }
    }

    // =============================================================================================
    // secrets: exact values only
    // =============================================================================================

    /// <summary>The secret keys this provider holds (the shared and pool keys, the admin key, the keys it minted) and
    /// the Project and Organization ids, longest first, each replaced wherever it appears. No pattern: a Scaleway secret
    /// key is a bare UUID, and so is every <c>x-request-id</c>.</summary>
    public string ScrubText(UpstreamConfig upstream, string text)
    {
        if (string.IsNullOrEmpty(text) || !_settings.TryGetValue(upstream.Id, out var s)) return text;
        var minted = _registrations.Where(r => r.Key.StartsWith(upstream.Id + "\n", StringComparison.Ordinal)).Select(r => (string?)r.Value.Secret);
        var secrets = s.PoolKeys.Select(p => p.Secret).Append(upstream.ApiKey).Append(s.ProjectId)
            .Append(upstream.Native?.AdminKey).Append(s.OrganizationId).Append(_organizations.GetValueOrDefault(upstream.Id)).Concat(minted)
            .Where(v => v is { Length: >= 8 }).Distinct(StringComparer.Ordinal).OrderByDescending(v => v!.Length);
        foreach (var secret in secrets)
            text = text.Replace(secret!, "[redacted]", StringComparison.OrdinalIgnoreCase);
        return text;
    }

    // =============================================================================================
    // errors
    // =============================================================================================

    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        var (type, message) = ErrorOf(body);
        return status switch
        {
            // Missing header (the platform always sends one): the key's, as the platform's default reads a 401.
            401 => null,
            // Measured: a bad key, a key without permission, a deleted key (after about a minute) and a key of another
            // Project all answer the same 403. In shared and pool mode they are the operator's to fix, and in a pool
            // another key may work; in registration mode the platform asks the IAM API whether the key still exists
            // (ShouldRepairAsync) and mints a new one when it does not.
            403 => new UpstreamRefusal(UpstreamRefusalKind.KeyRejected),
            // Documented: an unknown route. The platform only calls routes Scaleway serves, so the model's route is gone.
            404 => new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed),
            // Documented: route_not_supported (the one 422 body the docs show), and "Model Not Found" and "Missing
            // Model" (by wording; their type is not documented). Any other 422 is about the caller's request and is
            // relayed (spec §9.8).
            // Measured: an unknown model is 422 model_not_found, "model 'x' not found".
            422 when type is "route_not_supported" or "model_not_found" || IsModelNotFound(message) => new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed),
            // Documented "Model Locked": the account (payment method), the Project's rate limit or a user budget. Never
            // a registration's own monthly limit, so account-wide: 503 with Retry-After; a pool moves to another key.
            423 => new UpstreamRefusal(UpstreamRefusalKind.CostCap, S(upstream).LockedRetrySeconds, AccountWide: true),
            429 => new UpstreamRefusal(UpstreamRefusalKind.RateLimit),
            _ => null,
        };
    }

    /// <summary>"Model Not Found" or "Missing Model" by their documented wording: the message says the model is not
    /// found, or the <c>model</c> key is missing. A 422 about another field does not match.</summary>
    internal static bool IsModelNotFound(string message) =>
        message.Contains("model", StringComparison.OrdinalIgnoreCase)
        && (message.Contains("not found", StringComparison.OrdinalIgnoreCase) || message.Contains("missing", StringComparison.OrdinalIgnoreCase));

    /// <summary>The error's type and message, from either documented shape: <c>{"error":{…}}</c> or
    /// <c>{"object":"error","type":…,"message":…}</c>.</summary>
    internal static (string Type, string Message) ErrorOf(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject o)
            {
                var e = o["error"] as JsonObject ?? ((string?)(o["object"] as JsonValue) == "error" ? o : null);
                if (e is not null)
                    return (e["type"] is JsonValue t && t.TryGetValue<string>(out var ty) ? ty : "",
                            e["message"] is JsonValue mv && mv.TryGetValue<string>(out var me) ? me : "");
            }
        }
        catch (Exception x) when (x is System.Text.Json.JsonException or InvalidOperationException or FormatException) { }
        return ("", body);
    }

    // =============================================================================================
    // the served model
    // =============================================================================================

    /// <summary>The model the answer names: <c>model</c> on a Chat Completions or Embeddings body or chunk and on a
    /// Responses body; <c>response.model</c> on a Responses stream event. Documented answers echo the id asked for, so
    /// another id is a model Scaleway sent the request to instead (its documented rerouting of retired ids).</summary>
    public IReadOnlyCollection<string> ServedModels(UpstreamConfig upstream, JsonObject answer)
    {
        var served = new List<string>(1);
        void Named(JsonNode? m) { if (m is JsonValue v && v.TryGetValue<string>(out var id) && id.Length > 0) served.Add(id); }
        Named(answer["model"]);
        Named((answer["response"] as JsonObject)?["model"]);
        return served;
    }

    // =============================================================================================
    // registration mode: one IAM application and API key per registration, minted with the admin key
    // =============================================================================================

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var upstream = request.Upstream;
        if (S(upstream).Mode != KeyMode.Registration)
            throw new NotSupportedException("Scaleway keys are the operator's in shared and pool mode; the platform keeps none per credential.");
        var registration = $"{request.Project}/{request.App}/{request.Stage}";
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = Current(upstream, registration, request);
            if (request.Blocked)
            {
                // Suspended or not approved (spec §8.10). A Scaleway key cannot be paused: the application goes (and its
                // key and membership with it), and resume mints a new one. The platform refuses the registration on
                // its own state at once; the deleted key keeps answering for about a minute (measured).
                if (current is { } gone)
                {
                    await DeleteApplicationAsync(upstream, gone.Id, ct);
                    _log.LogInformation("Scaleway {Upstream}: deleted the application of suspended {Registration}", upstream.Id, registration);
                }
                _registrations.TryRemove(slot, out _);
                return new NativeKey("", "");
            }
            if (current is { } known)
            {
                if (await LiveKeyAsync(upstream, known.Id, ct) is true)
                {
                    _registrations[slot] = known;
                    return new NativeKey(known.Id, known.Secret, known.ReadyAt);
                }
                _log.LogInformation("Scaleway {Upstream}: the key of {Registration} is gone or expiring; minting a new one", upstream.Id, registration);
                await DeleteApplicationAsync(upstream, known.Id, ct);
                _registrations.TryRemove(slot, out _);
                _confirmed.TryRemove(known.Id, out _);
            }
            var (id, secret) = await MintAsync(upstream, registration, ct);
            var seconds = S(upstream).ReadySeconds;
            var ready = seconds > 0 ? DateTimeOffset.UtcNow.AddSeconds(seconds) : (DateTimeOffset?)null;
            var minted = new Minted(id, secret, ready);
            _registrations[slot] = minted;
            _log.LogInformation("Scaleway {Upstream}: minted an application and key for {Registration}", upstream.Id, registration);
            return new NativeKey(id, secret, ready);
        }
        finally { gate.Release(); }
    }

    /// <summary>The registration's key as the platform knows it: from this provider's memory, from a live sibling
    /// credential's stored state, or from the asking credential's own state.</summary>
    private Minted? Current(UpstreamConfig upstream, string registration, NativeKeyRequest request)
    {
        if (_registrations.TryGetValue(upstream.Id + "\n" + registration, out var cached)) return cached;
        var now = DateTimeOffset.UtcNow;
        lock (_store.Gate)
            foreach (var c in _store.Doc.Credentials)
                if (c.RegistrationKey == registration && c.IsLive(now)
                    && c.Native?.GetValueOrDefault(upstream.Id) is { KeyId.Length: > 0, Secret.Length: > 0, Removed: false } st)
                    return new Minted(st.KeyId, st.Secret!, st.ReadyAt);
        // A Scaleway secret key is a UUID: anything else (a derived value) was never minted here.
        return request.KeyId is { Length: > 0 } id && Guid.TryParse(request.Key, out _) ? new Minted(id, request.Key, null) : null;
    }

    /// <summary>A registration key was refused with a 403, which Scaleway answers alike for a deleted, an expired and a
    /// not-permitted key. When the IAM API still lists a key of the application that does not expire soon, a re-mint
    /// cannot help (the 403 is a permission or a cache, not the key). Looked up at most once per
    /// <see cref="ConfirmedFor"/>, so a stray 403 does not burn an application and a key against the Organization's quota.</summary>
    public async Task<bool> ShouldRepairAsync(UpstreamConfig upstream, string? keyId, CancellationToken ct)
    {
        if (S(upstream).Mode != KeyMode.Registration || string.IsNullOrEmpty(keyId)) return true;
        var now = DateTimeOffset.UtcNow;
        if (_confirmed.TryGetValue(keyId, out var at) && now - at < ConfirmedFor) return false;
        bool? live;
        try { live = await LiveKeyAsync(upstream, keyId, ct); }
        catch (HttpRequestException e)
        {
            _log.LogWarning("Scaleway {Upstream}: could not read an application after a 403: {Message}", upstream.Id, e.Message);
            return false;
        }
        if (live is not true) return true;
        _confirmed[keyId] = now;
        return false;
    }

    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        var upstream = key.Upstream;
        if (S(upstream).Mode != KeyMode.Registration || key.KeyId.Length == 0) return;
        string? registration;
        lock (_store.Gate) registration = _store.Doc.Credentials.FirstOrDefault(c => c.Id == key.CredentialId)?.RegistrationKey;
        if (registration is null) return;
        var slot = upstream.Id + "\n" + registration;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // The key belongs to the registration: it goes with the last live credential that uses it.
            var now = DateTimeOffset.UtcNow;
            bool shared;
            lock (_store.Gate)
                shared = _store.Doc.Credentials.Any(c => c.Id != key.CredentialId && c.RegistrationKey == registration && c.IsLive(now)
                    && c.Native?.GetValueOrDefault(upstream.Id) is { Removed: false } st && st.KeyId == key.KeyId);
            if (shared) return;
            await DeleteApplicationAsync(upstream, key.KeyId, ct);
            _registrations.TryRemove(slot, out _);
            _confirmed.TryRemove(key.KeyId, out _);
            _log.LogInformation("Scaleway {Upstream}: deleted the application of {Registration}, which has no live credential left", upstream.Id, registration);
        }
        finally { gate.Release(); }
    }

    /// <summary>Every <c>reconcileSeconds</c>: deletes the applications of this platform (by name) that no credential
    /// refers to, once older than <see cref="OrphanGrace"/> (a crash between a mint and the save, a revoke whose delete
    /// failed, a data directory reset under the same <c>instance</c>). Outside registration mode it deletes every one
    /// of them, and then the group and its policy. Nothing whose name does not start with this platform's
    /// <c>{keyPrefix}{instance}-{upstream}-</c> is touched.</summary>
    public async Task MaintainAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        if (!s.HasAdmin) return;
        var now = DateTimeOffset.UtcNow;
        if (_reconciled.TryGetValue(upstream.Id, out var last) && now - last < s.Reconcile) return;
        var gate = _locks.GetOrAdd(upstream.Id + "\n#maintain", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var group = s.GroupName(upstream);
            var listed = (await ListAsync(upstream, "/iam/v1alpha1/applications", "applications", ct))
                .Where(a => Name(a) is { } n && n.StartsWith(s.OwnPrefix(upstream), StringComparison.Ordinal)).ToList();
            var referenced = new HashSet<string>(StringComparer.Ordinal);
            if (s.Mode == KeyMode.Registration)
            {
                lock (_store.Gate)
                    foreach (var c in _store.Doc.Credentials.Where(c => c.IsLive(now)))
                        if (c.Native?.GetValueOrDefault(upstream.Id) is { Removed: false, KeyId.Length: > 0 } st) referenced.Add(st.KeyId);
                referenced.UnionWith(_registrations.Values.Select(m => m.Id));
            }
            var left = 0;
            foreach (var app in listed)
            {
                var id = (string?)(app["id"] as JsonValue) ?? "";
                if (referenced.Contains(id)) continue;
                if (s.Mode == KeyMode.Registration && Created(app) is { } created && now - created < OrphanGrace) { left++; continue; }
                await DeleteApplicationAsync(upstream, id, ct);
                _confirmed.TryRemove(id, out _);
                _log.LogInformation(s.Mode == KeyMode.Registration
                    ? "Scaleway {Upstream}: deleted application {Id}, which no credential refers to"
                    : "Scaleway {Upstream}: deleted application {Id}, left from an earlier registration mode", upstream.Id, id);
            }
            if (s.Mode != KeyMode.Registration)
            {
                // The group and its policy go once no application of this platform is left.
                if (left == 0)
                {
                    foreach (var g in (await ListAsync(upstream, "/iam/v1alpha1/groups", "groups", ct)).Where(g => Name(g) == group))
                        await DeleteAsync(upstream, $"/iam/v1alpha1/groups/{Uri.EscapeDataString((string)g["id"]!)}", "delete the platform's group", ct);
                    foreach (var p in await ListAsync(upstream, "/iam/v1alpha1/policies", "policies", ct, "&policy_name=" + Uri.EscapeDataString(group)))
                        if (Name(p) == group)
                            await DeleteAsync(upstream, $"/iam/v1alpha1/policies/{Uri.EscapeDataString((string)p["id"]!)}", "delete the platform's policy", ct);
                    _groups.TryRemove(upstream.Id, out _);
                }
                lock (_store.Gate)
                {
                    foreach (var c in _store.Doc.Credentials)
                        if (c.Native?.GetValueOrDefault(upstream.Id) is { } st && (st.Secret is not null || !st.Removed))
                        {
                            st.Secret = null;   // a key of an earlier registration mode: deleted above, its value is not kept
                            st.Removed = true;
                        }
                    _store.Save();
                }
            }
            _reconciled[upstream.Id] = DateTimeOffset.UtcNow;
        }
        finally { gate.Release(); }
    }

    // ---- the IAM API ----

    /// <summary>An application, its membership in the platform's group, and its key, in that order: the key is never
    /// presented before its permission exists. A failure after the application was made deletes it.</summary>
    private async Task<(string Id, string Secret)> MintAsync(UpstreamConfig upstream, string registration, CancellationToken ct)
    {
        var s = S(upstream);
        var organization = await OrganizationAsync(upstream, ct);
        var group = await GroupAsync(upstream, organization, ct);
        var now = DateTimeOffset.UtcNow;
        JsonObject app;
        try { app = await PostAsync(upstream, "/iam/v1alpha1/applications", AppBody(NameFor(upstream, registration, now)), "create an application", ct); }
        catch (AdminException e) when (e.Status == HttpStatusCode.Conflict)
        {
            // Names are unique per Organization (measured 409): the same registration minted twice in one second.
            app = await PostAsync(upstream, "/iam/v1alpha1/applications", AppBody(NameFor(upstream, registration, now.AddSeconds(1))), "create an application", ct);
        }
        var id = (string?)(app["id"] as JsonValue) ?? throw new HttpRequestException("Scaleway IAM: the created application came without an id.");
        try
        {
            await PostAsync(upstream, $"/iam/v1alpha1/groups/{Uri.EscapeDataString(group)}/add-member", new JsonObject { ["application_id"] = id }, "add the application to the platform's group", ct);
            var key = new JsonObject { ["application_id"] = id, ["description"] = Name(app), ["default_project_id"] = s.ProjectId };
            if (s.KeyLifetimeHours is { } hours)
                key["expires_at"] = DateTimeOffset.UtcNow.AddHours(hours).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var created = await PostAsync(upstream, "/iam/v1alpha1/api-keys", key, "create an API key", ct);
            var secret = (string?)(created["secret_key"] as JsonValue);
            if (string.IsNullOrEmpty(secret)) throw new HttpRequestException("Scaleway IAM: the created key came without a secret.");
            return (id, secret);
        }
        catch (Exception e) when (e is HttpRequestException or NativeKeyUnavailableException or OperationCanceledException)
        {
            try { await DeleteApplicationAsync(upstream, id, CancellationToken.None); }
            catch (HttpRequestException cleanup)
            {
                _log.LogWarning("Scaleway {Upstream}: could not delete application {Id} of a failed mint ({Message}); reconcile will", upstream.Id, id, cleanup.Message);
            }
            throw;
        }

        JsonObject AppBody(string name) => new()
        {
            ["name"] = name, ["organization_id"] = organization,
            ["description"] = "AI platform key for one registration; managed by the platform, do not edit",
        };
    }

    /// <summary>The platform's one group at this upstream, with its one policy (Generative APIs on the Project): found
    /// by name, made when missing.</summary>
    private async Task<string> GroupAsync(UpstreamConfig upstream, string organization, CancellationToken ct)
    {
        if (_groups.TryGetValue(upstream.Id, out var known)) return known;
        var gate = _locks.GetOrAdd(upstream.Id + "\n#group", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_groups.TryGetValue(upstream.Id, out known)) return known;
            var s = S(upstream);
            var name = s.GroupName(upstream);
            var id = (await ListAsync(upstream, "/iam/v1alpha1/groups", "groups", ct)).Where(g => Name(g) == name).Select(g => (string?)g["id"]).FirstOrDefault();
            id ??= (string?)(await PostAsync(upstream, "/iam/v1alpha1/groups", new JsonObject
            {
                ["name"] = name, ["organization_id"] = organization,
                ["description"] = "AI platform: the applications of its per-registration keys; managed by the platform, do not edit",
            }, "create the platform's group", ct))["id"] ?? throw new HttpRequestException("Scaleway IAM: the created group came without an id.");
            var policies = await ListAsync(upstream, "/iam/v1alpha1/policies", "policies", ct,
                "&policy_name=" + Uri.EscapeDataString(name) + "&group_ids=" + Uri.EscapeDataString(id));
            if (!policies.Any(p => Name(p) == name))
                await PostAsync(upstream, "/iam/v1alpha1/policies", new JsonObject
                {
                    ["name"] = name, ["organization_id"] = organization, ["group_id"] = id,
                    ["description"] = "AI platform: Generative APIs inference on one Project, nothing else; managed by the platform",
                    ["rules"] = new JsonArray(new JsonObject
                    {
                        ["permission_set_names"] = new JsonArray(PermissionSet),
                        ["project_ids"] = new JsonArray(s.ProjectId),
                    }),
                }, "create the platform's policy", ct);
            _groups[upstream.Id] = id;
            return id;
        }
        finally { gate.Release(); }
    }

    /// <summary>The Organization: the setting, or the one the Project belongs to (measured: the Account API answers it
    /// to an admin key).</summary>
    private async Task<string> OrganizationAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        if (s.OrganizationId is { } named) return named;
        if (_organizations.TryGetValue(upstream.Id, out var known)) return known;
        using var response = await AdminAsync(upstream, HttpMethod.Get, $"/account/v3/projects/{Uri.EscapeDataString(s.ProjectId!)}", null, ct);
        if (!response.IsSuccessStatusCode) throw await AdminErrorAsync(response, "read the Project's Organization (set organizationId)", ct);
        var organization = (string?)((await ReadAsync(response, ct))["organization_id"] as JsonValue)
            ?? throw new HttpRequestException("Scaleway Account API: the Project came without an Organization.");
        _organizations[upstream.Id] = organization;
        return organization;
    }

    /// <summary>True: the application exists and has a key that does not expire within <see cref="ExpiryMargin"/>.
    /// False: it does not (deleted, or its key gone or expiring). The list answer carries no secret (measured).</summary>
    private async Task<bool?> LiveKeyAsync(UpstreamConfig upstream, string applicationId, CancellationToken ct)
    {
        using var response = await AdminAsync(upstream, HttpMethod.Get,
            $"/iam/v1alpha1/api-keys?application_id={Uri.EscapeDataString(applicationId)}&page_size=10", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        if (!response.IsSuccessStatusCode) throw await AdminErrorAsync(response, "list an application's keys", ct);
        var keys = (await ReadAsync(response, ct))["api_keys"] as JsonArray ?? [];
        var soon = DateTimeOffset.UtcNow + ExpiryMargin;
        return keys.OfType<JsonObject>().Any(k => (string?)(k["application_id"] as JsonValue) == applicationId
            && (k["expires_at"] is not JsonValue v || !v.TryGetValue<string>(out var t)
                || !DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) || expires > soon));
    }

    /// <summary>Deletes an application of this platform, which deletes its keys and group membership (measured). Gone
    /// already (404) is fine.</summary>
    private Task DeleteApplicationAsync(UpstreamConfig upstream, string id, CancellationToken ct) =>
        DeleteAsync(upstream, $"/iam/v1alpha1/applications/{Uri.EscapeDataString(id)}", "delete an application", ct);

    private string NameFor(UpstreamConfig upstream, string registration, DateTimeOffset now)
    {
        var own = S(upstream).OwnPrefix(upstream);
        var time = "-" + now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var part = Safe(registration.Replace('/', '.'));
        var room = 64 - own.Length - time.Length;
        if (part.Length > room)
        {
            // Too long for Scaleway's 64 runes: its start and a hash of the whole, so two registrations stay apart.
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(registration)))[..6];
            part = part[..Math.Max(0, room - 7)] + "-" + hash;
        }
        return own + part + time;
    }

    /// <summary>Every page of a list (<c>page_size</c> 100), scoped to the Organization.</summary>
    private async Task<List<JsonObject>> ListAsync(UpstreamConfig upstream, string path, string member, CancellationToken ct, string query = "")
    {
        var organization = await OrganizationAsync(upstream, ct);
        var all = new List<JsonObject>();
        for (var page = 1; page <= 50; page++)
        {
            using var response = await AdminAsync(upstream, HttpMethod.Get,
                $"{path}?organization_id={Uri.EscapeDataString(organization)}&page_size=100&page={page}{query}", null, ct);
            if (!response.IsSuccessStatusCode) throw await AdminErrorAsync(response, $"list {member}", ct);
            var answer = await ReadAsync(response, ct);
            var items = (answer[member] as JsonArray ?? []).OfType<JsonObject>().ToList();
            all.AddRange(items);
            var total = answer["total_count"] is JsonValue t && t.TryGetValue<int>(out var n) ? n : all.Count;
            if (items.Count == 0 || all.Count >= total) break;
        }
        return all;
    }

    private async Task<JsonObject> PostAsync(UpstreamConfig upstream, string path, JsonObject body, string what, CancellationToken ct)
    {
        using var response = await AdminAsync(upstream, HttpMethod.Post, path, body, ct);
        if (!response.IsSuccessStatusCode) throw await AdminErrorAsync(response, what, ct);
        return await ReadAsync(response, ct);
    }

    private async Task DeleteAsync(UpstreamConfig upstream, string path, string what, CancellationToken ct)
    {
        using var response = await AdminAsync(upstream, HttpMethod.Delete, path, null, ct);
        if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.NotFound) throw await AdminErrorAsync(response, what, ct);
    }

    private async Task<HttpResponseMessage> AdminAsync(UpstreamConfig upstream, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, S(upstream).AdminUrl + path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("X-Auth-Token", upstream.Native?.AdminKey ?? "");
        var response = await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
        await response.Content.LoadIntoBufferAsync(ct);
        return response;
    }

    private static string? Name(JsonObject o) => (string?)(o["name"] as JsonValue);

    private static DateTimeOffset? Created(JsonObject o) =>
        o["created_at"] is JsonValue v && v.TryGetValue<string>(out var t)
        && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? throw new HttpRequestException("Scaleway IAM answered without a JSON object.");

    /// <summary>An IAM call refused: status and the body's <c>type</c> only, since IAM's messages and details name
    /// resource ids. A quota reached (<c>quotas_exceeded</c>, the Go SDK's type) is the platform's
    /// <c>upstream_capacity_exhausted</c>.</summary>
    private static async Task<Exception> AdminErrorAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        string? type = null;
        try { type = (string?)((JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject)?["type"] as JsonValue); }
        catch (JsonException) { }
        if (type == "quotas_exceeded")
            return new NativeKeyUnavailableException("The model service allows no further keys for this platform right now.", capacityExhausted: true);
        return new AdminException($"Scaleway IAM: could not {what}: {(int)response.StatusCode}{(type is null ? "" : " " + type)}.", response.StatusCode);
    }

    private sealed class AdminException(string message, HttpStatusCode status) : HttpRequestException(message, null, status)
    {
        public HttpStatusCode Status { get; } = status;
    }

    /// <summary>A name segment: lowercase letters, digits, dots and hyphens.</summary>
    private static string Safe(string value) =>
        new(value.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-' ? c : '-').ToArray());

    // =============================================================================================
    // pool mode
    // =============================================================================================

    public string? PickKey(UpstreamConfig upstream, CredentialRecord credential)
    {
        var s = S(upstream);
        if (s.Mode != KeyMode.Pool) return upstream.ApiKey;
        var now = DateTimeOffset.UtcNow;
        var members = s.PoolKeys.Where(k => k.Secret is not null).ToList();
        if (members.Count == 0) return null;
        var open = members.Where(k => !(_parked.TryGetValue(Slot(upstream, k.Name), out var until) && until > now)).ToList();
        // Every key parked: present one anyway, so the caller gets the service's own verdict in the protocol's terms.
        var from = open.Count > 0 ? open : members;
        return from[(int)((uint)Interlocked.Increment(ref _next) % (uint)from.Count)].Secret;
    }

    public Task<bool> KeyRefusedAsync(UpstreamConfig upstream, string key, UpstreamRefusal refusal, CancellationToken ct)
    {
        var s = S(upstream);
        // Only a refused key is the key's own. A 423 and a 429 come from limits on the whole account or Project (the
        // payment method, a limit of 0, the Organization's quota, the Project's rate limit), so another key of the same
        // Project would be refused alike: no retry, and no key is parked for it.
        if (s.Mode != KeyMode.Pool || refusal.Kind != UpstreamRefusalKind.KeyRejected) return Task.FromResult(false);
        var member = s.PoolKeys.FirstOrDefault(k => k.Secret == key);
        if (member.Name is null) return Task.FromResult(false);
        var seconds = s.KeyRejectedSeconds;
        var now = DateTimeOffset.UtcNow;
        _parked[Slot(upstream, member.Name)] = now.AddSeconds(Math.Max(1, seconds));
        _log.LogWarning("Scaleway {Upstream}: pool key {Member} refused ({Kind}); skipped for {Seconds} s", upstream.Id, member.Name, refusal.Kind, seconds);
        var another = s.PoolKeys.Any(k => k.Secret is not null && k.Name != member.Name
            && !(_parked.TryGetValue(Slot(upstream, k.Name), out var until) && until > now));
        return Task.FromResult(another);
    }

    private static string Slot(UpstreamConfig upstream, string member) => upstream.Id + "\n" + member;

    // =============================================================================================
    // the operator's report
    // =============================================================================================

    public Task<int> RotateAsync(UpstreamConfig upstream, CancellationToken ct) => Task.FromResult(0);   // the keys are the operator's

    /// <summary>The mode, the keys by ordinal with whether they are being skipped, and where the geography comes from. No
    /// key value, no Project id. Scaleway's usage and billing are in its console and Cockpit, not read here.</summary>
    public Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var members = s.Mode switch
        {
            KeyMode.Pool => s.PoolKeys,
            KeyMode.Registration => [],
            _ => [("shared", upstream.ApiKey)],
        };
        var keys = new JsonArray();
        var now = DateTimeOffset.UtcNow;
        foreach (var (name, secret) in members)
        {
            var row = new JsonObject { ["key"] = name };
            if (secret is null) row["error"] = "no value configured";
            if (_parked.TryGetValue(Slot(upstream, name), out var until) && until > now) row["skippedUntil"] = Time.Iso(until);
            keys.Add(row);
        }
        return Task.FromResult<JsonObject?>(new JsonObject
        {
            ["upstream"] = upstream.Id,
            ["mode"] = s.Mode.ToString().ToLowerInvariant(),
            ["keys"] = keys,
            ["projectScoped"] = s.ProjectId is not null,
            // Registration mode: how many registrations hold a key this process minted or found. Ids stay out.
            ["registrationKeys"] = s.Mode == KeyMode.Registration ? _registrations.Keys.Count(k => k.StartsWith(upstream.Id + "\n", StringComparison.Ordinal)) : null,
            ["perKeyCap"] = "none: Scaleway has no spending limit per key; the platform's own limits apply",
            // Nothing is pinned on the request: the geography is Scaleway's documentation, not the platform's enforcement.
            ["geography"] = new JsonObject
            {
                ["attestation"] = "declared",
                ["source"] = "Scaleway documents Serverless models as hosted in Paris, with other European locations possible after notice",
            },
            ["meteredBy"] = "platform",
        });
    }
}
