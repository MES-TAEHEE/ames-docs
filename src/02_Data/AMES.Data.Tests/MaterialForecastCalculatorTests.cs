using AMES.Data.Repositories;
using AMES.Data.Services;
using AMES.Web.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class MaterialForecastCalculatorTests
{
    static readonly DateTime Today=new(2026,12,1);
    static ScmRepository.PurchasePlan Plan(ScmRepository.PurchasePlanMaterial material)=>new(Today,[],[material],[]);
    static ScmRepository.PurchasePlanMaterial Material(string unit="EA",decimal stock=100)=>new("M1","Material",unit,0,stock,0,0,0,true);

    [Fact]
    public void Weekly_periods_cover_partial_weeks_and_year_boundary_without_gaps()
    {
        var end=new DateTime(2027,1,5);var weeks=MaterialForecastCalculator.Weeks(Today,end);
        Assert.Equal(Today,weeks[0].From);Assert.Equal(new DateTime(2026,12,6),weeks[0].Through);
        Assert.Equal(end,weeks[^1].Through);
        Assert.Equal((end-Today).Days+1,weeks.Sum(w=>(w.Through-w.From).Days+1));
        Assert.All(weeks.Skip(1),w=>Assert.Equal(DayOfWeek.Monday,w.From.DayOfWeek));
        Assert.Throws<ArgumentOutOfRangeException>(()=>MaterialForecastCalculator.Weeks(Today,Today.AddDays(364)));
    }

    [Fact]
    public void Requirements_and_DLN_arrivals_roll_forward_without_counting_the_PO_twice()
    {
        var material=Material() with{Daily=[new(Today,80),new(Today.AddDays(7),90)],
            IncomingOrders=[new("M1","PO1",1,"V1","Vendor","EA",100,0,Today,40)]};
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(13),[],
            [new("M1","PO1",1,"V1","EA",Today.AddDays(7),40)]));
        Assert.Equal(60,row.OpenPo);Assert.Equal(40,row.InTransit);
        Assert.Equal(new MaterialForecastCalculator.Period(80,0,60,20,80){BackOrder=60},row.Periods[0]);
        Assert.Equal(new MaterialForecastCalculator.Period(90,40,0,-30,30){BackOrder=60},row.Periods[1]);
        Assert.False(row.IsShort);
    }

    [Fact]
    public void Overdue_and_undated_orders_do_not_appear_as_available_future_stock()
    {
        var material=Material(stock:2) with{Daily=[new(Today,5)],IncomingOrders=[
            new("M1","LATE",1,"V1","Vendor","EA",10,0,Today.AddDays(-1)),
            new("M1","NO-DATE",1,"V1","Vendor","EA",20,0,null),
            new("M1","LATER",1,"V1","Vendor","EA",30,0,Today.AddDays(30))]};
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(6),[],[]));
        Assert.Equal(30,row.Unscheduled);Assert.Equal(60,row.OpenPo);
        Assert.Equal(-3,row.Periods[0].Forecast);Assert.True(row.IsShort);Assert.Equal(Today,row.FirstShortage(MaterialForecastCalculator.Weeks(Today,Today.AddDays(6))));
    }

    [Fact]
    public void Late_and_undated_shipments_remain_visible_but_do_not_become_available_stock()
    {
        var material=Material(stock:132) with{Daily=[new(Today,200)],IncomingOrders=[
            new("M1","LATE",1,"V1","Vendor","EA",500,0,Today.AddDays(-1),500),
            new("M1","NO-DATE",1,"V1","Vendor","EA",50,0,null,50),
            new("M1","LATER",1,"V1","Vendor","EA",30,0,Today.AddDays(1),30)]};
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(1));
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(1),[],
            [new("M1","LATE",1,"V1","EA",Today.AddDays(-2),500)],daily:true));
        var projected=MaterialForecastCalculator.ProjectPurchaseOrder(original,days,Today,0);
        Assert.Equal(500,projected.TransitBeforePeriod);Assert.Equal(50,projected.TransitWithoutDate);
        Assert.Equal(projected.InTransit,projected.TransitBeforePeriod+projected.TransitWithoutDate+projected.Periods.Sum(p=>p.InTransit));
        Assert.Equal(new decimal[]{0,30},projected.Periods.Select(p=>p.InTransit));
        Assert.Equal(-68,projected.Periods[0].StockBalance);Assert.Equal(-38,projected.Periods[1].Forecast);
        Assert.False(projected.Periods[0].IsCovered);
    }

    [Fact]
    public void Multiple_suppliers_share_one_material_balance_and_different_units_are_reported()
    {
        var material=Material("KG",0) with{IncomingOrders=[
            new("M1","PO-G",1,"V1","Vendor 1","G",1000.001m,0,Today),
            new("M1","PO-BOX",1,"V2","Vendor 2","BOX",2,0,Today)]};
        ScmRepository.ItemVendorRow[] links=[new("M1","V1","Vendor 1",true,"","",Today),new("M1","V2","Vendor 2",true,"","",Today)];
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(6),links,[]));
        Assert.Equal(2,row.Suppliers.Count);Assert.Equal(1,row.UnitMismatches);
        Assert.Equal(1.000001m,row.OpenPo);Assert.Equal(1.000001m,row.Periods[0].Forecast);
        Assert.Contains("V1",row.SupplierKey);Assert.Contains("V2",row.SupplierKey);
    }

    [Fact]
    public void Fully_received_orders_and_duplicate_delivery_amounts_do_not_inflate_the_forecast()
    {
        var material=Material(stock:0) with{IncomingOrders=[
            new("M1","DONE",1,"V1","Vendor","EA",100,100,Today),
            new("M1","PO1",1,"V1","Vendor","EA",30,10,Today,20)]};
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(6),[],
            [new("M1","PO1",1,"V1","EA",Today,15),new("M1","PO1",1,"V1","EA",Today,15)]));
        Assert.Equal(20,row.InTransit);Assert.Equal(20,row.Periods[0].Forecast);Assert.Equal(0,row.OpenPo);
    }

    [Fact]
    public void Sheet_aliases_match_without_conversion_and_no_demand_materials_remain_visible()
    {
        Assert.True(MaterialForecastCalculator.TryQuantity(1.5m,"sht"," SH ",out var qty));Assert.Equal(1.5m,qty);
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(Material("SH",0)),Today.AddDays(6),[],[]));
        Assert.Empty(row.Suppliers);Assert.Equal(0,row.Required);Assert.Equal(0,row.Periods[0].Forecast);
    }

    [Fact]
    public void Only_assigned_suppliers_are_grouped_and_unassigned_materials_do_not_inherit_PO_vendors()
    {
        var material=Material() with{CarType="NX5A",IncomingOrders=[new("M1","PO1",1,"OLD","Old supplier","EA",10,0,Today)]};
        var unassigned=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today,[],[],daily:true));
        Assert.Empty(unassigned.Suppliers);Assert.Equal("",unassigned.SupplierKey);Assert.Equal("NX5A",unassigned.CarType);
        ScmRepository.ItemVendorRow[] links=[new("M1","V1","Vendor 1",true,"","",Today),new("M1","V2","Vendor 2",true,"","",Today)];
        var rows=MaterialForecastCalculator.BySupplier(MaterialForecastCalculator.Build(Plan(material),Today,links,[],daily:true));
        Assert.Equal(2,rows.Count);Assert.Equal("V1 · Vendor 1",rows[0].SupplierKey);Assert.Equal("V2 · Vendor 2",rows[1].SupplierKey);
        Assert.Same(rows[0].Data,rows[1].Data);Assert.Same(rows[0].Periods,rows[1].Periods);
    }

    [Fact]
    public void Daily_customer_PO_requirements_are_distinguished_and_selection_is_inclusive()
    {
        var material=Material(stock:5) with{Daily=[new(Today,3),new(Today.AddDays(1),7),new(Today.AddDays(2),11)],
            RequirementSources=[new("P1","C1",1,Today,1,3){Source="PLAN"},
                new("P1","C1",1,Today.AddDays(1),1,7){Source="PO"},
                new("P2","C2",1,Today.AddDays(2),1,11){Source="DAILYPO"}]};
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(2));
        var row=Assert.Single(MaterialForecastCalculator.Build(Plan(material),Today.AddDays(2),[],[],daily:true));
        Assert.Equal(3,days.Count);Assert.All(days,d=>Assert.Equal(d.From,d.Through));
        Assert.Equal(0,row.Periods[0].ConfirmedRequired);Assert.Equal(7,row.Periods[1].ConfirmedRequired);Assert.Equal(11,row.Periods[2].ConfirmedRequired);
        Assert.Equal(new(3,0),MaterialForecastCalculator.Through(row,days,Today));
        Assert.Equal(new(10,5),MaterialForecastCalculator.Through(row,days,Today.AddDays(1)));
        Assert.Equal(new(21,16),MaterialForecastCalculator.Through(row,days,Today.AddDays(2)));
        Assert.Equal(new(0,0),MaterialForecastCalculator.Through(row,days,Today.AddDays(-1)));
    }

    [Fact]
    public void Collapsed_materials_show_only_requirements_and_each_expanded_metric_has_its_own_row()
    {
        var first=Assert.Single(MaterialForecastCalculator.Build(Plan(Material(stock:2) with{Daily=[new(Today,5)]}),Today,[],[],daily:true));
        var second=first with{Data=first.Data with{ItemNo="M2"}};
        var expanded=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var collapsed=MaterialForecastCalculator.DisplayRows([first,second],expanded).ToList();
        Assert.Equal(2,collapsed.Count);Assert.All(collapsed,r=>Assert.Equal(MaterialForecastCalculator.Metric.Requirements,r.Metric));
        expanded.Add("M1");
        var rows=MaterialForecastCalculator.DisplayRows([first,second],expanded).ToList();
        Assert.Equal(7,rows.Count);Assert.Equal(7,rows.Select(r=>r.Key).Distinct().Count());
        Assert.Single(rows.Where(r=>r.Material.Data.ItemNo=="M2"));
        Assert.Equal(5,rows[0].Value(0));
        Assert.Equal(-3,Assert.Single(rows.Where(r=>r.Metric==MaterialForecastCalculator.Metric.Shortage)).Value(0));
        Assert.Equal(-3,Assert.Single(rows.Where(r=>r.Metric==MaterialForecastCalculator.Metric.Forecast)).Value(0));
        Assert.Equal(new[]{MaterialForecastCalculator.Metric.Requirements,MaterialForecastCalculator.Metric.OnTheWay,MaterialForecastCalculator.Metric.BackOrder,
            MaterialForecastCalculator.Metric.Forecast,MaterialForecastCalculator.Metric.Shortage,MaterialForecastCalculator.Metric.OrderPlan},rows.Take(6).Select(r=>r.Metric));
        expanded.Clear();Assert.Equal(2,MaterialForecastCalculator.DisplayRows([first,second],expanded).Count());
    }

    [Fact]
    public void Past_requirements_do_not_consume_current_stock_and_backorders_include_overdue_unshipped_POs()
    {
        var from=Today.AddDays(-2);var end=Today.AddDays(2);
        var data=Material(stock:20) with{Daily=[new(from,50),new(Today,10),new(Today.AddDays(1),10)],IncomingOrders=[
            new("M1","LATE",1,"V1","Vendor","EA",10,0,Today.AddDays(-5)),
            new("M1","FUTURE",1,"V1","Vendor","EA",20,0,end),
            new("M1","TRANSIT",1,"V1","Vendor","EA",6,0,Today.AddDays(1),6)]};
        var plan=new ScmRepository.PurchasePlan(from,[],[data],[]);var days=MaterialForecastCalculator.Days(from,end);
        var original=Assert.Single(MaterialForecastCalculator.Build(plan,end,[],[],daily:true));
        var row=MaterialForecastCalculator.Project(original,days,Today);
        Assert.True(row.Periods[0].IsPast);Assert.Equal(50,row.Periods[0].Required);
        Assert.False(new MaterialForecastCalculator.DisplayRow(row,MaterialForecastCalculator.Metric.Forecast).HasValue(0));
        Assert.True(new MaterialForecastCalculator.DisplayRow(row,MaterialForecastCalculator.Metric.Requirements).HasValue(0));
        Assert.Equal(10,row.Periods[2].StockBalance);Assert.Equal(10,row.Periods[2].BackOrder);
        Assert.Equal(30,row.Periods[^1].BackOrder);Assert.Equal(6,row.InTransit);
        Assert.Equal(20,MaterialForecastCalculator.Through(row,days,end).Required);
    }

    [Fact]
    public void Thirty_planned_units_cover_three_ten_unit_days_without_changing_requirements()
    {
        var end=Today.AddDays(3);var days=MaterialForecastCalculator.Days(Today,end);
        var data=Material(stock:0) with{Daily=days.Select(d=>new PurchasePlanCalculator.DailyDemand(d.From,10)).ToList()};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),end,[],[],daily:true));
        var changed=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today,30}});
        Assert.Equal(new[]{10m,10m,10m,10m},changed.Periods.Select(p=>p.Required));
        Assert.Equal(new[]{20m,10m,0m,-10m},changed.Periods.Select(p=>p.StockBalance));
        Assert.Equal(new[]{true,true,true,false},changed.Periods.Select(p=>p.IsCovered));
        Assert.Equal(new[]{30m,0m,0m,0m},changed.Periods.Select(p=>p.OrderPlan));
        Assert.Equal(Today.AddDays(2),MaterialForecastCalculator.CoveredThrough(changed,days,Today));
        Assert.Equal(Today.AddDays(3),changed.FirstShortage(days));
        Assert.Equal(0,changed.CurrentQty);Assert.All(original.Periods,p=>Assert.Equal(0,p.OrderPlan));
        var cleared=MaterialForecastCalculator.Project(original,days,Today);
        Assert.All(cleared.Periods,p=>Assert.False(p.IsCovered));
        Assert.Throws<ArgumentOutOfRangeException>(()=>MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today,-1}}));
        Assert.Throws<ArgumentOutOfRangeException>(()=>MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today.AddDays(-1),1}}));
    }

    [Fact]
    public void Backorders_and_manual_plans_are_counted_once_without_creating_automatic_orders()
    {
        var data=Material(stock:2) with{Daily=[new(Today,10),new(Today.AddDays(1),10)],IncomingOrders=[
            new("M1","PO1",1,"V1","Vendor","EA",8,0,Today.AddDays(1),3)]};
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(1));
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),Today.AddDays(1),[],[],daily:true));
        var row=MaterialForecastCalculator.Project(original,days,Today);
        Assert.Equal(8,row.OpenPo+row.InTransit);Assert.Equal(0,row.Periods[0].OrderPlan);
        Assert.Equal(-8,row.Periods[0].StockBalance);Assert.Equal(0,row.Periods[1].OrderPlan);
        Assert.Equal(-15,row.Periods[1].StockBalance);Assert.Equal(5,row.Periods[1].BackOrder);
        Assert.Equal(15,MaterialForecastCalculator.Through(row,days,Today.AddDays(1)).Shortage);
        row=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today.AddDays(1),15}});
        Assert.Equal(0,row.Periods[1].StockBalance);Assert.Equal(5,row.Periods[1].Forecast);
        Assert.False(row.Periods[0].IsCovered);Assert.True(row.Periods[1].IsCovered);
    }

    [Fact]
    public void Planned_units_do_not_create_requirements_when_original_demand_is_zero()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(1));
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(Material()),Today.AddDays(1),[],[],daily:true));
        var row=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today.AddDays(1),6}});
        Assert.Equal(new[]{0m,0m},row.Periods.Select(p=>p.Required));
        Assert.Equal(new[]{0m,6m},row.Periods.Select(p=>p.OrderPlan));
    }

    [Fact]
    public void Physical_current_quantity_stays_separate_from_negative_forecast_and_signed_shortage()
    {
        var end=Today.AddDays(2);var days=MaterialForecastCalculator.Days(Today,end);
        var data=Material(stock:3) with{Daily=[new(Today,2),new(Today.AddDays(1),5)]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),end,[],[],daily:true));
        var row=MaterialForecastCalculator.Project(original,days,Today);
        Assert.Equal(3,row.CurrentQty);Assert.Equal(3,row.Data.StockQty);
        Assert.Equal(1,row.Periods[0].Forecast);Assert.Equal(-4,row.Periods[1].Forecast);
        var shortage=new MaterialForecastCalculator.DisplayRow(row,MaterialForecastCalculator.Metric.Shortage);
        Assert.Equal(0,shortage.Value(0));Assert.Equal(-4,shortage.Value(1));
        Assert.True(row.HasStockShortage);Assert.Equal(Today.AddDays(1),row.FirstShortage(days));
    }

    [Fact]
    public void Negative_placeholders_are_not_presented_as_physical_stock_and_past_deficits_do_not_set_warning_range()
    {
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(Material(stock:-5)),Today,[],[],daily:true));
        var row=MaterialForecastCalculator.Project(original,MaterialForecastCalculator.Days(Today,Today),Today);
        Assert.Equal(0,row.CurrentQty);Assert.Equal(0,row.Periods[0].StockBalance);
        Assert.Equal(-5,row.Data.StockQty);
        var days=MaterialForecastCalculator.Days(Today.AddDays(-1),Today);
        row=row with{Periods=[new(0,0,0,-10,-10){IsPast=true},new(0,0,0,1,1)]};
        Assert.Null(row.FirstShortage(days));Assert.False(row.HasStockShortage);
    }

    [Fact]
    public void Selecting_a_purchase_date_deducts_stock_and_arrivals_and_recalculates_manual_coverage()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(3));
        var data=Material(stock:5) with{Daily=days.Select(d=>new PurchasePlanCalculator.DailyDemand(d.From,10)).ToList(),
            IncomingOrders=[new("M1","PO1",1,"V1","Vendor","EA",5,0,Today.AddDays(1),5)]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),days[^1].Through,[],[],daily:true));
        Assert.Equal(5,MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today));
        var qty=MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today.AddDays(2));
        Assert.Equal(20,qty);
        var selected=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today,qty}});
        Assert.Equal(new[]{true,true,true,false},selected.Periods.Select(p=>p.IsCovered));
        var manual=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today,10}});
        Assert.Equal(new[]{true,true,false,false},manual.Periods.Select(p=>p.IsCovered));
        Assert.Equal(5,original.CurrentQty);Assert.Equal(40,original.Required);
    }

    [Fact]
    public void A_later_delivery_does_not_hide_an_earlier_purchase_shortfall()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(1));
        var data=Material(stock:0) with{Daily=[new(Today,10)],
            IncomingOrders=[new("M1","PO1",1,"V1","Vendor","EA",20,0,Today.AddDays(1),20)]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),days[^1].Through,[],[],daily:true));
        Assert.Equal(10,MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today.AddDays(1)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today.AddDays(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today.AddDays(2)));
    }

    [Fact]
    public void Saved_PO_retains_its_issue_date_and_restores_coverage_without_moving_the_due_date()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(8));
        var data=Material("KG",0) with{IsResin=true,Daily=[new(Today,95.76m),new(Today.AddDays(1),1.2m)],
            IncomingOrders=[new("M1","PO1",1,"V1","Vendor","KG",96,0,Today.AddDays(7)){OrderDate=Today}]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),days[^1].Through,[],[],daily:true));
        var reopened=MaterialForecastCalculator.ProjectPurchaseOrder(original,days,Today,0);
        Assert.Equal(96,reopened.Periods[0].OrderPlan);Assert.Equal(0,reopened.Periods[7].OrderPlan);
        Assert.All(reopened.Periods,p=>Assert.Equal(96,p.BackOrder));
        Assert.Equal(0.24m,reopened.Periods[0].Forecast);Assert.True(reopened.Periods[0].IsCovered);
        Assert.Equal(-0.96m,reopened.Periods[1].Forecast);Assert.False(reopened.Periods[1].IsCovered);
        Assert.Equal(0,MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,Today));
        Assert.Equal(Today.AddDays(7),data.IncomingOrders[0].Due);
        Assert.All(reopened.Periods,p=>Assert.Equal(0,p.InTransit));
        Assert.Equal("material-forecast-date material-forecast-covered-expanded",new MaterialForecastCalculator.DisplayRow(reopened,MaterialForecastCalculator.Metric.Requirements).CellClass(0,true));
    }

    [Fact]
    public void New_purchase_orders_show_existing_unshipped_PO_once_in_plan_and_cumulative_backorder()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(2));
        var data=Material(stock:5) with{Daily=[new(Today,4),new(Today.AddDays(1),8),new(Today.AddDays(2),1)],
            IncomingOrders=[new("M1","PO1",1,"V1","Vendor","EA",10,0,Today.AddDays(1))]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),days[^1].Through,[],[],daily:true));
        var row=MaterialForecastCalculator.ProjectPurchaseOrder(original,days,Today,0);
        Assert.Equal(new[]{0m,10m,0m},row.Periods.Select(p=>p.OrderPlan));
        Assert.Equal(new[]{0m,10m,10m},row.Periods.Select(p=>p.BackOrder));
        Assert.Equal(new[]{1m,3m,2m},row.Periods.Select(p=>p.Forecast));
        Assert.All(row.Periods,p=>Assert.True(p.IsCovered));
        Assert.Equal(0,MaterialForecastCalculator.OrderQuantityThrough(original,days,Today,days[^1].From));
        Assert.Equal(new(Today.AddDays(1),7),MaterialForecastCalculator.FirstStockShortage(row,days));
        row=MaterialForecastCalculator.ProjectPurchaseOrder(original,days,Today,4);
        Assert.Equal(new[]{4m,10m,0m},row.Periods.Select(p=>p.OrderPlan));
        Assert.Equal(6,row.Periods[^1].Forecast);Assert.Equal(5,row.CurrentQty);
        Assert.Equal(13,row.Periods.Sum(p=>p.Required));
    }

    [Fact]
    public void Overdue_PO_is_in_the_first_order_plan_cell_and_receipts_are_not_counted_again_as_backorders()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(1));
        var data=Material(stock:3) with{Daily=[new(Today,3),new(Today.AddDays(1),3)],IncomingOrders=[
            new("M1","OLD",1,"V1","Vendor","EA",8,3,Today.AddDays(-1)),
            new("M1","WAY",1,"V1","Vendor","EA",5,0,Today.AddDays(1),5)]};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),days[^1].Through,[],[],daily:true));
        var row=MaterialForecastCalculator.ProjectPurchaseOrder(original,days,Today,0);
        Assert.Equal(new[]{5m,0m},row.Periods.Select(p=>p.OrderPlan));
        Assert.All(row.Periods,p=>Assert.Equal(5,p.BackOrder));
        Assert.Equal(5,row.Periods[1].InTransit);Assert.Equal(7,row.Periods[1].Forecast);
        Assert.Null(MaterialForecastCalculator.FirstStockShortage(row,days));
    }

    [Fact]
    public void Warning_backgrounds_start_at_the_negative_cell_and_do_not_color_other_metrics()
    {
        var material=new MaterialForecastCalculator.Material(Material(),[],[
            new(1,0,0,2,2),new(1,0,0,-1,-1),new(1,0,0,3,3)],0,0,0,0);
        var forecast=new MaterialForecastCalculator.DisplayRow(material,MaterialForecastCalculator.Metric.Forecast);
        var shortage=new MaterialForecastCalculator.DisplayRow(material,MaterialForecastCalculator.Metric.Shortage);
        Assert.Equal("material-forecast-date",forecast.CellClass(0,true));
        Assert.Contains("forecast-negative",forecast.CellClass(1,true));
        Assert.Equal("material-forecast-date",forecast.CellClass(2,true));
        Assert.Equal("material-forecast-date",shortage.CellClass(0,true));
        Assert.Contains("shortage-negative",shortage.CellClass(1,true));
        Assert.Contains("shortage-negative",shortage.CellClass(2,true));
        Assert.Equal("material-forecast-date",new MaterialForecastCalculator.DisplayRow(material,MaterialForecastCalculator.Metric.OnTheWay).CellClass(1,true));
    }

    [Fact]
    public void Planned_coverage_overrides_warnings_in_every_expanded_metric_and_in_collapsed_requirements()
    {
        var days=MaterialForecastCalculator.Days(Today,Today.AddDays(3));
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(Material(stock:0) with{
            Daily=days.Select(d=>new PurchasePlanCalculator.DailyDemand(d.From,10)).ToList()}),days[^1].Through,[],[],daily:true));
        var projected=MaterialForecastCalculator.Project(original,days,Today,new Dictionary<DateTime,decimal>{{Today,30}});
        foreach(var metric in Enum.GetValues<MaterialForecastCalculator.Metric>())
        {
            var row=new MaterialForecastCalculator.DisplayRow(projected,metric);
            for(var i=0;i<3;i++)Assert.Equal("material-forecast-date material-forecast-covered-expanded",row.CellClass(i,true));
            Assert.DoesNotContain("covered",row.CellClass(3,true));
        }
        var collapsed=new MaterialForecastCalculator.DisplayRow(projected,MaterialForecastCalculator.Metric.Requirements);
        Assert.Equal("material-forecast-date material-forecast-covered",collapsed.CellClass(0,false));
    }

    [Fact]
    public void Past_shortages_do_not_start_the_current_red_range()
    {
        var material=new MaterialForecastCalculator.Material(Material(),[],[
            new(1,0,0,-2,-2){IsPast=true},new(1,0,0,2,2)],0,0,0,0);
        var row=new MaterialForecastCalculator.DisplayRow(material,MaterialForecastCalculator.Metric.Shortage);
        Assert.Equal("material-forecast-past",row.CellClass(0,true));
        Assert.Equal("material-forecast-date",row.CellClass(1,true));
    }

    [Fact]
    public void Later_plans_do_not_cover_earlier_shortages_and_multiple_dates_roll_forward()
    {
        var end=Today.AddDays(3);var days=MaterialForecastCalculator.Days(Today,end);
        var data=Material(stock:0) with{Daily=days.Select(d=>new PurchasePlanCalculator.DailyDemand(d.From,10)).ToList()};
        var original=Assert.Single(MaterialForecastCalculator.Build(Plan(data),end,[],[],daily:true));
        var plans=new Dictionary<DateTime,decimal>{{Today.AddDays(1),30},{Today.AddDays(3),10}};
        var row=MaterialForecastCalculator.Project(original,days,Today,plans);
        Assert.Equal(new[]{-10m,10m,0m,0m},row.Periods.Select(p=>p.StockBalance));
        Assert.Equal(new[]{false,true,true,true},row.Periods.Select(p=>p.IsCovered));
        Assert.Null(MaterialForecastCalculator.CoveredThrough(row,days,Today));
        Assert.Equal(end,MaterialForecastCalculator.CoveredThrough(row,days,Today.AddDays(1)));
        Assert.Equal(40,row.Periods.Sum(p=>p.OrderPlan));Assert.Equal(0,row.CurrentQty);
    }
}
