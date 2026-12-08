using System.Text;

namespace Fabric.Emulator.Model;

/// <summary>
/// TMDL (Tabular Model Definition Language), the folder format of a Power BI Project:
/// <c>definition/model.tmdl</c>, <c>definition/tables/*.tmdl</c>, <c>definition/relationships.tmdl</c>.
/// Indentation (tabs) nests objects; <c>key: value</c> sets a property; <c>name = expression</c> gives an
/// object its default expression, on the same line or on the lines below, indented two levels deeper.
/// </summary>
public static class TmdlReader
{
    private sealed class Node
    {
        public required string Keyword { get; init; }
        public string Name { get; init; } = "";
        public string? Expression { get; set; }
        public int Indent { get; init; }
        public Dictionary<string, string> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<Node> Children { get; } = [];
        public string? Description { get; set; }
    }

    private static readonly HashSet<string> ObjectKeywords = new(StringComparer.Ordinal)
    {
        "model", "database", "table", "column", "measure", "relationship", "partition", "hierarchy", "level",
        "annotation", "extendedProperty", "changedProperty", "ref", "role", "tablePermission", "perspective",
        "perspectiveTable", "perspectiveColumn", "perspectiveMeasure", "culture", "linguisticMetadata",
        "expression", "dataSource", "queryGroup", "calculationGroup", "calculationItem", "formatStringDefinition",
        "detailRowsDefinition", "dataAccessOptions", "kpi", "calendar", "variation", "member",
    };

    /// <summary>Reads the <c>.tmdl</c> files of one model, keyed by path under <c>definition/</c>.</summary>
    public static ModelDefinition Read(IReadOnlyDictionary<string, string> files, string fallbackName)
    {
        var model = new ModelDefinition { Name = fallbackName };
        var nodes = new List<Node>();
        foreach (var (path, content) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            try { nodes.AddRange(Parse(content)); }
            catch (ModelFormatException e) { throw new ModelFormatException($"{path}: {e.Message}"); }
        }

        foreach (var node in nodes)
        {
            switch (node.Keyword)
            {
                case "model":
                    if (node.Name.Length > 0 && node.Name != "Model") model.Name = node.Name;
                    if (node.Properties.TryGetValue("culture", out var culture)) model.Culture = culture;
                    foreach (var child in node.Children.Where(c => c.Keyword == "relationship"))
                        AddRelationship(model, child);
                    model.Roles.AddRange(node.Children.Where(c => c.Keyword == "role").Select(c => c.Name));
                    break;
                case "role":
                    model.Roles.Add(node.Name);
                    break;
                case "table":
                    if (TmslReader.IsAutoDateTable(node.Name)) break;
                    model.Tables.Add(ToTable(node));
                    break;
                case "relationship":
                    AddRelationship(model, node);
                    break;
            }
        }
        model.Relationships.RemoveAll(r => TmslReader.IsAutoDateTable(r.FromTable) || TmslReader.IsAutoDateTable(r.ToTable));
        return model;
    }

    private static TableDefinition ToTable(Node node)
    {
        var table = new TableDefinition
        {
            Name = node.Name,
            Description = node.Description,
            IsHidden = Flag(node, "isHidden"),
        };
        foreach (var child in node.Children)
        {
            switch (child.Keyword)
            {
                case "column":
                    table.Columns.Add(new ColumnDefinition
                    {
                        Name = child.Name,
                        DataType = DataTypes.Parse(child.Properties.GetValueOrDefault("dataType")),
                        IsHidden = Flag(child, "isHidden"),
                        FormatString = child.Properties.GetValueOrDefault("formatString"),
                        SourceColumn = child.Properties.GetValueOrDefault("sourceColumn"),
                        Expression = child.Expression,
                    });
                    break;
                case "partition" when child.Expression?.Trim().Equals("calculated", StringComparison.OrdinalIgnoreCase) == true:
                    table.CalculatedExpression = child.Properties.GetValueOrDefault("source") ?? "";
                    break;
                case "measure":
                    table.Measures.Add(new MeasureDefinition
                    {
                        Name = child.Name,
                        Expression = child.Expression ?? "",
                        FormatString = child.Properties.GetValueOrDefault("formatString"),
                        DisplayFolder = child.Properties.GetValueOrDefault("displayFolder"),
                        IsHidden = Flag(child, "isHidden"),
                    });
                    break;
            }
        }
        return table;
    }

