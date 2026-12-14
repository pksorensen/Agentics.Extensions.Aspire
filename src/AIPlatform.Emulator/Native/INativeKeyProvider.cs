using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// The seam between the platform's credentials and an upstream's own ("native") keys. One implementation per
/// kind of upstream that can hold a key per platform credential: a routing gateway, a provider's admin API, an
/// API-management layer. The platform stays the source of truth (spec §8.7–§8.10): it calls the provider after
/// its own state changed, never before, and checks credential and registration state itself on every L3 request.
/// A failing provider blocks a platform answer only where the spec says so: a mint or a resume whose upstream
/// credential, at an upstream the grant resolves to, cannot be created (§8.8.1 [D9.8-16], §8.10).
/// <para>
/// To add a provider: one new file in this folder with a class that implements this interface, and one line in
/// <see cref="NativeProviders"/>. An upstream selects it with <c>"native": { "kind": "…" }</c> in the config.
/// </para>
/// </summary>
public interface INativeKeyProvider
{
    /// <summary>The value of <c>native.kind</c> that selects this provider, e.g. <c>none</c>.</summary>
    string Kind { get; }

    /// <summary>What the upstream can do natively. The platform reads this instead of guessing.</summary>
    NativeCapabilities Capabilities { get; }

    /// <summary>
    /// Mints the native key of one platform credential at one upstream, or brings an existing one in line:
    /// the granted models, the limits and whether it is blocked. Idempotent: called at mint (spec §8.8.1),
    /// after a grant change (§8.7), and by the reconcile loop when the upstream lost it.
    /// </summary>
    Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct);

    /// <summary>The registration was suspended (spec §8.10): refuse the key natively, keep it.</summary>
    Task SuspendAsync(NativeKeyRef key, CancellationToken ct);

    /// <summary>The registration was resumed (spec §8.10).</summary>
    Task ResumeAsync(NativeKeyRef key, CancellationToken ct);

    /// <summary>The credential was revoked or expired (spec §8.8.3): delete the native key. A key that is already
    /// gone is success.</summary>
    Task RevokeAsync(NativeKeyRef key, CancellationToken ct);

    /// <summary>What the upstream metered for this key since <paramref name="since"/>, one row per upstream
    /// model, or null when it cannot say (spec §14.1). Only asked for upstreams in <c>passthrough</c>, where the
    /// platform does not read the response itself.</summary>
    Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct);

    // ---- optional: a provider whose behaviour depends on the upstream's settings (default: one behaviour) ----

    /// <summary>What the upstream can do natively, for one upstream. A provider whose settings select a mode
    /// (e.g. one shared key, a pool, or a key per registration) answers per upstream; the default is
    /// <see cref="Capabilities"/>.</summary>
    NativeCapabilities CapabilitiesFor(UpstreamConfig upstream) => Capabilities;

    /// <summary><see cref="NativeCapabilities.ProviderPicksKey"/>: the upstream key to present for this request,
    /// chosen by the provider (e.g. from a pool it owns). Null: none is available right now.</summary>
    string? PickKey(UpstreamConfig upstream, CredentialRecord credential) => null;

    /// <summary>The upstream refused a key the provider picked (<see cref="PickKey"/>): it was revoked behind the
    /// platform's back, or it reached its cost cap. Returns true when another key is worth trying now.</summary>
    Task<bool> KeyRefusedAsync(UpstreamConfig upstream, string key, UpstreamRefusal refusal, CancellationToken ct) => Task.FromResult(false);

    /// <summary><see cref="NativeCapabilities.PerCredentialKeys"/>: the upstream refused a credential's stored key
    /// (<see cref="UpstreamRefusalKind.KeyRejected"/>). Returns false when the provider knows a repair cannot help
    /// (e.g. it just confirmed the key exists), so the platform neither re-mints nor sends again. Default: repair.</summary>
    Task<bool> ShouldRepairAsync(UpstreamConfig upstream, string? keyId, CancellationToken ct) => Task.FromResult(true);

    /// <summary><see cref="NativeCapabilities.Maintained"/>: called by the platform's background loop every
    /// <c>mirrorIntervalSeconds</c>, and once on demand before the first key is picked: reconcile, top up,
    /// rotate.</summary>
    Task MaintainAsync(UpstreamConfig upstream, CancellationToken ct) => Task.CompletedTask;

    /// <summary>What an error answer of the upstream means, when the provider knows the upstream's own wording
    /// (e.g. a cost cap vs. a rate limit, both 429; an unknown model vs. a bad key, both 401). Null: relay it as it
    /// came (a 401 then counts as <see cref="UpstreamRefusalKind.KeyRejected"/>). Only called for non-2xx answers;
    /// <paramref name="body"/> is at most a few KB of the answer and never reaches the caller from here.</summary>
    UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body) => null;

    // ---- optional: per-request headers and the provider's own secrets (default: nothing) ----

    /// <summary>Headers the provider puts on every upstream request made for this credential, beside the key, e.g.
    /// an attribution id the upstream keeps per registration. Called once per request before the first send, on the
    /// full and the passthrough data plane alike; it may ask the upstream (and should remember what it learned).
    /// A header of the same name the caller sent is replaced, never kept. Throw
    /// <see cref="NativeKeyUnavailableException"/> to refuse the request with its message (a 502).</summary>
    /// <para>A null value removes the header. <paramref name="caller"/> is what the caller sent, read-only. Throw
    /// <see cref="NativeRequestRefusedException"/> to refuse a request the caller got wrong (a 400 in the surface's
    /// own shape), e.g. a header value the operator does not allow: a header the protocol says travels unchanged is
    /// refused whole, never edited.</para>
    Task<IReadOnlyList<KeyValuePair<string, string?>>?> RequestHeadersAsync(UpstreamConfig upstream, CredentialRecord credential,
        IHeaderDictionary caller, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<KeyValuePair<string, string?>>?>(null);

    /// <summary>The header of <see cref="RequestHeadersAsync"/> that carries an attribution id. A refusal classified
    /// <see cref="UpstreamRefusalKind.AttributionRejected"/> counts only when the platform sent this header on that
    /// attempt and the error body names the exact value sent: an id the caller never sees, so a caller cannot make
    /// its own bad request (e.g. a body field of a similar name) look like the platform's.</summary>
    string? AttributionHeader => null;

    /// <summary>The upstream refused what <see cref="RequestHeadersAsync"/> added (<see cref="UpstreamRefusalKind.AttributionRejected"/>,
    /// confirmed as described at <see cref="AttributionHeader"/>): forget it. Returns true when fresh headers are
    /// worth one more try.</summary>
    Task<bool> AttributionRefusedAsync(UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct) => Task.FromResult(false);

    /// <summary>The text with every secret of the provider's kind taken out (e.g. anything shaped like one of its
    /// keys, not only the key that was presented), and any upstream identifier the caller must not see. Applied to
    /// an upstream error body before any of it is relayed, and to response header values (a header whose value
    /// changes is dropped). Never applied to a successful body.</summary>
    string ScrubText(UpstreamConfig upstream, string text) => text;

    // ---- optional: compliance-affecting request members (default: the protocol's baseline only) ----

    /// <summary>Request body members of this upstream that change where a request is processed, what the service
    /// keeps, what it costs, how it is routed or who it is attributed to, with what the platform does about each
    /// (<see cref="FieldRule"/>). They replace <see cref="RequestFields.Baseline"/> rules of the same path, and an
    /// operator's <c>requestFields</c> replace them in turn unless <see cref="FieldRule.Locked"/>. Checked on the raw
    /// body before the data plane is chosen, so both planes enforce them; asked once per request.</summary>
    IReadOnlyList<FieldRule> RequestFields(UpstreamConfig upstream, string protocol, ModelConfig model) => [];

    // ---- optional: a provider that shapes the full data plane's traffic (default: as it comes) ----
    // None of these run on the passthrough plane, which sends the caller's body as it came apart from the model name and
    // the RequestFields verdict (byte edits). Body members by which a caller could steer the upstream belong in
    // RequestFields, which both planes check and apply; PrepareBody is for what the
    // platform adds itself. The caller's ai-model-id header is removed for every upstream by the platform's own
    // denylist (DataPlane.UpstreamOnly).

    /// <summary>Full data plane only, after <c>model</c> was set to the upstream model and the
    /// <see cref="RequestFields"/> verdict was applied: the provider may add the platform's own members (e.g. a pinned
    /// region inside a member the caller may not send). <paramref name="registration"/> is the registration id
    /// (<c>project/app/stage</c>), never a person.</summary>
    void PrepareBody(UpstreamConfig upstream, string protocol, string registration, JsonObject body) { }

    /// <summary>Full data plane only, after the caller's headers were copied and before the key is added: headers
    /// the platform sets itself (e.g. an attribution header carrying the registration id). Headers that must also go
    /// on the passthrough plane, or that depend on the credential or on the upstream's answer, belong in
    /// <see cref="RequestHeadersAsync"/>.</summary>
    void PrepareHeaders(UpstreamConfig upstream, string protocol, string registration, HttpRequestMessage message) { }

    /// <summary>Full data plane only: removes what names the upstream's own routing from one JSON answer (a body, an
    /// error body, or one streamed event) before the caller sees it (spec §9.8). Returns true when it changed
    /// anything. The caller's model name is put back by the platform itself.</summary>
    bool SanitizeAnswer(UpstreamConfig upstream, JsonObject answer) => false;

    /// <summary>Full data plane only, before the platform puts the caller's model name back: the upstream model ids one
    /// JSON answer (a body or one streamed event) says served the request, when the upstream says so (e.g. a routing
    /// gateway's routing block). The platform compares them with the model it asked for: a non-streamed answer from
    /// another model is refused with 502, a streamed one is logged. Empty: the answer does not say.</summary>
    IReadOnlyCollection<string> ServedModels(UpstreamConfig upstream, JsonObject answer) => [];
}

