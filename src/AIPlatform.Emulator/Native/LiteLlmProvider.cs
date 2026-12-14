using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// Native keys at a LiteLLM proxy (its virtual keys). One key per platform credential, named after the
/// registration, scoped to the granted models, with the grant's tokens per minute, blocked with the registration
/// and deleted with the credential. Uses only <c>/key/generate</c>, <c>/key/update</c>, <c>/key/block</c>,
/// <c>/key/unblock</c>, <c>/key/delete</c> and <c>/user/daily/activity</c>, authenticated with the master key.
/// <para>Config: <c>"native": { "kind": "litellm", "adminKeyVariable": "…" }</c> on an <c>openai-compatible</c>
/// upstream whose <c>baseUrl</c> is <c>{proxy}/v1</c> and <c>anthropicBaseUrl</c> is <c>{proxy}</c>. The models'
/// <c>deployment</c> is the proxy's <c>model_name</c>. The admin API is taken to sit at the root of the base URL
/// unless <c>adminUrl</c> says otherwise.</para>
/// <para>What the proxy cannot hold: a token quota per month (its budgets are in currency), so
/// <see cref="NativeKeyRequest.TokensPerMonth"/> stays with the platform. Verified against v1.113.4.</para>
/// </summary>
public sealed class LiteLlmProvider(IHttpClientFactory http) : INativeKeyProvider
{
    public const string ProviderKind = "litellm";

    /// <summary>A key with an empty model list reaches every model of the proxy. This reserved name reaches none.</summary>
    private const string NoModels = "no-default-models";

    public string Kind => ProviderKind;

    // The proxy only takes key values that start with "sk-", so a derived key does, and `keys: caller` needs the
    // platform's own keyPrefix to be "sk-". Authorization alone is enough on both API surfaces.
    /// <summary>Request members by which a caller routes the proxy to other model groups than the one asked for
    /// (read in v1.113.4's <c>proxy/auth/auth_utils.py</c>, <c>_FALLBACK_FIELDS</c> and <c>router_settings_override</c>),
    /// chooses or turns off the proxy's guardrails (<c>guardrails</c>, <c>metadata.guardrails</c>, documented), picks a
    /// deployment by tag (<c>tags</c>, <c>metadata.tags</c>, documented), or
    /// brings its own deployment (<c>user_config</c>, <c>api_base</c>, <c>base_url</c>, documented client-side
    /// configuration; v1.113.4 itself bans these unless an admin allows them, so this is the second lock). The proxy
    /// checks client fallbacks against the key's models, so a caller cannot leave its grant,
    /// but it could move a request to another granted model that the platform then counts as the one asked for.
    /// Refused on both data planes.</summary>
    private static readonly FieldRule[] ProxyFields =
    [
        .. new[] { "fallbacks", "context_window_fallbacks", "content_policy_fallbacks", "router_settings_override" }
            .Select(f => FieldRule.Refuse(f, "the proxy's routing is set by the platform", locked: true)),
        FieldRule.Refuse("guardrails", "the proxy's guardrails are set by the platform", locked: true),
        FieldRule.Refuse("metadata.guardrails", "the proxy's guardrails are set by the platform", locked: true),
        // Tag-based routing picks among a model group's deployments, which may be in other regions (documented).
        FieldRule.Refuse("tags", "tag routing picks the proxy's deployment, which is set by the platform", locked: true),
        FieldRule.Refuse("metadata.tags", "tag routing picks the proxy's deployment, which is set by the platform", locked: true),
        .. new[] { "user_config", "api_base", "base_url" }
            .Select(f => FieldRule.Refuse(f, "the proxy's deployments are set by the platform", locked: true)),
        // The proxy takes a body api_key by default and calls the model with it instead of the deployment's key.
        FieldRule.Refuse("api_key", "the proxy's credentials for the model service are set by the platform", locked: true),
        // Region and account of a Vertex or Bedrock deployment (documented client-side parameters).
        .. new[]
        {
            "vertex_location", "vertex_project", "vertex_ai_location", "vertex_ai_project", "vertex_credentials",
            "aws_region_name", "aws_access_key_id", "aws_secret_access_key", "aws_session_token", "aws_profile_name",
            "aws_role_name", "aws_session_name", "aws_web_identity_token", "aws_sts_endpoint", "aws_bedrock_runtime_endpoint",
        }.Select(f => FieldRule.Refuse(f, "the region and account of the proxy's deployment are set by the platform", locked: true)),
        // They tunnel any member or header above to the model service.
        FieldRule.Refuse("extra_headers", "it sends headers the platform has not judged to the model service", locked: true),
        FieldRule.Refuse("extra_body", "it sends members the platform has not judged to the model service", locked: true),
        // The proxy's response cache is keyed by a hash of the body, not by key: an answer could cross registrations,
        // and ttl or namespace keep it longer. An operator may allow {"no-store":true} or {"no-cache":true} only.
        FieldRule.Refuse("cache", "the proxy's response cache is shared across registrations and keeps answers"),
        FieldRule.Refuse("mock_response", "it answers without calling the model the platform counts"),
        // Attribution, logged to the proxy's callbacks (spec §9.10 rule 3).
        FieldRule.Strip("metadata.trace_user_id", global::AIPlatform.Emulator.Native.RequestFields.AttributionReason, locked: true),
        FieldRule.Strip("metadata.end_user", global::AIPlatform.Emulator.Native.RequestFields.AttributionReason, locked: true),
    ];

