using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;

namespace Teams.Emulator.Tests;

public sealed class HostingTests
{
    private static readonly string TeamsApp = Path.Combine(AppContext.BaseDirectory, "teams", "teams-app.json");

    private static IDistributedApplicationBuilder Builder(bool publish = false) =>
        publish
            ? DistributedApplication.CreateBuilder(["--publisher", "manifest", "--output-path", Path.Combine(Path.GetTempPath(), "teams-emulator-tests")])
            : DistributedApplication.CreateBuilder();

    private static async Task<Dictionary<string, object>> EnvironmentOf(IResource resource, DistributedApplicationOperation operation = DistributedApplicationOperation.Run)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(operation), env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        return env;
    }

    [Fact]
    public async Task RunAsEmulator_installs_the_Teams_app_in_an_emulator_and_skips_Azure()
    {
        var builder = Builder();
        var bot = builder.AddTeamsBot("helper-bot", TeamsApp).RunAsEmulator(o => o.HostPort = 17476);
        var app = builder.AddContainer("helper", "example/bot").WithHttpEndpoint(port: 17477, name: "http");
        bot.WithEmulatorMessagingEndpoint(app.GetEndpoint("http"), "api/messages");

        Assert.True(bot.Resource.IsEmulated);
        Assert.True(bot.Resource.IsEmulator(), "the Azure provisioner must leave an emulated bot alone");
        Assert.True(Guid.TryParse(bot.Resource.EmulatedBotAppId, out _));

        var emulator = Assert.Single(builder.Resources, r => r.Name == "teams");
        var env = await EnvironmentOf(emulator);
        var seed = JsonNode.Parse((string)env["TEAMS_EMULATOR_JSON"])!;
        var installed = Assert.Single(seed["bots"]!.AsArray())!;
        Assert.Equal(bot.Resource.EmulatedBotAppId, (string?)installed["botAppId"]);
        // The manifest is the one the package would build, with the emulator's bot id in it.
        Assert.Equal(bot.Resource.EmulatedBotAppId, (string?)installed["manifest"]!["bots"]![0]!["botId"]);
        Assert.Equal("Tangkraft Helper", (string?)installed["manifest"]!["name"]!["short"]);
        Assert.False((bool)installed["manifest"]!["bots"]![0]!["isNotificationOnly"]!);
        Assert.NotEmpty(Convert.FromBase64String((string)installed["colorIcon"]!));
        Assert.IsType<ReferenceExpression>(env["TEAMS_EMULATOR_BOT_0_ENDPOINT"]);
        Assert.Equal("{helper.bindings.http.url}/api/messages", ((ReferenceExpression)env["TEAMS_EMULATOR_BOT_0_ENDPOINT"]).ValueExpression);
    }

    [Fact]
    public async Task WithTeamsBot_under_the_emulator_gets_literal_ids_and_the_connector()
    {
        var builder = Builder();
        var bot = builder.AddTeamsBot("helper-bot", TeamsApp).RunAsEmulator(o => o.HostPort = 17476);
        var app = builder.AddContainer("helper", "example/bot").WithTeamsBot(bot);

        var env = await EnvironmentOf(app.Resource);
        Assert.Equal(bot.Resource.EmulatedBotAppId, env["TEAMS_BOT_APP_ID"]);
        Assert.Equal(bot.Resource.EmulatedTenantId, env["TEAMS_TENANT_ID"]);
        Assert.DoesNotContain(env.Values, v => v is BicepOutputReference);
        Assert.Equal("http://localhost:17476/", await ((ReferenceExpression)env["TEAMS_SERVICE_URL"]).GetValueAsync(default));
        Assert.Equal("http://localhost:17476/botframework/v1/.well-known/openidconfiguration",
            await ((ReferenceExpression)env["TEAMS_BOT_OPENID_METADATA"]).GetValueAsync(default));
        Assert.Equal("http://localhost:17476/botframework", await ((ReferenceExpression)env["TEAMS_BOT_TOKEN_ISSUER"]).GetValueAsync(default));
        Assert.True(env.ContainsKey("TEAMS_APP_MANIFEST"));
        Assert.Contains(app.Resource.Annotations.OfType<WaitAnnotation>(), w => w.Resource.Name == "teams");
    }

    [Fact]
    public async Task In_publish_mode_RunAsEmulator_changes_nothing()
    {
        var builder = Builder(publish: true);
        var bot = builder.AddTeamsBot("helper-bot", TeamsApp).RunAsEmulator(o => o.HostPort = 17476);
        var app = builder.AddContainer("helper", "example/bot").WithTeamsBot(bot);

        Assert.False(bot.Resource.IsEmulated);
        Assert.False(bot.Resource.IsEmulator());
        Assert.DoesNotContain(builder.Resources, r => r.Name == "teams");
        // The deployed path is untouched: the ids are the Bicep outputs.
        var env = await EnvironmentOf(app.Resource, DistributedApplicationOperation.Publish);
        Assert.IsType<BicepOutputReference>(env["TEAMS_BOT_APP_ID"]);
        Assert.IsType<BicepOutputReference>(env["TEAMS_TENANT_ID"]);
    }

    [Fact]
    public void RunAsEmulator_after_WithTeamsBot_is_refused()
    {
        var builder = Builder();
        var bot = builder.AddTeamsBot("helper-bot", TeamsApp);
        builder.AddContainer("helper", "example/bot").WithTeamsBot(bot);
        Assert.Throws<InvalidOperationException>(() => bot.RunAsEmulator());
    }

    [Fact]
    public async Task WithTenant_registers_the_emulator_and_signs_in_through_the_tenant()
    {
        var builder = Builder();
        var tenant = builder.AddMicrosoftTenant("contoso.test", "11111111-1111-4111-8111-111111111111", o => o.HostPort = 17465);
        var bot = builder.AddTeamsBot("helper-bot", TeamsApp).RunAsEmulator(o => o.HostPort = 17476).WithTenant(tenant);

        var registration = Assert.Single(tenant.Resource.Applications, a => a.DisplayName.StartsWith("Teams emulator"));
        Assert.Equal("11111111-1111-4111-8111-111111111111", bot.Resource.EmulatedTenantId);

        var env = await EnvironmentOf(Assert.Single(builder.Resources, r => r.Name == "teams"));
        Assert.Equal("http://localhost:17465/11111111-1111-4111-8111-111111111111", env["TEAMS_EMULATOR_TENANT_AUTHORITY"]);
        Assert.Equal(registration.ClientId, env["TEAMS_EMULATOR_CLIENT_ID"]);
        Assert.Equal(registration.ClientSecret, env["TEAMS_EMULATOR_CLIENT_SECRET"]);
    }

    [Fact]
    public void Two_bots_share_one_emulator()
    {
        var builder = Builder();
        var a = builder.AddTeamsBot("bot-a", TeamsApp).RunAsEmulator(o => o.HostPort = 17476);
        var b = builder.AddTeamsBot("bot-b", TeamsApp, environment: "demo").RunAsEmulator();
        Assert.Single(builder.Resources, r => r.Name == "teams");
        Assert.NotEqual(a.Resource.EmulatedBotAppId, b.Resource.EmulatedBotAppId);
    }
}
