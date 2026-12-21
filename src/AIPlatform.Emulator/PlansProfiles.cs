using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

public sealed record PlanSeat(string PrincipalId, string? Email = null, string? Workspace = null,
    string? PlanType = null, string? Tier = null, string Source = "observed",
    DateTimeOffset? FirstSeen = null, DateTimeOffset? LastSeen = null);
public sealed record PlanConfig(string Id, string Profile, decimal PricePerSeat, string Currency,
    string? Upstream = null, string Period = "month", PlanTelemetryConfig? Telemetry = null,
    bool Emulated = false, PlanPolicy? Policy = null, string[]? Organizations = null,
    Dictionary<string, decimal>? Prices = null);

public sealed record PlanPolicy(string[]? SandboxModes = null, string? ReasoningEffort = null, string? TelemetryOrigin = null);

internal sealed record PlanIdentityProfile(string Kind, string[] Subject, string[]? Email, string[]? Workspace,
    string[]? PlanType, string[]? Field, string[]? Session, string? JwksUrl, string? Issuer, string? Audience,
    string? IntrospectionUrl, string[]? Tier = null, bool CreateAssertedSeats = false);

internal sealed record PlanQuota(string Window, decimal? Utilization, DateTimeOffset? ResetAt, string? Status);

internal sealed record PlanQuotaMapping(string Window, string Utilization, string ResetAt, string? Status, bool Percent)
{
    public PlanQuota? Read(IHeaderDictionary headers)
    {
        decimal? usage = decimal.TryParse(headers[Utilization], CultureInfo.InvariantCulture, out var value)
            ? value / (Percent ? 100m : 1m) : null;
        DateTimeOffset? reset = long.TryParse(headers[ResetAt], out var seconds) && seconds is >= 0 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        var status = Status is null ? null : headers[Status].FirstOrDefault();
        return usage is null && reset is null && status is null ? null : new(Window, usage, reset, status);
    }
}

internal sealed record PlanWeights(decimal Input, decimal Output, decimal CacheRead, decimal CacheCreation);

internal sealed record PlanProfile(string Origin, PlanIdentityProfile Identity, string Usage, PlanQuotaMapping[] Quota,
    string[] CorrelationHeaders, string[] SessionHeaders, Dictionary<string, PlanWeights> Weights, string[] StripHeaders, Dictionary<string, string>? PathMappings = null)
{
    public PlanWeights ForModel(string? model)
    {
        if (model is null) return Weights["*"];
        if (Weights.TryGetValue(model, out var exact)) return exact;
        var family = Weights.Keys.Where(k => k != "*" && model.Contains(k, StringComparison.OrdinalIgnoreCase))
            .MaxBy(k => k.Length);
        return Weights[family ?? "*"];
    }

    // Configuration can supply a whole document or override just part of an embedded profile.
    public static PlanProfile Load(EmulatorConfig config, PlanConfig plan)
    {
        using var resource = typeof(PlanProfile).Assembly.GetManifestResourceStream(
            $"AIPlatform.Emulator.Profiles.{plan.Profile}.json");
        var doc = resource is null ? new JsonObject() : JsonNode.Parse(resource)!.AsObject();
        if (config.PlanProfiles.TryGetValue(plan.Profile, out var overrides)) Merge(doc, overrides);
        var profile = doc.Deserialize<PlanProfile>(EmulatorConfig.ReadOptions)!;
        if (plan.Upstream is not null) profile = profile with { Origin = plan.Upstream };
        // Verification belongs to this lane, even when another lane uses the same profile against a live vendor.
        if (plan.Emulated)
        {
            var root = plan.Upstream?.TrimEnd('/') ?? throw new InvalidOperationException("Missing emulator origin.");
            profile = profile with { Identity = profile.Identity.Kind == "jwt"
                ? profile.Identity with { JwksUrl = root + "/.well-known/jwks.json" }
                : profile.Identity with { IntrospectionUrl = root + "/_emulator/seats/introspect" } };
        }
        var identity = profile.Identity;
        if (!Ids.IsId(plan.Id) || !Ids.IsId(plan.Profile) || plan.Period != "month" || plan.PricePerSeat < 0 ||
            string.IsNullOrWhiteSpace(plan.Currency) ||
            !HttpUrl(profile.Origin) || identity?.Subject is not { Length: > 0 } ||
            identity.Kind is not ("jwt" or "body-json") ||
            (identity.Kind == "body-json" && identity.Field is not { Length: > 0 }) ||
            (identity.JwksUrl is not null && (!HttpUrl(identity.JwksUrl) || identity.Kind != "jwt")) ||
            (identity.IntrospectionUrl is not null && (!HttpUrl(identity.IntrospectionUrl) || identity.Kind != "body-json")) ||
            profile.Usage is not ("messages" or "responses") || profile.Quota is null || profile.CorrelationHeaders is null ||
            profile.SessionHeaders is null || profile.StripHeaders is null || profile.Weights?.ContainsKey("*") != true ||
            profile.Weights.Values.Any(w => w.Input < 0 || w.Output < 0 || w.CacheRead < 0 || w.CacheCreation < 0))
            throw new InvalidOperationException($"Invalid plan '{plan.Id}' or profile '{plan.Profile}'.");
        return profile with { Origin = profile.Origin.TrimEnd('/') };
    }

    private static bool HttpUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "";

    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
            if (value is JsonObject nested && target[key] is JsonObject existing) Merge(existing, nested);
            else target[key] = value?.DeepClone();
    }
}
