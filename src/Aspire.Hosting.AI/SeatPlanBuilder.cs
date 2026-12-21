using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

public enum PlanStorage { Jsonl, Sqlite }
public enum TelemetryContent { Reject, Allow }

public sealed class PlanTelemetryBuilder
{
    internal bool IsRequired { get; private set; }
    internal TelemetryContent Treatment { get; private set; }
    public PlanTelemetryBuilder Required() { IsRequired = true; return this; }
    public PlanTelemetryBuilder Content(TelemetryContent content) { Treatment = content; return this; }
}

public sealed class PlanPolicyBuilder
{
    internal string[]? Modes { get; private set; }
    internal string? Effort { get; private set; }

    public PlanPolicyBuilder SandboxModes(params string[] modes)
    {
        if (modes.Length == 0 || modes.Any(m => m is not ("read-only" or "workspace-write" or "danger-full-access")))
            throw new ArgumentException("Expected one or more Codex sandbox modes.", nameof(modes));
        Modes = [.. modes];
        return this;
    }

    public PlanPolicyBuilder ReasoningEffort(string effort)
    {
        if (effort is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh"))
            throw new ArgumentException("Unknown reasoning effort.", nameof(effort));
        Effort = effort;
        return this;
    }
}

public sealed class SeatPlanBuilder
{
    internal SeatPlanBuilder(decimal price, string profile)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(price);
        Price = price; Profile = profile;
    }
    internal string Id => IsClaude ? "claude" : "codex";
    internal decimal Price { get; }
    internal string CurrencyCode { get; private set; } = "USD";
    internal string Profile { get; }
    internal bool IsClaude => Profile == "anthropic-seat";
    internal List<string> Organizations { get; } = [];
    internal Dictionary<string, decimal> Prices { get; } = [];
    internal PlanPolicyBuilder PolicyOptions { get; } = new();
    internal ParameterResource? Token { get; set; }
    internal IResource? VendorResource { get; set; }
    internal EndpointReference? Vendor => VendorResource switch
    {
        AnthropicOrganizationResource a => a.Emulator?.Endpoint,
        OpenAIOrganizationResource o => o.Emulator?.Endpoint,
        _ => null,
    };
    public SeatPlanBuilder Organization(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!Organizations.Contains(id)) Organizations.Add(id);
        return this;
    }
    public SeatPlanBuilder Tier(string tier, decimal price)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tier);
        ArgumentOutOfRangeException.ThrowIfNegative(price);
        Prices[tier] = price; return this;
    }
    public SeatPlanBuilder Currency(string currency)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        CurrencyCode = currency; return this;
    }
    public SeatPlanBuilder Policy(Action<PlanPolicyBuilder> configure)
    {
        if (IsClaude) throw new InvalidOperationException("This policy applies to Codex.");
        configure(PolicyOptions); return this;
    }
    public SeatPlanBuilder TelemetryToken(IResourceBuilder<ParameterResource> token)
    {
        if (!token.Resource.Secret) throw new ArgumentException("Telemetry requires a secret parameter.", nameof(token));
        Token = token.Resource; return this;
    }
}
