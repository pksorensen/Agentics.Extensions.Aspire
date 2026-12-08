using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Aspire.Hosting.Foundry.Emulator;

namespace Foundry.Emulator.Tests;

/// <summary>The read-only web view on GET / and GET /portal/*.</summary>
[Collection(nameof(EmulatorCollection))]
public sealed class PortalTests(EmulatorFixture fixture)
{
    private readonly HttpClient _client = fixture.Client;

    private static readonly string[] Pages =
    [
        "/", "/portal", "/portal/overview", "/portal/deployments", "/portal/deployments/gpt-test",
        "/portal/models", "/portal/usage", "/portal/keys", "/portal/scenarios",
    ];

    private async Task<(HttpResponseMessage Response, string Body)> Get(string url, string? accept = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (accept is not null) request.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse(accept));
        var response = await _client.SendAsync(request, TestContext.Current.CancellationToken);
        return (response, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Root_is_an_html_overview_of_the_account()
    {
        var (response, body) = await Get("/", "text/html");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Foundry emulator", body);
        Assert.Contains("Local emulator — no Azure resources", body);
        Assert.Contains("aif-test", body);
        Assert.Contains("rg-test", body);
        Assert.Contains("00000000-0000-4000-8000-0000000000f1", body);
        Assert.Contains("gpt-test", body);
        Assert.Contains("/aif-test/openai/v1/", body);
        Assert.DoesNotContain("Azure AI Foundry", body);
    }

    [Theory]
    [InlineData("/portal/deployments")]
    [InlineData("/portal/models")]
    [InlineData("/portal/usage")]
    public async Task Pages_list_the_seeded_deployment(string url)
    {
        var (response, body) = await Get(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("gpt-test", body);
        Assert.Contains("gpt-5-codex", body);
    }

    [Fact]
    public async Task Deployments_show_a_human_deployment_type()
    {
        var (_, body) = await Get("/portal/deployments");
        Assert.Contains("Global standard", body);
        Assert.Contains("50K TPM", body);
        Assert.Equal("Data zone (EU)", FoundryPortal.SkuLabel("DataZoneStandard", "swedencentral"));
        Assert.Equal("Data zone (US)", FoundryPortal.SkuLabel("DataZoneStandard", "eastus2"));
    }

    [Fact]
    public async Task Deployment_detail_has_endpoint_and_snippets_without_the_key()
    {
        var (response, body) = await Get("/portal/deployments/gpt-test");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("/aif-test/openai/v1/responses", body);
        Assert.Contains("/aif-test/openai/deployments/gpt-test/chat/completions?api-version=", body);
        Assert.Contains("$FOUNDRY_API_KEY", body);
        Assert.Contains("client.responses.create", body);

        var (missing, _) = await Get("/portal/deployments/no-such-deployment");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task No_page_ever_contains_a_full_key()
    {
        string[] secrets = [EmulatorFixture.AccountKey, EmulatorFixture.GatewayKey, FoundryState.DeriveKey("aif-test", "key2")];
        foreach (var url in Pages)
        {
            var (response, body) = await Get(url);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            foreach (var secret in secrets) Assert.DoesNotContain(secret, body);
        }

        var (_, keys) = await Get("/portal/keys");
        Assert.Contains("key1", keys);
        Assert.Contains("key2", keys);
        Assert.Contains("acme-user", keys);
        Assert.Contains(FoundryPortal.Mask(EmulatorFixture.AccountKey), keys);
    }

    [Fact]
    public async Task Usage_counts_live_calls_per_deployment()
    {
        var call = new HttpRequestMessage(HttpMethod.Post, "/openai/v1/chat/completions")
        {
            Content = new StringContent("""{"model":"gpt-test","messages":[{"role":"user","content":"portal usage check"}]}""", Encoding.UTF8, "application/json"),
        };
        call.Headers.Add("api-key", EmulatorFixture.AccountKey);
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(call, TestContext.Current.CancellationToken)).StatusCode);

        var (_, body) = await Get("/portal/usage");
        Assert.Contains("id=\"live\"", body);
        Assert.Contains("chat.completions", body);
        Assert.Contains("Recent calls", body);
    }

    [Fact]
    public async Task Seed_and_scenario_text_is_html_encoded()
    {
        var put = new HttpRequestMessage(HttpMethod.Put, "/_emulator/scenarios/portal-encoding")
        {
            Content = new StringContent("""{"description":"<script>alert('x')</script> & co","steps":[{"text":"hi"}]}""", Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.OK, (await _client.SendAsync(put, TestContext.Current.CancellationToken)).StatusCode);
        try
        {
            var (_, body) = await Get("/portal/scenarios");
            Assert.Contains("portal-encoding", body);
            Assert.DoesNotContain("<script>alert", body);
            Assert.Contains("&lt;script&gt;alert(&#39;x&#39;)&lt;/script&gt; &amp; co", body);
            Assert.Contains("built-in", body);
        }
        finally
        {
            await _client.DeleteAsync("/_emulator/scenarios/portal-encoding", TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Unknown_portal_page_is_a_404_page()
    {
        var (response, body) = await Get("/portal/nothing-here");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Page not found", body);
    }

    [Fact]
    public async Task Api_routes_are_unchanged_by_the_portal()
    {
        var (health, healthBody) = await Get("/healthz", "application/json");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("application/json", health.Content.Headers.ContentType?.MediaType);
        Assert.Equal("ok", JsonNode.Parse(healthBody)!["status"]!.GetValue<string>());

        var (accounts, accountsBody) = await Get("/_emulator/accounts", "text/html");
        Assert.Equal("application/json", accounts.Content.Headers.ContentType?.MediaType);
        Assert.Equal("aif-test", JsonNode.Parse(accountsBody)!.AsArray()[0]!["name"]!.GetValue<string>());

        // A data-plane route under an account still answers JSON, not the portal.
        using var models = new HttpRequestMessage(HttpMethod.Get, "/aif-test/openai/v1/models");
        models.Headers.Add("api-key", EmulatorFixture.AccountKey);
        models.Headers.Accept.Add(MediaTypeWithQualityHeaderValue.Parse("text/html"));
        var modelsResponse = await _client.SendAsync(models, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, modelsResponse.StatusCode);
        Assert.Equal("application/json", modelsResponse.Content.Headers.ContentType?.MediaType);

        // The portal is GET-only: posting to / is not an API.
        var post = await _client.PostAsync("/", new StringContent("{}"), TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.OK, post.StatusCode);
    }
}
