using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Aspire.Hosting.AI;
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

public sealed class AnthropicPlanBuilder
{
    internal List<SeatPlanBuilder> Items { get; } = [];
    public SeatPlanBuilder ClaudeTeam(string id, decimal seatPrice, string currency = "USD") =>
        SeatPlanBuilder.Add(Items, id, seatPrice, currency, "anthropic-seat", "team");
    public SeatPlanBuilder ClaudeEnterprise(string id, decimal seatPrice, string currency = "USD") =>
        SeatPlanBuilder.Add(Items, id, seatPrice, currency, "anthropic-seat", "enterprise");
}

public sealed class OpenAIPlanBuilder
{
    internal List<SeatPlanBuilder> Items { get; } = [];
    public SeatPlanBuilder ChatGptBusiness(string id, decimal seatPrice, string currency = "USD") =>
        SeatPlanBuilder.Add(Items, id, seatPrice, currency, "chatgpt-seat", "business");
    public SeatPlanBuilder ChatGptEnterprise(string id, decimal seatPrice, string currency = "USD") =>
        SeatPlanBuilder.Add(Items, id, seatPrice, currency, "chatgpt-seat", "enterprise");
}

internal sealed record Seat(string Email, string Name, bool Premium, string PrincipalId);

public sealed class SeatPlanBuilder
{
    private SeatPlanBuilder(string id, decimal price, string currency, string profile, string type) =>
        (Id, Price, Currency, Profile, Type) = (id, price, currency, profile, type);

    internal static SeatPlanBuilder Add(List<SeatPlanBuilder> items, string id, decimal price, string currency, string profile, string type)
    {
        if (!AIPlatformIds.IsValidId(id) || id == "telemetry") throw new ArgumentException("Invalid or reserved plan id.", nameof(id));
        ArgumentOutOfRangeException.ThrowIfNegative(price);
        ArgumentException.ThrowIfNullOrWhiteSpace(currency);
        var plan = new SeatPlanBuilder(id, price, currency, profile, type);
        items.Add(plan);
        return plan;
    }

    internal string Id { get; }
    internal decimal Price { get; }
    internal string Currency { get; }
    internal string Profile { get; }
    internal string Type { get; }
    internal bool IsClaude => Profile == "anthropic-seat";
    internal List<Seat> Seats { get; } = [];
    internal Dictionary<string, string> Repositories { get; } = [];
    internal PlanPolicyBuilder PolicyOptions { get; } = new();
    internal ParameterResource? Token { get; set; }
    internal IResource? Organization { get; set; }
    internal EndpointReference? Vendor => Organization switch
    {
        AnthropicOrganizationResource a => a.Emulator?.Endpoint,
        OpenAIOrganizationResource o => o.Emulator?.Endpoint,
        _ => null,
    };

    /// <summary>Seed a local seat. For a live subscription supply the vendor's principal id.</summary>
    public SeatPlanBuilder Seat(string email, string displayName, bool premium = false, string? principalId = null)
    {
        if (!MailAddress.TryCreate(email, out var address) || address.Address != email ||
            email.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '@' or '_' or '-' or '+')))
            throw new ArgumentException("Expected a seat email.", nameof(email));
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        // Keep the emulator identity and ledger key stable across restarts without a second roster on disk.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{Id}/{email.ToLowerInvariant()}"));
        principalId ??= new Guid(hash.AsSpan(0, 16)).ToString();
        ArgumentException.ThrowIfNullOrWhiteSpace(principalId);
        if (Seats.Any(s => s.Email.Equals(email, StringComparison.OrdinalIgnoreCase) || s.PrincipalId == principalId))
            throw new ArgumentException("Duplicate seat.", nameof(email));
        Seats.Add(new(email, displayName, premium, principalId));
        return this;
    }

    public SeatPlanBuilder Project(string id, string repo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Repositories.Add(repo, id);
        return this;
    }

    public SeatPlanBuilder Policy(Action<PlanPolicyBuilder> configure)
    {
        if (IsClaude) throw new InvalidOperationException("This policy applies to Codex plans.");
        configure(PolicyOptions);
        return this;
    }

    public SeatPlanBuilder TelemetryToken(IResourceBuilder<ParameterResource> token)
    {
        if (!token.Resource.Secret) throw new ArgumentException("Telemetry requires a secret parameter.", nameof(token));
        Token = token.Resource;
        return this;
    }
}
