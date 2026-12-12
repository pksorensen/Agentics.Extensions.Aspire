using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Aspire.Hosting.AI;
using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting.AI.Tests;

/// <summary>WithToolCatalog (toolgate contract T§10.2) with a stand-in implementation: the kit's tests never
/// need the toolgate repository.</summary>
public sealed class ToolCatalogHostingTests
{
    private const string Key = "tg-0123456789abcdef0123456789abcdef";

    private sealed class FakeCatalog(string name, ParameterResource key, IResourceWithEndpoints runner) : Resource(name), IToolCatalogResource
    {
        public EndpointReference CatalogEndpoint => new(runner, "http");
        public ParameterResource PlatformKey => key;
        public AIToolCatalogDeclarations Declarations { get; } = new();
        public ReferenceExpression? PlatformUrl { get; set; }
    }

    private static string FakeEmulatorProject()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, ".local", "fake-emulator");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "AIPlatform.Emulator.csproj");
        if (!File.Exists(path)) File.WriteAllText(path, "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        return path;
    }

    private static (IDistributedApplicationBuilder Builder, IResourceBuilder<AIGatewayResource> Ai, IResourceBuilder<FakeCatalog> Catalog,
        IResourceBuilder<ExecutableResource> Runner, IResourceBuilder<ExecutableResource> Connectors) Sample(bool wire = true, Action<AIToolCatalogOptions>? configure = null)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:tools-platform-key"] = Key;
        var key = builder.AddParameter("tools-platform-key", secret: true);
        var runner = builder.AddExecutable("tools-server", "true", ".").WithHttpEndpoint(port: 7390, name: "http", isProxied: false);
        var connectors = builder.AddExecutable("connectors", "true", ".").WithHttpEndpoint(port: 7391, name: "http", isProxied: false);
        var catalog = builder.AddResource(new FakeCatalog("tools", key.Resource, runner.Resource));
        var d = catalog.Resource.Declarations;
        d.Claims.Add("groups");
        var fs = new AIToolConnector { Id = "field-service", DisplayName = "Field service", Endpoint = connectors.GetEndpoint("http"), Path = "/field-service/mcp" };
        fs.Owners.Add("anders.berg@tangkraft.test");
        fs.Tools["*"] = new AIToolActivation();
        fs.Tools["create_service_order"] = new AIToolActivation(Policy: "ask");
        d.Connectors.Add(fs);
        var manuals = new AIToolConnector { Id = "manuals", Url = "http://manuals.tangkraft.test/mcp", NewTools = "active", SourceExtras = new JsonObject { ["secretHeader"] = new JsonObject { ["name"] = "api-key", ["secret"] = "manuals" } } };
        manuals.Tools["search_manuals"] = new AIToolActivation();
        d.Connectors.Add(manuals);
        var service = new AIToolGroup { Id = "service-team", DisplayName = "Service team" };
        service.Claims.Add(("roles", "Tangkraft.Service"));
        service.People.Add("sara.holt@tangkraft.test");
        service.Workloads.Add(("service-desk", "assistant", "dev", "developer"));
        d.Groups.Add(service);
        d.Grants.Add(new AIToolGrant("service-team", "connector", "field-service", ["*"]));

        var ai = builder.AddAIGateway("ai")
            .RunAsEmulator(o =>
            {
                o.HostPort = 7300;
                o.SourceProject = FakeEmulatorProject();
                o.DataDir = Path.Combine(AppContext.BaseDirectory, ".local", "ai-data-tools");
            })
            .WithUser("anders.berg@tangkraft.test", "Anders Berg", admin: true)
            .WithUser("sara.holt@tangkraft.test", "Sara Holt")
            .WithUserClaims("sara.holt@tangkraft.test", roles: ["Tangkraft.Service"]);
        if (wire) ai.WithToolCatalog(catalog, configure ?? (o => o.ReconcileAs = "anders.berg@tangkraft.test"));
        return (builder, ai, catalog, runner, connectors);
    }

    private static async Task<Dictionary<string, object>> EnvironmentAsync(IResource resource)
    {
        var env = new Dictionary<string, object>();
        var context = new EnvironmentCallbackContext(new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run), resource, env);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>()) await callback.Callback(context);
        return env;
    }

    private static void Allocate(IResource resource, int port)
    {
        foreach (var e in resource.Annotations.OfType<EndpointAnnotation>())
            e.AllocatedEndpoint = new AllocatedEndpoint(e, "localhost", port);
    }

    private static async Task<string> ResolveAsync(object value) => value switch
    {
        string s => s,
        IValueProvider p => (await p.GetValueAsync())!,
        _ => value.ToString()!,
    };

    [Fact]
    public async Task The_emulator_gets_the_catalog_url_and_claims_and_the_key_only_as_its_own_variable()
    {
        var (builder, ai, catalog, runner, _) = Sample(configure: o => { o.ReconcileAs = "anders.berg@tangkraft.test"; o.McpOAuth = true; });
        Allocate(runner.Resource, 7390);
        var env = await EnvironmentAsync(ai.Resource.Emulator!);
        var json = await ResolveAsync(env["AIP_EMULATOR_JSON"]);
        Assert.DoesNotContain(Key, json);
        var config = JsonNode.Parse(json)!;
        Assert.Equal("http://localhost:7390", config["toolCatalog"]!["url"]!.GetValue<string>());
        Assert.Equal(["roles", "groups"], config["toolCatalog"]!["claims"]!.AsArray().Select(c => c!.GetValue<string>()));
        Assert.True(config["toolCatalog"]!["mcpOAuth"]!.GetValue<bool>());
        Assert.Null(config["toolCatalog"]!["key"]);
        var sara = config["users"]!.AsArray().Single(u => u!["username"]!.GetValue<string>() == "sara.holt@tangkraft.test")!;
        Assert.Equal("Tangkraft.Service", sara["roles"]![0]!.GetValue<string>());

        Assert.Same(catalog.Resource.PlatformKey, env[AIToolCatalogExtensions.KeyVariable]);
        Assert.Equal(Key, await ResolveAsync(env[AIToolCatalogExtensions.KeyVariable]));
        Assert.Contains(ai.Resource.Emulator!.Annotations.OfType<WaitAnnotation>(), w => w.Resource == runner.Resource);
        Assert.Equal("http://localhost:7300", await catalog.Resource.PlatformUrl!.GetValueAsync(default));

        var reconciler = Assert.IsType<AIToolCatalogReconcilerResource>(builder.Resources.Single(r => r.Name == "ai-tool-catalog"));
        Assert.Same(catalog.Resource, reconciler.Catalog);
        Assert.True(reconciler.HasAnnotationOfType<ManifestPublishingCallbackAnnotation>());
        Assert.Contains(reconciler.Annotations.OfType<ResourceCommandAnnotation>(), c => c.Name == "sign-in-as-admin");
    }

    [Fact]
    public async Task Without_a_catalog_nothing_changes()
    {
        var (builder, ai, _, _, _) = Sample(wire: false);
        var env = await EnvironmentAsync(ai.Resource.Emulator!);
        var config = JsonNode.Parse(await ResolveAsync(env["AIP_EMULATOR_JSON"]))!.AsObject();
        Assert.False(config.ContainsKey("toolCatalog"));
        Assert.False(env.ContainsKey(AIToolCatalogExtensions.KeyVariable));
        Assert.DoesNotContain(builder.Resources, r => r is AIToolCatalogReconcilerResource);
        // Roles stay in the config (the emulator only puts them in tokens when a catalog is wired).
        Assert.NotNull(config["users"]![1]!["roles"]);
        Assert.Null(config["users"]![0]!["roles"]);
    }

    [Fact]
    public void Wiring_needs_the_emulator_first_and_a_valid_manager()
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { DisableDashboard = true });
        builder.Configuration["Parameters:k"] = Key;
        var runner = builder.AddExecutable("srv", "true", ".").WithHttpEndpoint(port: 7392, name: "http", isProxied: false);
        var catalog = builder.AddResource(new FakeCatalog("c", builder.AddParameter("k", secret: true).Resource, runner.Resource));
        Assert.Throws<InvalidOperationException>(() => builder.AddAIGateway("ai").WithToolCatalog(catalog));
        Assert.Throws<ArgumentException>(() => Sample(configure: o => o.ManagedBy = "no-colon"));
        var (_, ai, cat, _, _) = Sample();
        Assert.StartsWith("aspire:", ai.Resource.ToolCatalog!.Options.ManagedBy);
        Assert.Throws<InvalidOperationException>(() => ai.WithToolCatalog(cat));
    }

    [Fact]
    public async Task The_declarations_serialise_to_the_T6_document()
    {
        var (_, _, catalog, _, connectors) = Sample();
        Allocate(connectors.Resource, 7391);
        var document = await AIToolCatalogExtensions.DocumentAsync(catalog.Resource.Declarations, "aspire:Tangkraft.AppHost");
        const string golden = """
            {"managedBy":"aspire:Tangkraft.AppHost",
             "connectors":{
              "field-service":{"displayName":"Field service","owners":["anders.berg@tangkraft.test"],"ownerGroups":[],
                "source":{"type":"mcp","url":"http://localhost:7391/field-service/mcp"},
                "tools":{"*":{"active":true,"policy":"direct"},"create_service_order":{"active":true,"policy":"ask"}},
                "newTools":"discovered","enabled":true},
              "manuals":{"owners":[],"ownerGroups":[],
                "source":{"type":"mcp","url":"http://manuals.tangkraft.test/mcp","secretHeader":{"name":"api-key","secret":"manuals"}},
                "tools":{"search_manuals":{"active":true,"policy":"direct"}},
                "newTools":"active","enabled":true}},
             "groups":{
              "service-team":{"displayName":"Service team","owners":[],"ownerGroups":[],
                "members":{"people":["sara.holt@tangkraft.test"],"claims":[{"claim":"roles","value":"Tangkraft.Service"}],
                  "workloads":[{"project":"service-desk","app":"assistant","stage":"dev","holder":"developer"}]}}},
             "grants":[{"group":"service-team","kind":"connector","id":"field-service","tools":["*"]}]}
            """;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(golden), document), document.ToJsonString());
    }

    // ---- the T§6.2 algorithm against a fake public L2 ----

    private sealed class FakeL2 : HttpMessageHandler
    {
        public readonly Dictionary<string, JsonObject> Connectors = new(StringComparer.Ordinal);
        public readonly Dictionary<string, JsonObject> Groups = new(StringComparer.Ordinal);
        public readonly Dictionary<(string, string), JsonObject> Grants = [];
        public readonly List<string> Calls = [];
        public readonly Dictionary<string, HttpStatusCode> Force = new(StringComparer.Ordinal);
        public bool Catalog { get; set; } = true;
        public int ServerErrors { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            Calls.Add($"{request.Method} {path}{query}");
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            if (path == "/.well-known/ai-platform")
            {
                var d = new JsonObject { ["controlPlane"] = new JsonObject { ["url"] = "http://p.test/api/v1" } };
                if (Catalog) d["toolCatalog"] = new JsonObject { ["url"] = "http://p.test/api/v1/catalog" };
                return Json(HttpStatusCode.OK, d);
            }
            if (ServerErrors > 0 && request.Method != HttpMethod.Get) { ServerErrors--; return Json(HttpStatusCode.ServiceUnavailable, new JsonObject()); }
            if (Force.TryGetValue($"{request.Method} {path}", out var status))
                    return Json(status, new JsonObject { ["code"] = status == HttpStatusCode.Conflict ? "managed_elsewhere" : "invalid_request" });
            var seg = path["/api/v1/".Length..].Split('/');
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/api/v1/groups") return Json(HttpStatusCode.OK, new JsonObject { ["groups"] = Arr(Groups.Select(g => With(g.Value, g.Key))) });
                if (path == "/api/v1/catalog") return Json(HttpStatusCode.OK, new JsonObject { ["entries"] = Arr(Connectors.Select(c => With(c.Value, c.Key, "connector"))) });
                if (seg is ["groups", var g, "grants"])
                    return Json(HttpStatusCode.OK, new JsonObject { ["grants"] = Arr(Grants.Where(x => x.Key.Item1 == g).Select(x => With(x.Value, x.Key.Item2, "connector", declared: true))) });
            }
            var manager = query.StartsWith("?managedBy=") ? Uri.UnescapeDataString(query["?managedBy=".Length..]) : null;
            (IDictionary<string, JsonObject>? map, string? id) = seg switch
            {
                ["catalog", "connectors", var c] => (Connectors, c),
                ["groups", var g] => (Groups, g),
                _ => (null, null),
            };
            if (seg is ["groups", var gg, "grants", "connectors", var cc])
            {
                if (request.Method == HttpMethod.Put) { Grants[(gg, cc)] = body!; return Json(HttpStatusCode.Created, body!); }
                if (request.Method == HttpMethod.Delete && Grants.Remove((gg, cc))) return new HttpResponseMessage(HttpStatusCode.NoContent);
                return Json(HttpStatusCode.NotFound, new JsonObject());
            }
            if (map is null) return Json(HttpStatusCode.NotFound, new JsonObject());
            if (request.Method == HttpMethod.Put) { map[id!] = body!; return Json(HttpStatusCode.OK, body!); }
            if (request.Method == HttpMethod.Delete)
            {
                if (!map.TryGetValue(id!, out var existing)) return Json(HttpStatusCode.NotFound, new JsonObject());
                if (existing["managedBy"]?.GetValue<string>() != manager) return Json(HttpStatusCode.Conflict, new JsonObject { ["code"] = "managed_elsewhere" });
                map.Remove(id!);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            return Json(HttpStatusCode.MethodNotAllowed, new JsonObject());
        }

        private static JsonObject With(JsonObject o, string id, string? kind = null, bool declared = false)
        {
            var c = (JsonObject)o.DeepClone();
            c["id"] = id;
            if (kind is not null) c["kind"] = kind;
            if (declared) c["declared"] = true;
            return c;
        }

        private static JsonArray Arr(IEnumerable<JsonObject> items) => new(items.Select(i => (JsonNode)i).ToArray());

        private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) =>
            new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
    }

    private static async Task<(ToolCatalogApplier Applier, JsonObject Document, FakeL2 L2)> ApplierAsync(FakeL2? l2 = null)
    {
        l2 ??= new FakeL2();
        var (_, _, catalog, _, connectors) = Sample();
        Allocate(connectors.Resource, 7391);
        var document = await AIToolCatalogExtensions.DocumentAsync(catalog.Resource.Declarations, "aspire:Tangkraft.AppHost");
        var applier = new ToolCatalogApplier(new HttpClient(l2), "http://p.test")
        {
            DiscoveryWindow = TimeSpan.FromMilliseconds(300),
            DiscoveryRetry = TimeSpan.FromMilliseconds(50),
        };
        return (applier, document, l2);
    }

    [Fact]
    public async Task Apply_creates_in_order_then_a_second_pass_changes_nothing()
    {
        var (applier, document, l2) = await ApplierAsync();
        var discovery = await applier.DiscoverAsync(default);
        var applied = await applier.ApplyAsync(discovery, document, "tok", default);
        Assert.Equal("Applied 2 connectors, 1 groups, 1 grants", applied.Text);
        var puts = l2.Calls.Where(c => c.StartsWith("PUT")).ToList();
        Assert.Equal(["PUT /api/v1/catalog/connectors/field-service", "PUT /api/v1/catalog/connectors/manuals",
            "PUT /api/v1/groups/service-team", "PUT /api/v1/groups/service-team/grants/connectors/field-service"], puts);
        Assert.All(l2.Connectors.Values.Concat(l2.Groups.Values).Concat(l2.Grants.Values),
            o => Assert.Equal("aspire:Tangkraft.AppHost", o["managedBy"]!.GetValue<string>()));
        var again = await applier.ApplyAsync(discovery, document, "tok", default);
        Assert.Equal(0, again.Pruned);
        Assert.DoesNotContain(l2.Calls, c => c.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Apply_prunes_only_its_own_entries_grants_first_and_skips_managed_elsewhere()
    {
        var l2 = new FakeL2();
        l2.Connectors["old"] = new JsonObject { ["managedBy"] = "aspire:Tangkraft.AppHost" };
        l2.Connectors["theirs"] = new JsonObject { ["managedBy"] = "kunde-demo:x" };
        l2.Groups["old-group"] = new JsonObject { ["managedBy"] = "aspire:Tangkraft.AppHost" };
        l2.Groups["hand-made"] = new JsonObject { ["managedBy"] = null };
        l2.Grants[("old-group", "old")] = new JsonObject { ["managedBy"] = "aspire:Tangkraft.AppHost" };
        var (applier, document, _) = await ApplierAsync(l2);
        var applied = await applier.ApplyAsync(await applier.DiscoverAsync(default), document, "tok", default);
        Assert.Equal(3, applied.Pruned);
        Assert.Equal(["field-service", "manuals", "theirs"], l2.Connectors.Keys.Order());
        Assert.Equal(["hand-made", "service-team"], l2.Groups.Keys.Order());
        var deletes = l2.Calls.Where(c => c.StartsWith("DELETE")).ToList();
        Assert.Equal(["DELETE /api/v1/groups/old-group/grants/connectors/old?managedBy=aspire%3ATangkraft.AppHost",
            "DELETE /api/v1/groups/old-group?managedBy=aspire%3ATangkraft.AppHost",
            "DELETE /api/v1/catalog/connectors/old?managedBy=aspire%3ATangkraft.AppHost"], deletes);

        // A PUT someone else manages: reported and skipped, the pass goes on.
        l2.Force["PUT /api/v1/groups/service-team"] = HttpStatusCode.Conflict;
        var skipped = await applier.ApplyAsync(await applier.DiscoverAsync(default), document, "tok", default);
        Assert.Equal(["group service-team"], skipped.Skipped);
        Assert.Contains("skipped", skipped.Text);
    }

    [Fact]
    public async Task A_4xx_stops_the_pass_and_a_5xx_is_transient()
    {
        var (applier, document, l2) = await ApplierAsync();
        var discovery = await applier.DiscoverAsync(default);
        l2.Force["PUT /api/v1/catalog/connectors/manuals"] = HttpStatusCode.UnprocessableEntity;
        var stop = await Assert.ThrowsAsync<ToolCatalogStopException>(() => applier.ApplyAsync(discovery, document, "tok", default));
        Assert.Contains("connector manuals: 422", stop.Message);
        Assert.DoesNotContain(l2.Calls, c => c.Contains("/groups/service-team"));

        l2.Force.Clear();
        l2.ServerErrors = 1;
        await Assert.ThrowsAsync<ToolCatalogTransientException>(() => applier.ApplyAsync(discovery, document, "tok", default));
        var ok = await applier.ApplyAsync(discovery, document, "tok", default);
        Assert.Equal(2, ok.Connectors);
    }

    [Fact]
    public async Task A_platform_without_a_catalog_fails_after_the_transient_window()
    {
        var (applier, _, l2) = await ApplierAsync(new FakeL2 { Catalog = false });
        var stop = await Assert.ThrowsAsync<ToolCatalogStopException>(() => applier.DiscoverAsync(default));
        Assert.Contains("no tool catalog", stop.Message);
        Assert.True(l2.Calls.Count(c => c.Contains("ai-platform")) > 1, "discovery was not retried within the window");
    }
}
