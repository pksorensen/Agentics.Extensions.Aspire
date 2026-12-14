using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.VercelAIGateway;
using static VercelAIGateway.Emulator.Tests.Emulator;

namespace VercelAIGateway.Emulator.Tests;

/// <summary>The emulated account API (<c>/v2/teams</c>, <c>/v1/api-keys</c>) against the shapes measured on 2026-12-14.</summary>
public sealed class AccountApiTests
{
    private const string Team = "team_emulated0tangkraft0000";

    /// <summary>An account API call in the token's team (<c>?teamId=</c> added unless the path has one).</summary>
    private static HttpRequestMessage Account(HttpMethod method, string path, object? body = null, string? token = AccountToken)
    {
        if (path.StartsWith("/v1/", StringComparison.Ordinal) && !path.Contains("teamId=", StringComparison.Ordinal)) path += "?teamId=" + Team;
        var request = body is null ? Get(path, token) : Post(path, body, token);
        request.Method = method;
        return request;
    }

    private static async Task<(string Id, string Key)> MintAsync(Emulator e, string name, decimal? limit = 1m)
    {
        var body = new JsonObject { ["purpose"] = "ai-gateway", ["name"] = name };
        if (limit is not null) body["aiGatewayQuota"] = new JsonObject { ["limitAmount"] = limit, ["refreshPeriod"] = "none" };
        var (response, json) = await e.SendJson(Account(HttpMethod.Post, "/v1/api-keys", body));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (json["apiKey"]!["id"]!.GetValue<string>(), json["apiKeyString"]!.GetValue<string>());
    }

