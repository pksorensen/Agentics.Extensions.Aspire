using System.Net;
using System.Text.Json.Nodes;
using Aspire.Hosting.OpenAIOrganization.Emulator;
using static OpenAIOrganization.Emulator.Tests.Emulator;

namespace OpenAIOrganization.Emulator.Tests;

/// <summary>The organisation Admin API, one test per measured behaviour (openai-live-measurements.md, 2026-12-13).</summary>
public sealed class AdminApiTests
{
    private static readonly object Usd1Cent = new { currency = "USD", interval = "month", threshold_amount = 1 };

    [Fact]
    public async Task Project_create_returns_the_measured_shape_and_keeps_its_residency()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, "/projects", new { name = "aipp-tangkraft-openai", geography = "EU" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var id = (string)json["id"]!;
        Assert.StartsWith("proj_", id);
        Assert.Equal("organization.project", (string?)json["object"]);
        Assert.Equal("active", (string?)json["status"]);
        Assert.Null(json["archived_at"]);
        Assert.Equal("EU", (string?)json["residency"]);
        var (_, again) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{id}"));
        Assert.Equal("EU", (string?)again["residency"]);
        var (_, plain) = await emu.SendJson(Admin(HttpMethod.Post, "/projects", new { name = "aipp-plain" }));
        Assert.Equal("GLOBAL", (string?)plain["residency"]);
    }

