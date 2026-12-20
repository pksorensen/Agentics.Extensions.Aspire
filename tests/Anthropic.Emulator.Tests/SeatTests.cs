using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AnthropicOrganization;
using Aspire.Hosting.AnthropicOrganization.Emulator;

namespace Anthropic.Emulator.Tests;

public sealed class SeatTests
{
    private const string Beta = "claude-code-20250219, oauth-2025-04-20";
    private static async Task<(string Token, JsonObject Account)> Create(Emulator emu, string email = "pilot@seat.test", string tier = "standard")
    {
        var (response, json) = await emu.SendJson(Emulator.Request(HttpMethod.Post, "/_emulator/seats",
            new { email, displayName = "Test Pilot", seatTier = tier }));
        response.EnsureSuccessStatusCode();
        return ((string)json["accessToken"]!, json["oauthAccount"]!.AsObject());
    }

    private static HttpRequestMessage Request(string token, object? body = null, bool count = false, string beta = Beta) =>
        Emulator.Request(HttpMethod.Post, (count ? "/v1/messages/count_tokens" : "/v1/messages") + "?beta=true",
            body ?? Emulator.Message("quota", maxTokens: 1), headers: new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + token, ["anthropic-beta"] = beta, ["x-claude-code-session-id"] = "header-session",
            });

    private static string Unified(HttpResponseMessage response, string name) =>
        response.Headers.GetValues("anthropic-ratelimit-unified-" + name).Single();

    [Fact]
    public async Task Team_seat_answers_the_Haiku_quota_probe_and_keeps_api_key_usage_separate()
    {
        using var emu = new Emulator();
        var (token, account) = await Create(emu);
        Assert.StartsWith("sk-ant-oat01-emu-", token);
        var id = Guid.Parse((string)account["accountUuid"]!);
        Assert.True(JsonNode.DeepEquals(account, JsonSerializer.SerializeToNode(new
        {
            accountUuid = id, emailAddress = "pilot@seat.test", organizationUuid = AnthropicCatalogDefaults.OrganizationId,
            organizationName = "Emulator", organizationType = "claude_team", seatTier = "standard", billingType = "stripe_subscription",
            displayName = "Test Pilot", fullName = "Test Pilot", profileFetchedAt = Emulator.Start.ToUnixTimeMilliseconds(), organizationRole = "user",
        })));
        var (response, json) = await emu.SendJson(Request(token));
        response.EnsureSuccessStatusCode();
        Assert.Equal(1, (long)json["usage"]!["output_tokens"]!);
        Assert.Equal((string?)account["organizationUuid"], response.Headers.GetValues("anthropic-organization-id").Single());
        Assert.Equal("allowed", Unified(response, "status"));
        Assert.Equal("five_hour", Unified(response, "representative-claim"));
        foreach (var window in new[] { "5h", "7d" })
        {
            Assert.Equal("allowed", Unified(response, window + "-status"));
            Assert.Equal("0.00", Unified(response, window + "-utilization"));
            Assert.True(long.Parse(Unified(response, window + "-reset")) > Emulator.Start.ToUnixTimeSeconds());
        }
        foreach (var header in new[] { "fallback-percentage", "overage-status", "overage-disabled-reason" })
            Assert.NotEmpty(Unified(response, header));
        Assert.Empty(emu.State.Ledger);
        var (keyResponse, _) = await emu.Send(emu.Messages(Emulator.Message("hi"), headers: new Dictionary<string, string> { ["anthropic-beta"] = Beta }));
        keyResponse.EnsureSuccessStatusCode();
        Assert.True(keyResponse.Headers.Contains("anthropic-ratelimit-requests-limit"));
        Assert.False(keyResponse.Headers.Contains("anthropic-ratelimit-unified-status"));
        Assert.Single(emu.State.Ledger);
        var call = Assert.Single(emu.State.SeatCalls);
        Assert.Equal(id, call.AccountUuid);
        Assert.Equal(0.4m, call.WeightedTokens); // Five input tokens and one output at Haiku's weight.
    }

    [Fact]
    public async Task Only_a_current_bearer_with_the_oauth_beta_authenticates()
    {
        using var emu = new Emulator();
        var (token, account) = await Create(emu);
        var path = $"/_emulator/seats/{account["accountUuid"]}/token";
        foreach (var request in new[] { Request(AnthropicState.NewId("sk-ant-oat01-emu-")), Request(token, beta: "oauth-2025-04-200"),
            emu.Messages(Emulator.Message("hi"), key: token), Emulator.Request(HttpMethod.Get, "/v1/models", headers:
                new Dictionary<string, string> { ["Authorization"] = "Bearer " + token, ["anthropic-beta"] = Beta }) })
        {
            var (response, error) = await emu.SendJson(request);
            Emulator.AssertError(response, error, 401, "authentication_error");
        }
        var (deleted, _) = await emu.Send(Emulator.Request(HttpMethod.Delete, path));
        Assert.Equal(204, (int)deleted.StatusCode);
        var (refused, json) = await emu.SendJson(Request(token));
        Emulator.AssertError(refused, json, 401, "authentication_error");
        Assert.Empty(emu.State.SeatCalls);
    }

    [Fact]
    public async Task Token_owns_the_stream_even_when_metadata_claims_another_account()
    {
        using var emu = new Emulator(new AnthropicBehaviour(CreditBalanceCents: 0));
        var (token, account) = await Create(emu);
        var claimed = new { device_id = "device", account_uuid = Guid.NewGuid(), session_id = "body-session", cc_entrypoint = "sdk-cli" };
        var body = new
        {
            model = "claude-opus-5", max_tokens = 20, stream = true, messages = new[] { new { role = "user", content = "hi" } },
            metadata = new { user_id = JsonSerializer.Serialize(claimed) },
        };
        var (response, stream) = await emu.Send(Request(token, body));
        response.EnsureSuccessStatusCode();
        Assert.Equal("allowed", Unified(response, "status"));
        var events = Emulator.Sse(stream);
        Assert.Equal("message_start", events.First().Event);
        Assert.Equal("message_stop", events.Last().Event);
        var usage = JsonNode.Parse(events.Single(e => e.Event == "message_delta").Data)!["usage"]!;
        var (_, log) = await emu.Send(Emulator.Request(HttpMethod.Get, "/_emulator/seat-calls"));
        var call = Assert.Single(JsonNode.Parse(log)!.AsArray())!;
        Assert.Equal((string?)account["accountUuid"], (string?)call["accountUuid"]);
        Assert.True((bool)call["accountMismatch"]!);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(claimed), call["metadata"]));
        Assert.Equal("header-session", (string?)call["claudeCodeSessionId"]);
        Assert.Equal(response.Headers.GetValues("request-id").Single(), (string?)call["requestId"]);
        Assert.Equal(Emulator.Start, call["at"]!.GetValue<DateTimeOffset>());
        Assert.Equal(body.model, (string?)call["model"]);
        Assert.Equal((long)usage["output_tokens"]!, (long)call["outputTokens"]!);
        Assert.Equal((long)usage["input_tokens"]!, (long)call["inputTokens"]!);
        Assert.Equal(0, (long)call["cacheReadInputTokens"]!);
        Assert.Equal(0, (long)call["cacheCreationInputTokens"]!);
        Assert.Equal(19m, (decimal)call["weightedTokens"]!);
        Assert.Empty(emu.State.Ledger);
    }

    [Fact]
    public async Task Rolling_limits_warn_reject_and_expire_per_account_and_tier()
    {
        using var emu = new Emulator(seatPlan: new(Standard5h: 10, Standard7d: 12, Premium5h: 100, Premium7d: 120,
            ModelWeights: new Dictionary<string, decimal> { ["haiku"] = 1 }));
        var (token, _) = await Create(emu);
        var (premium, _) = await Create(emu, "premium@seat.test", "premium");
        foreach (var expected in new[] { "0.20", "0.40", "0.60", "0.80" })
        {
            var (response, _) = await emu.Send(Request(token));
            response.EnsureSuccessStatusCode();
            Assert.Equal(expected, Unified(response, "5h-utilization"));
            Assert.Equal(expected == "0.80" ? "allowed_warning" : "allowed", Unified(response, "status"));
        }
        var (refused, json) = await emu.SendJson(Request(token));
        Emulator.AssertError(refused, json, 429, "rate_limit_error");
        Assert.Equal("rejected", Unified(refused, "status"));
        Assert.Equal("1.00", Unified(refused, "5h-utilization"));
        Assert.Equal("rejected", Unified(refused, "5h-status"));
        Assert.Equal("allowed_warning", Unified(refused, "7d-status"));
        Assert.Equal(Emulator.Start.AddHours(5).ToUnixTimeSeconds(), long.Parse(Unified(refused, "5h-reset")));
        Assert.Equal(0m, emu.State.SeatCalls.Last().WeightedTokens);
        var (other, _) = await emu.Send(Request(premium));
        Assert.Equal("0.02", Unified(other, "5h-utilization"));

        emu.Time.Advance(TimeSpan.FromHours(5));
        var (weekly, _) = await emu.Send(Request(token));
        weekly.EnsureSuccessStatusCode();
        Assert.Equal("seven_day", Unified(weekly, "representative-claim"));
        Assert.Equal("0.20", Unified(weekly, "5h-utilization"));
        Assert.Equal("0.83", Unified(weekly, "7d-utilization"));
        var (full, error) = await emu.SendJson(Request(token));
        Emulator.AssertError(full, error, 429, "rate_limit_error");
        Assert.Equal("rejected", Unified(full, "7d-status"));
        emu.Time.Advance(TimeSpan.FromDays(7));
        var (reset, _) = await emu.Send(Request(token));
        Assert.Equal("0.17", Unified(reset, "7d-utilization"));
    }

    [Fact]
    public async Task Count_tokens_and_injected_faults_are_recorded_without_spending_quota()
    {
        using var emu = new Emulator();
        var (token, _) = await Create(emu);
        var (response, json) = await emu.SendJson(Request(token, new
        {
            model = "claude-sonnet-5", messages = new[] { new { role = "user", content = "test" } },
            metadata = new { user_id = "not-json" },
        }, count: true));
        response.EnsureSuccessStatusCode();
        Assert.Equal("allowed", Unified(response, "status"));
        var count = Assert.Single(emu.State.SeatCalls);
        Assert.True(count.CountTokens);
        Assert.Equal((long)json["input_tokens"]!, count.InputTokens);
        Assert.Null(count.Metadata);
        emu.State.AddFault(new AnthropicFault(429, RetryAfterSeconds: 2));
        var (fault, error) = await emu.SendJson(Request(token));
        Emulator.AssertError(fault, error, 429, "rate_limit_error");
        Assert.Equal("rejected", Unified(fault, "status"));
        Assert.Equal("2", fault.Headers.GetValues("retry-after").Single());
        Assert.Equal(429, emu.State.SeatCalls.Last().Status);
        Assert.All(emu.State.SeatCalls, c => Assert.Equal(0m, c.WeightedTokens));
    }

    [Fact]
    public async Task Seeded_enterprise_seats_keep_usage_and_revocation_across_restarts()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        var plan = new AnthropicSeatPlan("enterprise", "Test Fleet", [new("pilot@seat.test", "Test Pilot", "premium")]);
        try
        {
            string token;
            Guid id;
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
            {
                id = Assert.Single(emu.State.Seats).AccountUuid;
                var (_, credentials) = await emu.SendJson(Emulator.Request(HttpMethod.Post, $"/_emulator/seats/{id}/token"));
                Assert.Equal("claude_enterprise", (string?)credentials["oauthAccount"]!["organizationType"]);
                Assert.Equal("Test Fleet", (string?)credentials["oauthAccount"]!["organizationName"]);
                token = (string)credentials["accessToken"]!;
                (await emu.Send(Request(token))).Response.EnsureSuccessStatusCode();
            }
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
            {
                Assert.Equal(id, Assert.Single(emu.State.Seats).AccountUuid);
                Assert.Equal(id, Assert.Single(emu.State.SeatCalls).AccountUuid);
                Assert.NotNull(emu.State.FindSeat(token));
                Assert.True(emu.State.RevokeToken(id));
            }
            using (var emu = new Emulator(dataDir: dir, seatPlan: plan))
                Assert.Null(emu.State.FindSeat(token));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
    }
}
