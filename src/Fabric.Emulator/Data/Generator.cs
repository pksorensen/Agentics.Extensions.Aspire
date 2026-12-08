using System.Globalization;
using System.Text.RegularExpressions;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Data;

/// <summary>
/// Fills a model with believable, fictional rows. Deterministic: the same model, row count and seed give
/// the same data. Dimensions (the one side of relationships) are filled first, facts pick their keys from
/// them, and a date table gets one row per day. Values follow the column names: countries are DK, ES and
/// MX, cost stays below amount, amount is quantity × unit price when both exist.
/// </summary>
public static partial class Generator
{
    public static readonly DateTime DefaultStart = new(2024, 1, 1);
    public static readonly DateTime DefaultEnd = new(2025, 12, 31);

    private static readonly (string Code, string Name, string Currency, string[] Cities, string CompanySuffix, string Legal)[] Countries =
    [
        ("DK", "Denmark", "DKK", ["Aarhus", "Odense", "Aalborg", "Vejle", "Esbjerg", "Roskilde"], "Danmark", "A/S"),
        ("ES", "Spain", "EUR", ["Valencia", "Sevilla", "Bilbao", "Zaragoza", "Málaga", "Murcia"], "Ibérica", "S.L."),
        ("MX", "Mexico", "MXN", ["Monterrey", "Guadalajara", "Puebla", "Querétaro", "León", "Mérida"], "México", "S.A. de C.V."),
    ];

    private static readonly string[] CustomerStems =
    [
        "Nordvind", "Solbakke", "Havtorn", "Lyngdal", "Egeskov", "Fjordlys", "Bakkely", "Stenhøj", "Mosevang", "Klitgaard",
        "Costa Verde", "Río Claro", "Sierra Alta", "Puerto Sol", "Valle Norte", "Monte Azul", "Campo Real", "Mar Abierto",
        "Cerro Dorado", "Laguna Verde", "Piedra Blanca", "Agua Fría", "Los Pinos", "San Telmo",
    ];

    private static readonly string[] CustomerKinds = ["Foods", "Retail", "Logistics", "Energy", "Water", "Construction", "Marine", "Agro"];

    private static readonly string[] ProductAdjectives = ["Compact", "Heavy-duty", "Hygienic", "Modular", "High-capacity", "Energy-saving", "Twin", "Continuous"];
    private static readonly string[] ProductNouns = ["Pump", "Valve", "Mixer", "Filter", "Sensor", "Controller", "Conveyor", "Tank", "Compressor", "Heat exchanger"];
    private static readonly string[] ProductCategories = ["Equipment", "Spare parts", "Service", "Upgrades"];
    private static readonly string[] FirstNames = ["Mette", "Lars", "Sofie", "Jonas", "Lucía", "Pablo", "Carmen", "Diego", "Valeria", "Mateo", "Ida", "Emil"];
    private static readonly string[] LastNames = ["Holm", "Krogh", "Vestergaard", "Lind", "García", "Navarro", "Ortega", "Ramírez", "Torres", "Mejía"];
    private static readonly string[] Segments = ["Enterprise", "Mid-market", "Small business"];
    private static readonly string[] Channels = ["Direct", "Partner", "Online"];

    public sealed record Options(int FactRows = 5000, int Seed = 42, DateTime? Start = null, DateTime? End = null);

    /// <summary>
    /// Generates rows for every table not in <paramref name="existing"/>. Existing tables (CSV or pushed
    /// rows) are used as they are, and facts take their keys from them.
    /// </summary>
    public static Dictionary<string, List<object?[]>> Generate(ModelDefinition model, Options options, IReadOnlyDictionary<string, List<object?[]>>? existing = null)
    {
        var result = new Dictionary<string, List<object?[]>>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null) foreach (var (k, v) in existing) result[k] = v;

        var start = options.Start ?? DefaultStart;
        var end = options.End ?? DefaultEnd;
        var oneSides = model.Relationships.Select(r => r.ToTable).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Order: a table after every table it points to.
        var order = new List<TableDefinition>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(TableDefinition t)
        {
            if (order.Contains(t) || !visiting.Add(t.Name)) return;
            foreach (var r in model.Relationships.Where(r => r.FromTable.Equals(t.Name, StringComparison.OrdinalIgnoreCase)))
                if (model.FindTable(r.ToTable) is { } to) Visit(to);
            order.Add(t);
        }
        foreach (var t in model.Tables) Visit(t);

