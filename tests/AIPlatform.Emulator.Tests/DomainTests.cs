using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static AIPlatform.Emulator.Tests.PlatformFixture;

namespace AIPlatform.Emulator.Tests;

/// <summary>The domain extensions of port contract P§4.6-P§4.11 on fictional Tangkraft data.</summary>
[Collection(nameof(PlatformCollection))]
public sealed class DomainTests(PlatformFixture fixture)
{
    private const string Ida = "ida.vestergaard@tangkraft.test";

    /// <summary>The fixture's platform plus departments, profiles, a catalogue, seed activity and two seeded projects.</summary>
    private static string DomainSeed(long tinyMonth = 5_000_000)
    {
        var root = JsonNode.Parse(Seed())!.AsObject();
        root["users"] = JsonNode.Parse($$"""
            [ { "username": "{{Mikkel}}", "name": "Mikkel Lund", "admin": false, "department": "service", "jobTitle": "Service engineer", "site": "Esbjerg" },
              { "username": "{{Anders}}", "name": "Anders Berg", "admin": true, "department": "it", "jobTitle": "Platform owner" },
              { "username": "{{Ida}}", "name": "Ida Vestergaard", "admin": false } ]
            """);
        root["tiers"]!["capped"] = JsonNode.Parse($$"""{ "tokensPerMinute": 200000, "tokensPerMonth": {{tinyMonth}} }""");
        root["departments"] = JsonNode.Parse("""[ { "key": "service", "name": "Service" }, { "key": "it", "name": "IT" } ]""");
        root["catalogue"] = JsonNode.Parse("""
            {
              "blueprints": [ { "id": "fleet-dashboard", "name": "Fleet dashboard", "description": "A dashboard on fleet data.",
                                "youGet": ["A web app", "A data snapshot"], "suggestedPrompt": "Build a fleet dashboard." } ],
              "initiatives": [
                { "id": "fleet-radar", "name": "Fleet Radar", "department": "service", "origin": "wish", "blueprintId": "fleet-dashboard", "projectId": "fleet-radar" },
                { "id": "turbine-log", "name": "Turbine log", "department": "service", "origin": "wish", "projects": ["turbine-log"] },
                { "id": "intranet-search", "name": "Intranet search", "companyWide": true, "builtin": true, "href": "https://intranet.tangkraft.test" } ],
              "dataProducts": [
                { "id": "fleet", "name": "Fleet", "kind": "dataset", "owner": "service", "description": "Every turbine.", "sensitivity": "internal",
                  "access": "requestable", "tags": ["gold-report"], "ownerUsernames": ["mikkel.lund@tangkraft.test"],
                  "snapshot": "snapshots/fleet.json", "jsGlobal": "FLEET" },
                { "id": "weather", "name": "Weather", "kind": "dataset", "owner": "it", "access": "granted", "snapshot": "snapshots/weather.json" } ],
              "rules": [ { "id": "gold-report", "title": "Gold report", "text": "Numbers in a gold report are checked by finance." } ],
              "stageByStatus": { "Trial": "pilot", "Live": "production" }
            }
            """);
        root["seedActivity"] = JsonNode.Parse("""
            [ { "text": "Tangkraft opened its AI platform.", "hoursAgo": 48 },
              { "text": "Turbine log got its first data.", "project": "turbine-log", "hoursAgo": 5, "link": "#/projects/turbine-log" } ]
            """);
        root["seedProjects"] = JsonNode.Parse($$"""
            [ { "id": "turbine-log", "displayName": "Turbine log", "tier": "capped", "owner": "{{Anders}}", "members": ["{{Mikkel}}"],
                "attributes": { "department": "service", "purpose": "Read turbine logs.", "status": "Trial" },
                "apps": [ { "id": "codex", "stage": "dev" } ], "dataProducts": ["fleet"],
                "display": { "liveTokensPerMinute": 2200, "lastActiveHoursAgo": 27 },
                "seedUsage": [ { "app": "codex", "stage": "dev", "developer": "{{Anders}}", "platformModel": "chat-eu", "days": 30,
                                 "dailyInputTokens": 1000000, "dailyOutputTokens": 200000, "dailyRequests": 40, "cachedRatio": 0.5, "randomSeed": 7 } ] },
              { "id": "it-only", "displayName": "IT only", "owner": "{{Anders}}", "attributes": { "department": "it" } } ]
            """);
        return root.ToJsonString();
    }

