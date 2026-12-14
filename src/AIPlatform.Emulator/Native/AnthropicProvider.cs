using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// The Anthropic API as an upstream (<c>https://api.anthropic.com</c>: the Messages API at <c>/v1/messages</c> and
/// <c>/v1/messages/count_tokens</c>, and, when a model lists <c>openai.chat</c>, its OpenAI SDK compatibility
/// endpoint <c>/v1/chat/completions</c>).
/// <para>
/// <b>Keys.</b> The Anthropic API cannot create API keys (its Admin API reads, renames, deactivates and archives
/// them; keys are made in the Console). So the upstream-key toggle of this provider (<c>settings.upstreamKeys</c>) is:
/// </para>
/// <list type="bullet">
/// <item><c>shared</c> (default): one key the operator made, in the upstream's <c>apiKeyVariable</c>.</item>
/// <item><c>pool</c>: that key and the keys in <c>native.poolKeyVariables</c>, all made by the operator. Requests
/// are spread over them. A key the API refuses (401) is skipped; with an admin key the platform reads each key's
/// status and <c>expires_at</c> (matched by the key's <c>partial_key_hint</c>, never by sending it anywhere), skips
/// inactive, archived and expired keys, warns about keys that expire soon, and an operator can take one key out of
/// rotation and back (<c>POST /api/v1/admin/upstreams/{id}/keys/{member}/suspend|resume</c>), which sets the key's
/// status at Anthropic. Rate limits and spend limits are the organisation's, not a key's, so a 429 is never retried
/// on another key.</item>
/// </list>
/// <para>
/// <b>Attribution</b> (<c>settings.attribution</c>: <c>on</c> by default, <c>off</c>, <c>required</c>): one Anthropic
/// user profile per registration (<c>POST /v1/user_profiles</c>, with an inference key of the developer role or
/// higher; never the admin key, which cannot), its <c>uprof_</c> id kept in the platform's state (creating is not
/// idempotent) and sent as <c>anthropic-user-profile-id</c> on every upstream request of that registration, so a
/// safety restriction lands on that registration and not on the whole organisation. A caller's own value of that
/// header is never forwarded. The profile carries no name and no email: <c>access_type</c> (default
/// <c>application</c>), <c>external_user_details.reference_id</c> = an opaque id derived from the registration, and
/// <c>metadata</c> naming this platform instance. Reconcile adopts a profile whose state was lost and deletes this
/// instance's duplicates. A profile id the API refuses (a 400 that names the exact id sent; never a caller's own
/// field of a similar name) is dropped, re-created once through the same back-off and the request retried, unless
/// Anthropic restricted that profile, which is kept;
/// failing that the caller gets a 502, never the 400. With <c>on</c> a profile that cannot be created (role, rate
/// limit) is retried after a back-off and the request goes out unattributed; with <c>required</c> it is refused.
/// </para>
/// <para>
/// <b>Admin key</b> (optional, <c>native.adminKeyVariable</c>; never needed for <c>shared</c>): used only by the
/// platform, for the Usage and Cost Analytics API (reconciliation, filtered to the keys the platform holds, which
/// is key-wide traffic, and the profiles it made), the organisation's and workspaces' rate limits, and key status in a pool. All of it is served to
/// platform admins only (<c>GET /api/v1/admin/upstreams/{id}/native-usage</c>). Cost amounts arrive as decimal
/// strings in cents of USD and are reported in USD; the data lags up to a few hours (<c>dataRefreshedAt</c>).
/// </para>
/// <para>
/// <b>HARD RULE: an Anthropic key never reaches a consumer</b>, not in an answer, discovery, an error, a log or a
/// header. Consumers hold the platform's own <c>aip_</c> keys only. Every <c>sk-ant-…</c> string is scrubbed from
/// upstream error bodies and response headers, whichever key it is. Handing upstream keys out is an open question
/// for spec Draft 3 and is not implemented. A key per registration (an Anthropic workspace per registration) is not
/// implemented either: it needs a key made in the Console per workspace, or workload identity federation (short-lived
/// tokens per workspace via a federation rule that trusts the platform's OIDC issuer), which is the Draft 3 path.
/// </para>
/// <para>
/// <b>Wire facts</b> (measured 2026-12-13): the API reads the key from <c>x-api-key</c> and from
/// <c>Authorization: Bearer</c> on every path; the platform sends <c>x-api-key</c> only. <c>anthropic-version</c> is
/// required on Messages and models (a 400 without it) and not on <c>/v1/chat/completions</c>. An unknown, inactive
/// or archived key all answer <c>401 authentication_error "invalid x-api-key"</c>; an unknown model answers
/// <c>404 not_found_error "model: …"</c> (OpenAI-shaped on the compatibility path); a malformed or foreign user
/// profile id answers 400 naming it; a deleted profile's id is still accepted. There is no <c>/v1/responses</c>.
/// Every answer carries <c>request-id</c>, <c>anthropic-organization-id</c>, <c>anthropic-workspace-id</c> and the
/// organisation's <c>anthropic-ratelimit-*</c> numbers: none of them reaches the caller (spec §9.8; the rate-limit
/// numbers are the whole organisation's, not the caller's).
/// </para>
/// <para>
/// <b>Compliance-affecting members</b> (<see cref="RequestFields"/>, both data planes): <c>user_profile_id</c> is the
/// platform's (a caller's is removed); <c>inference_geo</c> follows the model's declared geography (US: pinned to <c>us</c>, added when
/// absent; <c>unknown</c>, i.e. unpinned: only Anthropic's <c>global</c>; anything else stops the platform at start); <c>speed</c> other than
/// <c>standard</c> (fast mode, premium priced) and <c>service_tier</c> other than <c>auto</c>/<c>standard_only</c>
/// are refused unless the operator allows them in <c>requestFields</c>. <c>anthropic-workspace-id</c> and
/// <c>anthropic-user-profile-id</c> request headers never go upstream.
/// </para>
/// <para>Config:</para>
/// <code>
/// { "id": "anthropic", "kind": "openai-compatible", "baseUrl": "https://api.anthropic.com/v1",
///   "anthropicBaseUrl": "https://api.anthropic.com", "apiKeyVariable": "ANTHROPIC_KEY",
///   "native": { "kind": "anthropic", "adminKeyVariable": "ANTHROPIC_ADMIN_KEY", "poolKeyVariables": ["ANTHROPIC_KEY_2"],
///     "settings": { "upstreamKeys": "pool", "attribution": "on" } } }
/// </code>
/// <para>Settings: <c>upstreamKeys</c> (<c>shared</c> | <c>pool</c>), <c>attribution</c> (<c>on</c> | <c>off</c> |
/// <c>required</c>), <c>accessType</c> (<c>application</c> | <c>passthrough</c>), <c>instance</c> (default derived
/// from the platform's data directory secret), <c>reconcileSeconds</c> (default 300), <c>expiryWarningHours</c>
/// (default 72), <c>anthropicVersion</c> (sent when the caller sent none; default <c>2023-06-01</c>), <c>betas</c>
/// (a comma list: a request naming another <c>anthropic-beta</c> value is refused with 400, the header is never
/// edited; default all), <c>referencePrefix</c> (the start of a
/// profile's opaque reference; default <c>aipreg_</c>). <c>adminUrl</c> defaults to
/// <c>https://api.anthropic.com/v1/organizations</c>.</para>
/// </summary>
public sealed class AnthropicProvider : INativeKeyProvider, INativeKeyAdmin, INativeKeyPoolAdmin
{
    public const string ProviderKind = "anthropic";
    public const string DefaultAdminUrl = "https://api.anthropic.com/v1/organizations";
    public const string ApiVersion = "2023-06-01";
    public const string AnalyticsBeta = "analytics-usage-cost-2026-08-24";
    public const string ProfileHeader = "anthropic-user-profile-id";

