using System.Diagnostics;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Dax;

/// <summary>A model and its rows, as the engine reads them. Rows are aligned with the table's columns.</summary>
public interface IModelData
{
    ModelDefinition Model { get; }
    IReadOnlyList<object?[]> RowsOf(TableDefinition table);

    /// <summary>Why a calculated column has no values, when computing it failed.</summary>
    string? ColumnError(TableDefinition table, ColumnDefinition column) => null;
}

/// <summary>
/// The filter context: per-column value filters and per-table row filters. Filters reach a table directly,
/// or from the one side of a relationship to the many side — never the other way.
/// </summary>
internal sealed class FilterContext
{
    public Dictionary<(string Table, string Column), HashSet<object?>> Columns { get; } = [];
    public Dictionary<string, HashSet<int>> Rows { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int[]> Cache { get; } = new(StringComparer.Ordinal);

    public FilterContext Clone()
    {
        var c = new FilterContext();
        foreach (var (k, v) in Columns) c.Columns[k] = v;
        foreach (var (k, v) in Rows) c.Rows[k] = v;
        return c;
    }
}

internal sealed class Scope
{
    public required FilterContext Filters { get; init; }
    public List<(TableValue Table, TableRow Row)> RowContexts { get; init; } = [];
    public Dictionary<string, object?> Vars { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public Scope With(FilterContext? filters = null, List<(TableValue, TableRow)>? rows = null, Dictionary<string, object?>? vars = null) => new()
    {
        Filters = filters ?? Filters,
        RowContexts = rows ?? RowContexts,
        Vars = vars ?? Vars,
    };

    public Scope PushRow(TableValue table, TableRow row) => With(rows: [.. RowContexts, (table, row)]);
}

/// <summary>
/// Evaluates a DAX query against one model: an interpreter over in-memory rows with a real filter context,
/// context transition and blank semantics. Anything outside the supported subset is an error, never a guess.
/// </summary>
public sealed partial class DaxEngine
{
    public static readonly TimeSpan DefaultTimeLimit = TimeSpan.FromSeconds(30);

    private readonly IModelData _data;
    private readonly ModelDefinition _model;
    private readonly Dictionary<string, (TableDefinition Table, string Text, Expr? Parsed)> _measures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Dictionary<object, int>> _keyIndex = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = new();
    private readonly TimeSpan _limit;
    private int _depth;

    public DaxEngine(IModelData data, TimeSpan? timeLimit = null)
    {
        _data = data;
        _model = data.Model;
        _limit = timeLimit ?? DefaultTimeLimit;
        foreach (var t in _model.Tables)
            foreach (var m in t.Measures)
                _measures[m.Name] = (t, m.Expression, null);
    }

    /// <summary>Runs a query; one table per EVALUATE.</summary>
    public IReadOnlyList<TableValue> Execute(string query)
    {
        _clock.Restart();
        var parsed = Parser.ParseQuery(query);
        foreach (var m in parsed.Measures)
        {
            var table = FindTable(m.Table) ?? throw new DaxException($"Cannot find table '{m.Table}'.");
            _measures[m.Name] = (table, m.Text, m.Body);
        }

        var scope = new Scope { Filters = new FilterContext() };
        foreach (var (name, value) in parsed.Vars)
            scope.Vars[name] = Eval(value, scope);

        var results = new List<TableValue>();
        foreach (var statement in parsed.Evaluates)
        {
            var value = Eval(statement.Table, scope);
            if (value is not TableValue table)
                throw new DaxException("The expression specified in the query is not a valid table expression.");
            if (statement.OrderBy.Count > 0) table = Order(table, statement.OrderBy, scope);
            results.Add(table);
        }
        return results;
    }

    /// <summary>
    /// A calculated column's values: its expression evaluated once per row of its table, in that row's
    /// context and no filters, as Power BI does at refresh.
    /// </summary>
    public object?[] ComputeColumn(TableDefinition table, ColumnDefinition column)
    {
        _clock.Restart();
        var expr = Parser.ParseExpression(column.Expression ?? throw new ArgumentException("Not a calculated column."));
        var all = BaseTable(table, Enumerable.Range(0, RowsOf(table).Count));
        var scope = new Scope { Filters = new FilterContext() };
        var values = new object?[all.Rows.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = Scalar(expr, scope.PushRow(all, all.Rows[i]));
        return values;
    }

