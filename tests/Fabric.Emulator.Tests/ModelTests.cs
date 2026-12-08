using System.IO.Compression;
using System.Text;
using Fabric.Emulator.Dax;
using Fabric.Emulator.Data;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Tests;

/// <summary>Reading .pbit/.pbip/.bim, refusing .pbix, the TMDL round trip, and what the engine refuses rather than guesses.</summary>
public sealed class ModelTests
{
    private const string Bim = """
    {
      "name": "Shop",
      "compatibilityLevel": 1567,
      "model": {
        "culture": "da-DK",
        "tables": [
          { "name": "Customer", "columns": [
              { "name": "CustomerKey", "dataType": "int64", "sourceColumn": "CustomerKey" },
              { "name": "Country", "dataType": "string", "sourceColumn": "Country" } ] },
          { "name": "Sales",
            "columns": [
              { "name": "CustomerKey", "dataType": "int64", "sourceColumn": "CustomerKey" },
              { "name": "Amount", "dataType": "double", "sourceColumn": "Amount" },
              { "type": "calculated", "name": "Big", "dataType": "boolean", "expression": "Sales[Amount] >= 100" },
              { "type": "rowNumber", "name": "RowNumber-2662979B-1795-4F74-8F37-6A1BA8059B61", "dataType": "int64" } ],
            "measures": [ { "name": "Revenue", "expression": [ "SUM(", "  Sales[Amount])" ], "formatString": "#,0" } ] },
          { "name": "LocalDateTable_0a1b", "isHidden": true, "columns": [] },
          { "name": "Top", "partitions": [ { "name": "Top", "source": { "type": "calculated", "expression": "TOPN(1, Sales, Sales[Amount])" } } ],
            "columns": [ { "name": "Amount", "dataType": "double" } ] }
        ],
        "relationships": [
          { "name": "r1", "fromTable": "Sales", "fromColumn": "CustomerKey", "toTable": "Customer", "toColumn": "CustomerKey" }
        ]
      }
    }
    """;

