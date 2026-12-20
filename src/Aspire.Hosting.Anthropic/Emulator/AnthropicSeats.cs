using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Aspire.Hosting.AnthropicOrganization.Emulator;

/// <summary>Client assertions inside metadata.user_id. Only the bearer identifies the seat.</summary>
internal sealed record SeatMetadata(
    [property: JsonPropertyName("device_id")] string? DeviceId,
    [property: JsonPropertyName("account_uuid")] string? AccountUuid,
    [property: JsonPropertyName("session_id")] string? SessionId,
    [property: JsonPropertyName("cc_entrypoint")] string? EntryPoint)
{
    public static SeatMetadata? Parse(JsonObject? body)
    {
        if (body?["metadata"] is not JsonObject metadata || metadata["user_id"] is not JsonValue id ||
            !id.TryGetValue<string>(out var json)) return null;
        try { return JsonSerializer.Deserialize<SeatMetadata>(json); }
        catch (JsonException) { return null; } // Plain user ids are also legal.
    }
}

internal sealed record SeatCall(DateTimeOffset At, Guid AccountUuid, string? Model, string RequestId, string? ClaudeCodeSessionId,
    SeatMetadata? Metadata, bool CountTokens, int Status, long InputTokens, long OutputTokens,
    long CacheReadInputTokens = 0, long CacheCreationInputTokens = 0, decimal WeightedTokens = 0)
{
    public bool AccountMismatch => Metadata?.AccountUuid is { } claimed &&
        !string.Equals(claimed, AccountUuid.ToString(), StringComparison.OrdinalIgnoreCase);
}

internal sealed record SeatWindow(decimal Utilization, long Reset)
{
    public string Status => Utilization >= 1 ? "rejected" : Utilization >= 0.8m ? "allowed_warning" : "allowed";
}

internal sealed partial class AnthropicState
{
    public AnthropicSeatPlan SeatPlan { get; }
    public IReadOnlyList<AnthropicSeatSeed> Seats { get { lock (_gate) return _doc.Seats.ToList(); } }
    public IReadOnlyList<SeatCall> SeatCalls { get { lock (_gate) return _doc.SeatCalls.ToList(); } }

    private void SeedSeats(AnthropicSeatPlan plan)
    {
        if (plan.PlanType is not ("team" or "enterprise") || plan.Standard5h <= 0 || plan.Standard7d <= 0 ||
            plan.Premium5h <= 0 || plan.Premium7d <= 0 || plan.ModelWeights?.Values.Any(w => w < 0) == true)
            throw new ArgumentException("Expected a team or enterprise seat plan, positive capacities and non-negative model weights.");
        foreach (var seed in plan.Seats ?? [])
        {
            if (SeatProblem(seed) is { } problem) throw new ArgumentException(problem);
            var index = _doc.Seats.FindIndex(s => seed.AccountUuid == default
                ? s.Email.Equals(seed.Email, StringComparison.OrdinalIgnoreCase) : s.AccountUuid == seed.AccountUuid);
            if (index >= 0) _doc.Seats[index] = seed with { AccountUuid = _doc.Seats[index].AccountUuid };
            else _doc.Seats.Add(WithAccountId(seed));
        }
    }

    private static AnthropicSeatSeed WithAccountId(AnthropicSeatSeed seed) =>
        seed.AccountUuid == default ? seed with { AccountUuid = Guid.NewGuid() } : seed;

    public static string? SeatProblem(AnthropicSeatSeed seat)
    {
        if (string.IsNullOrWhiteSpace(seat.Email) || !seat.Email.Contains('@') || !seat.Email.EndsWith(".test", StringComparison.OrdinalIgnoreCase))
            return "A .test email is required";
        if (string.IsNullOrWhiteSpace(seat.DisplayName)) return "displayName is required";
        return seat.SeatTier is "standard" or "premium" ? null : "seatTier must be standard or premium";
    }

    public AnthropicSeatSeed? CreateSeat(AnthropicSeatSeed seed)
    {
        lock (_gate)
        {
            if (_doc.Seats.Any(s => s.AccountUuid == seed.AccountUuid || s.Email.Equals(seed.Email, StringComparison.OrdinalIgnoreCase))) return null;
            var seat = WithAccountId(seed);
            _doc.Seats.Add(seat);
            Save();
            return seat;
        }
    }

    public string IssueToken(AnthropicSeatSeed seat)
    {
        lock (_gate)
        {
            var token = NewId("sk-ant-oat01-emu-");
            _doc.SeatTokens[seat.AccountUuid] = token;
            Save();
            return token;
        }
    }

    public bool RevokeToken(Guid accountUuid)
    {
        lock (_gate)
        {
            if (!_doc.SeatTokens.Remove(accountUuid)) return false;
            Save();
            return true;
        }
    }

    public AnthropicSeatSeed? FindSeat(string token)
    {
        lock (_gate) return _doc.Seats.FirstOrDefault(s => _doc.SeatTokens.GetValueOrDefault(s.AccountUuid) == token);
    }

    private decimal ModelWeight(string model)
    {
        var family = model.Contains("opus") ? "opus" : model.Contains("haiku") ? "haiku" : "sonnet";
        var weights = SeatPlan.ModelWeights;
        if (weights is not null && (weights.TryGetValue(model, out var weight) || weights.TryGetValue(family, out weight))) return weight;
        return family switch { "opus" => 5m, "haiku" => 0.2m, _ => 1m };
    }

    // Decide and record together so concurrent requests cannot spend the same remaining quota.
    public (SeatWindow FiveHour, SeatWindow SevenDay, bool Limited) RecordSeat(AnthropicSeatSeed seat, SeatCall call)
    {
        lock (_gate)
        {
            var premium = seat.SeatTier == "premium";
            var charge = call.Status == 200 && !call.CountTokens ? ModelWeight(call.Model!) * (call.OutputTokens + call.InputTokens / 5m) : 0;
            SeatWindow Window(TimeSpan duration, decimal capacity)
            {
                var used = charge;
                var oldest = call.At;
                var cutoff = call.At - duration;
                foreach (var item in _doc.SeatCalls)
                {
                    if (item.AccountUuid != seat.AccountUuid || item.At <= cutoff || item.WeightedTokens == 0) continue;
                    used += item.WeightedTokens;
                    if (item.At < oldest) oldest = item.At;
                }
                return new SeatWindow(used / capacity, (oldest + duration).ToUnixTimeSeconds());
            }

            var five = Window(TimeSpan.FromHours(5), premium ? SeatPlan.Premium5h : SeatPlan.Standard5h);
            var seven = Window(TimeSpan.FromDays(7), premium ? SeatPlan.Premium7d : SeatPlan.Standard7d);
            // Headers show the attempted utilization. A refused request never spends quota on retries.
            var limited = call.Status == 200 && (five.Utilization >= 1 || seven.Utilization >= 1);
            _doc.SeatCalls.Add(limited ? call with { Status = 429, InputTokens = 0, OutputTokens = 0 }
                : call with { WeightedTokens = charge });
            Save();
            return (five, seven, limited);
        }
    }
}
