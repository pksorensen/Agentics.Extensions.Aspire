using Fabric.Emulator.Dax;
using Fabric.Emulator.Model;

namespace Fabric.Emulator.Tests;

/// <summary>A small fictional sales model with rows small enough to check by hand.</summary>
internal sealed class TestModel : IModelData
{
    public ModelDefinition Model { get; } = new() { Name = "Sales" };
    private readonly Dictionary<string, List<object?[]>> _rows = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<object?[]> RowsOf(TableDefinition table) => _rows[table.Name];

    public static TestModel Create()
    {
        var m = new TestModel();
        m.Table("Customer", [("CustomerKey", DataType.Int64), ("Name", DataType.String), ("Country", DataType.String)],
        [
            [1L, "Anna", "DK"], [2L, "Bo", "DK"], [3L, "Carla", "ES"], [4L, "Diego", "MX"],
        ]);
        m.Table("Product", [("ProductKey", DataType.Int64), ("Name", DataType.String), ("Category", DataType.String)],
        [
            [10L, "Pump", "Hardware"], [11L, "Valve", "Hardware"], [12L, "Service visit", "Service"],
        ]);
        var sales = m.Table("Sales", [("OrderId", DataType.String), ("CustomerKey", DataType.Int64), ("ProductKey", DataType.Int64), ("Amount", DataType.Double), ("Cost", DataType.Double)],
        [
            ["O1", 1L, 10L, 100d, 60d],
            ["O1", 1L, 11L, 50d, 30d],
            ["O2", 2L, 10L, 200d, 150d],
            ["O3", 3L, 12L, 300d, 100d],
            ["O4", 3L, 10L, 80d, 40d],
        ]);
        sales.Measures.Add(new MeasureDefinition { Name = "Revenue", Expression = "SUM(Sales[Amount])" });
        sales.Measures.Add(new MeasureDefinition { Name = "Orders", Expression = "DISTINCTCOUNT(Sales[OrderId])" });
        sales.Measures.Add(new MeasureDefinition { Name = "Margin %", Expression = "DIVIDE(SUM(Sales[Amount]) - SUM(Sales[Cost]), SUM(Sales[Amount]))" });
        sales.Measures.Add(new MeasureDefinition { Name = "Avg order value", Expression = "DIVIDE([Revenue], [Orders])" });
        m.Model.Relationships.Add(new RelationshipDefinition { FromTable = "Sales", FromColumn = "CustomerKey", ToTable = "Customer", ToColumn = "CustomerKey" });
        m.Model.Relationships.Add(new RelationshipDefinition { FromTable = "Sales", FromColumn = "ProductKey", ToTable = "Product", ToColumn = "ProductKey" });
        return m;
    }

    private TableDefinition Table(string name, (string, DataType)[] columns, List<object?[]> rows)
    {
        var t = new TableDefinition { Name = name };
        foreach (var (c, type) in columns) t.Columns.Add(new ColumnDefinition { Name = c, DataType = type });
        Model.Tables.Add(t);
        _rows[name] = rows;
        return t;
    }
}
