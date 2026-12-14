using System.Collections.Concurrent;
using System.Globalization;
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
/// <item><c>registration</c> (a key per registration) is NOT implemented. Scaleway can mint them (an IAM application,
/// a membership in a group whose policy grants <c>GenerativeApisModelAccess</c>, and an API key with
/// <c>expires_at</c>), but that takes <c>IAMApplicationManager</c> and <c>IAMGroupManager</c> on the Organization, three
/// calls per key and an unmeasured delay before a new key works; the key the live run used had neither
/// permission. Asking for it stops the platform at start with that explanation.</item>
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

    public enum KeyMode { Shared, Pool }

    /// <summary>Response headers that describe the operator's Project (documented rate-limit headers).</summary>
    private static readonly string[] ServiceHeaders = ["x-ratelimit-"];

    /// <summary>The only response headers that reach the caller. The rest name the service (<c>server: envoy</c>,
    /// <c>x-request-id</c>) or the operator's limits.</summary>
    private static readonly string[] RelayedHeaders = ["Content-Type", "Retry-After", "Cache-Control"];

    private static readonly NativeCapabilities SharedCaps = new(UpstreamOnlyHeaderPrefixes: ServiceHeaders, BearerOnly: true,
        RelayedResponseHeaders: RelayedHeaders);
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true };

    /// <summary>Geography tokens that contain France, where Scaleway documents its Serverless models today.</summary>
    private static readonly string[] ContainsFrance = ["FR", "EU", "EEA", "unknown"];

    /// <summary>A Project id in the base URL path: <c>/{uuid}/v1</c>.</summary>
    private static readonly Regex ProjectPath = new(@"/(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})/v1/?$", RegexOptions.CultureInvariant);

    private readonly ILogger<ScalewayProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _parked = new(StringComparer.Ordinal);
    private int _next;

    public ScalewayProvider(EmulatorConfig config, IConfiguration configuration, ILogger<ScalewayProvider> log)
    {
        _log = log;
        foreach (var upstream in config.Upstreams)
            if (string.Equals(upstream.Native?.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase))
                _settings[upstream.Id] = Settings.Read(upstream, configuration, config);
    }

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities => SharedCaps;

    public NativeCapabilities CapabilitiesFor(UpstreamConfig upstream) => S(upstream).Mode == KeyMode.Pool ? PoolCaps : SharedCaps;

    private Settings S(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s
        : throw new InvalidOperationException($"Upstream '{upstream.Id}' is not a Scaleway upstream.");

    // ---- never called: this provider keeps no key per credential ----

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) =>
        throw new NotSupportedException("Scaleway keys are the operator's; the platform keeps none per credential.");
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

    // =============================================================================================
    // settings
    // =============================================================================================

    private sealed record Settings(KeyMode Mode, IReadOnlyList<(string Name, string? Secret)> PoolKeys, string? ProjectId,
        int KeyRejectedSeconds, int LockedRetrySeconds)
    {
        public static Settings Read(UpstreamConfig upstream, IConfiguration configuration, EmulatorConfig config)
        {
            var raw = upstream.Native!.Settings;
            string? Get(string key) => raw.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            int Seconds(string key, int fallback) => Get(key) is not { } v ? fallback
                : int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1 ? n
                : throw new InvalidOperationException($"Upstream '{upstream.Id}' setting '{key}' must be a whole number of seconds, at least 1, not '{v}'.");

            var known = new[] { "upstreamKeys", "keyRejectedSeconds", "lockedRetrySeconds" };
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
                "registration" => throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}' asks for a Scaleway key per registration. Not implemented: minting one takes an IAM application, a group membership and an API key, which need IAMApplicationManager and IAMGroupManager on the Organization. Use shared or pool."),
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}' has upstreamKeys '{other}'. Use shared or pool."),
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
            return new Settings(mode, pool, projectId, Seconds("keyRejectedSeconds", 600), Seconds("lockedRetrySeconds", 300));
        }
    }

    // =============================================================================================
    // secrets: exact values only
    // =============================================================================================

    /// <summary>The secret keys this provider holds and the Project id, longest first, each replaced wherever it
    /// appears. No pattern: a Scaleway secret key is a bare UUID, and so is every <c>x-request-id</c>.</summary>
    public string ScrubText(UpstreamConfig upstream, string text)
    {
        if (string.IsNullOrEmpty(text) || !_settings.TryGetValue(upstream.Id, out var s)) return text;
        var secrets = s.PoolKeys.Select(p => p.Secret).Append(upstream.ApiKey).Append(s.ProjectId)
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
            // Measured: a bad key and a key without permission answer the same 403; documented: so does a Project the
            // key cannot use. All three are the operator's to fix, and in a pool another key may work.
            403 => new UpstreamRefusal(UpstreamRefusalKind.KeyRejected),
            // Documented: an unknown route. The platform only calls routes Scaleway serves, so the model's route is gone.
            404 => new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed),
            // Documented: route_not_supported (the one 422 body the docs show), and "Model Not Found" and "Missing
            // Model" (by wording; their type is not documented). Any other 422 is about the caller's request and is
            // relayed (spec §9.8).
            422 when type == "route_not_supported" || IsModelNotFound(message) => new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed),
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
        var members = s.Mode == KeyMode.Pool ? s.PoolKeys : [("shared", upstream.ApiKey)];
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
