using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.MicrosoftTenant;
using Aspire.Hosting.MicrosoftTenant.Emulator;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Fabric.Emulator.Tests;

/// <summary>
/// Real tokens from the tenant emulator — a person's code flow, an app's client credentials and a managed
/// identity — against the Fabric emulator with that tenant attached. Each must map to the workspace member
/// it was seeded as: 401 without a token, 403 for someone who is not a member, and the role decides writes.
/// </summary>
public sealed class AuthTests : IAsyncLifetime
{
    private const string TenantId = "11111111-2222-4333-8444-555555555555";
    private const string PowerBi = "https://analysis.windows.net/powerbi/api";
    private const string AppId = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string OtherAppId = "abababab-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string Secret = "local-only-secret";
    private const string WorkspaceId = "33333333-3333-4333-8333-333333333333";
    private const string MiClientId = "cccccccc-bbbb-4ccc-8ddd-eeeeeeeeeeee";
    private const string MiObjectId = "dddddddd-bbbb-4ccc-8ddd-eeeeeeeeeeee";

    private TestServer _tenant = null!;
    private WebApplicationFactory<Program> _fabric = null!;
    private MicrosoftTenantManagedIdentity _identity = null!;

    public async ValueTask InitializeAsync()
    {
        var tenant = DistributedApplication.CreateBuilder()
            .AddMicrosoftTenant("tangkraft.test", TenantId)
            .AddAppRegistration("KPI app", AppId, Secret)
            .AddAppRegistration("Stranger app", OtherAppId, Secret)
            .AddUser("anne.holm@tangkraft.test", "Anne Holm")
            .AddUser("bo.berg@tangkraft.test", "Bo Berg")
            .AddUser("carl.dahl@tangkraft.test", "Carl Dahl")
            .AddApiRegistration("Power BI Service", "00000009-0000-0000-c000-000000000000", PowerBi, ["Tenant.Read.All"],
                assignmentRequired: false, appIdUriAudience: true);
        _identity = tenant.AddManagedIdentity("kpi", MiClientId, MiObjectId);
        _tenant = await StartTenantAsync(tenant);

        var config = new JsonObject
        {
            ["workspaces"] = new JsonArray(new JsonObject
            {
                ["id"] = WorkspaceId,
                ["name"] = "Sales Analytics",
                ["members"] = new JsonArray(
                    Member("anne.holm@tangkraft.test", MicrosoftTenantState.ObjectIdFor("anne.holm@tangkraft.test"), "Admin", "User"),
                    Member("bo.berg@tangkraft.test", MicrosoftTenantState.ObjectIdFor("bo.berg@tangkraft.test"), "Viewer", "User"),
                    Member(AppId, null, "Member", "App"),
                    Member(MiClientId, MiObjectId, "Viewer", "App")),
            }),
        };
        var tenantHandler = _tenant.CreateHandler();
        _fabric = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("FABRIC_EMULATOR_JSON", config.ToJsonString());
            b.UseSetting("FABRIC_EMULATOR_TENANT_AUTHORITY", $"http://localhost/{TenantId}");
            b.ConfigureServices(s => s.AddHttpClient(TokenValidator.ClientName).ConfigurePrimaryHttpMessageHandler(() => tenantHandler));
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _fabric.DisposeAsync();
        _tenant.Dispose();
    }

    private static JsonObject Member(string principal, string? oid, string role, string kind) =>
        new() { ["principal"] = principal, ["objectId"] = oid, ["role"] = role, ["kind"] = kind };

    [Fact]
    public async Task Without_a_token_the_api_answers_401_with_a_bearer_challenge()
    {
        var response = await _fabric.CreateClient().GetAsync("/v1.0/myorg/groups");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.NotNull(response.Headers.WwwAuthenticate.FirstOrDefault());
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.NotNull((string?)body["error"]?["code"]);
    }

