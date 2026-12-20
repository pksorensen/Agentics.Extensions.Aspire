using System.IO.Compression;
using System.IO.Pipelines;
using System.Net.ServerSentEvents;
using System.Text.Json;
using ZstdSharp;

namespace AIPlatform.Emulator;

// Token classes are disjoint. Responses includes cache reads in input. Messages reports them separately.
internal sealed record PlanTokens(long Input, long Output, long CacheRead, long CacheCreation)
{
    public decimal Weighted(PlanWeights w) =>
        Input * w.Input + Output * w.Output + CacheRead * w.CacheRead + CacheCreation * w.CacheCreation;
}

internal sealed class PlanUsage(PlanProfile profile)
{
    public string? Model { get; private set; }
    public PlanTokens? Tokens { get; private set; }

    private static Stream? Decode(Stream bytes, string encoding) => encoding.ToLowerInvariant() switch
    {
        "zstd" => new DecompressionStream(bytes, leaveOpen: true),
        "gzip" => new GZipStream(bytes, CompressionMode.Decompress, leaveOpen: true),
        "br" => new BrotliStream(bytes, CompressionMode.Decompress, leaveOpen: true),
        "deflate" => new ZLibStream(bytes, CompressionMode.Decompress, leaveOpen: true),
        _ => null,
    };

    public async Task<JsonElement> InspectRequest(Stream bytes, string encoding, CancellationToken ct)
    {
        try
        {
            using var decoded = Decode(bytes, encoding);
            // Bound expansion of untrusted compressed bodies. This only limits the metadata copy.
            using var copy = decoded is null ? null : new StreamContent(decoded);
            if (copy is not null) await copy.LoadIntoBufferAsync(32 * 1024 * 1024, ct);
            var input = copy is null ? bytes : await copy.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(input, cancellationToken: ct);
            Model = doc.RootElement.Text("model");
            if (profile.Identity.Field is { } path && doc.RootElement.Text(path) is { } json)
                return JsonSerializer.Deserialize<JsonElement>(json);
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ZstdException or InvalidOperationException or HttpRequestException) { }
        return default;
    }

    // The client gets the original bytes first. Only the bounded side pipe goes through decompression
    // and SSE framing, so comments, partial events, line endings and compression survive unchanged.
    public async Task Relay(HttpContent content, HttpResponse response, CancellationToken ct)
    {
        var media = content.Headers.ContentType?.MediaType;
        var stream = string.Equals(media, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        if (!stream && media?.EndsWith("json", StringComparison.OrdinalIgnoreCase) != true)
        {
            await content.CopyToAsync(response.Body, ct);
            return;
        }

        await using var source = await content.ReadAsStreamAsync(ct);
        var pipe = new Pipe();
        var observing = Observe(pipe.Reader, stream, response.Headers.ContentEncoding.ToString(), ct);
        try
        {
            var buffer = new byte[16384];
            int read;
            while ((read = await source.ReadAsync(buffer, ct)) > 0)
            {
                await response.Body.WriteAsync(buffer.AsMemory(0, read), ct);
                if (stream) await response.Body.FlushAsync(ct);
                if (!observing.IsCompleted) await pipe.Writer.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
            await observing;
        }
    }

    private async Task Observe(PipeReader reader, bool stream, string encoding, CancellationToken ct)
    {
        try
        {
            using var bytes = reader.AsStream(leaveOpen: true);
            using var decoded = Decode(bytes, encoding);
            if (!stream)
            {
                using var doc = await JsonDocument.ParseAsync(decoded ?? bytes, cancellationToken: ct);
                Capture(doc.RootElement);
                return;
            }
            await foreach (var item in SseParser.Create(decoded ?? bytes).EnumerateAsync(ct))
            {
                try
                {
                    using var doc = JsonDocument.Parse(item.Data);
                    var root = doc.RootElement;
                    switch (profile.Usage, root.Text("type") ?? item.EventType)
                    {
                        case ("messages", "message_start"): Capture(root.Get("message")); break;
                        case ("messages", "message_delta"): Capture(root); break;
                        case ("responses", "response.completed"): Capture(root.Get("response")); break;
                    }
                }
                catch (JsonException) { } // Keep reading after non-JSON events.
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or ZstdException or IOException or InvalidOperationException) { }
        finally { await reader.CompleteAsync(); }
    }

    private void Capture(JsonElement body)
    {
        Model ??= body.Text("model");
        var usage = body.Get("usage");
        static long? Count(JsonElement value) =>
            value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n >= 0 ? n : null;
        var input = Count(usage.Get("input_tokens"));
        var output = Count(usage.Get("output_tokens"));
        if (input is null && output is null) return;
        if (profile.Usage == "responses")
        {
            var cached = Math.Min(Count(usage.Get("input_tokens_details").Get("cached_tokens")) ?? 0, input ?? 0);
            Tokens = new((input ?? 0) - cached, output ?? 0, cached, 0);
        }
        else
        {
            // Deltas contain cumulative counts and may omit fields already sent at message_start.
            Tokens = new(input ?? Tokens?.Input ?? 0, output ?? Tokens?.Output ?? 0,
                Count(usage.Get("cache_read_input_tokens")) ?? Tokens?.CacheRead ?? 0,
                Count(usage.Get("cache_creation_input_tokens")) ?? Tokens?.CacheCreation ?? 0);
        }
    }
}
