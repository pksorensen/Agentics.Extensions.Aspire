using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.VercelAIGateway;
using Aspire.Hosting.VercelAIGateway.Emulator;
using static VercelAIGateway.Emulator.Tests.Emulator;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>The gateway's awkward parts, each as measured (vercel-findings.md, vercel-live-measurements.md) or, where a
/// free-tier account could not show it, as documented: steering, credit, the free tier's limits, attribution.</summary>
public sealed class GatewayBehaviourTests
{
    private static string Served(JsonObject json) => json["model"]!.GetValue<string>();

    // ---- steering ----

    [Fact]
    public async Task The_ai_model_id_header_wins_over_the_body_model_and_the_answer_names_the_steered_model()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat(model: "openai/gpt-5-mini"),
            headers: new Dictionary<string, string> { ["ai-model-id"] = "openai/gpt-5-nano" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("openai/gpt-5-nano", Served(json));
        Assert.Equal("openai/gpt-5-nano", json["choices"]![0]!["message"]!["provider_metadata"]!["gateway"]!["routing"]!["originalModelId"]!.GetValue<string>());
        var seen = Assert.Single(e.State.Requests);
        Assert.Equal(("openai/gpt-5-mini", "openai/gpt-5-nano", "openai/gpt-5-nano"), (seen.BodyModel, seen.ModelHeader, seen.ServedModel));
    }

    [Fact]
    public async Task The_top_level_models_list_answers_when_the_primary_does_not_exist()
    {
        await using var e = await StartAsync();
        var body = Chat(model: "tangkraft/does-not-exist");
        body["models"] = new JsonArray("mistral/mistral-small");
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("mistral/mistral-small", Served(json));
        Assert.Equal("mistral", json["choices"]![0]!["message"]!["provider_metadata"]!["gateway"]!["routing"]!["resolvedProvider"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_providerOptions_gateway_models_list_answers_when_the_primary_is_refused()
    {
        await using var e = await StartAsync();
        var body = Chat(model: "anthropic/claude-haiku-5.5");
        body["providerOptions"] = new JsonObject { ["gateway"] = new JsonObject { ["models"] = new JsonArray("google/gemini-2.5-flash") } };
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("google/gemini-2.5-flash", Served(json));
        Assert.Equal(["google/gemini-2.5-flash"], Assert.Single(e.State.Requests).FallbackModels);
    }

    // ---- the free tier ----

    [Fact]
    public async Task A_paid_only_model_on_the_free_tier_is_403_no_providers_available_Free_tier_users()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat(model: "anthropic/claude-haiku-5.5")));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("no_providers_available", json["error"]!["type"]!.GetValue<string>());
        Assert.StartsWith("Free tier users do not have access to this model.", json["error"]!["message"]!.GetValue<string>());
        Assert.Equal("RestrictedModelsError", json["error"]!["param"]!["name"]!.GetValue<string>());
        Assert.Equal(0m, e.State.TotalUsed);
    }

