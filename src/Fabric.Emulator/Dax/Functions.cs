using Fabric.Emulator.Model;

namespace Fabric.Emulator.Dax;

public sealed partial class DaxEngine
{
    /// <summary>Every function this emulator evaluates. Anything else is refused with this list.</summary>
    public static readonly IReadOnlyList<string> SupportedFunctions =
    [
        "ABS", "ADDCOLUMNS", "ALL", "ALLEXCEPT", "ALLNOBLANKROW", "AND", "AVERAGE", "AVERAGEX", "BLANK", "CALCULATE",
        "CALCULATETABLE", "COALESCE", "CONCATENATE", "COUNT", "COUNTA", "COUNTROWS", "COUNTX", "CROSSJOIN", "DATE", "DAY",
        "DISTINCT", "DISTINCTCOUNT", "DIVIDE", "FALSE", "FILTER", "HASONEVALUE", "IF", "INT", "ISBLANK", "KEEPFILTERS",
        "LEN", "LOWER", "MAX", "MAXX", "MIN", "MINX", "MONTH", "NOT", "OR", "RELATED", "REMOVEFILTERS", "ROUND", "ROW",
        "SELECTCOLUMNS", "SELECTEDVALUE", "SUM", "SUMMARIZECOLUMNS", "SUMX", "SWITCH", "TOPN", "TRUE", "UPPER", "VALUES", "YEAR",
    ];

    private static readonly HashSet<string> TableFunctions =
    [
        "ADDCOLUMNS", "ALL", "ALLNOBLANKROW", "CALCULATETABLE", "CROSSJOIN", "DISTINCT", "FILTER", "ROW",
        "SELECTCOLUMNS", "SUMMARIZECOLUMNS", "TOPN", "VALUES",
    ];

    private DaxException Unsupported(Call call) => new(
        $"The function '{call.Name}' is not supported by this emulator. Supported functions: {string.Join(", ", SupportedFunctions)}.");

    private static void Arity(Call call, int min, int max = -1)
    {
        if (max < 0) max = min;
        if (call.Args.Count < min || call.Args.Count > max)
            throw new DaxException(min == max
                ? $"Function '{call.Name}' expects {min} argument{(min == 1 ? "" : "s")} but was given {call.Args.Count}."
                : $"Function '{call.Name}' expects between {min} and {(max == int.MaxValue ? "any number of" : max.ToString())} arguments but was given {call.Args.Count}.");
    }

    private ColumnRef ColumnArg(Call call, int index) =>
        call.Args[index] as ColumnRef ?? throw new DaxException($"The {Ordinal(index)} argument of '{call.Name}' must be a column reference such as Table[Column].");

    private static string Ordinal(int i) => i switch { 0 => "first", 1 => "second", 2 => "third", _ => $"{i + 1}th" };

