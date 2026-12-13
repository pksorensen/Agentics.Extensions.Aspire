using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary><c>WithOpenAIProjects</c>: OpenAI with a native key per credential, in the neutral catalog and in the
/// emulator's configuration.</summary>
public sealed class OpenAIProjectsHostingTests
{
    private const string Shared = "openai-shared-VALUE";
    private const string Admin = "openai-admin-VALUE";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IResourceBuilder<AIGatewayResource> Gateway, IResourceBuilder<ParameterResource> Key, IResourceBuilder<ParameterResource> AdminKey) Sample()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:openai-key"] = Shared;
        builder.Configuration["Parameters:openai-admin"] = Admin;
        var ai = builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7300;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-openai");
        });
        return (ai, builder.AddParameter("openai-key", secret: true), builder.AddParameter("openai-admin", secret: true));
    }

    private static async Task<JsonNode> ConfigAsync(IResourceBuilder<AIGatewayResource> ai)
    {
        var env = new Dictionary<string, object>();
        var resource = ai.Resource.Emulator!;
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var o => o.ToString()! };
        return JsonNode.Parse(json)!;
    }

    [Fact]
    public async Task OpenAI_projects_reach_the_catalog_and_the_emulator_without_a_key_value()
    {
        var (ai, key, admin) = Sample();
        ai.WithOpenAI(key, m => m.Model("chat-global", "gpt-5-mini", "gpt-5-mini", ["global"]).Default("chat", "chat-global"))
            .WithOpenAIProjects(admin, configure: o => { o.ProjectPrefix = "tangkraft-twin"; o.Residency = "EU_STORAGE_PROCESSING"; o.UsageIntervalSeconds = 300; });

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "openai");
        Assert.Equal(("openai", AINativeKeyModes.Mirrored, "openai-admin", AIDataPlaneModes.Full),
            (upstream.Native!.Kind, upstream.Native.Keys, upstream.Native.AdminKeyParameter, upstream.DataPlane));
        Assert.DoesNotContain("VALUE", JsonSerializer.Serialize(ai.Resource.Catalog, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        var config = await ConfigAsync(ai);
        Assert.DoesNotContain("VALUE", config.ToJsonString());
        var native = config["upstreams"]!.AsArray().Single(u => u!["id"]!.GetValue<string>() == "openai")!["native"]!;
        Assert.Equal(("openai", "mirrored"), (native["kind"]!.GetValue<string>(), native["keys"]!.GetValue<string>()));
        Assert.Null(native["adminUrl"]);
        Assert.Equal(("tangkraft-twin", "EU_STORAGE_PROCESSING", "300"),
            (native["settings"]!["projectPrefix"]!.GetValue<string>(), native["settings"]!["residency"]!.GetValue<string>(), native["settings"]!["usageIntervalSeconds"]!.GetValue<string>()));
        // OpenAI has no Messages API, and the platform does not translate (spec §10.3): the catalogue cannot claim it.
        Assert.DoesNotContain("anthropic.messages", config["models"]!.AsArray().SelectMany(m => m!["protocols"]!.AsArray()).Select(p => p!.GetValue<string>()));
    }

    [Fact]
    public void An_OpenAI_model_cannot_list_messages_and_the_admin_key_must_be_a_secret_on_a_declared_upstream()
    {
        var (ai, key, admin) = Sample();
        Assert.Contains("anthropic.messages", Assert.ThrowsAny<Exception>(() =>
            ai.WithOpenAI(key, m => m.Model("claude-like", "gpt-5-mini", "gpt-5-mini", ["global"], "declared", "openai.chat", "anthropic.messages"))).Message);

        var (other, otherKey, otherAdmin) = Sample();
        Assert.Contains("no upstream 'openai'", Assert.ThrowsAny<Exception>(() => other.WithOpenAIProjects(otherAdmin)).Message);
        other.WithOpenAI(otherKey, m => m.Model("chat-global", "gpt-5-mini", "gpt-5-mini", ["global"]));
        var plain = other.ApplicationBuilder.AddParameter("openai-admin-plain");
        Assert.Contains("secret", Assert.ThrowsAny<Exception>(() => other.WithOpenAIProjects(plain)).Message);
    }
}
