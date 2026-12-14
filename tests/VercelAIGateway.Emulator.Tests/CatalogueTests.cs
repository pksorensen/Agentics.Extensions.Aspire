using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.VercelAIGateway;
using static VercelAIGateway.Emulator.Tests.Emulator;

namespace VercelAIGateway.Emulator.Tests;

/// <summary><c>GET /v1/models</c> as measured: public, priced, <c>creator/model</c> ids, and availability per account
/// only when asked with a key.</summary>
public sealed class CatalogueTests
{
    [Fact]
    public async Task Models_is_public_and_lists_creator_slash_model_ids_with_pricing_type_context_window_zdr_and_no_training()
    {
        await using var e = await StartAsync();
        var (response, json) = await e.SendJson(Get("/v1/models", null));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("list", json["object"]!.GetValue<string>());
        var models = json["data"]!.AsArray().Select(m => m!.AsObject()).ToList();
        Assert.All(models, m => Assert.Matches("^[a-z0-9-]+/[A-Za-z0-9._:-]+$", m["id"]!.GetValue<string>()));
        var mini = models.Single(m => m["id"]!.GetValue<string>() == "openai/gpt-5-mini");
        Assert.Equal((400000L, 128000L, "language", "all", "all"), (mini["context_window"]!.GetValue<long>(), mini["max_tokens"]!.GetValue<long>(),
            mini["type"]!.GetValue<string>(), mini["zdr"]!.GetValue<string>(), mini["no_training"]!.GetValue<string>()));
        Assert.Equal(("0.00000025", "0.000002"), (mini["pricing"]!["input"]!.GetValue<string>(), mini["pricing"]!["output"]!.GetValue<string>()));
        Assert.Equal("openai", mini["owned_by"]!.GetValue<string>());
        Assert.Contains("tool-use", mini["tags"]!.AsArray().Select(t => t!.GetValue<string>()));
        Assert.False(mini.ContainsKey("model_eligibility"));
    }

    [Fact]
    public async Task Regions_and_tags_are_left_out_when_a_model_has_none()
    {
        await using var e = await StartAsync();
        var models = (await e.SendJson(Get("/v1/models", null))).Json["data"]!.AsArray().Select(m => m!.AsObject()).ToList();
        Assert.False(models.Single(m => m["id"]!.GetValue<string>() == "openai/gpt-5-mini").ContainsKey("regions"));
        var gemini = models.Single(m => m["id"]!.GetValue<string>() == "google/gemini-2.5-flash");
        Assert.Equal(["eu", "us"], gemini["regions"]!.AsArray().Select(r => r!.GetValue<string>()));
        var embed = models.Single(m => m["id"]!.GetValue<string>() == "mistral/mistral-embed");
        Assert.Equal("embedding", embed["type"]!.GetValue<string>());
        Assert.False(embed.ContainsKey("tags"));
        Assert.False(embed["pricing"]!.AsObject().ContainsKey("output"));
    }

    [Fact]
    public async Task Include_availability_needs_a_key_and_marks_plan_restricted_models_ineligible()
    {
        await using var e = await StartAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await e.Send(Get("/v1/models?include_availability", null))).Response.StatusCode);
        var (response, json) = await e.SendJson(Get("/v1/models?include_availability"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var models = json["data"]!.AsArray().ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!["model_eligibility"]!);
        Assert.Equal("eligible", models["openai/gpt-5-mini"]["status"]!.GetValue<string>());
        Assert.Equal(("ineligible", "plan_restricted"), (models["anthropic/claude-haiku-5.5"]["status"]!.GetValue<string>(),
            models["anthropic/claude-haiku-5.5"]["reason"]!.GetValue<string>()));
        Assert.Equal("ineligible", models["openai/text-embedding-3-small"]["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Models_can_be_added_replaced_or_be_the_whole_catalogue()
    {
        await using var added = await StartAsync(new VercelAIGatewayBehaviour(Models: [new("tangkraft/havn-chat", Regions: ["eu"]), new("openai/gpt-5-mini", InputPrice: "0.000001")]));
        var ids = (await added.SendJson(Get("/v1/models", null))).Json["data"]!.AsArray().ToDictionary(m => m!["id"]!.GetValue<string>(), m => m!);
        Assert.Contains("tangkraft/havn-chat", ids.Keys);
        Assert.Equal("0.000001", ids["openai/gpt-5-mini"]["pricing"]!["input"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await added.Send(Post("/v1/chat/completions", Chat(model: "tangkraft/havn-chat")))).Response.StatusCode);

        await using var only = await StartAsync(new VercelAIGatewayBehaviour(Models: [new("tangkraft/havn-chat")], ReplaceCatalogue: true));
        Assert.Single((await only.SendJson(Get("/v1/models", null))).Json["data"]!.AsArray());
    }
}