/// <summary>A refused upstream request, as the provider reads it.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="RetryAfterSeconds">When it is worth trying again, when the provider knows.</param>
/// <param name="AccountWide">For <see cref="UpstreamRefusalKind.CostCap"/>: the cap is the upstream account's credit or
/// a budget the operator set, not a monthly cap per registration. The platform then answers <c>503</c> with
/// <c>Retry-After</c> and names no protocol limit (spec §9.7 limits are per registration).</param>
/// <param name="Limit">For <see cref="UpstreamRefusalKind.LimitReached"/> (and a per-registration
/// <see cref="UpstreamRefusalKind.CostCap"/>): the registration's limit the upstream mirrors, as <c>{prefix}limit</c>
/// names it (<c>tokensPerMinute</c>, <c>tokensPerMonth</c>, <c>requestsPerMinute</c>). Default <c>tokensPerMonth</c>.</param>
public sealed record UpstreamRefusal(UpstreamRefusalKind Kind, int? RetryAfterSeconds = null, bool AccountWide = false, string? Limit = null);

public enum UpstreamRefusalKind
{
    /// <summary>The key is unknown or revoked at the upstream.</summary>
    KeyRejected,
    /// <summary>A spending cap is used up. A cap held for one registration alone mirrors its monthly limit: the
    /// platform answers <c>429 token_limit_exceeded</c> (<c>tokensPerMonth</c>, spec §9.7), with <c>Retry-After</c>
    /// until the cap resets. The operator's (<see cref="UpstreamRefusal.AccountWide"/>): <c>503 upstream_budget_exhausted</c>.</summary>
    CostCap,
    /// <summary>The upstream throttles the platform: <c>429 upstream_rate_limited</c> with the upstream's
    /// <c>Retry-After</c> (spec §9.7), never <c>token_limit_exceeded</c>.</summary>
    RateLimit,
    /// <summary>The upstream does not serve the requested model under this key (an unknown or retired model id).
    /// The key is fine: no key repair, no retry; the platform answers <c>502 model_unavailable</c>.</summary>
    ModelNotServed,
    /// <summary>The upstream refused an attribution header the provider added (<see cref="INativeKeyProvider.RequestHeadersAsync"/>),
    /// e.g. an id it does not know. Not the caller's fault: the provider repairs it once, else the platform answers
    /// <c>502 upstream_unavailable</c>.</summary>
    AttributionRejected,
    /// <summary>A mirror of one of the registration's own limits refused (an upstream credential configured with
    /// that limit, e.g. a per-registration token rate or quota): <c>429 token_limit_exceeded</c> with
    /// <c>{prefix}limit</c> = <see cref="UpstreamRefusal.Limit"/>, whatever status the upstream used (spec §9.7).</summary>
    LimitReached,
}

