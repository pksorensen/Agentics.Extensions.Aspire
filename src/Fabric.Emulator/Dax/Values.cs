using System.Globalization;

namespace Fabric.Emulator.Dax;

/// <summary>A column of a table value. <c>Table</c> is set when the column carries a model column's lineage.</summary>
public sealed record TableColumn(string Name, string? Table, string? ModelColumn)
{
    /// <summary>The key executeQueries uses: <c>Table[Column]</c> for a model column, <c>[Name]</c> otherwise.</summary>
    public string Key => Table is not null && ModelColumn is not null && Name == ModelColumn ? $"{Table}[{ModelColumn}]" : $"[{Name}]";
    public static TableColumn Model(string table, string column) => new(column, table, column);
    public static TableColumn Named(string name) => new(name, null, null);
}

/// <summary>A row of a table value; <c>BaseTable</c>/<c>BaseRow</c> when it is a row of a model table.</summary>
public sealed class TableRow(object?[] values, string? baseTable = null, int baseRow = -1)
{
    public object?[] Values { get; } = values;
    public string? BaseTable { get; } = baseTable;
    public int BaseRow { get; } = baseRow;
}

/// <summary>A table: the result of a table expression.</summary>
public sealed class TableValue(List<TableColumn> columns, List<TableRow> rows)
{
    public List<TableColumn> Columns { get; } = columns;
    public List<TableRow> Rows { get; } = rows;

    public int IndexOf(string? table, string column)
    {
        for (var i = 0; i < Columns.Count; i++)
        {
            var c = Columns[i];
            if (table is null)
            {
                if (c.Table is null && string.Equals(c.Name, column, StringComparison.OrdinalIgnoreCase)) return i;
            }
            else if (string.Equals(c.Table, table, StringComparison.OrdinalIgnoreCase) &&
                     string.Equals(c.ModelColumn, column, StringComparison.OrdinalIgnoreCase)) return i;
        }
        // [Name] also finds a model column by its name when nothing else is called that.
        if (table is null)
            for (var i = 0; i < Columns.Count; i++)
                if (string.Equals(Columns[i].Name, column, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>DAX value semantics: blank, numbers, text (compared case-insensitively), dates, booleans.</summary>
public static class Values
{
    public static readonly IEqualityComparer<object?> Comparer = new ValueComparer();

    public static bool IsBlank(object? v) => v is null;

    public static bool IsNumber(object? v) => v is long or double or int or decimal;

    public static double ToDouble(object? v) => v switch
    {
        null => 0,
        long l => l,
        int i => i,
        double d => d,
        decimal m => (double)m,
        bool b => b ? 1 : 0,
        DateTime dt => dt.ToOADate(),
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        string s => throw new DaxException($"Cannot convert value '{s}' of type Text to type Number."),
        _ => throw new DaxException($"Cannot convert value '{v}' to type Number."),
    };

    public static bool ToBool(object? v) => v switch
    {
        null => false,
        bool b => b,
        long l => l != 0,
        double d => d != 0,
        string s when s.Equals("true", StringComparison.OrdinalIgnoreCase) => true,
        string s when s.Equals("false", StringComparison.OrdinalIgnoreCase) => false,
        string s => throw new DaxException($"Cannot convert value '{s}' of type Text to type True/False."),
        _ => true,
    };

    public static string ToText(object? v) => v switch
    {
        null => "",
        string s => s,
        bool b => b ? "True" : "False",
        double d => d.ToString(CultureInfo.InvariantCulture),
        long l => l.ToString(CultureInfo.InvariantCulture),
        DateTime dt => dt.TimeOfDay == TimeSpan.Zero ? dt.ToString("M/d/yyyy", CultureInfo.InvariantCulture) : dt.ToString("M/d/yyyy h:mm:ss tt", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };

    public static string TypeName(object? v) => v switch
    {
        null => "Blank",
        string => "Text",
        bool => "True/False",
        long or int => "Integer",
        double or decimal => "Number",
        DateTime => "Date",
        _ => v.GetType().Name,
    };

    /// <summary>DAX comparison: blank equals 0, "" and FALSE; text against a number is an error.</summary>
    public static int Compare(object? a, object? b)
    {
        if (a is null && b is null) return 0;
        if (a is null) return -Compare(b, null);
        if (b is null)
        {
            return a switch
            {
                string s => s.Length == 0 ? 0 : 1,
                bool x => x ? 1 : 0,
                DateTime => 1,
                _ => ToDouble(a).CompareTo(0d),
            };
        }
        if (a is string sa && b is string sb) return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        if (a is string || b is string)
            throw new DaxException($"DAX comparison operations do not support comparing values of type {TypeName(a)} with values of type {TypeName(b)}. Consider using the VALUE or FORMAT function to convert one of the values.");
        if (a is DateTime da && b is DateTime db) return da.CompareTo(db);
        if (a is bool ba && b is bool bb) return ba.CompareTo(bb);
        return ToDouble(a).CompareTo(ToDouble(b));
    }

    /// <summary>Ordering for ORDER BY and TOPN: blanks first, then numbers, text, booleans.</summary>
    public static int OrderCompare(object? a, object? b)
    {
        if (a is null || b is null) return a is null ? (b is null ? 0 : -1) : 1;
        if (a is string sa && b is string sb) return string.Compare(sa, sb, StringComparison.OrdinalIgnoreCase);
        if (a is string) return 1;
        if (b is string) return -1;
        return Compare(a, b);
    }

    private sealed class ValueComparer : IEqualityComparer<object?>
    {
        public new bool Equals(object? x, object? y)
        {
            if (x is null || y is null) return x is null && y is null;
            if (x is string sx && y is string sy) return string.Equals(sx, sy, StringComparison.OrdinalIgnoreCase);
            if (IsNumber(x) && IsNumber(y)) return ToDouble(x) == ToDouble(y);
            return x.Equals(y);
        }

        public int GetHashCode(object? v) => v switch
        {
            null => 0,
            string s => StringComparer.OrdinalIgnoreCase.GetHashCode(s),
            long or int or double or decimal => ToDouble(v).GetHashCode(),
            _ => v.GetHashCode(),
        };
    }
}
