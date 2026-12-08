using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fabric.Emulator.Data;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Api;

/// <summary>
/// The Fabric REST API at <c>/v1</c>: workspaces, items, semantic models, role assignments and
/// getDefinition (TMDL or TMSL parts, answered at once rather than as a long-running operation).
/// </summary>
public static class FabricApi
{
    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/v1");
        api.MapGet("/workspaces", ListWorkspaces);
        api.MapGet("/workspaces/{workspaceId}", GetWorkspace);
        api.MapGet("/workspaces/{workspaceId}/roleAssignments", ListRoles);
        api.MapGet("/workspaces/{workspaceId}/items", ListItems);
        api.MapGet("/workspaces/{workspaceId}/items/{itemId}", GetItem);
        api.MapPost("/workspaces/{workspaceId}/items/{itemId}/getDefinition", GetDefinition);
        api.MapGet("/workspaces/{workspaceId}/semanticModels", ListSemanticModels);
        api.MapGet("/workspaces/{workspaceId}/semanticModels/{itemId}", GetItem);
        api.MapPost("/workspaces/{workspaceId}/semanticModels/{itemId}/getDefinition", GetDefinition);
    }

    public static JsonObject WorkspaceJson(Workspace w) => new()
    {
        ["id"] = w.Id,
        ["displayName"] = w.Name,
        ["description"] = w.Description,
        ["type"] = "Workspace",
        ["capacityId"] = EmulatorCapacity.Id,
    };

    public static JsonObject ItemJson(Workspace w, Dataset d) => new()
    {
        ["id"] = d.Id,
        ["displayName"] = d.Name,
        ["description"] = "",
        ["type"] = "SemanticModel",
        ["workspaceId"] = w.Id,
    };

    private static JsonObject Page(JsonArray value) => new() { ["value"] = value, ["continuationToken"] = null, ["continuationUri"] = null };

    private static async Task<IResult> ListWorkspaces(HttpContext http, Store store, string? roles)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;
        var wanted = roles?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var list = store.Workspaces.Where(caller.CanRead)
            .Where(w => wanted is null || wanted.Contains(caller.RoleIn(w), StringComparer.OrdinalIgnoreCase))
            .Select(w => (JsonNode)WorkspaceJson(w));
        return Results.Json(Page([.. list]));
    }

    private static async Task<IResult> GetWorkspace(HttpContext http, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null);
        return access is null ? error! : Results.Json(WorkspaceJson(access.Workspace));
    }

    private static async Task<IResult> ListRoles(HttpContext http, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null);
        if (access is null) return error!;
        var value = access.Workspace.Members.Select(m => (JsonNode)new JsonObject
        {
            ["id"] = m.ObjectId ?? m.Principal,
            ["principal"] = new JsonObject
            {
                ["id"] = m.ObjectId ?? m.Principal,
                ["displayName"] = m.DisplayName ?? m.Principal,
                ["type"] = m.Kind,
                ["userDetails"] = m.Kind == "User" ? new JsonObject { ["userPrincipalName"] = m.Principal } : null,
                ["servicePrincipalDetails"] = m.Kind != "User" ? new JsonObject { ["aadAppId"] = m.Principal } : null,
            },
            ["role"] = Roles.Normalize(m.Role),
        });
        return Results.Json(Page([.. value]));
    }

    private static async Task<IResult> ListItems(HttpContext http, string workspaceId, string? type)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null);
        if (access is null) return error!;
        var items = type is null || type.Equals("SemanticModel", StringComparison.OrdinalIgnoreCase)
            ? access.Workspace.Datasets.Select(d => (JsonNode)ItemJson(access.Workspace, d))
            : [];
        return Results.Json(Page([.. items]));
    }

    private static async Task<IResult> ListSemanticModels(HttpContext http, string workspaceId) => await ListItems(http, workspaceId, "SemanticModel");

    private static async Task<IResult> GetItem(HttpContext http, string workspaceId, string itemId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, itemId);
        return access is null ? error! : Results.Json(ItemJson(access.Workspace, access.Dataset!));
    }

    /// <summary>
    /// The real service needs read and write on the model for this; here a Viewer may read the definition
    /// too, because an agent writing DAX needs the schema and Viewer is the role it usually has.
    /// </summary>
    private static async Task<IResult> GetDefinition(HttpContext http, string workspaceId, string itemId, string? format)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, itemId);
        if (access is null) return error!;
        if (format is not null && !format.Equals("TMDL", StringComparison.OrdinalIgnoreCase) && !format.Equals("TMSL", StringComparison.OrdinalIgnoreCase))
            return Errors.Fabric(400, "InvalidDefinitionFormat", $"Format '{format}' is not supported for a semantic model. Use TMDL or TMSL.");
        return Results.Json(new JsonObject { ["definition"] = new JsonObject { ["parts"] = Parts(access.Dataset!, format) } });
    }

    public static JsonArray Parts(Dataset dataset, string? format)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (format?.Equals("TMSL", StringComparison.OrdinalIgnoreCase) == true)
            files["model.bim"] = Tmsl(dataset.Model);
        else
            foreach (var (path, content) in TmdlWriter.Write(dataset.Model))
                if (path != "definition.pbism") files[path] = content;
        files["definition.pbism"] = """
            {
              "$schema": "https://developer.microsoft.com/json-schemas/fabric/item/semanticModel/definitionProperties/1.0.0/schema.json",
              "version": "5.0",
              "settings": {
                "qnaEnabled": false
              }
            }
            """;
        files[".platform"] = new JsonObject
        {
            ["$schema"] = "https://developer.microsoft.com/json-schemas/fabric/gitIntegration/platformProperties/2.0.0/schema.json",
            ["metadata"] = new JsonObject { ["type"] = "SemanticModel", ["displayName"] = dataset.Name },
            ["config"] = new JsonObject { ["version"] = "2.0", ["logicalId"] = dataset.Id },
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        return [.. files.Select(f => (JsonNode)new JsonObject
        {
            ["path"] = f.Key,
            ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(f.Value)),
            ["payloadType"] = "InlineBase64",
        })];
    }

    /// <summary>The model as TMSL (<c>model.bim</c>).</summary>
    public static string Tmsl(ModelDefinition model)
    {
        var tables = new JsonArray();
        foreach (var t in model.Tables)
        {
            var columns = new JsonArray();
            foreach (var c in t.Columns)
            {
                var col = new JsonObject { ["name"] = c.Name, ["dataType"] = DataTypes.Name(c.DataType) };
                if (c.Expression is not null) { col["type"] = "calculated"; col["expression"] = c.Expression; }
                else col["sourceColumn"] = c.SourceColumn ?? c.Name;
                if (c.FormatString is not null) col["formatString"] = c.FormatString;
                if (c.IsHidden) col["isHidden"] = true;
                columns.Add(col);
            }
            var table = new JsonObject { ["name"] = t.Name, ["columns"] = columns };
            if (t.Measures.Count > 0)
                table["measures"] = new JsonArray([.. t.Measures.Select(m =>
                {
                    var o = new JsonObject { ["name"] = m.Name, ["expression"] = m.Expression };
                    if (m.FormatString is not null) o["formatString"] = m.FormatString;
                    if (m.DisplayFolder is not null) o["displayFolder"] = m.DisplayFolder;
                    return (JsonNode)o;
                })]);
            if (t.IsHidden) table["isHidden"] = true;
            if (t.CalculatedExpression is { } calc)
                table["partitions"] = new JsonArray(new JsonObject { ["name"] = t.Name, ["source"] = new JsonObject { ["type"] = "calculated", ["expression"] = calc } });
            tables.Add(table);
        }
        var relationships = new JsonArray([.. model.Relationships.Select(r =>
        {
            var o = new JsonObject { ["name"] = r.Name, ["fromTable"] = r.FromTable, ["fromColumn"] = r.FromColumn, ["toTable"] = r.ToTable, ["toColumn"] = r.ToColumn };
            if (!r.IsActive) o["isActive"] = false;
            if (r.CrossFilteringBehavior != "OneDirection") o["crossFilteringBehavior"] = r.CrossFilteringBehavior;
            if (r.FromCardinality != "Many") o["fromCardinality"] = "one";
            if (r.ToCardinality != "One") o["toCardinality"] = "many";
            return (JsonNode)o;
        })]);
        return new JsonObject
        {
            ["name"] = model.Name,
            ["compatibilityLevel"] = 1601,
            ["model"] = new JsonObject { ["culture"] = model.Culture, ["tables"] = tables, ["relationships"] = relationships },
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
