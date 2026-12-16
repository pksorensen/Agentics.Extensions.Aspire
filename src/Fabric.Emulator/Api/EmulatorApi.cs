using System.Text.Json.Nodes;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Data;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Api;

/// <summary>
/// The emulator's own API under <c>/_emulator</c>, used by the portal and by scripts: who am I, the
/// workspace tree, model upload, the model's schema, a data preview, and filling data (generate, CSV, reset).
/// </summary>
public static class EmulatorApi
{
    public const long MaxUploadBytes = 200L * 1024 * 1024;

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/_emulator");
        api.MapGet("/me", Me);
        api.MapGet("/workspaces", Tree);
        api.MapGet("/shared", Shared);
        api.MapPost("/workspaces/{workspaceId}/models", Upload).DisableAntiforgery();
        api.MapGet("/models/{datasetId}", Schema);
        api.MapDelete("/models/{datasetId}", Delete);
        api.MapGet("/models/{datasetId}/tables/{table}/rows", Preview);
        api.MapGet("/models/{datasetId}/tables/{table}/csv", DownloadCsv);
        api.MapPost("/models/{datasetId}/tables/{table}/csv", UploadCsv).DisableAntiforgery();
        api.MapPost("/models/{datasetId}/generate", Generate);
        api.MapPost("/models/{datasetId}/reset", Reset);
        api.MapPost("/models/{datasetId}/evaluate", EvaluateMeasures);
    }

    private static async Task<IResult> Me(HttpContext http, EmulatorConfig config)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;
        return Results.Json(new JsonObject
        {
            ["name"] = caller.Name,
            ["upn"] = caller.Upn,
            ["objectId"] = caller.ObjectId,
            ["appId"] = caller.AppId,
            ["anonymous"] = caller.Anonymous,
            ["emulator"] = config.Name,
            ["tenant"] = config.RequiresAuth,
            ["signInWithTenant"] = config.SignIn is not null,
            ["banner"] = config.Banner,
        });
    }

    private static async Task<IResult> Tree(HttpContext http, Store store)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;
        var list = new JsonArray();
        foreach (var w in store.Workspaces.Where(caller.CanRead))
        {
            var ws = FabricApi.WorkspaceJson(w);
            ws["role"] = caller.RoleIn(w);
            ws["members"] = new JsonArray([.. w.Members.Select(m => (JsonNode)new JsonObject { ["principal"] = m.Principal, ["displayName"] = m.DisplayName, ["kind"] = m.Kind, ["role"] = Roles.Normalize(m.Role) })]);
            ws["origin"] = w.Origin;
            ws["apps"] = new JsonArray([.. w.Items.Select(i =>
            {
                var item = FabricApi.ItemJson(i);
                item["createdBy"] = i.CreatedBy;
                item["createdDate"] = i.CreatedDate;
                return (JsonNode)item;
            })]);
            ws["items"] = new JsonArray([.. w.Datasets.Select(d =>
            {
                var item = FabricApi.ItemJson(w, d);
                item["origin"] = d.Origin;
                item["configuredBy"] = d.ConfiguredBy;
                item["rows"] = d.RowCount;
                item["tables"] = d.Model.Tables.Count;
                item["measures"] = d.Model.Tables.Sum(t => t.Measures.Count);
                item["lastRefresh"] = d.LastRefresh;
                item["resettable"] = d.Origin == "seed";
                return (JsonNode)item;
            })]);
            list.Add(ws);
        }
        return Results.Json(list);
    }

    /// <summary>Models shared with the caller (a permission on the model) in workspaces where they have no role.</summary>
    private static async Task<IResult> Shared(HttpContext http, Store store)
    {
        var (caller, error) = await Gate.CallerAsync(http, ErrorStyle.Fabric);
        if (caller is null) return error!;
        if (caller.Anonymous) return Results.Json(new JsonArray());
        return Results.Json(new JsonArray([.. store.Workspaces.Where(w => !caller.CanRead(w)).SelectMany(w => w.Datasets
            .Where(d => caller.PermissionOn(d) is not null)
            .Select(d => (JsonNode)new JsonObject { ["id"] = d.Id, ["displayName"] = d.Name, ["workspaceId"] = w.Id, ["workspaceName"] = w.Name, ["permission"] = caller.PermissionOn(d) }))]));
    }

    /// <summary>Multipart: <c>file</c> (.pbit, zipped .pbip, model.bim), optional <c>name</c> and <c>rows</c> to generate.</summary>
    private static async Task<IResult> Upload(HttpContext http, Store store, string workspaceId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        if (!http.Request.HasFormContentType) return Errors.Fabric(400, "InvalidRequest", "Upload the model as multipart/form-data with a 'file' field.");
        var form = await http.Request.ReadFormAsync();
        var file = form.Files["file"] ?? form.Files.FirstOrDefault();
        if (file is null) return Errors.Fabric(400, "InvalidRequest", "No file was uploaded.");
        if (file.Length > MaxUploadBytes) return Errors.Fabric(413, "RequestTooLarge", "The file is larger than 200 MB.");
        try
        {
            await using var stream = file.OpenReadStream();
            var model = ModelLoader.LoadUpload(stream, file.FileName);
            var rows = int.TryParse(form["rows"], out var n) ? Math.Clamp(n, 0, 1_000_000) : 0;
            var name = form["name"].ToString();
            var dataset = store.AddUpload(access.Workspace, model, string.IsNullOrWhiteSpace(name) ? null : name, access.Caller.Display, rows);
            return Results.Json(FabricApi.ItemJson(access.Workspace, dataset), statusCode: 201);
        }
        catch (ModelFormatException e) { return Errors.Fabric(400, file.FileName.EndsWith(".pbix", StringComparison.OrdinalIgnoreCase) ? "PbixNotSupported" : "InvalidModel", e.Message); }
        catch (InvalidDataException e) { return Errors.Fabric(400, "InvalidModel", e.Message); }
    }

    public static JsonObject SchemaJson(Dataset d) => new()
    {
        ["id"] = d.Id,
        ["name"] = d.Name,
        ["workspaceId"] = d.WorkspaceId,
        ["culture"] = d.Model.Culture,
        ["tables"] = new JsonArray([.. d.Model.Tables.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["description"] = t.Description,
            ["isHidden"] = t.IsHidden,
            ["calculated"] = t.IsCalculated,
            ["rows"] = d.RowsOf(t).Count,
            ["source"] = d.CsvTables.Contains(t.Name) ? "csv" : null,
            ["columns"] = new JsonArray([.. t.Columns.Select(c => (JsonNode)new JsonObject
            {
                ["name"] = c.Name,
                ["dataType"] = DataTypes.RestName(c.DataType),
                ["isHidden"] = c.IsHidden,
                ["formatString"] = c.FormatString,
                ["calculated"] = c.Expression is not null,
                ["expression"] = c.Expression,
                ["error"] = d.ColumnError(t, c),
            })]),
            ["measures"] = new JsonArray([.. t.Measures.Select(m => (JsonNode)new JsonObject
            {
                ["name"] = m.Name,
                ["expression"] = m.Expression,
                ["formatString"] = m.FormatString,
                ["displayFolder"] = m.DisplayFolder,
                ["isHidden"] = m.IsHidden,
            })]),
        })]),
        ["relationships"] = new JsonArray([.. d.Model.Relationships.Select(r => (JsonNode)new JsonObject
        {
            ["name"] = r.Name,
            ["fromTable"] = r.FromTable,
            ["fromColumn"] = r.FromColumn,
            ["toTable"] = r.ToTable,
            ["toColumn"] = r.ToColumn,
            ["isActive"] = r.IsActive,
            ["crossFilteringBehavior"] = r.CrossFilteringBehavior,
            ["cardinality"] = $"{r.FromCardinality}To{r.ToCardinality}",
            ["evaluated"] = !r.FiltersBothWays,
        })]),
        ["limitations"] = new JsonArray([.. Limitations(d).Select(x => (JsonNode)x)]),
    };

    /// <summary>What in this model the emulator does not evaluate, said plainly so nobody trusts a number it cannot give.</summary>
    public static IEnumerable<string> Limitations(Dataset d)
    {
        foreach (var t in d.Model.Tables.Where(t => t.IsCalculated))
            yield return $"'{t.Name}' is a calculated table; queries that use it return an error.";
        foreach (var r in d.Model.Relationships.Where(r => r.IsActive && r.FiltersBothWays))
            yield return $"The relationship {r.Describe} filters both ways; queries that would need the many-to-one direction return an error.";
        foreach (var r in d.Model.Relationships.Where(r => r.IsActive && r.IsManyToMany))
            yield return $"The relationship {r.Describe} is many-to-many; RELATED across it returns an error.";
        if (d.Model.Roles.Count > 0)
            yield return $"Row-level security is not emulated: the roles {string.Join(", ", d.Model.Roles.Select(r => $"'{r}'"))} are not applied, every caller sees every row, and impersonatedUserName is refused.";
        foreach (var ((t, c), error) in d.ColumnErrors)
            yield return $"The calculated column '{t}'[{c}] could not be computed: {error}";
    }

    private static async Task<IResult> Schema(HttpContext http, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId);
        if (access is null) return error!;
        var schema = SchemaJson(access.Dataset!);
        schema["role"] = access.Caller.RoleIn(access.Workspace);
        schema["permission"] = access.Caller.PermissionOn(access.Dataset!);
        schema["workspaceId"] = access.Workspace.Id;
        schema["workspaceName"] = access.Workspace.Name;
        schema["users"] = new JsonArray([.. access.Dataset!.Users.Select(u => (JsonNode)PowerBiApi.DatasetUserJson(u))]);
        schema["members"] = new JsonArray([.. access.Workspace.Members.Select(m => (JsonNode)new JsonObject { ["principal"] = m.Principal, ["displayName"] = m.DisplayName, ["kind"] = m.Kind, ["role"] = Roles.Normalize(m.Role) })]);
        schema["resettable"] = access.Dataset!.Origin == "seed";
        return Results.Json(schema);
    }

    private static async Task<IResult> Delete(HttpContext http, Store store, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId, write: true);
        if (access is null) return error!;
        store.Delete(access.Workspace, access.Dataset!);
        return Results.NoContent();
    }

    private static async Task<IResult> Preview(HttpContext http, string datasetId, string table, int? top, int? skip)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId);
        if (access is null) return error!;
        var t = access.Dataset!.Model.FindTable(table);
        if (t is null) return Errors.NotFound(ErrorStyle.Fabric, $"Table '{table}'");
        var rows = access.Dataset.RowsOf(t);
        var page = rows.Skip(Math.Max(0, skip ?? 0)).Take(Math.Clamp(top ?? 100, 1, 1000));
        return Results.Json(new JsonObject
        {
            ["table"] = t.Name,
            ["total"] = rows.Count,
            ["columns"] = new JsonArray([.. t.Columns.Select(c => (JsonNode)new JsonObject { ["name"] = c.Name, ["dataType"] = DataTypes.RestName(c.DataType) })]),
            ["rows"] = new JsonArray([.. page.Select(r => (JsonNode)new JsonArray([.. r.Select(Json.Value)]))]),
        });
    }

    private static async Task<IResult> DownloadCsv(HttpContext http, string datasetId, string table)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId);
        if (access is null) return error!;
        var t = access.Dataset!.Model.FindTable(table);
        if (t is null) return Errors.NotFound(ErrorStyle.Fabric, $"Table '{table}'");
        return Results.File(System.Text.Encoding.UTF8.GetBytes(Csv.Write(t, access.Dataset.RowsOf(t))), "text/csv; charset=utf-8", t.Name + ".csv");
    }

    /// <summary>Replaces (or with <c>?append=true</c> adds to) a table's rows from CSV: a raw body or a multipart 'file'.</summary>
    private static async Task<IResult> UploadCsv(HttpContext http, Store store, string datasetId, string table, bool? append)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId, write: true);
        if (access is null) return error!;
        var t = access.Dataset!.Model.FindTable(table);
        if (t is null) return Errors.NotFound(ErrorStyle.Fabric, $"Table '{table}'");
        string text;
        if (http.Request.HasFormContentType)
        {
            var form = await http.Request.ReadFormAsync();
            var file = form.Files.FirstOrDefault();
            if (file is null) return Errors.Fabric(400, "InvalidRequest", "No file was uploaded.");
            using var reader = new StreamReader(file.OpenReadStream());
            text = await reader.ReadToEndAsync();
        }
        else
        {
            using var reader = new StreamReader(http.Request.Body);
            text = await reader.ReadToEndAsync();
        }
        try
        {
            store.ImportCsv(access.Dataset, t, text, append ?? false);
            return Results.Json(new JsonObject { ["table"] = t.Name, ["rows"] = access.Dataset.RowsOf(t).Count });
        }
        catch (InvalidDataException e) { return Errors.Fabric(400, "InvalidData", e.Message); }
    }

    /// <summary><c>{"rows": 5000, "seed": 42, "all": false}</c>: generated rows for every table not loaded from CSV.</summary>
    private static async Task<IResult> Generate(HttpContext http, Store store, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId, write: true);
        if (access is null) return error!;
        JsonNode? body = null;
        if (http.Request.ContentLength is > 0 || http.Request.Headers.TransferEncoding.Count > 0)
            try { body = await JsonNode.ParseAsync(http.Request.Body); } catch (System.Text.Json.JsonException) { }
        var rows = Math.Clamp((int?)body?["rows"] ?? 5000, 1, 1_000_000);
        var seed = (int?)body?["seed"] ?? 42;
        store.Generate(access.Dataset!, rows, seed, (bool?)body?["all"] ?? false);
        return Results.Json(SchemaJson(access.Dataset!));
    }

    private static async Task<IResult> Reset(HttpContext http, Store store, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId, write: true);
        if (access is null) return error!;
        var fresh = store.Reset(access.Dataset!);
        return fresh is null
            ? Errors.Fabric(400, "NotSeeded", "This model was uploaded, not seeded by the AppHost, so there is nothing to reset it to.")
            : Results.Json(SchemaJson(fresh));
    }

    /// <summary>Every model measure, evaluated over the whole model: a quick check that they all work.</summary>
    private static async Task<IResult> EvaluateMeasures(HttpContext http, string datasetId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, null, datasetId);
        if (access is null) return error!;
        var result = new JsonArray();
        foreach (var t in access.Dataset!.Model.Tables)
            foreach (var m in t.Measures)
            {
                var o = new JsonObject { ["table"] = t.Name, ["measure"] = m.Name };
                try { o["value"] = Json.Value(new DaxEngine(access.Dataset).EvaluateScalar($"[{m.Name.Replace("]", "]]")}]")); }
                catch (DaxException e) { o["error"] = e.Message; }
                result.Add(o);
            }
        return Results.Json(result);
    }
}
