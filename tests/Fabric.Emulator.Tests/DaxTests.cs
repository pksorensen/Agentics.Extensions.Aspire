using Fabric.Emulator.Dax;

namespace Fabric.Emulator.Tests;

public class DaxTests
{
    private static TableValue Run(string query) => new DaxEngine(TestModel.Create()).Execute(query).Single();

    private static object? Single(string query)
    {
        var t = Run(query);
        return Assert.Single(t.Rows).Values[0];
    }

    private static Dictionary<string, object?> Map(TableValue t, string key, string value) =>
        t.Rows.ToDictionary(r => (string)r.Values[t.Columns.FindIndex(c => c.Key == key)]!, r => r.Values[t.Columns.FindIndex(c => c.Key == value)]);

    [Fact]
    public void Model_measure_evaluates_in_an_empty_context() =>
        Assert.Equal(730d, Single("EVALUATE ROW(\"Revenue\", [Revenue])"));

    [Fact]
    public void Measure_referencing_measures() =>
        Assert.Equal(730d / 4, Single("EVALUATE ROW(\"x\", [Avg order value])"));

    [Fact]
    public void Margin_percent() =>
        Assert.Equal((730d - 380d) / 730d, (double)Single("EVALUATE ROW(\"x\", [Margin %])")!, 10);

