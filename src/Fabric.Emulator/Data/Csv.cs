using System.Text;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Data;

/// <summary>CSV per table: a header row naming the columns, comma or semicolon separated, quotes as RFC 4180.</summary>
public static class Csv
{
    public static List<object?[]> Read(TableDefinition table, string text)
    {
        var records = Parse(text);
        if (records.Count == 0) return [];
        var header = records[0];
        var map = header.Select(h => table.ColumnIndex(h.Trim())).ToArray();
        var unknown = header.Where((h, i) => map[i] < 0 && h.Trim().Length > 0).ToList();
        if (unknown.Count > 0)
            throw new InvalidDataException($"The CSV for table '{table.Name}' has columns the model does not: {string.Join(", ", unknown)}.");
        var rows = new List<object?[]>(records.Count - 1);
        for (var r = 1; r < records.Count; r++)
        {
            var record = records[r];
            if (record.Count == 1 && record[0].Length == 0) continue;
            var row = new object?[table.Columns.Count];
            for (var i = 0; i < map.Length && i < record.Count; i++)
            {
                if (map[i] < 0) continue;
                try { row[map[i]] = DataTypes.Coerce(record[i], table.Columns[map[i]].DataType); }
                catch (InvalidDataException e) { throw new InvalidDataException($"{table.Name}, line {r + 1}, column '{header[i]}': {e.Message}"); }
            }
            rows.Add(row);
        }
        return rows;
    }

    public static string Write(TableDefinition table, IEnumerable<object?[]> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", table.Columns.Select(c => Quote(c.Name))));
        foreach (var row in rows)
            sb.AppendLine(string.Join(",", row.Select(v => v is null ? "" : Quote(Format(v)))));
        return sb.ToString();
    }

    private static string Format(object v) => v switch
    {
        DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd") : d.ToString("yyyy-MM-dd'T'HH:mm:ss"),
        double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? "",
    };

    private static string Quote(string s) => s.IndexOfAny([',', '"', '\n', '\r', ';']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

    public static List<List<string>> Parse(string text)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var firstLine = text.Split('\n', 2)[0];
        var separator = firstLine.Count(c => c == ';') > firstLine.Count(c => c == ',') ? ';' : ',';
        var records = new List<List<string>>();
        var record = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"') quoted = true;
            else if (c == separator) { record.Add(field.ToString()); field.Clear(); }
            else if (c == '\n' || c == '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                record.Add(field.ToString()); field.Clear();
                records.Add(record); record = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || record.Count > 0) { record.Add(field.ToString()); records.Add(record); }
        return records;
    }
}