    private static void AddRelationship(ModelDefinition model, Node node)
    {
        var (fromTable, fromColumn) = SplitColumnRef(node.Properties.GetValueOrDefault("fromColumn") ?? "");
        var (toTable, toColumn) = SplitColumnRef(node.Properties.GetValueOrDefault("toColumn") ?? "");
        if (fromTable.Length == 0 || toTable.Length == 0) return;
        model.Relationships.Add(new RelationshipDefinition
        {
            Name = node.Name,
            FromTable = fromTable,
            FromColumn = fromColumn,
            ToTable = toTable,
            ToColumn = toColumn,
            IsActive = !node.Properties.TryGetValue("isActive", out var active) || !active.Equals("false", StringComparison.OrdinalIgnoreCase),
            CrossFilteringBehavior = node.Properties.GetValueOrDefault("crossFilteringBehavior") ?? "OneDirection",
            FromCardinality = TmslReader.Cardinality(node.Properties.GetValueOrDefault("fromCardinality"), "Many"),
            ToCardinality = TmslReader.Cardinality(node.Properties.GetValueOrDefault("toCardinality"), "One"),
        });
    }

    private static bool Flag(Node node, string name) =>
        node.Properties.TryGetValue(name, out var v) && !v.Equals("false", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>Sales.CustomerKey</c>, <c>'Sales Data'.'Customer Key'</c> → (table, column).</summary>
    internal static (string Table, string Column) SplitColumnRef(string value)
    {
        value = value.Trim();
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '\'')
            {
                if (quoted && i + 1 < value.Length && value[i + 1] == '\'') { current.Append('\''); i++; continue; }
                quoted = !quoted;
                continue;
            }
            if (c == '.' && !quoted) { parts.Add(current.ToString()); current.Clear(); continue; }
            current.Append(c);
        }
        parts.Add(current.ToString());
        return parts.Count >= 2 ? (string.Join(".", parts.Take(parts.Count - 1)).Trim(), parts[^1].Trim()) : ("", "");
    }

    // ------------------------------------------------------------------

    private static IEnumerable<Node> Parse(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        var roots = new List<Node>();
        var stack = new List<Node>();
        string? description = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Trim().Length == 0) continue;
            var indent = IndentOf(raw);
            var text = raw.Trim();

            if (text.StartsWith("///", StringComparison.Ordinal))
            {
                description = description is null ? text[3..].Trim() : description + "\n" + text[3..].Trim();
                continue;
            }
            if (text.StartsWith("//", StringComparison.Ordinal)) continue;

            while (stack.Count > 0 && stack[^1].Indent >= indent) stack.RemoveAt(stack.Count - 1);

            var keyword = FirstWord(text);
            if (ObjectKeywords.Contains(keyword) && !text.StartsWith(keyword + ":", StringComparison.Ordinal))
            {
                var rest = text[keyword.Length..].Trim();
                if (keyword == "ref") { // `ref table Sales`: an ordering hint in model.tmdl
                    continue;
                }
                var (name, afterName) = ReadName(rest);
                var node = new Node { Keyword = keyword, Name = name, Indent = indent, Description = description };
                description = null;
                afterName = afterName.Trim();
                if (afterName.StartsWith('='))
                {
                    var inline = afterName[1..].Trim();
                    node.Expression = ReadExpression(lines, ref i, inline, indent + 1);
                }
                if (stack.Count > 0) stack[^1].Children.Add(node); else roots.Add(node);
                stack.Add(node);
                continue;
            }

            description = null;
            if (stack.Count == 0) continue; // a stray line outside any object
            var owner = stack[^1];
            var colon = IndexOfSeparator(text, ':');
            var equals = IndexOfSeparator(text, '=');
            if (colon > 0 && (equals < 0 || colon < equals))
            {
                owner.Properties[text[..colon].Trim()] = Unquote(text[(colon + 1)..].Trim());
            }
            else if (equals > 0)
            {
                // `source = …`, `expression = …`: a property holding an expression. Kept only as text.
                var key = text[..equals].Trim();
                var value = ReadExpression(lines, ref i, text[(equals + 1)..].Trim(), indent);
                owner.Properties[key] = value;
            }
            else
            {
                owner.Properties[text] = "true"; // a bare boolean such as `isHidden`
            }
        }
        return roots;
    }

    /// <summary>
    /// The expression after <c>=</c>: the rest of the line, plus every following line indented deeper than
    /// <paramref name="childIndent"/> — or a block fenced by <c>```</c>.
    /// </summary>
    private static string ReadExpression(string[] lines, ref int i, string inline, int childIndent)
    {
        if (inline.StartsWith("```", StringComparison.Ordinal))
        {
            var block = new List<string>();
            var first = inline[3..];
            if (first.EndsWith("```", StringComparison.Ordinal)) return first[..^3].Trim();
            if (first.Trim().Length > 0) block.Add(first);
            while (++i < lines.Length)
            {
                var line = lines[i];
                if (line.Trim().EndsWith("```", StringComparison.Ordinal))
                {
                    var tail = line.Trim()[..^3];
                    if (tail.Length > 0) block.Add(tail);
                    break;
                }
                block.Add(line);
            }
            return Dedent(block);
        }

        var collected = new List<string>();
        var hasInline = inline.Length > 0;
        if (hasInline) collected.Add(inline);
        while (i + 1 < lines.Length)
        {
            var next = lines[i + 1];
            if (next.Trim().Length == 0)
            {
                // A blank line belongs to the expression only if a deeper line follows it.
                var j = i + 1;
                while (j < lines.Length && lines[j].Trim().Length == 0) j++;
                if (j < lines.Length && IndentOf(lines[j]) > childIndent) { i = j - 1; collected.Add(""); continue; }
                break;
            }
            if (IndentOf(next) <= childIndent) break;
            collected.Add(next);
            i++;
        }
        return Dedent(collected, hasInline);
    }

    /// <summary>Strips the indentation the lines share. The first line, when it came inline after <c>=</c>, has none.</summary>
    private static string Dedent(List<string> lines, bool firstIsInline = false)
    {
        var body = firstIsInline ? lines.Skip(1).ToList() : lines;
        var nonEmpty = body.Where(l => l.Trim().Length > 0).ToList();
        var common = nonEmpty.Count == 0 ? 0 : nonEmpty.Min(l => l.Length - l.TrimStart('\t', ' ').Length);
        var result = body.Select(l => l.Trim().Length == 0 ? "" : l[common..].TrimEnd()).ToList();
        if (firstIsInline) result.Insert(0, lines[0].Trim());
        return string.Join("\n", result).Trim('\n', ' ', '\t');
    }

    private static int IndentOf(string line)
    {
        var level = 0;
        var spaces = 0;
        foreach (var c in line)
        {
            if (c == '\t') { level++; spaces = 0; }
            else if (c == ' ') { if (++spaces == 4) { level++; spaces = 0; } }
            else break;
        }
        return level;
    }

    private static string FirstWord(string text)
    {
        var end = 0;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
        return text[..end];
    }

    private static (string Name, string Remainder) ReadName(string text)
    {
        if (text.StartsWith('\''))
        {
            var sb = new StringBuilder();
            for (var i = 1; i < text.Length; i++)
            {
                if (text[i] == '\'')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\'') { sb.Append('\''); i++; continue; }
                    return (sb.ToString(), text[(i + 1)..]);
                }
                sb.Append(text[i]);
            }
            return (sb.ToString(), "");
        }
        var eq = text.IndexOf('=');
        return eq >= 0 ? (text[..eq].Trim(), text[eq..]) : (text.Trim(), "");
    }

    private static int IndexOfSeparator(string text, char separator)
    {
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\'' || text[i] == '"') quoted = !quoted;
            else if (!quoted && text[i] == separator) return i;
        }
        return -1;
    }

    private static string Unquote(string value) =>
        value.Length >= 2 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\"\"", "\"") : value;
}

