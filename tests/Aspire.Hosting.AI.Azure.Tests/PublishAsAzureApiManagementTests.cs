using System.Text.Json;
using System.Xml.Linq;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Aspire.Hosting.Foundry;

namespace Aspire.Hosting.AI.Azure.Tests;

public class PublishAsAzureApiManagementTests
{
    private static void Configure(AIAzurePublishOptions o)
    {
        o.PublisherEmail = "platform@tangkraft.test";
        o.Deployment("gpt-5-mini", FoundryModel.OpenAI.Gpt5Mini);
        o.Models(m => m.Model("chat-eu", "gpt-5-mini", "gpt-5-mini", ["EU"]).Default("chat", "chat-eu"));
    }

    private static IDistributedApplicationBuilder Builder(bool publish) => DistributedApplication.CreateBuilder(publish
        ? ["--operation", "publish", "--publisher", "default", "--output-path", Path.Combine(Path.GetTempPath(), "aip-azure-tests")]
        : []);

    [Fact]
    public void Run_mode_adds_nothing()
    {
        var builder = Builder(publish: false);
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o => o.HostPort = 7775);
        var before = builder.Resources.Count;
        ai.PublishAsAzureApiManagement(Configure);
        Assert.Equal(before, builder.Resources.Count);
        Assert.DoesNotContain(builder.Resources, r => r is AzureApiManagementResource);
    }

    [Fact]
    public void Publish_mode_adds_the_origin_the_model_and_the_control_plane()
    {
        var builder = Builder(publish: true);
        builder.AddAIGateway("ai").RunAsEmulator(o => o.HostPort = 7775).PublishAsAzureApiManagement(Configure);
        Assert.Contains(builder.Resources, r => r is AzureApiManagementResource { Name: "ai-apim" });
        Assert.Contains(builder.Resources, r => r is FoundryDeploymentResource { DeploymentName: "gpt-5-mini", SkuName: "DataZoneStandard" });
        var platform = Assert.Single(builder.Resources.OfType<ContainerResource>(), r => r.Name == "ai-platform");
        Assert.Contains(platform.Annotations.OfType<RoleAssignmentAnnotation>(), a => a.Target is AzureApiManagementResource);
    }

    [Fact]
    public void Deployment_routes_must_exist()
    {
        var builder = Builder(publish: true);
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o => o.HostPort = 7775);
        var error = Assert.Throws<InvalidOperationException>(() => ai.PublishAsAzureApiManagement(o =>
        {
            Configure(o);
            o.Models(m => m.Model("chat-eu", "gpt-4o", "gpt-4o", ["EU"]));
        }));
        Assert.Contains("gpt-4o", error.Message);
    }

    [Fact]
    public void The_developer_client_may_use_the_code_grant_and_agent_setup_can_be_turned_off()
    {
        using (var document = ControlPlaneConfig(_ => { }, out _))
        {
            var client = Assert.Single(document.RootElement.GetProperty("clients").EnumerateArray());
            Assert.Equal("aip-cli", client.GetProperty("clientId").GetString());
            Assert.Equal(["device_code", "authorization_code", "refresh_token"], client.GetProperty("grants").EnumerateArray().Select(g => g.GetString()));
            Assert.Equal(["http://127.0.0.1:51789/callback", "http://127.0.0.1:51790/callback", "http://127.0.0.1:51791/callback"],
                client.GetProperty("redirectUris").EnumerateArray().Select(u => u.GetString()));
            Assert.False(document.RootElement.TryGetProperty("agentSetup", out _)); // on is the emulator's own default
        }
        using var off = ControlPlaneConfig(o => o.AgentSetup = false, out _);
        Assert.False(off.RootElement.GetProperty("agentSetup").GetProperty("enabled").GetBoolean());
    }

    /// <summary>The control plane's configuration, with a made-up value for each deployment output.</summary>
    private static JsonDocument ControlPlaneConfig(Action<AIGatewayEmulatorOptions> configure, out ReferenceExpression expression)
    {
        var builder = Builder(publish: true);
        builder.AddAIGateway("ai").RunAsEmulator(o => { o.HostPort = 7775; configure(o); }).PublishAsAzureApiManagement(Configure);
        var platform = builder.Resources.OfType<ContainerResource>().Single(r => r.Name == "ai-platform");
        var env = new Dictionary<string, object>();
        foreach (var callback in platform.Annotations.OfType<EnvironmentCallbackAnnotation>())
            callback.Callback(new EnvironmentCallbackContext(builder.ExecutionContext, env)).GetAwaiter().GetResult();
        expression = Assert.IsType<ReferenceExpression>(env["AIP_EMULATOR_JSON"]);
        return JsonDocument.Parse(string.Format(expression.Format, expression.ValueProviders.Select((_, i) => (object)$"v{i}").ToArray()));
    }

    [Fact]
    public void The_control_plane_config_is_json_with_every_brace()
    {
        using var document = ControlPlaneConfig(_ => { }, out var expression);
        var upstream = document.RootElement.GetProperty("upstreams")[0];
        Assert.Equal("azure-apim", upstream.GetProperty("native").GetProperty("kind").GetString());
        Assert.Equal("managed-identity", upstream.GetProperty("native").GetProperty("settings").GetProperty("auth").GetString());
        Assert.True(document.RootElement.GetProperty("tiers").EnumerateObject().Any());
        var user = Assert.Single(document.RootElement.GetProperty("users").EnumerateArray());
        Assert.False(user.GetProperty("admin").GetBoolean());
        // Gateway URL twice (publicUrl, the upstream baseUrl), service name, subscription, resource group.
        Assert.Equal(5, expression.ValueProviders.Count);
    }

    [Fact]
    public void Policies_are_completed_and_stay_xml()
    {
        var inference = AIGatewayAzurePublishExtensions.InferencePolicy();
        Assert.Contains("set-backend-service backend-id=\"aip-foundry\"", inference);
        Assert.Contains("client-id=", inference);
        XDocument.Parse(inference);

        var platform = AIGatewayAzurePublishExtensions.PlatformPolicy("ai_platform_apiBackend");
        var root = XDocument.Parse(platform).Root!;
        Assert.Equal("policies", root.Name.LocalName);
        Assert.Equal("ai_platform_apiBackend",
            root.Element("inbound")!.Element("set-backend-service")!.Attribute("backend-id")!.Value);

        var fragment = AIGatewayAzurePublishExtensions.FragmentBody(AIGatewayAzurePublishExtensions.Policy("fragment-aip-registration-gate.xml"));
        Assert.DoesNotContain("<fragment", fragment);
        XDocument.Parse("<fragment>" + fragment + "</fragment>");
        var fields = AIGatewayAzurePublishExtensions.FragmentBody(AIGatewayAzurePublishExtensions.Policy("fragment-aip-request-fields.xml"));
        Assert.DoesNotContain("<fragment", fields);
        Assert.Contains("name=\"aip-fields\"", fields);
        XDocument.Parse("<fragment>" + fields + "</fragment>");
        Assert.StartsWith("<policies>", AIGatewayAzurePublishExtensions.Policy("global.policy.xml"));
    }
}