    private (WebApplicationFactory<Program> Factory, HttpClient Client, string DataDir) Platform(string? seed = null, string? dataDir = null)
    {
        dataDir ??= NewDataDir();
        Directory.CreateDirectory(Path.Combine(dataDir, "snapshots"));
        File.WriteAllText(Path.Combine(dataDir, "snapshots", "fleet.json"), """{"turbines":[{"id":"T-1"}]}""");
        File.WriteAllText(Path.Combine(dataDir, "snapshots", "weather.json"), """{"wind":12}""");
        var factory = fixture.CreatePlatform(seed ?? DomainSeed(), dataDir);
        return (factory, factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }), dataDir);
    }

    private static List<string> Endpoints(JsonNode doc) =>
        doc["extensions"]!["agentics"]!["endpoints"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();

    [Fact]
    public async Task A_plain_platform_keeps_its_bodies_and_serves_no_catalogue()
    {
        var mikkel = await TokenAsync(fixture.Client, Mikkel);
        var me = await SendAsync(fixture.Client, HttpMethod.Get, "/api/v1/me", mikkel);
        Assert.False(me.Body!.AsObject().ContainsKey("extensions"));
        await SendAsync(fixture.Client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "plain-one", displayName = "Plain one" });
        var project = await SendAsync(fixture.Client, HttpMethod.Get, "/api/v1/projects/plain-one", mikkel);
        Assert.False(project.Body!.AsObject().ContainsKey("extensions"));

        var endpoints = Endpoints((await SendAsync(fixture.Client, HttpMethod.Get, "/.well-known/ai-platform")).Body!);
        Assert.Contains("directory", endpoints);
        Assert.Contains("usage", endpoints);
        Assert.DoesNotContain("initiatives", endpoints);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fixture.Client, HttpMethod.Get, "/x/agentics/initiatives", mikkel)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(fixture.Client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.json", mikkel)).Status);
    }

    [Fact]
    public async Task Project_attributes_and_members_follow_the_owner()
    {
        var (factory, client, _) = Platform();
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var ida = await TokenAsync(client, Ida);

        var stranger = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new
        {
            id = "nope", displayName = "Nope", extensions = new Dictionary<string, object> { ["agentics.project"] = new { members = new[] { "nobody@tangkraft.test" } } },
        });
        Assert.Equal((HttpStatusCode)422, stranger.Status);
        Assert.Equal("unknown_user", stranger.Body!["code"]!.GetValue<string>());

        var created = await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new
        {
            id = "fleet-radar", displayName = "Fleet Radar",
            extensions = new Dictionary<string, object>
            {
                ["agentics.project"] = new { department = "service", purpose = "See the fleet.", riskLevel = "Limited", humanApproval = true,
                    blueprintId = "fleet-dashboard", initiativeId = "fleet-radar", owner = "evil@x.test", members = new[] { Ida } },
            },
        });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var member = created.Body!["extensions"]!["agentics.project"]!;
        Assert.Equal("service", member["department"]!.GetValue<string>());
        Assert.Equal(Mikkel, member["owner"]!.GetValue<string>());
        Assert.Equal("Build a fleet dashboard.", member["suggestedPrompt"]!.GetValue<string>()); // from the blueprint
        Assert.Null(member["repo"]);
        Assert.False(member.AsObject().ContainsKey("unknown"));
        Assert.Contains(created.Body!["members"]!.AsArray(), m => m!["username"]!.GetValue<string>() == Ida);

        var list = await SendAsync(client, HttpMethod.Get, "/api/v1/projects", ida);
        var summary = list.Body!["projects"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "fleet-radar")!["extensions"]!["agentics.project"]!;
        Assert.False(summary.AsObject().ContainsKey("purpose"));
        Assert.False(summary.AsObject().ContainsKey("suggestedPrompt"));
        Assert.Equal("Limited", summary["riskLevel"]!.GetValue<string>());

        // Only the owner (or an admin) changes attributes; merge semantics, null removes, unknown values are flagged.
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, "/x/agentics/projects/fleet-radar/attributes", ida, new { status = "Live" })).Status);
        var merged = await SendAsync(client, HttpMethod.Put, "/x/agentics/projects/fleet-radar/attributes", mikkel,
            new Dictionary<string, object?> { ["status"] = "Trial", ["riskLevel"] = null, ["department"] = "marketing" });
        Assert.Equal(HttpStatusCode.OK, merged.Status);
        Assert.Equal("Trial", merged.Body!["status"]!.GetValue<string>());
        Assert.Equal("See the fleet.", merged.Body!["purpose"]!.GetValue<string>());
        Assert.False(merged.Body!.AsObject().ContainsKey("riskLevel"));
        Assert.Equal("""["department"]""", merged.Body!["unknown"]!.ToJsonString());

        // Members: 201 new, 200 existing, 422 unknown, 409 owner, 204 delete that revokes the person's keys.
        var put = await SendAsync(client, HttpMethod.Put, $"/x/agentics/projects/fleet-radar/members/{Anders}", mikkel, new { membership = "member" });
        Assert.Equal(HttpStatusCode.Created, put.Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Put, $"/x/agentics/projects/fleet-radar/members/{Anders}", mikkel, new { membership = "member" })).Status);
        var unknown = await SendAsync(client, HttpMethod.Put, "/x/agentics/projects/fleet-radar/members/nobody@tangkraft.test", mikkel, new { });
        Assert.Equal("unknown_user", unknown.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Put, $"/x/agentics/projects/fleet-radar/members/{Anders}", ida, new { })).Status);
        var owner = await SendAsync(client, HttpMethod.Delete, $"/x/agentics/projects/fleet-radar/members/{Mikkel}", mikkel);
        Assert.Equal(HttpStatusCode.Conflict, owner.Status);
        Assert.Equal("owner_cannot_be_removed", owner.Body!["code"]!.GetValue<string>());

        var (_, idaKey, _) = await RegisterAsync(client, ida, "fleet-radar", "ida-app");
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(client, idaKey, "chat")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Delete, $"/x/agentics/projects/fleet-radar/members/{Ida}", mikkel)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChatAsync(client, idaKey, "chat")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/api/v1/projects/fleet-radar", ida)).Status);

        var kinds = factory.Services.GetRequiredService<PlatformStore>().ActivitySnapshot().Select(a => a.Kind).ToList();
        Assert.Contains("project.created", kinds);
        Assert.Contains("member.added", kinds);
        Assert.Contains("member.removed", kinds);
    }

    [Fact]
    public async Task Directory_and_me_carry_the_profile()
    {
        var (factory, client, _) = Platform();
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var me = await SendAsync(client, HttpMethod.Get, "/api/v1/me", mikkel);
        var profile = me.Body!["extensions"]!["agentics.profile"]!;
        Assert.Equal("Service engineer", profile["jobTitle"]!.GetValue<string>());
        Assert.Equal("""{"key":"service","name":"Service"}""", profile["department"]!.ToJsonString());
        Assert.Equal("Esbjerg", profile["site"]!.GetValue<string>());
        Assert.False(profile["admin"]!.GetValue<bool>());
        var ida = await TokenAsync(client, Ida);
        Assert.False((await SendAsync(client, HttpMethod.Get, "/api/v1/me", ida)).Body!.AsObject().ContainsKey("extensions"));

        var directory = await SendAsync(client, HttpMethod.Get, "/x/agentics/directory", mikkel);
        Assert.Equal(HttpStatusCode.OK, directory.Status);
        var service = directory.Body!["departments"]!.AsArray().Single(d => d!["key"]!.GetValue<string>() == "service")!;
        Assert.Equal(1, service["projectCount"]!.GetValue<int>()); // turbine-log (seeded)
        Assert.Equal(3, directory.Body!["people"]!.AsArray().Count);
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/x/agentics/directory")).Status);
    }

    [Fact]
    public async Task Initiatives_take_their_stage_from_the_projects_that_exist()
    {
        var (factory, client, _) = Platform();
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);

        async Task<JsonNode> Initiative(string id) =>
            (await SendAsync(client, HttpMethod.Get, "/x/agentics/initiatives", mikkel)).Body!["initiatives"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == id)!;

        // A configured projectId that does not exist yet stays an idea; status Trial maps to pilot; builtin is production.
        var radar = await Initiative("fleet-radar");
        Assert.Equal("idea", radar["stage"]!.GetValue<string>());
        Assert.Null(radar["projectId"]);
        Assert.Equal("pilot", (await Initiative("turbine-log"))["stage"]!.GetValue<string>());
        Assert.Equal("Trial", (await Initiative("turbine-log"))["projectStatus"]!.GetValue<string>());
        Assert.Equal("production", (await Initiative("intranet-search"))["stage"]!.GetValue<string>());

        await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new { id = "fleet-radar", displayName = "Fleet Radar" });
        radar = await Initiative("fleet-radar");
        Assert.Equal("project", radar["stage"]!.GetValue<string>());
        Assert.Equal("fleet-radar", radar["projectId"]!.GetValue<string>());
        await SendAsync(client, HttpMethod.Put, "/x/agentics/projects/fleet-radar/attributes", mikkel, new { status = "Live" });
        Assert.Equal("production", (await Initiative("fleet-radar"))["stage"]!.GetValue<string>());

        // A project from a blueprint that no initiative covers is appended for the people who can see it.
        await SendAsync(client, HttpMethod.Post, "/api/v1/projects", mikkel, new
        {
            id = "pump-view", displayName = "Pump view",
            extensions = new Dictionary<string, object> { ["agentics.project"] = new { blueprintId = "fleet-dashboard", department = "service", purpose = "Pumps." } },
        });
        var appended = await Initiative("pump-view");
        Assert.Equal("blueprint", appended["origin"]!.GetValue<string>());
        Assert.Equal("project", appended["stage"]!.GetValue<string>());
        var ida = await TokenAsync(client, Ida);
        Assert.DoesNotContain((await SendAsync(client, HttpMethod.Get, "/x/agentics/initiatives", ida)).Body!["initiatives"]!.AsArray(),
            i => i!["id"]!.GetValue<string>() == "pump-view");

        var blueprints = await SendAsync(client, HttpMethod.Get, "/x/agentics/blueprints", mikkel);
        Assert.Equal("""["A web app","A data snapshot"]""", blueprints.Body!["blueprints"]![0]!["youGet"]!.ToJsonString());
    }

    [Fact]
    public async Task Snapshots_are_gated_by_grant_and_an_access_request_opens_them()
    {
        var (factory, client, _) = Platform();
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var ida = await TokenAsync(client, Ida);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var (_, idaKey, _) = await RegisterAsync(client, ida, "ida-lab", "lab");

        var catalogue = await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products", ida);
        var fleet = catalogue.Body!["dataProducts"]!.AsArray().Single(d => d!["id"]!.GetValue<string>() == "fleet")!;
        Assert.Equal("requestable", fleet["access"]!.GetValue<string>());
        Assert.True(fleet["snapshot"]!.GetValue<bool>());
        Assert.Equal("""["gold-report"]""", fleet["tags"]!.ToJsonString());
        Assert.Equal("Gold report", catalogue.Body!["rules"]![0]!["title"]!.GetValue<string>());

        // 401 without a credential; a granted product is open to every project; a requestable one is not.
        Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.json")).Status);
        var weather = await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/weather/snapshot.js", null, tweak: r => r.Headers.TryAddWithoutValidation("api-key", idaKey));
        Assert.Equal(HttpStatusCode.OK, weather.Status);
        Assert.Equal("window.WEATHER = {\"wind\":12};\n", await weather.Response.Content.ReadAsStringAsync(Ct));
        var denied = await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.json", idaKey);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("access_required", denied.Body!["code"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/nope/snapshot.json", idaKey)).Status);

        // Ask, decide (the product's owner may; another member may not), then the key reads it.
        var request = await SendAsync(client, HttpMethod.Post, "/x/agentics/access-requests", ida, new { dataProduct = "fleet", project = "ida-lab", reason = "Turbine study." });
        Assert.Equal(HttpStatusCode.Accepted, request.Status);
        Assert.Equal("pending", request.Body!["status"]!.GetValue<string>());
        var id = request.Body!["id"]!.GetValue<string>();
        Assert.Single((await SendAsync(client, HttpMethod.Get, "/x/agentics/access-requests", ida)).Body!["accessRequests"]!.AsArray());
        Assert.Single((await SendAsync(client, HttpMethod.Get, "/x/agentics/access-requests", anders)).Body!["accessRequests"]!.AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Post, $"/x/agentics/access-requests/{id}/decide", ida, new { decision = "approve" })).Status);
        var decided = await SendAsync(client, HttpMethod.Post, $"/x/agentics/access-requests/{id}/decide", mikkel, new { decision = "approve", note = "Go." });
        Assert.Equal(HttpStatusCode.OK, decided.Status);
        Assert.Equal("approved", decided.Body!["status"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(client, HttpMethod.Post, $"/x/agentics/access-requests/{id}/decide", anders, new { decision = "deny" })).Status);

        var json = await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.json", idaKey);
        Assert.Equal(HttpStatusCode.OK, json.Status);
        Assert.Equal("T-1", json.Body!["turbines"]![0]!["id"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.js", ida)).Status); // a member of ida-lab
        // A seed grant needs no request: a key on turbine-log reads fleet straight away.
        var seeded = await SendAsync(client, HttpMethod.Post, "/api/v1/projects/turbine-log/apps/codex/stages/dev/credentials", mikkel, new { label = "t" });
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products/fleet/snapshot.json", seeded.Body!["key"]!.GetValue<string>())).Status);
        var granted = (await SendAsync(client, HttpMethod.Get, "/x/agentics/data-products", ida)).Body!["dataProducts"]!.AsArray()
            .Single(d => d!["id"]!.GetValue<string>() == "fleet")!["grantedToProjects"]!;
        Assert.Equal("""["ida-lab"]""", granted.ToJsonString());
    }

    [Fact]
    public async Task Seeded_usage_is_read_time_only_and_usage_groups_by_department()
    {
        // A month cap far below the seeded history: if seed reached the ledger or the limiter, chat would be 429.
        var (factory, client, dataDir) = Platform(DomainSeed(tinyMonth: 1_000));
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var anders = await TokenAsync(client, Anders, "ai.develop ai.admin");
        var mint = await SendAsync(client, HttpMethod.Post, "/api/v1/projects/turbine-log/apps/codex/stages/dev/credentials", mikkel, new { label = "t" });
        var key = mint.Body!["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.OK, (await ChatAsync(client, key, "chat")).Status);
        Assert.False(File.ReadAllText(Path.Combine(dataDir, "usage.jsonl")).Contains("\"seed\"", StringComparison.Ordinal));
        Assert.Single(factory.Services.GetRequiredService<PlatformStore>().UsageSnapshot());

        var byDept = await SendAsync(client, HttpMethod.Get, "/x/agentics/usage?days=30&groupBy=department", anders);
        Assert.Equal(HttpStatusCode.OK, byDept.Status);
        Assert.True(byDept.Body!["fictional"]!.GetValue<bool>());
        var service = byDept.Body!["rows"]!.AsArray().Single(r => r!["department"]?.GetValue<string>() == "service")!;
        Assert.True(service["inputTokens"]!.GetValue<long>() > 10_000_000);
        Assert.True(byDept.Body!["totals"]!["totalTokens"]!.GetValue<long>() > service["inputTokens"]!.GetValue<long>());
        var again = await SendAsync(client, HttpMethod.Get, "/x/agentics/usage?days=30&groupBy=department", anders);
        Assert.Equal(byDept.Body!["rows"]!.ToJsonString(), again.Body!["rows"]!.ToJsonString()); // deterministic

        // Aliases; others' rows fold to developer null for a non-admin; the protocol endpoint sees the seed too.
        var people = await SendAsync(client, HttpMethod.Get, "/x/agentics/usage?project=turbine-log&groupBy=person,model", mikkel);
        Assert.Equal("""["developer","platformModel"]""", people.Body!["groupBy"]!.ToJsonString());
        Assert.Contains(people.Body!["rows"]!.AsArray(), r => r!["developer"] is null);
        Assert.DoesNotContain(people.Body!["rows"]!.AsArray(), r => r!["developer"]?.GetValue<string>() == Anders);
        Assert.Null(people.Body!["notAttributed"]);
        var protocol = await SendAsync(client, HttpMethod.Get, "/api/v1/usage?project=turbine-log&from=" + DateTime.UtcNow.AddDays(-10).ToString("yyyy-MM-dd"), mikkel);
        Assert.True(protocol.Body!["rows"]![0]!["inputTokens"]!.GetValue<long>() > 1_000_000);

        // Tokens spent straight on Foundry, past the platform, are notAttributed (admin, no project).
        using (var direct = new HttpRequestMessage(HttpMethod.Post, "/tangkraft-se/openai/v1/chat/completions")
               { Content = JsonContent.Create(new { model = "gpt-5.1", messages = new[] { new { role = "user", content = "Hi" } } }) })
        {
            direct.Headers.TryAddWithoutValidation("api-key", AccountKey);
            Assert.Equal(HttpStatusCode.OK, (await fixture.Foundry.SendAsync(direct, Ct)).StatusCode);
        }
        var admin = await SendAsync(client, HttpMethod.Get, "/x/agentics/usage?groupBy=project", anders);
        var notAttributed = admin.Body!["notAttributed"]!;
        Assert.True(notAttributed["totalTokens"]!.GetValue<long>() > 0);
        Assert.True(notAttributed["byModel"]!["chat-eu"]!.GetValue<long>() > 0);
        Assert.Null((await SendAsync(client, HttpMethod.Get, "/x/agentics/usage?groupBy=project", mikkel)).Body!["notAttributed"]);

        // Limits: the live window only, plus the display-only load.
        var limits = await SendAsync(client, HttpMethod.Get, "/x/agentics/limits", mikkel);
        var row = limits.Body!["limits"]!.AsArray().First(r => r!["project"]!.GetValue<string>() == "turbine-log")!;
        Assert.True(row["windowTokens"]!.GetValue<long>() > 0);
        Assert.Equal(1, row["windowRequests"]!.GetValue<long>());
        Assert.Equal(2200, row["displayLiveTokensPerMinute"]!.GetValue<long>());
        Assert.Equal("ok", row["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Activity_is_seeded_once_and_filtered_by_membership()
    {
        var dataDir = NewDataDir();
        var (factory, client, _) = Platform(dataDir: dataDir);
        var mikkel = await TokenAsync(client, Mikkel);
        var ida = await TokenAsync(client, Ida);
        var items = (await SendAsync(client, HttpMethod.Get, "/x/agentics/activity", mikkel)).Body!["items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Equal("Turbine log got its first data.", items[0]!["text"]!.GetValue<string>()); // newest first
        Assert.Equal("seed", items[0]!["kind"]!.GetValue<string>());
        var idaItems = (await SendAsync(client, HttpMethod.Get, "/x/agentics/activity?limit=5", ida)).Body!["items"]!.AsArray();
        Assert.Equal("Tangkraft opened its AI platform.", Assert.Single(idaItems)!["text"]!.GetValue<string>());
        factory.Dispose();

        // A restart on the same state does not write the seed lines again.
        var (again, againClient, _) = Platform(dataDir: dataDir);
        using var _a = again;
        var anders = await TokenAsync(againClient, Anders, "ai.develop ai.admin");
        Assert.Equal(2, (await SendAsync(againClient, HttpMethod.Get, "/x/agentics/activity", anders)).Body!["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task Summary_discovery_and_cors_cover_the_domain()
    {
        var (factory, client, _) = Platform();
        using var _f = factory;
        var mikkel = await TokenAsync(client, Mikkel);
        var summary = await SendAsync(client, HttpMethod.Get, "/x/agentics/portal/summary", mikkel);
        Assert.Equal("Service engineer", summary.Body!["me"]!["profile"]!["jobTitle"]!.GetValue<string>());
        var turbine = summary.Body!["projects"]!.AsArray().Single(p => p!["id"]!.GetValue<string>() == "turbine-log")!;
        Assert.Equal("service", turbine["attributes"]!["department"]!.GetValue<string>());
        Assert.Null(turbine["repo"]);
        Assert.Null(turbine["pipeline"]);
        Assert.True(turbine["usage30d"]!["inputTokens"]!.GetValue<long>() > 1_000_000);
        Assert.Equal(2200, turbine["display"]!["liveTokensPerMinute"]!.GetValue<long>());

        var endpoints = Endpoints((await SendAsync(client, HttpMethod.Get, "/.well-known/ai-platform")).Body!);
        foreach (var e in new[] { "projects/{p}/attributes", "projects/{p}/members/{username}", "directory", "blueprints", "initiatives",
                     "data-products", "data-products/{id}/snapshot", "access-requests", "activity", "usage", "limits" })
            Assert.Contains(e, endpoints);

        async Task<HttpResponseMessage> Preflight(string path)
        {
            var r = new HttpRequestMessage(HttpMethod.Options, path);
            r.Headers.TryAddWithoutValidation("Origin", PortalOrigin);
            r.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            return await client.SendAsync(r, Ct);
        }
        foreach (var covered in new[] { "/x/agentics/directory", "/x/agentics/usage", "/x/agentics/access-requests/ar-1/decide", "/x/agentics/projects/x/attributes" })
        {
            var r = await Preflight(covered);
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
            Assert.Equal(PortalOrigin, r.Headers.GetValues("Access-Control-Allow-Origin").Single());
        }
        foreach (var bare in new[] { "/x/agentics/data-products/fleet/snapshot.json", "/x/agentics/demo/users", "/x/agentics/mcp",
                     "/x/agentics/projects/x/pipeline.json", "/x/agentics/git/x.git/info/refs" })
            Assert.False((await Preflight(bare)).Headers.Contains("Access-Control-Allow-Origin"), bare);
    }
}