    /// <summary>Evaluates one scalar expression in an empty filter context (used for model measures in the UI).</summary>
    public object? EvaluateScalar(string expression)
    {
        _clock.Restart();
        var value = Eval(Parser.ParseExpression(expression), new Scope { Filters = new FilterContext() });
        if (value is TableValue) throw new DaxException("The expression returns a table, not a single value.");
        return value;
    }

    // ------------------------------------------------------------------
    // Model lookups
    // ------------------------------------------------------------------

    private TableDefinition? FindTable(string name) => _model.FindTable(name);

    private (TableDefinition Table, int Index) ResolveColumn(ColumnRef c)
    {
        var table = FindTable(c.Table) ?? throw new DaxException($"Cannot find table '{c.Table}'.");
        var index = table.ColumnIndex(c.Column);
        if (index < 0) throw new DaxException($"Column '{c.Column}' in table '{table.Name}' cannot be found or may not be used in this expression.");
        if (_data.ColumnError(table, table.Columns[index]) is { } error)
            throw new DaxException($"The calculated column '{table.Name}'[{table.Columns[index].Name}] has no values because its expression failed: {error}");
        return (table, index);
    }

    private IReadOnlyList<object?[]> RowsOf(TableDefinition t) => t.IsCalculated
        ? throw new DaxException($"'{t.Name}' is a calculated table. This emulator does not compute calculated tables, so it cannot answer queries that use it.")
        : _data.RowsOf(t);