    private object? EvalCall(Call call, Scope scope)
    {
        Tick();
        switch (call.Name)
        {
            // --- constants and logic -----------------------------------------------------
            case "BLANK": Arity(call, 0); return null;
            case "TRUE": Arity(call, 0); return true;
            case "FALSE": Arity(call, 0); return false;
            case "NOT": Arity(call, 1); return !Values.ToBool(Scalar(call.Args[0], scope));
            case "AND": Arity(call, 2); return Values.ToBool(Scalar(call.Args[0], scope)) && Values.ToBool(Scalar(call.Args[1], scope));
            case "OR": Arity(call, 2); return Values.ToBool(Scalar(call.Args[0], scope)) || Values.ToBool(Scalar(call.Args[1], scope));
            case "ISBLANK": Arity(call, 1); return Scalar(call.Args[0], scope) is null;
            case "IF":
                Arity(call, 2, 3);
                return Values.ToBool(Scalar(call.Args[0], scope))
                    ? Scalar(call.Args[1], scope)
                    : call.Args.Count > 2 ? Scalar(call.Args[2], scope) : null;
            case "SWITCH":
            {
                Arity(call, 3, int.MaxValue);
                var value = Scalar(call.Args[0], scope);
                var i = 1;
                for (; i + 1 < call.Args.Count; i += 2)
                {
                    var candidate = Scalar(call.Args[i], scope);
                    if (Values.Compare(value, candidate) == 0 && (value is null) == (candidate is null))
                        return Scalar(call.Args[i + 1], scope);
                }
                return i < call.Args.Count ? Scalar(call.Args[i], scope) : null;
            }
            case "COALESCE":
                Arity(call, 2, int.MaxValue);
                foreach (var a in call.Args) if (Scalar(a, scope) is { } v) return v;
                return null;

            // --- maths, text, dates ------------------------------------------------------
            case "DIVIDE":
            {
                Arity(call, 2, 3);
                var numerator = Scalar(call.Args[0], scope);
                var denominator = Scalar(call.Args[1], scope);
                if (denominator is null || Values.ToDouble(denominator) == 0)
                    return call.Args.Count > 2 ? Scalar(call.Args[2], scope) : null;
                return numerator is null ? null : Values.ToDouble(numerator) / Values.ToDouble(denominator);
            }
            case "ABS": { Arity(call, 1); var v = Scalar(call.Args[0], scope); return v switch { null => null, long l => Math.Abs(l), _ => Math.Abs(Values.ToDouble(v)) }; }
            case "INT": { Arity(call, 1); var v = Scalar(call.Args[0], scope); return v is null ? null : (long)Math.Floor(Values.ToDouble(v)); }
            case "ROUND":
            {
                Arity(call, 1, 2);
                var v = Scalar(call.Args[0], scope);
                if (v is null) return null;
                var digits = call.Args.Count > 1 ? (int)Values.ToDouble(Scalar(call.Args[1], scope)) : 0;
                if (digits >= 0) return Math.Round(Values.ToDouble(v), digits, MidpointRounding.AwayFromZero);
                var factor = Math.Pow(10, -digits);
                return Math.Round(Values.ToDouble(v) / factor, MidpointRounding.AwayFromZero) * factor;
            }
            case "CONCATENATE": Arity(call, 2); return Values.ToText(Scalar(call.Args[0], scope)) + Values.ToText(Scalar(call.Args[1], scope));
            case "UPPER": Arity(call, 1); return Values.ToText(Scalar(call.Args[0], scope)).ToUpperInvariant();
            case "LOWER": Arity(call, 1); return Values.ToText(Scalar(call.Args[0], scope)).ToLowerInvariant();
            case "LEN": Arity(call, 1); return (long)Values.ToText(Scalar(call.Args[0], scope)).Length;
            case "DATE":
                Arity(call, 3);
                return new DateTime((int)Values.ToDouble(Scalar(call.Args[0], scope)), 1, 1)
                    .AddMonths((int)Values.ToDouble(Scalar(call.Args[1], scope)) - 1)
                    .AddDays((int)Values.ToDouble(Scalar(call.Args[2], scope)) - 1);
            case "YEAR": case "MONTH": case "DAY":
            {
                Arity(call, 1);
                var v = Scalar(call.Args[0], scope);
                if (v is null) return null;
                var d = v is DateTime dt ? dt : DateTime.FromOADate(Values.ToDouble(v));
                return (long)(call.Name == "YEAR" ? d.Year : call.Name == "MONTH" ? d.Month : d.Day);
            }

            // --- aggregations over a column ---------------------------------------------
            case "SUM": case "AVERAGE": case "COUNT": case "COUNTA": case "DISTINCTCOUNT":
                Arity(call, 1);
                return Aggregate(call.Name, ColumnValues(ColumnArg(call, 0), scope));
            case "MIN": case "MAX":
                if (call.Args.Count == 2)
                {
                    var a = Scalar(call.Args[0], scope);
                    var b = Scalar(call.Args[1], scope);
                    if (a is null) return b;
                    if (b is null) return a;
                    var cmp = Values.Compare(a, b);
                    return call.Name == "MIN" ? (cmp <= 0 ? a : b) : (cmp >= 0 ? a : b);
                }
                Arity(call, 1);
                return Aggregate(call.Name, ColumnValues(ColumnArg(call, 0), scope));
            case "COUNTROWS":
            {
                Arity(call, 1);
                var n = Table(call.Args[0], scope).Rows.Count;
                return n == 0 ? null : (long)n;
            }

            // --- iterators -------------------------------------------------------------
            case "SUMX": case "AVERAGEX": case "MINX": case "MAXX": case "COUNTX":
            {
                Arity(call, 2);
                var table = Table(call.Args[0], scope);
                var values = table.Rows.Select(r => Scalar(call.Args[1], scope.PushRow(table, r))).ToList();
                return Aggregate(call.Name[..^1] switch { "COUNT" => "COUNT", var x => x }, values);
            }

            // --- filter context ----------------------------------------------------------
            case "CALCULATE":
            {
                Arity(call, 1, int.MaxValue);
                var filters = ApplyFilters(call, 1, scope);
                return Scalar(call.Args[0], new Scope { Filters = filters, Vars = scope.Vars });
            }
            case "CALCULATETABLE":
            {
                Arity(call, 1, int.MaxValue);
                var filters = ApplyFilters(call, 1, scope);
                return Table(call.Args[0], new Scope { Filters = filters, Vars = scope.Vars });
            }
            case "SELECTEDVALUE":
            {
                Arity(call, 1, 2);
                var distinct = DistinctValues(ColumnArg(call, 0), scope.Filters);
                return distinct.Count == 1 ? distinct[0] : call.Args.Count > 1 ? Scalar(call.Args[1], scope) : null;
            }
            case "HASONEVALUE":
                Arity(call, 1);
                return DistinctValues(ColumnArg(call, 0), scope.Filters).Count == 1;
            case "RELATED":
                Arity(call, 1);
                return Related(ColumnArg(call, 0), scope);

            // --- table functions ---------------------------------------------------------
            case "FILTER":
            {
                Arity(call, 2);
                var table = Table(call.Args[0], scope);
                var rows = table.Rows.Where(r => Values.ToBool(Scalar(call.Args[1], scope.PushRow(table, r)))).ToList();
                return new TableValue(table.Columns, rows);
            }
            case "ALL": case "ALLNOBLANKROW":
                return AllTable(call, scope);
            case "VALUES": case "DISTINCT":
            {
                Arity(call, 1);
                if (call.Args[0] is ColumnRef c)
                {
                    var (t, i) = ResolveColumn(c);
                    var values = DistinctValues(c, scope.Filters);
                    return new TableValue([TableColumn.Model(t.Name, t.Columns[i].Name)], values.Select(v => new TableRow([v])).ToList());
                }
                return call.Args[0] is NameRef n && FindTable(n.Name) is { } table
                    ? BaseTable(table, Visible(table, scope.Filters))
                    : Distinct(Table(call.Args[0], scope));
            }
            case "ROW":
            {
                if (call.Args.Count == 0 || call.Args.Count % 2 != 0) throw new DaxException("ROW expects pairs of a name and an expression.");
                var columns = new List<TableColumn>();
                var values = new List<object?>();
                for (var i = 0; i < call.Args.Count; i += 2)
                {
                    columns.Add(TableColumn.Named(NameArg(call, i)));
                    values.Add(Scalar(call.Args[i + 1], scope));
                }
                return new TableValue(columns, [new TableRow([.. values])]);
            }
            case "ADDCOLUMNS":
            {
                if (call.Args.Count < 3 || call.Args.Count % 2 != 1) throw new DaxException("ADDCOLUMNS expects a table followed by pairs of a name and an expression.");
                var table = Table(call.Args[0], scope);
                var columns = new List<TableColumn>(table.Columns);
                for (var i = 1; i < call.Args.Count; i += 2) columns.Add(TableColumn.Named(NameArg(call, i)));
                var rows = table.Rows.Select(r =>
                {
                    var inner = scope.PushRow(table, r);
                    var values = new List<object?>(r.Values);
                    for (var i = 1; i < call.Args.Count; i += 2) values.Add(Scalar(call.Args[i + 1], inner));
                    return new TableRow([.. values], r.BaseTable, r.BaseRow);
                }).ToList();
                return new TableValue(columns, rows);
            }
            case "SELECTCOLUMNS":
            {
                if (call.Args.Count < 2) throw new DaxException("SELECTCOLUMNS expects a table followed by columns.");
                var table = Table(call.Args[0], scope);
                var specs = new List<(TableColumn Column, Expr Expr)>();
                for (var i = 1; i < call.Args.Count; i++)
                {
                    if (call.Args[i] is Literal { Value: string name } && i + 1 < call.Args.Count)
                    {
                        var e = call.Args[++i];
                        specs.Add((e is ColumnRef cr && FindTable(cr.Table) is { } t && t.FindColumn(cr.Column) is { } col
                            ? new TableColumn(name, t.Name, col.Name) : TableColumn.Named(name), e));
                    }
                    else if (call.Args[i] is ColumnRef cr && ResolveColumn(cr) is var (t, idx))
                        specs.Add((TableColumn.Model(t.Name, t.Columns[idx].Name), cr));
                    else throw new DaxException("SELECTCOLUMNS expects a column, or a name followed by an expression.");
                }
                var rows = table.Rows.Select(r =>
                {
                    var inner = scope.PushRow(table, r);
                    return new TableRow(specs.Select(s => Scalar(s.Expr, inner)).ToArray());
                }).ToList();
                return new TableValue(specs.Select(s => s.Column).ToList(), rows);
            }
            case "TOPN": return TopN(call, scope);
            case "SUMMARIZECOLUMNS": return SummarizeColumns(call, scope);
            case "CROSSJOIN":
            {
                Arity(call, 2, int.MaxValue);
                var result = Table(call.Args[0], scope);
                foreach (var arg in call.Args.Skip(1))
                {
                    var next = Table(arg, scope);
                    var rows = new List<TableRow>();
                    foreach (var a in result.Rows)
                        foreach (var b in next.Rows)
                            rows.Add(new TableRow([.. a.Values, .. b.Values]));
                    result = new TableValue([.. result.Columns, .. next.Columns], rows);
                }
                return result;
            }
            case "KEEPFILTERS": case "REMOVEFILTERS": case "ALLEXCEPT":
                throw new DaxException($"'{call.Name}' can only be used as a filter argument of CALCULATE or CALCULATETABLE.");
            default:
                throw Unsupported(call);
        }
    }

