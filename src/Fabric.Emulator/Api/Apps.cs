using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Data;
using Fabric.Emulator.Model;
using Microsoft.AspNetCore.StaticFiles;

namespace Fabric.Emulator.Api;

/// <summary>
/// Fabric apps (<c>AppBackend</c> items) hosted by the emulator: their built files are uploaded to the item and served at
/// <c>/apps/{itemId}/</c> to people with a role in the app's workspace, and a <c>fabric-semanticmodel</c> connector the item
/// declares is answered at <c>/apps/{itemId}/connectors/{name}/executeQuery</c> as the signed-in caller (delegated, the only
/// mode Microsoft supports for semantic models). This is the emulator's own hosting, not Rayfin's backend.
/// </summary>
public static class Apps
{
    public const string Type = "AppBackend";
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static void Map(WebApplication app)
    {
        app.MapPut("/v1/workspaces/{workspaceId}/items/{itemId}/content", (HttpContext h, Store s, AppContent c, string workspaceId, string itemId) => Upload(h, s, c, workspaceId, itemId));
        app.MapPost("/_emulator/apps/{itemId}/content", (HttpContext h, Store s, AppContent c, string itemId) =>
            s.Item(itemId) is { } hit ? Upload(h, s, c, hit.Workspace.Id, itemId) : Task.FromResult(Errors.NotFound(ErrorStyle.Fabric, $"Item '{itemId}'"))).DisableAntiforgery();

        app.MapGet("/apps/_sdk/rayfin-emulated.js", (IWebHostEnvironment env) =>
            Results.File(env.WebRootFileProvider.GetFileInfo("sdk/rayfin-emulated.js").CreateReadStream(), "text/javascript; charset=utf-8"));
        app.MapPost("/apps/{itemId}/connectors/{name}/executeQuery", ExecuteQuery);
        app.MapGet("/apps/_session", Redeem);
        // Routing ignores a trailing slash, so /apps/{id} and /apps/{id}/ both land here; only the first is redirected,
        // because the app's relative asset paths need the slash.
        app.MapGet("/apps/{itemId}", (HttpContext h, Store s, AppContent c, EmulatorConfig cfg, Callers cs, string itemId) =>
            h.Request.Path.Value!.EndsWith('/') ? Serve(h, s, c, cfg, cs, itemId, null)
                : Task.FromResult(Results.Redirect($"/apps/{Uri.EscapeDataString(itemId)}/{h.Request.QueryString}")));
        app.MapGet("/apps/{itemId}/{**path}", Serve);
    }

    // ---------------------------------------------------------------- deploy