    private IEnumerable<RelationshipDefinition> Outgoing(TableDefinition t) =>
        _model.Relationships.Where(r => r.IsActive && string.Equals(r.FromTable, t.Name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The one side's key → row index.</summary>
    private Dictionary<object, int> KeyIndex(TableDefinition table, int column)
    {
        var key = table.Name + "\u0001" + column;
        if (_keyIndex.TryGetValue(key, out var index)) return index;
        index = new Dictionary<object, int>(new NonNullComparer());
        var rows = RowsOf(table);
        for (var i = 0; i < rows.Count; i++)
            if (rows[i][column] is { } v) index.TryAdd(v, i);
        _keyIndex[key] = index;
        return index;
    }

    private sealed class NonNullComparer : IEqualityComparer<object>
    {
        public new bool Equals(object? x, object? y) => Values.Comparer.Equals(x, y);
        public int GetHashCode(object obj) => Values.Comparer.GetHashCode(obj);
    }

    /// <summary>Tables reachable from <paramref name="t"/> through many-to-one relationships: its expanded table.</summary>
    private List<TableDefinition> Expanded(TableDefinition t)
    {
        var seen = new List<TableDefinition> { t };
        for (var i = 0; i < seen.Count; i++)
            foreach (var r in Outgoing(seen[i]))
                if (FindTable(r.ToTable) is { } to && !seen.Contains(to)) seen.Add(to);
        return seen;
    }

    // ------------------------------------------------------------------
    // Filter context
    // ------------------------------------------------------------------

    private void Tick()
    {
        if (_clock.Elapsed > _limit)
            throw new DaxException($"The query took longer than the emulator's limit of {_limit.TotalSeconds:0} seconds.");
    }

    private bool IsFiltered(TableDefinition t, FilterContext fc, HashSet<string>? seen = null)
    {
        seen ??= new(StringComparer.Ordinal);
        if (!seen.Add(t.Name)) return false;
        if (fc.Rows.ContainsKey(t.Name)) return true;
        foreach (var key in fc.Columns.Keys) if (key.Table == t.Name) return true;
        foreach (var r in Outgoing(t))
            if (FindTable(r.ToTable) is { } to && IsFiltered(to, fc, seen)) return true;
        return false;
    }

    /// <summary>The rows of a model table visible in a filter context.</summary>
    private int[] Visible(TableDefinition t, FilterContext fc)
    {
        if (fc.Cache.TryGetValue(t.Name, out var cached)) return cached;
        Tick();
        // A filter on the many side of a two-way relationship would reach this table in Power BI. This
        // emulator only filters one way, so rather than answer differently it refuses.
        foreach (var r in _model.Relationships)
            if (r.IsActive && r.FiltersBothWays && string.Equals(r.ToTable, t.Name, StringComparison.OrdinalIgnoreCase)
                && FindTable(r.FromTable) is { } many
                && IsFiltered(many, fc, new HashSet<string>(StringComparer.Ordinal) { t.Name })) // a filter not coming from t itself
                throw new DaxException($"The relationship {r.Describe} filters in both directions, and this query filters '{many.Name}'. This emulator evaluates relationships in one direction only (one side to many side), so it cannot answer this query the way Power BI would. Set the relationship to single direction, or filter '{t.Name}' directly.");
        var rows = RowsOf(t);
        IEnumerable<int> visible = Enumerable.Range(0, rows.Count);

        foreach (var ((table, column), allowed) in fc.Columns)
        {
            if (table != t.Name) continue;
            var index = t.ColumnIndex(column);
            var set = allowed;
            visible = visible.Where(i => set.Contains(rows[i][index]));
        }
        if (fc.Rows.TryGetValue(t.Name, out var rowFilter))
            visible = visible.Where(rowFilter.Contains);

        foreach (var r in Outgoing(t))
        {
            if (FindTable(r.ToTable) is not { } to || !IsFiltered(to, fc)) continue;
            var fromIndex = t.ColumnIndex(r.FromColumn);
            var toIndex = to.ColumnIndex(r.ToColumn);
            if (fromIndex < 0 || toIndex < 0) continue;
            var toRows = RowsOf(to);
            var keys = new HashSet<object?>(Visible(to, fc).Select(i => toRows[i][toIndex]), Values.Comparer);
            visible = visible.Where(i => rows[i][fromIndex] is { } fk && keys.Contains(fk));
        }

        var result = visible.ToArray();
        fc.Cache[t.Name] = result;
        return result;
    }

    private TableValue BaseTable(TableDefinition t, IEnumerable<int> rowIndices)
    {
        var columns = t.Columns.Select(c => TableColumn.Model(t.Name, c.Name)).ToList();
        var rows = RowsOf(t);
        return new TableValue(columns, rowIndices.Select(i => new TableRow(rows[i], t.Name, i)).ToList());
    }

    /// <summary>Turns the current rows into filters (context transition), dropping the row contexts.</summary>
    private FilterContext Transition(Scope scope)
    {
        if (scope.RowContexts.Count == 0) return scope.Filters;
        var fc = scope.Filters.Clone();
        foreach (var (table, row) in scope.RowContexts)
        {
            if (row.BaseTable is { } bt)
            {
                foreach (var key in fc.Columns.Keys.Where(k => k.Table == bt).ToList()) fc.Columns.Remove(key);
                fc.Rows[bt] = [row.BaseRow];
            }
            for (var i = 0; i < table.Columns.Count; i++)
            {
                var c = table.Columns[i];
                if (c.Table is null || c.ModelColumn is null || c.Table == row.BaseTable) continue;
                fc.Columns[(c.Table, c.ModelColumn)] = new HashSet<object?>([row.Values[i]], Values.Comparer);
            }
        }
        return fc;
    }

    // ------------------------------------------------------------------
    // Evaluation
    // ------------------------------------------------------------------

    private object? Eval(Expr expr, Scope scope)
    {
        switch (expr)
        {
            case Literal l: return l.Value;
            case ColumnRef c: return ColumnValue(c, scope);
            case BracketRef b: return BracketValue(b.Name, scope);
            case NameRef n:
                if (scope.Vars.TryGetValue(n.Name, out var v)) return v;
                if (FindTable(n.Name) is { } t) return BaseTable(t, Visible(t, scope.Filters));
                throw new DaxException($"Failed to resolve name '{n.Name}'. It is not a valid table, variable, or function name.");
            case Unary u: return EvalUnary(u, scope);
            case Binary b: return EvalBinary(b, scope);
            case Call call: return EvalCall(call, scope);
            case TableConstructor tc: return Construct(tc, scope);
            case VarBlock vb:
                var vars = new Dictionary<string, object?>(scope.Vars, StringComparer.OrdinalIgnoreCase);
                var inner = scope.With(vars: vars);
                foreach (var (name, value) in vb.Vars) vars[name] = Eval(value, inner);
                return Eval(vb.Body, inner);
            default:
                throw new DaxException($"Unsupported expression {expr.GetType().Name}.");
        }
    }

    private object? Scalar(Expr expr, Scope scope)
    {
        var v = Eval(expr, scope);
        if (v is TableValue t)
        {
            if (t.Columns.Count == 1 && t.Rows.Count <= 1) return t.Rows.Count == 0 ? null : t.Rows[0].Values[0];
            throw new DaxException("A table of multiple values was supplied where a single value was expected.");
        }
        return v;
    }

    private TableValue Table(Expr expr, Scope scope)
    {
        var v = Eval(expr, scope);
        return v as TableValue ?? throw new DaxException("The expression specified in the query is not a valid table expression.");
    }

    private object? ColumnValue(ColumnRef c, Scope scope)
    {
        if (scope.Vars.ContainsKey(c.Table) && scope.Vars[c.Table] is TableValue varTable)
        {
            // A column of a variable's table, inside an iteration over it.
            for (var i = scope.RowContexts.Count - 1; i >= 0; i--)
            {
                var (tv, row) = scope.RowContexts[i];
                if (!ReferenceEquals(tv, varTable)) continue;
                var idx = tv.IndexOf(null, c.Column);
                if (idx < 0) idx = tv.Columns.FindIndex(x => string.Equals(x.ModelColumn ?? x.Name, c.Column, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) return row.Values[idx];
            }
        }
        if (FindTable(c.Table) is { } owner && owner.ColumnIndex(c.Column) < 0 && owner.Measures.Any(m => string.Equals(m.Name, c.Column, StringComparison.OrdinalIgnoreCase)))
            return Measure(c.Column, scope); // 'Sales'[Revenue]: a measure qualified by its table
        var (table, index) = ResolveColumn(c);
        for (var i = scope.RowContexts.Count - 1; i >= 0; i--)
        {
            var (tv, row) = scope.RowContexts[i];
            if (row.BaseTable == table.Name) return RowsOf(table)[row.BaseRow][index];
            var at = tv.IndexOf(table.Name, table.Columns[index].Name);
            if (at >= 0) return row.Values[at];
        }
        throw new DaxException(
            $"A single value for column '{table.Columns[index].Name}' in table '{table.Name}' cannot be determined. This can happen when a measure formula refers to a column that contains many values without specifying an aggregation such as min, max, count, or sum to get a single result.");
    }

    private object? BracketValue(string name, Scope scope)
    {
        for (var i = scope.RowContexts.Count - 1; i >= 0; i--)
        {
            var (tv, row) = scope.RowContexts[i];
            for (var c = 0; c < tv.Columns.Count; c++)
                if (tv.Columns[c].Table is null && string.Equals(tv.Columns[c].Name, name, StringComparison.OrdinalIgnoreCase))
                    return row.Values[c];
        }
        if (_measures.ContainsKey(name)) return Measure(name, scope);
        for (var i = scope.RowContexts.Count - 1; i >= 0; i--)
        {
            var (tv, row) = scope.RowContexts[i];
            var c = tv.IndexOf(null, name);
            if (c >= 0) return row.Values[c];
        }
        throw new DaxException($"The value for '{name}' cannot be determined. Either the column doesn't exist, or there is no current row for this column.");
    }

    private object? Measure(string name, Scope scope)
    {
        var (table, text, parsed) = _measures[name];
        if (parsed is null)
        {
            try { parsed = Parser.ParseExpression(text); }
            catch (DaxException e) { throw new DaxException($"The measure '{table.Name}'[{name}] could not be evaluated: {e.Message}"); }
            _measures[name] = (table, text, parsed);
        }
        if (++_depth > 64)
        {
            _depth = 0;
            throw new DaxException($"A circular dependency was detected: the measure '{name}' refers to itself.");
        }
        try
        {
            var inner = new Scope { Filters = Transition(scope) };
            return Scalar(parsed, inner);
        }
        finally { _depth--; }
    }

    private object? EvalUnary(Unary u, Scope scope)
    {
        var v = Scalar(u.Operand, scope);
        return u.Op switch
        {
            "-" => v switch { null => null, long l => -l, _ => -Values.ToDouble(v) },
            "NOT" => !Values.ToBool(v),
            _ => throw new DaxException($"Operator {u.Op} is not supported."),
        };
    }

    private object? EvalBinary(Binary b, Scope scope)
    {
        switch (b.Op)
        {
            case "&&": return Values.ToBool(Scalar(b.Left, scope)) && Values.ToBool(Scalar(b.Right, scope));
            case "||": return Values.ToBool(Scalar(b.Left, scope)) || Values.ToBool(Scalar(b.Right, scope));
            case "IN":
            {
                var value = Scalar(b.Left, scope);
                var table = Table(b.Right, scope);
                if (table.Columns.Count != 1) throw new DaxException("The IN operator expects a table with a single column on its right.");
                return table.Rows.Any(r => Values.Compare(r.Values[0], value) == 0 && (r.Values[0] is null) == (value is null));
            }
        }

        var left = Scalar(b.Left, scope);
        var right = Scalar(b.Right, scope);
        switch (b.Op)
        {
            case "=": return Values.Compare(left, right) == 0;
            case "==": return (left is null) == (right is null) && Values.Compare(left, right) == 0;
            case "<>": return Values.Compare(left, right) != 0;
            case "<": return Values.Compare(left, right) < 0;
            case ">": return Values.Compare(left, right) > 0;
            case "<=": return Values.Compare(left, right) <= 0;
            case ">=": return Values.Compare(left, right) >= 0;
            case "&": return Values.ToText(left) + Values.ToText(right);
        }

        // Arithmetic. Blank is 0 for + and -, unless both sides are blank; * and / with a blank are blank.
        if (left is DateTime || right is DateTime) return DateArithmetic(b.Op, left, right);
        switch (b.Op)
        {
            case "+":
            case "-":
            {
                if (left is null && right is null) return null;
                var l = left ?? 0L;
                var r = right ?? 0L;
                if (l is long a && r is long c) return b.Op == "+" ? a + c : a - c;
                return b.Op == "+" ? Values.ToDouble(l) + Values.ToDouble(r) : Values.ToDouble(l) - Values.ToDouble(r);
            }
            case "*":
                if (left is null || right is null) return null;
                if (left is long x && right is long y) return x * y;
                return Values.ToDouble(left) * Values.ToDouble(right);
            case "/":
                if (left is null) return null;
                return Values.ToDouble(left) / Values.ToDouble(right);
            case "^":
                if (left is null || right is null) return null;
                return Math.Pow(Values.ToDouble(left), Values.ToDouble(right));
        }
        throw new DaxException($"Operator {b.Op} is not supported.");
    }

    private static object? DateArithmetic(string op, object? left, object? right)
    {
        if (op == "-" && left is DateTime l && right is DateTime r) return (l - r).TotalDays;
        if (op is "+" or "-" && left is DateTime dl && right is not DateTime)
            return dl.AddDays(op == "+" ? Values.ToDouble(right) : -Values.ToDouble(right));
        if (op == "+" && right is DateTime dr && left is not DateTime) return dr.AddDays(Values.ToDouble(left));
        throw new DaxException($"The operator {op} cannot be applied to values of type {Values.TypeName(left)} and {Values.TypeName(right)}.");
    }

    private TableValue Construct(TableConstructor tc, Scope scope)
    {
        var width = tc.Rows.Count == 0 ? 1 : tc.Rows.Max(r => r.Count);
        if (tc.Rows.Any(r => r.Count != width)) throw new DaxException("Each row of a table constructor must have the same number of values.");
        var columns = width == 1
            ? [TableColumn.Named("Value")]
            : Enumerable.Range(1, width).Select(i => TableColumn.Named($"Value{i}")).ToList();
        var rows = tc.Rows.Select(r => new TableRow(r.Select(e => Scalar(e, scope)).ToArray())).ToList();
        return new TableValue(columns, rows);
    }

    private TableValue Order(TableValue table, IReadOnlyList<OrderKey> keys, Scope scope)
    {
        var withKeys = table.Rows
            .Select((row, i) => (row, i, keys: keys.Select(k => OrderValue(k.Expr, table, row, scope)).ToArray()))
            .ToList();
        withKeys.Sort((a, b) =>
        {
            for (var k = 0; k < keys.Count; k++)
            {
                var c = Values.OrderCompare(a.keys[k], b.keys[k]);
                if (c != 0) return keys[k].Descending ? -c : c;
            }
            return a.i.CompareTo(b.i);
        });
        return new TableValue(table.Columns, withKeys.Select(x => x.row).ToList());
    }

    /// <summary>An ORDER BY key: a result column by name, or an expression over the result row.</summary>
    private object? OrderValue(Expr expr, TableValue table, TableRow row, Scope scope)
    {
        var index = expr switch
        {
            ColumnRef c => table.IndexOf(FindTable(c.Table)?.Name ?? c.Table, c.Column),
            BracketRef b => table.IndexOf(null, b.Name),
            _ => -1,
        };
        return index >= 0 ? row.Values[index] : Scalar(expr, scope.PushRow(table, row));
    }
}
