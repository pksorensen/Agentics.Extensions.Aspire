using System.Buffers;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace AIPlatform.Emulator.Native;

/// <summary>
/// The thin data plane (<c>"dataPlane": "passthrough"</c> on an upstream). By the time a request gets here the
/// platform has done what needs no body: the credential (spec §9.2), the registration's state (§8.10), the model
/// against the grant and the boundary (§9.4, §12.3) and the limit windows (§9.7), all from memory.
/// <para>What it then changes: the credential header (the upstream's key instead of the caller's, unless
/// <c>native.keys</c> is <c>caller</c>), the bytes of the <c>model</c> value when the route maps it to another
/// upstream name, the members the platform pins when the caller left them out (<see cref="RequestFields"/>, e.g.
/// <c>store: false</c> on a Responses request), the caller-context request headers (§9.5) and the response headers
/// (§9.6, §9.8). Everything else, request body and response body, is forwarded as bytes. A member the platform
/// would strip on the full plane is refused here instead.</para>
/// <para>What it gives up against <c>full</c>, because each needs the body: the response's <c>model</c> stays
/// the upstream's name (§9.4 SHOULD); usage is not read from the answer (§14.1), so it must come from the
/// upstream (<see cref="INativeKeyProvider.UsageAsync"/>) or stays a request count; the platform's token limits
/// (§9.7) therefore lag or do not bite; and <c>stream_options.include_usage</c> is not added to a streamed chat
/// request. Upstream refusals are handled as in <c>full</c> (<see cref="UpstreamExchange"/>): a refusal is answered
/// by its meaning in the protocol's terms (spec §9.7, §9.11), e.g. <c>429 token_limit_exceeded</c> for a mirror's
/// used-up cap, <c>503 upstream_budget_exhausted</c> for the operator's, <c>429 upstream_rate_limited</c> for
/// throttling, <c>502 model_unavailable</c> or <c>502 upstream_unavailable</c> (a 401/403); any other error is
/// relayed with the key and the upstream's model id scrubbed out.</para>
/// </summary>
internal static class Passthrough
{
    public static async Task ForwardAsync(HttpContext context, UpstreamConfig upstream, ModelConfig model, DataPlane.Holder holder,
        byte[] raw, ModelPeek peek, string path, string protocol, bool countOnly, DateTimeOffset now, RequestFields.Verdict? verdict = null)
    {
        var services = context.RequestServices;
        var native = services.GetRequiredService<NativeKeys>();
        var store = services.GetRequiredService<PlatformStore>();
        var log = services.GetRequiredService<ILoggerFactory>().CreateLogger("AIPlatform.Emulator.Passthrough");
        var reg = holder.Registration;
        var ct = context.RequestAborted;

        // Two `model` members were refused before the plane was chosen (DataPlane.Inference).

        // The body as it came, except the bytes of the model value when the upstream calls the model something else.
        var body = peek.Model == model.Deployment ? raw : ModelPeek.Replace(raw, peek, model.Deployment);
        // And the verdict of RequestFields as byte edits: the attribution ids it removes, the members the platform pins
        // when the caller left them out. Fail closed: a body the edit cannot account for is not sent.
        if (verdict is { Changes: true })
        {
            try { body = RequestFields.Apply(body, verdict); }
            catch (InvalidOperationException)
            {
                await DataPlane.Refuse(context, protocol, 400, "invalid_request", "The request body is not JSON this platform can read; nothing was sent.", "invalid_request_error").ExecuteAsync(context);
                return;
            }
            if (verdict.Strip.Count > 0) log.LogInformation("Removed {Members} for {Registration} on {Upstream} ({Protocol})", string.Join(", ", verdict.Strip), reg.Key, upstream.Id, protocol);
        }
        var target = protocol == DataPlane.Anthropic ? $"{upstream.AnthropicBaseUrl!.TrimEnd('/')}/{path}" : $"{upstream.BaseUrl.TrimEnd('/')}/{path}";
        var presented = DataPlane.Presented(context)!.Value;

        HttpRequestMessage Build(string? key)
        {
            var message = new HttpRequestMessage(HttpMethod.Post, target) { Content = new ByteArrayContent(body) };
            if (context.Request.ContentType is { Length: > 0 } contentType) message.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            DataPlane.CopyRequestHeaders(context, message, upstream, holder);
            if (key is not null)
            {
                // The swap: the upstream's key in the headers its API reads (spec §9.2: the caller's never goes upstream).
                native.AddKey(message, upstream, key, protocol == DataPlane.Anthropic);
            }
            else
            {
                // native.keys: caller (zero-rewrite). The platform key is the upstream's key, so the one credential
                // header the platform accepted goes on as it came. Any other credential header stays behind.
                message.Headers.TryAddWithoutValidation(presented.Header,
                    presented.Header == "authorization" ? context.Request.Headers.Authorization.ToString() : presented.Value);
            }
            return message;
        }

        // The request is attributed (spec §14.1) without its tokens, once, unless the upstream reports usage per key:
        // then the sync loop writes requests and tokens together, and writing here would count twice. Also when the
        // caller goes away once the request has left (spec §14.2: the upstream may bill it).
        var counted = 0;
        void Count()
        {
            if (countOnly || native.CapabilitiesOf(upstream).Usage || Interlocked.Exchange(ref counted, 1) == 1) return;
            store.AppendUsage(new UsageRecord
            {
                Ts = now, Project = reg.Project, App = reg.App, Stage = reg.Stage, Developer = holder.Credential.Developer,
                CredentialId = holder.Credential.Id, PlatformModel = model.Id, Geography = string.Join(",", model.Geography),
                Requests = 1, UsageMissing = true,
            });
        }
        void NotCounted() => Interlocked.Exchange(ref counted, 1);
        using var abandoned = new DataPlane.OnExit(() =>
        {
            if (!ct.IsCancellationRequested) return;
            try { Count(); }
            catch (Exception e) { log.LogWarning(e, "Could not count the abandoned request of {Registration}", reg.Key); }
        });

        UpstreamExchange.Outcome? outcome;
        try
        {
            // The key, one repair when the upstream refuses it, and the meaning of an error answer: as in full mode.
            outcome = await UpstreamExchange.SendAsync(context, protocol, native, upstream, holder.Credential, Build, ct, model.Deployment, peek.Model);
            if (outcome is null) { NotCounted(); return; }
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or JsonException)
        {
            NotCounted();
            log.LogWarning("Upstream {Upstream} unreachable for {Registration}: {Message}", upstream.Id, reg.Key, e.Message);
            await DataPlane.Upstream(context, protocol, "upstream_unavailable", "The model service is not reachable.").ExecuteAsync(context);
            return;
        }

        if (!outcome.Response.IsSuccessStatusCode) NotCounted();
        using (var response = outcome.Response)
        {
            // 401/403 are known from the status line alone: the platform accepted this caller, so the upstream
            // refusing the key is the platform's problem, and the upstream's body may name the key. A cost cap or a
            // rate limit the provider recognises is answered in the protocol's terms.
            if (UpstreamExchange.Map(context, protocol, outcome, log, upstream, reg.Key) is { } mapped)
            {
                await mapped.ExecuteAsync(context);
                return;
            }

            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var (name, values) in response.Headers.Concat(response.Content.Headers))
            {
                if (DataPlane.HopByHop.Contains(name) || DataPlane.UpstreamOnly(name) || native.UpstreamOnly(upstream, name)
                    || name.StartsWith(DataPlane.ContextPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (UpstreamExchange.Leaks(native.ProviderOf(upstream), upstream, values, outcome.Key)) continue;
                context.Response.Headers[name] = values.ToArray();
            }
            context.Response.Headers[DataPlane.GeographyHeader] = string.Join(",", model.Geography);
            context.Response.Headers[DataPlane.ContextPrefix + "project"] = reg.Project;
            context.Response.Headers[DataPlane.ContextPrefix + "app"] = reg.App;
            context.Response.Headers[DataPlane.ContextPrefix + "stage"] = reg.Stage;

            // An error answer was read already (to classify it) and scrubbed of the key.
            if (outcome.ErrorBody is { } error)
            {
                context.Response.ContentLength = error.Length;
                await context.Response.Body.WriteAsync(error, ct);
                return;
            }

            // The answer, as bytes, written as they arrive so a stream stays a stream.
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            await context.Response.StartAsync(ct);
            await using var upstreamStream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
            try
            {
                int read;
                while ((read = await upstreamStream.ReadAsync(buffer, ct)) > 0)
                {
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }

            if (response.IsSuccessStatusCode) Count();
        }
    }
}

/// <summary>
/// The top-level <c>model</c> of a JSON request body, found with a forward-only reader: no document is built and
/// the bytes are not re-written. <see cref="Start"/> and <see cref="Length"/> span the value, quotes included.
/// </summary>
internal readonly record struct ModelPeek(bool IsObject, string? Model, int Start, int Length, int Count)
{
    public static ModelPeek Read(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return default;
            string? model = null;
            int start = 0, length = 0, count = 0;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
                var isModel = reader.ValueTextEquals("model"u8);
                reader.Read();
                if (isModel)
                {
                    count++;
                    // The last one wins, as it does for a parsed document. A non-string model is no model.
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        model = reader.GetString();
                        start = (int)reader.TokenStartIndex;
                        length = (int)(reader.BytesConsumed - reader.TokenStartIndex);
                    }
                    else (model, start, length) = (null, 0, 0);
                }
                reader.Skip();
            }
            return new ModelPeek(true, model, start, length, count);
        }
        catch (JsonException) { return default; }
    }

    /// <summary>The same bytes with the model value replaced.</summary>
    public static byte[] Replace(byte[] json, ModelPeek peek, string model)
    {
        if (peek.Length == 0) return json;
        var value = JsonSerializer.SerializeToUtf8Bytes(model);
        var result = new byte[json.Length - peek.Length + value.Length];
        json.AsSpan(0, peek.Start).CopyTo(result);
        value.CopyTo(result.AsSpan(peek.Start));
        json.AsSpan(peek.Start + peek.Length).CopyTo(result.AsSpan(peek.Start + value.Length));
        return result;
    }
}
