using System.Text.Json.Nodes;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

public sealed partial class PlanLaneTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Platform_policy_is_the_same_for_managed_and_automatic_ChatGpt_bundle_discovery(bool required)
    {
        using var vendor = await StartVendor(messages: false);
        using var platform = StartPlatform(messages: false, telemetry: required ? Settings("codex") : null,
            policy: new(["read-only", "workspace-write"], "medium", "https://platform.example.test"), emulated: true);
        async Task<JsonNode> Read(string path)
        {
            using var response = await platform.GetAsync(path, Ct);
            response.EnsureSuccessStatusCode();
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        }
        var bundle = await Read("/plans/team/codex/config/bundle");
        var automatic = await Read("/plans/team/backend-api/wham/config/bundle");
        Assert.True(JsonNode.DeepEquals(bundle, automatic));
        var defaults = Assert.Single(bundle["config_toml"]!["enterprise_managed"]!.AsArray())!;
        Assert.Equal("team", (string?)defaults["id"]);
        Assert.Equal("team", (string?)defaults["name"]);
        Assert.Equal("model_reasoning_effort = \"medium\"\n", (string?)defaults["contents"]);
        var requirements = (string)Assert.Single(bundle["requirements_toml"]!["enterprise_managed"]!.AsArray())!["contents"]!;
        Assert.Contains("allowed_sandbox_modes = [\"read-only\",\"workspace-write\"]", requirements);
        Assert.Equal(required, requirements.Contains("[otel]"));
        if (required)
        {
            Assert.Contains("https://platform.example.test/plans/telemetry/v1/logs", requirements);
            Assert.Contains("Bearer ${AIP_TELEMETRY_TOKEN}", requirements);
            Assert.DoesNotContain(_sourceToken, requirements);
        }
        Assert.DoesNotContain(_received, r => r.Target.Contains("config/bundle"));
    }

    [Fact]
    public async Task Live_lane_relays_the_vendors_managed_bundle()
    {
        using var vendor = await StartVendor(messages: false);
        using var platform = StartPlatform(messages: false, policy: new(ReasoningEffort: "medium"));
        using var response = await platform.GetAsync("/plans/team/backend-api/wham/config/bundle", Ct);
        Assert.Contains(_received, r => r.Target == "/backend-api/wham/config/bundle");
        using var managed = await platform.GetAsync("/plans/team/codex/config/bundle", Ct);
        managed.EnsureSuccessStatusCode();
        Assert.DoesNotContain(_received, r => r.Target == "/codex/config/bundle");
    }
}
