using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Data;

public static class Roles
{
    public const string Admin = "Admin", Member = "Member", Contributor = "Contributor", Viewer = "Viewer";

    public static int Rank(string? role) => role?.ToLowerInvariant() switch
    {
        "admin" => 4,
        "member" => 3,
        "contributor" => 2,
        "viewer" => 1,
        _ => 0,
    };

    public static string Normalize(string role) => Rank(role) switch { 4 => Admin, 3 => Member, 2 => Contributor, 1 => Viewer, _ => Viewer };
}

public sealed class Workspace
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public string Description { get; set; } = "";
    public List<MemberSeed> Members { get; init; } = [];
    public List<Dataset> Datasets { get; } = [];
    /// <summary>Items that are not semantic models (an <c>AppBackend</c>, …), created through the Fabric API.</summary>
    public List<FabricItem> Items { get; } = [];
    /// <summary><c>seed</c> (from the AppHost) or <c>api</c> (created through <c>POST /v1/workspaces</c>).</summary>
    public string Origin { get; init; } = "seed";
}

/// <summary>A semantic model with its rows. Rows are replaced, never edited in place, so a running query keeps a stable view.</summary>
public sealed class Dataset : IModelData
{
    private Dictionary<string, List<object?[]>> _rows = new(StringComparer.OrdinalIgnoreCase);

    public required string Id { get; init; }
    public required string WorkspaceId { get; init; }
    public required ModelDefinition Model { get; set; }
    public string Name => Model.Name;
    public DateTime CreatedDate { get; init; } = DateTime.UtcNow;
    public string ConfiguredBy { get; set; } = "emulator";
    /// <summary><c>seed</c> (from the AppHost), <c>upload</c> (from the portal or the API).</summary>
    public string Origin { get; init; } = "seed";
    public string? Fingerprint { get; set; }
    public HashSet<string> CsvTables { get; } = new(StringComparer.OrdinalIgnoreCase);
    public DateTime? LastRefresh { get; set; }
    public long Version { get; private set; }
    /// <summary>Who has a permission on this model itself (Power BI's dataset users), besides the workspace's roles.</summary>
    public List<DatasetUser> Users { get; } = [];

    public IReadOnlyList<object?[]> RowsOf(TableDefinition table) => _rows.TryGetValue(table.Name, out var r) ? r : [];

    private Dictionary<(string, string), string> _columnErrors = [];

    public string? ColumnError(TableDefinition table, ColumnDefinition column) => _columnErrors.GetValueOrDefault((table.Name, column.Name));

    public IReadOnlyDictionary<(string Table, string Column), string> ColumnErrors => _columnErrors;

    /// <summary>Computes every calculated column, as a refresh does. A failing expression leaves the column blank and recorded.</summary>
    private void ComputeColumns()
    {
        var errors = new Dictionary<(string, string), string>();
        foreach (var table in Model.Tables.Where(t => !t.IsCalculated))
            foreach (var column in table.Columns.Where(c => c.Expression is not null))
            {
                var index = table.Columns.IndexOf(column);
                var rows = RowsOf(table);
                try
                {
                    var values = new DaxEngine(this).ComputeColumn(table, column);
                    for (var i = 0; i < rows.Count; i++) rows[i][index] = DataTypes.Coerce(values[i], column.DataType);
                }
                catch (Exception e) when (e is DaxException or InvalidDataException)
                {
                    errors[(table.Name, column.Name)] = e.Message;
                    foreach (var row in rows) row[index] = null;
                }
            }
        _columnErrors = errors;
    }

    public IReadOnlyDictionary<string, List<object?[]>> AllRows => _rows;

    public void SetRows(IReadOnlyDictionary<string, List<object?[]>> rows)
    {
        var next = new Dictionary<string, List<object?[]>>(_rows, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in rows) next[k] = v;
        _rows = next;
        ComputeColumns();
        Version++;
    }

    public void ReplaceAll(Dictionary<string, List<object?[]>> rows)
    {
        _rows = new Dictionary<string, List<object?[]>>(rows, StringComparer.OrdinalIgnoreCase);
        ComputeColumns();
        Version++;
    }

