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
        api.MapPost("/workspaces", CreateWorkspace);
        api.MapDelete("/workspaces/{workspaceId}", DeleteWorkspace);
        api.MapPost("/workspaces/{workspaceId}/roleAssignments", AddRole);
        api.MapPatch("/workspaces/{workspaceId}/roleAssignments/{assignmentId}", UpdateRole);
        api.MapDelete("/workspaces/{workspaceId}/roleAssignments/{assignmentId}", DeleteRole);
        api.MapPost("/workspaces/{workspaceId}/items", CreateItem);
        api.MapPatch("/workspaces/{workspaceId}/items/{itemId}", UpdateItem);
        api.MapDelete("/workspaces/{workspaceId}/items/{itemId}", DeleteItem);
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

    public static JsonObject ItemJson(FabricItem i) => new()
    {
        ["id"] = i.Id,
        ["displayName"] = i.DisplayName,
        ["description"] = i.Description,
        ["type"] = i.Type,
        ["workspaceId"] = i.WorkspaceId,
        ["properties"] = i.Properties.DeepClone(),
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
        var items = (type is null || type.Equals("SemanticModel", StringComparison.OrdinalIgnoreCase)
            ? access.Workspace.Datasets.Select(d => (JsonNode)ItemJson(access.Workspace, d))
            : []).Concat(access.Workspace.Items.Where(i => type is null || i.Type.Equals(type, StringComparison.OrdinalIgnoreCase)).Select(i => (JsonNode)ItemJson(i)));
        return Results.Json(Page([.. items]));
    }

    private static async Task<IResult> ListSemanticModels(HttpContext http, string workspaceId) => await ListItems(http, workspaceId, "SemanticModel");

    private static async Task<IResult> GetItem(HttpContext http, string workspaceId, string itemId)
    {
        if (await OtherItem(http, workspaceId, itemId, write: false) is ({ } found, _)) return Results.Json(ItemJson(found.Item));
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

    // ---- what the API writes: workspaces, role assignments, items (a Fabric app is an AppBackend) ----

    private static async Task<JsonObject> Body(HttpContext http) =>
        await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? throw new InvalidDataException("The body must be a JSON object.");

    private static async Task<((Access Access, FabricItem Item)? Found, IResult? Error)> OtherItem(HttpContext http, string workspaceId, string itemId, bool write)
    {
        var store = http.RequestServices.GetRequiredService<Store>();
        if (store.Item(itemId) is not { } hit || !hit.Workspace.Id.Equals(workspaceId, StringComparison.OrdinalIgnoreCase)) return (null, null);
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write);
        return access is null ? (null, error) : ((access, hit.Item), null);
    }

    private static MemberSeed? Me(Caller c, string role) =>
        c.Anonymous ? null : new MemberSeed(c.Upn ?? c.AppId ?? c.ObjectId ?? c.Name, c.ObjectId, role, c.IsApp ? "App" : "User", c.Name);

    /// <summary>Create Workspace: <c>{"displayName","description"}</c>. The caller becomes its Admin. A name is unique.</summary>
    private static async Task<IResult> CreateWorkspace(HttpContext http, Store store)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;
        var body = await Body(http);
        var name = ((string?)body["displayName"])?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 256) return Errors.Fabric(400, "InvalidInput", "displayName is required, at most 256 characters.");
        if (store.Workspaces.Any(w => w.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return Errors.Fabric(409, "WorkspaceNameAlreadyExists", $"A workspace called '{name}' already exists.");
        var w = store.CreateWorkspace(name, (string?)body["description"] ?? "", Me(caller, Roles.Admin));
        http.Response.Headers.Location = $"/v1/workspaces/{w.Id}";
        return Results.Json(WorkspaceJson(w), statusCode: 201);
    }

    private static async Task<IResult> DeleteWorkspace(HttpContext http, Store store, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        if (access.Caller.RoleIn(access.Workspace) != Roles.Admin) return Errors.Forbidden(ErrorStyle.Fabric, "Only an Admin can delete a workspace.");
        var content = http.RequestServices.GetRequiredService<AppContent>();
        foreach (var item in access.Workspace.Items.ToList()) content.Delete(item.Id);
        store.DeleteWorkspace(access.Workspace);
        return Results.Ok();
    }

    private static JsonObject RoleJson(MemberSeed m) => new()
    {
        ["id"] = m.ObjectId ?? m.Principal,
        ["principal"] = new JsonObject
        {
            ["id"] = m.ObjectId ?? m.Principal,
            ["displayName"] = m.DisplayName ?? m.Principal,
            ["type"] = m.Kind,
            ["userDetails"] = m.Kind == "User" ? new JsonObject { ["userPrincipalName"] = m.Principal } : null,
        },
        ["role"] = Roles.Normalize(m.Role),
    };

    private static bool Manager(Access a) => Roles.Rank(a.Caller.RoleIn(a.Workspace)) >= 3;

    private static MemberSeed? Assignment(Workspace w, string id) => w.Members.FirstOrDefault(m =>
        string.Equals(m.ObjectId, id, StringComparison.OrdinalIgnoreCase) || string.Equals(m.Principal, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Add Workspace Role Assignment: <c>{"principal":{"id","type"},"role"}</c>. <c>principal.id</c> may be an object id or, here,
    /// a sign-in name; <c>principal.userDetails.userPrincipalName</c> and <c>principal.displayName</c> are kept for display.
    /// A Group is listed and shown but has no members here, so it grants nobody access.
    /// </summary>
    private static async Task<IResult> AddRole(HttpContext http, Store store, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        if (!Manager(access)) return Errors.Forbidden(ErrorStyle.Fabric, "Only a Member or Admin can give people a role in this workspace.");
        var body = await Body(http);
        var p = body["principal"] as JsonObject;
        var id = ((string?)p?["id"])?.Trim();
        var type = (string?)p?["type"] ?? "User";
        var role = (string?)body["role"];
        if (string.IsNullOrEmpty(id)) return Errors.Fabric(400, "InvalidInput", "principal.id is required.");
        if (type is not ("User" or "Group" or "ServicePrincipal" or "ServicePrincipalProfile")) return Errors.Fabric(400, "InvalidInput", "principal.type is User, Group, ServicePrincipal or ServicePrincipalProfile.");
        if (Roles.Rank(role) == 0) return Errors.Fabric(400, "InvalidInput", "role is Admin, Member, Contributor or Viewer.");
        if (Assignment(access.Workspace, id) is not null) return Errors.Fabric(409, "PrincipalAlreadyHasWorkspaceRolePermissions", $"{id} already has a role in this workspace.");
        var upn = (string?)p!["userDetails"]?["userPrincipalName"] ?? (id.Contains('@') ? id : null);
        var member = new MemberSeed(upn ?? id, Guid.TryParse(id, out _) ? id : null, Roles.Normalize(role!), type == "ServicePrincipal" ? "App" : type, (string?)p["displayName"]);
        store.Change(() => access.Workspace.Members.Add(member));
        return Results.Json(RoleJson(member), statusCode: 201);
    }

    private static async Task<IResult> UpdateRole(HttpContext http, Store store, string workspaceId, string assignmentId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        if (!Manager(access)) return Errors.Forbidden(ErrorStyle.Fabric, "Only a Member or Admin can change roles in this workspace.");
        if (Assignment(access.Workspace, assignmentId) is not { } m) return Errors.Fabric(404, "WorkspaceRoleAssignmentNotFound", $"No role assignment '{assignmentId}'.");
        var role = (string?)(await Body(http))["role"];
        if (Roles.Rank(role) == 0) return Errors.Fabric(400, "InvalidInput", "role is Admin, Member, Contributor or Viewer.");
        var next = m with { Role = Roles.Normalize(role!) };
        store.Change(() => access.Workspace.Members[access.Workspace.Members.IndexOf(m)] = next);
        return Results.Json(RoleJson(next));
    }

    private static async Task<IResult> DeleteRole(HttpContext http, Store store, string workspaceId, string assignmentId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        if (!Manager(access)) return Errors.Forbidden(ErrorStyle.Fabric, "Only a Member or Admin can remove roles in this workspace.");
        if (Assignment(access.Workspace, assignmentId) is not { } m) return Errors.Fabric(404, "WorkspaceRoleAssignmentNotFound", $"No role assignment '{assignmentId}'.");
        store.Change(() => access.Workspace.Members.Remove(m));
        return Results.Ok();
    }

    /// <summary>
    /// Create Item: <c>{"displayName","type","description"}</c>, answered at once (201) rather than as a long-running operation.
    /// Any type but a semantic model, which is uploaded. <c>properties</c> is the emulator's own (an app's <c>url</c>).
    /// </summary>
    private static async Task<IResult> CreateItem(HttpContext http, Store store, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        var body = await Body(http);
        var name = ((string?)body["displayName"])?.Trim();
        var type = ((string?)body["type"])?.Trim();
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(type)) return Errors.Fabric(400, "InvalidInput", "displayName and type are required.");
        if (type.Equals("SemanticModel", StringComparison.OrdinalIgnoreCase)) return Errors.Fabric(400, "InvalidItemType", "Upload a semantic model in the portal or through /_emulator; it is not created empty.");
        if (access.Workspace.Items.Any(i => i.Type.Equals(type, StringComparison.OrdinalIgnoreCase) && i.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return Errors.Fabric(409, "ItemDisplayNameAlreadyInUse", $"An item of type {type} called '{name}' already exists in this workspace.");
        var item = new FabricItem
        {
            Id = Guid.NewGuid().ToString(), WorkspaceId = access.Workspace.Id, Type = type, DisplayName = name,
            Description = (string?)body["description"] ?? "", Properties = body["properties"]?.DeepClone() as JsonObject ?? [],
            CreatedBy = access.Caller.Display,
        };
        store.Change(() => access.Workspace.Items.Add(item));
        return Results.Json(ItemJson(item), statusCode: 201);
    }

    private static async Task<IResult> UpdateItem(HttpContext http, Store store, string workspaceId, string itemId)
    {
        var (found, error) = await OtherItem(http, workspaceId, itemId, write: true);
        if (error is not null) return error;
        if (found is not { } f) return Errors.NotFound(ErrorStyle.Fabric, $"Item '{itemId}'");
        var body = await Body(http);
        store.Change(() =>
        {
            if ((string?)body["displayName"] is { Length: > 0 } n) f.Item.DisplayName = n;
            if ((string?)body["description"] is { } d) f.Item.Description = d;
            if (body["properties"] is JsonObject p) foreach (var (k, v) in p) f.Item.Properties[k] = v?.DeepClone();
        });
        return Results.Json(ItemJson(f.Item));
    }

    private static async Task<IResult> DeleteItem(HttpContext http, Store store, string workspaceId, string itemId)
    {
        var (found, error) = await OtherItem(http, workspaceId, itemId, write: true);
        if (error is not null) return error;
        if (found is not { } f) return Errors.NotFound(ErrorStyle.Fabric, $"Item '{itemId}'");
        store.Change(() => f.Access.Workspace.Items.Remove(f.Item));
        http.RequestServices.GetRequiredService<AppContent>().Delete(f.Item.Id);
        return Results.Ok();
    }
}