    /// <summary>
    /// Replaces an app's files: a zip (<c>application/zip</c>, a zipped <c>dist/</c> is fine) or JSON
    /// <c>{"files":{"index.html":"…"}}</c> and/or <c>{"parts":[{"path","payload","payloadType":"InlineBase64"}]}</c>.
    /// Needs Contributor or more in the app's workspace. <c>?stage=</c> and <c>?commit=</c> (or the same fields in the JSON)
    /// are recorded on the item with when and by whom it was deployed.
    /// </summary>
    private static async Task<IResult> Upload(HttpContext http, Store store, AppContent content, string workspaceId, string itemId)
    {
        var (access, error) = await Gate.ResolveAsync(http, ErrorStyle.Fabric, workspaceId, null, write: true);
        if (access is null) return error!;
        var item = access.Workspace.Items.FirstOrDefault(i => i.Id.Equals(itemId, StringComparison.OrdinalIgnoreCase));
        if (item is null) return Errors.NotFound(ErrorStyle.Fabric, $"Item '{itemId}'");
        if (!item.Type.Equals(Type, StringComparison.OrdinalIgnoreCase))
            return Errors.Fabric(400, "InvalidItemType", $"Only an {Type} (a Fabric app) has content to deploy; '{item.DisplayName}' is a {item.Type}.");

        Dictionary<string, byte[]> files;
        string? stage = http.Request.Query["stage"], commit = http.Request.Query["commit"];
        try
        {
            var type = http.Request.ContentType ?? "";
            if (type.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                var body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject ?? throw new InvalidDataException("The body must be a JSON object.");
                files = new(StringComparer.Ordinal);
                foreach (var (path, text) in body["files"] as JsonObject ?? [])
                    files[AppContent.Clean(path) ?? throw new InvalidDataException($"'{path}' is not an acceptable path in an app.")] = Encoding.UTF8.GetBytes((string?)text ?? "");
                foreach (var part in body["parts"] as JsonArray ?? [])
                {
                    var path = (string?)part?["path"];
                    if ((string?)part?["payloadType"] is { } pt && pt != "InlineBase64") throw new InvalidDataException("payloadType must be InlineBase64.");
                    files[AppContent.Clean(path) ?? throw new InvalidDataException($"'{path}' is not an acceptable path in an app.")] = Convert.FromBase64String((string?)part!["payload"] ?? "");
                }
                stage ??= (string?)body["stage"];
                commit ??= (string?)body["commit"];
            }
            else if (http.Request.HasFormContentType)
            {
                var form = await http.Request.ReadFormAsync();
                if (form.Files.FirstOrDefault() is not { } file) throw new InvalidDataException("Send the app as a zip in a field called file.");
                await using var s = file.OpenReadStream();
                using var m = new MemoryStream();
                await s.CopyToAsync(m);
                m.Position = 0;
                files = AppContent.FromZip(m);
                stage ??= form["stage"];
                commit ??= form["commit"];
            }
            else
            {
                using var m = new MemoryStream();
                await http.Request.Body.CopyToAsync(m);
                m.Position = 0;
                files = AppContent.FromZip(m);
            }
            if (!files.ContainsKey("index.html")) throw new InvalidDataException("The app needs an index.html at its root.");
            content.Put(item.Id, files);
        }
        catch (Exception e) when (e is InvalidDataException or FormatException or System.Text.Json.JsonException)
        {
            return Errors.Fabric(400, "InvalidDefinition", e.Message);
        }

        var at = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var deployment = new JsonObject
        {
            ["at"] = at, ["by"] = access.Caller.Display, ["files"] = files.Count, ["bytes"] = files.Sum(f => (long)f.Value.Length),
            ["stage"] = stage ?? (string?)item.Properties["stage"], ["commit"] = commit,
        };
        store.Change(() =>
        {
            item.Properties["deployedAt"] = at;
            item.Properties["deployedBy"] = access.Caller.Display;
            if (stage is { Length: > 0 }) item.Properties["stage"] = stage;
            if (commit is { Length: > 0 }) item.Properties["commit"] = commit; else item.Properties.Remove("commit");
            var history = item.Properties["deployments"] as JsonArray ?? [];
            history.Insert(0, deployment);
            while (history.Count > 10) history.RemoveAt(history.Count - 1);
            item.Properties["deployments"] = history.DeepClone();
        });
        return Results.Json(new JsonObject
        {
            ["id"] = item.Id, ["workspaceId"] = item.WorkspaceId, ["url"] = $"/apps/{item.Id}/", ["deployment"] = deployment.DeepClone(),
        });
    }

    // ---------------------------------------------------------------- serve

    private static (Workspace Workspace, FabricItem Item)? App(Store store, string itemId) =>
        store.Item(itemId) is { } hit && hit.Item.Type.Equals(Type, StringComparison.OrdinalIgnoreCase) ? hit : null;