    private static string NameArg(Call call, int index) =>
        call.Args[index] is Literal { Value: string s } ? s
            : throw new DaxException($"The {Ordinal(index)} argument of '{call.Name}' must be a column name in double quotes.");

    private List<object?> ColumnValues(ColumnRef c, Scope scope)
    {
        var (table, index) = ResolveColumn(c);
        var rows = RowsOf(table);
        return Visible(table, scope.Filters).Select(i => rows[i][index]).ToList();
    }

    private List<object?> DistinctValues(ColumnRef c, FilterContext fc)
    {
        var (table, index) = ResolveColumn(c);
        var rows = RowsOf(table);
        var seen = new HashSet<object?>(Values.Comparer);
        var list = new List<object?>();
        foreach (var i in Visible(table, fc))
            if (seen.Add(rows[i][index])) list.Add(rows[i][index]);
        return list;
    }

    private static object? Aggregate(string name, List<object?> values)
    {
        switch (name)
        {
            case "COUNT":
            case "COUNTA":
            {
                var n = values.Count(v => v is not null);
                return n == 0 ? null : (long)n;
            }
            case "DISTINCTCOUNT":
                return values.Count == 0 ? null : (long)values.Distinct(Values.Comparer).Count();
        }
        var present = values.Where(v => v is not null).ToList();
        if (present.Count == 0) return null;
        switch (name)
        {
            case "SUM":
                if (present.All(v => v is long)) return present.Sum(v => (long)v!);
                return present.Sum(Values.ToDouble);
            case "AVERAGE":
                return present.Average(Values.ToDouble);
            case "MIN":
                return present.Aggregate((a, b) => Values.Compare(a, b) <= 0 ? a : b);
            case "MAX":
                return present.Aggregate((a, b) => Values.Compare(a, b) >= 0 ? a : b);
        }
        throw new DaxException($"Unknown aggregation {name}.");
    }