    [Fact]
    public void A_bim_reads_tables_measures_and_relationships_and_drops_auto_date_tables()
    {
        var model = TmslReader.Read(Bim, "x");
        Assert.Equal("Shop", model.Name);
        Assert.Equal(["Customer", "Sales", "Top"], model.Tables.Select(t => t.Name));
        var sales = model.FindTable("Sales")!;
        Assert.Equal(["CustomerKey", "Amount", "Big"], sales.Columns.Select(c => c.Name));
        Assert.Equal("Sales[Amount] >= 100", sales.Columns[2].Expression);
        Assert.Contains("SUM(", sales.Measures[0].Expression);
        Assert.True(model.FindTable("Top")!.IsCalculated);
        Assert.Single(model.Relationships);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pbit_reads_its_utf16_schema_with_or_without_a_bom(bool bom)
    {
        var schema = Encoding.Unicode.GetBytes(Bim);
        if (bom) schema = [0xFF, 0xFE, .. schema];
        var pbit = Zip(("Version", Encoding.Unicode.GetBytes("1.28")), ("DataModelSchema", schema));
        var model = ModelLoader.LoadUpload(new MemoryStream(pbit), "Shop.pbit");
        Assert.Equal(3, model.Tables.Count);
    }

    [Fact]
    public void A_pbix_is_refused_with_the_way_out()
    {
        var e = Assert.Throws<ModelFormatException>(() => ModelLoader.LoadUpload(new MemoryStream([1, 2, 3]), "Report.pbix"));
        Assert.Contains(".pbit", e.Message);
        // A .pbix renamed to .zip is recognised by its DataModel entry.
        var renamed = Zip(("DataModel", [0, 1, 2]), ("Version", [1]));
        Assert.Throws<ModelFormatException>(() => ModelLoader.LoadUpload(new MemoryStream(renamed), "Report.zip"));
    }

    [Fact]
    public void The_sample_pbip_loads_from_its_tmdl_folder()
    {
        var model = ModelLoader.LoadPath(SamplePbip());
        Assert.Equal(["Company", "Customer", "Date", "Product", "Sales"], model.Tables.Select(t => t.Name).Order());
        Assert.Equal(4, model.Relationships.Count);
        Assert.Equal(["Avg order value", "Margin %", "Orders", "Revenue"], model.FindTable("Sales")!.Measures.Select(m => m.Name).Order());
    }

    [Fact]
    public void Tmdl_written_out_reads_back_the_same()
    {
        var original = TmslReader.Read(Bim, "x");
        original.Relationships[0].CrossFilteringBehavior = "BothDirections";
        var parts = TmdlWriter.Write(original).Where(p => p.Key.EndsWith(".tmdl")).ToDictionary(p => p.Key["definition/".Length..], p => p.Value);
        var back = TmdlReader.Read(parts, "x");

        Assert.Equal(original.Tables.Select(t => t.Name), back.Tables.Select(t => t.Name));
        foreach (var (a, b) in original.Tables.Zip(back.Tables))
        {
            Assert.Equal(a.Columns.Select(c => (c.Name, c.DataType, c.Expression)), b.Columns.Select(c => (c.Name, c.DataType, c.Expression)));
            Assert.Equal(a.Measures.Select(m => (m.Name, Norm(m.Expression), m.FormatString)), b.Measures.Select(m => (m.Name, Norm(m.Expression), m.FormatString)));
            Assert.Equal(a.IsCalculated, b.IsCalculated);
        }
        Assert.Equal("BothDirections", back.Relationships.Single().CrossFilteringBehavior);
        Assert.True(back.Relationships.Single().FiltersBothWays);

        static string Norm(string s) => string.Join(' ', s.Split((char[])['\n', '\r', '\t', ' '], StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void Calculated_columns_are_computed_from_their_expression_not_invented()
    {
        var d = Dataset(TmslReader.Read(Bim, "x"));
        d.ReplaceAll(new()
        {
            ["Customer"] = [[1L, "DK"], [2L, "ES"]],
            ["Sales"] = [[1L, 50d, null], [2L, 150d, null], [2L, 100d, null]],
        });
        var result = new DaxEngine(d).EvaluateScalar("COUNTROWS(FILTER(Sales, Sales[Big]))");
        Assert.Equal(2L, result);
    }

    [Fact]
    public void A_calculated_column_that_fails_says_so_when_used()
    {
        var model = TmslReader.Read(Bim, "x");
        model.FindTable("Sales")!.Columns[2].Expression = "NOSUCHFUNCTION(1)";
        var d = Dataset(model);
        d.ReplaceAll(new() { ["Customer"] = [], ["Sales"] = [[1L, 50d, null]] });
        Assert.Contains("Big", d.ColumnErrors.Keys.Select(k => k.Column));
        var e = Assert.Throws<DaxException>(() => new DaxEngine(d).EvaluateScalar("COUNTROWS(FILTER(Sales, Sales[Big]))"));
        Assert.Contains("calculated column", e.Message);
    }

    [Fact]
    public void A_calculated_table_is_refused_not_answered_empty()
    {
        var d = Dataset(TmslReader.Read(Bim, "x"));
        d.ReplaceAll(new() { ["Customer"] = [], ["Sales"] = [] });
        var e = Assert.Throws<DaxException>(() => new DaxEngine(d).EvaluateScalar("COUNTROWS(Top)"));
        Assert.Contains("calculated table", e.Message);
    }

    [Fact]
    public void A_two_way_relationship_is_refused_when_the_many_side_is_filtered()
    {
        var model = TmslReader.Read(Bim, "x");
        model.Relationships[0].CrossFilteringBehavior = "BothDirections";
        var d = Dataset(model);
        d.ReplaceAll(new() { ["Customer"] = [[1L, "DK"], [2L, "ES"]], ["Sales"] = [[1L, 50d, null]] });
        var engine = new DaxEngine(d);
        // Filtering the one side is still answered: that direction is evaluated.
        Assert.Equal(50d, engine.EvaluateScalar("CALCULATE([Revenue], Customer[Country] = \"DK\")"));
        var e = Assert.Throws<DaxException>(() => engine.EvaluateScalar("CALCULATE(COUNTROWS(Customer), Sales[Amount] > 10)"));
        Assert.Contains("both directions", e.Message);
    }

    [Fact]
    public void Row_level_security_roles_are_read_and_named_as_not_applied()
    {
        var model = TmdlReader.Read(new Dictionary<string, string>
        {
            ["model.tmdl"] = "model Model\n\tculture: en-US\n",
            ["tables/Sales.tmdl"] = "table Sales\n\tcolumn Country\n\t\tdataType: string\n",
            ["roles/Denmark.tmdl"] = "role Denmark\n\tmodelPermission: read\n\n\ttablePermission Sales = [Country] = \"DK\"\n",
        }, "x");
        Assert.Equal(["Denmark"], model.Roles);
        var limitation = Assert.Single(Fabric.Emulator.Api.EmulatorApi.Limitations(Dataset(model)));
        Assert.Contains("'Denmark'", limitation);

        var bim = TmslReader.Read(Bim.Replace("\"relationships\"", "\"roles\": [{ \"name\": \"Spain\", \"modelPermission\": \"read\" }],\n    \"relationships\""), "x");
        Assert.Equal(["Spain"], bim.Roles);
    }

    [Fact]
    public void A_measure_qualified_by_its_table_is_a_measure()
    {
        var engine = new DaxEngine(TestModel.Create());
        Assert.Equal(730d, engine.EvaluateScalar("Sales[Revenue]"));
        Assert.Equal(730d, engine.EvaluateScalar("'Sales'[Revenue]"));
    }

    [Fact]
    public void The_same_seed_gives_the_same_rows_and_another_seed_does_not()
    {
        var model = ModelLoader.LoadPath(SamplePbip());
        var a = Generator.Generate(model, new Generator.Options(2000, 7));
        var b = Generator.Generate(model, new Generator.Options(2000, 7));
        var c = Generator.Generate(model, new Generator.Options(2000, 8));
        Assert.Equal(Flat(a), Flat(b));
        Assert.NotEqual(Flat(a), Flat(c));

        static string Flat(Dictionary<string, List<object?[]>> rows) =>
            string.Join('\n', rows.OrderBy(r => r.Key).SelectMany(r => r.Value.Select(v => r.Key + ":" + string.Join('|', v))));
    }

    [Fact]
    public void Generated_revenue_grows_but_not_by_multiples()
    {
        var d = Dataset(ModelLoader.LoadPath(SamplePbip()));
        d.ReplaceAll(Generator.Generate(d.Model, new Generator.Options(5000, 42)));
        var engine = new DaxEngine(d);
        var y2024 = Values.ToDouble(engine.EvaluateScalar("CALCULATE([Revenue], 'Date'[Year] = 2024)"));
        var y2025 = Values.ToDouble(engine.EvaluateScalar("CALCULATE([Revenue], 'Date'[Year] = 2025)"));
        Assert.InRange(y2025 / y2024, 1.05, 1.8);
    }

    // ------------------------------------------------------------------

    private static Dataset Dataset(ModelDefinition model) => new() { Id = "d", WorkspaceId = "w", Model = model };

    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, bytes) in entries)
                using (var s = zip.CreateEntry(name).Open()) s.Write(bytes);
        return buffer.ToArray();
    }

    private static string SamplePbip()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "samples", "fabric", "apphost", "models", "sales.pbip");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("samples/fabric/apphost/models/sales.pbip");
    }
}
