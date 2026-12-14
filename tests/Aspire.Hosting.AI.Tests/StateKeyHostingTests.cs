using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>WithStateKey: the key the emulator seals upstream credentials in its state with reaches it as its own
/// variable, bound to the secret parameter, and never inside <c>AIP_EMULATOR_JSON</c> (which the dashboard shows).</summary>
public sealed class StateKeyHostingTests
{
    private const string Key = "state-key-0123456789abcdef-not-real";

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResource resource)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static IResourceBuilder<AIGatewayResource> Gateway(IDistributedApplicationBuilder builder) =>
        builder.AddAIGateway("ai").RunAsEmulator(o =>
        {
            o.HostPort = 7300;
            o.SourceProject = FakeEmulatorProject();
            o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-state-key");
        });

    [Fact]
    public async Task The_state_key_is_its_own_variable_bound_to_the_secret_parameter_and_not_in_the_document()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:ai-state-key"] = Key;
        var key = builder.AddParameter("ai-state-key", secret: true);
        var ai = Gateway(builder).WithStateKey(key);

        var env = await EnvironmentAsync(ai.Resource.Emulator!);
        Assert.Same(key.Resource, env["AIP_STATE_KEY"]);
        var json = env["AIP_EMULATOR_JSON"] switch { string s => s, IValueProvider p => (await p.GetValueAsync())!, var v => v.ToString()! };
        Assert.DoesNotContain(Key, json);
    }

    [Fact]
    public async Task Without_a_state_key_the_variable_is_not_set()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        var ai = Gateway(builder);
        Assert.False((await EnvironmentAsync(ai.Resource.Emulator!)).ContainsKey("AIP_STATE_KEY"));
    }

    [Fact]
    public void WithStateKey_before_RunAsEmulator_says_so()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:ai-state-key"] = Key;
        var key = builder.AddParameter("ai-state-key", secret: true);
        var failure = Assert.Throws<InvalidOperationException>(() => builder.AddAIGateway("ai").WithStateKey(key));
        Assert.Contains("RunAsEmulator", failure.Message);
    }
}
