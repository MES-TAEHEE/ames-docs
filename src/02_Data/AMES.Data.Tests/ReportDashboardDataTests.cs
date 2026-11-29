using AMES.Data.Repositories;
using AMES.Web.Services;
using Xunit;
using static AMES.Data.Repositories.RptRepository;

namespace AMES.Data.Tests;

public sealed class ReportDashboardDataTests
{
    [Fact]
    public void Production_groups_lines_on_the_same_day_without_averaging_yields()
    {
        var day = new DateTime(2026, 11, 24);
        var data = ReportDashboardData.Production([new(day, "L1", 1, 90, 10, 90), new(day, "L2", 1, 9, 1, 90)]);
        Assert.Equal(99, data.Value);
        Assert.Equal(99, Assert.Single(data.Series[0].Points).Value);
        Assert.Equal(11, Assert.Single(data.Series[1].Points).Value);
    }

    [Fact]
    public void Unlike_inventory_UOMs_are_counted_by_lot_instead_of_summed()
    {
        InventoryStatusLot Lot(string id, decimal qty, string unit, string category)
            => new("WH", "P", "Part", id, "L", null, unit, qty, category, "V");
        var data = ReportDashboardData.Inventory([Lot("A", 5000, "G", "Resin"), Lot("B", 2, "EA", "Part"), Lot("C", 0, "EA", "Part")]);
        Assert.Equal(2, data.Value);
        Assert.Equal(2, data.Series[0].Points.Sum(x => x.Value));
    }

    [Fact]
    public void Shipment_chart_counts_events_even_when_quantities_have_unlike_units()
    {
        var data = ReportDashboardData.Shipments([new(new(2026, 11, 24), 6, 0, 5000, 3), new(new(2026, 11, 23), 3, 0, 9, 2)]);
        Assert.Equal(9, data.Value);
        Assert.Equal(3, data.Series[0].Points[0].Value);
    }

    [Fact]
    public void Smaller_categories_are_retained_in_other_and_the_chart_total_is_preserved()
    {
        var data = ReportDashboardData.Defects(Enumerable.Range(1, 10).Select(i => new DefectAggRow($"D{i}", "P", "L", i, 1)));
        Assert.Equal(6, data.Series[0].Points.Count);
        Assert.Equal(55, data.Value);
        Assert.Equal(55, data.Series[0].Points.Sum(x => x.Value));
        Assert.Equal("RPT.Dashboard.Other", data.Series[0].Points[^1].Label);
    }

    [Fact]
    public void Oee_uses_the_detail_reports_planned_time_weighting_and_excludes_null_values()
    {
        MntRepository.OeeRow Row(long id, int? minutes, decimal? oee) => new(id, null, "E", "L", "DAY", new(2026, 11, 24), null, minutes, 0, null, null, null, oee, 0, 0);
        var data = ReportDashboardData.Oee([Row(1, 10, 50), Row(2, 30, 90), Row(3, 100, null)]);
        Assert.Equal(80, data.Value);
        Assert.Equal(2, data.Records);
        Assert.Null(ReportDashboardData.Oee([]).Value);
    }

    [Fact]
    public void Schedule_keeps_overproduction_and_empty_denominators_distinct()
    {
        var data = ReportDashboardData.Schedule([new(1, "WO", "L", "P", "Part", null, "Released", 10, new(2026, 11, 24), new(2026, 11, 24), 12, null, 1)]);
        Assert.Equal(120, data.Value);
        Assert.Null(ReportDashboardData.Schedule([]).Value);
    }

    [Fact]
    public void On_time_matches_detail_classification_without_fabricating_a_rate_for_empty_data()
    {
        PpRepository.OtdRow Row(int id, decimal shipped, int late) => new(id, "SO", 1, "C", "C", "Customer", null, "P", null, null,
            10, shipped, null, new(2026, 11, 24), null, late, null, "Open");
        var data = ReportDashboardData.OnTime([Row(1, 10, 1), Row(2, 0, 0), Row(3, 0, 2)]);
        Assert.Equal(100m * 2 / 3, data.Value);
        Assert.Equal(3, data.Series[0].Points.Sum(x => x.Value));
        Assert.Null(ReportDashboardData.OnTime([]).Value);
    }

    [Fact]
    public void Monthly_activity_is_not_hidden_when_only_maintenance_metrics_exist()
    {
        var data = ReportDashboardData.Monthly([new(new(2026, 11, 1), 0, 0, 0, null, null, 0, 1, 0, 0, 0, null, 0, 0, 0)]);
        Assert.Equal(1, data.Records);
        Assert.Equal(0, data.Value);
    }

    [Fact]
    public void Every_widget_links_to_one_existing_detail_report_and_has_a_stable_unique_id()
    {
        var widgets = ReportDashboardData.Widgets;
        Assert.Equal(8, widgets.Length);
        Assert.Equal(8, widgets.Select(w => w.Id).Distinct().Count());
        Assert.Equal(8, widgets.Select(w => w.Path).Distinct().Count());
        Assert.DoesNotContain(widgets, w => w.Path.Contains("report-builder") || w.Path.Contains("report-center"));
    }
}
