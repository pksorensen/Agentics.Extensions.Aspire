using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// The reference provider: native keys at the kit's fake gateway (<c>tests/AIPlatform.FakeGateway</c>), which
/// behaves like a routing gateway with a key-management API. Copy this file to write a real one. It shows every
/// duty of a provider: a caller-chosen key value (so <c>mirrored</c> keys are derived and <c>caller</c> works),
/// the key named after the credential, models and limits on the key, block and unblock, delete, usage per key,
/// and the response headers that identify the gateway.
/// <para>Config: <c>"native": { "kind": "fake-gateway", "adminUrl": "http://localhost:7714", "adminKeyVariable":
/// "…" }</c>. Without <c>adminUrl</c> the admin API is taken to sit at the root of the upstream's base URL.</para>
/// </summary>
public sealed class FakeGatewayProvider(IHttpClientFactory http) : INativeKeyProvider
{
    public const string ProviderKind = "fake-gateway";

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities { get; } = new(
        PerCredentialKeys: true, CallerChosenKey: true, ModelScope: true, Limits: true, Suspend: true, Usage: true,
        DerivedKeyPrefix: "fgw_", UpstreamOnlyHeaderPrefixes: ["x-fakegw-"],
        // The gateway counts the key's tokensPerMinute at the request (EnsureAsync).
        CountedLimits: ["tokensPerMinute"]);

    /// <summary>The key carries the registration's <c>tokensPerMinute</c> (<see cref="EnsureAsync"/>), so the gateway
    /// is a mirror of that limit: its refusal for it is the registration's limit reached by the gateway's count
    /// (spec §9.7: <c>429 token_limit_exceeded</c>, <c>{prefix}limit: tokensPerMinute</c>). Any other refusal is left to
    /// the platform's reading by meaning (a plain 429 is throttling).</summary>
    public UpstreamRefusal? Classify(UpstreamConfig upstream, int status, string body) =>
        status == 429 && body.Contains("over its tokens per minute", StringComparison.Ordinal)
            ? new UpstreamRefusal(UpstreamRefusalKind.LimitReached, Limit: "tokensPerMinute")
            : null;

    private static string Admin(UpstreamConfig upstream) =>
        upstream.Native?.AdminUrl ?? new Uri(new Uri(upstream.BaseUrl), "/").ToString().TrimEnd('/');

    private async Task<HttpResponseMessage> SendAsync(UpstreamConfig upstream, HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, $"{Admin(upstream)}/admin{path}");
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("x-admin-key", upstream.Native?.AdminKey ?? "");
        return await http.CreateClient(UpstreamMirror.ClientName).SendAsync(request, ct);
    }

    public async Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct)
    {
        // Without the value (keys: caller, after the mint: the platform has only the key's hash) this may only
        // update. A create would give the credential a value nobody holds, so a key the gateway lost stays lost.
        if (request.Key.Length == 0)
        {
            using var existing = await SendAsync(request.Upstream, HttpMethod.Get, $"/keys/{Uri.EscapeDataString(request.KeyId ?? request.CredentialId)}", null, ct);
            if (existing.StatusCode == System.Net.HttpStatusCode.NotFound)
                throw new InvalidOperationException($"The gateway no longer has the key of {request.CredentialId}, and its value is not known to the platform. Mint a new key.");
        }
        // The credential id is the native id, so a second call updates and a lost key is made again.
        using var response = await SendAsync(request.Upstream, HttpMethod.Post, "/keys", new
        {
            id = request.CredentialId,
            key = request.Key.Length > 0 ? request.Key : null,
            name = $"{request.Project}/{request.App}/{request.Stage}",
            models = request.UpstreamModels,
            tokensPerMinute = request.TokensPerMinute,
            blocked = request.Blocked,
            metadata = new { project = request.Project, app = request.App, stage = request.Stage, holder = request.Holder, developer = request.Developer },
        }, ct);
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return new NativeKey((string)answer!["id"]!, (string?)answer["key"] ?? request.Key);
    }

    public async Task SuspendAsync(NativeKeyRef key, CancellationToken ct)
    {
        using var response = await SendAsync(key.Upstream, HttpMethod.Post, $"/keys/{Uri.EscapeDataString(key.KeyId)}/block", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task ResumeAsync(NativeKeyRef key, CancellationToken ct)
    {
        using var response = await SendAsync(key.Upstream, HttpMethod.Post, $"/keys/{Uri.EscapeDataString(key.KeyId)}/unblock", null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task RevokeAsync(NativeKeyRef key, CancellationToken ct)
    {
        using var response = await SendAsync(key.Upstream, HttpMethod.Delete, $"/keys/{Uri.EscapeDataString(key.KeyId)}", null, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct)
    {
        // This gateway only reports totals per key, which is what the platform asks for: `since` is the mint.
        using var response = await SendAsync(key.Upstream, HttpMethod.Get, $"/keys/{Uri.EscapeDataString(key.KeyId)}/usage", null, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return [];
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return answer!["rows"]!.AsArray().Select(r => new NativeUsage((string)r!["model"]!, (long)r["requests"]!, (long)r["inputTokens"]!, (long)r["outputTokens"]!)).ToList();
    }
}