    /// <summary>Anything shaped like a virtual key (<c>sk-…</c>), not only the one presented: another credential's key
    /// or the master key echoed in an error body or a header never reaches the caller. Not inside a word.</summary>
    private static readonly System.Text.RegularExpressions.Regex KeyShape =
        new(@"(?<![A-Za-z0-9])sk-[A-Za-z0-9_\-]{8,}", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public string ScrubText(UpstreamConfig upstream, string text) => Scrub(text);

    internal static string Scrub(string text) =>
        text.Contains("sk-", StringComparison.Ordinal) ? KeyShape.Replace(text, "[redacted]") : text;

    public IReadOnlyList<FieldRule> RequestFields(UpstreamConfig upstream, string protocol, ModelConfig model) => ProxyFields;

    public NativeCapabilities Capabilities { get; } = new(
        PerCredentialKeys: true, CallerChosenKey: true, ModelScope: true, Limits: true, Suspend: true, Usage: true,
        DerivedKeyPrefix: "sk-", UpstreamOnlyHeaderPrefixes: ["x-litellm-", "llm_provider-"],
        // In passthrough the key carries tpm_limit (EnsureAsync): the proxy the operator runs counts it.
        CountedLimits: ["tokensPerMinute"],
        // The proxy reads its cache controls from this header as well as from the body.
        DroppedRequestHeaders: ["Cache-Control"]);

    /// <summary>The proxy's id of a key: the SHA-256 of its value, in hex. Every key call accepts it in place of the value.</summary>
    public static string KeyIdOf(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static string Admin(UpstreamConfig upstream) =>
        upstream.Native?.AdminUrl ?? new Uri(new Uri(upstream.BaseUrl), "/").ToString().TrimEnd('/');

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Admin(upstream) + path);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", upstream.Native?.AdminKey ?? "");
        return await http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        var id = request.KeyId ?? (request.Key.Length > 0 ? KeyIdOf(request.Key) : null)
            ?? throw new InvalidOperationException($"Neither the value nor the id of the key of {request.CredentialId} is known.");
        var lifetime = request.ExpiresAt - DateTimeOffset.UtcNow;
        var scope = new JsonObject
        {
            // Never an empty list: to this proxy that means every model.
            ["models"] = new JsonArray((request.UpstreamModels.Count == 0 ? [NoModels] : request.UpstreamModels).Select(m => (JsonNode)m).ToArray()),
            // One enforcer: with the full data plane the platform counts and refuses in the shape of spec §9.7, and a
            // limit here would only answer first, in the proxy's shape. In passthrough the proxy is the only one counting.
            ["tpm_limit"] = request.Upstream.IsPassthrough && request.TokensPerMinute > 0 ? request.TokensPerMinute : null,
            ["blocked"] = request.Blocked,
            ["key_alias"] = $"aip/{request.Project}/{request.App}/{request.Stage}/{request.CredentialId}",
            ["duration"] = lifetime > TimeSpan.Zero && lifetime < TimeSpan.FromDays(3650) ? $"{(long)lifetime.TotalSeconds}s" : null,
            ["metadata"] = new JsonObject
            {
                ["aip_credential"] = request.CredentialId, ["project"] = request.Project, ["app"] = request.App, ["stage"] = request.Stage,
                ["holder"] = request.Holder, ["developer"] = request.Developer,
                ["platform_models"] = new JsonArray(request.PlatformModels.Select(m => (JsonNode)m).ToArray()),
                // The key's cache controls outrank the request's: the proxy never stores an answer for this key.
                ["cache"] = new JsonObject { ["no-store"] = true },
            },
        };

        var update = (JsonObject)scope.DeepClone();
        update["key"] = id;
        using (var updated = await SendAsync(request.Upstream, HttpMethod.Post, "/key/update", update, ct))
        {
            if (updated.IsSuccessStatusCode) return new NativeKey(id, request.Key);
            if (updated.StatusCode != HttpStatusCode.NotFound) updated.EnsureSuccessStatusCode();
        }
        // The proxy does not have it. Without the value (keys: caller, after the mint) it cannot be made again.
        if (request.Key.Length == 0)
            throw new InvalidOperationException($"The proxy no longer has the key of {request.CredentialId}, and its value is not known to the platform. Mint a new key.");
        scope["key"] = request.Key;
        using var created = await SendAsync(request.Upstream, HttpMethod.Post, "/key/generate", scope, ct);
        created.EnsureSuccessStatusCode();
        return new NativeKey(KeyIdOf(request.Key), request.Key);
    }

    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => FlagAsync(key, "/key/block", ct);

    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => FlagAsync(key, "/key/unblock", ct);