    public enum KeyMode { Shared, Pool }
    public enum AttributionMode { Off, On, Required }

    /// <summary>Identifiers and organisation-wide numbers the service puts on every answer, and the attribution header
    /// a caller must not set (the list applies to both directions).</summary>
    private static readonly string[] UpstreamHeaders =
    [
        "anthropic-organization-id", "anthropic-workspace-id", ProfileHeader, "anthropic-ratelimit-", "request-id",
        "traceresponse", "server-timing",
        // The OpenAI SDK compatibility endpoint names the same things the OpenAI way (measured 2026-12-13).
        "x-ratelimit-", "x-request-id",
    ];

    /// <summary>The body form of the attribution header: the Messages API takes <c>user_profile_id</c> in the body too
    /// (measured 2026-12-13), and uses it when no header is present. The platform owns both: a caller's is removed.</summary>
    private static readonly string[] OwnedBodyFields = ["user_profile_id"];

    private static readonly NativeCapabilities SharedCaps = new(KeyHeader: "x-api-key", UpstreamOnlyHeaderPrefixes: UpstreamHeaders,
        PlatformOwnedBodyFields: OwnedBodyFields);
    private static readonly NativeCapabilities MaintainedSharedCaps = SharedCaps with { Maintained = true };
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true, Maintained = true };

    /// <summary>Anything shaped like an Anthropic key: <c>sk-ant-</c> and what follows it.</summary>
    private static readonly Regex KeyShape = new(@"sk-ant-[A-Za-z0-9_\-]*", RegexOptions.Compiled);
    /// <summary>The <c>request_id</c> member of an error body (an upstream identifier, spec §9.8).</summary>
    private static readonly Regex RequestIdMember = new("\"request_id\"\\s*:\\s*\"[^\"]*\"", RegexOptions.Compiled);

    private readonly IHttpClientFactory _http;
    private readonly PlatformStore _store;
    private readonly ILogger<AnthropicProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Member>> _pools = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _profileBackoff = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _reconciled = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonObject> _catalog = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>How long after a failed profile create the platform does not try again for that registration.</summary>
    internal static TimeSpan ProfileBackoff { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a pool key the API refused (401) is skipped when its status cannot be read.</summary>
    internal static TimeSpan RefusedFor { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>How long the platform waits for a user profile to be made before it backs off.</summary>
    internal static TimeSpan ProfileCreateTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A profile younger than this is not deleted as a duplicate: its create may still be on its way back.</summary>
    internal static TimeSpan YoungProfile { get; set; } = TimeSpan.FromMinutes(2);

    public AnthropicProvider(IHttpClientFactory http, EmulatorConfig config, PlatformStore store, ILogger<AnthropicProvider> log)
    {
        (_http, _store, _log) = (http, store, log);
        foreach (var upstream in config.Upstreams)
            if (string.Equals(upstream.Native?.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase))
            {
                var s = Settings.Read(upstream, store);
                _settings[upstream.Id] = s;
                var secrets = new List<string>();
                if (upstream.ApiKey is { Length: > 0 } first) secrets.Add(first);
                foreach (var k in upstream.Native!.PoolKeys) if (!secrets.Contains(k, StringComparer.Ordinal)) secrets.Add(k);
                _pools[upstream.Id] = secrets.Select((secret, i) => new Member(i + 1, secret)).ToList();
                foreach (var model in config.Models.Where(m => config.FindUpstream(m.Upstream)?.Id == upstream.Id)) InferenceGeoOf(upstream, model);
            }
    }

    // =============================================================================================
    // compliance-affecting request members
    // =============================================================================================

    /// <summary>The <c>inference_geo</c> the platform enforces for a model, from its declared geography: <c>us</c>
    /// when it declares the US only (pinned on every Messages request, so the workspace's default cannot send it
    /// elsewhere), Anthropic's <c>global</c> when it declares <c>unknown</c>: nothing is pinned, so spec §12.1/§12.3
    /// [D9.6-6] publishes <c>unknown</c>, never <c>global</c> (a Draft 2 <c>global</c> declaration is read as
    /// <c>unknown</c> at load). A caller's <c>us</c> is refused there: it costs 1.1× and is not what the platform
    /// declares. Anthropic offers no other inference geography, and the OpenAI SDK compatibility
    /// endpoint takes none, so any other declaration, or a US model over <c>openai.chat</c>, stops the platform at
    /// start: discovery must publish only what the platform enforces (spec §12.1).</summary>
    internal static string InferenceGeoOf(UpstreamConfig upstream, ModelConfig model)
    {
        var geo = model.Geography;
        if (geo.Count > 0 && geo.All(g => string.Equals(g, "US", StringComparison.OrdinalIgnoreCase)))
        {
            if (model.Protocols.Contains("openai.chat"))
                throw new InvalidOperationException(
                    $"Model '{model.Id}' on upstream '{upstream.Id}' declares geography US, but Anthropic's OpenAI SDK compatibility endpoint takes no inference_geo, so openai.chat could not keep it there. Serve it over anthropic.messages only.");
            return "us";
        }
        if (geo.Count > 0 && geo.All(g => string.Equals(g, Geo.Unknown, StringComparison.OrdinalIgnoreCase) || string.Equals(g, "global", StringComparison.OrdinalIgnoreCase)))
            return "global";
        throw new InvalidOperationException(
            $"Model '{model.Id}' on upstream '{upstream.Id}' declares geography {string.Join(", ", geo)}, but the Anthropic API runs inference either unpinned (inference_geo 'global') or in the 'US'. Declare unknown or US.");
    }

    /// <summary><c>user_profile_id</c> is the platform's (<see cref="NativeCapabilities.PlatformOwnedBodyFields"/>);
    /// <c>inference_geo</c> follows the model (<see cref="InferenceGeoOf"/>) and is locked; <c>speed</c> and
    /// <c>service_tier</c> keep the protocol's baseline (standard speed; <c>auto</c> or <c>standard_only</c>).</summary>
    public IReadOnlyList<FieldRule> RequestFields(UpstreamConfig upstream, string protocol, ModelConfig model)
    {
        if (protocol == DataPlane.Anthropic)
            return InferenceGeoOf(upstream, model) == "us"
                ? [FieldRule.Pin("inference_geo", "us", "this model is declared to run in the US", locked: true)]
                : [new FieldRule("inference_geo", FieldAction.Allow, "this model is declared unknown (Anthropic's global inference); US-only inference is priced at 1.1× and is not what the platform declares") { Allowed = ["global"], Locked = true }];
        // The compatibility endpoint takes no inference_geo; a caller's would be ignored or refused there.
        return [FieldRule.Refuse("inference_geo", "not available over the OpenAI SDK compatibility endpoint", locked: true)];
    }

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities => SharedCaps;

    public NativeCapabilities CapabilitiesFor(UpstreamConfig upstream)
    {
        if (!_settings.TryGetValue(upstream.Id, out var s)) return SharedCaps;
        if (s.Mode == KeyMode.Pool) return PoolCaps;
        return s.Attribution != AttributionMode.Off || s.HasAdmin ? MaintainedSharedCaps : SharedCaps;
    }

    public KeyMode ModeOf(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s.Mode : KeyMode.Shared;

    /// <summary>The settings of one upstream, read and checked once at start.</summary>
    internal sealed record Settings(KeyMode Mode, AttributionMode Attribution, string AccessType, string Instance, TimeSpan Reconcile,
        TimeSpan ExpiryWarning, string Version, IReadOnlySet<string>? Betas, string AdminUrl, string ApiUrl, bool HasAdmin, string ReferencePrefix)
    {
        public static Settings Read(UpstreamConfig upstream, PlatformStore store)
        {
            var native = upstream.Native!;
            string? Get(string name) => native.Settings.GetValueOrDefault(name) is { Length: > 0 } v ? v.Trim() : null;
            int Int(string name, int fallback, int min)
            {
                if (Get(name) is not { } raw) return fallback;
                if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min)
                    throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.{name} must be a whole number ≥ {min}.");
                return n;
            }
            var mode = (Get("upstreamKeys") ?? "shared").ToLowerInvariant() switch
            {
                "shared" => KeyMode.Shared,
                "pool" => KeyMode.Pool,
                var other => throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}': native.settings.upstreamKeys '{other}'. Use shared or pool: the Anthropic API cannot create keys, so a key per registration needs a key made in the Console per workspace or workload identity federation (not implemented)."),
            };
            var attribution = (Get("attribution") ?? "on").ToLowerInvariant() switch
            {
                "on" or "true" => AttributionMode.On,
                "off" or "false" => AttributionMode.Off,
                "required" => AttributionMode.Required,
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.attribution '{other}'. Use on, off or required."),
            };
            var access = (Get("accessType") ?? "application").ToLowerInvariant();
            if (access is not ("application" or "passthrough"))
                throw new InvalidOperationException($"Upstream '{upstream.Id}': native.settings.accessType '{access}'. Use application or passthrough.");
            if (native.IsCaller)
                throw new InvalidOperationException($"Upstream '{upstream.Id}': the Anthropic API chooses its key values, so native.keys cannot be 'caller'.");
            if (string.IsNullOrEmpty(upstream.ApiKey) && native.PoolKeys.Count == 0)
                throw new InvalidOperationException($"Upstream '{upstream.Id}': no Anthropic key. Put one in apiKeyVariable (and, for a pool, more in native.poolKeyVariables).");
            if (string.IsNullOrEmpty(upstream.AnthropicBaseUrl))
                throw new InvalidOperationException($"Upstream '{upstream.Id}': native kind 'anthropic' needs anthropicBaseUrl (the API's origin).");
            var betas = Get("betas") is { } list
                ? new HashSet<string>(list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.Ordinal)
                : null;
            var instance = Get("instance")
                ?? "aip-" + Convert.ToHexStringLower(HMACSHA256.HashData(store.UpstreamSecret, Encoding.UTF8.GetBytes("anthropic-instance")))[..10];
            return new Settings(mode, attribution, access, instance, TimeSpan.FromSeconds(Int("reconcileSeconds", 300, 0)),
                TimeSpan.FromHours(Int("expiryWarningHours", 72, 0)), Get("anthropicVersion") ?? ApiVersion, betas,
                (native.AdminUrl ?? DefaultAdminUrl).TrimEnd('/'), upstream.AnthropicBaseUrl!.TrimEnd('/') + "/v1", !string.IsNullOrEmpty(native.AdminKey),
                Get("referencePrefix") ?? "aipreg_");
        }
    }

    private Settings S(UpstreamConfig upstream) => _settings[upstream.Id];

    // =============================================================================================
    // the per-credential seam: never used, the platform holds no key per credential here
    // =============================================================================================

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) => Task.FromResult(new NativeKey("", request.Upstream.ApiKey ?? ""));
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

    // =============================================================================================
    // pool
    // =============================================================================================

    /// <summary>One operator-made key of a pool. The secret lives in memory only (it comes from the environment at
    /// every start); what the Admin API says about it is refreshed by reconcile.</summary>
    private sealed class Member(int index, string secret)
    {
        public int Index { get; } = index;
        public string Secret { get; } = secret;
        public string Name => $"key-{Index}";
        public string? ApiKeyId { get; set; }
        public string? KeyName { get; set; }
        public string? Status { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        /// <summary>Taken out of rotation by an operator (without an admin key only here, in memory).</summary>
        public bool Suspended { get; set; }
        /// <summary>Refused by the API: not picked before this time.</summary>
        public DateTimeOffset? RefusedUntil { get; set; }

        public bool Usable(DateTimeOffset now) => !Suspended && Status is null or "active"
            && (ExpiresAt is null || ExpiresAt > now) && (RefusedUntil is null || RefusedUntil <= now);
    }

    private List<Member> Members(UpstreamConfig upstream) => _pools.TryGetValue(upstream.Id, out var m) ? m : [];

    public string? PickKey(UpstreamConfig upstream, CredentialRecord credential) => Pick(upstream);

    private string? Pick(UpstreamConfig upstream)
    {
        if (ModeOf(upstream) != KeyMode.Pool) return upstream.ApiKey;
        var now = DateTimeOffset.UtcNow;
        var members = Members(upstream);
        lock (members)
        {
            var open = members.Where(m => m.Usable(now)).ToList();
            return open.Count == 0 ? null : open[(int)((uint)Interlocked.Increment(ref _next) % (uint)open.Count)].Secret;
        }
    }

    public async Task<bool> KeyRefusedAsync(UpstreamConfig upstream, string key, UpstreamRefusal refusal, CancellationToken ct)
    {
        // Rate and spend limits are the organisation's: another key of the same organisation gets the same answer.
        if (ModeOf(upstream) != KeyMode.Pool || refusal.Kind != UpstreamRefusalKind.KeyRejected) return false;
        var members = Members(upstream);
        Member? member;
        lock (members) member = members.FirstOrDefault(m => m.Secret == key);
        if (member is null) return false;
        var now = DateTimeOffset.UtcNow;
        string? status = null;
        if (S(upstream).HasAdmin && member.ApiKeyId is { } id)
        {
            try { status = (string?)(await AdminGetAsync(upstream, $"/api_keys/{Uri.EscapeDataString(id)}", ct))?["status"]; }
            catch (HttpRequestException e) { _log.LogWarning("Anthropic {Upstream}: could not read the status of pool {Member}: {Message}", upstream.Id, member.Name, e.Message); }
        }
        lock (members)
        {
            if (status is not null) member.Status = status;
            // An active key the API still refuses is skipped for a while; an inactive, archived or expired one stays out
            // until reconcile reads it active again.
            member.RefusedUntil = now + RefusedFor;
            _log.LogWarning("Anthropic {Upstream}: pool {Member} ({Id}) was refused (status {Status}); skipped", upstream.Id, member.Name, member.ApiKeyId ?? "unmatched", status ?? "unknown");
            return members.Any(m => m != member && m.Usable(now));
        }
    }

    public async Task<JsonObject?> KeysAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        await MaintainAsync(upstream, ct);
        var now = DateTimeOffset.UtcNow;
        var members = Members(upstream);
        var rows = new JsonArray();
        lock (members)
            foreach (var m in members) rows.Add(MemberJson(upstream, m, now));
        return new JsonObject { ["upstream"] = upstream.Id, ["mode"] = ModeName(ModeOf(upstream)), ["adminKey"] = S(upstream).HasAdmin, ["keys"] = rows };
    }

    private JsonObject MemberJson(UpstreamConfig upstream, Member m, DateTimeOffset now) => new()
    {
        ["member"] = m.Name, ["apiKeyId"] = m.ApiKeyId, ["name"] = m.KeyName, ["status"] = m.Status ?? (S(upstream).HasAdmin ? "unmatched" : "unknown"),
        ["expiresAt"] = m.ExpiresAt is { } e ? Time.Iso(e) : null,
        ["expiresSoon"] = m.ExpiresAt is { } x && x - now < S(upstream).ExpiryWarning,
        ["suspended"] = m.Suspended, ["inRotation"] = m.Usable(now),
    };

    public async Task<JsonObject?> SetSuspendedAsync(UpstreamConfig upstream, string member, bool suspended, CancellationToken ct)
    {
        // Shared mode has one key and no rotation: suspending it would take the whole upstream down (with an admin
        // key: deactivate it at the organisation), or claim an effect it does not have. The key list stays readable.
        if (ModeOf(upstream) != KeyMode.Pool)
            throw new NativeKeyUnavailableException($"Upstream '{upstream.Id}' uses one shared key and has no key pool: nothing is taken out of rotation or changed at the organisation.");
        var members = Members(upstream);
        Member? m;
        lock (members) m = members.FirstOrDefault(x => x.Name == member || x.ApiKeyId == member);
        if (m is null) return null;
        if (S(upstream).HasAdmin)
        {
            await ReconcileKeysAsync(upstream, ct);
            if (m.ApiKeyId is not { } id)
                throw new NativeKeyUnavailableException($"Pool {m.Name} does not match exactly one key of the organisation, so its status is not changed there.");
            // Read back right before the change: only a key whose hint still matches this member is ever touched.
            var key = await AdminGetAsync(upstream, $"/api_keys/{Uri.EscapeDataString(id)}", ct);
            if (key is null || !HintMatches((string?)key["partial_key_hint"], m.Secret))
                throw new NativeKeyUnavailableException($"Pool {m.Name}: the organisation's key {id} no longer matches it; nothing changed.");
            var wanted = suspended ? "inactive" : "active";
            using var response = await AdminSendAsync(upstream, HttpMethod.Post, $"/api_keys/{Uri.EscapeDataString(id)}", new JsonObject { ["status"] = wanted }, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "change a key's status", ct);
            lock (members) m.Status = wanted;
            _log.LogInformation("Anthropic {Upstream}: pool {Member} ({Id}) set {Status} at the organisation", upstream.Id, m.Name, id, wanted);
        }
        lock (members)
        {
            m.Suspended = suspended;
            if (!suspended) m.RefusedUntil = null;
            return MemberJson(upstream, m, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Not a thing at Anthropic: keys are made in the Console. Rotation is the operator's: add the new key
    /// to the pool, restart, suspend the old one.</summary>
    public Task<int> RotateAsync(UpstreamConfig upstream, CancellationToken ct) => Task.FromResult(0);

    // =============================================================================================
    // per-request headers: attribution, version default, beta allow-list
    // =============================================================================================

    public async Task<IReadOnlyList<KeyValuePair<string, string?>>?> RequestHeadersAsync(UpstreamConfig upstream, CredentialRecord credential,
        IHeaderDictionary caller, CancellationToken ct)
    {
        var s = S(upstream);
        var headers = new List<KeyValuePair<string, string?>>();
        if (caller["anthropic-version"].ToString().Length == 0) headers.Add(new("anthropic-version", s.Version));
        // Spec §9.1: anthropic-beta travels unchanged. With an allow-list a value not on it refuses the request (a 400,
        // before any profile is made); the header itself is never edited.
        if (s.Betas is { } allowed && caller["anthropic-beta"].ToString() is { Length: > 0 } asked
            && asked.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault(b => !allowed.Contains(b)) is { } refused)
            throw new NativeRequestRefusedException($"anthropic-beta: '{refused}' is not offered by this platform.");
        if (s.Attribution != AttributionMode.Off && await ProfileForAsync(upstream, credential.RegistrationKey, ct) is { } profile)
            headers.Add(new(ProfileHeader, profile));
        return headers;
    }

    public string? AttributionHeader => ProfileHeader;

    /// <summary>Drops the registration's profile id the API refused, so the next request makes a new one. The create
    /// goes through the same back-off as any other (it is not cleared here). A profile Anthropic restricted is never
    /// dropped: a restriction lands on the registration and is not shed by making a new profile.</summary>
    public Task<bool> AttributionRefusedAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        if (S(upstream).Attribution == AttributionMode.Off) return Task.FromResult(false);
        string? dropped = null;
        lock (_store.Gate)
        {
            if (!Profiles(upstream).TryGetValue(credential.RegistrationKey, out var record)) return Task.FromResult(false);
            if (_profileStatus.GetValueOrDefault(upstream.Id)?.GetValueOrDefault(record.Id) is { } status and not ("unrestricted" or "unknown"))
            {
                _log.LogWarning("Anthropic {Upstream}: user profile {Profile} of {Registration} is {Status} and was refused; it is kept", upstream.Id, record.Id, credential.RegistrationKey, status);
                return Task.FromResult(false);
            }
            Profiles(upstream).Remove(credential.RegistrationKey);
            dropped = record.Id;
            _store.Save();
        }
        _log.LogWarning("Anthropic {Upstream}: user profile {Profile} of {Registration} was refused; making a new one", upstream.Id, dropped, credential.RegistrationKey);
        return Task.FromResult(true);
    }

    private Dictionary<string, AttributionRecord> Profiles(UpstreamConfig upstream)
    {
        var all = _store.Doc.NativeAttribution ??= new(StringComparer.Ordinal);
        return all.TryGetValue(upstream.Id, out var d) ? d : all[upstream.Id] = new(StringComparer.Ordinal);
    }

    private static string Slot(UpstreamConfig upstream, string registration) => upstream.Id + "\n" + registration;

    /// <summary>The opaque reference a registration's profile carries: neither a person nor a project name.</summary>
    internal string ReferenceFor(UpstreamConfig upstream, string registration) =>
        S(upstream).ReferencePrefix + Convert.ToHexStringLower(HMACSHA256.HashData(_store.UpstreamSecret, Encoding.UTF8.GetBytes(upstream.Id + "\n" + registration)))[..24];

    /// <summary>The registration's profile id, made on first use under a per-registration lock (creating is not
    /// idempotent). Null when it cannot be had now and attribution is not required.</summary>
    private async Task<string?> ProfileForAsync(UpstreamConfig upstream, string registration, CancellationToken ct)
    {
        lock (_store.Gate)
            if (Profiles(upstream).TryGetValue(registration, out var known)) return known.Id;
        var slot = Slot(upstream, registration);
        var required = S(upstream).Attribution == AttributionMode.Required;
        if (_profileBackoff.TryGetValue(slot, out var until) && until > DateTimeOffset.UtcNow)
            return required ? throw new NativeKeyUnavailableException(Unattributed) : null;
        var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            lock (_store.Gate)
                if (Profiles(upstream).TryGetValue(registration, out var known)) return known.Id;
            if (_profileBackoff.TryGetValue(slot, out until) && until > DateTimeOffset.UtcNow)
                return required ? throw new NativeKeyUnavailableException(Unattributed) : null;
            try
            {
                // The platform's own deadline, not the caller's: a create Anthropic carried out is recorded even when
                // the caller went away, and a slow one ends in the back-off below, not in an unhandled cancellation.
                using var deadline = new CancellationTokenSource(ProfileCreateTimeout);
                var id = await CreateProfileAsync(upstream, registration, deadline.Token);
                _profileBackoff.TryRemove(slot, out _);
                return id;
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or OperationCanceledException)
            {
                _profileBackoff[slot] = DateTimeOffset.UtcNow + (e is HttpRequestException { Data: var d } && d["retryAfter"] is int r ? TimeSpan.FromSeconds(Math.Max(r, 1)) : ProfileBackoff);
                _log.LogWarning("Anthropic {Upstream}: no user profile for {Registration}: {Message}{Then}", upstream.Id, registration, e.Message,
                    required ? "; its requests are refused until one can be made" : "; its requests go out unattributed for now");
                return required ? throw new NativeKeyUnavailableException(Unattributed) : null;
            }
        }
        finally { gate.Release(); }
    }

    private const string Unattributed = "The model service needs an attribution for this registration and none could be made right now. Ask the platform operator.";

    private async Task<string> CreateProfileAsync(UpstreamConfig upstream, string registration, CancellationToken ct)
    {
        var s = S(upstream);
        var reference = ReferenceFor(upstream, registration);
        var body = new JsonObject
        {
            ["access_type"] = s.AccessType,
            ["external_user_details"] = new JsonObject { ["reference_id"] = reference },
            ["metadata"] = new JsonObject { ["aip-platform"] = s.Instance, ["aip-upstream"] = upstream.Id },
        };
        using var response = await ApiSendAsync(upstream, HttpMethod.Post, "/user_profiles", body, ct);
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "create a user profile", ct);
        var created = await ReadAsync(response, ct);
        var id = (string?)created["id"];
        if (id is null || !id.StartsWith("uprof_", StringComparison.Ordinal)) throw new HttpRequestException("Anthropic API: the created user profile came without an id.");
        lock (_store.Gate)
        {
            Profiles(upstream)[registration] = new AttributionRecord { Id = id, Reference = reference, CreatedAt = DateTimeOffset.UtcNow };
            _store.Save();
        }
        _log.LogInformation("Anthropic {Upstream}: user profile {Profile} made for {Registration}", upstream.Id, id, registration);
        return id;
    }

    // =============================================================================================
    // maintenance: pool key status, profile reconcile, model catalogue
    // =============================================================================================

    public async Task MaintainAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var gate = _locks.GetOrAdd(upstream.Id + "\n#maintain", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (_reconciled.TryGetValue(upstream.Id, out var last) && now - last < s.Reconcile) return;
            _reconciled[upstream.Id] = now;   // also after a failure: the next pass is at the loop's pace, not per request
            if (s.HasAdmin) await Try(upstream, "read key status", () => ReconcileKeysAsync(upstream, ct));
            if (s.Attribution != AttributionMode.Off) await Try(upstream, "reconcile user profiles", () => ReconcileProfilesAsync(upstream, ct));
            await Try(upstream, "read the model list", () => ReadCatalogAsync(upstream, ct));
        }
        finally { gate.Release(); }
    }

    private async Task Try(UpstreamConfig upstream, string what, Func<Task> act)
    {
        try { await act(); }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException)
        {
            _log.LogWarning("Anthropic {Upstream}: could not {What}: {Message}", upstream.Id, what, e.Message);
        }
    }

    /// <summary>Matches every key the platform holds (the shared key, or each pool member) to the organisation's
    /// keys by <c>partial_key_hint</c>, exactly one match or none, and copies status and expiry. Nothing is changed.</summary>
    private async Task ReconcileKeysAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var keys = await ListApiKeysAsync(upstream, ct);
        var members = Members(upstream);
        var now = DateTimeOffset.UtcNow;
        lock (members)
            foreach (var m in members)
            {
                var matches = keys.Where(k => HintMatches((string?)k["partial_key_hint"], m.Secret)).ToList();
                if (matches.Count != 1)
                {
                    (m.ApiKeyId, m.KeyName, m.Status, m.ExpiresAt) = (null, null, null, null);
                    if (matches.Count > 1) _log.LogWarning("Anthropic {Upstream}: {Member} matches {Count} keys of the organisation; its status is not used", upstream.Id, m.Name, matches.Count);
                    continue;
                }
                var k = matches[0];
                m.ApiKeyId = (string?)k["id"];
                m.KeyName = (string?)k["name"];
                m.Status = (string?)k["status"];
                m.ExpiresAt = DateTimeOffset.TryParse((string?)k["expires_at"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e) ? e : null;
                if (m.Status == "active") m.RefusedUntil = null;
                if (m.ExpiresAt is { } at && at - now < S(upstream).ExpiryWarning)
                    _log.LogWarning("Anthropic {Upstream}: {Member} ({Id}) expires {At}; add a new key before then", upstream.Id, m.Name, m.ApiKeyId, Time.Iso(at));
            }
    }

    private async Task<List<JsonObject>> ListApiKeysAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var found = new List<JsonObject>();
        string? after = null;
        for (var page = 0; page < 100; page++)
        {
            var answer = await AdminGetAsync(upstream, "/api_keys?limit=100" + (after is null ? "" : "&after_id=" + Uri.EscapeDataString(after)), ct)
                ?? throw new HttpRequestException("Anthropic Admin API: the key list was not found.");
            foreach (var k in answer["data"]?.AsArray() ?? []) if (k is JsonObject o) found.Add(o);
            if (answer["has_more"] is not JsonValue more || !more.TryGetValue<bool>(out var hasMore) || !hasMore) break;
            after = (string?)answer["last_id"];
            if (after is null) break;
        }
        return found;
    }

    /// <summary><c>partial_key_hint</c> is the key's beginning and end around <c>...</c>, e.g. <c>sk-ant-api03-ab...wxyz</c>.</summary>
    internal static bool HintMatches(string? hint, string secret)
    {
        if (string.IsNullOrEmpty(hint)) return false;
        var at = hint.IndexOf("...", StringComparison.Ordinal);
        if (at <= 0) return false;
        var (head, tail) = (hint[..at], hint[(at + 3)..]);
        return tail.Length > 0 && secret.Length >= head.Length + tail.Length
            && secret.StartsWith(head, StringComparison.Ordinal) && secret.EndsWith(tail, StringComparison.Ordinal);
    }

    /// <summary>Lists this instance's profiles (by metadata), adopts one for a registration whose id was lost, and
    /// deletes the other profiles of a registration that has one (a duplicate from a timed-out create), when they are
    /// older than <see cref="YoungProfile"/>. A profile without this instance's metadata is never touched, and
    /// neither is one whose reference matches no registration of this data directory: a revoked registration's
    /// profile, or one made under another data directory that shares the instance label, stays in the organisation
    /// (deleting it could remove a live profile of another platform; the operator removes them).</summary>
    private async Task ReconcileProfilesAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var ours = new List<JsonObject>();
        string? page = null;
        for (var i = 0; i < 1000; i++)
        {
            using var response = await ApiSendAsync(upstream, HttpMethod.Get, "/user_profiles?limit=100" + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)), null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "list user profiles", ct);
            var answer = await ReadAsync(response, ct);
            foreach (var p in answer["data"]?.AsArray() ?? [])
                if (p is JsonObject o && (string?)o["metadata"]?["aip-platform"] == s.Instance && (string?)o["metadata"]?["aip-upstream"] == upstream.Id) ours.Add(o);
            page = (string?)answer["next_page"];
            if (page is null) break;
        }

        HashSet<string> registrations;
        lock (_store.Gate) registrations = _store.Doc.Registrations.Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
        var byReference = registrations.ToDictionary(r => ReferenceFor(upstream, r), r => r, StringComparer.Ordinal);
        foreach (var group in ours.GroupBy(p => (string?)p["external_user_details"]?["reference_id"] ?? ""))
        {
            if (!byReference.TryGetValue(group.Key, out var registration)) continue;
            var slot = Slot(upstream, registration);
            var gate = _locks.GetOrAdd(slot, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                string? current;
                lock (_store.Gate) current = Profiles(upstream).GetValueOrDefault(registration)?.Id;
                if (current is null)
                {
                    var oldest = group.OrderBy(p => (string?)p["created_at"], StringComparer.Ordinal).First();
                    lock (_store.Gate)
                    {
                        Profiles(upstream)[registration] = new AttributionRecord { Id = (string)oldest["id"]!, Reference = group.Key, CreatedAt = DateTimeOffset.UtcNow };
                        _store.Save();
                    }
                    current = (string)oldest["id"]!;
                    _log.LogInformation("Anthropic {Upstream}: adopted user profile {Profile} for {Registration}", upstream.Id, current, registration);
                }
                foreach (var p in group)
                {
                    var id = (string)p["id"]!;
                    if (id == current) continue;
                    if (DateTimeOffset.TryParse((string?)p["created_at"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var created)
                        && DateTimeOffset.UtcNow - created < YoungProfile) continue;
                    using var deleted = await ApiSendAsync(upstream, HttpMethod.Delete, "/user_profiles/" + Uri.EscapeDataString(id), null, ct);
                    if (deleted.IsSuccessStatusCode || deleted.StatusCode == HttpStatusCode.NotFound)
                        _log.LogInformation("Anthropic {Upstream}: deleted duplicate user profile {Profile} of {Registration}", upstream.Id, id, registration);
                }
            }
            finally { gate.Release(); }
        }
        foreach (var p in ours)
            if ((string?)p["enforcement_status"] is { } status and not "unrestricted")
                _log.LogWarning("Anthropic {Upstream}: user profile {Profile} is {Status} at Anthropic", upstream.Id, (string?)p["id"], status);
        _profileStatus[upstream.Id] = ours.ToDictionary(p => (string)p["id"]!, p => (string?)p["enforcement_status"] ?? "unknown", StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _profileStatus = new(StringComparer.Ordinal);

    /// <summary>Reads <c>GET /v1/models</c> and warns about a platform model whose upstream id it does not serve.</summary>
    private async Task ReadCatalogAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var models = new JsonObject();
        string? after = null;
        for (var i = 0; i < 20; i++)
        {
            using var response = await ApiSendAsync(upstream, HttpMethod.Get, "/models?limit=1000" + (after is null ? "" : "&after_id=" + Uri.EscapeDataString(after)), null, ct);
            if (!response.IsSuccessStatusCode) await ThrowAsync(response, "list models", ct);
            var answer = await ReadAsync(response, ct);
            foreach (var m in answer["data"]?.AsArray() ?? [])
                if (m is JsonObject o && (string?)o["id"] is { } id)
                    models[id] = new JsonObject
                    {
                        ["maxInputTokens"] = o["max_input_tokens"]?.DeepClone(), ["maxOutputTokens"] = o["max_tokens"]?.DeepClone(),
                        ["capabilities"] = new JsonArray((o["capabilities"] as JsonObject ?? []).Where(c => c.Value?["supported"] is JsonValue v && v.TryGetValue<bool>(out var b) && b)
                            .Select(c => (JsonNode)c.Key).ToArray()),
                        ["retiresAt"] = o["retires_at"]?.DeepClone(),
                    };
            if (answer["has_more"] is not JsonValue more || !more.TryGetValue<bool>(out var hasMore) || !hasMore) break;
            after = (string?)answer["last_id"];
        }
        _catalog[upstream.Id] = models;
    }

    // =============================================================================================
    // errors
    // =============================================================================================

    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        string type = "", code = "", message = "";
        try
        {
            if (JsonNode.Parse(body) is JsonObject o && o["error"] is JsonObject e)
            {
                type = (string?)e["type"] ?? "";
                code = (string?)e["code"] ?? (string?)e["details"]?["error_code"] ?? "";
                message = (string?)e["message"] ?? "";
            }
        }
        catch (JsonException) { message = body; }
        switch (status)
        {
            case 400 when message.Contains("user_profile_id", StringComparison.OrdinalIgnoreCase) || message.Contains(ProfileHeader, StringComparison.OrdinalIgnoreCase):
                return new UpstreamRefusal(UpstreamRefusalKind.AttributionRejected);
            // A spend limit the organisation set itself is a 400 at this API, with the date access returns.
            // Neither it nor the tier's monthly cap is a registration's own limit (Anthropic has no per-key cap): the
            // organisation's, so 503 with Retry-After to the access date and no protocol limit named (spec §9.7).
            case 400 when message.Contains("specified API usage limits", StringComparison.OrdinalIgnoreCase):
                return new UpstreamRefusal(UpstreamRefusalKind.CostCap, Regains(message), AccountWide: true);
            // Measured: Messages answers not_found_error "model: x"; the compatibility path the same text, OpenAI-shaped.
            case 404 when message.StartsWith("model:", StringComparison.Ordinal) || (type == "not_found_error" || code == "not_found_error") && message.Contains("model", StringComparison.OrdinalIgnoreCase):
                return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
            // The organisation's credit: the operator's to top up, never the caller's 402.
            case 402 when type == "billing_error" || code == "billing_error":
                return new UpstreamRefusal(UpstreamRefusalKind.CostCap, AccountWide: true);
            case 429 when code == "enforced_spend_limit_reached" || message.Contains("API usage limits", StringComparison.OrdinalIgnoreCase):
                return new UpstreamRefusal(UpstreamRefusalKind.CostCap, Regains(message), AccountWide: true);
            case 429:
                return new UpstreamRefusal(UpstreamRefusalKind.RateLimit);
            default:
                return null;   // 401: the key was refused; 403/529/5xx: relayed (403 as a 502) in the service's own shape
        }
    }

    private static readonly Regex RegainAt = new(@"regain access on (\d{4}-\d{2}-\d{2}) at (\d{2}:\d{2}) UTC", RegexOptions.Compiled);

    /// <summary>The seconds until "You will regain access on 2027-01-01 at 00:00 UTC", when the message says so.</summary>
    internal static int? Regains(string message, DateTimeOffset? now = null)
    {
        if (RegainAt.Match(message) is not { Success: true } m) return null;
        if (!DateTimeOffset.TryParseExact(m.Groups[1].Value + "T" + m.Groups[2].Value, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at)) return null;
        var seconds = Math.Ceiling((at - (now ?? DateTimeOffset.UtcNow)).TotalSeconds);
        return seconds >= 1 ? (int)Math.Min(seconds, int.MaxValue) : null;
    }

    public string ScrubText(UpstreamConfig upstream, string text)
    {
        if (text.Length == 0) return text;
        var scrubbed = text.Contains("sk-ant-", StringComparison.Ordinal) ? KeyShape.Replace(text, "[redacted]") : text;
        if (scrubbed.Contains("\"request_id\"", StringComparison.Ordinal)) scrubbed = RequestIdMember.Replace(scrubbed, "\"request_id\":null");
        return scrubbed;
    }

    // =============================================================================================
    // the admin report
    // =============================================================================================

    /// <summary>Month to date from the Usage and Cost Analytics API, filtered to the keys the platform holds (matched by
    /// hint) and the user profiles it made. Per key is key-wide: a key also used outside the platform (another app, a
    /// script) includes that traffic too; only the per-profile figures are the platform's own requests. Plus the organisation's rate limits per model
    /// group, the pool's keys and the profiles' enforcement status. Null without an admin key: the platform reports no
    /// organisation-wide numbers it cannot narrow to itself.</summary>
    public async Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        if (!s.HasAdmin) return null;
        _reconciled.TryRemove(upstream.Id, out _);
        await MaintainAsync(upstream, ct);
        var now = DateTimeOffset.UtcNow;
        var members = Members(upstream);
        List<string> keyIds;
        var keys = new JsonArray();
        lock (members)
        {
            keyIds = members.Select(m => m.ApiKeyId).OfType<string>().Distinct().ToList();
            foreach (var m in members) keys.Add(MemberJson(upstream, m, now));
        }
        Dictionary<string, AttributionRecord> profiles;
        lock (_store.Gate) profiles = new(Profiles(upstream), StringComparer.Ordinal);
        var byProfile = profiles.ToDictionary(p => p.Value.Id, p => p.Key, StringComparer.Ordinal);
        var statuses = _profileStatus.GetValueOrDefault(upstream.Id) ?? [];

        var start = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, TimeSpan.Zero);
        if (end <= start) end = start.AddHours(1);
        var range = $"starting_at={Uri.EscapeDataString(Time.Iso(start))}&ending_at={Uri.EscapeDataString(Time.Iso(end))}";

        JsonNode? byKey = null, byRegistration = null;
        string? refreshed = null;
        if (keyIds.Count > 0)
        {
            var filter = string.Concat(keyIds.Select(id => "&api_key_ids[]=" + Uri.EscapeDataString(id)));
            (byKey, refreshed) = await AnalyticsAsync(upstream, range + filter + "&group_by[]=api_key_id&group_by[]=model", r => new JsonObject
            {
                ["apiKeyId"] = (string?)r["group"]?["api_key_id"], ["model"] = (string?)r["group"]?["model"],
            }, ct);
        }
        if (byProfile.Count > 0)
        {
            var rows = new JsonArray();
            foreach (var chunk in byProfile.Keys.Chunk(100))
            {
                var filter = string.Concat(chunk.Select(id => "&user_profile_ids[]=" + Uri.EscapeDataString(id)));
                var (part, at) = await AnalyticsAsync(upstream, range + filter + "&group_by[]=user_profile_id&group_by[]=model", r => new JsonObject
                {
                    ["registration"] = (string?)r["group"]?["user_profile_id"] is { } p ? byProfile.GetValueOrDefault(p) : null,
                    ["userProfileId"] = (string?)r["group"]?["user_profile_id"], ["model"] = (string?)r["group"]?["model"],
                }, ct);
                refreshed ??= at;
                foreach (var row in part!.AsArray().ToList()) { part.AsArray().Remove(row); rows.Add(row); }
            }
            byRegistration = rows;
        }

        var limits = new JsonArray();
        try
        {
            var answer = await AdminGetAsync(upstream, "/rate_limits", ct);
            foreach (var r in answer?["data"]?.AsArray() ?? [])
            {
                var served = (r?["models"] as JsonArray)?.Select(m => (string?)m).OfType<string>().ToList() ?? [];
                limits.Add(new JsonObject
                {
                    ["group"] = (string?)r?["group"]?["display_name"] ?? (string?)r?["group_type"],
                    ["upstreamModels"] = new JsonArray(served.Select(m => (JsonNode)m).ToArray()),
                    ["limits"] = new JsonObject((r?["limits"]?.AsArray() ?? []).Where(l => l?["type"] is not null)
                        .Select(l => KeyValuePair.Create((string)l!["type"]!, l["value"]?.DeepClone()))),
                });
            }
        }
        catch (HttpRequestException e) { _log.LogWarning("Anthropic {Upstream}: could not read rate limits: {Message}", upstream.Id, e.Message); }

        return new JsonObject
        {
            ["upstream"] = upstream.Id, ["mode"] = ModeName(s.Mode), ["attribution"] = s.Attribution.ToString().ToLowerInvariant(),
            ["monthToDate"] = true, ["from"] = Time.Iso(start), ["to"] = Time.Iso(end), ["dataRefreshedAt"] = refreshed,
            ["keys"] = keys,
            ["usageByKey"] = byKey,
            ["usageByRegistration"] = byRegistration,
            ["profiles"] = new JsonArray(profiles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => (JsonNode)new JsonObject
            {
                ["registration"] = p.Key, ["userProfileId"] = p.Value.Id, ["enforcementStatus"] = statuses.GetValueOrDefault(p.Value.Id),
            }).ToArray()),
            ["organisationRateLimits"] = limits,
            ["upstreamModels"] = _catalog.GetValueOrDefault(upstream.Id)?.DeepClone(),
        };
    }

    /// <summary>Usage and cost for one grouping, joined per group; cost in USD (the API answers in cents).</summary>
    private async Task<(JsonNode? Rows, string? Refreshed)> AnalyticsAsync(UpstreamConfig upstream, string query, Func<JsonObject, JsonObject> key, CancellationToken ct)
    {
        var rows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        string? refreshed = null;
        foreach (var kind in new[] { "usage", "cost" })
        {
            string? page = null;
            for (var i = 0; i < 100; i++)
            {
                var answer = await AdminGetAsync(upstream, $"/analytics/{kind}?{query}&limit=1000" + (page is null ? "" : "&page=" + Uri.EscapeDataString(page)), ct, AnalyticsBeta)
                    ?? throw new HttpRequestException("Anthropic Admin API: the analytics endpoint was not found.");
                refreshed ??= (string?)answer["data_refreshed_at"];
                foreach (var r in answer["data"]?.AsArray() ?? [])
                {
                    if (r is not JsonObject o) continue;
                    var row = key(o);
                    var id = row.ToJsonString();
                    if (!rows.TryGetValue(id, out var existing)) rows[id] = existing = row;
                    // Rows of one group repeat per time bucket: summed.
                    void Add(string name, long value) => existing[name] = Long(existing[name]) + value;
                    void AddCents(string name, string? cents)
                    {
                        if (!decimal.TryParse(cents, NumberStyles.Number, CultureInfo.InvariantCulture, out var c)) return;
                        _ = decimal.TryParse((string?)existing[name + "Cents"], NumberStyles.Number, CultureInfo.InvariantCulture, out var sum);
                        existing[name + "Cents"] = (sum + c).ToString(CultureInfo.InvariantCulture);
                    }
                    if (kind == "usage" && o["usage"] is JsonObject u)
                    {
                        Add("requests", Long(u["requests"]));
                        Add("uncachedInputTokens", Long(u["uncached_input_tokens"]));
                        Add("cacheReadInputTokens", Long(u["cache_read_input_tokens"]));
                        Add("cacheCreationInputTokens", Long(u["cache_creation"]?["ephemeral_5m_input_tokens"]) + Long(u["cache_creation"]?["ephemeral_1h_input_tokens"]));
                        Add("outputTokens", Long(u["output_tokens"]));
                    }
                    if (kind == "cost" && o["cost"] is JsonObject c)
                    {
                        AddCents("cost", (string?)c["amount"]);
                        AddCents("listCost", (string?)c["list_amount"]);
                    }
                }
                page = (string?)answer["next_page"];
                if (page is null) break;
            }
        }
        foreach (var row in rows.Values)
            foreach (var name in new[] { "cost", "listCost" })
                if (row[name + "Cents"] is JsonNode cents)
                {
                    row.Remove(name + "Cents");
                    row[name + "Usd"] = Usd((string?)cents);
                }
        return (new JsonArray(rows.Values.Select(r => (JsonNode)r).ToArray()), refreshed);
    }

    private static long Long(JsonNode? n) => n is JsonValue v && v.TryGetValue<long>(out var x) ? x : 0;

    /// <summary>The API's cost amounts are decimal strings in cents: <c>"41280.000000"</c> is 412.80 USD.</summary>
    internal static string? Usd(string? cents) =>
        decimal.TryParse(cents, NumberStyles.Number, CultureInfo.InvariantCulture, out var c) ? (c / 100m).ToString("0.######", CultureInfo.InvariantCulture) : null;

    private static string ModeName(KeyMode mode) => mode == KeyMode.Pool ? "pool" : "shared";

    // =============================================================================================
    // the Anthropic APIs
    // =============================================================================================

    /// <summary>A request to the inference API (user profiles, models) with one of the platform's keys.</summary>
    private async Task<HttpResponseMessage> ApiSendAsync(UpstreamConfig upstream, HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        var key = Pick(upstream) ?? throw new HttpRequestException("Anthropic API: no key of the platform is usable right now.");
        using var request = new HttpRequestMessage(method, S(upstream).ApiUrl + path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("x-api-key", key);
        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        return await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    private async Task<HttpResponseMessage> AdminSendAsync(UpstreamConfig upstream, HttpMethod method, string path, JsonNode? body, CancellationToken ct, string? beta = null)
    {
        using var request = new HttpRequestMessage(method, S(upstream).AdminUrl + path);
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        request.Headers.TryAddWithoutValidation("x-api-key", upstream.Native?.AdminKey ?? "");
        request.Headers.TryAddWithoutValidation("anthropic-version", ApiVersion);
        if (beta is not null) request.Headers.TryAddWithoutValidation("anthropic-beta", beta);
        return await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    private async Task<JsonObject?> AdminGetAsync(UpstreamConfig upstream, string path, CancellationToken ct, string? beta = null)
    {
        using var response = await AdminSendAsync(upstream, HttpMethod.Get, path, null, ct, beta);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) await ThrowAsync(response, "call the Admin API", ct);
        return await ReadAsync(response, ct);
    }

    private static async Task<JsonObject> ReadAsync(HttpResponseMessage response, CancellationToken ct) =>
        await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new HttpRequestException("Anthropic API answered without a JSON object.");

    /// <summary>Status and error type only: a message could name a key.</summary>
    private static async Task ThrowAsync(HttpResponseMessage response, string what, CancellationToken ct)
    {
        string? type = null;
        try { type = (string?)(await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["error"]?["type"]; }
        catch (Exception e) when (e is JsonException or NotSupportedException or InvalidOperationException) { }
        var error = new HttpRequestException($"Anthropic API: could not {what}: {(int)response.StatusCode}{(type is null ? "" : " " + type)}.", null, response.StatusCode);
        if (response.Headers.RetryAfter?.Delta is { } delta) error.Data["retryAfter"] = (int)Math.Ceiling(delta.TotalSeconds);
        throw error;
    }
}