    [Fact]
    public void Summarizecolumns_groups_across_a_relationship_and_drops_blank_rows()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], \"Revenue\", [Revenue], \"Orders\", [Orders]) ORDER BY Customer[Country]");
        Assert.Equal(["Customer[Country]", "[Revenue]", "[Orders]"], t.Columns.Select(c => c.Key));
        Assert.Equal(2, t.Rows.Count); // MX has no sales
        Assert.Equal(["DK", 350d, 2L], t.Rows[0].Values);
        Assert.Equal(["ES", 380d, 2L], t.Rows[1].Values);
    }

    [Fact]
    public void Summarizecolumns_crosses_two_dimensions_by_existing_facts()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], Product[Category], \"R\", [Revenue]) ORDER BY Customer[Country], Product[Category]");
        Assert.Equal(3, t.Rows.Count);
        Assert.Equal(["DK", "Hardware", 350d], t.Rows[0].Values);
        Assert.Equal(["ES", "Hardware", 80d], t.Rows[1].Values);
        Assert.Equal(["ES", "Service", 300d], t.Rows[2].Values);
    }

    [Fact]
    public void Summarizecolumns_with_a_filter_table()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Product[Name], FILTER(ALL(Customer[Country]), Customer[Country] = \"DK\"), \"R\", [Revenue])");
        var map = Map(t, "Product[Name]", "[R]");
        Assert.Equal(300d, map["Pump"]);
        Assert.Equal(50d, map["Valve"]);
        Assert.False(map.ContainsKey("Service visit"));
    }

    [Fact]
    public void Calculate_with_a_column_filter() =>
        Assert.Equal(350d, Single("EVALUATE ROW(\"x\", CALCULATE([Revenue], Customer[Country] = \"DK\"))"));

    [Fact]
    public void Calculate_filter_replaces_the_outer_filter_on_that_column()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], \"DK\", CALCULATE([Revenue], Customer[Country] = \"DK\"))");
        Assert.All(t.Rows, r => Assert.Equal(350d, r.Values[1]));
    }

    [Fact]
    public void Keepfilters_intersects()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], \"DK\", CALCULATE([Revenue], KEEPFILTERS(Customer[Country] = \"DK\")))");
        Assert.Equal(["DK", 350d], Assert.Single(t.Rows).Values);
    }

    [Fact]
    public void All_removes_filters_for_a_share_of_total()
    {
        var t = Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], \"Share\", DIVIDE([Revenue], CALCULATE([Revenue], ALL(Customer))))");
        Assert.Equal(350d / 730d, (double)Map(t, "Customer[Country]", "[Share]")["DK"]!, 10);
    }

    [Fact]
    public void Calculate_on_the_fact_table_column_inside_a_query_measure() =>
        Assert.Equal(500d, Single("DEFINE MEASURE Sales[Big] = CALCULATE([Revenue], Sales[Amount] > 100) EVALUATE ROW(\"x\", [Big])"));

    [Fact]
    public void Context_transition_in_addcolumns()
    {
        var t = Run("EVALUATE ADDCOLUMNS(VALUES(Customer[Name]), \"R\", [Revenue])");
        var map = Map(t, "Customer[Name]", "[R]");
        Assert.Equal(150d, map["Anna"]);
        Assert.Null(map["Diego"]);
    }

    [Fact]
    public void Filters_do_not_flow_from_the_many_side_to_the_one_side()
    {
        var t = Run("EVALUATE CALCULATETABLE(VALUES(Product[Name]), Customer[Country] = \"ES\")");
        Assert.Equal(3, t.Rows.Count);
    }

    [Fact]
    public void Filter_and_related()
    {
        Assert.Equal(2, Run("EVALUATE FILTER(Customer, Customer[Country] = \"dk\")").Rows.Count); // text compares case-insensitively
        Assert.Equal(380d, Single("EVALUATE ROW(\"x\", SUMX(FILTER(Sales, RELATED(Customer[Country]) = \"ES\"), Sales[Amount]))"));
    }

    [Fact]
    public void Topn_defaults_to_descending_and_order_by_sorts_the_result()
    {
        var t = Run("EVALUATE TOPN(2, SUMMARIZECOLUMNS(Customer[Name], \"R\", [Revenue]), [R]) ORDER BY [R] ASC");
        Assert.Equal(["Bo", "Carla"], t.Rows.Select(r => r.Values[0]));
    }

    [Fact]
    public void Topn_keeps_ties()
    {
        var t = Run("EVALUATE TOPN(1, {(1, \"a\"), (1, \"b\"), (0, \"c\")}, [Value1])");
        Assert.Equal(2, t.Rows.Count);
    }

    [Fact]
    public void Blank_arithmetic_and_divide()
    {
        var t = Run("EVALUATE ROW(\"a\", BLANK() + 1, \"b\", BLANK() * 2, \"c\", DIVIDE(1, 0), \"d\", DIVIDE(1, 0, -1), \"e\", BLANK() = 0)");
        Assert.Equal([1L, null, null, -1L, true], t.Rows[0].Values);
    }

    [Fact]
    public void Var_and_return()
    {
        Assert.Equal(365d, Single("EVALUATE VAR half = [Revenue] / 2 RETURN ROW(\"x\", half)"));
        Assert.Equal(730d, Single("DEFINE VAR r = [Revenue] EVALUATE ROW(\"x\", r)"));
    }

    [Fact]
    public void Multiple_evaluates_give_multiple_tables() =>
        Assert.Equal(2, new DaxEngine(TestModel.Create()).Execute("EVALUATE Customer EVALUATE Product").Count);

    [Fact]
    public void Unknown_function_is_an_error_that_names_it()
    {
        var e = Assert.Throws<DaxException>(() => Run("EVALUATE ROW(\"x\", SAMEPERIODLASTYEAR(Sales[Amount]))"));
        Assert.Contains("SAMEPERIODLASTYEAR", e.Message);
        Assert.Contains("not supported", e.Message);
    }

    [Fact]
    public void Unsupported_constructs_are_errors_not_guesses()
    {
        Assert.Throws<DaxException>(() => Run("EVALUATE SUMMARIZECOLUMNS(Customer[Country], ROLLUPADDISSUBTOTAL(Customer[Name], \"t\"), \"R\", [Revenue])"));
        Assert.Throws<DaxException>(() => Run("EVALUATE ROW(\"x\", CALCULATE([Revenue], USERELATIONSHIP(Sales[CustomerKey], Customer[CustomerKey])))"));
    }

    [Fact]
    public void Syntax_and_reference_errors()
    {
        Assert.Throws<DaxException>(() => Run("EVALUATE ROW(\"x\", 1"));
        Assert.Contains("Missing", Assert.Throws<DaxException>(() => Run("EVALUATE Missing")).Message);
        Assert.Contains("Nope", Assert.Throws<DaxException>(() => Run("EVALUATE ROW(\"x\", SUM(Sales[Nope]))")).Message);
        Assert.Throws<DaxException>(() => Run("EVALUATE ROW(\"x\", Sales[Amount])"));
    }

    [Fact]
    public void Comparing_text_with_a_number_is_an_error() =>
        Assert.Throws<DaxException>(() => Run("EVALUATE FILTER(Customer, Customer[Country] = 1)"));

    [Fact]
    public void Countrows_values_and_selectedvalue()
    {
        Assert.Equal(3L, Single("EVALUATE ROW(\"x\", COUNTROWS(VALUES(Customer[Country])))"));
        Assert.Equal("DK", Single("EVALUATE ROW(\"x\", CALCULATE(SELECTEDVALUE(Customer[Country]), Customer[Name] = \"Bo\"))"));
        Assert.Equal("many", Single("EVALUATE ROW(\"x\", SELECTEDVALUE(Customer[Country], \"many\"))"));
    }
}
