namespace AIPlatform.Emulator.Native;

/// <summary>
/// Mode A, and the default: the upstream holds no key per credential. Every request to it carries the
/// platform's one key for that upstream (<see cref="UpstreamConfig.ApiKey"/>), and the platform alone enforces
/// models, limits, suspension and revocation. Nothing here is ever called.
/// </summary>
public sealed class NoneProvider : INativeKeyProvider
{
    public const string ProviderKind = "none";

    public string Kind => ProviderKind;
    public NativeCapabilities Capabilities { get; } = new();

    public Task<NativeKey> EnsureAsync(NativeKeyRequest request, CancellationToken ct) => Task.FromResult(new NativeKey("", request.Upstream.ApiKey ?? ""));
    public Task SuspendAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task ResumeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task RevokeAsync(NativeKeyRef key, CancellationToken ct) => Task.CompletedTask;
    public Task<IReadOnlyList<NativeUsage>?> UsageAsync(NativeKeyRef key, DateTimeOffset since, CancellationToken ct) => Task.FromResult<IReadOnlyList<NativeUsage>?>(null);
}
