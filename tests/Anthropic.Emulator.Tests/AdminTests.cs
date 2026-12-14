using System.Globalization;
using Aspire.Hosting.AnthropicOrganization;

namespace Anthropic.Emulator.Tests;

/// <summary>The Admin API: keys, rate limits and the usage and cost reports.</summary>
public sealed class AdminTests
{
    [Fact]
    public async Task Api_keys_are_listed_with_partial_key_hints_and_after_id_paging()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Get, "/api_keys?limit=2"));
        Assert.Equal(200, (int)response.StatusCode);
        var page = json["data"]!.AsArray();
        Assert.Equal(2, page.Count);
        Assert.True((bool)json["has_more"]!);
        Assert.Equal("api_key", (string?)page[0]!["type"]);
        Assert.StartsWith("apikey_01", (string?)page[0]!["id"]);
        Assert.Equal(emu.Key[..14] + "..." + emu.Key[^4..], (string?)page[0]!["partial_key_hint"]);
        Assert.DoesNotContain(emu.Key, json.ToJsonString());

        var (_, rest) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/api_keys?limit=100&after_id={json["last_id"]}"));
        Assert.Equal(2, rest["data"]!.AsArray().Count);
        Assert.False((bool)rest["has_more"]!);
        var (_, inactive) = await emu.SendJson(emu.Admin(HttpMethod.Get, "/api_keys?status=inactive"));
        Assert.Equal("tangkraft-old", (string?)inactive["data"]![0]!["name"]);
        var id = (string)page[1]!["id"]!;
        var (_, one) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/api_keys/{id}"));
        Assert.Equal("tangkraft-ci", (string?)one["name"]);
    }

    [Fact]
    public async Task The_admin_api_cannot_create_keys()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Post, "/api_keys", new { name = "new", workspace_id = "x" }));
        Emulator.AssertError(response, json, 404, "not_found_error");
        Assert.Equal(4, emu.State.Keys.Count);
    }

    [Fact]
    public async Task An_archived_key_cannot_be_changed()
    {
        using var emu = new Emulator();
        var id = emu.State.Keys.Single(k => k.Name == "tangkraft-ci").Id;
        await emu.Send(emu.Admin(HttpMethod.Post, $"/api_keys/{id}", new { status = "archived" }));
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Post, $"/api_keys/{id}", new { status = "active" }));
        Emulator.AssertError(response, json, 400, "invalid_request_error", "archived");
    }

    [Fact]
    public async Task Rate_limits_list_a_group_per_model_family_and_the_batch_group()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Get, "/rate_limits"));
        Assert.Equal(200, (int)response.StatusCode);
        var data = json["data"]!.AsArray();
        var haiku = data.Single(g => g!["models"] is { } m && m.AsArray().Any(x => (string?)x == "claude-haiku-5-5"))!;
        Assert.Equal("model_group", (string?)haiku["group_type"]);
        Assert.StartsWith("rlt_", (string?)haiku["id"]);
        Assert.Contains(haiku["limits"]!.AsArray(), l => (string?)l!["type"] == "output_tokens_per_minute" && (long)l["value"]! == 2_000_000);
        Assert.Contains(data, g => (string?)g!["group_type"] == "batch");
    }

    [Fact]
    public async Task Analytics_need_the_beta_header_and_starting_at_and_refuse_bucket_width()
    {
        using var emu = new Emulator();
        var start = Uri.EscapeDataString("2026-12-01T00:00:00Z");
        var (noBeta, noBetaJson) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/analytics/usage?starting_at={start}"));
        Emulator.AssertError(noBeta, noBetaJson, 400, "invalid_request_error", Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicAdmin.AnalyticsBeta);
        var (noStart, noStartJson) = await emu.SendJson(emu.Admin(HttpMethod.Get, "/analytics/usage", headers: Emulator.Beta));
        Emulator.AssertError(noStart, noStartJson, 400, "invalid_request_error", "starting_at");
        var (bucket, bucketJson) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/analytics/usage?starting_at={start}&bucket_width=1d", headers: Emulator.Beta));
        Emulator.AssertError(bucket, bucketJson, 400, "invalid_request_error", "bucket_width");
    }

    [Fact]
    public async Task Analytics_usage_groups_by_api_key_and_user_profile()
    {
        using var emu = new Emulator();
        var profile = await emu.CreateProfile("anders.berg@tangkraft.test");
        await emu.Send(emu.Messages(Emulator.Message("one"), headers: new Dictionary<string, string> { ["anthropic-user-profile-id"] = profile }));
        await emu.Send(emu.Messages(Emulator.Message("two"), headers: new Dictionary<string, string> { ["anthropic-user-profile-id"] = profile }));
        await emu.Send(emu.Messages(Emulator.Message("three"), emu.SecondKey));
        emu.Time.Advance(TimeSpan.FromHours(1));

        var start = Uri.EscapeDataString("2026-12-01T00:00:00Z");
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Get,
            $"/analytics/usage?starting_at={start}&group_by[]=api_key_id&group_by[]=user_profile_id&group_by[]=model", headers: Emulator.Beta));
        Assert.Equal(200, (int)response.StatusCode);
        var rows = json["data"]!.AsArray();
        Assert.Equal(2, rows.Count);
        var attributed = rows.Single(r => (string?)r!["group"]!["user_profile_id"] == profile)!;
        Assert.Equal(2, (long)attributed["usage"]!["requests"]!);
        Assert.Equal(emu.State.Keys.Single(k => k.Name == "tangkraft-dev").Id, (string?)attributed["group"]!["api_key_id"]);
        Assert.Equal("claude-haiku-5-5", (string?)attributed["group"]!["model"]);
        Assert.Null(attributed["group"]!["workspace_id"]);
        Assert.True((long)attributed["usage"]!["uncached_input_tokens"]! > 0);
        Assert.NotNull(json["data_refreshed_at"]);
        Assert.False((bool)json["has_more"]!);

        var filter = Uri.EscapeDataString(profile);
        var (_, filtered) = await emu.SendJson(emu.Admin(HttpMethod.Get,
            $"/analytics/usage?starting_at={start}&user_profile_ids[]={filter}&group_by[]=user_profile_id", headers: Emulator.Beta));
        Assert.Single(filtered["data"]!.AsArray());
    }

    [Fact]
    public async Task Analytics_cost_is_in_cents_as_a_string_at_list_price()
    {
        using var emu = new Emulator();
        emu.State.Record(emu.State.Keys[0], emu.State.Model("claude-opus-5-5")!, null, uncached: 1_000_000, output: 100_000, at: Emulator.Start.AddHours(-2));
        var start = Uri.EscapeDataString("2026-12-01T00:00:00Z");
        var (_, json) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/analytics/cost?starting_at={start}&group_by[]=model", headers: Emulator.Beta));
        var cost = json["data"]![0]!["cost"]!;
        // 1M input at $4 + 0.1M output at $20 = $6.00 = 600 cents.
        Assert.Equal("600.000000", (string?)cost["amount"]);
        Assert.Equal("600.000000", (string?)cost["list_amount"]);
        Assert.Equal("USD", (string?)cost["currency"]);
        Assert.Equal(600m, decimal.Parse((string)cost["amount"]!, CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task The_reporting_lag_hides_young_usage_and_sets_data_refreshed_at()
    {
        using var emu = new Emulator(new AnthropicBehaviour(ReportingLagSeconds: 3600));
        await emu.Send(emu.Messages(Emulator.Message("hi")));
        var start = Uri.EscapeDataString("2026-12-01T00:00:00Z");
        var end = Uri.EscapeDataString("2026-12-14T00:00:00Z");
        var url = $"/analytics/usage?starting_at={start}&ending_at={end}";

        emu.Time.SetUtcNow(Emulator.Start.AddMinutes(30));
        var (_, young) = await emu.SendJson(emu.Admin(HttpMethod.Get, url, headers: Emulator.Beta));
        Assert.Empty(young["data"]!.AsArray());
        Assert.Equal("2026-12-13T11:30:00Z", (string?)young["data_refreshed_at"]);

        emu.Time.SetUtcNow(Emulator.Start.AddMinutes(61));
        var (_, old) = await emu.SendJson(emu.Admin(HttpMethod.Get, url, headers: Emulator.Beta));
        Assert.Single(old["data"]!.AsArray());
    }

    [Fact]
    public async Task Analytics_time_buckets_split_usage_by_hour()
    {
        using var emu = new Emulator();
        var key = emu.State.Keys[0];
        var model = emu.State.Model("claude-haiku-5-5")!;
        emu.State.Record(key, model, null, 10, 10, at: Emulator.Start.AddHours(-3));
        emu.State.Record(key, model, null, 10, 10, at: Emulator.Start.AddHours(-2));
        var start = Uri.EscapeDataString("2026-12-13T00:00:00Z");
        var end = Uri.EscapeDataString("2026-12-13T12:00:00Z");
        var (_, json) = await emu.SendJson(emu.Admin(HttpMethod.Get,
            $"/analytics/usage?starting_at={start}&ending_at={end}&time_bucket_width=1h&order_by=time&order=asc", headers: Emulator.Beta));
        var rows = json["data"]!.AsArray();
        Assert.Equal(["2026-12-13T09:00:00Z", "2026-12-13T10:00:00Z"], rows.Select(r => (string)r!["starting_at"]!));
        Assert.Equal("2026-12-13T10:00:00Z", (string?)rows[0]!["ending_at"]);
    }

    [Fact]
    public async Task Legacy_usage_report_returns_daily_buckets_with_empty_days()
    {
        using var emu = new Emulator();
        var key = emu.State.Keys[0];
        emu.State.Record(key, emu.State.Model("claude-haiku-5-5")!, null, 100, 20, at: Emulator.Start.AddDays(-1));
        var start = Uri.EscapeDataString("2026-12-10T00:00:00Z");
        var (response, json) = await emu.SendJson(emu.Admin(HttpMethod.Get,
            $"/usage_report/messages?starting_at={start}&limit=4&group_by[]=api_key_id"));
        Assert.Equal(200, (int)response.StatusCode);
        var buckets = json["data"]!.AsArray();
        Assert.Equal(4, buckets.Count);
        Assert.Empty(buckets[0]!["results"]!.AsArray());
        var day = buckets[2]!["results"]!.AsArray().Single()!;
        Assert.Equal(100, (long)day["uncached_input_tokens"]!);
        Assert.Equal(key.Id, (string?)day["api_key_id"]);
        Assert.False((bool)json["has_more"]!);
        Assert.Null(json["next_page"]);
    }

    [Fact]
    public async Task Legacy_cost_report_gives_cents_as_strings()
    {
        using var emu = new Emulator();
        emu.State.Record(emu.State.Keys[0], emu.State.Model("claude-sonnet-5-5")!, null, 1_000_000, 0, at: Emulator.Start.AddDays(-1));
        var start = Uri.EscapeDataString("2026-12-12T00:00:00Z");
        var (_, json) = await emu.SendJson(emu.Admin(HttpMethod.Get, $"/cost_report?starting_at={start}&limit=1"));
        var result = json["data"]![0]!["results"]!.AsArray().Single()!;
        Assert.Equal("200.000000", (string?)result["amount"]);
        Assert.Equal("USD", (string?)result["currency"]);
    }

    [Fact]
    public async Task State_survives_a_restart_in_the_data_directory()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        try
        {
            var keys = new[] { new AnthropicKeySeed("tangkraft-dev", Aspire.Hosting.AnthropicOrganization.Emulator.AnthropicState.NewKey()) };
            string id;
            using (var emu = new Emulator(dataDir: dir, keys: keys))
            {
                id = emu.State.Keys.Single().Id;
                await emu.Send(emu.Messages(Emulator.Message("hi"), keys[0].Secret));
            }
            using (var emu = new Emulator(dataDir: dir, keys: keys))
            {
                Assert.Equal(id, emu.State.Keys.Single().Id);
                Assert.Single(emu.State.Ledger);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