    /// <summary>
    /// On the apps origin: swaps a one-time code from the portal for an app session, then opens the app. The portal's own
    /// cookie never reaches this origin, and the app session it sets is honoured only for <c>/apps</c> here.
    /// </summary>
    private static IResult Redeem(HttpContext http, EmulatorConfig config, Sessions sessions, string? code, string? returnTo)
    {
        if (!config.IsAppsHost(http)) return Results.NotFound();
        var to = !string.IsNullOrEmpty(returnTo) && returnTo.StartsWith("/apps/") && !returnTo.StartsWith("/apps/_") ? returnTo : null;
        if (to is null) return Page(config, 400, "Nothing to open", "This link does not name an app.");
        if (!sessions.Redeem(http, code))
            return config.PublicUrl is { } portal ? Results.Redirect(portal + to)   // expired or used: the portal hands over again
                : Page(config, 401, "Sign in to open this app", "This link has expired. Open the app from the portal again.");
        http.Response.Headers.CacheControl = "no-store";
        return Results.Redirect(to);
    }

    private static async Task<IResult> Serve(HttpContext http, Store store, AppContent content, EmulatorConfig config, Callers callers, string itemId, string? path)
    {
        // With an apps origin, the portal only hands the visitor over to it: apps never run next to the portal's session.
        if (config.AppsUrl is { } appsUrl && !config.IsAppsHost(http))
        {
            var target = http.Request.Path + http.Request.QueryString;
            if (!config.RequiresAuth) return Results.Redirect(appsUrl + target);
            var (portalCaller, _) = await callers.ResolveAsync(http);
            if (portalCaller is null)
                return config.SignIn is not null ? Results.Redirect("/signin?returnTo=" + Uri.EscapeDataString(target))
                    : Page(config, 401, "Sign in to open this app", "This app is only served to people signed in to the tenant.");
            var sessions = http.RequestServices.GetRequiredService<Sessions>();
            http.Response.Headers.CacheControl = "no-store";
            return Results.Redirect($"{appsUrl}/apps/_session?code={sessions.Handoff(portalCaller)}&returnTo={Uri.EscapeDataString(target)}");
        }

        if (App(store, itemId) is not { } app) return Page(config, 404, "App not found", $"There is no Fabric app with id {itemId}.");
        var (caller, _) = await callers.ResolveAsync(http);
        if (caller is null)
        {
            // On the apps origin, the portal signs the visitor in and hands them back.
            if (config.IsAppsHost(http) && config.PublicUrl is { } portal) return Results.Redirect(portal + http.Request.Path + http.Request.QueryString);
            if (config.SignIn is not null)
                return Results.Redirect("/signin?returnTo=" + Uri.EscapeDataString(http.Request.Path + http.Request.QueryString));
            return Page(config, 401, "Sign in to open this app", "This app is only served to people signed in to the tenant.");
        }
        if (!caller.CanRead(app.Workspace))
            return Page(config, 403, "You don't have access to this app",
                $"{caller.Display} has no role in workspace '{app.Workspace.Name}', where {app.Item.DisplayName} is published. Ask one of its admins for access.");
        if (!content.Has(app.Item.Id))
            return Page(config, 404, $"{app.Item.DisplayName} has not been deployed yet", "Upload its built files (rayfin up) to see it here.");

        path = string.IsNullOrEmpty(path) || path.EndsWith('/') ? (path ?? "") + "index.html" : path;
        var bytes = content.Read(app.Item.Id, path);
        if (bytes is null)
        {
            // A client-side route (no file extension) is the single-page app; a missing asset is a 404.
            if (Path.HasExtension(path)) return Results.NotFound();
            path = "index.html";
            bytes = content.Read(app.Item.Id, path);
            if (bytes is null) return Results.NotFound();
        }
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.Bytes(bytes, ContentTypes.TryGetContentType(path, out var type) ? type : "application/octet-stream");
    }

