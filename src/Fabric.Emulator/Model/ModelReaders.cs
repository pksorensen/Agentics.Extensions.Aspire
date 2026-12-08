using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace Fabric.Emulator.Model;

/// <summary>A model file the emulator cannot read, with a message meant for the person who uploaded it.</summary>
public sealed class ModelFormatException(string message) : Exception(message);

/// <summary>
/// Reads a semantic model from whatever Power BI Desktop saves: a Power BI Project (<c>.pbip</c> file,
/// its <c>*.SemanticModel</c> folder, TMDL or <c>model.bim</c>), a template (<c>.pbit</c>), a bare
/// <c>model.bim</c>, or a zip of a project. A <c>.pbix</c> is refused with instructions.
/// </summary>
public static class ModelLoader
{
    public const string PbixMessage =
        "A .pbix keeps its model and data compressed (VertiPaq / XPress9), which this emulator does not read. " +
        "In Power BI Desktop, use File → Export → Power BI template (.pbit), or File → Save as → Power BI project (.pbip), and upload that instead.";

    /// <summary>Loads a model from a path on disk: a file or a folder.</summary>
    public static ModelDefinition LoadPath(string path)
    {
        if (Directory.Exists(path)) return LoadFolder(path);
        if (!File.Exists(path)) throw new ModelFormatException($"No model at '{path}'.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        switch (ext)
        {
            case ".pbip":
                return LoadFolder(FindSemanticModelFolder(Path.GetDirectoryName(Path.GetFullPath(path))!,
                    Path.GetFileNameWithoutExtension(path)));
            case ".bim":
            case ".json":
                return TmslReader.Read(File.ReadAllText(path), FallbackName(path));
            default:
                using (var stream = File.OpenRead(path))
                    return LoadUpload(stream, Path.GetFileName(path));
        }
    }

    /// <summary>Loads an uploaded file: <c>.pbit</c>, a zipped project, <c>model.bim</c>. Refuses <c>.pbix</c>.</summary>
    public static ModelDefinition LoadUpload(Stream content, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".pbix") throw new ModelFormatException(PbixMessage);
        using var buffer = new MemoryStream();
        content.CopyTo(buffer);
        var bytes = buffer.ToArray();
        var name = FallbackName(fileName);

        if (ext is ".bim" or ".json") return TmslReader.Read(Encoding.UTF8.GetString(bytes), name);
        if (ext == ".tmdl") return TmdlReader.Read(new Dictionary<string, string> { ["tables/x.tmdl"] = Encoding.UTF8.GetString(bytes) }, name);

        ZipArchive zip;
        try { zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read); }
        catch (InvalidDataException) { throw new ModelFormatException($"'{fileName}' is not a .pbit, a zipped .pbip project or a model.bim."); }
        using (zip)
        {
            var schema = zip.Entries.FirstOrDefault(e => e.FullName == "DataModelSchema");
            if (schema is not null) return TmslReader.Read(DecodeUtf16(ReadAll(schema)), name);
            if (zip.Entries.Any(e => e.FullName == "DataModel"))
                throw new ModelFormatException(PbixMessage);

            var files = zip.Entries.Where(e => e.Length > 0 || !e.FullName.EndsWith('/'))
                .ToDictionary(e => e.FullName.Replace('\\', '/'), e => Encoding.UTF8.GetString(ReadAll(e)));
            return LoadFiles(files, name);
        }
    }

    /// <summary>A folder: a <c>*.SemanticModel</c> folder, a <c>definition</c> folder, or a project folder holding one.</summary>
    public static ModelDefinition LoadFolder(string folder)
    {
        var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".tmdl" or ".bim" or ".pbism" or ".pbip" or ".json")
            .ToDictionary(f => Path.GetRelativePath(folder, f).Replace('\\', '/'), File.ReadAllText);
        var name = Path.GetFileName(folder.TrimEnd('/', '\\'));
        if (name.EndsWith(".SemanticModel", StringComparison.OrdinalIgnoreCase)) name = name[..^".SemanticModel".Length];
        return LoadFiles(files, name);
    }

    /// <summary>The model in a set of project files, keyed by path relative to some root.</summary>
    public static ModelDefinition LoadFiles(IReadOnlyDictionary<string, string> files, string name)
    {
        // Prefer TMDL: a project saved with TMDL may still carry a stale model.bim nowhere, but never the reverse.
        var definitionRoots = files.Keys
            .Select(k => DefinitionRoot(k))
            .Where(r => r is not null)
            .Distinct()
            .ToList();
        if (definitionRoots.Count > 1)
            throw new ModelFormatException("The upload holds more than one semantic model. Upload one *.SemanticModel at a time.");
        if (definitionRoots.Count == 1)
        {
            var root = definitionRoots[0]!;
            var tmdl = files.Where(f => f.Key.StartsWith(root, StringComparison.Ordinal) && f.Key.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(f => f.Key[root.Length..], f => f.Value);
            return TmdlReader.Read(tmdl, ModelNameFromRoot(root) ?? name);
        }

        var bims = files.Where(f => f.Key.EndsWith("model.bim", StringComparison.OrdinalIgnoreCase)).ToList();
        if (bims.Count > 1)
            throw new ModelFormatException("The upload holds more than one model.bim. Upload one *.SemanticModel at a time.");
        if (bims.Count == 1)
            return TmslReader.Read(bims[0].Value, ModelNameFromRoot(bims[0].Key[..^"model.bim".Length]) ?? name);

        throw new ModelFormatException("No semantic model found: expected a *.SemanticModel folder with a definition/ folder (TMDL) or a model.bim.");
    }

    /// <summary><c>Sales.SemanticModel/definition/tables/Sales.tmdl</c> → <c>Sales.SemanticModel/definition/</c>.</summary>
    private static string? DefinitionRoot(string path)
    {
        if (!path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase)) return null;
        if (path.StartsWith("definition/", StringComparison.Ordinal)) return "definition/";
        var i = path.IndexOf("/definition/", StringComparison.Ordinal);
        return i >= 0 ? path[..(i + "/definition/".Length)] : "";
    }

    private static string? ModelNameFromRoot(string root)
    {
        foreach (var part in root.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
            if (part.EndsWith(".SemanticModel", StringComparison.OrdinalIgnoreCase))
                return part[..^".SemanticModel".Length];
        return null;
    }

    private static string FindSemanticModelFolder(string directory, string baseName)
    {
        var exact = Path.Combine(directory, baseName + ".SemanticModel");
        if (Directory.Exists(exact)) return exact;
        var candidates = Directory.GetDirectories(directory, "*.SemanticModel");
        return candidates.Length switch
        {
            1 => candidates[0],
            0 => throw new ModelFormatException($"'{baseName}.pbip' has no {baseName}.SemanticModel folder beside it."),
            _ => throw new ModelFormatException($"'{baseName}.pbip' has several *.SemanticModel folders beside it and none named {baseName}.SemanticModel."),
        };
    }

    private static string FallbackName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        return name.Equals("model", StringComparison.OrdinalIgnoreCase) ? "Model" : name;
    }

    private static byte[] ReadAll(ZipArchiveEntry entry)
    {
        using var s = entry.Open();
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }

    /// <summary>A <c>.pbit</c>'s <c>DataModelSchema</c> is UTF-16 LE, sometimes with a BOM and sometimes without.</summary>
    internal static string DecodeUtf16(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // UTF-16 LE without a BOM: ASCII JSON leaves every second byte zero.
        if (bytes.Length >= 2 && bytes[1] == 0) return Encoding.Unicode.GetString(bytes);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>TMSL: <c>model.bim</c> and a template's <c>DataModelSchema</c>.</summary>
public static class TmslReader
{
    public static ModelDefinition Read(string json, string fallbackName)
    {
        JsonObject root;
        try { root = JsonNode.Parse(json, documentOptions: new() { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!.AsObject(); }
        catch (System.Text.Json.JsonException e) { throw new ModelFormatException($"The model is not valid TMSL JSON: {e.Message}"); }

        var modelNode = root["model"] as JsonObject ?? (root["tables"] is not null ? root : null)
            ?? throw new ModelFormatException("The TMSL document has no 'model'.");
        var model = new ModelDefinition
        {
            Name = (string?)root["name"] is { Length: > 0 } n && !Guid.TryParse(n, out _) ? n : fallbackName,
            Culture = (string?)modelNode["culture"] ?? "en-US",
        };

        foreach (var t in modelNode["tables"]?.AsArray() ?? [])
        {
            if (t is not JsonObject table) continue;
            var name = (string?)table["name"] ?? continueName();
            // Power BI Desktop's auto date/time tables: calculated, hidden, and empty here.
            if (IsAutoDateTable(name)) continue;
            var def = new TableDefinition
            {
                Name = name,
                Description = Text(table["description"]),
                IsHidden = (bool?)table["isHidden"] ?? false,
                CalculatedExpression = table["partitions"]?.AsArray().FirstOrDefault(x => (string?)x?["source"]?["type"] == "calculated") is { } calc
                    ? Text(calc["source"]?["expression"]) ?? "" : null,
            };
            foreach (var c in table["columns"]?.AsArray() ?? [])
            {
                if (c is not JsonObject column) continue;
                if ((string?)column["type"] == "rowNumber") continue;
                def.Columns.Add(new ColumnDefinition
                {
                    Name = (string?)column["name"] ?? "Column",
                    DataType = DataTypes.Parse((string?)column["dataType"]),
                    IsHidden = (bool?)column["isHidden"] ?? false,
                    FormatString = (string?)column["formatString"],
                    SourceColumn = (string?)column["sourceColumn"],
                    Expression = (string?)column["type"] == "calculated" ? Text(column["expression"]) : null,
                });
            }
            foreach (var m in table["measures"]?.AsArray() ?? [])
            {
                if (m is not JsonObject measure) continue;
                def.Measures.Add(new MeasureDefinition
                {
                    Name = (string?)measure["name"] ?? "Measure",
                    Expression = Text(measure["expression"]) ?? "",
                    FormatString = (string?)measure["formatString"],
                    DisplayFolder = (string?)measure["displayFolder"],
                    IsHidden = (bool?)measure["isHidden"] ?? false,
                });
            }
            model.Tables.Add(def);
        }

        foreach (var role in modelNode["roles"]?.AsArray() ?? [])
            if ((string?)role?["name"] is { } roleName) model.Roles.Add(roleName);

        foreach (var r in modelNode["relationships"]?.AsArray() ?? [])
        {
            if (r is not JsonObject rel) continue;
            var from = (string?)rel["fromTable"];
            var to = (string?)rel["toTable"];
            if (from is null || to is null || IsAutoDateTable(from) || IsAutoDateTable(to)) continue;
            model.Relationships.Add(new RelationshipDefinition
            {
                Name = (string?)rel["name"] ?? Guid.NewGuid().ToString(),
                FromTable = from,
                FromColumn = (string?)rel["fromColumn"] ?? "",
                ToTable = to,
                ToColumn = (string?)rel["toColumn"] ?? "",
                IsActive = (bool?)rel["isActive"] ?? true,
                CrossFilteringBehavior = (string?)rel["crossFilteringBehavior"] ?? "OneDirection",
                FromCardinality = Cardinality((string?)rel["fromCardinality"], "Many"),
                ToCardinality = Cardinality((string?)rel["toCardinality"], "One"),
            });
        }
        return model;

        static string continueName() => "Table";
    }

    internal static string Cardinality(string? value, string fallback) =>
        value?.ToLowerInvariant() switch { "one" => "One", "many" => "Many", _ => fallback };

    internal static bool IsAutoDateTable(string name) =>
        name.StartsWith("LocalDateTable_", StringComparison.Ordinal) || name.StartsWith("DateTableTemplate_", StringComparison.Ordinal);

    /// <summary>TMSL writes a multi-line expression as an array of lines.</summary>
    private static string? Text(JsonNode? node) => node switch
    {
        null => null,
        JsonArray lines => string.Join("\n", lines.Select(l => (string?)l ?? "")),
        _ => (string?)node,
    };
}