    [Fact]
    public async Task Mcp_without_a_token_points_the_client_at_the_tenant()
    {
        var client = _fabric.CreateClient();
        var response = await client.PostAsync("/mcp", new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("resource_metadata=", response.Headers.WwwAuthenticate.ToString());
        var metadata = await client.GetFromJsonAsync<JsonObject>("/.well-known/oauth-protected-resource");
        Assert.EndsWith("/mcp", (string?)metadata!["resource"]);
        Assert.Equal($"http://localhost/{TenantId}/v2.0", (string?)metadata["authorization_servers"]![0]);
    }

    [Fact]
    public async Task Mcp_lists_and_runs_microsofts_tools_for_a_member()
    {
        var client = Client(await ManagedIdentityTokenAsync());
        var list = await client.PostAsync("/mcp", new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"));
        var names = JsonNode.Parse(await list.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray().Select(t => (string?)t!["name"]).ToList();
        Assert.Contains("GetSemanticModelSchema", names);
        Assert.Contains("ExecuteQuery", names);
    }

    [Fact]
    public async Task A_token_for_another_audience_is_refused()
    {
        var token = await ClientCredentialsAsync(AppId, "https://graph.microsoft.com/.default", expectJwt: false);
        var response = await Client(token).GetAsync("/v1.0/myorg/groups");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task A_person_who_is_not_a_member_sees_no_workspaces_and_gets_403_on_the_workspace()
    {
        var client = Client(await UserTokenAsync("carl.dahl@tangkraft.test"));
        var groups = await client.GetFromJsonAsync<JsonObject>("/v1.0/myorg/groups");
        Assert.Empty(groups!["value"]!.AsArray());
        var response = await client.GetAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Sharing_a_model_lets_someone_query_it_and_project_workspaces_and_apps_are_made_through_the_api()
    {
        var admin = Client(await UserTokenAsync("anne.holm@tangkraft.test"));
        var carl = Client(await UserTokenAsync("carl.dahl@tangkraft.test"));
        var created = await admin.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets", new
        {
            name = "Margins",
            tables = new[] { new { name = "Sales", columns = new[] { new { name = "Amount", dataType = "Double" } } } },
        });
        var datasetId = (string)JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!;
        var query = new { queries = new[] { new { query = "EVALUATE ROW(\"n\", COUNTROWS(Sales))" } } };
        var queryUrl = $"/v1.0/myorg/datasets/{datasetId}/executeQueries";
        Assert.Equal(HttpStatusCode.Forbidden, (await carl.PostAsJsonAsync(queryUrl, query)).StatusCode);

        // Build on the model, not a role in its workspace: Carl may query the model, and still not the workspace.
        var users = $"/v1.0/myorg/groups/{WorkspaceId}/datasets/{datasetId}/users";
        Assert.Equal(HttpStatusCode.Forbidden, (await carl.PostAsJsonAsync(users, new { identifier = "carl.dahl@tangkraft.test", principalType = "User", datasetUserAccessRight = "ReadExplore" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync(users, new { identifier = "carl.dahl@tangkraft.test", principalType = "User", datasetUserAccessRight = "ReadExplore" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await carl.PostAsJsonAsync(queryUrl, query)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await carl.GetAsync($"/v1/workspaces/{WorkspaceId}/items")).StatusCode);
        var listed = await admin.GetFromJsonAsync<JsonObject>(users);
        Assert.Equal("ReadExplore", (string?)listed!["value"]![0]!["datasetUserAccessRight"]);
        Assert.Contains(datasetId, (await carl.GetStringAsync("/v1.0/myorg/datasets")));

        // Carl makes a project's workspace, is its Admin, gives Bo a role and publishes an app item in it.
        var ws = await carl.PostAsJsonAsync("/v1/workspaces", new { displayName = "Margins app-dev" });
        Assert.Equal(HttpStatusCode.Created, ws.StatusCode);
        var wsId = (string)JsonNode.Parse(await ws.Content.ReadAsStringAsync())!["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await carl.PostAsJsonAsync("/v1/workspaces", new { displayName = "Margins app-dev" })).StatusCode);
        var role = await carl.PostAsJsonAsync($"/v1/workspaces/{wsId}/roleAssignments", new { principal = new { id = "bo.berg@tangkraft.test", type = "User" }, role = "Contributor" });
        Assert.Equal(HttpStatusCode.Created, role.StatusCode);
        var bo = Client(await UserTokenAsync("bo.berg@tangkraft.test"));
        var app = await bo.PostAsJsonAsync($"/v1/workspaces/{wsId}/items", new { displayName = "Margins", type = "AppBackend", properties = new { url = "http://localhost/apps/margins/dev" } });
        Assert.Equal(HttpStatusCode.Created, app.StatusCode);
        var items = await carl.GetFromJsonAsync<JsonObject>($"/v1/workspaces/{wsId}/items?type=AppBackend");
        Assert.Equal("http://localhost/apps/margins/dev", (string?)items!["value"]![0]!["properties"]!["url"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/v1/workspaces/{wsId}")).StatusCode);   // Anne has no role there
    }

    [Fact]
    public async Task A_fabric_app_is_served_to_its_workspace_and_its_connector_queries_the_model_as_the_caller()
    {
        var anne = Client(await UserTokenAsync("anne.holm@tangkraft.test"));
        var bo = Client(await UserTokenAsync("bo.berg@tangkraft.test"));
        var carl = Client(await UserTokenAsync("carl.dahl@tangkraft.test"));

        // The owner's model, in the owner's workspace.
        var created = await anne.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets", new
        {
            name = "Sell-through",
            tables = new[] { new { name = "Sales", columns = new[] { new { name = "Store", dataType = "String" }, new { name = "Amount", dataType = "Double" } } } },
        });
        var modelId = (string)JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!;
        Assert.Equal(HttpStatusCode.OK, (await anne.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets/{modelId}/tables/Sales/rows",
            new { rows = new object[] { new { Store = "Aarhus", Amount = 120.0 }, new { Store = "Odense", Amount = 80.5 } } })).StatusCode);

        // Carl's project: its own workspace, an AppBackend item with a delegated semantic-model connector, deployed files.
        var ws = await carl.PostAsJsonAsync("/v1/workspaces", new { displayName = "Sell-through app-dev" });
        var wsId = (string)JsonNode.Parse(await ws.Content.ReadAsStringAsync())!["id"]!;
        var connector = new { name = "salesModel", type = "fabric-semanticmodel", config = new { workspaceId = WorkspaceId, itemId = modelId }, auth = new { type = "delegated" }, version = "1", operations = new[] { new { name = "executeQuery" } } };
        var item = await carl.PostAsJsonAsync($"/v1/workspaces/{wsId}/items", new { displayName = "Sell-through", type = "AppBackend", properties = new { stage = "dev", connectors = new[] { connector } } });
        var appId = (string)JsonNode.Parse(await item.Content.ReadAsStringAsync())!["id"]!;
        var files = new { files = new Dictionary<string, string> { ["index.html"] = "<!doctype html><title>Sell-through</title><script type=module src=\"./assets/app.js\"></script>", ["assets/app.js"] = "console.log(1)" }, commit = "abc1234def" };
        var deployed = await carl.PutAsJsonAsync($"/v1/workspaces/{wsId}/items/{appId}/content", files);
        Assert.Equal(HttpStatusCode.OK, deployed.StatusCode);
        var props = (await carl.GetFromJsonAsync<JsonObject>($"/v1/workspaces/{wsId}/items/{appId}"))!["properties"]!;
        Assert.NotNull((string?)props["deployedAt"]);
        Assert.Equal("abc1234def", (string?)props["commit"]);
        Assert.Equal("dev", (string?)props["stage"]);

        // Served to Carl (Admin there), with a single-page fallback; not to Bo, who has no role in the app's workspace.
        var page = await carl.GetAsync($"/apps/{appId}/");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<title>Sell-through</title>", await page.Content.ReadAsStringAsync());
        Assert.Equal("text/javascript", (await carl.GetAsync($"/apps/{appId}/assets/app.js")).Content.Headers.ContentType?.MediaType);
        Assert.Contains("Sell-through", await carl.GetStringAsync($"/apps/{appId}/stores/aarhus"));
        Assert.Equal(HttpStatusCode.NotFound, (await carl.GetAsync($"/apps/{appId}/assets/missing.js")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bo.GetAsync($"/apps/{appId}/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _fabric.CreateClient().GetAsync($"/apps/{appId}/")).StatusCode);

        // Delegated: Carl has no permission on the owner's model, so the connector refuses him and names Build.
        var url = $"/apps/{appId}/connectors/salesModel/executeQuery";
        var query = new { query = "EVALUATE SUMMARIZECOLUMNS(Sales[Store], \"Total\", SUM(Sales[Amount]))" };
        var denied = await carl.PostAsJsonAsync(url, query);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var deniedBody = JsonNode.Parse(await denied.Content.ReadAsStringAsync())!;
        Assert.Equal("error", (string?)deniedBody["status"]);
        Assert.Equal("api", (string?)deniedBody["error"]!["category"]);
        Assert.Contains("Build", (string?)deniedBody["error"]!["message"]);

        // Bo is a Viewer in the owner's workspace: he may read the model, but a Viewer has no Build either.
        Assert.Equal(HttpStatusCode.Created, (await carl.PostAsJsonAsync($"/v1/workspaces/{wsId}/roleAssignments", new { principal = new { id = "bo.berg@tangkraft.test", type = "User" }, role = "Viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bo.GetAsync($"/apps/{appId}/")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bo.PostAsJsonAsync(url, query)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bo.PutAsJsonAsync($"/v1/workspaces/{wsId}/items/{appId}/content", files)).StatusCode);

        // The owner grants Build (ReadExplore) on the model: now Carl gets rows, as columns and aligned arrays.
        Assert.Equal(HttpStatusCode.OK, (await anne.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets/{modelId}/users",
            new { identifier = "carl.dahl@tangkraft.test", principalType = "User", datasetUserAccessRight = "ReadExplore" })).StatusCode);
        var ok = await carl.PostAsJsonAsync(url, query);
        var okBody = JsonNode.Parse(await ok.Content.ReadAsStringAsync())!;
        Assert.True(ok.IsSuccessStatusCode, okBody.ToJsonString());
        Assert.Equal("success", (string?)okBody["status"]);
        var columns = okBody["table"]!["columns"]!.AsArray();
        Assert.Equal("Sales[Store]", (string?)columns[0]!["name"]);
        Assert.Equal("String", (string?)columns[0]!["dataType"]);
        Assert.Equal("[Total]", (string?)columns[1]!["name"]);
        var rows = okBody["table"]!["rows"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => (string?)r![0] == "Aarhus" && (double)r[1]! == 120.0);

        // A DAX error is a query error; an unknown connector and an unsigned call are api errors.
        var bad = JsonNode.Parse(await (await carl.PostAsJsonAsync(url, new { query = "EVALUATE Nope" })).Content.ReadAsStringAsync())!;
        Assert.Equal("query", (string?)bad["error"]!["category"]);
        Assert.Equal(HttpStatusCode.NotFound, (await carl.PostAsJsonAsync($"/apps/{appId}/connectors/other/executeQuery", query)).StatusCode);
        var anonymous = await _fabric.CreateClient().PostAsJsonAsync(url, query);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("error", (string?)JsonNode.Parse(await anonymous.Content.ReadAsStringAsync())!["status"]);
    }

    [Fact]
    public async Task An_app_that_is_not_a_member_gets_403()
    {
        var client = Client(await ClientCredentialsAsync(OtherAppId, PowerBi + "/.default"));
        var response = await client.GetAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Each_kind_of_token_maps_to_its_seeded_member_and_role()
    {
        var admin = Client(await UserTokenAsync("anne.holm@tangkraft.test"));
        var viewer = Client(await UserTokenAsync("bo.berg@tangkraft.test"));
        var app = Client(await ClientCredentialsAsync(AppId, PowerBi + "/.default"));
        var mi = Client(await ManagedIdentityTokenAsync());

        // The Admin creates a push dataset; the Member app writes rows; Viewers only read.
        var created = await admin.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets", new
        {
            name = "Orders",
            tables = new[] { new { name = "Orders", columns = new[] { new { name = "Amount", dataType = "Double" } } } },
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var datasetId = (string)JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!;
        var rowsUrl = $"/v1.0/myorg/groups/{WorkspaceId}/datasets/{datasetId}/tables/Orders/rows";
        var rows = new { rows = new[] { new { Amount = 10.0 }, new { Amount = 32.5 } } };

        Assert.Equal(HttpStatusCode.OK, (await app.PostAsJsonAsync(rowsUrl, rows)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(rowsUrl, rows)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await mi.PostAsJsonAsync(rowsUrl, rows)).StatusCode);

        foreach (var reader in new[] { viewer, mi, app, admin })
        {
            var response = await reader.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets/{datasetId}/executeQueries",
                new { queries = new[] { new { query = "EVALUATE ROW(\"total\", SUM(Orders[Amount]))" } } });
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, body);
            var row = JsonNode.Parse(body)!["results"]![0]!["tables"]![0]!["rows"]![0]!;
            Assert.Equal(42.5, (double)row["[total]"]!);
        }

        var impersonated = await admin.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets/{datasetId}/executeQueries",
            new { queries = new[] { new { query = "EVALUATE ROW(\"total\", SUM(Orders[Amount]))" } }, impersonatedUserName = "anders.berg@tangkraft.test" });
        Assert.Equal(HttpStatusCode.BadRequest, impersonated.StatusCode);
        Assert.Contains("row-level security", await impersonated.Content.ReadAsStringAsync());
    }

    // ------------------------------------------------------------------

    [Fact]
    public async Task On_an_apps_origin_an_app_gets_a_session_of_its_own_that_the_apis_never_accept()
    {
        const string Apps = "http://apps.localhost";
        await using var fabric = _fabric.WithWebHostBuilder(b =>
        {
            b.UseSetting("FABRIC_EMULATOR_PUBLIC_URL", "http://localhost");
            b.UseSetting("FABRIC_EMULATOR_APPS_URL", Apps);
        });
        HttpClient Bearer(string token) { var c = fabric.CreateClient(); c.DefaultRequestHeaders.Authorization = new("Bearer", token); return c; }
        var anne = Bearer(await UserTokenAsync("anne.holm@tangkraft.test"));
        var carl = Bearer(await UserTokenAsync("carl.dahl@tangkraft.test"));

        var created = await anne.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets", new
        {
            name = "Sell-through",
            tables = new[] { new { name = "Sales", columns = new[] { new { name = "Store", dataType = "String" }, new { name = "Amount", dataType = "Double" } } } },
        });
        var modelId = (string)JsonNode.Parse(await created.Content.ReadAsStringAsync())!["id"]!;
        var ws = await carl.PostAsJsonAsync("/v1/workspaces", new { displayName = "Isolated app-dev" });
        var wsId = (string)JsonNode.Parse(await ws.Content.ReadAsStringAsync())!["id"]!;
        var connector = new { name = "salesModel", type = "fabric-semanticmodel", config = new { workspaceId = WorkspaceId, itemId = modelId }, auth = new { type = "delegated" } };
        var item = await carl.PostAsJsonAsync($"/v1/workspaces/{wsId}/items", new { displayName = "Isolated", type = "AppBackend", properties = new { connectors = new[] { connector } } });
        var appId = (string)JsonNode.Parse(await item.Content.ReadAsStringAsync())!["id"]!;
        Assert.Equal(HttpStatusCode.OK, (await carl.PutAsJsonAsync($"/v1/workspaces/{wsId}/items/{appId}/content", new { files = new Dictionary<string, string> { ["index.html"] = "<title>Isolated</title>" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await anne.PostAsJsonAsync($"/v1.0/myorg/groups/{WorkspaceId}/datasets/{modelId}/users",
            new { identifier = "carl.dahl@tangkraft.test", principalType = "User", datasetUserAccessRight = "ReadExplore" })).StatusCode);

        // Portal sessions for Carl and for Anne (Admin on the model's workspace), as the sign-in would make them.
        string PortalCookie(string email)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            fabric.Services.GetRequiredService<Sessions>().SignIn(http, new Caller(MicrosoftTenantState.ObjectIdFor(email), email, null, email));
            return http.Response.Headers.SetCookie.ToString().Split(';')[0];
        }
        var carlPortal = PortalCookie("carl.dahl@tangkraft.test");
        var annePortal = PortalCookie("anne.holm@tangkraft.test");
        var raw = fabric.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        Task<HttpResponseMessage> Send(HttpMethod method, string url, string? cookie, string? host = null, string? site = null, string mode = "cors", object? json = null)
        {
            var r = new HttpRequestMessage(method, url);
            if (cookie is not null) r.Headers.Add("Cookie", cookie);
            if (host is not null) r.Headers.Host = host;
            if (site is not null) { r.Headers.Add("Sec-Fetch-Site", site); r.Headers.Add("Sec-Fetch-Mode", mode); }
            if (json is not null) r.Content = JsonContent.Create(json);
            return raw.SendAsync(r);
        }

        // The portal hands over to the apps origin with a one-time code; the app is never served next to the portal session.
        var handoff = await Send(HttpMethod.Get, $"/apps/{appId}/", carlPortal, site: "same-origin", mode: "navigate");
        Assert.Equal(HttpStatusCode.Redirect, handoff.StatusCode);
        var to = handoff.Headers.Location!.ToString();
        Assert.StartsWith($"{Apps}/apps/_session?code=", to);
        var redeem = new Uri(to).PathAndQuery;
        var redeemed = await Send(HttpMethod.Get, redeem, null, host: "apps.localhost");
        Assert.Equal(HttpStatusCode.Redirect, redeemed.StatusCode);
        Assert.Equal($"/apps/{appId}/", redeemed.Headers.Location!.ToString());
        var appCookie = redeemed.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(Sessions.AppCookie)).Split(';')[0];
        var again = await Send(HttpMethod.Get, redeem, null, host: "apps.localhost");
        Assert.False(again.Headers.Contains("Set-Cookie"));   // a code works once
        Assert.Equal($"http://localhost/apps/{appId}/", again.Headers.Location!.ToString());

        // On the apps origin: the app and its connector, as Carl.
        var page = await Send(HttpMethod.Get, $"/apps/{appId}/", appCookie, host: "apps.localhost");
        Assert.Contains("<title>Isolated</title>", await page.Content.ReadAsStringAsync());
        var query = new { query = "EVALUATE Sales" };
        var ok = await Send(HttpMethod.Post, $"/apps/{appId}/connectors/salesModel/executeQuery", appCookie, host: "apps.localhost", site: "same-origin", json: query);
        Assert.Equal("success", (string?)JsonNode.Parse(await ok.Content.ReadAsStringAsync())!["status"]);
        Assert.Equal(HttpStatusCode.Redirect, (await Send(HttpMethod.Get, $"/apps/{appId}/", null, host: "apps.localhost")).StatusCode);   // no session: back to the portal

        // Nothing but the apps there: no portal, no API, no MCP — not even with the app session.
        var grant = new { identifier = "bo.berg@tangkraft.test", principalType = "User", datasetUserAccessRight = "ReadExplore" };
        var users = $"/v1.0/myorg/groups/{WorkspaceId}/datasets/{modelId}/users";
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, users, appCookie, host: "apps.localhost", site: "same-origin", json: grant)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Get, "/home", appCookie, host: "apps.localhost")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "/mcp", appCookie, host: "apps.localhost", json: new { })).StatusCode);
        // The app session is no key to the portal's API either.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, users, appCookie, site: "same-site", json: grant)).StatusCode);

        // An app's script calling the portal's API from its sibling origin with the admin's cookie is refused; the portal itself is not.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, users, annePortal, site: "same-site", json: grant)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Post, users, annePortal, site: "cross-site", mode: "navigate", json: grant)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, users, annePortal, site: "same-origin", json: grant)).StatusCode);
    }

    private HttpClient Client(string token)
    {
        var client = _fabric.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private async Task<string> UserTokenAsync(string email)
    {
        var client = _tenant.CreateClient();
        var authorize = $"/{TenantId}/oauth2/v2.0/authorize?client_id={AppId}&response_type=code"
            + $"&redirect_uri={Uri.EscapeDataString("http://localhost/cb")}"
            + $"&scope={Uri.EscapeDataString($"openid {PowerBi}/Dataset.Read.All")}";
        var submit = await client.PostAsync(authorize, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["subject"] = MicrosoftTenantState.ObjectIdFor(email),
        }));
        var location = submit.Headers.Location?.ToString() ?? throw new InvalidOperationException("No redirect from authorize.");
        var code = location.Split("code=")[1].Split('&')[0];
        return await TokenAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = AppId,
            ["client_secret"] = Secret,
            ["code"] = Uri.UnescapeDataString(code),
            ["redirect_uri"] = "http://localhost/cb",
        });
    }

    private async Task<string> ClientCredentialsAsync(string clientId, string scope, bool expectJwt = true)
    {
        var token = await TokenAsync(new()
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = Secret,
            ["scope"] = scope,
        });
        Assert.Equal(expectJwt, token.Contains('.'));
        return token;
    }

    private async Task<string> ManagedIdentityTokenAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/msi/token?resource={Uri.EscapeDataString(PowerBi)}&api-version=2019-08-01");
        request.Headers.Add("X-IDENTITY-HEADER", _identity.IdentityHeader);
        var response = await _tenant.CreateClient().SendAsync(request);
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.True(response.IsSuccessStatusCode, body.ToJsonString());
        return (string)body["access_token"]!;
    }

    private async Task<string> TokenAsync(Dictionary<string, string> form)
    {
        var response = await _tenant.CreateClient().PostAsync($"/{TenantId}/oauth2/v2.0/token", new FormUrlEncodedContent(form));
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.True(response.IsSuccessStatusCode, body.ToJsonString());
        return (string)body["access_token"]!;
    }

    private static async Task<TestServer> StartTenantAsync(IResourceBuilder<MicrosoftTenantResource> tenant)
    {
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run));
        foreach (var callback in tenant.Resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
            await callback.Callback(context);
        var environment = new Dictionary<string, string?>();
        foreach (var (key, value) in context.EnvironmentVariables)
            environment[key] = value switch { string s => s, IValueProvider p => await p.GetValueAsync(), _ => value?.ToString() };

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(environment);
        builder.Services.AddMicrosoftTenantEmulator(builder.Configuration);
        var app = builder.Build();
        app.MapMicrosoftTenantEmulator();
        await app.StartAsync();
        return app.GetTestServer();
    }
}
