using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Vercel AI Gateway as an upstream (<c>https://ai-gateway.vercel.sh/v1</c>: OpenAI Chat Completions, Responses,
/// Embeddings and Models, and the Anthropic Messages API at <c>https://ai-gateway.vercel.sh/v1/messages</c>), one
/// routing gateway in front of many model vendors, with model ids of the form <c>creator/model</c>.
/// <para>
/// <b>How upstream keys are held is a feature toggle of this provider</b> (<c>settings.upstreamKeys</c>):
/// </para>
/// <list type="bullet">
/// <item><c>shared</c> (default): one AI Gateway key (<c>vck_…</c>) the operator made, in the upstream's
/// <c>apiKeyVariable</c>, for every request.</item>
/// <item><c>pool</c>: the shared key plus the keys named in <c>native.poolKeyVariables</c> (or the comma-separated <c>settings.poolKeyVariables</c>; environment
/// variable names; the hosting layer fills them from secret parameters). Requests are spread round-robin; a key the
/// gateway refuses (401), whose budget or credit is used up (402) or that is rate-limited (429) is skipped for a
/// while (<c>keyRejectedSeconds</c>, <c>budgetRetrySeconds</c>, the gateway's <c>Retry-After</c>) and the request is
/// sent once more with another key. The keys are the operator's: the platform does not mint, rotate or delete them.</item>
/// <item><c>registration</c> (a key per registration) is NOT implemented. Vercel can mint, budget and delete AI
/// Gateway keys (<c>POST/GET/DELETE https://api.vercel.com/v1/api-keys</c>, <c>PATCH …/{id}/quota</c>), but only
/// with a Vercel account access token, and keys carry a name only (no labels), so ownership would rest on a name
/// prefix. Asking for it stops the platform at start with that explanation.</item>
/// </list>
/// <para>
/// <b>HARD RULE: a Vercel key never reaches a consumer.</b> Not in a credential mint, discovery, an error body, a log
/// line or a response header; consumers only ever hold the platform's own <c>aip_</c> keys. Anything shaped like an
/// AI Gateway key (<c>vck_…</c>), not only the key presented, is removed from relayed error bodies and answers, and
/// a response header carrying one is dropped. Logs name pool members by ordinal (<c>pool-1</c>), never by a prefix.
/// Whether a platform may ever hand out upstream keys is an open question for spec Draft 3 and is NOT implemented.
/// </para>
/// <para>
/// <b>The caller does not steer the gateway.</b> Vercel reads routing instructions from the request body
/// (<c>providerOptions.gateway</c>: fallback <c>models</c>, <c>only</c>, <c>order</c>, request-scoped <c>byok</c>,
/// <c>inferenceRegion</c>, …; measured 2026-12-13: a fallback list makes it serve a model the platform never granted)
/// and attribution from headers (<c>ai-reporting-user</c>, <c>ai-reporting-tags</c>) and the Chat Completions
/// <c>user</c> field. A caller's routing members are the platform's 400 (<see cref="RequestFields"/>), its reporting
/// headers and <c>user</c>/<c>safety_identifier</c> are removed, and the platform sets its own. The passthrough data
/// plane could not remove them, so this provider refuses it.
/// </para>
/// <para>
/// <b>Platform-set gateway options</b> (settings): <c>inferenceRegion</c> (<c>eu</c> | <c>us</c> | <c>au</c> |
/// <c>jp</c>; pins every request to that zone, and a model whose catalogue entry lists no such region stops the
/// platform at start), <c>disallowPromptTraining</c> (<c>true</c>: only providers that do not train on prompts),
/// <c>zeroDataRetention</c> (<c>true</c>: only ZDR providers; Vercel requires a paid account for it, measured 403
/// <c>permission_denied</c> on the free tier). Each is sent on every request; the platform publishes only what it sends
/// (geography follows the pinned region, otherwise <c>global</c>).
/// </para>
/// <para>
/// <b>Attribution</b> (<c>attribution: true</c>, default off): the header <c>ai-reporting-user</c> carries the
/// registration id (<c>project/app/stage</c>), never a person, so Vercel's own reporting can break spend down per
/// registration. Vercel bills each reporting write (measured: <c>reportingTagWriteCost</c> 0.000075 USD per value).
/// Tags are not sent: a tag over 64 characters turns every request into a 400.
/// </para>
/// <para>
/// <b>Catalogue adoption</b> (<c>adoptCatalog</c>, default true): at start the platform reads the gateway's public
/// <c>GET /v1/models</c> and checks every platform model on this upstream against it. <c>unknownModels</c>
/// (<c>error</c>, default, or <c>warn</c>) decides what an id the catalogue does not list does: an error stops the
/// platform at start, naming the id. A chat model whose entry is not <c>language</c>, or an embedding model whose
/// entry is not <c>embedding</c>, and a pinned region a model does not offer, are always errors. An unreachable
/// catalogue is a warning (nothing adopted). One authenticated <c>?include_availability</c> call then warns about
/// models the account's plan cannot use (<c>plan_restricted</c>). What was adopted (context window, max output
/// tokens, modalities, tags, regions, per-token prices, the catalogue's ZDR and no-training claims, availability) is
/// shown in the admin report only: cost and pricing are outside the protocol (spec §14.1), and the catalogue's
/// claims are not enforcement.
/// </para>
/// <para>
/// <b>Wire facts</b> (measured 2026-12-13 against a free-tier account): a bad key answers 401
/// <c>authentication_error</c> on every path; a model the plan does not cover answers 403
/// <c>no_providers_available</c> ("Free tier users do not have access to this model…"), the platform answers 502
/// "does not serve this model right now" (the caller's grant is fine, so not <c>model_not_allowed</c>); an unknown
/// model answers 404 <c>model_not_found</c> (also 502); a region no provider of the model serves answers 400
/// <c>NoInferenceEndpointProvidersError</c> (also 502); a rate limit answers 429 <c>rate_limit_exceeded</c> with
/// <c>Retry-After</c> and <c>x-ratelimit-*</c> (free tier: 5 requests a minute per model); no positive credit balance
/// answers 402 (documented), a key budget 402 <c>quota_for_entity_exceeded</c> (documented), both answered 503
/// <c>api_error</c> with <c>Retry-After: budgetRetrySeconds</c> and no protocol limit named (the account's credit is
/// not a registration's limit, spec §9.7). Answers name the serving provider in
/// <c>provider_metadata</c>/<c>providerMetadata</c> (body and last stream event) and in error messages; the platform
/// removes the metadata and replaces provider names in relayed error messages. The usage object carries
/// <c>cost</c>, <c>market_cost</c>, <c>gateway_cost</c>, <c>surcharge_cost</c>, <c>reporting_tag_write_cost</c>,
/// <c>is_byok</c> and <c>cost_details</c> beside the token counts; the platform meters tokens from it and removes the
/// billing members (prices are the admin report's, spec §14.1). The top-level <c>id</c> is the gateway's generation id
/// (<c>gen_…</c>, also in <c>X-Generation-Id</c>); it becomes a platform id. Only <c>Content-Type</c>,
/// <c>Retry-After</c> and <c>Cache-Control</c> of the gateway's response headers are relayed, and only
/// <c>anthropic-version</c>, <c>anthropic-beta</c> and <c>accept</c> of the caller's request headers are forwarded:
/// the gateway takes the model from an <c>ai-model-id</c> header over the body (measured), and the top-level
/// <c>models</c> fallback list (measured) and <c>provider</c> (documented) are refused with
/// <c>providerOptions.gateway</c>. An answer whose routing block or model names another model than the one asked for
/// is refused with 502 (logged when it was streamed). <c>GET /v1/credits</c> reads the balance; <c>GET /v1/report</c> (spend per
/// user, model, key, …) answers 403 below the Pro plan and is billed per query, so it is only asked when
/// <c>spendReport: true</c>.
/// </para>
/// <para>Config:</para>
/// <code>
/// { "id": "vercel", "kind": "openai-compatible", "baseUrl": "https://ai-gateway.vercel.sh/v1",
///   "anthropicBaseUrl": "https://ai-gateway.vercel.sh", "apiKeyVariable": "VERCEL_KEY",
///   "native": { "kind": "vercel", "poolKeyVariables": ["VERCEL_KEY_2", "VERCEL_KEY_3"],
///     "settings": { "upstreamKeys": "pool",
///                   "attribution": "true", "inferenceRegion": "eu" } } }
/// </code>
/// </summary>
public sealed class VercelProvider : INativeKeyProvider, INativeKeyAdmin, IHostedService
{
    public const string ProviderKind = "vercel";

    public enum KeyMode { Shared, Pool }

    /// <summary>Anything shaped like an AI Gateway key.</summary>
    internal static readonly Regex KeyShape = new(@"vck_[A-Za-z0-9_\-]{4,}", RegexOptions.CultureInvariant);

    /// <summary>Request headers a caller could steer the gateway or its reporting with, and response headers that
    /// describe the platform's account (its rate limits) or the gateway's routing. Both ways.</summary>
    private static readonly string[] GatewayHeaders = ["ai-reporting-", "x-session-id", "x-ratelimit-", "ai-gateway-", "x-ai-gateway-"];

    /// <summary>The only caller request headers that go to the gateway. Measured 2026-12-13: the gateway takes the model
    /// from an <c>ai-model-id</c> header over the body's <c>model</c>, and its CORS answer lists some thirty more control
    /// headers (<c>ai-gateway-auth-method</c>, <c>x-vercel-ai-gateway-team</c>, <c>x-session-affinity</c>,
    /// <c>idempotency-key</c>, <c>DPoP</c>, …), so a denylist cannot keep up. The platform's own (the key, the
    /// content type, <c>ai-reporting-user</c>) are added after.</summary>
    private static readonly string[] ForwardedHeaders = ["anthropic-version", "anthropic-beta", "accept"];

    /// <summary>The only gateway response headers that reach the caller. Everything else names the gateway
    /// (<c>Server: Vercel</c>, <c>X-Matched-Path</c>, <c>X-Generation-Id</c>, <c>x-vercel-id</c>) or sets a policy that is
    /// the platform's to set (<c>Access-Control-*</c>, <c>Strict-Transport-Security</c>).</summary>
    private static readonly string[] RelayedHeaders = ["Content-Type", "Retry-After", "Cache-Control"];

    private static readonly NativeCapabilities SharedCaps = new(UpstreamOnlyHeaderPrefixes: GatewayHeaders,
        ForwardedRequestHeaders: ForwardedHeaders, RelayedResponseHeaders: RelayedHeaders);
    private static readonly NativeCapabilities PoolCaps = SharedCaps with { ProviderPicksKey = true };

    /// <summary>The members of an answer that name the gateway's routing: the serving provider, its attempts, its
    /// response ids and the gateway's generation id.</summary>
    private static readonly string[] RoutingMembers = ["provider_metadata", "providerMetadata", "generationId", "generation_id"];

    /// <summary>The gateway's billing members of a <c>usage</c> object (measured 2026-12-13 on chat, streamed and not;
    /// documented for the generation record). Upstream prices are the admin report's (spec §14.1), and
    /// <c>is_byok</c>, <c>gateway_cost</c> and <c>reporting_tag_write_cost</c> name the gateway and its setup.</summary>
    private static readonly string[] BillingMembers = ["cost", "market_cost", "gateway_cost", "surcharge_cost", "reporting_tag_write_cost",
        "is_byok", "cost_details", "upstream_inference_cost", "total_cost"];

    /// <summary>Top-level body members by which a caller routes the gateway: a fallback list (<c>models</c>, measured:
    /// obeyed when the primary fails), provider sorting (<c>provider</c>, documented shorthand for
    /// <c>providerOptions.gateway.sort</c>), and end-user identifiers that land in the gateway's reporting
    /// (<c>user</c>, <c>safety_identifier</c>, documented as mapped to <c>providerOptions.gateway.safetyIdentifier</c>).</summary>
    /// <summary>A secret per process: a gateway generation id becomes a platform id through it, the same for every
    /// event of one answer, and cannot be turned back.</summary>
    private static readonly byte[] IdSalt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static readonly string[] Regions = ["eu", "us", "au", "jp"];

    private readonly IHttpClientFactory _http;
    private readonly EmulatorConfig _config;
    private readonly ILogger<VercelProvider> _log;
    private readonly Dictionary<string, Settings> _settings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _parked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonArray> _adopted = new(StringComparer.Ordinal);
    private int _next;

    /// <summary>How long a catalogue, credits or report read may take.</summary>
    internal static TimeSpan CatalogTimeout { get; set; } = TimeSpan.FromSeconds(15);

    public VercelProvider(IHttpClientFactory http, EmulatorConfig config, IConfiguration configuration, ILogger<VercelProvider> log)
    {
        (_http, _config, _log) = (http, config, log);
        foreach (var upstream in config.Upstreams)
            if (string.Equals(upstream.Native?.Kind, ProviderKind, StringComparison.OrdinalIgnoreCase))
                _settings[upstream.Id] = Settings.Read(upstream, configuration, config);
    }

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities => SharedCaps;

    public NativeCapabilities CapabilitiesFor(UpstreamConfig upstream) => S(upstream).Mode == KeyMode.Pool ? PoolCaps : SharedCaps;

    private Settings S(UpstreamConfig upstream) => _settings.TryGetValue(upstream.Id, out var s) ? s
        : throw new InvalidOperationException($"Upstream '{upstream.Id}' is not a Vercel upstream.");

    // ---- never called: this provider keeps no key per credential ----

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) =>
        throw new NotSupportedException("Vercel AI Gateway keys are the operator's; the platform keeps none per credential.");
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NativeUsage>?>(null);

    // =============================================================================================
    // settings
    // =============================================================================================

    private sealed record Settings(
        KeyMode Mode,
        IReadOnlyList<(string Name, string? Secret)> PoolKeys,
        bool Attribution,
        string? InferenceRegion,
        bool DisallowPromptTraining,
        bool ZeroDataRetention,
        bool AdoptCatalog,
        bool UnknownModelIsError,
        bool SpendReport,
        int KeyRejectedSeconds,
        int BudgetRetrySeconds)
    {
        public static Settings Read(UpstreamConfig upstream, IConfiguration configuration, EmulatorConfig config)
        {
            var raw = upstream.Native!.Settings;
            string? Get(string key) => raw.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
            bool Flag(string key, bool fallback) => Get(key) is not { } v ? fallback
                : bool.TryParse(v, out var b) ? b : throw new InvalidOperationException($"Upstream '{upstream.Id}' setting '{key}' must be true or false, not '{v}'.");
            int Seconds(string key, int fallback) => Get(key) is not { } v ? fallback
                : int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 0 ? n
                : throw new InvalidOperationException($"Upstream '{upstream.Id}' setting '{key}' must be a whole number of seconds, not '{v}'.");

            var known = new[] { "upstreamKeys", "poolKeyVariables", "attribution", "inferenceRegion", "disallowPromptTraining", "zeroDataRetention",
                "adoptCatalog", "unknownModels", "spendReport", "keyRejectedSeconds", "budgetRetrySeconds" };
            foreach (var key in raw.Keys)
                if (!known.Contains(key, StringComparer.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' has an unknown Vercel setting '{key}'. Known: {string.Join(", ", known)}.");

            if (upstream.IsPassthrough)
                throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}' (vercel) cannot use the passthrough data plane: Vercel AI Gateway takes routing instructions from the request body (fallback models, provider order, request-scoped keys), and only the full data plane can add the platform's own region, retention and training options to it.");
            if (upstream.Native.IsCaller)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' (vercel) cannot use native.keys 'caller': the gateway's keys are the operator's.");

            var mode = (Get("upstreamKeys") ?? "shared").ToLowerInvariant() switch
            {
                "shared" => KeyMode.Shared,
                "pool" => KeyMode.Pool,
                "registration" => throw new InvalidOperationException(
                    $"Upstream '{upstream.Id}' asks for a Vercel key per registration. Not implemented: minting AI Gateway keys needs a Vercel account access token (api.vercel.com/v1/api-keys), not an AI Gateway key. Use shared or pool."),
                var other => throw new InvalidOperationException($"Upstream '{upstream.Id}' has upstreamKeys '{other}'. Use shared or pool."),
            };

            var pool = new List<(string, string?)>();
            if (mode == KeyMode.Pool)
            {
                pool.Add(("pool-0", upstream.ApiKey));
                var names = PoolKeyVariableNames(upstream, Get("poolKeyVariables"));
                if (names.Length == 0)
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' pools Vercel keys but names none in poolKeyVariables.");
                for (var i = 0; i < names.Length; i++)
                    pool.Add(($"pool-{i + 1}", configuration[names[i]] is { Length: > 0 } v ? v : null));
                if (pool.All(p => p.Item2 is null))
                    throw new InvalidOperationException($"Upstream '{upstream.Id}' pools Vercel keys, but none of them has a value.");
            }
            else if (PoolKeyVariableNames(upstream, Get("poolKeyVariables")).Length > 0)
                throw new InvalidOperationException($"Upstream '{upstream.Id}' names poolKeyVariables but upstreamKeys is not pool.");

            var region = Get("inferenceRegion")?.ToLowerInvariant();
            if (region is not null && !Regions.Contains(region))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' has inferenceRegion '{region}'. Use {string.Join(", ", Regions)}.");

            // What the platform publishes must be what it enforces: a pinned region is the geography, else global.
            foreach (var model in config.Models.Where(m => m.Upstream == upstream.Id))
            {
                var expected = region is null ? "global" : region.ToUpperInvariant();
                if (model.Geography.Count != 1 || !string.Equals(model.Geography[0], expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"Platform model '{model.Id}' on upstream '{upstream.Id}' declares geography [{string.Join(", ", model.Geography)}], but the platform only enforces '{expected}' there" +
                        (region is null ? " (no inferenceRegion is pinned)." : " (the pinned inferenceRegion)."));
            }

            var unknown = (Get("unknownModels") ?? "error").ToLowerInvariant();
            if (unknown is not ("error" or "warn"))
                throw new InvalidOperationException($"Upstream '{upstream.Id}' has unknownModels '{unknown}'. Use error or warn.");

            return new Settings(mode, pool, Flag("attribution", false), region, Flag("disallowPromptTraining", false), Flag("zeroDataRetention", false),
                Flag("adoptCatalog", true), unknown == "error", Flag("spendReport", false), Seconds("keyRejectedSeconds", 600), Seconds("budgetRetrySeconds", 300));
        }
    }

    // =============================================================================================
    // the request: what the caller may not steer, and what the platform sets
    // =============================================================================================

    /// <summary>The caller's routing instructions to the gateway are refused, all of them: fallback models (a model
    /// the grant does not name), provider order and filters, request-scoped keys, regions, retention and training
    /// options (<c>providerOptions.gateway</c>, which carries the platform's own pins). Other vendors' options stay.
    /// A Chat Completions <c>user</c> (and <c>safety_identifier</c>) lands in Vercel's spend reporting (and is billed
    /// there), and the caller may have put a person's address in it: removed, because it changes nothing about how
    /// the request is processed. The platform's own attribution, if any, goes in a header.</summary>
    public IReadOnlyList<FieldRule> RequestFields(UpstreamConfig upstream, string protocol, ModelConfig model) => GatewayFields;

    private static readonly FieldRule[] GatewayFields =
    [
        FieldRule.Refuse("providerOptions.gateway", "the gateway's routing, region, retention and training options are set by the platform", locked: true),
        FieldRule.Refuse("models", "a fallback model list routes around the grant", locked: true),
        FieldRule.Refuse("provider", "provider order and filters are set by the platform", locked: true),
        FieldRule.Refuse("provider_options", "provider options are set by the platform", locked: true),
        FieldRule.Strip("user", "an end-user id lands in the gateway's spend reporting"),
        FieldRule.Strip("safety_identifier", "an end-user id lands in the gateway's spend reporting"),
    ];

    public void PrepareBody(UpstreamConfig upstream, string protocol, string registration, JsonObject body)
    {
        var s = S(upstream);
        // RequestFields refused a caller's providerOptions.gateway; a providerOptions that is no object goes.
        if (body["providerOptions"] is not (null or JsonObject)) body.Remove("providerOptions");

        var gateway = new JsonObject();
        if (s.InferenceRegion is { } region) gateway["inferenceRegion"] = new JsonObject { ["scope"] = "zone", ["geoRegion"] = region };
        if (s.DisallowPromptTraining) gateway["disallowPromptTraining"] = true;
        if (s.ZeroDataRetention) gateway["zeroDataRetention"] = true;
        if (gateway.Count == 0) return;
        if (body["providerOptions"] is not JsonObject target) body["providerOptions"] = target = [];
        target["gateway"] = gateway;
    }

    public void PrepareHeaders(UpstreamConfig upstream, string protocol, string registration, HttpRequestMessage message)
    {
        if (!S(upstream).Attribution) return;
        // At most 256 characters; a registration id is far below that, a hash keeps it so if not.
        var value = registration.Length <= 256 && registration.All(c => c is >= ' ' and <= '~') ? registration : "reg-" + Ids.Sha256Hex(registration)[..32];
        message.Headers.Remove("ai-reporting-user");
        message.Headers.TryAddWithoutValidation("ai-reporting-user", value);
    }

    // =============================================================================================
    // the answer: no routing, no key
    // =============================================================================================

    public bool SanitizeAnswer(UpstreamConfig upstream, JsonObject answer)
    {
        // Provider names that appear in the routing block are also replaced where an error message repeats them.
        var providers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectProviders(answer, providers, 0);
        var changed = Strip(answer, 0);
        changed |= RewriteIds(answer, 0);
        if (answer["error"] is JsonObject error)
        {
            if (error["param"] is JsonObject) { error.Remove("param"); changed = true; }
            if (error["message"] is JsonValue mv && mv.TryGetValue<string>(out var message))
            {
                var cleaned = message;
                foreach (var p in providers.Where(p => p.Length > 1))
                    cleaned = Regex.Replace(cleaned, $@"\b(on|via|from|provider)\s+{Regex.Escape(p)}\b", "$1 the model service", RegexOptions.IgnoreCase);
                cleaned = Regex.Replace(cleaned, @"Providers considered: [^.]*\.", "");
                // Any other mention of a provider the routing block named (not a model id: "openai/…" stays for Scrub).
                foreach (var p in providers.Where(p => p.Length > 1))
                    cleaned = Regex.Replace(cleaned, $@"\b{Regex.Escape(p)}\b(?!/)", "the model service", RegexOptions.IgnoreCase);
                cleaned = KeyShape.Replace(cleaned, "[redacted]");
                if (cleaned != message) { error["message"] = cleaned; changed = true; }
            }
        }
        return Redact(answer, 0) | changed;
    }

    private static void CollectProviders(JsonNode? node, HashSet<string> into, int depth)
    {
        if (depth > 12 || node is null) return;
        if (node is JsonObject o)
        {
            foreach (var (key, value) in o)
            {
                if (key is "resolvedProvider" or "finalProvider" or "provider" && value is JsonValue v && v.TryGetValue<string>(out var name)) into.Add(name);
                CollectProviders(value, into, depth + 1);
            }
        }
        else if (node is JsonArray a)
            foreach (var item in a) CollectProviders(item, into, depth + 1);
    }

    /// <summary>Removes the routing members wherever the gateway puts them: top level, a choice's message or delta,
    /// a Responses <c>response</c>, a Messages <c>message</c>. Bounded depth: content is strings, not objects.</summary>
    private static bool Strip(JsonNode? node, int depth)
    {
        if (depth > 4 || node is null) return false;
        var changed = false;
        if (node is JsonObject o)
        {
            foreach (var member in RoutingMembers)
                changed |= o.Remove(member);
            // Only inside a `usage` object: a `cost` key elsewhere (a tool call's arguments) is content.
            if (o["usage"] is JsonObject usage)
                foreach (var member in BillingMembers)
                    changed |= usage.Remove(member);
            foreach (var (_, value) in o.ToList()) changed |= Strip(value, depth + 1);
        }
        else if (node is JsonArray a)
            foreach (var item in a) changed |= Strip(item, depth + 1);
        return changed;
    }

    /// <summary>A gateway generation id (<c>gen_…</c>) as the top-level <c>id</c> of an answer, of a Responses
    /// <c>response</c> or of a Messages <c>message</c> becomes a platform id of the surface's own shape: stable
    /// across the events of one answer, not reversible.</summary>
    private static bool RewriteIds(JsonObject o, int depth)
    {
        var changed = false;
        if (o["id"] is JsonValue v && v.TryGetValue<string>(out var id) && id.StartsWith("gen_", StringComparison.Ordinal))
        {
            var prefix = (string?)(o["object"] as JsonValue) switch
            {
                "response" => "resp_",
                "chat.completion" or "chat.completion.chunk" => "chatcmpl-",
                _ => (string?)(o["type"] as JsonValue) == "message" ? "msg_" : "chatcmpl-",
            };
            var hash = System.Security.Cryptography.HMACSHA256.HashData(IdSalt, Encoding.UTF8.GetBytes(id));
            o["id"] = prefix + Convert.ToHexString(hash, 0, 12).ToLowerInvariant();
            changed = true;
        }
        if (depth == 0)
            foreach (var inner in new[] { "response", "message" })
                if (o[inner] is JsonObject nested) changed |= RewriteIds(nested, 1);
        return changed;
    }

    public IReadOnlyCollection<string> ServedModels(UpstreamConfig upstream, JsonObject answer)
    {
        var served = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // The model the answer names, when it carries its creator (a Responses stream's last event names it without).
        void Named(JsonNode? m)
        {
            if (m is JsonValue v && v.TryGetValue<string>(out var id) && id.Contains('/')) served.Add(id);
        }
        Named(answer["model"]);
        Named(answer["response"]?["model"]);
        Named(answer["message"]?["model"]);
        CollectRouted(answer, served, 0);
        return served;
    }

    /// <summary>The routing block's <c>originalModelId</c>: the model the gateway served. <c>canonicalSlug</c> is left out: an alias id may have another canonical slug.</summary>
    private static void CollectRouted(JsonNode? node, HashSet<string> into, int depth)
    {
        if (depth > 12 || node is null) return;
        if (node is JsonObject o)
        {
            if (o["routing"] is JsonObject routing)
                foreach (var key in new[] { "originalModelId" })
                    if (routing[key] is JsonValue v && v.TryGetValue<string>(out var id) && id.Contains('/')) into.Add(id);
            foreach (var (_, value) in o) CollectRouted(value, into, depth + 1);
        }
        else if (node is JsonArray a)
            foreach (var item in a) CollectRouted(item, into, depth + 1);
    }

    private static bool Redact(JsonNode? node, int depth)
    {
        if (depth > 32 || node is null) return false;
        var changed = false;
        if (node is JsonObject o)
        {
            foreach (var (key, value) in o.ToList())
            {
                if (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is var text && KeyShape.IsMatch(text))
                {
                    o[key] = KeyShape.Replace(text, "[redacted]");
                    changed = true;
                }
                else changed |= Redact(value, depth + 1);
            }
        }
        else if (node is JsonArray a)
        {
            for (var i = 0; i < a.Count; i++)
            {
                if (a[i] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is var text && KeyShape.IsMatch(text))
                {
                    a[i] = KeyShape.Replace(text, "[redacted]");
                    changed = true;
                }
                else changed |= Redact(a[i], depth + 1);
            }
        }
        return changed;
    }

    /// <summary>The pool's further key variables: <c>native.poolKeyVariables</c> (what the hosting writes, the seam every
    /// pooled provider reads), then any in the older comma-separated <c>settings.poolKeyVariables</c>, without repeats.</summary>
    private static string[] PoolKeyVariableNames(UpstreamConfig upstream, string? setting) =>
        (upstream.Native?.PoolKeyVariables ?? [])
            .Concat((setting ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    public string ScrubText(UpstreamConfig upstream, string text) =>
        text.Contains("vck_", StringComparison.Ordinal) ? KeyShape.Replace(text, "[redacted]") : text;

    // =============================================================================================
    // errors
    // =============================================================================================

    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body)
    {
        var (type, name, message) = ErrorOf(body);
        switch (status)
        {
            case 401:
                return null;   // the key: KeyRejected, answered 502 (never invalid_credential: the caller's key was good)
            case 402:
                // No positive credit balance, or a key's budget (quota_for_entity_exceeded): the account's or the
                // operator's, not a registration's monthly limit. A pool moves on to another key; otherwise 503.
                return new UpstreamRefusal(UpstreamRefusalKind.CostCap, S(upstream).BudgetRetrySeconds, AccountWide: true);
            case 403:
                // Measured: a model the account's plan does not cover ("Free tier users do not have access to this
                // model", no_providers_available), and ZDR on an account that cannot have it (permission_denied). The
                // key is fine and another key of the same account gets the same answer: not served, 502.
                if (type is "no_providers_available" or "permission_denied" || message.Contains("do not have access to this model", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("Zero Data Retention", StringComparison.OrdinalIgnoreCase))
                    return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
                return null;
            case 404 when type == "model_not_found" || message.Contains("not found", StringComparison.OrdinalIgnoreCase) && message.Contains("Model", StringComparison.Ordinal):
                return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
            case 400 when name == "NoInferenceEndpointProvidersError" || type is "no_zdr_providers_available"
                || message.Contains("inference region", StringComparison.OrdinalIgnoreCase)
                || message.Contains("zero data retention", StringComparison.OrdinalIgnoreCase)
                || message.Contains("prompt training", StringComparison.OrdinalIgnoreCase):
                // The platform's own pinned options cannot be met for this model: a configuration fault, not the caller's.
                return new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed);
            case 429:
                return new UpstreamRefusal(UpstreamRefusalKind.RateLimit);
            default:
                return null;
        }
    }

    private static (string Type, string Name, string Message) ErrorOf(string body)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject o && o["error"] is JsonObject e)
                return ((string?)(e["type"] as JsonValue) ?? "", (string?)(e["param"]?["name"] as JsonValue) ?? "", (string?)(e["message"] as JsonValue) ?? "");
        }
        catch (Exception x) when (x is JsonException or InvalidOperationException or FormatException) { }
        return ("", "", body);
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
        // Every key parked: present one anyway, so the caller gets the gateway's own verdict in the protocol's terms.
        var from = open.Count > 0 ? open : members;
        return from[(int)((uint)Interlocked.Increment(ref _next) % (uint)from.Count)].Secret;
    }

    public Task<bool> KeyRefusedAsync(UpstreamConfig upstream, string key, UpstreamRefusal refusal, CancellationToken ct)
    {
        var s = S(upstream);
        if (s.Mode != KeyMode.Pool || refusal.Kind == UpstreamRefusalKind.ModelNotServed) return Task.FromResult(false);
        var member = s.PoolKeys.FirstOrDefault(k => k.Secret == key);
        if (member.Name is null) return Task.FromResult(false);
        var seconds = refusal.Kind switch
        {
            UpstreamRefusalKind.KeyRejected => s.KeyRejectedSeconds,
            UpstreamRefusalKind.CostCap => refusal.RetryAfterSeconds ?? s.BudgetRetrySeconds,
            _ => refusal.RetryAfterSeconds ?? 60,
        };
        var now = DateTimeOffset.UtcNow;
        _parked[Slot(upstream, member.Name)] = now.AddSeconds(Math.Max(1, seconds));
        _log.LogWarning("Vercel {Upstream}: pool key {Member} refused ({Kind}); skipped for {Seconds} s", upstream.Id, member.Name, refusal.Kind, seconds);
        var another = s.PoolKeys.Any(k => k.Secret is not null && k.Name != member.Name
            && !(_parked.TryGetValue(Slot(upstream, k.Name), out var until) && until > now));
        return Task.FromResult(another);
    }

    private static string Slot(UpstreamConfig upstream, string member) => upstream.Id + "\n" + member;

    // =============================================================================================
    // the catalogue, at start
    // =============================================================================================

    public async Task StartAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        foreach (var upstream in _config.Upstreams.Where(u => _settings.ContainsKey(u.Id)))
        {
            if (!S(upstream).AdoptCatalog) continue;
            problems.AddRange(await AdoptAsync(upstream, ct));
        }
        if (problems.Count > 0)
            throw new InvalidOperationException("The Vercel AI Gateway catalogue does not match the platform's: " + string.Join(" ", problems));
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Reads the public catalogue, checks this upstream's platform models against it and keeps what it
    /// says about them for the admin report. Returns the problems that must stop the platform.</summary>
    private async Task<List<string>> AdoptAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var problems = new List<string>();
        var models = _config.Models.Where(m => m.Upstream == upstream.Id).ToList();
        if (models.Count == 0) return problems;

        Dictionary<string, JsonObject> catalogue;
        try
        {
            catalogue = await ReadCatalogueAsync(upstream, null, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            _log.LogWarning("Vercel {Upstream}: catalogue not readable ({Message}); model ids are not checked", upstream.Id, ScrubText(upstream, e.Message));
            return problems;
        }

        // The account's view: which of them its plan can use. One call; a failure only means no warning.
        Dictionary<string, JsonObject>? availability = null;
        if (KeyForAdmin(upstream) is { } key)
        {
            try { availability = await ReadCatalogueAsync(upstream, key, ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                _log.LogInformation("Vercel {Upstream}: availability not readable ({Message})", upstream.Id, ScrubText(upstream, e.Message));
            }
        }

        var adopted = new JsonArray();
        foreach (var model in models)
        {
            if (!catalogue.TryGetValue(model.Deployment, out var entry))
            {
                var why = $"Platform model '{model.Id}' names '{model.Deployment}', which the gateway's catalogue does not list.";
                if (s.UnknownModelIsError) problems.Add(why);
                else _log.LogWarning("Vercel {Upstream}: {Problem}", upstream.Id, why);
                continue;
            }
            var type = (string?)(entry["type"] as JsonValue) ?? "";
            var embedding = model.Kinds.Contains("embedding") || model.Protocols.All(p => p == "openai.embeddings");
            if (embedding && type != "embedding")
                problems.Add($"Platform model '{model.Id}' is an embedding model, but '{model.Deployment}' is a {type} model at the gateway.");
            else if (!embedding && type != "language")
                problems.Add($"Platform model '{model.Id}' is a chat model, but '{model.Deployment}' is a{(type.Length > 0 && "aeiou".Contains(type[0]) ? "n" : "")} {type} model at the gateway.");
            var regions = (entry["regions"] as JsonArray)?.Select(r => (string?)(r as JsonValue)).Where(r => r is not null).Select(r => r!).ToList() ?? [];
            if (s.InferenceRegion is { } pinned && !regions.Contains(pinned, StringComparer.OrdinalIgnoreCase))
                problems.Add($"Platform model '{model.Id}' is pinned to region '{pinned}', but '{model.Deployment}' offers {(regions.Count == 0 ? "no regional routing" : "only " + string.Join(", ", regions))} at the gateway.");
            if (s.ZeroDataRetention && (string?)(entry["zdr"] as JsonValue) == "none")
                problems.Add($"Platform model '{model.Id}' requires zero data retention, but no provider of '{model.Deployment}' offers it.");
            if (s.DisallowPromptTraining && (string?)(entry["no_training"] as JsonValue) == "none")
                problems.Add($"Platform model '{model.Id}' requires providers that do not train on prompts, but '{model.Deployment}' has none.");

            JsonObject? eligibility = null;
            if (availability?.GetValueOrDefault(model.Deployment)?["model_eligibility"] is JsonObject e)
            {
                eligibility = (JsonObject)e.DeepClone();
                if ((string?)(e["status"] as JsonValue) == "ineligible")
                    _log.LogWarning("Vercel {Upstream}: platform model {Model} is not usable on this account ({Reason}); requests for it answer 502 until that changes",
                        upstream.Id, model.Id, (string?)(e["reason"] as JsonValue) ?? "unknown");
            }
            adopted.Add(Adopted(model, entry, eligibility));
        }
        _adopted[upstream.Id] = adopted;
        return problems;
    }

    private static JsonObject Adopted(ModelConfig model, JsonObject entry, JsonObject? eligibility)
    {
        JsonNode? Copy(JsonNode? n) => n?.DeepClone();
        var pricing = entry["pricing"] as JsonObject;
        return new JsonObject
        {
            ["platformModel"] = model.Id,
            ["upstreamModel"] = model.Deployment,
            ["type"] = Copy(entry["type"]),
            ["contextWindow"] = Copy(entry["context_window"]),
            ["maxOutputTokens"] = Copy(entry["max_tokens"]),
            ["inputModalities"] = Copy(entry["modalities"]?["input"]),
            ["outputModalities"] = Copy(entry["modalities"]?["output"]),
            ["tags"] = Copy(entry["tags"]),
            ["regions"] = Copy(entry["regions"]),
            // USD per token, as the gateway lists them. Outside the protocol (spec §14.1): for the operator only.
            ["pricingUsdPerToken"] = pricing is null ? null : new JsonObject
            {
                ["input"] = Copy(pricing["input"]), ["output"] = Copy(pricing["output"]),
                ["inputCacheRead"] = Copy(pricing["input_cache_read"]), ["inputCacheWrite"] = Copy(pricing["input_cache_write"]),
                ["tiered"] = pricing["input_tiers"] is not null || pricing["output_tiers"] is not null,
            },
            // What the catalogue claims about the model's providers. Not what the platform enforces: see "enforced".
            ["catalogueClaims"] = new JsonObject { ["zdr"] = Copy(entry["zdr"]), ["noTraining"] = Copy(entry["no_training"]) },
            ["availability"] = eligibility,
        };
    }

    private async Task<Dictionary<string, JsonObject>> ReadCatalogueAsync(UpstreamConfig upstream, string? key, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CatalogTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, upstream.BaseUrl.TrimEnd('/') + "/models" + (key is null ? "" : "?include_availability"));
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, cts.Token);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"GET /models answered {(int)response.StatusCode}");
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(cts.Token)) as JsonObject
            ?? throw new InvalidOperationException("GET /models did not answer an object");
        var result = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in json["data"] as JsonArray ?? [])
            if (item is JsonObject o && (string?)(o["id"] as JsonValue) is { } id) result[id] = o;
        return result;
    }

    // =============================================================================================
    // the operator's report
    // =============================================================================================

    public Task<int> RotateAsync(UpstreamConfig upstream, CancellationToken ct) => Task.FromResult(0);   // the keys are the operator's

    /// <summary>The account's credit per key (by ordinal), the spend report when asked for and available, what the
    /// platform enforces on every request, and the adopted catalogue. No key value and no key prefix.</summary>
    public async Task<JsonObject?> ReportAsync(UpstreamConfig upstream, CancellationToken ct)
    {
        var s = S(upstream);
        var members = s.Mode == KeyMode.Pool ? s.PoolKeys : [("shared", upstream.ApiKey)];
        var keys = new JsonArray();
        foreach (var (name, secret) in members)
        {
            var row = new JsonObject { ["key"] = name };
            if (secret is null) { row["error"] = "no value configured"; keys.Add(row); continue; }
            if (_parked.TryGetValue(Slot(upstream, name), out var until) && until > DateTimeOffset.UtcNow) row["skippedUntil"] = Time.Iso(until);
            try
            {
                using var response = await GetAsync(upstream, "/credits", secret, ct);
                if (response.IsSuccessStatusCode && JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) is JsonObject credits)
                    row["credits"] = new JsonObject
                    {
                        ["balanceUsd"] = Copy(credits["balance"]), ["totalUsedUsd"] = Copy(credits["total_used"]), ["tokenPass"] = Copy(credits["token_pass"]),
                    };
                else row["error"] = $"credits: status {(int)response.StatusCode}";
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                row["error"] = "credits: not reachable";
            }
            keys.Add(row);
        }

        JsonObject spend;
        if (!s.SpendReport)
            spend = new JsonObject { ["available"] = false, ["reason"] = "Not asked: each spend-report query is billed by the gateway (spendReport: true asks)." };
        else
        {
            var now = DateTimeOffset.UtcNow;
            var query = $"/report?start_date={now:yyyy-MM}-01&end_date={now:yyyy-MM-dd}&group_by=user";
            try
            {
                using var response = await GetAsync(upstream, query, members.FirstOrDefault(m => m.Item2 is not null).Item2, ct);
                var text = await response.Content.ReadAsStringAsync(ct);
                spend = response.IsSuccessStatusCode && JsonNode.Parse(text) is JsonObject found
                    ? new JsonObject { ["available"] = true, ["groupBy"] = "user", ["monthToDate"] = true, ["rows"] = Copy(found["results"] ?? found["data"]) }
                    : new JsonObject
                    {
                        ["available"] = false,
                        ["reason"] = response.StatusCode == HttpStatusCode.Forbidden ? "The gateway's spend report needs a paid plan." : $"status {(int)response.StatusCode}",
                    };
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
            {
                spend = new JsonObject { ["available"] = false, ["reason"] = "not reachable" };
            }
        }

        if (s.AdoptCatalog && !_adopted.ContainsKey(upstream.Id))
        {
            try { await AdoptAsync(upstream, ct); } catch (Exception e) when (e is not OperationCanceledException) { }
        }

        var report = new JsonObject
        {
            ["upstream"] = upstream.Id,
            ["mode"] = s.Mode.ToString().ToLowerInvariant(),
            ["keys"] = keys,
            ["spendReport"] = spend,
            // What the platform sends on every request; only these are facts about where and how requests run.
            ["enforced"] = new JsonObject
            {
                ["inferenceRegion"] = s.InferenceRegion,
                ["disallowPromptTraining"] = s.DisallowPromptTraining,
                ["zeroDataRetention"] = s.ZeroDataRetention,
                ["attribution"] = s.Attribution ? "ai-reporting-user: registration id" : null,
                ["callerGatewayOptionsRemoved"] = true,
            },
            ["catalogue"] = _adopted.TryGetValue(upstream.Id, out var adopted) ? adopted.DeepClone() : null,
            ["meteredBy"] = "platform",
        };
        // Belt and braces: nothing shaped like a key leaves, whatever the gateway answered.
        Redact(report, 0);
        return report;

        static JsonNode? Copy(JsonNode? n) => n?.DeepClone();
    }

    private string? KeyForAdmin(UpstreamConfig upstream) =>
        S(upstream).Mode == KeyMode.Pool ? S(upstream).PoolKeys.FirstOrDefault(k => k.Secret is not null).Secret : upstream.ApiKey;

    private async Task<HttpResponseMessage> GetAsync(UpstreamConfig upstream, string path, string? key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, upstream.BaseUrl.TrimEnd('/') + path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CatalogTimeout);
        var response = await _http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, cts.Token);
        await response.Content.LoadIntoBufferAsync(cts.Token);
        return response;
    }
}