/// <summary>Writes a model as the TMDL parts of a Power BI Project's <c>*.SemanticModel</c> folder.</summary>
public static class TmdlWriter
{
    /// <summary>Path (relative to the <c>*.SemanticModel</c> folder) → content.</summary>
    public static IReadOnlyDictionary<string, string> Write(ModelDefinition model)
    {
        var parts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["definition.pbism"] = "{\n  \"version\": \"4.2\",\n  \"settings\": {}\n}\n",
            ["definition/database.tmdl"] = "database\n\tcompatibilityLevel: 1601\n",
        };

        var m = new StringBuilder();
        m.Append("model Model\n");
        m.Append("\tculture: ").Append(model.Culture).Append('\n');
        m.Append("\tdefaultPowerBIDataSourceVersion: powerBI_V3\n");
        m.Append("\tsourceQueryCulture: ").Append(model.Culture).Append('\n');
        m.Append('\n');
        foreach (var t in model.Tables) m.Append("ref table ").Append(Name(t.Name)).Append('\n');
        parts["definition/model.tmdl"] = m.ToString();

        foreach (var table in model.Tables)
        {
            var sb = new StringBuilder();
            if (table.Description is { Length: > 0 } d)
                foreach (var line in d.Split('\n')) sb.Append("/// ").Append(line).Append('\n');
            sb.Append("table ").Append(Name(table.Name)).Append('\n');
            if (table.IsHidden) sb.Append("\tisHidden\n");
            foreach (var measure in table.Measures)
            {
                sb.Append('\n');
                sb.Append("\tmeasure ").Append(Name(measure.Name)).Append(" =");
                AppendExpression(sb, measure.Expression, 1);
                if (measure.FormatString is { Length: > 0 } f) sb.Append("\t\tformatString: ").Append(f).Append('\n');
                if (measure.DisplayFolder is { Length: > 0 } folder) sb.Append("\t\tdisplayFolder: ").Append(folder).Append('\n');
                if (measure.IsHidden) sb.Append("\t\tisHidden\n");
            }
            foreach (var column in table.Columns)
            {
                sb.Append('\n');
                sb.Append("\tcolumn ").Append(Name(column.Name));
                if (column.Expression is { Length: > 0 } expr)
                {
                    sb.Append(" =");
                    AppendExpression(sb, expr, 1);
                }
                else sb.Append('\n');
                sb.Append("\t\tdataType: ").Append(DataTypes.Name(column.DataType)).Append('\n');
                if (column.FormatString is { Length: > 0 } f) sb.Append("\t\tformatString: ").Append(f).Append('\n');
                if (column.IsHidden) sb.Append("\t\tisHidden\n");
                if (column.Expression is null) sb.Append("\t\tsourceColumn: ").Append(column.SourceColumn ?? column.Name).Append('\n');
                sb.Append("\t\tsummarizeBy: ").Append(column.DataType is DataType.Double or DataType.Decimal ? "sum" : "none").Append('\n');
            }
            sb.Append('\n');
            if (table.CalculatedExpression is { } calculated)
            {
                sb.Append("\tpartition ").Append(Name(table.Name)).Append(" = calculated\n");
                sb.Append("\t\tmode: import\n");
                sb.Append("\t\tsource =");
                AppendExpression(sb, calculated.Length > 0 ? calculated : "{}", 2);
            }
            else
            {
                sb.Append("\tpartition ").Append(Name(table.Name)).Append(" = m\n");
                sb.Append("\t\tmode: import\n");
                sb.Append("\t\tsource = #table({}, {})\n");
            }
            parts[$"definition/tables/{FileName(table.Name)}.tmdl"] = sb.ToString();
        }

