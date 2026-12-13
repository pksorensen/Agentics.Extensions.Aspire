namespace AIPlatform.Emulator.Native;

/// <summary>
/// The Anthropic API as an upstream, architecture A only: ONE key for the whole platform, made by a person in the
/// provider's console and held in <see cref="UpstreamConfig.ApiKey"/>. The provider has no API that creates keys
/// (its Admin API can read, rename and deactivate keys, not make them), so <see cref="NativeCapabilities.PerCredentialKeys"/>
/// is false and none of the key methods is ever called: the platform alone enforces models, limits, suspension and
/// revocation, exactly as with <see cref="NoneProvider"/>.
/// <para>What this provider adds over <c>none</c> is what the service is like on the wire:</para>
/// <list type="bullet">
/// <item>the key goes in <c>x-api-key</c> only. Without this the platform would also send it as
/// <c>Authorization: Bearer</c>, which this API reads as a different kind of credential (an OAuth token);</item>
/// <item><c>anthropic-workspace-id</c> names the provider-side workspace behind the platform's key and stays
/// upstream (spec §9.8), as <c>anthropic-organization-id</c> already does. Exact names, never the bare
/// <c>anthropic-</c> prefix: <c>anthropic-version</c> and <c>anthropic-beta</c> must pass (spec §9.1).</item>
/// </list>
/// <para>Config: <c>"native": { "kind": "anthropic" }</c> on an <c>openai-compatible</c> upstream whose
/// <c>anthropicBaseUrl</c> is the API's origin and whose models list <c>anthropic.messages</c> only.</para>
/// </summary>
public sealed class AnthropicProvider : INativeKeyProvider
{
    public const string ProviderKind = "anthropic";

    public string Kind => ProviderKind;

    public NativeCapabilities Capabilities { get; } = new(
        PerCredentialKeys: false, KeyHeader: "x-api-key", UpstreamOnlyHeaderPrefixes: ["anthropic-workspace-id", "anthropic-organization-id"]);

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) => Task.FromResult(new NativeKey("", request.Upstream.ApiKey ?? ""));
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeUsage>?>(null);
}
