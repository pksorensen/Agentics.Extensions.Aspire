using AIPlatform.ConformanceProbe;
using AIPlatform.FakeVendors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>
/// The conformance probe (tests/AIPlatform.ConformanceProbe, compiled in here) against the platform emulator whose only
/// upstream is the fixture upstream of spec Appendix A issue 42 (FakeFixtureApp): the rows marked *fixture* and
/// *--inspect* in Appendix C are judged here and nowhere else, because a vendor emulator answers none of them on demand.
/// The platform and the fixture run in-process on TestServers; the probe talks to both over their handlers.
/// </summary>
public sealed class ConformanceProbeTests(ITestOutputHelper output) : IAsyncLifetime
{
    private const string FixtureKey = "fixture-platform-key-not-real";
    private const string FixtureAdmin = "fixture-admin";
    private WebApplication? _fixture;
    private WebApplicationFactory<Program>? _platform;

    private static string Seed(bool callerContext) => $$"""
        {
          "publicUrl": "{{PlatformUrl}}",
          "platform": { "name": "Tangkraft AI", "operator": "Tangkraft IT", "instance": "twin" },
          "demoApproval": true,
          "selfServiceProjects": true,
          "users": [ { "username": "{{Mikkel}}", "name": "Mikkel Lund" }, { "username": "{{Anders}}", "name": "Anders Berg", "admin": true } ],
          "clients": [ { "clientId": "aip-cli", "grants": ["device_code", "refresh_token"] } ],
          "projectPolicy": { "dataBoundary": ["EU"] },
          "upstreams": [
            { "id": "fixture", "kind": "openai-compatible", "baseUrl": "http://fixture.test/v1", "anthropicBaseUrl": "http://fixture.test",
              "apiKeyVariable": "FIXTURE_KEY", "callerContext": {{(callerContext ? "true" : "false")}} }
          ],
          "models": [
            { "id": "chat-eu", "family": "fixture", "kinds": ["chat"], "protocols": ["openai.chat", "openai.responses", "anthropic.messages"], "geography": ["SE"],
              "upstream": "fixture", "deployment": "fixture-model" }
          ]
        }
        """;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private async Task StartAsync(bool callerContext)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        _fixture = builder.Build();
        FakeFixtureApp.Map(_fixture, new FakeVendorState { ApiKey = FixtureKey, AdminKey = FixtureAdmin }, ["fixture-model"]);
        await _fixture.StartAsync();
        _platform = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("AIP_EMULATOR_JSON", Seed(callerContext));
            b.UseSetting("AIP_DATA_DIR", NewDataDir());
            b.UseSetting("FIXTURE_KEY", FixtureKey);
            b.ConfigureTestServices(s => s.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => _fixture!.GetTestServer().CreateHandler()));
            b.ConfigureLogging(l => l.ClearProviders());
        });
        _ = _platform.Server;
    }

    public async ValueTask DisposeAsync()
    {
        _platform?.Dispose();
        if (_fixture is not null) await _fixture.DisposeAsync();
    }

    private async Task<Dictionary<string, ProbeRow>> RunAsync(bool callerContext, Func<HttpMessageHandler, HttpMessageHandler>? between = null)
    {
        await StartAsync(callerContext);
        var options = Options.Parse([PlatformUrl, "--admin-user", Anders, "--inspect", "http://fixture.test/_fake/requests/last",
            "--inspect-header", $"x-admin-key={FixtureAdmin}", "--fixture", "--project", "probe-fixture"])!;
        var handler = _platform!.Server.CreateHandler();
        var probe = new Probe(options, between?.Invoke(handler) ?? handler, _fixture!.GetTestServer().CreateHandler());
        try { await probe.RunAsync(); }
        catch (Exception e) { probe.Stopped = e.Message; }
        output.WriteLine(probe.Table());
        Assert.Null(probe.Stopped);
        if (between is null) Assert.DoesNotContain(probe.Rows, r => r is { Level: "MUST", Result: "FAIL" });
        return probe.Rows.ToDictionary(r => r.Id);
    }

    [Fact]
    public async Task Probe_against_a_context_receiving_fixture_upstream_judges_the_context_rows()
    {
        var rows = await RunAsync(callerContext: true);
        foreach (var id in new[] { "D9.5-1", "D9.5-2", "D9.5-3" })
            Assert.True(rows[id].Result == "PASS", $"{id}: {rows[id].Result} {rows[id].Detail}");
    }

    [Fact]
    public async Task Probe_against_the_fixture_upstream_fails_no_must()
    {
        var rows = await RunAsync(callerContext: false);
        Assert.True(rows["D9.5-4"].Result == "PASS", rows["D9.5-4"].Detail);
        // The rows only a fixture upstream can judge are judged here, not left N-A.
        foreach (var id in new[] { "D9.7-5", "D9.7-6", "D9.8-12", "D9.8-13", "D10.5-1", "D9.2-6", "D9.1-6", "D9.4-6", "D9.8-15", "D6.3-1", "D6.3-2" })
            Assert.True(rows[id].Result == "PASS", $"{id}: {rows[id].Result} {rows[id].Detail}");
        // The fixture's planted identifiers never reach a caller in an error body.
        Assert.False(rows["D9.8-11"] is { Level: "MUST", Result: "FAIL" }, rows["D9.8-11"].Detail);
    }

    /// <summary>A platform that enforces its own limits but labels the refusal as the upstream's throttling.</summary>
    private sealed class MislabelsItsLimit(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = await base.SendAsync(request, ct);
            if ((int)response.StatusCode != 429) return response;
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!body.Contains("token_limit_exceeded", StringComparison.Ordinal)) return response;
            var relabelled = new HttpResponseMessage(response.StatusCode)
            {
                Content = new StringContent(body.Replace("token_limit_exceeded", "upstream_rate_limited"), System.Text.Encoding.UTF8, "application/json"),
            };
            foreach (var (name, values) in response.Headers)
                if (!name.Equals("ai-platform-limit", StringComparison.OrdinalIgnoreCase)) relabelled.Headers.TryAddWithoutValidation(name, values);
            return relabelled;
        }
    }

    [Fact]
    public async Task A_platform_that_labels_its_own_limit_as_the_upstreams_fails_the_limit_rows()
    {
        // One call was served before the 429, so the registration's limit of one token per minute had been reached:
        // the refusal is the platform's own. n-a here would hide a platform that mislabels its limit.
        var rows = await RunAsync(callerContext: false, between: h => new MislabelsItsLimit(h));
        Assert.True(rows["D9.7-1"].Result == "FAIL", $"D9.7-1: {rows["D9.7-1"].Result} {rows["D9.7-1"].Detail}");
        Assert.True(rows["D9.7-3"].Result == "FAIL", $"D9.7-3: {rows["D9.7-3"].Result} {rows["D9.7-3"].Detail}");
    }
}
