using System.Globalization;

namespace Fabric.Emulator.Model;

/// <summary>
/// A semantic model's definition: tables, typed columns, measures and relationships — the part of a
/// Power BI model this emulator understands. Read from TMSL (<c>model.bim</c>, a <c>.pbit</c>'s
/// <c>DataModelSchema</c>) or TMDL, and written back as TMDL.
/// </summary>
public sealed class ModelDefinition
{
    public string Name { get; set; } = "Model";
    public string Culture { get; set; } = "en-US";
    public List<TableDefinition> Tables { get; } = [];
    public List<RelationshipDefinition> Relationships { get; } = [];
    /// <summary>Row-level security roles the model defines. Read so they can be named; not applied.</summary>
    public List<string> Roles { get; } = [];

    public TableDefinition? FindTable(string name) =>
        Tables.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    public (TableDefinition Table, MeasureDefinition Measure)? FindMeasure(string name)
    {
        foreach (var t in Tables)
            foreach (var m in t.Measures)
                if (string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase))
                    return (t, m);
        return null;
    }
}

public sealed class TableDefinition
{
    public required string Name { get; set; }
    public string? Description { get; set; }
    public bool IsHidden { get; set; }
    /// <summary>A calculated table (its partition is a DAX expression). Not computed in v1: querying it is an error.</summary>
    public bool IsCalculated => CalculatedExpression is not null;
    public string? CalculatedExpression { get; set; }
    public List<ColumnDefinition> Columns { get; } = [];
    public List<MeasureDefinition> Measures { get; } = [];

    public ColumnDefinition? FindColumn(string name) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public int ColumnIndex(string name) =>
        Columns.FindIndex(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class ColumnDefinition
{
    public required string Name { get; set; }
    public DataType DataType { get; set; } = DataType.String;
    public bool IsHidden { get; set; }
    public string? FormatString { get; set; }
    public string? SourceColumn { get; set; }
    /// <summary>A calculated column's DAX. Kept for the definition; its values are not computed in v1.</summary>
    public string? Expression { get; set; }
}

public sealed class MeasureDefinition
{
    public required string Name { get; set; }
    public required string Expression { get; set; }
    public string? FormatString { get; set; }
    public string? DisplayFolder { get; set; }
    public bool IsHidden { get; set; }
}

/// <summary>A many-to-one relationship: <c>From</c> is the many side, <c>To</c> the one side.</summary>
public sealed class RelationshipDefinition
{
    public string Name { get; set; } = Guid.NewGuid().ToString();
    public required string FromTable { get; set; }
    public required string FromColumn { get; set; }
    public required string ToTable { get; set; }
    public required string ToColumn { get; set; }
    public bool IsActive { get; set; } = true;
    /// <summary><c>OneDirection</c> (the default) or <c>BothDirections</c>. Only one direction is evaluated in v1.</summary>
    public string CrossFilteringBehavior { get; set; } = "OneDirection";
    /// <summary><c>Many</c> (the default) or <c>One</c>.</summary>
    public string FromCardinality { get; set; } = "Many";
    /// <summary><c>One</c> (the default) or <c>Many</c>.</summary>
    public string ToCardinality { get; set; } = "One";

    /// <summary>A relationship whose filters can also flow from the many side to the one side, which v1 does not evaluate.</summary>
    public bool FiltersBothWays =>
        CrossFilteringBehavior.Equals("BothDirections", StringComparison.OrdinalIgnoreCase)
        || FromCardinality.Equals("One", StringComparison.OrdinalIgnoreCase);

    public bool IsManyToMany => ToCardinality.Equals("Many", StringComparison.OrdinalIgnoreCase);

    public string Describe => $"'{FromTable}'[{FromColumn}] → '{ToTable}'[{ToColumn}]";
}

/// <summary>The tabular data types, named as TMSL and TMDL name them.</summary>
public enum DataType
{
    String,
    Int64,
    Double,
    Decimal,
    DateTime,
    Boolean,
}

public static class DataTypes
{
    public static DataType Parse(string? value) => (value ?? "").Trim().ToLowerInvariant() switch
    {
        "int64" or "integer" or "whole number" or "int" => DataType.Int64,
        "double" or "number" or "decimal number" => DataType.Double,
        "decimal" or "currency" or "fixed decimal number" => DataType.Decimal,
        "datetime" or "date" or "datetimeoffset" or "time" => DataType.DateTime,
        "boolean" or "bool" or "true/false" => DataType.Boolean,
        _ => DataType.String,
    };

    /// <summary>The name TMSL and TMDL use.</summary>
    public static string Name(DataType type) => type switch
    {
        DataType.Int64 => "int64",
        DataType.Double => "double",
        DataType.Decimal => "decimal",
        DataType.DateTime => "dateTime",
        DataType.Boolean => "boolean",
        _ => "string",
    };

    /// <summary>The type names the Power BI REST API uses for a dataset's columns.</summary>
    public static string RestName(DataType type) => type switch
    {
        DataType.Int64 => "Int64",
        DataType.Double => "Double",
        DataType.Decimal => "Decimal",
        DataType.DateTime => "DateTime",
        DataType.Boolean => "Boolean",
        _ => "String",
    };

    /// <summary>
    /// A value as the store keeps it: <c>long</c>, <c>double</c>, <c>DateTime</c>, <c>bool</c>,
    /// <c>string</c> or null (blank). Decimal columns are held as double.
    /// </summary>
    public static object? Coerce(object? value, DataType type)
    {
        if (value is null) return null;
        if (value is System.Text.Json.JsonElement json) value = FromJson(json);
        if (value is null) return null;
        if (value is string s && s.Length == 0 && type != DataType.String) return null;
        try
        {
            return type switch
            {
                DataType.Int64 => value switch
                {
                    long l => l,
                    int i => (long)i,
                    double d => (long)Math.Round(d),
                    decimal m => (long)Math.Round(m),
                    bool b => b ? 1L : 0L,
                    string str => long.Parse(str, NumberStyles.Any, CultureInfo.InvariantCulture),
                    _ => Convert.ToInt64(value, CultureInfo.InvariantCulture),
                },
                DataType.Double or DataType.Decimal => value switch
                {
                    double d => d,
                    long l => (double)l,
                    int i => (double)i,
                    decimal m => (double)m,
                    string str => double.Parse(str, NumberStyles.Any, CultureInfo.InvariantCulture),
                    _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
                },
                DataType.DateTime => value switch
                {
                    DateTime dt => dt,
                    DateTimeOffset dto => dto.DateTime,
                    DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                    string str => DateTime.Parse(str, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                    _ => Convert.ToDateTime(value, CultureInfo.InvariantCulture),
                },
                DataType.Boolean => value switch
                {
                    bool b => b,
                    string str => str.Trim().ToLowerInvariant() is "true" or "1" or "yes",
                    long l => l != 0,
                    double d => d != 0,
                    _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
                },
                _ => value switch
                {
                    string str => str,
                    DateTime dt => dt.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
                    double d => d.ToString(CultureInfo.InvariantCulture),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                },
            };
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            throw new InvalidDataException($"'{value}' is not a valid {RestName(type)} value.");
        }
    }

    public static object? FromJson(System.Text.Json.JsonElement json) => json.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined => null,
        System.Text.Json.JsonValueKind.True => true,
        System.Text.Json.JsonValueKind.False => false,
        System.Text.Json.JsonValueKind.Number => json.TryGetInt64(out var l) ? l : json.GetDouble(),
        System.Text.Json.JsonValueKind.String => json.GetString(),
        _ => json.GetRawText(),
    };
}
