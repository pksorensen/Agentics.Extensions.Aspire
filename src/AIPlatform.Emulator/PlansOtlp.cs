using System.Buffers.Binary;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;

namespace AIPlatform.Emulator;

internal sealed record TelemetryBinding(string Plan, PlanProfile Lane, string Source, string ProfileName,
    TelemetryProfile Profile, bool AllowContent, Dictionary<string, string> Repositories);

internal static class PlanOtlp
{
    internal const int MaxBytes = 4 * 1024 * 1024;
    private static readonly JsonParser Json = new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static void Map(WebApplication app, EmulatorConfig config, Dictionary<string, PlanProfile> lanes, PlanLedger ledger)
    {
        var credentials = new List<(byte[] Hash, Dictionary<string, TelemetryBinding> Services)>();
        var ids = new HashSet<string>();
        foreach (var plan in config.Plans)
        {
            if (plan.Telemetry is not { } settings) continue;
            if (settings.GraceSeconds < 0 || settings.JoinWindowSeconds < 0 || settings.Content is not ("allow" or "reject")
                || settings.Sources is not { Length: > 0 })
                throw new InvalidOperationException($"Invalid telemetry settings for plan '{plan.Id}'.");
            var repositories = (settings.Repositories ?? []).ToDictionary(
                r => TelemetryProfile.RepositoryUrl(r.Key) ?? throw new InvalidOperationException("Invalid repository URL."),
                r => !string.IsNullOrWhiteSpace(r.Value) ? r.Value : throw new InvalidOperationException("Missing project."));
            foreach (var source in settings.Sources)
            {
                if (!Ids.IsId(source.Id) || !ids.Add(source.Id) || source.Profiles is not { Length: > 0 }
                    || source.Content is not (null or "allow" or "reject") || source.TokenHash is not { Length: 64 }
                    || !source.TokenHash.All(Uri.IsHexDigit))
                    throw new InvalidOperationException($"Invalid or duplicate telemetry source for plan '{plan.Id}'.");
                var hash = Convert.FromHexString(source.TokenHash);
                if (credentials.Any(c => c.Hash.SequenceEqual(hash)))
                    throw new InvalidOperationException("Each telemetry source requires a distinct credential.");
                var services = new Dictionary<string, TelemetryBinding>();
                foreach (var name in source.Profiles)
                {
                    var profile = TelemetryProfile.Load(name);
                    var binding = new TelemetryBinding(plan.Id, lanes[plan.Id], source.Id, name, profile,
                        (source.Content ?? settings.Content) == "allow", repositories);
                    foreach (var service in profile.Services) services.Add(service, binding);
                }
                credentials.Add((hash, services));
            }
        }
        if (credentials.Count == 0) return;
        if (lanes.ContainsKey("telemetry")) throw new InvalidOperationException("Plan id 'telemetry' conflicts with OTLP.");

        app.MapPost("/otlp/v1/{signal}", async (HttpRequest request, string signal, CancellationToken ct) =>
        {
            if (signal is not ("logs" or "traces" or "metrics")) return Results.NotFound();
            if (!AuthenticationHeaderValue.TryParse(request.Headers.Authorization, out var auth)
                || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(auth.Parameter))
                return Results.Unauthorized();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(auth.Parameter));
            Dictionary<string, TelemetryBinding>? services = null;
            foreach (var source in credentials)
                if (CryptographicOperations.FixedTimeEquals(source.Hash, hash)) services = source.Services;
            if (services is null) return Results.Unauthorized();

            var media = request.GetTypedHeaders().ContentType?.MediaType.Value?.ToLowerInvariant();
            var encoding = request.Headers.ContentEncoding.ToString().ToLowerInvariant();
            if (media is not ("application/json" or "application/x-protobuf") || encoding is not ("" or "gzip" or "identity"))
                return Results.StatusCode(415);
            if (request.ContentLength > MaxBytes) return Results.StatusCode(413);
            ExportLogsServiceRequest? logs = null;
            try
            {
                var bytes = await ReadLimited(request.Body, ct);
                if (encoding == "gzip")
                {
                    if (bytes.Length < 18) return Results.BadRequest();
                    using var gzip = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
                    var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4));
                    bytes = await ReadLimited(gzip, ct);
                    if (size != bytes.Length) return Results.BadRequest();
                }
                T Decode<T>(MessageParser<T> parser) where T : IMessage<T>, new() =>
                    media == "application/json" ? Json.Parse<T>(Utf8.GetString(bytes)) : parser.ParseFrom(bytes);

                // Only per-call log events are billable. Validate the other signals without retaining them.
                switch (signal)
                {
                    case "logs": logs = Decode(ExportLogsServiceRequest.Parser); break;
                    case "metrics": Decode(ExportMetricsServiceRequest.Parser); break;
                    case "traces": Decode(ExportTraceServiceRequest.Parser); break;
                }
            }
            catch (BadHttpRequestException e) { return Results.StatusCode(e.StatusCode); }
            catch (Exception e) when (e is InvalidDataException or InvalidProtocolBufferException or InvalidJsonException
                or DecoderFallbackException or FormatException or OverflowException)
            {
                return Results.BadRequest();
            }

            if (logs is not null)
            {
                foreach (var group in logs.ResourceLogs)
                {
                    var attributes = group.Resource?.Attributes;
                    var service = attributes?.FirstOrDefault(a => a.Key == "service.name")?.Value?.StringValue;
                    if (service is null || !services.TryGetValue(service, out var binding)) continue;
                    foreach (var scope in group.ScopeLogs)
                        foreach (var log in scope.LogRecords)
                            if (binding.Profile.Normalize(binding, log, attributes!) is { } record) ledger.Append(ledger.Resolve(record));
                }
            }
            return Results.Bytes(media == "application/json" ? "{}"u8.ToArray() : [], media);
        });
    }

    private static async Task<byte[]> ReadLimited(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > MaxBytes) throw new BadHttpRequestException("OTLP body too large.", 413);
            buffer.Write(chunk, 0, n);
        }
        return buffer.ToArray();
    }
}