/// <summary>A provider could not make a native key and knows why: the platform then refuses on the data plane with
/// this message (no secret, no upstream id in it) instead of presenting a key that cannot work. Thrown from
/// <see cref="INativeKeyProvider.EnsureAsync"/>, e.g. when the upstream account holds as many keys as it may.</summary>
/// <param name="capacityExhausted">The upstream allows the operator no further credentials (an account's key quota),
/// rather than failing for another reason: a mint or a resume is then <c>503 upstream_capacity_exhausted</c> with
/// <c>Retry-After</c>, not <c>502 upstream_unavailable</c> (spec §8.8.1, §8.10).</param>
public sealed class NativeKeyUnavailableException(string message, bool capacityExhausted = false) : Exception(message)
{
    public bool CapacityExhausted { get; } = capacityExhausted;
}

/// <summary>The caller's request is one the provider will not send (e.g. an <c>anthropic-beta</c> value the operator
/// did not allow): the platform answers 400 with this message in the surface's own shape. Thrown from
/// <see cref="INativeKeyProvider.RequestHeadersAsync"/>, before anything is sent or made upstream.</summary>
public sealed class NativeRequestRefusedException(string message) : Exception(message);

/// <summary>A provider whose upstream keys are a pool the operator made: list its members and take one out of
/// rotation and back (<c>GET /api/v1/admin/upstreams/{id}/keys</c>, <c>POST …/keys/{member}/suspend|resume</c>).
/// Never a key value in an answer.</summary>
public interface INativeKeyPoolAdmin
{
    Task<JsonObject?> KeysAsync(UpstreamConfig upstream, CancellationToken ct);

