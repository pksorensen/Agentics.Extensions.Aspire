using System.Globalization;
using System.Text.Json.Nodes;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Data;

namespace Fabric.Emulator.Api;

/// <summary>The two error shapes: Power BI's nested <c>error</c>/<c>pbi.error</c>, and Fabric's flat one.</summary>
public enum ErrorStyle { PowerBi, Fabric }

public static class Errors
{
    public static IResult PowerBi(int status, string code, string? message = null)
    {
        var details = new JsonArray();
        if (message is not null) details.Add(new JsonObject { ["code"] = "DetailsMessage", ["detail"] = new JsonObject { ["type"] = 1, ["value"] = message } });
        var body = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["pbi.error"] = new JsonObject { ["code"] = code, ["parameters"] = new JsonObject(), ["details"] = details, ["exceptionCulprit"] = 1 },
            },
        };
        return Results.Json(body, statusCode: status);
    }

    public static IResult Fabric(int status, string code, string message) => Results.Json(new JsonObject
    {
        ["errorCode"] = code,
        ["message"] = message,
        ["requestId"] = Guid.NewGuid().ToString(),
        ["isRetriable"] = false,
    }, statusCode: status);

    public static IResult Of(ErrorStyle style, int status, string code, string message) =>
        style == ErrorStyle.PowerBi ? PowerBi(status, code, message) : Fabric(status, code, message);

    public static IResult Unauthorized(ErrorStyle style, string message) =>
        Of(style, 401, style == ErrorStyle.PowerBi ? "Unauthorized" : "Unauthorized", message);

    public static IResult Forbidden(ErrorStyle style, string message) =>
        Of(style, 403, style == ErrorStyle.PowerBi ? "PowerBINotAuthorizedException" : "InsufficientPrivileges", message);

    public static IResult NotFound(ErrorStyle style, string what) =>
        Of(style, 404, style == ErrorStyle.PowerBi ? "PowerBIEntityNotFound" : what.StartsWith("Workspace") ? "WorkspaceNotFound" : "ItemNotFound", $"{what} was not found.");

    /// <summary>The 400 executeQueries answers for a DAX error, as Power BI shapes it.</summary>
    public static IResult Dax(string message) => Results.Json(new JsonObject
    {
        ["error"] = new JsonObject
        {
            ["code"] = "DatasetExecuteQueriesError",
            ["pbi.error"] = new JsonObject
            {
                ["code"] = "DatasetExecuteQueriesError",
                ["parameters"] = new JsonObject(),
                ["details"] = new JsonArray(
                    new JsonObject { ["code"] = "DetailsMessage", ["detail"] = new JsonObject { ["type"] = 1, ["value"] = message } },
                    new JsonObject { ["code"] = "AnalysisServicesErrorCode", ["detail"] = new JsonObject { ["type"] = 1, ["value"] = "3238920193" } }),
                ["exceptionCulprit"] = 1,
            },
        },
    }, statusCode: 400);
}

/// <summary>A request's caller, workspace and model, once it has been allowed through.</summary>
public sealed record Access(Caller Caller, Workspace Workspace, Dataset? Dataset);

public static class Gate
{
    public static async Task<(Caller? Caller, IResult? Error)> CallerAsync(HttpContext http, ErrorStyle style)
    {
        var (caller, error) = await http.RequestServices.GetRequiredService<Callers>().ResolveAsync(http);
        if (caller is null)
        {
            var config = http.RequestServices.GetRequiredService<EmulatorConfig>();
            http.Response.Headers.WWWAuthenticate =
                $"Bearer authorization_uri=\"{config.Authority}/oauth2/v2.0/authorize\", resource_metadata=\"{McpServer.Origin(http, config)}/.well-known/oauth-protected-resource\", error=\"invalid_token\", error_description=\"{error}\"";
            return (null, Errors.Unauthorized(style, error ?? "Unauthorized."));
        }
        return (caller, null);
    }

    /// <summary>
    /// Resolves a workspace (by id, or the model's own when <paramref name="workspaceId"/> is null) and
    /// optionally a model in it. 401 without a valid token, 404 when it does not exist, 403 when the
    /// caller has no role (or, for a write, only Viewer).
    /// </summary>
    public static async Task<(Access? Access, IResult? Error)> ResolveAsync(HttpContext http, ErrorStyle style, string? workspaceId, string? datasetId, bool write = false)
    {
        var (caller, error) = await CallerAsync(http, style);
        if (caller is null) return (null, error);
        var store = http.RequestServices.GetRequiredService<Store>();

        Workspace? workspace;
        Dataset? dataset = null;
        if (workspaceId is not null)
        {
            workspace = store.Workspace(workspaceId);
            if (workspace is null) return (null, Errors.NotFound(style, $"Workspace '{workspaceId}'"));
            if (datasetId is not null)
            {
                dataset = workspace.Datasets.FirstOrDefault(d => string.Equals(d.Id, datasetId, StringComparison.OrdinalIgnoreCase));
                if (dataset is null) return (null, Errors.NotFound(style, $"{(style == ErrorStyle.PowerBi ? "Dataset" : "Item")} '{datasetId}'"));
            }
        }
        else if (datasetId is not null)
        {
            if (store.Dataset(datasetId) is not { } found) return (null, Errors.NotFound(style, $"Dataset '{datasetId}'"));
            (workspace, dataset) = found;
        }
        else throw new ArgumentException("A workspace or a dataset is needed.");

        // A permission on the model (shared with them, as Build or Read) lets a caller read and query it, not its workspace.
        var shared = dataset is not null && !write && caller.PermissionOn(dataset) is not null;
        if (!caller.CanRead(workspace) && !shared)
            return (null, Errors.Forbidden(style, $"{caller.Display} has no role in workspace '{workspace.Name}'{(dataset is null ? "" : $" and no permission on '{dataset.Name}'")}."));
        if (write && !caller.CanWrite(workspace))
            return (null, Errors.Forbidden(style, $"{caller.Display} is a Viewer in workspace '{workspace.Name}'; this needs Contributor or more."));
        return (new Access(caller, workspace, dataset), null);
    }
}

/// <summary>How values are written in executeQueries results.</summary>
public static class Json
{
    public static JsonNode? Value(object? v) => v switch
    {
        null => null,
        double d when double.IsPositiveInfinity(d) => JsonValue.Create("Infinity"),
        double d when double.IsNegativeInfinity(d) => JsonValue.Create("-Infinity"),
        double d when double.IsNaN(d) => JsonValue.Create("NaN"),
        double d => JsonValue.Create(d),
        long l => JsonValue.Create(l),
        bool b => JsonValue.Create(b),
        DateTime dt => JsonValue.Create(dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(Values.ToText(v)),
    };

    /// <summary>One table as executeQueries writes it: an array of row objects keyed <c>Table[Column]</c> or <c>[Name]</c>.</summary>
    public static JsonArray Rows(TableValue table, bool includeNulls, int? max = null)
    {
        var rows = new JsonArray();
        var keys = table.Columns.Select(c => c.Key).ToArray();
        foreach (var row in max is { } m ? table.Rows.Take(m) : table.Rows)
        {
            var obj = new JsonObject();
            for (var i = 0; i < keys.Length; i++)
            {
                if (row.Values[i] is null && !includeNulls) continue;
                obj[keys[i]] = Value(row.Values[i]);
            }
            rows.Add(obj);
        }
        return rows;
    }
}
