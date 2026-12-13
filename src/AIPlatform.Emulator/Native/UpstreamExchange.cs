using System.Net;
using System.Text;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// One request to an <c>openai-compatible</c> upstream, shared by the full and the passthrough data plane: the
/// key the platform presents (<see cref="NativeKeys.ResolveAsync"/>), one repair-and-retry when the upstream refuses
/// it, and what an error answer means (<see cref="INativeKeyProvider.Classify"/>). An error body is buffered (it
/// is small) and scrubbed of the key before anything of it can reach the caller.
/// </summary>
internal static class UpstreamExchange
{
    /// <summary>How much of an error answer is read to classify and relay it.</summary>
    private const int MaxErrorBody = 64 * 1024;

    internal sealed record Outcome(HttpResponseMessage Response, byte[]? ErrorBody, UpstreamRefusal? Refusal, string? Key);

    /// <summary>Sends, and when the upstream refuses the key or the key's cap, lets the native layer repair it and
    /// sends once more. Returns null and writes the refusal when no key can be had.</summary>
    public static async Task<Outcome?> SendAsync(HttpContext context, string protocol, NativeKeys native, UpstreamConfig upstream,
        CredentialRecord credential, Func<string?, HttpRequestMessage> build, CancellationToken ct)
    {
        var (key, why) = await native.ResolveAsync(upstream, credential, ct);
        if (why is not null)
        {
            await DataPlane.Refuse(context, protocol, 502, null, why, "api_error").ExecuteAsync(context);
            return null;
        }
        var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(UpstreamMirror.ClientName);
        var provider = native.ProviderOf(upstream);
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            using (var message = build(key))
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return new Outcome(response, null, null, key);

            byte[]? body = null;
            UpstreamRefusal? refusal;
            if (response.StatusCode == HttpStatusCode.Unauthorized) refusal = new UpstreamRefusal(UpstreamRefusalKind.KeyRejected);
            else
            {
                body = await ReadCappedAsync(response, ct);
                refusal = provider.Classify(upstream, (int)response.StatusCode, Encoding.UTF8.GetString(body));
            }
            if (refusal is null || attempt > 0 || !await native.RefusedAsync(upstream, credential, key, refusal, ct))
                return new Outcome(response, body is null ? null : Redact(body, key), refusal, key);

            response.Dispose();
            (key, why) = await native.ResolveAsync(upstream, credential, ct);
            if (why is not null)
            {
                await DataPlane.Refuse(context, protocol, 502, null, why, "api_error").ExecuteAsync(context);
                return null;
            }
        }
    }

    /// <summary>The platform's own answer for an upstream error it understands, or null to relay the (scrubbed) one.</summary>
    public static IResult? Map(HttpContext context, string protocol, Outcome outcome, ILogger log, UpstreamConfig upstream, string registration)
    {
        var status = outcome.Response.StatusCode;
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The platform accepted this caller, so the upstream refusing the key is the platform's problem, and the
            // upstream's body may name the key. Never invalid_credential: the caller's key was good (spec §9.8).
            log.LogWarning("Upstream {Upstream} refused the platform's key for {Registration}: {Status}", upstream.Id, registration, (int)status);
            return DataPlane.Refuse(context, protocol, 502, null, "The model service refused the platform's credentials.", "api_error");
        }
        switch (outcome.Refusal?.Kind)
        {
            case UpstreamRefusalKind.CostCap:
                // The upstream's spending cap is a monthly budget: the protocol's monthly limit (spec §9.7).
                return DataPlane.Refuse(context, protocol, 429, "token_limit_exceeded",
                    "Token limit reached: the monthly budget for this model service is used up.", "rate_limit_error", null,
                    outcome.Refusal.RetryAfterSeconds ?? SecondsToMonthEnd(DateTimeOffset.UtcNow), "tokensPerMonth");
            case UpstreamRefusalKind.RateLimit:
                return DataPlane.Refuse(context, protocol, 429, null, "The model service's request rate limit was reached. Retry later.", "rate_limit_error", null,
                    outcome.Refusal.RetryAfterSeconds ?? RetryAfter(outcome.Response) ?? 1);
            default:
                return null;
        }
    }

    /// <summary>Seconds until the next UTC month starts, when a monthly cap resets.</summary>
    public static int SecondsToMonthEnd(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        var next = new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(1);
        return (int)Math.Max(1, Math.Ceiling((next - utc).TotalSeconds));
    }

    private static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta is { } delta ? (int)Math.Ceiling(delta.TotalSeconds)
        : response.Headers.RetryAfter?.Date is { } date ? (int)Math.Max(1, Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds))
        : null;

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while (buffer.Length < MaxErrorBody && (read = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxErrorBody - buffer.Length)), ct)) > 0)
            buffer.Write(chunk, 0, read);
        return buffer.ToArray();
    }

    /// <summary>The key, and its first 12 characters (what a provider shows as a key prefix), never reach the caller
    /// in an upstream's error body.</summary>
    public static byte[] Redact(byte[] body, string? key)
    {
        if (string.IsNullOrEmpty(key) || body.Length == 0) return body;
        var text = Encoding.UTF8.GetString(body);
        var scrubbed = text.Replace(key, "[redacted]", StringComparison.Ordinal);
        if (key.Length >= 12) scrubbed = scrubbed.Replace(key[..12], "[redacted]", StringComparison.Ordinal);
        return ReferenceEquals(scrubbed, text) || scrubbed == text ? body : Encoding.UTF8.GetBytes(scrubbed);
    }

    /// <summary>A response header whose value carries the key or its prefix is not relayed.</summary>
    public static bool CarriesKey(IEnumerable<string> values, string? key) =>
        !string.IsNullOrEmpty(key) && values.Any(v => v.Contains(key, StringComparison.Ordinal) || key.Length >= 12 && v.Contains(key[..12], StringComparison.Ordinal));
}