    /// <summary>The member's new state, or null when there is no such member.</summary>
    Task<JsonObject?> SetSuspendedAsync(UpstreamConfig upstream, string member, bool suspended, CancellationToken ct);
}

/// <summary>What an upstream can do with keys of its own.</summary>
/// <param name="PerCredentialKeys">It holds one key per platform credential. False for <c>none</c>: one shared
/// platform key (mode A), and no other method of the provider is ever called.</param>
/// <param name="CallerChosenKey">The key value may be chosen by the platform. Required for
/// <c>keys: caller</c> (zero-rewrite), and it lets a mirrored key be derived instead of stored.</param>
/// <param name="ModelScope">A key can be limited to a list of models.</param>
/// <param name="Limits">A key can carry token limits.</param>
/// <param name="Suspend">A key can be blocked and unblocked without deleting it.</param>
/// <param name="Usage">Usage can be read per key.</param>
/// <param name="DerivedKeyPrefix">The prefix the upstream demands of a caller-chosen key value.</param>
/// <param name="UpstreamOnlyHeaderPrefixes">Header prefixes that belong to the upstream: removed from the response
/// before the caller sees it (spec §9.8), beside the platform's built-in list, and from the caller's request
/// before the upstream sees it, so a caller cannot steer the gateway with its control headers.</param>
/// <param name="KeyHeader">The one request header the upstream reads its key from, value as is (e.g.
/// <c>api-key</c>). Null: <c>Authorization: Bearer</c>, plus <c>x-api-key</c> on the Messages path.</param>
/// <param name="BearerOnly">With no <paramref name="KeyHeader"/>: <c>Authorization: Bearer</c> on every path,
/// never <c>x-api-key</c>, for a service whose Messages API reads only the bearer header.</param>
/// <param name="ProviderPicksKey">Without <paramref name="PerCredentialKeys"/>: the provider picks the key per
/// request (<see cref="INativeKeyProvider.PickKey"/>), e.g. from a pool it owns, instead of the one
/// <see cref="UpstreamConfig.ApiKey"/>.</param>
/// <param name="Maintained">The platform's background loop calls <see cref="INativeKeyProvider.MaintainAsync"/>.</param>
/// <param name="ForwardedRequestHeaders">An allowlist: when set, only these caller request headers (exact names, any
/// case) go upstream, for an upstream that takes routing instructions from headers it does not document in full.
/// Null: every header but the built-in and <paramref name="UpstreamOnlyHeaderPrefixes"/> denylists.</param>
/// <param name="RelayedResponseHeaders">An allowlist: when set, only these upstream response headers reach the
/// caller (the platform's own <c>ai-platform-*</c> are added after). Null: every header but the denylists.</param>
/// <param name="PlatformOwnedBodyFields">Top-level request body members with the meaning of something the platform
/// sets itself and that change nothing about how a request is processed (an attribution id, e.g. Anthropic's
/// <c>user_profile_id</c>, the body form of the attribution header). A caller's value is removed, on the full and the
/// passthrough data plane alike, whatever the provider's settings: neither plane may send a caller-chosen value on
/// (spec §9.10 rule 3). Shorthand for a <see cref="FieldRule.Locked"/> <see cref="FieldAction.Strip"/> rule on every
/// protocol (<see cref="INativeKeyProvider.RequestFields"/>). A member that changes processing belongs in
/// <see cref="INativeKeyProvider.RequestFields"/> as a refusal instead.</param>
/// <param name="CountedLimits">On the passthrough data plane: the registration limits (<c>tokensPerMinute</c>,
/// <c>tokensPerMonth</c>) that the upstream itself counts at the request because it is a platform component the
/// operator runs (a proxy, API management), not a vendor whose usage report arrives late (spec §9.7 [D9.7-7]). A
/// token limit no component counts is left out of a passthrough grant with <c>limits.unsupported</c>.</param>
/// <param name="DroppedRequestHeaders">Caller request headers (exact names, any case) that never go upstream because
/// the upstream would read them as an instruction that only widens what it keeps (LiteLLM's <c>Cache-Control</c>):
/// without them the upstream does what the platform set up for the key.</param>
public sealed record NativeCapabilities(
    bool PerCredentialKeys = false,
    bool CallerChosenKey = false,
    bool ModelScope = false,
    bool Limits = false,
    bool Suspend = false,
    bool Usage = false,
    string DerivedKeyPrefix = "aipu_",
    IReadOnlyList<string>? UpstreamOnlyHeaderPrefixes = null,
    string? KeyHeader = null,
    bool BearerOnly = false,
    bool ProviderPicksKey = false,
    bool Maintained = false,
    IReadOnlyList<string>? ForwardedRequestHeaders = null,
    IReadOnlyList<string>? RelayedResponseHeaders = null,
    IReadOnlyList<string>? PlatformOwnedBodyFields = null,
    IReadOnlyList<string>? CountedLimits = null,
    IReadOnlyList<string>? DroppedRequestHeaders = null);