    private TableValue Distinct(TableValue table)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<TableRow>();
        foreach (var r in table.Rows)
        {
            var key = string.Join("\u0001", r.Values.Select(v => v is null ? "\u0002" : Values.ToText(v).ToUpperInvariant()));
            if (seen.Add(key)) rows.Add(new TableRow(r.Values));
        }
        return new TableValue(table.Columns, rows);
    }

    private object? Related(ColumnRef c, Scope scope)
    {
        var (target, index) = ResolveColumn(c);
        for (var i = scope.RowContexts.Count - 1; i >= 0; i--)
        {
            var row = scope.RowContexts[i].Row;
            if (row.BaseTable is null || FindTable(row.BaseTable) is not { } start) continue;
            if (start.Name == target.Name) return RowsOf(start)[row.BaseRow][index];
            // Breadth-first along many-to-one relationships, carrying the row reached on each table.
            var queue = new Queue<(TableDefinition Table, int Row)>();
            queue.Enqueue((start, row.BaseRow));
            var seen = new HashSet<string>(StringComparer.Ordinal) { start.Name };
            while (queue.Count > 0)
            {
                var (t, r) = queue.Dequeue();
                foreach (var rel in Outgoing(t))
                {
                    if (FindTable(rel.ToTable) is not { } to || !seen.Add(to.Name)) continue;
                    var fk = RowsOf(t)[r][t.ColumnIndex(rel.FromColumn)];
                    if (rel.IsManyToMany)
                        throw new DaxException($"RELATED cannot follow the many-to-many relationship {rel.Describe}.");
                    if (fk is null || !KeyIndex(to, to.ColumnIndex(rel.ToColumn)).TryGetValue(fk, out var toRow))
                    {
                        if (to.Name == target.Name) return null;
                        continue;
                    }
                    if (to.Name == target.Name) return RowsOf(to)[toRow][index];
                    queue.Enqueue((to, toRow));
                }
            }
        }
        throw new DaxException($"The column '{target.Name}[{target.Columns[index].Name}]' either doesn't exist or doesn't have a relationship to any table available in the current context.");
    }

    private TableValue AllTable(Call call, Scope scope)
    {
        Arity(call, 1, int.MaxValue);
        if (call.Args.Count == 1 && call.Args[0] is NameRef n && FindTable(n.Name) is { } t)
            return BaseTable(t, Enumerable.Range(0, RowsOf(t).Count));
        var columns = call.Args.Select((_, i) => ColumnArg(call, i)).Select(ResolveColumn).ToList();
        if (columns.Select(c => c.Table.Name).Distinct().Count() > 1)
            throw new DaxException($"All column arguments of '{call.Name}' must be from the same table.");
        var table = columns[0].Table;
        var rows = RowsOf(table);
        var result = new TableValue(columns.Select(c => TableColumn.Model(table.Name, table.Columns[c.Index].Name)).ToList(),
            rows.Select(r => new TableRow(columns.Select(c => r[c.Index]).ToArray())).ToList());
        return Distinct(result);
    }

    // ------------------------------------------------------------------
    // CALCULATE's filter arguments
    // ------------------------------------------------------------------

    /// <summary>
    /// The filter context CALCULATE evaluates in: the arguments are evaluated in the caller's context, then
    /// the current rows become filters (context transition), then ALL/REMOVEFILTERS remove filters, then the
    /// arguments replace (or, under KEEPFILTERS, intersect) the filters on their columns.
    /// </summary>
    private FilterContext ApplyFilters(Call call, int first, Scope scope)
    {
        var removals = new List<Action<FilterContext>>();
        var filters = new List<Action<FilterContext>>();
        for (var i = first; i < call.Args.Count; i++)
        {
            var arg = call.Args[i];
            var keep = false;
            if (arg is Call { Name: "KEEPFILTERS" } kf)
            {
                Arity(kf, 1);
                arg = kf.Args[0];
                keep = true;
            }
            if (arg is Call { Name: "ALL" or "REMOVEFILTERS" or "ALLNOBLANKROW" or "ALLEXCEPT" } modifier)
            {
                removals.Add(RemovalFor(modifier));
                continue;
            }
            if (arg is Call { Name: "USERELATIONSHIP" or "CROSSFILTER" or "TREATAS" or "ALLSELECTED" } other)
                throw Unsupported(other);
            filters.Add(IsTableExpression(arg, scope) ? TableFilter(Table(arg, scope), keep) : PredicateFilter(arg, keep, scope));
        }

        var fc = Transition(scope).Clone();
        foreach (var r in removals) r(fc);
        foreach (var f in filters) f(fc);
        fc.Cache.Clear();
        return fc;
    }

    private bool IsTableExpression(Expr e, Scope scope) => e switch
    {
        Call c => TableFunctions.Contains(c.Name),
        NameRef n => scope.Vars.TryGetValue(n.Name, out var v) ? v is TableValue : FindTable(n.Name) is not null,
        TableConstructor => true,
        _ => false,
    };

    private Action<FilterContext> RemovalFor(Call modifier)
    {
        if (modifier.Args.Count == 0)
        {
            if (modifier.Name == "ALLEXCEPT") throw new DaxException("ALLEXCEPT expects a table and at least one column.");
            return fc => { fc.Columns.Clear(); fc.Rows.Clear(); };
        }
        if (modifier.Name == "ALLEXCEPT")
        {
            var table = modifier.Args[0] is NameRef n && FindTable(n.Name) is { } t ? t
                : throw new DaxException("The first argument of ALLEXCEPT must be a table.");
            var keep = modifier.Args.Skip(1).Select(a => a as ColumnRef ?? throw new DaxException("ALLEXCEPT keeps columns given as Table[Column]."))
                .Select(ResolveColumn).Select(c => (c.Table.Name, c.Table.Columns[c.Index].Name)).ToHashSet();
            var expanded = Expanded(table).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            return fc =>
            {
                foreach (var key in fc.Columns.Keys.Where(k => expanded.Contains(k.Table) && !keep.Contains(k)).ToList()) fc.Columns.Remove(key);
                fc.Rows.Remove(table.Name);
            };
        }
        if (modifier.Args.Count == 1 && modifier.Args[0] is NameRef name && FindTable(name.Name) is { } whole)
        {
            // ALL(Sales) clears the expanded table: Sales and every table it reaches on the one side.
            var expanded = Expanded(whole).Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
            return fc =>
            {
                foreach (var key in fc.Columns.Keys.Where(k => expanded.Contains(k.Table)).ToList()) fc.Columns.Remove(key);
                foreach (var t in expanded) fc.Rows.Remove(t);
            };
        }
        var columns = modifier.Args.Select((_, i) => ColumnArg(modifier, i)).Select(ResolveColumn)
            .Select(c => (c.Table.Name, c.Table.Columns[c.Index].Name)).ToList();
        return fc => { foreach (var key in columns) fc.Columns.Remove(key); };
    }

    private Action<FilterContext> TableFilter(TableValue table, bool keep)
    {
        // Rows of one model table: a row filter on it, replacing the filters on its own columns.
        if (table.Rows.Count > 0 && table.Rows.All(r => r.BaseTable is not null) &&
            table.Rows.Select(r => r.BaseTable).Distinct().Count() == 1 &&
            table.Columns.Count(c => c.Table == table.Rows[0].BaseTable) == FindTable(table.Rows[0].BaseTable!)!.Columns.Count)
        {
            var name = table.Rows[0].BaseTable!;
            var rows = table.Rows.Select(r => r.BaseRow).ToHashSet();
            return fc =>
            {
                if (!keep)
                    foreach (var key in fc.Columns.Keys.Where(k => k.Table == name).ToList()) fc.Columns.Remove(key);
                fc.Rows[name] = keep && fc.Rows.TryGetValue(name, out var existing) ? existing.Intersect(rows).ToHashSet() : rows;
            };
        }
        // Otherwise each column that carries a model column's lineage filters that column.
        var lineage = table.Columns
            .Select((c, i) => (c, i))
            .Where(x => x.c.Table is not null && x.c.ModelColumn is not null)
            .Select(x => ((x.c.Table!, x.c.ModelColumn!), new HashSet<object?>(table.Rows.Select(r => r.Values[x.i]), Values.Comparer)))
            .ToList();
        if (table.Rows.Count == 0 && lineage.Count == 0)
        {
            // An empty table that names no column filters nothing visible; refuse rather than guess.
            throw new DaxException("A table used as a filter must carry columns of the model.");
        }
        return fc =>
        {
            foreach (var (key, values) in lineage)
                fc.Columns[key] = keep && fc.Columns.TryGetValue(key, out var existing)
                    ? existing.Where(values.Contains).ToHashSet(Values.Comparer)
                    : values;
        };
    }

    /// <summary>A boolean filter: <c>Customer[Country] = "DK"</c> is <c>FILTER(ALL(Customer[Country]), …)</c>.</summary>
    private Action<FilterContext> PredicateFilter(Expr predicate, bool keep, Scope scope)
    {
        var refs = new List<ColumnRef>();
        Collect(predicate, refs);
        var columns = refs.Select(ResolveColumn).Select(c => (c.Table, c.Index)).Distinct().ToList();
        if (columns.Count == 0)
            throw new DaxException("A True/False expression used as a filter must refer to a column, such as Customer[Country] = \"DK\".");
        if (columns.Select(c => c.Table.Name).Distinct().Count() > 1)
            throw new DaxException("A True/False filter expression in CALCULATE may refer to columns of one table only. Use FILTER over a table for anything wider.");

        var table = columns[0].Table;
        var rows = RowsOf(table);
        var lineage = columns.Select(c => TableColumn.Model(table.Name, table.Columns[c.Index].Name)).ToList();
        var tuples = Distinct(new TableValue(lineage, rows.Select(r => new TableRow(columns.Select(c => r[c.Index]).ToArray())).ToList()));
        var allowed = tuples.Rows.Where(r => Values.ToBool(Scalar(predicate, scope.PushRow(tuples, r)))).ToList();

        if (columns.Count == 1)
        {
            var key = (table.Name, table.Columns[columns[0].Index].Name);
            var values = allowed.Select(r => r.Values[0]).ToHashSet(Values.Comparer);
            return fc => fc.Columns[key] = keep && fc.Columns.TryGetValue(key, out var existing)
                ? existing.Where(values.Contains).ToHashSet(Values.Comparer)
                : values;
        }

        var allowedKeys = allowed.Select(r => string.Join("\u0001", r.Values.Select(v => v is null ? "\u0002" : Values.ToText(v).ToUpperInvariant()))).ToHashSet();
        var matching = Enumerable.Range(0, rows.Count)
            .Where(i => allowedKeys.Contains(string.Join("\u0001", columns.Select(c => rows[i][c.Index] is { } v ? Values.ToText(v).ToUpperInvariant() : "\u0002"))))
            .ToHashSet();
        return fc =>
        {
            if (!keep)
                foreach (var c in columns) fc.Columns.Remove((table.Name, table.Columns[c.Index].Name));
            fc.Rows[table.Name] = fc.Rows.TryGetValue(table.Name, out var existing) ? existing.Intersect(matching).ToHashSet() : matching;
        };
    }

    private void Collect(Expr e, List<ColumnRef> refs)
    {
        switch (e)
        {
            case ColumnRef c: refs.Add(c); break;
            case BracketRef b when _measures.ContainsKey(b.Name):
                throw new DaxException("A function 'CALCULATE' has been used in a True/False expression that is used as a table filter expression. This is not allowed.");
            case Binary b: Collect(b.Left, refs); Collect(b.Right, refs); break;
            case Unary u: Collect(u.Operand, refs); break;
            case Call c:
                if (c.Name is "CALCULATE" or "CALCULATETABLE")
                    throw new DaxException("A function 'CALCULATE' has been used in a True/False expression that is used as a table filter expression. This is not allowed.");
                foreach (var a in c.Args) Collect(a, refs);
                break;
            case TableConstructor tc: foreach (var row in tc.Rows) foreach (var x in row) Collect(x, refs); break;
        }
    }

    // ------------------------------------------------------------------
    // TOPN and SUMMARIZECOLUMNS
    // ------------------------------------------------------------------

    private TableValue TopN(Call call, Scope scope)
    {
        Arity(call, 2, int.MaxValue);
        var n = (long)Math.Floor(Values.ToDouble(Scalar(call.Args[0], scope)));
        var table = Table(call.Args[1], scope);
        if (n <= 0) return new TableValue(table.Columns, []);
        var keys = new List<(Expr Expr, bool Descending)>();
        for (var i = 2; i < call.Args.Count; i++)
        {
            var desc = true; // TOPN sorts descending unless told otherwise
            if (i + 1 < call.Args.Count && OrderFlag(call.Args[i + 1]) is { } flag) { desc = flag; keys.Add((call.Args[i], desc)); i++; }
            else keys.Add((call.Args[i], desc));
        }
        if (keys.Count == 0) return new TableValue(table.Columns, table.Rows.Take((int)Math.Min(n, int.MaxValue)).ToList());

        var ranked = table.Rows.Select((row, i) => (row, i, key: keys.Select(k => Scalar(k.Expr, scope.PushRow(table, row))).ToArray())).ToList();
        int Compare((TableRow row, int i, object?[] key) a, (TableRow row, int i, object?[] key) b)
        {
            for (var k = 0; k < keys.Count; k++)
            {
                var c = Values.OrderCompare(a.key[k], b.key[k]);
                if (c != 0) return keys[k].Descending ? -c : c;
            }
            return 0;
        }
        ranked.Sort((a, b) => Compare(a, b) is var c && c != 0 ? c : a.i.CompareTo(b.i));
        // Ties at the boundary are all returned, as in DAX.
        var take = (int)Math.Min(n, ranked.Count);
        while (take < ranked.Count && Compare(ranked[take - 1], ranked[take]) == 0) take++;
        return new TableValue(table.Columns, ranked.Take(take).Select(x => x.row).ToList());
    }

    private static bool? OrderFlag(Expr e) => e switch
    {
        NameRef n when n.Name.Equals("DESC", StringComparison.OrdinalIgnoreCase) => true,
        NameRef n when n.Name.Equals("ASC", StringComparison.OrdinalIgnoreCase) => false,
        Literal { Value: long l } => l == 0,
        Literal { Value: bool b } => !b,
        _ => null,
    };

    private const long MaxSummarizeCombinations = 2_000_000;

    /// <summary>
    /// SUMMARIZECOLUMNS(groupBy…, filterTable…, "Name", expression…): the existing combinations of the
    /// group-by columns within each table, crossed across tables, each evaluated in a filter context of its
    /// own values; rows where every expression is blank are dropped.
    /// </summary>
    private TableValue SummarizeColumns(Call call, Scope scope)
    {
        var groupBy = new List<(TableDefinition Table, int Index)>();
        var filterArgs = new List<Expr>();
        var named = new List<(string Name, Expr Expr)>();
        var i = 0;
        for (; i < call.Args.Count && call.Args[i] is ColumnRef c; i++)
        {
            var resolved = ResolveColumn(c);
            if (!groupBy.Contains(resolved)) groupBy.Add(resolved);
        }
        for (; i < call.Args.Count && call.Args[i] is not Literal { Value: string }; i++)
        {
            var arg = call.Args[i];
            if (arg is Call { Name: "ROLLUPADDISSUBTOTAL" or "ROLLUPGROUP" or "IGNORE" or "NONVISUAL" or "TREATAS" } unsupported)
                throw Unsupported(unsupported);
            if (arg is ColumnRef) throw new DaxException("In SUMMARIZECOLUMNS, group-by columns come before filter tables.");
            filterArgs.Add(arg);
        }
        for (; i < call.Args.Count; i += 2)
        {
            if (i + 1 >= call.Args.Count) throw new DaxException("SUMMARIZECOLUMNS expects pairs of a name and an expression after the group-by columns.");
            named.Add((NameArg(call, i), call.Args[i + 1]));
        }
        if (groupBy.Count == 0 && named.Count == 0) throw new DaxException("SUMMARIZECOLUMNS needs at least one group-by column or expression.");

        // Filter tables apply like CALCULATE's table arguments, in the caller's context.
        var fc = scope.Filters;
        if (filterArgs.Count > 0)
            fc = ApplyFilters(new Call("SUMMARIZECOLUMNS", [new Literal(null), .. filterArgs], call.Position), 1, scope.With(rows: []));

        // Combinations that exist within each table, then crossed.
        var perTable = groupBy.GroupBy(g => g.Table.Name).Select(g =>
        {
            var table = g.First().Table;
            var rows = RowsOf(table);
            var indices = g.Select(x => x.Index).ToList();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var tuples = new List<object?[]>();
            foreach (var r in Visible(table, fc))
            {
                var tuple = indices.Select(ix => rows[r][ix]).ToArray();
                if (seen.Add(string.Join("\u0001", tuple.Select(v => v is null ? "\u0002" : Values.ToText(v).ToUpperInvariant())))) tuples.Add(tuple);
            }
            return (table, indices, tuples);
        }).ToList();

        var combinations = perTable.Aggregate(1L, (acc, t) => acc * Math.Max(1, t.tuples.Count));
        if (combinations > MaxSummarizeCombinations)
            throw new DaxException($"SUMMARIZECOLUMNS would evaluate {combinations:N0} combinations, more than this emulator's limit of {MaxSummarizeCombinations:N0}. Group by fewer columns.");

        var columns = perTable.SelectMany(t => t.indices.Select(ix => TableColumn.Model(t.table.Name, t.table.Columns[ix].Name)))
            .Concat(named.Select(n => TableColumn.Named(n.Name))).ToList();
        var result = new List<TableRow>();
        var current = new object?[perTable.Sum(t => t.indices.Count)];

        void Recurse(int level, int offset, FilterContext context)
        {
            if (level == perTable.Count)
            {
                var values = new object?[named.Count];
                var any = named.Count == 0;
                for (var n = 0; n < named.Count; n++)
                {
                    values[n] = Scalar(named[n].Expr, new Scope { Filters = context, Vars = scope.Vars });
                    if (values[n] is not null) any = true;
                }
                if (any) result.Add(new TableRow([.. current, .. values]));
                return;
            }
            var (table, indices, tuples) = perTable[level];
            foreach (var tuple in tuples)
            {
                Tick();
                var next = context.Clone();
                for (var k = 0; k < indices.Count; k++)
                {
                    next.Columns[(table.Name, table.Columns[indices[k]].Name)] = new HashSet<object?>([tuple[k]], Values.Comparer);
                    current[offset + k] = tuple[k];
                }
                Recurse(level + 1, offset + indices.Count, next);
            }
        }

        Recurse(0, 0, fc);
        return new TableValue(columns, result);
    }
}