        foreach (var table in order)
        {
            if (result.ContainsKey(table.Name)) continue;
            if (table.IsCalculated) { result[table.Name] = []; continue; }
            var random = new Random(options.Seed ^ (int)Fnv(table.Name));
            var isDate = IsDateTable(table);
            var outgoing = model.Relationships.Where(r => r.FromTable.Equals(table.Name, StringComparison.OrdinalIgnoreCase) && r.IsActive).ToList();
            var isFact = !isDate && outgoing.Count > 0 && !oneSides.Contains(table.Name);
            result[table.Name] = isDate ? DateRows(table, start, end)
                : isFact ? FactRows(model, table, outgoing, result, options.FactRows, random, start, end)
                : DimensionRows(model, table, outgoing, result, DimensionSize(table, options.FactRows), random, start, end);
            // Calculated columns are computed from the other columns, never invented.
            for (var i = 0; i < table.Columns.Count; i++)
                if (table.Columns[i].Expression is not null)
                    foreach (var row in result[table.Name]) row[i] = null;
        }
        return result;
    }

    public static bool IsDateTable(TableDefinition t) =>
        DateTableName().IsMatch(t.Name) && t.Columns.Any(c => c.DataType == DataType.DateTime);

    private static int DimensionSize(TableDefinition t, int factRows)
    {
        var name = t.Name.ToLowerInvariant();
        if (IsCountryTable(t)) return Countries.Length;
        if (name.Contains("product") || name.Contains("item")) return 40;
        if (name.Contains("customer") || name.Contains("client") || name.Contains("account")) return Math.Clamp(factRows / 25, 30, 400);
        if (name.Contains("employee") || name.Contains("sales") || name.Contains("person")) return 24;
        return Math.Clamp(factRows / 100, 8, 60);
    }

    private static bool IsCountryTable(TableDefinition t) =>
        CountryTableName().IsMatch(t.Name) && t.Columns.Any(c => CountryColumn().IsMatch(c.Name));

    // ------------------------------------------------------------------
    // Dates
    // ------------------------------------------------------------------

    private static List<object?[]> DateRows(TableDefinition t, DateTime start, DateTime end)
    {
        var rows = new List<object?[]>();
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            var row = new object?[t.Columns.Count];
            for (var i = 0; i < t.Columns.Count; i++) row[i] = DatePart(t.Columns[i], d);
            rows.Add(row);
        }
        return rows;
    }

    private static object? DatePart(ColumnDefinition c, DateTime d)
    {
        var n = Normalize(c.Name);
        object value = n switch
        {
            "year" => d.Year,
            "month" or "monthnumber" or "monthno" => d.Month,
            "monthname" or "monthshort" => c.DataType == DataType.String ? d.ToString(n == "monthshort" ? "MMM" : "MMMM", CultureInfo.InvariantCulture) : d.Month,
            "quarter" or "quarternumber" => c.DataType == DataType.String ? $"Q{(d.Month - 1) / 3 + 1}" : (d.Month - 1) / 3 + 1,
            "day" or "dayofmonth" => d.Day,
            "weekday" or "dayofweek" or "dayname" => c.DataType == DataType.String ? d.ToString("dddd", CultureInfo.InvariantCulture) : ((int)d.DayOfWeek + 6) % 7 + 1,
            "yearmonth" or "monthyear" or "period" => c.DataType == DataType.String ? d.ToString("yyyy-MM", CultureInfo.InvariantCulture) : d.Year * 100 + d.Month,
            "yearquarter" => $"{d.Year} Q{(d.Month - 1) / 3 + 1}",
            "datekey" or "datenumber" => c.DataType == DataType.String ? d.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : d.Year * 10000 + d.Month * 100 + d.Day,
            "isweekend" => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
            _ => d,
        };
        if (c.DataType == DataType.DateTime && value is not DateTime) value = d;
        return DataTypes.Coerce(value, c.DataType);
    }

    // ------------------------------------------------------------------
    // Dimensions
    // ------------------------------------------------------------------

    private static List<object?[]> DimensionRows(ModelDefinition model, TableDefinition t, List<RelationshipDefinition> outgoing,
        Dictionary<string, List<object?[]>> done, int count, Random random, DateTime start, DateTime end)
    {
        var keyColumns = model.Relationships.Where(r => r.ToTable.Equals(t.Name, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.ToColumn).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var countryTable = IsCountryTable(t);
        var rows = new List<object?[]>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var n = 0; n < count; n++)
        {
            var country = countryTable ? Countries[n % Countries.Length] : Countries[random.Next(Countries.Length)];
            var row = new object?[t.Columns.Count];
            var ctx = new RowContext(t, n, country, random, start, end);
            ApplyForeignKeys(model, t, outgoing, done, row, random, ctx);
            for (var i = 0; i < t.Columns.Count; i++)
            {
                if (row[i] is not null) continue;
                var c = t.Columns[i];
                row[i] = keyColumns.Contains(c.Name)
                    ? Key(c, n)
                    : DimensionValue(t, c, ctx, usedNames);
            }
            rows.Add(row);
        }
        return rows;
    }

    private sealed class RowContext(TableDefinition table, int index, (string Code, string Name, string Currency, string[] Cities, string CompanySuffix, string Legal) country,
        Random random, DateTime start, DateTime end)
    {
        public TableDefinition Table { get; } = table;
        public int Index { get; } = index;
        public (string Code, string Name, string Currency, string[] Cities, string CompanySuffix, string Legal) Country { get; set; } = country;
        public Random Random { get; } = random;
        public DateTime Start { get; } = start;
        public DateTime End { get; } = end;
        public string? Name { get; set; }
    }

    private static object? Key(ColumnDefinition c, int n) => c.DataType switch
    {
        DataType.String => $"{Prefix(c.Name)}{n + 1:0000}",
        _ => DataTypes.Coerce((long)(n + 1), c.DataType),
    };

    private static string Prefix(string column)
    {
        var letters = new string(column.Where(char.IsUpper).ToArray());
        return letters.Length is > 0 and <= 3 ? letters : column[..Math.Min(2, column.Length)].ToUpperInvariant();
    }

    private static object? DimensionValue(TableDefinition t, ColumnDefinition c, RowContext ctx, HashSet<string> usedNames)
    {
        var n = Normalize(c.Name);
        var table = t.Name.ToLowerInvariant();
        var r = ctx.Random;
        object? value = n switch
        {
            "country" or "countryname" when IsCountryTable(t) && c.DataType == DataType.String && !n.EndsWith("code") => n == "country" ? ctx.Country.Code : ctx.Country.Name,
            "countrycode" or "countryiso" or "iso" => ctx.Country.Code,
            "country" => ctx.Country.Code,
            "countryname" => ctx.Country.Name,
            "currency" or "currencycode" => ctx.Country.Currency,
            "city" or "town" => ctx.Country.Cities[r.Next(ctx.Country.Cities.Length)],
            "region" or "market" => ctx.Country.Name,
            "segment" or "customersegment" => Segments[r.Next(Segments.Length)],
            "channel" or "saleschannel" => Channels[r.Next(Channels.Length)],
            "category" or "productcategory" => ProductCategories[r.Next(ProductCategories.Length)],
            "subcategory" or "productsubcategory" => ProductNouns[r.Next(ProductNouns.Length)] + "s",
            "email" => $"{Slug(ctx.Name ?? $"contact{ctx.Index + 1}")}@example.com",
            "firstname" => FirstNames[r.Next(FirstNames.Length)],
            "lastname" => LastNames[r.Next(LastNames.Length)],
            "listprice" or "unitprice" or "price" or "standardcost" or "cost" => Math.Round(500 + r.NextDouble() * 49500, 0),
            _ when n.Contains("name") || n is "description" or "title" or "label" || n == Normalize(Singular(t.Name)) => ctx.Name ??= UniqueName(table, IsCountryTable(t), ctx, usedNames),
            _ => null,
        };
        if (value is null)
            value = c.DataType switch
            {
                DataType.Int64 => r.Next(1, 100),
                DataType.Double or DataType.Decimal => Math.Round(r.NextDouble() * 1000, 2),
                DataType.DateTime => ctx.Start.AddDays(r.Next((ctx.End - ctx.Start).Days + 1)),
                DataType.Boolean => r.Next(2) == 0,
                _ => $"{c.Name} {ctx.Index + 1}",
            };
        return DataTypes.Coerce(value, c.DataType);
    }

    private static string UniqueName(string table, bool countryTable, RowContext ctx, HashSet<string> used)
    {
        var r = ctx.Random;
        for (var attempt = 0; ; attempt++)
        {
            string name;
            if (countryTable || table.Contains("company") || table.Contains("entity") || table.Contains("legal"))
                name = $"Tangkraft {ctx.Country.CompanySuffix} {ctx.Country.Legal}";
            else if (table.Contains("customer") || table.Contains("client") || table.Contains("account") || table.Contains("supplier") || table.Contains("vendor"))
                name = $"{CustomerStems[r.Next(CustomerStems.Length)]} {CustomerKinds[r.Next(CustomerKinds.Length)]} {ctx.Country.Legal}";
            else if (table.Contains("product") || table.Contains("item"))
                name = $"{ProductAdjectives[r.Next(ProductAdjectives.Length)]} {ProductNouns[r.Next(ProductNouns.Length)].ToLowerInvariant()} T{100 + ctx.Index * 10}";
            else if (table.Contains("employee") || table.Contains("person") || table.Contains("salesperson") || table.Contains("rep"))
                name = $"{FirstNames[r.Next(FirstNames.Length)]} {LastNames[r.Next(LastNames.Length)]}";
            else
                name = $"{Singular(ctx.Table.Name)} {ctx.Index + 1}";
            if (attempt > 20) name += $" {ctx.Index + 1}";
            if (used.Add(name)) return name;
        }
    }

    // ------------------------------------------------------------------
    // Facts
    // ------------------------------------------------------------------

    private static List<object?[]> FactRows(ModelDefinition model, TableDefinition t, List<RelationshipDefinition> outgoing,
        Dictionary<string, List<object?[]>> done, int count, Random random, DateTime start, DateTime end)
    {
        var rows = new List<object?[]>(count);
        var orderColumn = t.Columns.FindIndex(c => OrderColumn().IsMatch(c.Name) && !outgoing.Any(r => r.FromColumn.Equals(c.Name, StringComparison.OrdinalIgnoreCase)));
        var order = 0;
        var linesLeft = 0;
        object?[]? orderHead = null;
        var date = start;
        // Growth over time: later dates are a little more likely, so trends are visible.
        var days = (end - start).Days + 1;
        for (var n = 0; n < count; n++)
        {
            var row = new object?[t.Columns.Count];
            var ctx = new RowContext(t, n, Countries[random.Next(Countries.Length)], random, start, end);
            if (linesLeft == 0)
            {
                order++;
                linesLeft = 1 + random.Next(4);
                orderHead = null;
                date = start.AddDays(Math.Min(days - 1, (int)(days * Math.Pow(random.NextDouble(), 0.8))));
            }
            // Lines of one order share its customer, date and company.
            if (orderHead is not null)
                foreach (var r in outgoing)
                {
                    var i = t.ColumnIndex(r.FromColumn);
                    if (i >= 0 && !ProductLike(r.ToTable)) row[i] = orderHead[i];
                }
            ApplyForeignKeys(model, t, outgoing, done, row, random, ctx, date);
            orderHead ??= row;
            linesLeft--;

            double? quantity = null, unitPrice = null, amount = null;
            for (var i = 0; i < t.Columns.Count; i++)
            {
                if (row[i] is not null) continue;
                var c = t.Columns[i];
                var name = Normalize(c.Name);
                object? value;
                if (i == orderColumn) value = c.DataType == DataType.String ? $"SO{order:000000}" : order;
                else if (c.DataType == DataType.DateTime) value = name.Contains("ship") || name.Contains("due") ? date.AddDays(3 + random.Next(10)) : date;
                else if (name is "quantity" or "qty" or "units" or "orderquantity") value = quantity = 1 + random.Next(12);
                else if (name.Contains("unitprice") || name == "price") value = unitPrice = Math.Round(400 + random.NextDouble() * random.NextDouble() * 20000, 0);
                else if (IsNumeric(c) && (AmountColumn().IsMatch(name) || Derived(name))) value = null; // after quantity and price
                else value = DimensionValue(t, c, ctx, []);
                row[i] = value is null ? null : DataTypes.Coerce(value, c.DataType);
            }
            // Amount = quantity × unit price, else a skewed positive figure; cost and the like follow it.
            amount = quantity is not null && unitPrice is not null ? quantity * unitPrice : Math.Round(800 + random.NextDouble() * random.NextDouble() * 60000, 2);
            var costShare = 0.45 + random.NextDouble() * 0.4;
            for (var i = 0; i < t.Columns.Count; i++)
            {
                if (row[i] is not null) continue;
                var c = t.Columns[i];
                var name = Normalize(c.Name);
                object? value =
                    name.Contains("cost") ? Math.Round(amount.Value * costShare, 2)
                    : name.Contains("discount") ? Math.Round(amount.Value * random.Next(0, 3) * 0.05, 2)
                    : name.Contains("margin") ? Math.Round(amount.Value * (1 - costShare), 2)
                    : name.Contains("tax") ? Math.Round(amount.Value * 0.2, 2)
                    : Math.Round(amount.Value, 2);
                row[i] = DataTypes.Coerce(value, c.DataType);
            }
            rows.Add(row);
        }
        return rows;
    }

    private static bool IsNumeric(ColumnDefinition c) => c.DataType is DataType.Double or DataType.Decimal or DataType.Int64;

    private static bool Derived(string name) => name.Contains("cost") || name.Contains("discount") || name.Contains("margin") || name.Contains("tax");

    private static bool ProductLike(string table)
    {
        var t = table.ToLowerInvariant();
        return t.Contains("product") || t.Contains("item") || t.Contains("sku");
    }

    /// <summary>
    /// Picks a row of each referenced table and copies its key. When two referenced tables share a country
    /// column, the second is matched to the first's country, so a Danish customer buys from the Danish company.
    /// </summary>
    private static void ApplyForeignKeys(ModelDefinition model, TableDefinition t, List<RelationshipDefinition> outgoing,
        Dictionary<string, List<object?[]>> done, object?[] row, Random random, RowContext ctx, DateTime? date = null)
    {
        string? country = null;
        foreach (var r in outgoing.OrderBy(r => IsCountryTable(model.FindTable(r.ToTable)!) ? 1 : 0))
        {
            var from = t.ColumnIndex(r.FromColumn);
            if (from < 0 || row[from] is not null) continue;
            var to = model.FindTable(r.ToTable);
            if (to is null || !done.TryGetValue(to.Name, out var candidates) || candidates.Count == 0) continue;
            var key = to.ColumnIndex(r.ToColumn);
            if (date is { } day && IsDateTable(to))
            {
                // A date key follows the row's date, so growth over time shows up through the date table too.
                var dateColumn = to.Columns.FindIndex(c => c.DataType == DataType.DateTime);
                var onDay = candidates.FirstOrDefault(x => x[dateColumn] is DateTime d && d.Date == day.Date) ?? candidates[^1];
                row[from] = DataTypes.Coerce(onDay[key], t.Columns[from].DataType);
                continue;
            }
            var countryIndex = to.Columns.FindIndex(c => CountryColumn().IsMatch(c.Name));
            object?[] pick;
            if (country is not null && countryIndex >= 0 && candidates.Where(x => Same(x[countryIndex], country)).ToList() is { Count: > 0 } same)
                pick = same[random.Next(same.Count)];
            else
                pick = candidates[Skewed(random, candidates.Count)];
            if (countryIndex >= 0 && pick[countryIndex] is string c && Countries.Any(x => x.Code == c || x.Name == c))
                country ??= c;
            row[from] = DataTypes.Coerce(pick[key], t.Columns[from].DataType);
        }
        if (country is not null && Countries.FirstOrDefault(x => x.Code == country || x.Name == country) is { Code: not null } match)
            ctx.Country = match;
    }

    /// <summary>A few rows are picked far more often than the rest, like real customers and products.</summary>
    private static int Skewed(Random random, int count) => Math.Min(count - 1, (int)(count * Math.Pow(random.NextDouble(), 1.6)));

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    private static bool Same(object? a, object? b) => a is string x && b is string y ? string.Equals(x, y, StringComparison.OrdinalIgnoreCase) : Equals(a, b);

    private static string Normalize(string name) => NonLetters().Replace(name.ToLowerInvariant(), "");

    private static string Slug(string s) => NonLetters().Replace(s.ToLowerInvariant(), ".").Trim('.');

    private static string Singular(string s) => s.EndsWith("ies") ? s[..^3] + "y" : s.EndsWith('s') && !s.EndsWith("ss") ? s[..^1] : s;

    /// <summary>FNV-1a: a hash that stays the same across processes, unlike string.GetHashCode.</summary>
    public static uint Fnv(string s)
    {
        var h = 2166136261u;
        foreach (var ch in s.ToLowerInvariant()) { h ^= ch; h *= 16777619u; }
        return h;
    }

    [GeneratedRegex("^(dim_?)?(date|dates|calendar|time|dimdate|period)s?$", RegexOptions.IgnoreCase)]
    private static partial Regex DateTableName();

    [GeneratedRegex("(company|companies|country|countries|entity|entities|legal|region)", RegexOptions.IgnoreCase)]
    private static partial Regex CountryTableName();

    [GeneratedRegex("^country(code)?$", RegexOptions.IgnoreCase)]
    private static partial Regex CountryColumn();

    [GeneratedRegex("^(order|invoice|sales ?order|document)[ _]?(id|no|number|key)$", RegexOptions.IgnoreCase)]
    private static partial Regex OrderColumn();

    [GeneratedRegex("(amount|revenue|sales|total|value|netsales|grosssales|turnover)", RegexOptions.IgnoreCase)]
    private static partial Regex AmountColumn();

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonLetters();
}