    public long RowCount => Model.Tables.Sum(t => (long)RowsOf(t).Count);
}

/// <summary>
/// Workspaces and their semantic models, in memory and persisted under the data directory:
/// <c>datasets/{id}/definition/*.tmdl</c>, <c>datasets/{id}/rows/{table}.jsonl</c> and <c>datasets/{id}/meta.json</c>.
/// A model seeded by the AppHost is reloaded from disk while its fingerprint (definition, CSVs, row count,
/// seed) is unchanged, so pushed rows survive a restart; a changed seed is imported fresh.
/// </summary>
public sealed partial class Store
{
    private const string GeneratorVersion = "1";
    private readonly object _gate = new();
    private readonly EmulatorConfig _config;
    private readonly ILogger _log;
    private readonly List<Workspace> _workspaces = [];

    public Store(EmulatorConfig config, ILogger<Store> log)
    {
        _config = config;
        _log = log;
        Load();
        RestoreDatasetUsers();
    }

    public string? DataDir => _config.DataDir;

    public IReadOnlyList<Workspace> Workspaces { get { lock (_gate) return [.. _workspaces]; } }

    public Workspace? Workspace(string id) => Workspaces.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));

    public (Workspace Workspace, Dataset Dataset)? Dataset(string id)
    {
        foreach (var w in Workspaces)
            foreach (var d in w.Datasets.ToList())
                if (string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase)) return (w, d);
        return null;
    }

    // ------------------------------------------------------------------
    // Loading
    // ------------------------------------------------------------------

    private void Load()
    {
        foreach (var seed in _config.Workspaces)
        {
            var workspace = new Workspace { Id = seed.Id, Name = seed.Name, Description = seed.Description, Members = seed.Members };
            _workspaces.Add(workspace);
            foreach (var model in seed.Models)
            {
                try { workspace.Datasets.Add(LoadSeeded(workspace, model)); }
                catch (Exception e) when (e is ModelFormatException or InvalidDataException or IOException)
                {
                    _log.LogError("Model '{Model}' in workspace '{Workspace}' could not be loaded: {Message}", model.Name, workspace.Name, e.Message);
                }
            }
        }
        if (_workspaces.Count == 0)
            _workspaces.Add(new Workspace { Id = "00000000-0000-4000-8000-00000000f001", Name = "My workspace" });
        LoadState();

        // Models uploaded in an earlier run.
        if (DataDir is null || !Directory.Exists(Path.Combine(DataDir, "datasets"))) return;
        foreach (var dir in Directory.EnumerateDirectories(Path.Combine(DataDir, "datasets")))
        {
            try
            {
                var meta = ReadMeta(dir);
                if (meta is null || (string?)meta["origin"] != "upload") continue;
                var workspace = _workspaces.FirstOrDefault(w => w.Id == (string?)meta["workspaceId"]);
                if (workspace is null || workspace.Datasets.Any(d => d.Id == (string?)meta["id"])) continue;
                workspace.Datasets.Add(LoadPersisted(dir, meta, workspace.Id));
            }
            catch (Exception e) when (e is ModelFormatException or InvalidDataException or IOException or JsonException)
            {
                _log.LogWarning("Skipping persisted model in {Dir}: {Message}", dir, e.Message);
            }
        }
    }

    private Dataset LoadSeeded(Workspace workspace, ModelSeed seed)
    {
        var fingerprint = Fingerprint(seed);
        var dir = DatasetDir(seed.Id);
        if (dir is not null && ReadMeta(dir) is { } meta && (string?)meta["fingerprint"] == fingerprint)
        {
            try
            {
                var persisted = LoadPersisted(dir, meta, workspace.Id);
                _log.LogInformation("Model '{Model}' loaded from {Dir} ({Rows} rows); its seed is unchanged.", persisted.Name, dir, persisted.RowCount);
                return persisted;
            }
            catch (Exception e) when (e is ModelFormatException or InvalidDataException or IOException or JsonException)
            {
                _log.LogWarning("The persisted copy of '{Model}' could not be read ({Message}); importing the seed again.", seed.Name, e.Message);
            }
        }
        var dataset = Import(workspace, seed);
        dataset.Fingerprint = fingerprint;
        Persist(dataset);
        _log.LogInformation("Model '{Model}' imported from its seed ({Rows} rows).", dataset.Name, dataset.RowCount);
        return dataset;
    }

    private static Dataset Import(Workspace workspace, ModelSeed seed)
    {
        var model = seed.Source is { Length: > 0 } source ? ModelLoader.LoadPath(source) : new ModelDefinition();
        model.Name = seed.Name;
        var dataset = new Dataset { Id = seed.Id, WorkspaceId = workspace.Id, Model = model, Origin = "seed" };
        var rows = new Dictionary<string, List<object?[]>>(StringComparer.OrdinalIgnoreCase);
        if (seed.SeedData is { Length: > 0 } folder)
        {
            if (!Directory.Exists(folder)) throw new IOException($"Seed data folder '{folder}' does not exist.");
            foreach (var file in Directory.EnumerateFiles(folder, "*.csv"))
            {
                var table = model.FindTable(Path.GetFileNameWithoutExtension(file))
                    ?? throw new InvalidDataException($"'{Path.GetFileName(file)}' names no table of the model. Name each CSV after its table.");
                rows[table.Name] = Csv.Read(table, File.ReadAllText(file));
                dataset.CsvTables.Add(table.Name);
            }
        }
        if (seed.GeneratedRows is > 0)
            rows = Generator.Generate(model, new Generator.Options(seed.GeneratedRows.Value, seed.Seed), rows);
        dataset.ReplaceAll(rows);
        dataset.LastRefresh = DateTime.UtcNow;
        return dataset;
    }

    private Dataset LoadPersisted(string dir, JsonObject meta, string workspaceId)
    {
        var model = ModelLoader.LoadFolder(dir);
        model.Name = (string?)meta["name"] ?? model.Name;
        var dataset = new Dataset
        {
            Id = (string)meta["id"]!,
            WorkspaceId = workspaceId,
            Model = model,
            Origin = (string?)meta["origin"] ?? "seed",
            Fingerprint = (string?)meta["fingerprint"],
            ConfiguredBy = (string?)meta["configuredBy"] ?? "emulator",
            CreatedDate = meta["createdDate"] is { } c ? c.GetValue<DateTime>() : DateTime.UtcNow,
            LastRefresh = meta["lastRefresh"] is { } lr ? lr.GetValue<DateTime>() : null,
        };
        foreach (var t in meta["csvTables"]?.AsArray() ?? []) dataset.CsvTables.Add((string)t!);
        var rows = new Dictionary<string, List<object?[]>>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in model.Tables)
        {
            var file = Path.Combine(dir, "rows", FileName(table.Name) + ".jsonl");
            rows[table.Name] = File.Exists(file) ? ReadJsonl(table, file) : [];
        }
        dataset.ReplaceAll(rows);
        return dataset;
    }

    private static string Fingerprint(ModelSeed seed)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder();
        sb.Append("generator=").Append(GeneratorVersion).Append(";rows=").Append(seed.GeneratedRows).Append(";seed=").Append(seed.Seed).Append(";name=").Append(seed.Name).Append('\n');
        void AddPath(string? path)
        {
            if (path is null) return;
            if (File.Exists(path) && !path.EndsWith(".pbip", StringComparison.OrdinalIgnoreCase))
                sb.Append(Path.GetFileName(path)).Append('=').Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))).Append('\n');
            var folder = Directory.Exists(path) ? path : path.EndsWith(".pbip", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(Path.GetFullPath(path)) : null;
            if (folder is null) return;
            foreach (var f in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                         .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".tmdl" or ".bim" or ".pbism" or ".csv" or ".json")
                         .Where(f => !f.Contains(Path.DirectorySeparatorChar + ".pbi" + Path.DirectorySeparatorChar))
                         .OrderBy(f => f, StringComparer.Ordinal))
                sb.Append(Path.GetRelativePath(folder, f)).Append('=').Append(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))).Append('\n');
        }
        AddPath(seed.Source);
        AddPath(seed.SeedData);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..32].ToLowerInvariant();
    }

    // ------------------------------------------------------------------
    // Changes
    // ------------------------------------------------------------------

    public Dataset AddUpload(Workspace workspace, ModelDefinition model, string? name, string configuredBy, int? generatedRows, int seed = 42)
    {
        if (!string.IsNullOrWhiteSpace(name)) model.Name = name.Trim();
        var dataset = new Dataset { Id = Guid.NewGuid().ToString(), WorkspaceId = workspace.Id, Model = model, Origin = "upload", ConfiguredBy = configuredBy };
        dataset.ReplaceAll(generatedRows is > 0
            ? Generator.Generate(model, new Generator.Options(generatedRows.Value, seed))
            : model.Tables.ToDictionary(t => t.Name, _ => new List<object?[]>(), StringComparer.OrdinalIgnoreCase));
        dataset.LastRefresh = DateTime.UtcNow;
        lock (_gate) workspace.Datasets.Add(dataset);
        Persist(dataset);
        return dataset;
    }

    public void Delete(Workspace workspace, Dataset dataset)
    {
        lock (_gate) workspace.Datasets.Remove(dataset);
        if (DatasetDir(dataset.Id) is { } dir && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    /// <summary>Fills every table with generated rows; tables loaded from CSV keep their rows unless <paramref name="all"/>.</summary>
    public void Generate(Dataset dataset, int rows, int seed, bool all)
    {
        lock (_gate)
        {
            var keep = all ? null : dataset.CsvTables.ToDictionary(t => t, t => dataset.AllRows.TryGetValue(t, out var r) ? r : [], StringComparer.OrdinalIgnoreCase);
            dataset.ReplaceAll(Generator.Generate(dataset.Model, new Generator.Options(rows, seed), keep));
            if (all) dataset.CsvTables.Clear();
            dataset.LastRefresh = DateTime.UtcNow;
        }
        Persist(dataset);
    }

    public void ImportCsv(Dataset dataset, TableDefinition table, string text, bool append)
    {
        var rows = Csv.Read(table, text);
        lock (_gate)
        {
            dataset.SetRows(new Dictionary<string, List<object?[]>> { [table.Name] = append ? [.. dataset.RowsOf(table), .. rows] : rows });
            dataset.CsvTables.Add(table.Name);
        }
        Persist(dataset, table);
    }

    /// <summary>Push rows: JSON objects keyed by column name, appended to the table.</summary>
    public int AddRows(Dataset dataset, TableDefinition table, JsonArray rows)
    {
        var parsed = new List<object?[]>(rows.Count);
        foreach (var node in rows)
        {
            if (node is not JsonObject obj) throw new InvalidDataException("Each row must be a JSON object keyed by column name.");
            var row = new object?[table.Columns.Count];
            foreach (var (key, value) in obj)
            {
                var index = table.ColumnIndex(key);
                if (index < 0) throw new InvalidDataException($"Column '{key}' does not exist in table '{table.Name}'.");
                row[index] = value is null ? null : DataTypes.Coerce(JsonSerializer.Deserialize<JsonElement>(value.ToJsonString()), table.Columns[index].DataType);
            }
            parsed.Add(row);
        }
        lock (_gate) dataset.SetRows(new Dictionary<string, List<object?[]>> { [table.Name] = [.. dataset.RowsOf(table), .. parsed] });
        Persist(dataset, table);
        return parsed.Count;
    }

    public void ClearRows(Dataset dataset, TableDefinition table)
    {
        lock (_gate) dataset.SetRows(new Dictionary<string, List<object?[]>> { [table.Name] = [] });
        Persist(dataset, table);
    }

    /// <summary>Throws the persisted copy away and imports the AppHost's seed again.</summary>
    public Dataset? Reset(Dataset dataset)
    {
        var seed = _config.Workspaces.SelectMany(w => w.Models.Select(m => (w, m))).FirstOrDefault(x => x.m.Id == dataset.Id);
        if (seed.m is null) return null;
        var workspace = Workspace(seed.w.Id)!;
        var fresh = Import(workspace, seed.m);
        fresh.Fingerprint = Fingerprint(seed.m);
        lock (_gate)
        {
            var index = workspace.Datasets.FindIndex(d => d.Id == dataset.Id);
            if (index >= 0) workspace.Datasets[index] = fresh; else workspace.Datasets.Add(fresh);
        }
        if (DatasetDir(dataset.Id) is { } dir && Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Persist(fresh);
        return fresh;
    }

    // ------------------------------------------------------------------
    // Persistence
    // ------------------------------------------------------------------

    private string? DatasetDir(string id) => DataDir is null ? null : Path.Combine(DataDir, "datasets", id);

    private static JsonObject? ReadMeta(string dir)
    {
        var file = Path.Combine(dir, "meta.json");
        return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file))?.AsObject() : null;
    }

    /// <summary>Writes the definition and the rows (all tables, or the one that changed).</summary>
    public void Persist(Dataset dataset, TableDefinition? only = null)
    {
        if (DatasetDir(dataset.Id) is not { } dir) return;
        lock (_gate)
        {
            try
            {
                if (only is null)
                {
                    var definition = Path.Combine(dir, "definition");
                    if (Directory.Exists(definition)) Directory.Delete(definition, recursive: true);
                    foreach (var (path, content) in TmdlWriter.Write(dataset.Model))
                    {
                        var file = Path.Combine(dir, path);
                        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                        File.WriteAllText(file, content);
                    }
                }
                Directory.CreateDirectory(Path.Combine(dir, "rows"));
                foreach (var table in only is null ? dataset.Model.Tables : [only])
                    WriteJsonl(Path.Combine(dir, "rows", FileName(table.Name) + ".jsonl"), dataset.RowsOf(table));
                var meta = new JsonObject
                {
                    ["id"] = dataset.Id,
                    ["name"] = dataset.Name,
                    ["workspaceId"] = dataset.WorkspaceId,
                    ["origin"] = dataset.Origin,
                    ["fingerprint"] = dataset.Fingerprint,
                    ["configuredBy"] = dataset.ConfiguredBy,
                    ["createdDate"] = dataset.CreatedDate,
                    ["lastRefresh"] = dataset.LastRefresh,
                    ["csvTables"] = new JsonArray([.. dataset.CsvTables.Select(t => (JsonNode)t)]),
                };
                File.WriteAllText(Path.Combine(dir, "meta.json"), meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (IOException e)
            {
                _log.LogWarning("Could not persist model '{Model}': {Message}", dataset.Name, e.Message);
            }
        }
    }

    private static string FileName(string table) => string.Concat(table.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c)) + "-" + Generator.Fnv(table).ToString("x8");

    private static void WriteJsonl(string file, IReadOnlyList<object?[]> rows)
    {
        var tmp = file + ".tmp";
        using (var writer = new StreamWriter(tmp, false, new UTF8Encoding(false)))
        {
            foreach (var row in rows)
            {
                var array = new JsonArray();
                foreach (var v in row)
                    array.Add(v switch
                    {
                        null => null,
                        DateTime d => JsonValue.Create(d.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)),
                        _ => JsonValue.Create(v),
                    });
                writer.WriteLine(array.ToJsonString());
            }
        }
        File.Move(tmp, file, overwrite: true);
    }

    private static List<object?[]> ReadJsonl(TableDefinition table, string file)
    {
        var rows = new List<object?[]>();
        foreach (var line in File.ReadLines(file))
        {
            if (line.Length == 0) continue;
            using var doc = JsonDocument.Parse(line);
            var row = new object?[table.Columns.Count];
            var i = 0;
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (i < row.Length) row[i] = DataTypes.Coerce(e, table.Columns[i].DataType);
                i++;
            }
            rows.Add(row);
        }
        return rows;
    }
}
