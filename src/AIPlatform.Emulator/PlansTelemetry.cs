using System.Globalization;
using System.Text.Json;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;

namespace AIPlatform.Emulator;

public sealed record PlanTelemetryConfig(TelemetrySource[] Sources, bool Required = false, string Content = "reject",
    bool IncludeInAllocation = true, int GraceSeconds = 60, int JoinWindowSeconds = 300,
    Dictionary<string, string>? Repositories = null);

public sealed record TelemetrySource(string Id, string[] Profiles, string TokenHash, string? Content = null);

internal sealed record TelemetryPrincipal(string? Id, string? Email, string Confidence = "client-asserted");

internal sealed record PlanTelemetry(DateTimeOffset At, string Plan, string Source, string Profile, string Event,
    string? SessionId, TelemetryPrincipal Principal, string? Workspace, string? Repository, string? RepositoryProject,
    string? Model, PlanTokens? Tokens, decimal WeightedTokens, string? CorrelationId, int ToolCalls, string? ToolName,
    long? DurationMs, Dictionary<string, string>? Content, string Disposition, string Project = "unattributed",
    string AttributionSource = "unattributed") : PlanEntry;

internal sealed record TelemetryTokens(string Input, string Output, string CacheRead, string CacheCreation,
    bool InputIncludesCacheRead);

internal sealed record TelemetryProfile(string[] Services, string[] UsageEvents, string[] ToolEvents, string[] ContextEvents,
    Dictionary<string, Dictionary<string, string>>? EventFilters, string Session, string[] Subject, string Email,
    string Workspace, string Repository, string Model, string[] Correlation, string Duration, string Tool,
    TelemetryTokens Tokens, string[] Content)
{
    public static TelemetryProfile Load(string name)
    {
        using var resource = typeof(TelemetryProfile).Assembly.GetManifestResourceStream(
            $"AIPlatform.Emulator.TelemetryProfiles.{name}.json")
            ?? throw new InvalidOperationException($"Unknown telemetry profile '{name}'.");
        return JsonSerializer.Deserialize<TelemetryProfile>(resource, EmulatorConfig.ReadOptions)!;
    }

    public static string? RepositoryUrl(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http" or "ssh" or "git")
            || uri.Host.Length == 0) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        return path.Length > 1 ? $"{uri.Scheme}://{uri.Authority}{path}" : null;
    }

    // Only selected scalar fields cross the ingestion boundary. Never serialize the OTLP envelope.
    public PlanTelemetry? Normalize(TelemetryBinding binding, LogRecord log, IEnumerable<KeyValue> resource)
    {
        var fields = new Dictionary<string, string>();
        foreach (var pair in resource.Concat(log.Attributes))
        {
            var value = pair.Value?.ValueCase switch
            {
                AnyValue.ValueOneofCase.StringValue => pair.Value.StringValue,
                AnyValue.ValueOneofCase.IntValue => pair.Value.IntValue.ToString(CultureInfo.InvariantCulture),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(value)) fields[pair.Key] = value;
        }
        string? Read(string key) => fields.GetValueOrDefault(key);
        long? Count(string key) => long.TryParse(Read(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        var name = Read("event.name") ?? log.EventName;
        var tool = ToolEvents.Contains(name);
        var usage = UsageEvents.Contains(name);
        if (!usage && !tool && !ContextEvents.Contains(name)) return null;
        if (EventFilters?.GetValueOrDefault(name) is { } filters && filters.Any(f => Read(f.Key) != f.Value)) return null;

        var repository = RepositoryUrl(Read(Repository));
        var input = Count(Tokens.Input);
        var output = Count(Tokens.Output);
        PlanTokens? tokens = null;
        if (usage && (input.HasValue || output.HasValue))
        {
            var read = Count(Tokens.CacheRead) ?? 0;
            var uncached = Tokens.InputIncludesCacheRead ? Math.Max(0, (input ?? 0) - read) : input ?? 0;
            tokens = new(uncached, output ?? 0, read, Count(Tokens.CacheCreation) ?? 0);
        }
        Dictionary<string, string>? content = null;
        if (binding.AllowContent)
        {
            foreach (var key in Content)
                if (Read(key) is { } text) (content ??= [])[key] = text;
            if (log.Body?.ValueCase == AnyValue.ValueOneofCase.StringValue) (content ??= [])["body"] = log.Body.StringValue;
        }
        if (tokens is null && !tool && repository is null && content is null) return null;

        var nanos = log.TimeUnixNano != 0 ? log.TimeUnixNano : log.ObservedTimeUnixNano;
        var at = nanos != 0 ? DateTimeOffset.UnixEpoch.AddTicks((long)(nanos / 100))
            : Time.TryParse(Read("event.timestamp"), out var date) ? date : DateTimeOffset.UtcNow;
        var email = Read(Email);
        var subject = Subject.Select(Read).FirstOrDefault(v => v is not null);
        var model = Read(Model);
        return new(at, binding.Plan, binding.Source, binding.ProfileName, name, Read(Session), new(subject, email),
            Read(Workspace), repository, repository is null ? null : binding.Repositories.GetValueOrDefault(repository),
            model, tokens, tokens?.Weighted(binding.Lane.ForModel(model)) ?? 0,
            Correlation.Select(Read).FirstOrDefault(v => v is not null), tool ? 1 : 0, tool ? Read(Tool) : null,
            Count(Duration), content, tokens is not null ? "telemetry-only" : tool ? "tool" : "context");
    }
}
