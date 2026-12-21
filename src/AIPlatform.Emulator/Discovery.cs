using System.Text.Json.Nodes;

namespace AIPlatform.Emulator;

/// <summary>L0: <c>GET /.well-known/ai-platform</c> (spec §6, contracts C§3.3). Every URL is built
/// from the configured public URL, never from the request's Host header.</summary>
internal static class Discovery
{
    public const string Implementation = "agentics-aip-emulator/0.1";

    public static JsonObject Document(EmulatorConfig c, JsonObject? toolCatalogCapabilities = null)
    {
        var platform = new JsonObject
        {
            ["id"] = c.PublicUrl,
            ["name"] = c.Platform.Name,
            ["operator"] = c.Platform.Operator,
            ["instance"] = c.Platform.Instance,
            ["implementation"] = Implementation,
        };
        if (!string.IsNullOrEmpty(c.Platform.Portal)) platform["portal"] = Origin.Canonical(c.Platform.Portal);

        var stages = new JsonObject();
        foreach (var (name, stage) in ControlPlane.Stages)
            stages[name] = new JsonObject
            {
                ["developerKeys"] = stage.DeveloperKeys,
                ["developerKeyTtl"] = "PT12H",
                ["approval"] = stage.Approval,
            };

        var protocols = c.Models.SelectMany(m => m.Protocols).Distinct().Order(StringComparer.Ordinal).ToList();
        var extensionEndpoints = new JsonArray();
        if (c.DemoApproval) { extensionEndpoints.Add("demo/device/approve"); extensionEndpoints.Add("demo/users"); }
        extensionEndpoints.Add("portal/summary");
        if (c.Git.Enabled)
        {
            foreach (var e in new[] { "projects/{p}/git", "git/{p}.git", "projects/{p}/pipeline", "projects/{p}/pipeline/approve",
                         "projects/{p}/pipeline/environments/{env}/deployed", "projects/{p}/pipeline.json" })
                if (c.Git.Proxied || e != "git/{p}.git") extensionEndpoints.Add(e);
            if (c.Git.HookEnabled) extensionEndpoints.Add("hooks/git");
        }
        if (McpProxy.Describe(c) is not null) extensionEndpoints.Add("mcp");
        // Domain extensions (P§4.6-P§4.9): always served; the catalogue only when configured.
        foreach (var e in new[] { "projects/{p}/attributes", "projects/{p}/members/{username}", "directory" })
            extensionEndpoints.Add(e);
        if (c.Catalogue is not null)
            foreach (var e in new[] { "blueprints", "initiatives", "data-products", "data-products/{id}/snapshot", "access-requests" })
                extensionEndpoints.Add(e);
        foreach (var e in new[] { "activity", "usage", "limits" })
            extensionEndpoints.Add(e);

        var agentics = new JsonObject
        {
            ["prefix"] = "/x/agentics",
            ["endpoints"] = extensionEndpoints,
            ["demo"] = c.DemoApproval,
        };
        if (c.Git.Enabled)
            agentics["git"] = new JsonObject
            {
                ["branch"] = c.Git.Branch,
                ["provider"] = c.Git.Provider,
                ["environments"] = new JsonArray("demo", "prod"),
                ["approval"] = new JsonObject { ["prod"] = "required" },
            };
        if (McpProxy.Describe(c) is { } mcp) agentics["mcp"] = mcp;

        if (c.Plans.Count > 0)
            agentics["plans"] = new JsonArray(c.Plans.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id, ["profile"] = p.Profile, ["baseUrl"] = $"{c.PublicUrl}" + (p.Profile == "anthropic-seat" ? "/anthropic" : "/openai/v1"),
            }).ToArray());

        var telemetry = c.Plans.Select(p => p.Telemetry).OfType<PlanTelemetryConfig>().ToArray();
        if (telemetry.Length != 0)
            agentics["telemetry"] = new JsonObject
            {
                ["endpoint"] = $"{c.PublicUrl}/otlp",
                ["protocols"] = new JsonArray("http/json", "http/protobuf"),
                ["profiles"] = new JsonArray(telemetry.SelectMany(t => t.Sources).SelectMany(s => s.Profiles)
                    .Distinct().Order().Select(name => (JsonNode)name).ToArray()),
                ["required"] = telemetry.Any(t => t.Required),
            };

        var document = new JsonObject
        {
            ["contract"] = "ai-platform/1",
            ["conformance"] = "platform",
            ["platform"] = platform,
            ["auth"] = Auth(c),
            ["controlPlane"] = new JsonObject
            {
                ["url"] = c.ControlPlane,
                ["auth"] = "bearer",
                ["selfServiceProjects"] = c.SelfServiceProjects,
                ["registrationDelete"] = true,
                ["stages"] = stages,
            },
            ["inference"] = Inference(c, protocols),
            ["credentials"] = new JsonObject
            {
                ["keyPrefix"] = c.KeyPrefix,
                ["keyHeaders"] = new JsonArray("authorization", "x-api-key", "api-key"),
                ["workload"] = null,
                ["vaultWriter"] = null,
            },
            ["models"] = new JsonObject
            {
                ["catalog"] = c.ControlPlane + "/models",
                ["catalogEtag"] = ControlPlane.CatalogueEtag(c),
                ["wellKnownRoles"] = new JsonArray(c.TierDefaults.Keys.Order(StringComparer.Ordinal).Select(k => (JsonNode)k).ToArray()),
                ["protocols"] = new JsonArray(protocols.Select(p => (JsonNode)p).ToArray()),
            },
            ["dataBoundary"] = new JsonObject
            {
                ["max"] = new JsonArray(c.DataBoundaryMax!.Select(b => (JsonNode)b).ToArray()),
                ["dataPlane"] = new JsonArray(c.Models.SelectMany(m => m.Geography).Where(g => g is not ("global" or Geo.Unknown)).Distinct().Order(StringComparer.Ordinal).Select(g => (JsonNode)g).ToArray()),
                ["dataPlaneAttestation"] = "declared",
                ["servedGeographyHeader"] = DataPlane.GeographyHeader,
            },
            ["callerContext"] = new JsonObject { ["headerPrefix"] = DataPlane.ContextPrefix },
            ["extensions"] = new JsonObject { ["agentics"] = agentics },
        };
        // Spec §8.22: only while a person can sign in through it.
        if (c.AgentSetupOn) document["agentSetup"] = new JsonObject { ["url"] = c.PublicUrl + AgentSetup.ServiceDocumentPath };
        // inference.mcp and toolCatalog (toolgate contract T§3.1): only with a tool catalog wired and read.
        ToolCatalogProxy.Describe(c, toolCatalogCapabilities, document);
        return document;
    }

    /// <summary>spec §6.3 <c>inference</c>: <c>anthropic</c> if and only if <c>anthropic.messages</c> is in
    /// <c>models.protocols</c> [D6.3-1]; a platform without Messages leaves the member out rather than pointing a
    /// client at a surface that answers 404.</summary>
    private static JsonObject Inference(EmulatorConfig c, IReadOnlyCollection<string> protocols)
    {
        var inference = new JsonObject { ["openai"] = new JsonObject { ["baseUrl"] = c.OpenAIBase } };
        if (protocols.Contains(DataPlane.Anthropic)) inference["anthropic"] = new JsonObject { ["baseUrl"] = c.AnthropicBase };
        inference["mcp"] = null;
        return inference;
    }

    /// <summary>
    /// spec §6.3 <c>auth</c>. Built-in source: <c>brokered: false</c>, issuer <c>{platform}/idp</c>.
    /// Brokered (§7.2): the provider's issuer, and the platform's own device and token endpoints.
    /// </summary>
    private static JsonObject Auth(EmulatorConfig c)
    {
        var auth = new JsonObject
        {
            ["issuer"] = c.Issuer,
            ["brokered"] = c.Brokered,
        };
        if (c.Brokered)
        {
            auth["deviceAuthorizationEndpoint"] = c.PublicUrl + Broker.DeviceCodePath;
            auth["tokenEndpoint"] = c.PublicUrl + Broker.TokenPath;
        }
        auth["clientId"] = c.CliClientId;
        auth["audience"] = c.Audience;
        auth["resource"] = c.PublicUrl;
        auth["scopes"] = new JsonObject
        {
            ["develop"] = c.ScopeValue("develop"),
            ["deploy"] = c.ScopeValue("deploy"),
            ["admin"] = c.ScopeValue("admin"),
        };
        auth["cli"] = new JsonObject { ["name"] = "pks ai", ["login"] = c.LoginHint };
        return auth;
    }

    public static void Map(WebApplication app)
    {
        app.MapGet("/.well-known/ai-platform", async (HttpContext context, EmulatorConfig config, ToolCatalogCapabilities catalog) =>
        {
            var capabilities = config.ToolCatalogOn ? await catalog.EnsureAsync(context.RequestAborted) : null;
            var json = Document(config, capabilities).ToJsonString(Wire.Options);
            var etag = "\"d-" + Ids.Sha256Hex(json)[..12] + "\"";
            context.Response.Headers.CacheControl = "max-age=300";
            context.Response.Headers.ETag = etag;
            if (context.Request.Headers.IfNoneMatch.Any(v => v is not null && v.Contains(etag, StringComparison.Ordinal)))
                return Results.StatusCode(304);
            return Results.Content(json, "application/json");
        });
    }
}
