using System.Text.Json;
using System.Text.Json.Nodes;
using Fabric.Emulator.Data;

namespace Fabric.Emulator.Api;

/// <summary>
/// An MCP server at <c>/mcp</c> (Streamable HTTP, stateless, JSON answers). Its tools mirror Microsoft's:
/// <c>DiscoverArtifacts</c>, <c>ResolveFabricItem</c>, <c>GetSemanticModelSchema</c> and <c>ExecuteQuery</c>
/// from the Fabric IQ MCP server, and <c>list_workspaces</c> and <c>list_items</c> from the Fabric Core MCP server.
/// The caller is the bearer token's (or, without a tenant, anyone), with the same workspace roles as the REST API.
/// </summary>
public static class McpServer
{
    private const string LatestProtocol = "2025-06-18";
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Map(WebApplication app)
    {
        app.MapPost("/mcp", Handle);
        app.MapGet("/mcp", () => Results.StatusCode(405));
        app.MapDelete("/mcp", () => Results.StatusCode(405));

        // RFC 9728: tells an MCP client which authorization server issues tokens for /mcp. Entra has no
        // dynamic client registration, so the client still needs a registered client id (or a bearer header).
        IResult Metadata(HttpContext http, EmulatorConfig config) => config.Authority is null
            ? Results.NotFound()
            : Results.Json(new JsonObject
            {
                ["resource"] = $"{Origin(http, config)}/mcp",
                ["authorization_servers"] = new JsonArray($"{config.Authority}/v2.0"),
                ["scopes_supported"] = new JsonArray("https://analysis.windows.net/powerbi/api/.default"),
                ["bearer_methods_supported"] = new JsonArray("header"),
            });
        app.MapGet("/.well-known/oauth-protected-resource", Metadata);
        app.MapGet("/.well-known/oauth-protected-resource/mcp", Metadata);
    }