    [Fact]
    public async Task Only_the_account_token_and_its_own_team_reach_the_account_api()
    {
        await using var e = await StartAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Account(HttpMethod.Get, "/v1/api-keys", token: null))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Account(HttpMethod.Get, "/v1/api-keys", token: "emu_acct_wrong"))).Response.StatusCode);
        // An AI Gateway key is not an account token.
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Account(HttpMethod.Get, "/v1/api-keys", token: Key))).Response.StatusCode);

        var (teams, json) = await e.SendJson(Account(HttpMethod.Get, "/v2/teams"));
        Assert.Equal(HttpStatusCode.OK, teams.StatusCode);
        var team = json["teams"]!.AsArray().Single()!["id"]!.GetValue<string>();
        Assert.Equal(Team, team);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Account(HttpMethod.Get, $"/v1/api-keys?teamId={team}"))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Account(HttpMethod.Get, "/v1/api-keys?teamId=team_someone_else"))).Response.StatusCode);
        // Measured: a team-scoped token without teamId is 401 missing_team_param.
        var (missing, missingJson) = await e.SendJson(Get("/v1/api-keys", AccountToken));
        Assert.Equal((HttpStatusCode.Unauthorized, "missing_team_param"), (missing.StatusCode, missingJson["error"]!["code"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Without_an_account_token_seeded_the_account_api_refuses_everyone()
    {
        await using var e = await StartAsync(accountToken: null);
        Assert.Equal(HttpStatusCode.Forbidden, (await e.Send(Account(HttpMethod.Get, "/v1/api-keys"))).Response.StatusCode);
    }

    [Fact]
    public async Task The_list_has_the_measured_shape_and_seeded_keys_keep_their_id()
    {
        await using var e = await StartAsync();
        var (_, json) = await e.SendJson(Account(HttpMethod.Get, "/v1/api-keys"));
        Assert.Equal("ok", json["quotaEnrichment"]!.GetValue<string>());
        var keys = json["apiKeys"]!.AsArray().Select(k => k!.AsObject()).ToList();
        Assert.Equal(["tangkraft-dev", "tangkraft-ci"], keys.Select(k => k["name"]!.GetValue<string>()));
        foreach (var k in keys)
        {
            foreach (var member in new[] { "id", "name", "partialKey", "purpose", "teamId", "projectId", "expiresAt", "activeAt", "createdAt", "metadata" })
                Assert.True(k.ContainsKey(member), member);
            Assert.Equal(6, k["partialKey"]!.GetValue<string>().Length);
            Assert.Equal("ai-gateway", k["purpose"]!.GetValue<string>());
            Assert.Equal(k["createdAt"]!.GetValue<long>(), k["activeAt"]!.GetValue<long>());
        }
        Assert.False(keys[0].ContainsKey("quota"));   // no budget, no quota
        var quota = keys[1]["quota"]!.AsObject();
        Assert.Equal(0.01m, quota["limitAmount"]!.GetValue<decimal>());
        Assert.Equal("api_key_id_" + keys[1]["id"]!.GetValue<string>(), quota["quotaEntityId"]!.GetValue<string>());
        Assert.Equal("none", quota["refreshPeriod"]!.GetValue<string>());
        Assert.True(quota["active"]!.GetValue<bool>());
        Assert.DoesNotContain(keys, k => k.ToJsonString().Contains("vck_", StringComparison.Ordinal));

        await using var again = await StartAsync();
        var (_, second) = await again.SendJson(Account(HttpMethod.Get, "/v1/api-keys"));
        Assert.Equal(keys.Select(k => k["id"]!.GetValue<string>()), second["apiKeys"]!.AsArray().Select(k => k!["id"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("""{"name":"x"}""")]
    [InlineData("""{"purpose":"ai-gateway","aiGatewayQuota":"1"}""")]
    [InlineData("""{"purpose":"ai-gateway","aiGatewayQuota":{"limitAmount":0.5}}""")]
    [InlineData("""{"purpose":"ai-gateway","aiGatewayQuota":{"limitAmount":"5"}}""")]
    [InlineData("""{"purpose":"ai-gateway","aiGatewayQuota":{"limitAmount":5,"refreshPeriod":"yearly"}}""")]
    public async Task A_mint_the_account_api_would_refuse_is_400(string body)
    {
        await using var e = await StartAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await e.Send(Account(HttpMethod.Post, "/v1/api-keys", body))).Response.StatusCode);
        Assert.Equal(2, e.State.ListedKeys.Count);
    }

    [Fact]
    public async Task A_minted_key_works_after_the_activation_delay_and_is_shown_once()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(KeyActivationDelayMs: 1300, RequestsPerMinutePerModel: 0));
        var (id, key) = await MintAsync(e, "aipp-test-a");
        Assert.StartsWith("vck_", key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);
        e.Time.Advance(TimeSpan.FromMilliseconds(1300));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);

        var (_, list) = await e.SendJson(Account(HttpMethod.Get, "/v1/api-keys"));
        var listed = list["apiKeys"]!.AsArray().Single(k => k!["id"]!.GetValue<string>() == id)!;
        Assert.Equal("aipp-test-a", listed["name"]!.GetValue<string>());
        Assert.Equal(key[4..10], listed["partialKey"]!.GetValue<string>());
        Assert.DoesNotContain(key, list.ToJsonString());
        Assert.True(listed["quota"]!["currentSpend"]!.GetValue<decimal>() > 0);
    }

    [Fact]
    public async Task A_spent_budget_is_the_measured_402_and_a_raised_or_inactive_budget_reopens_it()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0));
        var (id, key) = await MintAsync(e, "aipp-test-cap");
        e.State.ListedKeys.Single(k => k.Id == id).SpentUsd = 1.065m;

        foreach (var (path, body) in new (string, object)[]
        {
            ("/v1/chat/completions", Chat()),
            ("/v1/chat/completions", Chat(stream: true)),
            ("/v1/messages", new { model = "openai/gpt-5-mini", max_tokens = 16, messages = new[] { new { role = "user", content = "Hej" } } }),
        })
        {
            var (response, json) = await e.SendJson(Post(path, body, key));
            Assert.Equal((HttpStatusCode)402, response.StatusCode);
            Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
            var error = json["error"]!.AsObject();
            Assert.Equal(["message", "type"], error.Select(p => p.Key).Order());   // no code, no param (measured)
            Assert.Equal("quota_for_entity_exceeded", error["type"]!.GetValue<string>());
            Assert.StartsWith("API key budget exceeded. Current spend: $1.07, limit: $1.00. To keep sending requests,", error["message"]!.GetValue<string>());
            Assert.Null(response.Headers.RetryAfter);
        }

        var (raised, quota) = await e.SendJson(Account(HttpMethod.Patch, $"/v1/api-keys/{id}/quota", new { limitAmount = 2 }));
        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        Assert.Equal(2m, quota["limitAmount"]!.GetValue<decimal>());
        Assert.Equal(1.065m, quota["currentSpend"]!.GetValue<decimal>());   // spend kept across a PATCH
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await e.Send(Account(HttpMethod.Patch, $"/v1/api-keys/{id}/quota", new { limitAmount = 1 }))).Response.StatusCode);
        Assert.Equal((HttpStatusCode)402, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);
        // active:false switches the budget off, not the key (measured).
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Account(HttpMethod.Patch, $"/v1/api-keys/{id}/quota", new { active = false }))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await e.Send(Account(HttpMethod.Patch, $"/v1/api-keys/{id}/quota", new { limitAmount = 0.5 }))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await e.Send(Account(HttpMethod.Patch, $"/v1/api-keys/{id}", new { aiGatewayQuota = new { limitAmount = 5 } }))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Account(HttpMethod.Patch, $"/v1/api-keys/{id}", new { name = "aipp-test-renamed" }))).Response.StatusCode);
        Assert.Equal("aipp-test-renamed", e.State.ListedKeys.Single(k => k.Id == id).Name);
    }

    [Fact]
    public async Task A_deleted_key_leaves_the_list_at_once_and_keeps_working_for_the_revocation_delay()
    {
        await using var e = await StartAsync(new VercelAIGatewayBehaviour(KeyRevocationDelayMs: 70_000, RequestsPerMinutePerModel: 0));
        var (id, key) = await MintAsync(e, "aipp-test-gone", limit: null);
        Assert.Equal(HttpStatusCode.NoContent, (await e.Send(Account(HttpMethod.Delete, $"/v1/api-keys/{id}"))).Response.StatusCode);
        var (_, list) = await e.SendJson(Account(HttpMethod.Get, "/v1/api-keys"));
        Assert.DoesNotContain(list["apiKeys"]!.AsArray(), k => k!["id"]!.GetValue<string>() == id);
        Assert.Equal(HttpStatusCode.NotFound, (await e.Send(Account(HttpMethod.Delete, $"/v1/api-keys/{id}"))).Response.StatusCode);

        e.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(HttpStatusCode.OK, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);
        e.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.Send(Post("/v1/chat/completions", Chat(), key))).Response.StatusCode);
    }

    [Fact]
    public async Task Minted_keys_outlive_a_restart_and_deleted_ones_do_not()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "vercel-account-data", Guid.NewGuid().ToString("n"));
        string kept, keptKey, gone;
        await using (var e = await StartAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0), dir))
        {
            (kept, keptKey) = await MintAsync(e, "aipp-test-kept", 3m);
            (gone, _) = await MintAsync(e, "aipp-test-gone");
            Assert.Equal(HttpStatusCode.NoContent, (await e.Send(Account(HttpMethod.Delete, $"/v1/api-keys/{gone}"))).Response.StatusCode);
        }
        await using var after = await StartAsync(new VercelAIGatewayBehaviour(RequestsPerMinutePerModel: 0), dir);
        var ids = after.State.ListedKeys.Select(k => k.Id).ToList();
        Assert.Contains(kept, ids);
        Assert.DoesNotContain(gone, ids);
        Assert.Equal(3m, after.State.ListedKeys.Single(k => k.Id == kept).BudgetUsd);
        Assert.Equal(HttpStatusCode.OK, (await after.Send(Post("/v1/chat/completions", Chat(), keptKey))).Response.StatusCode);
    }
}
