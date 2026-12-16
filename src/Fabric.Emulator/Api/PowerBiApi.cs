using System.Text.Json.Nodes;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Data;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Api;

/// <summary>
/// The Power BI REST API at <c>/v1.0/myorg</c>: groups, datasets, tables, executeQueries, push rows and a
/// refresh stub. Every dataset route answers both with and without <c>/groups/{groupId}</c>.
/// </summary>
public static class PowerBiApi
{
    public const int MaxRows = 100_000;
    public const int MaxValues = 1_000_000;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/v1.0/myorg");

        api.MapGet("/groups", ListGroups);
        api.MapGet("/groups/{groupId}", GetGroup);
        api.MapGet("/datasets", ListAllDatasets);
        api.MapGet("/groups/{groupId}/datasets", ListDatasets);
        api.MapPost("/groups/{groupId}/datasets", CreatePushDataset);

        foreach (var prefix in new[] { "", "/groups/{groupId}" })
        {
            api.MapGet(prefix + "/datasets/{datasetId}", GetDataset);
            api.MapDelete(prefix + "/datasets/{datasetId}", DeleteDataset);
            api.MapGet(prefix + "/datasets/{datasetId}/tables", ListTables);
            api.MapPost(prefix + "/datasets/{datasetId}/executeQueries", ExecuteQueries);
            api.MapPost(prefix + "/datasets/{datasetId}/tables/{tableName}/rows", PostRows);
            api.MapDelete(prefix + "/datasets/{datasetId}/tables/{tableName}/rows", DeleteRows);
            api.MapPost(prefix + "/datasets/{datasetId}/refreshes", Refresh);
            api.MapGet(prefix + "/datasets/{datasetId}/refreshes", ListRefreshes);
            api.MapGet(prefix + "/datasets/{datasetId}/users", ListDatasetUsers);
            api.MapPost(prefix + "/datasets/{datasetId}/users", (HttpContext h, Store s, string? groupId, string datasetId) => PutDatasetUser(h, s, groupId, datasetId, add: true));
            api.MapPut(prefix + "/datasets/{datasetId}/users", (HttpContext h, Store s, string? groupId, string datasetId) => PutDatasetUser(h, s, groupId, datasetId, add: false));
        }
    }

    private static string Origin(HttpContext http) => $"{http.Request.Scheme}://{http.Request.Host}";

    private static JsonObject Group(Workspace w) => new()
    {
        ["id"] = w.Id,
        ["isReadOnly"] = false,
        ["isOnDedicatedCapacity"] = true,
        ["capacityId"] = EmulatorCapacity.Id,
        ["defaultDatasetStorageFormat"] = "Small",
        ["name"] = w.Name,
    };

    public static JsonObject DatasetJson(HttpContext http, Workspace w, Dataset d) => new()
    {
        ["id"] = d.Id,
        ["name"] = d.Name,
        ["webUrl"] = $"{Origin(http)}/groups/{w.Id}/datasets/{d.Id}",
        ["addRowsAPIEnabled"] = true,
        ["configuredBy"] = d.ConfiguredBy,
        ["isRefreshable"] = d.Origin == "seed",
        ["isEffectiveIdentityRequired"] = false,
        ["isEffectiveIdentityRolesRequired"] = false,
        ["isOnPremGatewayRequired"] = false,
        ["targetStorageMode"] = "Abf",
        ["createdDate"] = d.CreatedDate.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
        ["description"] = "",
    };

    private static JsonObject List(HttpContext http, string context, JsonArray value) => new()
    {
        ["@odata.context"] = $"{Origin(http)}/v1.0/myorg/$metadata#{context}",
        ["value"] = value,
    };

    private static async Task<IResult> ListGroups(HttpContext http, Store store, int? top, int? skip)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.PowerBi);
        if (caller is null) return error!;
        var groups = store.Workspaces.Where(caller.CanRead).Skip(skip ?? 0).Take(top ?? int.MaxValue).Select(w => (JsonNode)Group(w));
        return Results.Json(List(http, "groups", [.. groups]));
    }

    private static async Task<IResult> GetGroup(HttpContext http, string groupId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, null);
        return access is null ? error! : Results.Json(Group(access.Workspace));
    }

    private static async Task<IResult> ListAllDatasets(HttpContext http, Store store)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.PowerBi);
        if (caller is null) return error!;
        var all = store.Workspaces.SelectMany(w => w.Datasets.Where(d => caller.CanQuery(w, d)).Select(d => (JsonNode)DatasetJson(http, w, d)));
        return Results.Json(List(http, "datasets", [.. all]));
    }

    private static async Task<IResult> ListDatasets(HttpContext http, string groupId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, null);
        if (access is null) return error!;
        return Results.Json(List(http, $"groups/{groupId}/datasets", [.. access.Workspace.Datasets.Select(d => (JsonNode)DatasetJson(http, access.Workspace, d))]));
    }

    private static async Task<IResult> GetDataset(HttpContext http, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId);
        return access is null ? error! : Results.Json(DatasetJson(http, access.Workspace, access.Dataset!));
    }

    public static readonly string[] AccessRights = ["None", "Read", "ReadExplore", "ReadReshare", "ReadReshareExplore", "ReadWrite", "ReadWriteExplore", "ReadWriteReshare", "ReadWriteReshareExplore"];

    public static JsonObject DatasetUserJson(DatasetUser u) => new()
    {
        ["identifier"] = u.Identifier,
        ["principalType"] = u.PrincipalType,
        ["datasetUserAccessRight"] = u.AccessRight,
        ["displayName"] = u.DisplayName ?? u.Identifier,
        ["emailAddress"] = u.PrincipalType == "User" && u.Identifier.Contains('@') ? u.Identifier : null,
    };

    /// <summary>Get Dataset Users: who has a permission on the model itself. Needs a role in its workspace.</summary>
    private static async Task<IResult> ListDatasetUsers(HttpContext http, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId);
        if (access is null) return error!;
        if (!access.Caller.CanRead(access.Workspace)) return Errors.Forbidden(ErrorStyle.PowerBi, $"{access.Caller.Display} has no role in workspace '{access.Workspace.Name}'.");
        return Results.Json(List(http, "datasetUsers", [.. access.Dataset!.Users.Select(u => (JsonNode)DatasetUserJson(u))]));
    }

    /// <summary>
    /// Post (grant) or Put (update; <c>None</c> removes) Dataset User: <c>{"identifier","principalType","datasetUserAccessRight"}</c>.
    /// Needs Member or Admin in the model's workspace. <c>displayName</c> is the emulator's own, for the portal.
    /// </summary>
    private static async Task<IResult> PutDatasetUser(HttpContext http, Store store, string? groupId, string datasetId, bool add)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId, write: true);
        if (access is null) return error!;
        if (Roles.Rank(access.Caller.RoleIn(access.Workspace)) < 3)
            return Errors.Forbidden(ErrorStyle.PowerBi, $"Only a Member or Admin of '{access.Workspace.Name}' can share {access.Dataset!.Name}.");
        var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? throw new InvalidDataException("The body must be a JSON object.");
        var identifier = (string?)body["identifier"];
        var type = (string?)body["principalType"] ?? "User";
        var right = AccessRights.FirstOrDefault(r => r.Equals((string?)body["datasetUserAccessRight"], StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrWhiteSpace(identifier)) return Errors.PowerBi(400, "InvalidRequest", "identifier is required.");
        if (type is not ("User" or "Group" or "App")) return Errors.PowerBi(400, "InvalidRequest", "principalType is User, Group or App.");
        if (right is null) return Errors.PowerBi(400, "InvalidRequest", $"datasetUserAccessRight is one of {string.Join(", ", AccessRights)}.");
        var dataset = access.Dataset!;
        store.Change(() =>
        {
            var at = dataset.Users.FindIndex(u => u.Identifier.Equals(identifier, StringComparison.OrdinalIgnoreCase));
            if (at >= 0) dataset.Users.RemoveAt(at);
            if (right != "None") dataset.Users.Add(new DatasetUser(identifier, type, right, (string?)body["displayName"]));
        });
        return Results.Ok();
    }

    private static async Task<IResult> DeleteDataset(HttpContext http, Store store, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId, write: true);
        if (access is null) return error!;
        store.Delete(access.Workspace, access.Dataset!);
        return Results.Ok();
    }

    /// <summary>Push dataset: <c>{"name","tables":[{"name","columns":[{"name","dataType"}],"measures":[…]}],"relationships":[…]}</c>.</summary>
    private static async Task<IResult> CreatePushDataset(HttpContext http, Store store, string groupId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, null, write: true);
        if (access is null) return error!;
        var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject;
        if (body is null || (string?)body["name"] is not { Length: > 0 } name)
            return Errors.PowerBi(400, "InvalidRequest", "The dataset needs a name.");
        var model = new ModelDefinition { Name = name };
        foreach (var t in body["tables"]?.AsArray() ?? [])
        {
            var table = new TableDefinition { Name = (string?)t?["name"] ?? throw new InvalidDataException("A table needs a name.") };
            foreach (var c in t!["columns"]?.AsArray() ?? [])
                table.Columns.Add(new ColumnDefinition { Name = (string)c!["name"]!, DataType = DataTypes.Parse((string?)c["dataType"]), FormatString = (string?)c["formatString"] });
            foreach (var m in t["measures"]?.AsArray() ?? [])
                table.Measures.Add(new MeasureDefinition { Name = (string)m!["name"]!, Expression = (string)m["expression"]!, FormatString = (string?)m["formatString"] });
            model.Tables.Add(table);
        }
        foreach (var r in body["relationships"]?.AsArray() ?? [])
            model.Relationships.Add(new RelationshipDefinition
            {
                Name = (string?)r!["name"] ?? Guid.NewGuid().ToString(),
                FromTable = (string)r["fromTable"]!, FromColumn = (string)r["fromColumn"]!,
                ToTable = (string)r["toTable"]!, ToColumn = (string)r["toColumn"]!,
            });
        var dataset = store.AddUpload(access.Workspace, model, null, access.Caller.Display, null);
        return Results.Json(DatasetJson(http, access.Workspace, dataset), statusCode: 201);
    }

    private static async Task<IResult> ListTables(HttpContext http, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId);
        if (access is null) return error!;
        var tables = access.Dataset!.Model.Tables.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["columns"] = new JsonArray([.. t.Columns.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["dataType"] = DataTypes.RestName(c.DataType) })]),
            ["measures"] = new JsonArray([.. t.Measures.Select(m => (JsonNode)new JsonObject { ["name"] = m.Name, ["expression"] = m.Expression })]),
            ["isHidden"] = t.IsHidden,
        });
        return Results.Json(List(http, $"datasets('{datasetId}')/tables", [.. tables]));
    }

    private static async Task<IResult> ExecuteQueries(HttpContext http, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId);
        if (access is null) return error!;
        JsonObject? body;
        try { body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject; }
        catch (System.Text.Json.JsonException) { body = null; }
        var queries = body?["queries"] as JsonArray;
        if (queries is null || queries.Count == 0)
            return Errors.PowerBi(400, "InvalidRequest", "The request body needs \"queries\": [{\"query\": \"EVALUATE …\"}].");
        if (queries.Count > 1)
            return Errors.PowerBi(400, "InvalidRequest", "Only one query is supported per request.");
        var query = (string?)queries[0]?["query"];
        if (string.IsNullOrWhiteSpace(query)) return Errors.PowerBi(400, "InvalidRequest", "The query is empty.");
        var includeNulls = (bool?)body?["serializerSettings"]?["includeNulls"] ?? false;
        if ((string?)body?["impersonatedUserName"] is { Length: > 0 } impersonated)
            return Errors.Dax($"impersonatedUserName '{impersonated}' asks for row-level security, which this emulator does not apply. Leave it out, or test row-level security against the Power BI service.");

        var (result, daxError) = Execute(access.Dataset!, query);
        if (daxError is not null) return Errors.Dax(daxError);
        return Results.Json(new JsonObject { ["results"] = new JsonArray(Shape(result!, includeNulls)) });
    }

    public static (IReadOnlyList<TableValue>? Tables, string? Error) Execute(Dataset dataset, string query)
    {
        try { return (new DaxEngine(dataset).Execute(query), null); }
        catch (DaxException e) { return (null, e.Message); }
    }

    /// <summary>One result: its table, or the in-band error Power BI gives for more than one table or too many rows.</summary>
    public static JsonObject Shape(IReadOnlyList<TableValue> tables, bool includeNulls)
    {
        if (tables.Count > 1)
            return InBandError("DaxResultsetCountNotSupported", "The query returned more than one table. executeQueries supports one EVALUATE per query.");
        var table = tables[0];
        if (table.Rows.Count > MaxRows)
            return InBandError("DaxRowCountNotSupported", $"The query returned {table.Rows.Count:N0} rows; the limit is {MaxRows:N0}.");
        if ((long)table.Rows.Count * table.Columns.Count > MaxValues)
            return InBandError("DaxRowCountNotSupported", $"The query returned more than {MaxValues:N0} values.");
        return new JsonObject { ["tables"] = new JsonArray(new JsonObject { ["rows"] = Json.Rows(table, includeNulls) }) };
    }

    private static JsonObject InBandError(string code, string message) => new()
    {
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["pbi.error"] = new JsonObject
            {
                ["code"] = code,
                ["parameters"] = new JsonObject(),
                ["details"] = new JsonArray(new JsonObject { ["code"] = "DetailsMessage", ["detail"] = new JsonObject { ["type"] = 1, ["value"] = message } }),
            },
        },
    };

    private static async Task<IResult> PostRows(HttpContext http, Store store, string? groupId, string datasetId, string tableName)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId, write: true);
        if (access is null) return error!;
        var table = access.Dataset!.Model.FindTable(tableName);
        if (table is null) return Errors.NotFound(ErrorStyle.PowerBi, $"Table '{tableName}'");
        try
        {
            var body = await JsonNode.ParseAsync(http.Request.Body);
            if (body?["rows"] is not JsonArray rows) return Errors.PowerBi(400, "InvalidRequest", "The request body needs \"rows\": [ … ].");
            store.AddRows(access.Dataset, table, rows);
            return Results.Ok();
        }
        catch (Exception e) when (e is InvalidDataException or System.Text.Json.JsonException)
        {
            return Errors.PowerBi(400, "InvalidRequest", e.Message);
        }
    }

    private static async Task<IResult> DeleteRows(HttpContext http, Store store, string? groupId, string datasetId, string tableName)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId, write: true);
        if (access is null) return error!;
        var table = access.Dataset!.Model.FindTable(tableName);
        if (table is null) return Errors.NotFound(ErrorStyle.PowerBi, $"Table '{tableName}'");
        store.ClearRows(access.Dataset, table);
        return Results.Ok();
    }

    /// <summary>A refresh has nothing to pull from; it is recorded and completes at once.</summary>
    private static async Task<IResult> Refresh(HttpContext http, Store store, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId, write: true);
        if (access is null) return error!;
        access.Dataset!.LastRefresh = DateTime.UtcNow;
        store.Persist(access.Dataset, access.Dataset.Model.Tables.FirstOrDefault());
        http.Response.Headers["RequestId"] = Guid.NewGuid().ToString();
        return Results.Accepted();
    }

    private static async Task<IResult> ListRefreshes(HttpContext http, string? groupId, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.PowerBi, groupId, datasetId);
        if (access is null) return error!;
        var value = new JsonArray();
        if (access.Dataset!.LastRefresh is { } at)
            value.Add(new JsonObject
            {
                ["requestId"] = Guid.NewGuid().ToString(),
                ["id"] = 1,
                ["refreshType"] = "ViaApi",
                ["startTime"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["endTime"] = at.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
                ["status"] = "Completed",
            });
        return Results.Json(List(http, "refreshes", value));
    }
}

public static class EmulatorCapacity
{
    public const string Id = "00000000-0000-4000-8000-0000000ca9ac";
}