    public static string Origin(HttpContext http, EmulatorConfig config) =>
        config.PublicUrl ?? $"{http.Request.Scheme}://{http.Request.Host}";

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. required.Select(r => (JsonNode)r)]),
        },
    };

    private static JsonObject Str(string description) => new() { ["type"] = "string", ["description"] = description };

    public static JsonArray Tools() =>
    [
        Tool("DiscoverArtifacts", "Find semantic models by name across the workspaces you can read.", new JsonObject
        {
            ["searchQuery"] = Str("Words to look for in the model or workspace name. Empty lists everything."),
            ["artifactTypes"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Item types to include, e.g. [\"SemanticModel\"]." },
            ["maxResults"] = new JsonObject { ["type"] = "integer", ["description"] = "At most this many results (default 20, max 50)." },
        }, "searchQuery"),
        Tool("ResolveFabricItem", "Resolve an item id or a portal URL to the item's id, type and workspace.", new JsonObject
        {
            ["fabricItemId"] = Str("An item GUID, or a URL that contains one."),
        }, "fabricItemId"),
        Tool("GetSemanticModelSchema", "The tables, columns, measures (with their DAX) and relationships of a semantic model. Read this before writing DAX.", new JsonObject
        {
            ["artifactId"] = Str("The semantic model's id."),
        }, "artifactId"),
        Tool("ExecuteQuery", "Run one to four DAX queries (EVALUATE …) against a semantic model. Each returns its rows keyed Table[Column] / [Measure].", new JsonObject
        {
            ["artifactId"] = Str("The semantic model's id."),
            ["daxQueries"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["minItems"] = 1, ["maxItems"] = 4, ["description"] = "DAX queries, each starting with EVALUATE or DEFINE." },
            ["maxRows"] = new JsonObject { ["type"] = "integer", ["description"] = "Rows per query (default 250, max 1000)." },
        }, "artifactId", "daxQueries"),
        Tool("list_workspaces", "List the workspaces you have a role in.", new JsonObject()),
        Tool("list_items", "List the items in a workspace.", new JsonObject
        {
            ["workspaceId"] = Str("The workspace id."),
            ["type"] = Str("Only items of this type, e.g. SemanticModel."),
        }, "workspaceId"),
    ];

    private static async Task<IResult> Handle(HttpContext http, Store store, EmulatorConfig config)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;

        JsonObject? request;
        try { request = await JsonNode.ParseAsync(http.Request.Body) as JsonObject; }
        catch (JsonException) { return Results.Json(RpcError(null, -32700, "Parse error"), statusCode: 400); }
        if (request is null) return Results.Json(RpcError(null, -32600, "Batches are not supported; send one request."), statusCode: 400);

        var id = request["id"]?.DeepClone();
        var method = (string?)request["method"];
        if (id is null) return Results.Accepted(); // a notification

        switch (method)
        {
            case "initialize":
                return Results.Json(Result(id, new JsonObject
                {
                    ["protocolVersion"] = (string?)request["params"]?["protocolVersion"] ?? LatestProtocol,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = $"{config.Name}-emulator", ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString() ?? "0" },
                    ["instructions"] = "A local Fabric / Power BI emulator. Call GetSemanticModelSchema before writing DAX, then ExecuteQuery. The DAX subset is documented in the emulator; unsupported functions return an error naming them.",
                }));
            case "ping":
                return Results.Json(Result(id, new JsonObject()));
            case "tools/list":
                return Results.Json(Result(id, new JsonObject { ["tools"] = Tools() }));
            case "tools/call":
                var name = (string?)request["params"]?["name"];
                var args = request["params"]?["arguments"] as JsonObject ?? [];
                try
                {
                    var (payload, isError) = Call(name, args, caller, store);
                    return Results.Json(Result(id, new JsonObject
                    {
                        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString(Pretty) }),
                        ["isError"] = isError,
                    }));
                }
                catch (UnknownTool) { return Results.Json(RpcError(id, -32602, $"Unknown tool '{name}'.")); }
            default:
                return Results.Json(RpcError(id, -32601, $"Method '{method}' is not supported."));
        }
    }

    private sealed class UnknownTool : Exception;

    private static (JsonNode Payload, bool IsError) Fail(string message) => (new JsonObject { ["error"] = message }, true);

    public static (JsonNode Payload, bool IsError) Call(string? name, JsonObject args, Caller caller, Store store)
    {
        switch (name)
        {
            case "list_workspaces":
                return (new JsonObject { ["value"] = new JsonArray([.. store.Workspaces.Where(caller.CanRead).Select(w =>
                {
                    var o = FabricApi.WorkspaceJson(w);
                    o["role"] = caller.RoleIn(w);
                    return (JsonNode)o;
                })]) }, false);

            case "list_items":
            {
                var w = store.Workspace((string?)args["workspaceId"] ?? "");
                if (w is null || !caller.CanRead(w)) return Fail($"Workspace '{args["workspaceId"]}' was not found, or you have no role in it.");
                var type = (string?)args["type"];
                var items = type is null || type.Equals("SemanticModel", StringComparison.OrdinalIgnoreCase) ? w.Datasets.Select(d => (JsonNode)FabricApi.ItemJson(w, d)) : [];
                return (new JsonObject { ["value"] = new JsonArray([.. items]) }, false);
            }

            case "DiscoverArtifacts":
            {
                var words = ((string?)args["searchQuery"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var types = (args["artifactTypes"] as JsonArray)?.Select(t => (string?)t).ToList();
                if (types is { Count: > 0 } && !types.Contains("SemanticModel", StringComparer.OrdinalIgnoreCase))
                    return (new JsonObject { ["artifacts"] = new JsonArray() }, false);
                var max = Math.Clamp((int?)args["maxResults"] ?? 20, 1, 50);
                var found = store.Workspaces
                    .SelectMany(w => w.Datasets.Where(d => caller.CanQuery(w, d)).Select(d => (w, d)))
                    .Where(x => words.All(word => x.d.Name.Contains(word, StringComparison.OrdinalIgnoreCase) || x.w.Name.Contains(word, StringComparison.OrdinalIgnoreCase)
                        || x.d.Model.Tables.Any(t => t.Name.Contains(word, StringComparison.OrdinalIgnoreCase))))
                    .Take(max)
                    .Select(x => (JsonNode)new JsonObject
                    {
                        ["artifactId"] = x.d.Id,
                        ["displayName"] = x.d.Name,
                        ["artifactType"] = "SemanticModel",
                        ["workspaceId"] = x.w.Id,
                        ["workspaceName"] = x.w.Name,
                        ["tables"] = new JsonArray([.. x.d.Model.Tables.Where(t => !t.IsHidden).Select(t => (JsonNode)t.Name)]),
                    });
                return (new JsonObject { ["artifacts"] = new JsonArray([.. found]) }, false);
            }

            case "ResolveFabricItem":
            {
                var text = (string?)args["fabricItemId"] ?? "";
                var guids = System.Text.RegularExpressions.Regex.Matches(text, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}").Select(m => m.Value);
                foreach (var g in guids.Reverse())
                    if (store.Dataset(g) is { } hit && caller.CanQuery(hit.Workspace, hit.Dataset))
                        return (new JsonObject { ["fabricItemId"] = hit.Dataset.Id, ["itemType"] = "SemanticModel", ["workspaceId"] = hit.Workspace.Id, ["displayName"] = hit.Dataset.Name }, false);
                return Fail("No semantic model you can read matches that id.");
            }

            case "GetSemanticModelSchema":
            {
                if (Find(args, caller, store) is not { } d) return Fail($"Semantic model '{args["artifactId"]}' was not found, or you have no role in its workspace.");
                var schema = EmulatorApi.SchemaJson(d);
                schema["daxNotes"] = "Reference columns as 'Table'[Column] and measures as [Measure]. Unsupported DAX functions return an error that lists the supported ones.";
                return (schema, false);
            }

            case "ExecuteQuery":
            {
                if (Find(args, caller, store) is not { } d) return Fail($"Semantic model '{args["artifactId"]}' was not found, or you have no role in its workspace.");
                var queries = (args["daxQueries"] as JsonArray)?.Select(q => (string?)q).Where(q => !string.IsNullOrWhiteSpace(q)).ToList() ?? [];
                if (queries.Count is 0 or > 4) return Fail("daxQueries takes one to four DAX queries.");
                var maxRows = Math.Clamp((int?)args["maxRows"] ?? 250, 1, 1000);
                var results = new JsonArray();
                var anyError = false;
                foreach (var q in queries)
                {
                    var (tables, error) = PowerBiApi.Execute(d, q!);
                    if (error is not null)
                    {
                        anyError = true;
                        results.Add(new JsonObject { ["query"] = q, ["error"] = error });
                        continue;
                    }
                    var t = tables![0];
                    results.Add(new JsonObject
                    {
                        ["query"] = q,
                        ["columns"] = new JsonArray([.. t.Columns.Select(c => (JsonNode)c.Key)]),
                        ["rows"] = Json.Rows(t, includeNulls: true, max: maxRows),
                        ["rowCount"] = t.Rows.Count,
                        ["truncated"] = t.Rows.Count > maxRows,
                    });
                }
                return (new JsonObject { ["results"] = results }, anyError && results.Count == 1);
            }
        }
        throw new UnknownTool();
    }

    private static Dataset? Find(JsonObject args, Caller caller, Store store) =>
        store.Dataset((string?)args["artifactId"] ?? "") is { } hit && caller.CanQuery(hit.Workspace, hit.Dataset) ? hit.Dataset : null;

    private static JsonObject Result(JsonNode id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };

    private static JsonObject RpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };
}
