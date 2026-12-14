using System.Net;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using static OpenAIOrganization.Emulator.Tests.Emulator;

namespace OpenAIOrganization.Emulator.Tests;

/// <summary>The usage and costs APIs (openai-live-measurements.md, 2026-12-13).</summary>
public sealed class UsageApiTests
{
    private static long Start => new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    [Fact]
    public async Task Usage_groups_by_project_key_and_model_with_repeated_group_by()
    {
        using var emu = new Emulator();
        var (_, keyId, key) = await emu.ServiceAccount();
        await emu.Send(Post("/v1/chat/completions", Chat("one two three"), key));
        await emu.Send(Post("/v1/chat/completions", Chat("four five", "gpt-6.2-sol"), key));
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Get,
            $"/usage/completions?start_time={Start}&bucket_width=1d&limit=31&group_by=project_id&group_by=api_key_id&group_by=model&project_ids={ProjectId}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("page", (string?)json["object"]);
        var results = json["data"]!.AsArray().SelectMany(b => b!["results"]!.AsArray()).ToList();
        Assert.Equal(2, results.Count);
        Assert.All(results, r =>
        {
            Assert.Equal(keyId, (string?)r!["api_key_id"]);
            Assert.Equal(ProjectId, (string?)r["project_id"]);
            Assert.Equal(1, (int)r["num_model_requests"]!);
        });
        Assert.Contains(results, r => (string?)r!["model"] == "gpt-6.2-sol");
    }

    [Fact]
    public async Task Usage_and_costs_show_a_request_only_after_the_configured_lag()
    {
        using var emu = new Emulator(new OpenAIBehaviour(UsageLagSeconds: 900));
        await emu.Send(Post("/v1/chat/completions", Chat("hej")));
        async Task<int> Rows(string path) => (await emu.SendJson(Admin(HttpMethod.Get, path))).Json["data"]!.AsArray().Sum(b => b!["results"]!.AsArray().Count);
        var usage = $"/usage/completions?start_time={Start}&group_by=api_key_id&limit=31";
        var costs = $"/costs?start_time={Start}&group_by=api_key_id&limit=31";
        Assert.Equal(0, await Rows(usage));
        Assert.Equal(0, await Rows(costs));
        emu.Time.Advance(TimeSpan.FromSeconds(901));
        Assert.Equal(1, await Rows(usage));
        Assert.Equal(1, await Rows(costs));
    }

    [Fact]
    public async Task Comma_joined_group_by_is_400_naming_the_supported_values()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Get, $"/costs?start_time={Start}&group_by=project_id,line_item"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Invalid value: 'project_id,line_item'. Supported values are: 'project_id', 'line_item', 'user_id', 'api_key_id', 'api_source', and 'completion_window'.",
            (string?)Error(json)["message"]);
    }

    [Fact]
    public async Task Costs_split_into_line_items_at_list_prices()
    {
        using var emu = new Emulator();
        var keyId = emu.State.Projects[ProjectId].Keys.Values.Single().Id;
        await emu.Send(Post("/_emulator/usage", new { keyId, model = "gpt-6.1-terra", input = 1_000_000, output = 1_000_000 }, bearer: null));
        var (_, json) = await emu.SendJson(Admin(HttpMethod.Get, $"/costs?start_time={Start}&limit=31&group_by=line_item&group_by=project_id"));
        var results = json["data"]!.AsArray().SelectMany(b => b!["results"]!.AsArray()).ToDictionary(r => (string)r!["line_item"]!, r => (double)r!["amount"]!["value"]!);
        Assert.Equal(1.00, results["gpt-6.1-terra, input"], 6);
        Assert.Equal(5.00, results["gpt-6.1-terra, output"], 6);
    }

    [Fact]
    public async Task Usage_without_start_time_is_400_missing_required_parameter()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Get, "/usage/completions"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("missing_required_parameter", (string?)Error(json)["code"]);
    }
}
