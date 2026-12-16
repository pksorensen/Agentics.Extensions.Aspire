using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fabric.Emulator.Data;

/// <summary>An item that is not a semantic model. <c>Properties</c> is the emulator's own: a Fabric app (<c>AppBackend</c>) may carry its <c>url</c> there, so the portal can open it.</summary>
public sealed class FabricItem
{
    public required string Id { get; init; }
    public required string WorkspaceId { get; init; }
    public required string Type { get; init; }
    public required string DisplayName { get; set; }
    public string Description { get; set; } = "";
    public JsonObject Properties { get; set; } = [];
    public DateTime CreatedDate { get; init; } = DateTime.UtcNow;
    public string CreatedBy { get; init; } = "emulator";
}

/// <summary>A permission on a model (Power BI <c>datasetUserAccessRight</c>): <c>Read</c>, <c>ReadExplore</c> (Build), <c>ReadReshare</c>, <c>ReadReshareExplore</c>.</summary>
public sealed record DatasetUser(string Identifier, string PrincipalType, string AccessRight, string? DisplayName);

/// <summary>
/// What the API changes besides models and rows: created workspaces, role assignments, items and model permissions.
/// Kept in <c>state.json</c> in the data directory; seeded workspaces take their saved members over their seed.
/// </summary>
public sealed partial class Store
{
    private string? StateFile => DataDir is null ? null : Path.Combine(DataDir, "state.json");

    public Workspace CreateWorkspace(string name, string description, MemberSeed? admin)
    {
        lock (_gate)
        {
            var w = new Workspace { Id = Guid.NewGuid().ToString(), Name = name, Description = description, Origin = "api" };
            if (admin is not null) w.Members.Add(admin);
            _workspaces.Add(w);
            SaveState();
            return w;
        }
    }

    public void DeleteWorkspace(Workspace w)
    {
        lock (_gate)
        {
            foreach (var d in w.Datasets.ToList()) Delete(w, d);
            _workspaces.Remove(w);
            SaveState();
        }
    }

    /// <summary>Applies a change to a workspace's members, items or a model's users, and saves.</summary>
    public void Change(Action change)
    {
        lock (_gate) { change(); SaveState(); }
    }

    public (Workspace Workspace, FabricItem Item)? Item(string id)
    {
        foreach (var w in Workspaces)
            if (w.Items.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase)) is { } item) return (w, item);
        return null;
    }

    private void SaveState()
    {
        if (StateFile is not { } file) return;
        var users = new JsonObject();
        foreach (var w in _workspaces)
            foreach (var d in w.Datasets.Where(d => d.Users.Count > 0))
                users[d.Id] = new JsonArray([.. d.Users.Select(u => (JsonNode)new JsonObject { ["identifier"] = u.Identifier, ["principalType"] = u.PrincipalType, ["accessRight"] = u.AccessRight, ["displayName"] = u.DisplayName })]);
        var doc = new JsonObject
        {
            ["workspaces"] = new JsonArray([.. _workspaces.Select(w => (JsonNode)new JsonObject
            {
                ["id"] = w.Id, ["name"] = w.Name, ["description"] = w.Description, ["origin"] = w.Origin,
                ["members"] = new JsonArray([.. w.Members.Select(m => (JsonNode)new JsonObject { ["principal"] = m.Principal, ["objectId"] = m.ObjectId, ["role"] = m.Role, ["kind"] = m.Kind, ["displayName"] = m.DisplayName })]),
                ["items"] = new JsonArray([.. w.Items.Select(i => (JsonNode)new JsonObject
                {
                    ["id"] = i.Id, ["type"] = i.Type, ["displayName"] = i.DisplayName, ["description"] = i.Description,
                    ["properties"] = i.Properties.DeepClone(), ["createdDate"] = i.CreatedDate, ["createdBy"] = i.CreatedBy,
                })]),
            })]),
            ["datasetUsers"] = users,
        };
        Directory.CreateDirectory(DataDir!);
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, file, true);
    }

    private void LoadState()
    {
        if (StateFile is not { } file || !File.Exists(file)) return;
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            foreach (var node in doc["workspaces"]?.AsArray() ?? [])
            {
                var id = (string)node!["id"]!;
                var w = _workspaces.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (w is null)
                {
                    if ((string?)node["origin"] != "api") continue;   // a seeded workspace the AppHost no longer has
                    w = new Workspace { Id = id, Name = (string?)node["name"] ?? "Workspace", Description = (string?)node["description"] ?? "", Origin = "api" };
                    _workspaces.Add(w);
                }
                w.Members.Clear();
                foreach (var m in node["members"]?.AsArray() ?? [])
                    w.Members.Add(new MemberSeed((string?)m!["principal"] ?? "", (string?)m["objectId"], (string?)m["role"] ?? Roles.Viewer, (string?)m["kind"] ?? "User", (string?)m["displayName"]));
                foreach (var i in node["items"]?.AsArray() ?? [])
                    w.Items.Add(new FabricItem
                    {
                        Id = (string)i!["id"]!, WorkspaceId = w.Id, Type = (string?)i["type"] ?? "Item", DisplayName = (string?)i["displayName"] ?? "",
                        Description = (string?)i["description"] ?? "", Properties = i["properties"]?.DeepClone() as JsonObject ?? [],
                        CreatedDate = (DateTime?)i["createdDate"] ?? DateTime.UtcNow, CreatedBy = (string?)i["createdBy"] ?? "emulator",
                    });
            }
            _pendingUsers = doc["datasetUsers"] as JsonObject;
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException or NullReferenceException)
        {
            _log.LogWarning("state.json could not be read ({Message}); starting from the seed.", e.Message);
        }
    }

    private JsonObject? _pendingUsers;

    /// <summary>Model permissions are restored once the models (seeded and uploaded) are loaded.</summary>
    private void RestoreDatasetUsers()
    {
        if (_pendingUsers is null) return;
        foreach (var (id, list) in _pendingUsers)
            if (_workspaces.SelectMany(w => w.Datasets).FirstOrDefault(d => d.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } d)
                foreach (var u in list?.AsArray() ?? [])
                    d.Users.Add(new DatasetUser((string?)u!["identifier"] ?? "", (string?)u["principalType"] ?? "User", (string?)u["accessRight"] ?? "Read", (string?)u["displayName"]));
        _pendingUsers = null;
    }
}