    [Fact]
    public async Task The_paid_only_list_is_configurable_and_a_paid_plan_opens_every_model()
    {
        await using (var custom = await StartAsync(new VercelAIGatewayBehaviour(PaidOnlyModels: ["mistral/mistral-small"])))
        {
            Assert.Equal(HttpStatusCode.OK, (await custom.Send(Post("/v1/chat/completions", Chat(model: "anthropic/claude-haiku-5.5")))).Response.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await custom.Send(Post("/v1/chat/completions", Chat(model: "mistral/mistral-small")))).Response.StatusCode);
        }
        await using var paid = await StartAsync(new VercelAIGatewayBehaviour(FreeTier: false));
        Assert.Equal(HttpStatusCode.OK, (await paid.Send(Post("/v1/chat/completions", Chat(model: "anthropic/claude-haiku-5.5")))).Response.StatusCode);
    }

    [Fact]
    public async Task The_free_tier_allows_5_requests_a_minute_per_model_then_429_with_Retry_After_from_the_window()
    {
        await using var e = await StartAsync();
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
            e.Time.Advance(TimeSpan.FromSeconds(10));
        }
        // 50 s after the first: it leaves the window in 10 s.
        var (limited, json) = await e.SendJson(Post("/v1/chat/completions", Chat()));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal("rate_limit_exceeded", json["error"]!["type"]!.GetValue<string>());
        Assert.Equal("RateLimitExceededError", json["error"]!["param"]!["name"]!.GetValue<string>());
        Assert.Equal(TimeSpan.FromSeconds(10), limited.Headers.RetryAfter!.Delta);
        Assert.StartsWith("Rate limit exceeded for openai/gpt-5-mini on azure: limit of 5 requests per minute reached. Retry after 10s.",
            json["error"]!["message"]!.GetValue<string>());
        var routing = json["providerMetadata"]!["gateway"]!["routing"]!;
        Assert.Equal(("openai/gpt-5-mini", false, 0), (routing["originalModelId"]!.GetValue<string>(),
            routing["modelAttempts"]![0]!["success"]!.GetValue<bool>(), routing["totalProviderAttemptCount"]!.GetValue<int>()));
        Assert.StartsWith("gen_01", json["providerMetadata"]!["gateway"]!["generationId"]!.GetValue<string>());

        // Per model: another model is not limited.
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(model: "openai/gpt-5-nano")))).Response.StatusCode);
        // Per team, not per key.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await e.Send(Post("/v1/chat/completions", Chat(), bearer: SecondKey))).Response.StatusCode);

        e.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
    }

    [Fact]
    public async Task The_rate_limit_is_configurable_and_off_at_zero()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        for (var i = 0; i < 12; i++) Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
        await using var two = await StartAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 2));
        for (var i = 0; i < 2; i++) Assert.Equal(HttpStatusCode.OK, (await two.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await two.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
    }

    [Fact]
    public async Task Zero_data_retention_on_the_free_tier_is_403_permission_denied()
    {
        await using var e = await StartAsync();
        var body = Chat();
        body["providerOptions"] = new JsonObject { ["gateway"] = new JsonObject { ["zeroDataRetention"] = true } };
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("permission_denied", json["error"]!["type"]!.GetValue<string>());
        Assert.Equal("ZdrUnauthorizedError", json["error"]!["param"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_region_the_model_does_not_offer_is_400_NoInferenceEndpointProvidersError()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(FreeTier: false));
        var body = Chat(model: "openai/gpt-5-mini");
        body["providerOptions"] = new JsonObject { ["gateway"] = new JsonObject { ["inferenceRegion"] = new JsonObject { ["geoRegion"] = "eu" } } };
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", body));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("NoInferenceEndpointProvidersError", json["error"]!["param"]!["name"]!.GetValue<string>());
        body["model"] = "google/gemini-2.5-flash";
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", body))).Response.StatusCode);
    }

    // ---- credit ----

    [Fact]
    public async Task Spent_credit_is_402_insufficient_funds()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(BalanceUsd: 0.000001m));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat()));
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal("insufficient_funds", json["error"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_key_past_its_budget_is_402_quota_for_entity_exceeded_while_the_other_key_still_works()
    {
        await using var e = await StartAsync(keys: [new("tangkraft-dev", Key), new("tangkraft-ci", SecondKey, 0.000001m)]);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(), bearer: SecondKey))).Response.StatusCode);
        var (response, json) = await e.SendJson(Post("/v1/chat/completions", Chat(model: "openai/gpt-5-nano"), bearer: SecondKey));
        Assert.Equal(HttpStatusCode.PaymentRequired, response.StatusCode);
        Assert.Equal("quota_for_entity_exceeded", json["error"]!["type"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(model: "openai/gpt-5-nano")))).Response.StatusCode);
    }

    [Fact]
    public async Task Credits_answers_balance_and_total_used_as_strings_and_falls_by_each_call()
    {
        await using var e = await StartAsync();
        var (before, json) = await e.SendJson(Get("/v1/credits"));
        Assert.Equal(HttpStatusCode.OK, before.StatusCode);
        Assert.Equal(("5", "0"), (json["balance"]!.GetValue<string>(), json["total_used"]!.GetValue<string>()));
        Assert.True(json.ContainsKey("token_pass"));
        var chat = await e.SendJson(Post("/v1/chat/completions", Chat()));
        var cost = (decimal)chat.Json["usage"]!["cost"]!.GetValue<double>();
        var after = (await e.SendJson(Get("/v1/credits"))).Json;
        Assert.Equal(cost, decimal.Parse(after["total_used"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.Send(Get("/v1/credits", null))).Response.StatusCode);
    }

    // ---- attribution and the report ----

    [Fact]
    public async Task The_ai_reporting_user_header_is_recorded_per_request_and_adds_the_attribution_write_cost()
    {
        await using var e = await StartAsync();
        var (_, json) = await e.SendJson(Post("/v1/chat/completions", Chat(),
            headers: new Dictionary<string, string> { ["ai-reporting-user"] = "anders.berg@tangkraft.test", ["ai-reporting-tags"] = "kundeservice" }));
        var usage = json["usage"]!;
        Assert.Equal(0.000075, usage["surcharge_cost"]!.GetValue<double>());
        Assert.Equal(0.000075, usage["reporting_tag_write_cost"]!.GetValue<double>());
        Assert.True(usage["cost"]!.GetValue<double>() > usage["market_cost"]!.GetValue<double>());
        var seen = Assert.Single(e.State.Requests);
        Assert.Equal(("anders.berg@tangkraft.test", "kundeservice"), (seen.ReportingUser, seen.ReportingTags));
        Assert.False(seen.Headers.ContainsKey("authorization"));
    }

    [Fact]
    public async Task The_spend_report_needs_a_paid_plan_by_default()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Get("/v1/report?start_date=2026-12-01&end_date=2026-12-13&group_by=user"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("forbidden", json["error"]!["type"]!.GetValue<string>());
        Assert.Equal("Spend report access requires a paid plan. Please upgrade your plan to use this feature.", json["error"]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_spend_report_when_enabled_answers_spend_per_reporting_user()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(SpendReport: true));
        foreach (var user in new[] { "anders.berg@tangkraft.test", "anders.berg@tangkraft.test", "mikkel.lund@tangkraft.test" })
            await e.Send(Post("/v1/chat/completions", Chat(model: user.StartsWith('a') ? "openai/gpt-5-mini" : "openai/gpt-5-nano"),
                headers: new Dictionary<string, string> { ["ai-reporting-user"] = user }));
        var (response, json) = await e.SendJson(Get("/v1/report?start_date=2026-12-01&end_date=2026-12-13&group_by=user"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rows = json["results"]!.AsArray();
        Assert.Equal(2, rows.Count);
        var anders = rows.Single(r => r!["user"]!.GetValue<string>() == "anders.berg@tangkraft.test")!;
        Assert.Equal(2, anders["request_count"]!.GetValue<int>());
        Assert.True(anders["total_cost"]!.GetValue<double>() > 0);
    }

    [Fact]
    public async Task A_generation_is_not_found_right_after_the_call_and_found_once_recorded()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(GenerationLookupDelayMs: 3000));
        var id = (await e.SendJson(Post("/v1/chat/completions", Chat()))).Json["id"]!.GetValue<string>();
        var (early, error) = await e.SendJson(Get($"/v1/generation?id={id}"));
        Assert.Equal(HttpStatusCode.NotFound, early.StatusCode);
        Assert.Equal("Usage event not found", error["error"]!["message"]!.GetValue<string>());
        e.Time.Advance(TimeSpan.FromSeconds(3));
        var (late, json) = await e.SendJson(Get($"/v1/generation?id={id}"));
        Assert.Equal(HttpStatusCode.OK, late.StatusCode);
        var data = json["data"]!;
        Assert.Equal((id, "openai/gpt-5-mini", "azure", false), (data["id"]!.GetValue<string>(), data["model"]!.GetValue<string>(),
            data["provider_name"]!.GetValue<string>(), data["is_byok"]!.GetValue<bool>()));
        Assert.True(data["total_cost"]!.GetValue<double>() > 0);
    }

    // ---- the emulator's own controls ----

    [Fact]
    public async Task An_injected_fault_answers_the_next_matching_request_once()
    {
        await using var e = await StartAsync();
        e.State.AddFault(new VercelAIGatewayFault(503, Model: "openai/gpt-5-mini", RetryAfterSeconds: 4));
        var (failed, _) = await e.Send(Post("/v1/chat/completions", Chat()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(4), failed.Headers.RetryAfter!.Delta);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
    }

    [Fact]
    public async Task The_control_plane_tops_up_credit_switches_plan_and_revokes_a_key()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(BalanceUsd: 0m));
        Assert.Equal(HttpStatusCode.PaymentRequired, (await e.Send(Post("/v1/chat/completions", Chat()))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/_emulator/account", new { balance = 10, freeTier = false }, bearer: null))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(model: "anthropic/claude-haiku-5.5")))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/_emulator/keys/tangkraft-ci", new { revoked = true }, bearer: null))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.Send(Post("/v1/chat/completions", Chat(), bearer: SecondKey))).Response.StatusCode);
        var keys = JsonNode.Parse(await e.Client.GetStringAsync("/_emulator/keys", TestContext.Current.CancellationToken))!.AsArray();
        Assert.DoesNotContain(Key, keys.ToJsonString());
        Assert.Equal(Key[..12], keys[0]!["prefix"]!.GetValue<string>());
    }

    [Fact]
    public async Task Spend_persists_across_restarts_in_the_data_directory()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "vercel-data-" + Guid.NewGuid().ToString("N"));
        try
        {
            decimal used;
            await using (var first = await StartAsync(dataDir: dir))
            {
                await first.Send(Post("/v1/chat/completions", Chat()));
                used = first.State.TotalUsed;
                Assert.True(used > 0);
            }
            await using var second = await StartAsync(dataDir: dir);
            Assert.Equal(used, second.State.TotalUsed);
            Assert.Equal(5m - used, second.State.Balance);
            Assert.Equal(used, second.State.Keys.Single(k => k.Name == "tangkraft-dev").SpentUsd);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
