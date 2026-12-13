namespace AIPlatform.Emulator.Native;

/// <summary>
/// The seam between the platform's credentials and an upstream's own ("native") keys. One implementation per
/// kind of upstream that can hold a key per platform credential: a routing gateway, a provider's admin API, an
/// API-management layer. The platform stays the source of truth (spec §8.7–§8.10): it calls the provider after
/// its own state changed, never before, and a failing provider never blocks a platform answer, because the
/// platform checks credential and registration state itself on every L3 request.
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
public sealed record NativeCapabilities(
    bool PerCredentialKeys = false,
    bool CallerChosenKey = false,
    bool ModelScope = false,
    bool Limits = false,
    bool Suspend = false,
    bool Usage = false,
    string DerivedKeyPrefix = "aipu_",
    IReadOnlyList<string>? UpstreamOnlyHeaderPrefixes = null,
    string? KeyHeader = null);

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
public sealed record NativeKey(string KeyId, string Secret);

/// <summary>An existing native key.</summary>
public sealed record NativeKeyRef(UpstreamConfig Upstream, string CredentialId, string KeyId, string Secret);

/// <summary>Usage the upstream metered, per upstream model.</summary>
public sealed record NativeUsage(string UpstreamModel, long Requests, long InputTokens, long OutputTokens, long CachedInputTokens = 0);