    private static IResult Page(EmulatorConfig config, int status, string title, string message) => Results.Content($$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>{{WebUtility.HtmlEncode(title)}} · Fabric emulator</title>
        <style>
          body{margin:0;font-family:"Segoe UI",system-ui,sans-serif;background:#f5f5f5;color:#242424;display:grid;place-items:center;min-height:100vh}
          .card{background:#fff;border-radius:8px;box-shadow:0 2px 10px rgba(0,0,0,.08);padding:32px 36px;width:420px}
          h1{font-size:20px;margin:0 0 8px} p{color:#616161;font-size:14px;line-height:1.5;margin:0 0 20px}
          .btn{display:inline-block;padding:8px 16px;border-radius:4px;background:#117865;color:#fff;text-decoration:none;font-size:14px}
          .tag{display:inline-block;font-size:11px;letter-spacing:.04em;text-transform:uppercase;color:#117865;background:#e0f2ef;border-radius:3px;padding:2px 6px;margin-bottom:12px}
        </style></head>
        <body><div class="card"><span class="tag">{{WebUtility.HtmlEncode(config.Banner ?? "Fabric emulator")}} · app</span><h1>{{WebUtility.HtmlEncode(title)}}</h1><p>{{WebUtility.HtmlEncode(message)}}</p><a class="btn" href="{{WebUtility.HtmlEncode((config.PublicUrl ?? "") + "/home")}}">Open the portal</a></div></body></html>
        """, "text/html; charset=utf-8", statusCode: status);

    // ---------------------------------------------------------------- connector

    /// <summary>
    /// A semantic-model connector's <c>executeQuery</c>, answered in the shape <c>@microsoft/rayfin-connector-fabric-semanticmodel</c>
    /// normalises to (<c>SemanticModelQueryResult</c>): <c>{status:"success", table:{columns:[{name,dataType}], rows:[[…]]}, requestId}</c>
    /// or <c>{status:"error", error:{category,message,code?,recoveryHint?}, requestId}</c>. It runs as the caller: they need a role in
    /// the app's workspace to use the app, and Read and Build on the model to query it.
    /// </summary>
    private static async Task<IResult> ExecuteQuery(HttpContext http, Store store, Callers callers, string itemId, string name)
    {
        var requestId = Guid.NewGuid().ToString();
        IResult Fail(int status, string category, string code, string message, string? hint = null)
        {
            var error = new JsonObject { ["category"] = category, ["code"] = code, ["message"] = message };
            if (hint is not null) error["recoveryHint"] = hint;
            return Results.Json(new JsonObject { ["status"] = "error", ["error"] = error, ["requestId"] = requestId }, statusCode: status);
        }

        var (caller, authError) = await callers.ResolveAsync(http);
        if (caller is null) return Fail(401, "api", "Unauthorized", authError ?? "Sign in to use this app.", "Sign in again.");
        if (App(store, itemId) is not { } app) return Fail(404, "api", "ItemNotFound", $"There is no Fabric app with id {itemId}.");
        if (!caller.CanRead(app.Workspace))
            return Fail(403, "api", "Unauthorized", $"{caller.Display} has no role in workspace '{app.Workspace.Name}', so cannot use {app.Item.DisplayName}.");

        var connectors = app.Item.Properties["connectors"] as JsonArray ?? [];
        var connector = connectors.OfType<JsonObject>().FirstOrDefault(c => string.Equals((string?)c["name"], name, StringComparison.OrdinalIgnoreCase));
        if (connector is null)
            return Fail(404, "api", "ConnectorNotFound", $"{app.Item.DisplayName} has no connector called '{name}'. Its connectors: {(connectors.Count == 0 ? "none" : string.Join(", ", connectors.Select(c => (string?)c?["name"])))}.");
        if (!string.Equals((string?)connector["type"], "fabric-semanticmodel", StringComparison.OrdinalIgnoreCase))
            return Fail(400, "api", "UnsupportedConnector", $"Connector '{name}' is a {(string?)connector["type"]}; only fabric-semanticmodel connectors are emulated.");
        if ((string?)connector["auth"]?["type"] is { } auth && !auth.Equals("delegated", StringComparison.OrdinalIgnoreCase))
            return Fail(400, "api", "InvalidConnectorConfiguration", $"Connector '{name}' uses {auth} authentication; semantic models support delegated authentication only.");
        if (connector["operations"] is JsonArray ops && ops.Count > 0 && !ops.Any(o => string.Equals((string?)(o is JsonObject ? o["name"] : o), "executeQuery", StringComparison.OrdinalIgnoreCase)))
            return Fail(400, "api", "OperationNotAllowed", $"Connector '{name}' does not allow executeQuery.");

        var workspaceId = (string?)connector["config"]?["workspaceId"];
        var modelId = (string?)connector["config"]?["itemId"];
        if (modelId is null || store.Dataset(modelId) is not { } found || (workspaceId is not null && workspaceId != "me" && !found.Workspace.Id.Equals(workspaceId, StringComparison.OrdinalIgnoreCase)))
            return Fail(404, "api", "PowerBIEntityNotFound", $"Connector '{name}' points at semantic model {modelId ?? "(none)"} in workspace {workspaceId ?? "(none)"}, which does not exist.");
        var (modelWorkspace, model) = found;
        if (!CanBuild(caller, modelWorkspace, model))
            return Fail(403, "api", "PowerBINotAuthorizedException",
                $"{caller.Display} does not have Build permission on the semantic model '{model.Name}' (workspace '{modelWorkspace.Name}'). A semantic-model connector runs as the signed-in user, who needs Read and Build on the model.",
                "Ask the semantic model's owner for Read and Build permission on it, then reload. Signing in again does not change it.");

        JsonObject? body;
        try { body = await JsonNode.ParseAsync(http.Request.Body) as JsonObject; }
        catch (System.Text.Json.JsonException) { body = null; }
        var query = (string?)body?["query"];
        if (string.IsNullOrWhiteSpace(query)) return Fail(400, "query", "InvalidRequest", "The request body needs {\"query\": \"EVALUATE …\"}.");
        var limit = (int?)(body?["resultSetRowCountLimit"] is JsonValue v && v.TryGetValue<int>(out var n) && n > 0 ? n : null) ?? PowerBiApi.MaxRows;

        var (tables, daxError) = PowerBiApi.Execute(model, query);
        if (daxError is not null) return Fail(400, "query", "DatasetExecuteQueriesError", daxError);
        if (tables!.Count != 1) return Fail(400, "query", "DaxResultsetCountNotSupported", "More than one result table in a query.");
        var table = tables[0];
        if (table.Rows.Count > limit) return Fail(200, "overflow", "DaxRowCountNotSupported", $"More than {limit:N0} rows in a query result.");

        var columns = new JsonArray();
        for (var i = 0; i < table.Columns.Count; i++)
            columns.Add(new JsonObject { ["name"] = table.Columns[i].Key, ["dataType"] = DataTypeOf(model, table, i) });
        var rows = new JsonArray([.. table.Rows.Select(r => (JsonNode)new JsonArray([.. r.Values.Select(Json.Value)]))]);
        return Results.Json(new JsonObject
        {
            ["status"] = "success",
            ["table"] = new JsonObject { ["columns"] = columns, ["rows"] = rows },
            ["requestId"] = requestId,
        });
    }

    /// <summary>Build on a model: Contributor or more in its workspace, or a model permission that includes Explore (Build).</summary>
    public static bool CanBuild(Caller caller, Workspace workspace, Dataset model) =>
        caller.Anonymous || Roles.Rank(caller.RoleIn(workspace)) >= 2
        || (caller.PermissionOn(model) is { } right && right.Contains("Explore", StringComparison.OrdinalIgnoreCase));

    private static string DataTypeOf(Dataset model, TableValue table, int index)
    {
        var c = table.Columns[index];
        if (c.Table is not null && c.ModelColumn is not null && model.Model.FindTable(c.Table)?.Columns
                .FirstOrDefault(x => x.Name.Equals(c.ModelColumn, StringComparison.OrdinalIgnoreCase)) is { } column)
            return DataTypes.RestName(column.DataType);
        return table.Rows.Select(r => r.Values[index]).FirstOrDefault(v => v is not null) switch
        {
            long => "Int64",
            double => "Double",
            bool => "Boolean",
            DateTime => "DateTime",
            string => "String",
            _ => "unknown",
        };
    }
}