/// <summary>Everything a provider may use to mint or re-scope one native key.</summary>
/// <param name="Upstream">The upstream: its base URL, and under <see cref="UpstreamConfig.Native"/> the admin URL,
/// the admin key and the provider's own settings.</param>
/// <param name="CredentialId">The platform credential (<c>cred_…</c>). Stable; use it as the native key's name.</param>
/// <param name="Key">The value the native key must have when the upstream lets the caller choose
/// (<see cref="NativeCapabilities.CallerChosenKey"/>): derived from the credential id for <c>keys: mirrored</c>,
/// the platform key itself for <c>keys: caller</c>. An upstream that chooses its own value ignores it and returns
/// the real one in <see cref="NativeKey.Secret"/>.</param>
/// <param name="KeyId">The native id from an earlier call, when there was one.</param>
/// <param name="Developer">The person, for a developer key (spec §8.8.1); null for a workload's key.</param>
/// <param name="UpstreamModels">The upstream model ids the registration's grant reaches on this upstream.</param>
/// <param name="PlatformModels">The same grant as platform models.</param>
/// <param name="Blocked">The registration is suspended or not yet approved: the key exists but must be refused.</param>
public sealed record NativeKeyRequest(
    UpstreamConfig Upstream,
    string CredentialId,
    string Key,
    string? KeyId,
    string Project,
    string App,
    string Stage,
    string Holder,
    string? Developer,
    IReadOnlyList<string> UpstreamModels,
    IReadOnlyList<string> PlatformModels,
    long TokensPerMinute,
    long TokensPerMonth,
    DateTimeOffset ExpiresAt,
    bool Blocked,
    IReadOnlyDictionary<string, string> Context);

/// <summary>The native key as the upstream knows it.</summary>
/// <param name="KeyId">The upstream's id for the key, used to suspend, revoke and read usage.</param>
/// <param name="Secret">The value to present upstream. Equal to <see cref="NativeKeyRequest.Key"/> when the
/// upstream took the platform's value (nothing is stored then); anything else is kept in the platform's state.</param>
/// <param name="ReadyAt">When the upstream starts accepting the key, for an upstream that takes a moment to activate a
/// new one. Null: at once. The platform tells the minting client (<c>readyAt</c>, spec §8.8.1), answers
/// <c>503 credential_not_ready</c> with <c>Retry-After</c> before then, and a resume waits for it (§8.10).</param>
public sealed record NativeKey(string KeyId, string Secret, DateTimeOffset? ReadyAt = null);

/// <summary>An existing native key.</summary>
public sealed record NativeKeyRef(UpstreamConfig Upstream, string CredentialId, string KeyId, string Secret);

/// <summary>Usage the upstream metered, per upstream model.</summary>
public sealed record NativeUsage(string UpstreamModel, long Requests, long InputTokens, long OutputTokens, long CachedInputTokens = 0);
