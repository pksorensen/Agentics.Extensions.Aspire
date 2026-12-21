using System.Net.Http.Json;
using System.Text.Json.Nodes;
using static AIPlatform.Emulator.Tests.PlatformFixture;
namespace AIPlatform.Emulator.Tests;
public sealed partial class PlanLaneTests
{
    [Fact]
    public async Task Idle_observed_seat_is_allocated_to_unattributed()
    {
        var config = new EmulatorConfig { Plans = [new("vendor", "anthropic-seat", 150, "USD")] };
        Directory.CreateDirectory(_dir);
        var ledger = new PlanLedger(config, new FilePlanStore(_dir));
        var now = DateTimeOffset.UtcNow;
        ledger.Append(new PlanCall(now, Id(true), "pilot", "pilot@seat.test", "verified", "org-one", "team", "idle", null, "unattributed", "unattributed", null, null, 0, [], 200, 1));
        ledger.Append(new PlanCall(Time.MonthStart(now).AddMonths(-2), Id(true), "past", "past@seat.test", "verified", "org-one", "team",
            null, null, "unattributed", "unattributed", null, null, 0, [], 200, 1));
        var snapshot = ledger.Snapshot(Id(true));
        Assert.Equal(2, snapshot.Seats.Length); Assert.All(snapshot.Calls, c => Assert.Null(c.Tokens));
        var report = System.Text.Json.JsonSerializer.SerializeToNode(Plans.Allocation(config.Plans[0] with { Id = Id(true) }, snapshot,
            Time.MonthStart(now), Time.MonthStart(now).AddMonths(1)), Wire.Options)!;
        var project = Assert.Single(report["projects"]!.AsArray())!;
        Assert.Equal("unattributed", (string?)project["project"]); Assert.Equal(150m, (decimal)project["amount"]!);
        Assert.Equal(1m, Plans.Periods(Time.MonthStart(now), Time.MonthStart(now).AddMonths(1)));
    }
}