    private async Task FlagAsync(NativeKeyRef key, string path, CancellationToken ct)
    {
        using var response = await SendAsync(key.Upstream, HttpMethod.Post, path, new { key = key.KeyId }, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        // By the id this platform recorded, never by alias or pattern: other keys in the proxy are not ours.
        using var response = await SendAsync(key.Upstream, HttpMethod.Post, "/key/delete", new { keys = new[] { key.KeyId } }, ct);
        if (response.StatusCode != HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct)
    {
        // Daily totals per key and model group (the proxy's model_name, which is the platform's deployment name).
        var totals = new Dictionary<string, long[]>(StringComparer.Ordinal);
        var end = DateTimeOffset.UtcNow.AddDays(1);
        for (var page = 1; page <= 100; page++)
        {
            using var response = await SendAsync(key.Upstream, HttpMethod.Get,
                $"/user/daily/activity?start_date={since.UtcDateTime:yyyy-MM-dd}&end_date={end.UtcDateTime:yyyy-MM-dd}&api_key={key.KeyId}&page={page}", null, ct);
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
            foreach (var day in answer?["results"] as JsonArray ?? [])
                foreach (var (group, value) in day?["breakdown"]?["model_groups"] as JsonObject ?? [])
                {
                    if (value?["metrics"] is not JsonObject m) continue;
                    var sum = totals.TryGetValue(group, out var found) ? found : totals[group] = new long[4];
                    sum[0] += Count(m, "successful_requests");
                    sum[1] += Count(m, "prompt_tokens");
                    sum[2] += Count(m, "completion_tokens");
                    sum[3] += Count(m, "cache_read_input_tokens");
                }
            if (answer?["metadata"]?["has_more"]?.GetValue<bool>() != true) break;
        }
        return totals.Select(t => new NativeUsage(t.Key, t.Value[0], t.Value[1], t.Value[2], t.Value[3])).ToList();

        static long Count(JsonObject metrics, string name) => metrics[name] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)d : 0;
    }
}