    [Fact]
    public async Task New_project_is_readable_by_id_at_once_but_listed_only_after_the_lag()
    {
        using var emu = new Emulator(new OpenAIBehaviour(ProjectListLagMs: 5_700));
        var (_, json) = await emu.SendJson(Admin(HttpMethod.Post, "/projects", new { name = "aipp-lagging" }));
        var id = (string)json["id"]!;
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Admin(HttpMethod.Get, $"/projects/{id}"))).Response.StatusCode);
        async Task<bool> Listed() => (await emu.SendJson(Admin(HttpMethod.Get, "/projects?limit=100"))).Json["data"]!.AsArray().Any(p => (string?)p!["id"] == id);
        Assert.False(await Listed());
        emu.Time.Advance(TimeSpan.FromSeconds(6));
        Assert.True(await Listed());
    }

    [Fact]
    public async Task Projects_are_archive_only_and_delete_is_an_unknown_route()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Admin(HttpMethod.Post, "/projects", new { name = "aipp-doomed" }));
        var id = (string)json["id"]!;
        var (deleted, deletedJson) = await emu.SendJson(Admin(HttpMethod.Delete, $"/projects/{id}"));
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
        Assert.StartsWith("Invalid URL (DELETE", (string?)Error(deletedJson)["message"]);

        var (archived, archivedJson) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{id}/archive"));
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        Assert.Equal("archived", (string?)archivedJson["status"]);
        Assert.NotNull(archivedJson["archived_at"]);
        var listed = (await emu.SendJson(Admin(HttpMethod.Get, "/projects"))).Json["data"]!.AsArray();
        Assert.DoesNotContain(listed, p => (string?)p!["id"] == id);
        var withArchived = (await emu.SendJson(Admin(HttpMethod.Get, "/projects?include_archived=true"))).Json["data"]!.AsArray();
        Assert.Contains(withArchived, p => (string?)p!["id"] == id);
    }

    [Fact]
    public async Task Archived_project_refuses_writes_with_project_archived_and_its_keys_stop()
    {
        using var emu = new Emulator();
        var (_, json) = await emu.SendJson(Admin(HttpMethod.Post, "/projects", new { name = "aipp-archive" }));
        var id = (string)json["id"]!;
        var (_, _, key) = await emu.ServiceAccount(id);
        await emu.Send(Admin(HttpMethod.Post, $"/projects/{id}/archive"));
        var (response, error) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{id}/service_accounts", new { name = "late" }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("project_archived", (string?)Error(error)["code"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), key))).Response.StatusCode);
    }

    [Fact]
    public async Task Service_account_create_returns_the_key_value_once_and_never_again()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/service_accounts", new { name = "aipp-pool-1" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("user-", (string?)json["id"]);
        Assert.Equal("organization.project.service_account", (string?)json["object"]);
        Assert.Equal("member", (string?)json["role"]);
        var apiKey = json["api_key"]!.AsObject();
        Assert.Equal("organization.project.service_account.api_key", (string?)apiKey["object"]);
        Assert.StartsWith("key_", (string?)apiKey["id"]);
        var value = (string)apiKey["value"]!;
        Assert.StartsWith("sk-svcacct-", value);

        var (_, keys) = await emu.Send(Admin(HttpMethod.Get, $"/projects/{ProjectId}/api_keys"));
        var (_, one) = await emu.Send(Admin(HttpMethod.Get, $"/projects/{ProjectId}/api_keys/{apiKey["id"]}"));
        var (_, accounts) = await emu.Send(Admin(HttpMethod.Get, $"/projects/{ProjectId}/service_accounts"));
        Assert.DoesNotContain(value, keys);
        Assert.DoesNotContain(value, one);
        Assert.DoesNotContain(value, accounts);
        var listed = JsonNode.Parse(one)!;
        Assert.Equal("organization.project.api_key", (string?)listed["object"]);
        Assert.Equal("service_account", (string?)listed["owner"]!["type"]);
        Assert.Equal("active", (string?)listed["owner_project_access"]);
    }

    [Fact]
    public async Task Service_account_delete_answers_the_deleted_object()
    {
        using var emu = new Emulator();
        var (account, _, key) = await emu.ServiceAccount();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Delete, $"/projects/{ProjectId}/service_accounts/{account}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("organization.project.service_account.deleted", (string?)json["object"]);
        Assert.True((bool)json["deleted"]!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await emu.Send(Post("/v1/chat/completions", Chat("hej"), key))).Response.StatusCode);
    }

    [Fact]
    public async Task Api_key_delete_answers_deleted_and_a_get_after_is_404_object_not_found()
    {
        using var emu = new Emulator();
        var (_, keyId, _) = await emu.ServiceAccount();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Delete, $"/projects/{ProjectId}/api_keys/{keyId}"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("organization.project.api_key.deleted", (string?)json["object"]);
        Assert.True((bool)json["deleted"]!);
        var (get, getJson) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/api_keys/{keyId}"));
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        var error = Error(getJson);
        Assert.Equal("object_not_found", (string?)error["code"]);
        Assert.Equal($"No API Key found with ID '{keyId}'.", (string?)error["message"]);
        // The service account stays.
        Assert.Single((await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/service_accounts"))).Json["data"]!.AsArray());
    }

    [Fact]
    public async Task Spend_limit_currency_must_be_uppercase_USD_lowercase_is_400_invalid_value()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/service_accounts",
            new { name = "lower", spend_limit = new { currency = "usd", interval = "month", threshold_amount = 100 } }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = Error(json);
        Assert.Equal("invalid_value", (string?)error["code"]);
        Assert.Equal("spend_limit.currency", (string?)error["param"]);
        Assert.Equal("Invalid value: 'usd'. Value must be 'USD'.", (string?)error["message"]);
    }

    [Fact]
    public async Task Spend_limit_threshold_is_whole_cents_and_echoes_enforcement_inactive()
    {
        using var emu = new Emulator();
        var (fraction, _) = await emu.Send(Admin(HttpMethod.Post, $"/projects/{ProjectId}/service_accounts",
            new { name = "fraction", spend_limit = new { currency = "USD", interval = "month", threshold_amount = 1.5 } }));
        Assert.Equal(HttpStatusCode.BadRequest, fraction.StatusCode);

        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/service_accounts", new { name = "cent", spend_limit = Usd1Cent }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var limit = json["api_key"]!["spend_limit"]!;
        Assert.Equal("USD", (string?)limit["currency"]);
        Assert.Equal("month", (string?)limit["interval"]);
        Assert.Equal(1, (int)limit["threshold_amount"]!);
        Assert.Equal("inactive", (string?)limit["enforcement"]!["status"]);

        // The key update takes a new limit, and null clears it.
        var keyId = (string)json["api_key"]!["id"]!;
        var (_, raised) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/api_keys/{keyId}",
            new { spend_limit = new { currency = "USD", interval = "month", threshold_amount = 500 } }));
        Assert.Equal(500, (int)raised["spend_limit"]!["threshold_amount"]!);
        var (_, cleared) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/api_keys/{keyId}", new JsonObject { ["spend_limit"] = null }));
        Assert.Null(cleared["spend_limit"]);
    }

    [Fact]
    public async Task Model_permissions_unset_is_404_object_not_found()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/model_permissions"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var error = Error(json);
        Assert.Equal("object_not_found", (string?)error["code"]);
        Assert.Equal($"No model permissions found for project '{ProjectId}'.", (string?)error["message"]);
        var (set, setJson) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/model_permissions", new { mode = "allow_list", model_ids = new[] { "gpt-6.1-terra" } }));
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal("project.model_permissions", (string?)setJson["object"]);
        Assert.Equal("allow_list", (string?)setJson["mode"]);
    }

    [Fact]
    public async Task Allow_list_reaches_only_keys_minted_after_it_while_models_is_filtered_for_all()
    {
        using var emu = new Emulator();
        var (_, _, before) = await emu.ServiceAccount(name: "before");
        await emu.Send(Admin(HttpMethod.Post, $"/projects/{ProjectId}/model_permissions", new { mode = "allow_list", model_ids = new[] { "gpt-6.1-terra" } }));
        var (_, _, after) = await emu.ServiceAccount(name: "after");

        // The key minted before keeps reaching sol (measured for 80 s and more).
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej", "gpt-6.2-sol"), before))).Response.StatusCode);
        // The key minted after is refused, naming the project.
        var (response, json) = await emu.SendJson(Post("/v1/chat/completions", Chat("hej", "gpt-6.2-sol"), after));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = Error(json);
        Assert.Equal("model_not_found", (string?)error["code"]);
        Assert.Equal($"Project `{ProjectId}` does not have access to model `gpt-6.2-sol`", (string?)error["message"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await emu.Send(Post("/v1/responses", new { model = "gpt-6.2-sol", input = "hej" }, after))).Response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await emu.Send(Post("/v1/chat/completions", Chat("hej", "gpt-6.1-terra"), after))).Response.StatusCode);

        // /v1/models is filtered at once, for both.
        foreach (var key in new[] { before, after })
        {
            var ids = (await emu.SendJson(Request(HttpMethod.Get, "/v1/models", bearer: key))).Json["data"]!.AsArray().Select(m => (string)m!["id"]!);
            Assert.Equal(["gpt-6.1-terra"], ids);
        }
    }

    [Fact]
    public async Task Allow_list_can_be_made_to_reach_existing_keys()
    {
        using var emu = new Emulator(new OpenAIBehaviour(AllowListReachesExistingKeys: true));
        var (_, _, before) = await emu.ServiceAccount(name: "before");
        await emu.Send(Admin(HttpMethod.Post, $"/projects/{ProjectId}/model_permissions", new { mode = "allow_list", model_ids = new[] { "gpt-6.1-terra" } }));
        Assert.Equal(HttpStatusCode.Forbidden, (await emu.Send(Post("/v1/chat/completions", Chat("hej", "gpt-6.2-sol"), before))).Response.StatusCode);
    }

    [Fact]
    public async Task Rate_limit_above_the_organisation_limit_is_400_organization_rate_limit_exceeded()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProjectId}/rate_limits/rl-gpt-6.1-terra", new { max_requests_per_1_minute = 6000 }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = Error(json);
        Assert.Equal("organization_rate_limit_exceeded", (string?)error["code"]);
        Assert.Null(error["param"]);
        Assert.Equal("The max_requests_per_1_minute for rl-gpt-6.1-terra cannot exceed the organization rate limit of 5000.0", (string?)error["message"]);
    }

    [Fact]
    public async Task Rate_limits_list_the_measured_entry_and_only_allowed_models_under_an_allow_list()
    {
        using var emu = new Emulator();
        var (_, all) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/rate_limits"));
        var terra = all["data"]!.AsArray().Single(r => (string?)r!["model"] == "gpt-6.1-terra")!;
        Assert.Equal("rl-gpt-6.1-terra", (string?)terra["id"]);
        Assert.Equal("project.rate_limit", (string?)terra["object"]);
        Assert.Equal(5000, (int)terra["max_requests_per_1_minute"]!);
        Assert.Equal(1_000_000, (int)terra["max_tokens_per_1_minute"]!);
        Assert.Equal(1_350_000, (int)terra["batch_1_day_max_input_tokens"]!);
        Assert.Equal(50_000, (int)terra["max_images_per_1_minute"]!);

        await emu.Send(Admin(HttpMethod.Post, $"/projects/{ProjectId}/model_permissions", new { mode = "allow_list", model_ids = new[] { "gpt-6.1-terra" } }));
        var (_, allowed) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/rate_limits"));
        Assert.Equal(["gpt-6.1-terra"], allowed["data"]!.AsArray().Select(r => (string)r!["model"]!));
    }

    [Fact]
    public async Task Admin_api_refuses_a_project_key_with_401_invalid_api_key()
    {
        using var emu = new Emulator();
        var (response, json) = await emu.SendJson(Request(HttpMethod.Get, "/v1/organization/projects", bearer: ProjectKey));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("invalid_api_key", (string?)Error(json)["code"]);
    }

    [Fact]
    public async Task Writes_to_a_protected_project_are_flagged_and_logged()
    {
        using var emu = new Emulator();
        var (response, _) = await emu.Send(Admin(HttpMethod.Post, $"/projects/{ProtectedId}/service_accounts", new { name = "should-not" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await emu.Send(Admin(HttpMethod.Get, $"/projects/{ProtectedId}/api_keys"));
        var (_, writes) = await emu.Send(Request(HttpMethod.Get, "/_emulator/protected-writes", bearer: null));
        var list = JsonNode.Parse(writes)!.AsArray();
        var write = Assert.Single(list);
        Assert.Equal(ProtectedId, (string?)write!["projectId"]);
        Assert.Equal("POST", (string?)write["method"]);
        Assert.False((bool)write["refused"]!);
    }

    [Fact]
    public async Task Writes_to_a_protected_project_are_refused_when_configured()
    {
        using var emu = new Emulator(new OpenAIBehaviour(RefuseProtectedWrites: true));
        var (response, json) = await emu.SendJson(Admin(HttpMethod.Post, $"/projects/{ProtectedId}/archive"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("protected_project", (string?)Error(json)["code"]);
        Assert.Null(emu.State.Projects[ProtectedId].ArchivedAt);
        Assert.True(emu.State.ProtectedWrites.Single().Refused);
    }

    [Fact]
    public async Task Lists_page_with_after_and_has_more()
    {
        using var emu = new Emulator();
        for (var i = 0; i < 3; i++) await emu.ServiceAccount(name: $"sa-{i}");
        var (_, first) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/service_accounts?limit=2"));
        Assert.True((bool)first["has_more"]!);
        var (_, second) = await emu.SendJson(Admin(HttpMethod.Get, $"/projects/{ProjectId}/service_accounts?limit=2&after={first["last_id"]}"));
        Assert.False((bool)second["has_more"]!);
        Assert.Single(second["data"]!.AsArray());
    }

    [Fact]
    public async Task Organisation_survives_a_restart_from_its_data_directory()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "state-" + Guid.NewGuid().ToString("N"));
        try
        {
            string key;
            using (var emu = new Emulator(dataDir: dir))
                (_, _, key) = await emu.ServiceAccount();
            using var again = new Emulator(dataDir: dir);
            Assert.Equal(HttpStatusCode.OK, (await again.Send(Post("/v1/chat/completions", Chat("hej"), key))).Response.StatusCode);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
