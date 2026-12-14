using System.Net;
using System.Text;
using System.Text.RegularExpressions;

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
    /// <param name="upstreamModel">The model id the upstream was asked for; in a relayed error body it is replaced by
    /// <paramref name="callerModel"/>, the name the caller used (spec §9.8: upstream identifiers removed).</param>
    public static async Task<Outcome?> SendAsync(HttpContext context, string protocol, NativeKeys native, UpstreamConfig upstream,
        CredentialRecord credential, Func<string?, HttpRequestMessage> build, CancellationToken ct, string? upstreamModel = null, string? callerModel = null)
    {
        // A key minted a moment ago at an upstream that takes a while to accept it (spec §8.8.1: readyAt).
        if (native.NotReadyFor(upstream, credential) is { } notReady)
        {
            await DataPlane.Refuse(context, protocol, 503, "credential_not_ready", "This key is not usable yet. Retry after the time given.", "server_error", null,
                Math.Max(1, (int)Math.Ceiling(notReady.TotalSeconds))).ExecuteAsync(context);
            return null;
        }
        var (key, why) = await native.ResolveAsync(upstream, credential, ct);
        if (why is not null)
        {
            await DataPlane.Upstream(context, protocol, "upstream_unavailable", why).ExecuteAsync(context);
            return null;
        }
        var client = context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(UpstreamMirror.ClientName);
        var provider = native.ProviderOf(upstream);
        var extra = await ExtraHeadersAsync(context, protocol, provider, upstream, credential, ct);
        if (extra is null) return null;
        for (var attempt = 0; ; attempt++)
        {
            HttpResponseMessage response;
            using (var message = build(key))
            {
                // The provider's own headers replace any of the same name the caller sent (e.g. an attribution id:
                // taken from the platform's record of the registration, never from the caller).
                foreach (var (name, value) in extra)
                {
                    message.Headers.Remove(name);
                    if (value is not null) message.Headers.TryAddWithoutValidation(name, value);
                }
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            if (response.IsSuccessStatusCode) return new Outcome(response, null, null, key);

            var body = await ReadCappedAsync(response, ct);
            var refusal = provider.Classify(upstream, (int)response.StatusCode, Encoding.UTF8.GetString(body));
            if (response.StatusCode == HttpStatusCode.Unauthorized && refusal is null) refusal = new UpstreamRefusal(UpstreamRefusalKind.KeyRejected);
            // The upstream's own Retry-After, when the provider did not know better: a pool skips the key that long.
            if (refusal is { RetryAfterSeconds: null } && RetryAfter(response) is { } wait) refusal = refusal with { RetryAfterSeconds = wait };
            // Only the platform's own attribution: the exact id sent on this attempt, named in the answer. Anything
            // else (the caller's own field of a similar name) is the caller's 400 and is relayed as one.
            if (refusal?.Kind == UpstreamRefusalKind.AttributionRejected && !NamesSentAttribution(provider, extra, body)) refusal = null;
            if (refusal?.Kind == UpstreamRefusalKind.AttributionRejected && attempt == 0 && await provider.AttributionRefusedAsync(upstream, credential, ct))
            {
                response.Dispose();
                extra = await ExtraHeadersAsync(context, protocol, provider, upstream, credential, ct);
                if (extra is null) return null;
                continue;
            }
            if (refusal is null || refusal.Kind is UpstreamRefusalKind.ModelNotServed or UpstreamRefusalKind.AttributionRejected || attempt > 0
                || !await native.RefusedAsync(upstream, credential, key, refusal, ct))
            {
                // A 401/403 body never reaches the caller (Map answers 502), so it is not kept.
                var relayed = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? null
                    : ScrubFor(provider, upstream, Scrub(body, key, upstreamModel, callerModel));
                // What the answer means when the provider did not say (spec §9.7, §9.11), for Map only: a pool's
                // repair above saw the provider's own reading.
                return new Outcome(response, relayed, refusal ?? ByMeaning((int)response.StatusCode, body), key);
            }

            response.Dispose();
            (key, why) = await native.ResolveAsync(upstream, credential, ct);
            if (why is not null)
            {
                await DataPlane.Upstream(context, protocol, "upstream_unavailable", why).ExecuteAsync(context);
                return null;
            }
        }
    }

    /// <summary>Whether the error body names the attribution value the platform sent on this attempt.</summary>
    internal static bool NamesSentAttribution(INativeKeyProvider provider, IReadOnlyList<KeyValuePair<string, string?>> sent, byte[] body)
    {
        if (provider.AttributionHeader is not { } header) return false;
        var value = sent.LastOrDefault(h => string.Equals(h.Key, header, StringComparison.OrdinalIgnoreCase)).Value;
        return !string.IsNullOrEmpty(value) && Encoding.UTF8.GetString(body).Contains(value, StringComparison.Ordinal);
    }

    /// <summary>The provider's headers for this request, or null after writing the refusal (the provider could not
    /// make what it must send, e.g. a required attribution id).</summary>
    private static async Task<IReadOnlyList<KeyValuePair<string, string?>>?> ExtraHeadersAsync(HttpContext context, string protocol,
        INativeKeyProvider provider, UpstreamConfig upstream, CredentialRecord credential, CancellationToken ct)
    {
        try { return await provider.RequestHeadersAsync(upstream, credential, context.Request.Headers, ct) ?? []; }
        catch (NativeKeyUnavailableException e)
        {
            await DataPlane.Upstream(context, protocol, "upstream_unavailable", e.Message).ExecuteAsync(context);
            return null;
        }
        catch (NativeRequestRefusedException e)
        {
            await DataPlane.Refuse(context, protocol, 400, "field_not_allowed", e.Message, "invalid_request_error").ExecuteAsync(context);
            return null;
        }
    }

    /// <summary>The provider's own scrub (<see cref="INativeKeyProvider.ScrubText"/>) over an error body.</summary>
    public static byte[] ScrubFor(INativeKeyProvider provider, UpstreamConfig upstream, byte[] body)
    {
        if (body.Length == 0) return body;
        var text = Encoding.UTF8.GetString(body);
        var scrubbed = provider.ScrubText(upstream, text);
        return scrubbed == text ? body : Encoding.UTF8.GetBytes(scrubbed);
    }

    /// <summary>A response header that is not relayed: its value carries the presented key or its prefix, or the
    /// provider's scrub would change it.</summary>
    public static bool Leaks(INativeKeyProvider provider, UpstreamConfig upstream, IEnumerable<string> values, string? key) =>
        CarriesKey(values, key) || values.Any(v => provider.ScrubText(upstream, v) != v);

    /// <summary>The platform's own answer for an upstream error it understands, or null to relay the (scrubbed) one.
    /// Keyed on what the answer means, not on its status (spec §9.11), each with its protocol code (§9.8: null is not
    /// a code): a model the upstream does not serve is <c>502 model_unavailable</c>; a mirror's limit is
    /// <c>429 token_limit_exceeded</c> with <c>{prefix}limit</c>; the operator's credit or budget is
    /// <c>503 upstream_budget_exhausted</c>; throttling is <c>429 upstream_rate_limited</c>; a refused platform
    /// credential or attribution is <c>502 upstream_unavailable</c>.</summary>
    public static IResult? Map(HttpContext context, string protocol, Outcome outcome, ILogger log, UpstreamConfig upstream, string registration)
    {
        var status = outcome.Response.StatusCode;
        var refusal = outcome.Refusal;
        switch (refusal?.Kind)
        {
            case UpstreamRefusalKind.ModelNotServed:
                // Granted by the platform, but the upstream does not serve that id (a retired or misdeclared deployment).
                log.LogWarning("Upstream {Upstream} does not serve the model it was asked for ({Registration}): check the platform's catalogue", upstream.Id, registration);
                return DataPlane.Upstream(context, protocol, "model_unavailable", "The model service does not serve this model right now.");
            case UpstreamRefusalKind.AttributionRejected:
                // The caller sent nothing wrong: the id is the platform's. Its body names the id, so it is not relayed.
                log.LogWarning("Upstream {Upstream} refused the platform's attribution for {Registration} after a repair", upstream.Id, registration);
                return DataPlane.Upstream(context, protocol, "upstream_unavailable", "The model service refused the platform's attribution for this registration.");
            case UpstreamRefusalKind.LimitReached:
                // A mirror of one of the registration's own limits refused (spec §9.7): that limit is reached, by the
                // upstream's count, whatever status the upstream used.
                var limit = refusal.Limit ?? "tokensPerMonth";
                return DataPlane.Refuse(context, protocol, 429, "token_limit_exceeded", $"Token limit reached: {limit}.", "rate_limit_error", null,
                    refusal.RetryAfterSeconds ?? RetryAfter(outcome.Response) ?? (limit == "tokensPerMonth" ? SecondsToMonthEnd(DateTimeOffset.UtcNow) : 60), limit);
            case UpstreamRefusalKind.CostCap when refusal.AccountWide:
                // The upstream account's credit or an operator's budget: no registration reached a limit of its own, so
                // not token_limit_exceeded and no {prefix}limit (spec §9.7 limits are per registration). The operator's
                // fault to fix; Retry-After says when the platform tries again.
                log.LogWarning("Upstream {Upstream} has no credit or budget left ({Registration}): top it up or raise the budget", upstream.Id, registration);
                return DataPlane.Upstream(context, protocol, "upstream_budget_exhausted", "The model service is out of credit or budget. Retry later.",
                    refusal.RetryAfterSeconds ?? RetryAfter(outcome.Response) ?? 300);
            case UpstreamRefusalKind.CostCap:
                // A spending cap held for this registration alone mirrors its monthly limit (spec §9.7).
                return DataPlane.Refuse(context, protocol, 429, "token_limit_exceeded",
                    "Token limit reached: the monthly budget for this model service is used up.", "rate_limit_error", null,
                    refusal.RetryAfterSeconds ?? SecondsToMonthEnd(DateTimeOffset.UtcNow), refusal.Limit ?? "tokensPerMonth");
            case UpstreamRefusalKind.RateLimit:
                // The upstream throttles the platform, not the registration: never token_limit_exceeded (spec §9.7).
                return DataPlane.Upstream(context, protocol, "upstream_rate_limited", "The model service is throttling this platform. Retry later.",
                    refusal.RetryAfterSeconds ?? RetryAfter(outcome.Response) ?? 1);
        }
        if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            // The platform accepted this caller, so the upstream refusing the key is the platform's problem, and the
            // upstream's body may name the key. Never invalid_credential: the caller's key was good (spec §9.11).
            log.LogWarning("Upstream {Upstream} refused the platform's key for {Registration}: {Status}", upstream.Id, registration, (int)status);
            return DataPlane.Upstream(context, protocol, "upstream_unavailable", "The model service refused the platform's credentials.");
        }
        return null;
    }

    private static readonly Regex Url = new(@"https?://\S+", RegexOptions.Compiled);
    private static readonly Regex NamesBudget = new(
        @"quota|spend(ing)?[ _-]?limit|budget|credit|billing|usage[ _-]?limit|payment[ _-]?required",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// What an upstream error means when its provider did not classify it (spec §9.7, §9.11), for any upstream: a
    /// <c>402</c>, or a <c>429</c>, <c>403</c> or <c>422</c> whose body names a quota, a spend limit, a budget, credit
    /// or billing (e.g. <c>insufficient_quota</c>, <c>credit_balance_exhausted</c>), is the operator's account out of
    /// budget; any other <c>429</c> is throttling. A link in the message is not read, so a throttling answer that
    /// points at a "quotaincrease" page stays throttling. Null: not a refusal this table covers.
    /// </summary>
    public static UpstreamRefusal? ByMeaning(int status, ReadOnlySpan<byte> body)
    {
        if (status == 402) return new UpstreamRefusal(UpstreamRefusalKind.CostCap, AccountWide: true);
        // The OpenAI convention for a model the upstream does not serve, which most compatible services follow (§9.11:
        // 502 model_unavailable, never relayed as the caller's 404).
        if (status == 404) return ModelNotFound.IsMatch(Encoding.UTF8.GetString(body)) ? new UpstreamRefusal(UpstreamRefusalKind.ModelNotServed) : null;
        if (status is not (429 or 403 or 422)) return null;
        var text = Url.Replace(Encoding.UTF8.GetString(body), "");
        if (NamesBudget.IsMatch(text)) return new UpstreamRefusal(UpstreamRefusalKind.CostCap, AccountWide: true);
        return status == 429 ? new UpstreamRefusal(UpstreamRefusalKind.RateLimit) : null;
    }

    /// <summary>An error answer of an upstream that is not an <c>openai-compatible</c> one (a Foundry mirror), read
    /// (capped) and classified as <see cref="SendAsync"/> does, so <see cref="Map"/> can answer it.</summary>
    public static async Task<Outcome> ErrorAsync(HttpResponseMessage response, string? key, CancellationToken ct)
    {
        var body = await ReadCappedAsync(response, ct);
        var refusal = ByMeaning((int)response.StatusCode, body)
            ?? (response.StatusCode == HttpStatusCode.Unauthorized ? new UpstreamRefusal(UpstreamRefusalKind.KeyRejected) : null);
        var relayed = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? null : Redact(body, key);
        return new Outcome(response, relayed, refusal, key);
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

    /// <summary><see cref="Redact"/>, the common shapes of an upstream identifier removed (<see cref="ScrubIds"/>), and
    /// the upstream's model id replaced by the caller's name for it.</summary>
    public static byte[] Scrub(byte[] body, string? key, string? upstreamModel, string? callerModel)
    {
        body = ScrubIds(Redact(body, key));
        if (string.IsNullOrEmpty(upstreamModel) || string.IsNullOrEmpty(callerModel) || body.Length == 0
            || string.Equals(upstreamModel, callerModel, StringComparison.Ordinal)) return body;
        var text = Encoding.UTF8.GetString(body);
        if (!text.Contains(upstreamModel, StringComparison.OrdinalIgnoreCase)) return body;
        return Encoding.UTF8.GetBytes(text.Replace(upstreamModel, callerModel, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The identifier shapes the common upstream conventions put in an error body, whatever the provider (spec §9.11:
    /// MUST for a relayed error body): request ids (<c>req_…</c>), organisation and project ids
    /// (<c>org-…</c>, <c>org_…</c>, <c>proj_…</c>) and workspace ids (<c>wrkspc_…</c>). A provider that knows its own
    /// adds to this through <see cref="INativeKeyProvider.ScrubText"/>. Eight or more letters and digits after the prefix,
    /// at least one a digit and none an underscore or hyphen, so words and codes such as <c>org-specific</c> or
    /// <c>req_validation_error</c> stay. Shape-based: an id of another shape (a bare UUID, <c>gen-…</c>) is not caught.
    /// </summary>
    public static byte[] ScrubIds(byte[] body)
    {
        if (body.Length == 0) return body;
        var text = Encoding.UTF8.GetString(body);
        var scrubbed = UpstreamIds.Replace(text, "[redacted]");
        return scrubbed == text ? body : Encoding.UTF8.GetBytes(scrubbed);
    }

    private static readonly Regex UpstreamIds = new(@"(?<![A-Za-z0-9_-])(?:req_|org-|org_|proj_|wrkspc_)(?=[A-Za-z0-9]*[0-9])[A-Za-z0-9]{8,}(?![A-Za-z0-9_-])", RegexOptions.Compiled);
    private static readonly Regex ModelNotFound = new(@"""code""\s*:\s*""model_not_found""", RegexOptions.Compiled);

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
