using AMES.Data.Repositories;
using static AMES.Data.Repositories.RptRepository;

namespace AMES.Web.Services;

public static class ReportDashboardData
{
    public sealed record Definition(string Id, string TitleKey, string Path, string Icon, string Chart);
    public sealed record Point(string Label, decimal Value);
    public sealed record Series(string TitleKey, string Color, IReadOnlyList<Point> Points);
    public sealed record Snapshot(decimal? Value, string UnitKey, int Records, IReadOnlyList<Series> Series);

    public static readonly Definition[] Widgets =
    [
        new("production", "RPT.DailyProduction.Title", "rpt/daily-production", "precision_manufacturing", "line"),
        new("defects", "RPT.DefectPareto.Title", "rpt/defect-pareto", "report_problem", "bar"),
        new("shipments", "RPT.DailyShipment.Title", "rpt/daily-shipment", "local_shipping", "column"),
        new("inventory", "RPT.Inventory.Title", "rpt/inventory", "inventory_2", "donut"),
        new("oee", "RPT.EquipmentOee.Title", "rpt/equipment-oee", "speed", "bar"),
        new("on-time", "RPT.OnTime.Title", "rpt/on-time", "schedule", "donut"),
        new("monthly", "RPT.MonthlyKpi.Title", "rpt/monthly-kpi", "monitoring", "line"),
        new("schedule", "RPT.ScheduleAdherence.Title", "rpt/schedule-adherence", "event_available", "column")
    ];

    public static Snapshot Production(IEnumerable<DailyProdRow> source)
    {
        var rows = source.ToList();
        var days = rows.GroupBy(x => x.Day.Date).OrderBy(x => x.Key).ToList();
        return new(rows.Sum(x => (decimal)x.GoodQty), "RPT.Dashboard.Good", rows.Count,
            [new("RPT.Dashboard.Good", "var(--rpt-blue)", days.Select(g => new Point(Day(g.Key), g.Sum(x => (decimal)x.GoodQty))).ToList()),
             new("RPT.Dashboard.Defects", "var(--rpt-red)", days.Select(g => new Point(Day(g.Key), g.Sum(x => (decimal)x.DefectQty))).ToList())]);
    }

    public static Snapshot Defects(IEnumerable<DefectAggRow> source)
    {
        var rows = source.ToList();
        var points = Top(rows.GroupBy(x => x.DefectCode ?? "RPT.Dashboard.Unassigned")
            .Select(g => new Point(g.Key, g.Sum(x => (decimal)x.Qty))));
        return new(rows.Sum(x => (decimal)x.Qty), "RPT.Dashboard.Defects", rows.Count,
            [new("RPT.Dashboard.Defects", "var(--rpt-red)", points)]);
    }

    public static Snapshot Shipments(IEnumerable<DailyShipmentRow> source)
    {
        var rows = source.OrderBy(x => x.Day).ToList();
        // Count shipment events: quantities in unlike UOMs cannot be added together.
        return new(rows.Sum(x => (decimal)x.Orders), "RPT.Dashboard.Shipments", rows.Count,
            [new("RPT.Dashboard.Shipments", "var(--rpt-green)", rows.Select(x => new Point(Day(x.Day), x.Orders)).ToList())]);
    }

    public static Snapshot Inventory(IEnumerable<InventoryStatusLot> source)
    {
        var rows = source.Where(x => x.Qty > 0).DistinctBy(x => x.LotNo).ToList();
        return new(rows.Count, "RPT.Inventory.Lots", rows.Count,
            [new("RPT.Inventory.Lots", "var(--rpt-purple)", Top(rows.GroupBy(x => string.IsNullOrWhiteSpace(x.ItemCategory) ? "RPT.Dashboard.Unassigned" : x.ItemCategory)
                .Select(g => new Point(g.Key, g.Count()))))]);
    }

    public static Snapshot Oee(IEnumerable<MntRepository.OeeRow> source)
    {
        var rows = source.Where(x => x.Oee is not null).ToList();
        decimal? Weighted(IEnumerable<MntRepository.OeeRow> group)
        {
            var list = group.ToList();
            var weight = list.Sum(x => x.PlannedTimeMin is > 0 ? x.PlannedTimeMin.Value : 1);
            return weight > 0 ? list.Sum(x => x.Oee!.Value * (x.PlannedTimeMin is > 0 ? x.PlannedTimeMin.Value : 1)) / weight : null;
        }
        return new(Weighted(rows), "%", rows.Count,
            [new("Col.OEE", "var(--rpt-blue)", rows.GroupBy(x => x.LineId ?? "RPT.Dashboard.Unassigned")
                .Select(g => new Point(g.Key, Weighted(g)!.Value)).OrderByDescending(x => x.Value).Take(8).ToList())]);
    }

    public static Snapshot OnTime(IEnumerable<PpRepository.OtdRow> source)
    {
        var rows = source.Where(x => x.RequestedDeliveryDate is not null).ToList();
        var late = rows.Count(x => x.IsLate);
        // Match the detailed OTD report: orders that are not late count as compliant.
        return new(rows.Count > 0 ? 100m * (rows.Count - late) / rows.Count : null, "%", rows.Count,
            [new("RPT.OnTime.Title", "var(--rpt-green)",
                [new("RPT.Dashboard.Shipped", rows.Count(x => x.IsShipped)), new("RPT.Dashboard.Late", late), new("RPT.Dashboard.Open", rows.Count(x => x.IsOpen))])]);
    }

    public static Snapshot Monthly(IEnumerable<MonthlyMetricRow> source)
    {
        var rows = source.OrderBy(x => x.Month).ToList();
        return new(rows.Sum(x => x.GoodQty), "RPT.Dashboard.Good", rows.Count(x => x.GoodQty != 0 || x.DefectQty != 0 || x.PlanQty != 0 || x.Orders != 0 || x.Shipped != 0 || x.Oee is not null || x.Avail is not null || x.OperMin != 0 || x.Failures != 0 || x.Claims != 0 || x.Issued != 0 || x.OnHand != 0),
            [new("RPT.Dashboard.Good", "var(--rpt-purple)", rows.Select(x => new Point(x.Month.ToString("yyyy-MM"), x.GoodQty)).ToList())]);
    }

    public static Snapshot Schedule(IEnumerable<ScheduleWoRow> source)
    {
        var rows = source.ToList();
        var plan = rows.Sum(x => x.PlanQty);
        var groups = rows.GroupBy(x => x.LineId ?? "RPT.Dashboard.Unassigned").OrderByDescending(g => g.Sum(x => x.PlanQty)).Take(8).ToList();
        return new(plan > 0 ? 100m * rows.Sum(x => x.ActualQty) / plan : null, "%", rows.Count,
            [new("RPT.Dashboard.Planned", "var(--rpt-purple)", groups.Select(g => new Point(g.Key, g.Sum(x => x.PlanQty))).ToList()),
             new("RPT.Dashboard.Actual", "var(--rpt-green)", groups.Select(g => new Point(g.Key, g.Sum(x => x.ActualQty))).ToList())]);
    }

    private static List<Point> Top(IEnumerable<Point> source)
    {
        var rows = source.OrderByDescending(x => x.Value).ThenBy(x => x.Label).ToList();
        return rows.Count <= 6 ? rows : [.. rows.Take(5), new("RPT.Dashboard.Other", rows.Skip(5).Sum(x => x.Value))];
    }
    private static string Day(DateTime day) => day.ToString("MM/dd");
}