        if (model.Relationships.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var r in model.Relationships)
            {
                sb.Append("relationship ").Append(Name(r.Name)).Append('\n');
                if (!r.IsActive) sb.Append("\tisActive: false\n");
                if (!r.CrossFilteringBehavior.Equals("OneDirection", StringComparison.OrdinalIgnoreCase))
                    sb.Append("\tcrossFilteringBehavior: ").Append(r.CrossFilteringBehavior).Append('\n');
                if (r.FromCardinality != "Many") sb.Append("\tfromCardinality: one\n");
                if (r.ToCardinality != "One") sb.Append("\ttoCardinality: many\n");
                sb.Append("\tfromColumn: ").Append(Name(r.FromTable)).Append('.').Append(Name(r.FromColumn)).Append('\n');
                sb.Append("\ttoColumn: ").Append(Name(r.ToTable)).Append('.').Append(Name(r.ToColumn)).Append('\n');
                sb.Append('\n');
            }
            parts["definition/relationships.tmdl"] = sb.ToString();
        }
        return parts;
    }

    private static void AppendExpression(StringBuilder sb, string expression, int indent)
    {
        var lines = expression.Replace("\r\n", "\n").Trim().Split('\n');
        if (lines.Length == 1) { sb.Append(' ').Append(lines[0].Trim()).Append('\n'); return; }
        sb.Append('\n');
        foreach (var line in lines) sb.Append('\t', indent + 2).Append(line.TrimEnd()).Append('\n');
    }

    /// <summary>A TMDL name, quoted when it holds anything but letters, digits and underscores.</summary>
    public static string Name(string name)
    {
        var plain = name.Length > 0 && !char.IsDigit(name[0]) && name.All(c => char.IsLetterOrDigit(c) || c == '_');
        return plain ? name : "'" + name.Replace("'", "''") + "'";
    }

    private static string FileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
