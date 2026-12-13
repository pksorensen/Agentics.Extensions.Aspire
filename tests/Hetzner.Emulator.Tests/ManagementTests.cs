using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.Hetzner;
using Aspire.Hosting.Hetzner.Emulator;
using static Hetzner.Emulator.Tests.Emulator;

namespace Hetzner.Emulator.Tests;

public sealed class ManagementTests
{
    private static object NewToken(string name, string? cap = null, object? labels = null) =>
        new Dictionary<string, object?>
        {
            ["name"] = name,
            ["inference_token_type"] = "usgb",
            ["cost_cap"] = cap is null ? null : new { net = cap },
            ["labels"] = labels,
        }.Where(kv => kv.Value is not null).ToDictionary();

    [Fact]
    public async Task Wrong_api_token_is_401_without_details()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens", token: "nope"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("{\"code\":\"unauthorized\",\"message\":\"the token you have provided is invalid\"}", json["error"]!.ToJsonString());
        // An inference key is not an API token.
        Assert.Equal(HttpStatusCode.Unauthorized, (await emu.Send(Management(HttpMethod.Get, "/v1/inference_tokens", token: Key))).Response.StatusCode);
    }

    [Fact]
    public async Task Token_lifecycle_create_use_update_delete()
    {
        using var emu = new Emulator();
        var (created, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens",
            NewToken("tangkraft-agent", "25.00", new { env = "dev", team = "vinger" })));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = (string)json["key"]!;
        Assert.Matches("^hit_[A-Za-z0-9]{48}$", key);
        var token = json["inference_token"]!;
        Assert.Equal(key[..12], (string?)token["key_prefix"]);
        Assert.Equal("25.00", (string?)token["cost_cap"]!["net"]);
        Assert.Equal("usgb", (string?)token["inference_token_type"]!["name"]);
        Assert.Equal("usage_based", (string?)token["inference_token_type"]!["kind"]);
        Assert.Equal("0.0000", (string?)token["usage"]!["net"]);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\dZ$", (string)token["created"]!);
        var id = (long)token["id"]!;

        // The key works at once (no propagation delay configured) and is never shown again.
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: key))).Response.StatusCode);
        var (_, single) = await emu.SendJson(Management(HttpMethod.Get, $"/v1/inference_tokens/{id}"));
        Assert.False(single.ContainsKey("key"));
        Assert.Equal("tangkraft-agent", (string?)single["inference_token"]!["name"]);

        var (updated, u) = await emu.SendJson(Management(HttpMethod.Put, $"/v1/inference_tokens/{id}", new { name = "tangkraft-agent-2", cost_cap = new { net = "30.00" } }));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("tangkraft-agent-2", (string?)u["inference_token"]!["name"]);
        Assert.Equal("30.00", (string?)u["inference_token"]!["cost_cap"]!["net"]);
        Assert.Equal("dev", (string?)u["inference_token"]!["labels"]!["env"]);

        var (deleted, _) = await emu.Send(Management(HttpMethod.Delete, $"/v1/inference_tokens/{id}"));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: key))).Response.StatusCode);

        var (gone, g) = await emu.SendJson(Management(HttpMethod.Get, $"/v1/inference_tokens/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("{\"code\":\"not_found\",\"message\":\"no such inference token\",\"details\":null}", g["error"]!.ToJsonString());
    }

    [Fact]
    public async Task New_key_waits_for_the_propagation_delay()
    {
        using var emu = new Emulator(new HetznerBehaviour(PropagationDelayMs: 5000));
        var (_, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-new")));
        var key = (string)json["key"]!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: key))).Response.StatusCode);
        // Seeded keys never wait.
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej")))).Response.StatusCode);
        emu.Time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: key))).Response.StatusCode);
    }

    [Fact]
    public async Task Name_is_unique_and_validated()
    {
        using var emu = new Emulator();
        var (dup, d) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-dev")));
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Equal("uniqueness_error", (string?)d["error"]!["code"]);
        Assert.Equal("name", (string?)d["error"]!["details"]!["fields"]![0]!["name"]);

        foreach (var bad in new[] { "Store-Bogstaver", "12345", "hetzner.cloud-x", "mellem rum", "" })
        {
            var (response, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken(bad)));
            Assert.Equal((HttpStatusCode)HetznerManagement.InvalidInputStatus, response.StatusCode);
            Assert.Equal("invalid_input", (string?)json["error"]!["code"]);
            Assert.Equal("invalid input in field 'name'", (string?)json["error"]!["message"]);
        }
    }

    [Theory]
    [InlineData("0.99")]
    [InlineData("20000.01")]
    [InlineData("10")]
    [InlineData("10.5")]
    [InlineData("abc")]
    public async Task Cost_cap_outside_1_to_20000_is_invalid_input(string cap)
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-cap", cap)));
        Assert.Equal((HttpStatusCode)HetznerManagement.InvalidInputStatus, response.StatusCode);
        Assert.Equal("invalid_input", (string?)json["error"]!["code"]);
        Assert.Equal("cost_cap", (string?)json["error"]!["details"]!["fields"]![0]!["name"]);
        Assert.Equal("invalid input in field 'cost_cap'", (string?)json["error"]!["message"]);
    }

    [Fact]
    public async Task Cost_cap_out_of_range_has_the_measured_body()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-cap", "0.00")));
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("{\"error\":{\"code\":\"invalid_input\",\"message\":\"invalid input in field 'cost_cap'\",\"details\":{\"fields\":[{\"name\":\"cost_cap\",\"messages\":[\"must be between 1.00 and 20000.00\"]}]}}}", body);
    }

    [Theory]
    [InlineData("1.00")]
    [InlineData("20000.00")]
    public async Task Cost_cap_bounds_are_inclusive(string cap)
    {
        using var emu = new Emulator();
        Assert.Equal(HttpStatusCode.Created, (await emu.Send(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-cap", cap)))).Response.StatusCode);
    }

    [Fact]
    public async Task Token_limit_is_403_resource_limit_exceeded()
    {
        using var emu = new Emulator(new HetznerBehaviour(TokenLimit: 3));
        Assert.Equal(HttpStatusCode.Created, (await emu.Send(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-3")))).Response.StatusCode);
        var (response, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-4")));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("resource_limit_exceeded", (string?)json["error"]!["code"]);
        Assert.NotNull(json["error"]!["details"]!["limits"]);
        // Deleting one makes room again.
        var id = emu.State.Tokens.Single(t => t.Name == "tangkraft-3").Id;
        await emu.Send(Management(HttpMethod.Delete, $"/v1/inference_tokens/{id}"));
        Assert.Equal(HttpStatusCode.Created, (await emu.Send(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-4")))).Response.StatusCode);
    }

    [Fact]
    public async Task List_paginates_filters_by_name_and_label_selector_and_sorts()
    {
        using var emu = new Emulator();
        for (var i = 0; i < 4; i++)
            await emu.Send(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken($"tangkraft-l{i}", labels: new { env = i % 2 == 0 ? "dev" : "prod" })));

        var (_, page) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?per_page=2&page=2"));
        var pagination = page["meta"]!["pagination"]!;
        Assert.Equal(2, page["inference_tokens"]!.AsArray().Count);
        Assert.Equal(2, (int)pagination["page"]!);
        Assert.Equal(1, (int)pagination["previous_page"]!);
        Assert.Equal(3, (int)pagination["next_page"]!);
        Assert.Equal(3, (int)pagination["last_page"]!);
        Assert.Equal(6, (int)pagination["total_entries"]!);

        var (_, byName) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?name=tangkraft-l1"));
        Assert.Equal("tangkraft-l1", (string?)Assert.Single(byName["inference_tokens"]!.AsArray())!["name"]);

        var (_, prod) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?label_selector=env%3Dprod"));
        Assert.Equal(2, prod["inference_tokens"]!.AsArray().Count);
        var (_, notIn) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?label_selector=env%20notin%20(prod),env"));
        Assert.Equal(2, notIn["inference_tokens"]!.AsArray().Count);
        var (_, noEnv) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?label_selector=!env"));
        Assert.Equal(2, noEnv["inference_tokens"]!.AsArray().Count);

        var (_, sorted) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?sort=name:desc"));
        var names = sorted["inference_tokens"]!.AsArray().Select(t => (string)t!["name"]!).ToList();
        Assert.Equal(names.OrderByDescending(n => n, StringComparer.Ordinal), names);
    }

    [Fact]
    public async Task Bad_label_selector_is_422_as_measured()
    {
        using var emu = new Emulator();
        var (response, body) = await emu.Send(Management(HttpMethod.Get, "/v1/inference_tokens?label_selector=env%3D%3D%3D"));
        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        Assert.Equal("{\"error\":{\"code\":\"invalid_input\",\"message\":\"invalid input in field 'label_selector'\",\"details\":{\"fields\":[{\"name\":\"label_selector\",\"messages\":[\"could not parse label_selector term: 'env==='\"]}]}}}", body);
    }

    [Fact]
    public async Task Inference_models_list_prices_net_and_gross_with_vat()
    {
        using var emu = new Emulator(new HetznerBehaviour(Vat: 0.25m));
        var (response, json) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_models"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("3600", response.Headers.GetValues("ratelimit-limit").Single());
        var models = json["inference_models"]!.AsArray();
        Assert.Equal([2, 3, 4, 5], models.Select(m => (int)m!["id"]!));
        JsonNode Price(string name) => models.Single(m => (string?)m!["name"] == name)!["prices"]!["unbatched"]!;

        Assert.Equal("{\"net\":\"0.1000\",\"gross\":\"0.1250\"}", Price("zai-org/GLM-5.3-Flash")["input"]!.ToJsonString());
        Assert.Equal("{\"net\":\"0.0250\",\"gross\":\"0.0313\"}", Price("zai-org/GLM-5.3-Flash")["cached"]!.ToJsonString());
        Assert.Equal("{\"net\":\"0.4000\",\"gross\":\"0.5000\"}", Price("zai-org/GLM-5.3-Flash")["output"]!.ToJsonString());
        Assert.Equal("0.6300", (string?)Price("zai-org/GLM-5.3")["input"]!["net"]);
        Assert.Equal("0.1580", (string?)Price("zai-org/GLM-5.3")["cached"]!["net"]);
        Assert.Equal("2.5200", (string?)Price("zai-org/GLM-5.3")["output"]!["net"]);
        Assert.Equal("0.0700", (string?)Price("Aleph-Alpha/Kolibri-1")["input"]!["net"]);
        Assert.Equal("0.0180", (string?)Price("Aleph-Alpha/Kolibri-1")["cached"]!["net"]);
        Assert.Equal("0.2800", (string?)Price("Aleph-Alpha/Kolibri-1")["output"]!["net"]);
        Assert.Equal("0.0100", (string?)Price("BAAI/bge-m3")["input"]!["net"]);
        Assert.Null(Price("BAAI/bge-m3")["output"]);
        Assert.Null(models[0]!["icon"]);
    }

    [Fact]
    public async Task Vat_defaults_to_zero_as_on_a_reverse_charge_account()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_models"));
        var input = json["inference_models"]![0]!["prices"]!["unbatched"]!["input"]!;
        Assert.Equal((string?)input["net"], (string?)input["gross"]);
    }

    [Fact]
    public async Task Usage_is_priced_per_model_line_and_summed_on_the_token()
    {
        using var emu = new Emulator(new HetznerBehaviour(Vat: 0.25m));
        // The million scenario bills exactly 1M input and 50,000 output tokens on GLM-5.3-Flash: 0.10 + 0.02 = 0.12 net.
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("million")))).Response.StatusCode);
        var id = emu.State.Tokens.Single(t => t.Name == "tangkraft-dev").Id;

        var (_, token) = await emu.SendJson(Management(HttpMethod.Get, $"/v1/inference_tokens/{id}"));
        Assert.Equal("{\"net\":\"0.1200\",\"gross\":\"0.1500\"}", token["inference_token"]!["usage"]!.ToJsonString());

        var (_, models) = await emu.SendJson(Management(HttpMethod.Get, $"/v1/inference_tokens/{id}/models"));
        var flash = models["models"]!.AsArray().Single(m => (string?)m!["name"] == "zai-org/GLM-5.3-Flash")!;
        Assert.Equal(id, (long)flash["inference_token"]!);
        Assert.Equal(100, (int)flash["request_limit"]!);
        var usages = flash["usages"]!["unbatched"]!;
        Assert.Equal("1000000", (string?)usages["input"]!["amount"]);
        Assert.Equal("{\"net\":\"0.1000\",\"gross\":\"0.1250\"}", usages["input"]!["usage"]!.ToJsonString());
        Assert.Equal("50000", (string?)usages["output"]!["amount"]);
        Assert.Equal("{\"net\":\"0.0200\",\"gross\":\"0.0250\"}", usages["output"]!["usage"]!.ToJsonString());
        Assert.Equal("0", (string?)usages["cached"]!["amount"]);
        Assert.Null(flash["usages"]!["batched"]!["input"]);
        var bge = models["models"]!.AsArray().Single(m => (string?)m!["name"] == "BAAI/bge-m3")!;
        Assert.Null(bge["usages"]!["unbatched"]!["cached"]);
        Assert.Null(bge["usages"]!["unbatched"]!["output"]);
    }

    [Fact]
    public void Tiny_usage_rounds_up_to_the_ten_thousandth_and_the_total_rounds_the_unrounded_sum()
    {
        using var emu = new Emulator();
        var token = emu.State.Tokens[0];
        // 81 input tokens on GLM-5.3-Flash is 0.0000081 EUR; Hetzner shows 0.0001.
        emu.State.Record(token, HetznerCatalog.Find(HetznerCatalog.GlmFlash)!, 81, 0, 0);
        emu.State.Record(token, HetznerCatalog.Find(HetznerCatalog.BgeM3)!, 3, 0, 0);
        Assert.Equal(0.0001m, HetznerCatalog.Ceil4(emu.State.MonthCost(token)));
        Assert.Equal(0.0001m, HetznerCatalog.Ceil4(HetznerState.LineCosts(HetznerCatalog.Find(HetznerCatalog.BgeM3)!, emu.State.MonthUsage(token, HetznerCatalog.Find(HetznerCatalog.BgeM3)!))[0]));
    }

    [Fact]
    public async Task Cached_tokens_are_billed_at_the_cached_price_not_the_input_price()
    {
        using var emu = new Emulator();
        var history = string.Concat(Enumerable.Repeat("Tangkraft historik. ", 400));
        await emu.Send(Post("/v1/chat/completions", Chat(history, model: "zai-org/GLM-5.3")));
        var (_, second) = await emu.SendJson(Post("/v1/chat/completions", Chat(history, model: "zai-org/GLM-5.3")));
        var cached = (long)second["usage"]!["prompt_tokens_details"]!["cached_tokens"]!;
        Assert.True(cached > 0);
        var token = emu.State.Tokens[0];
        var usage = emu.State.MonthUsage(token, HetznerCatalog.Find(HetznerCatalog.Glm)!);
        Assert.Equal(cached, usage.Cached);
    }

    [Fact]
    public async Task Token_types_list_usgb()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_token_types"));
        var type = Assert.Single(json["inference_token_types"]!.AsArray())!;
        Assert.Equal(1, (int)type["id"]!);
        Assert.Equal("usgb", (string?)type["name"]);
        Assert.Equal("usage_based", (string?)type["kind"]);
    }

    [Fact]
    public async Task State_survives_a_restart_with_a_data_dir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        try
        {
            string key;
            using (var emu = new Emulator(dataDir: dir))
            {
                var (_, json) = await emu.SendJson(Management(HttpMethod.Post, "/v1/inference_tokens", NewToken("tangkraft-kept")));
                key = (string)json["key"]!;
                await emu.Send(Post("/v1/chat/completions", Chat("million"), bearer: key));
            }
            using (var emu = new Emulator(dataDir: dir))
            {
                var (_, list) = await emu.SendJson(Management(HttpMethod.Get, "/v1/inference_tokens?name=tangkraft-kept"));
                Assert.Equal("0.1200", (string?)list["inference_tokens"]![0]!["usage"]!["net"]);
                Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), bearer: key))).Response.StatusCode);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
