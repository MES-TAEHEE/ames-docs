using AMES.Data.Repositories;
using AMES.Web.Services;
using Xunit;
using Forecast=AMES.Web.Services.MaterialForecastCalculator;

namespace AMES.Data.Tests;

public sealed class PurchaseCalendarTests
{
    [Fact]
    public void Expanding_month_and_week_preserves_every_date_once_in_order()
    {
        var days=Forecast.Days(new(2026,12,2),new(2027,2,28));
        var expanded=new HashSet<string>();
        var months=Forecast.CalendarColumns(days,2,expanded);
        Assert.Equal(3,months.Count);
        expanded.Add(months[0].Key);
        var weeks=Forecast.CalendarColumns(days,2,expanded);
        Assert.Equal(1,weeks[0].Level);
        expanded.Add(weeks[0].Key);
        var columns=Forecast.CalendarColumns(days,2,expanded);
        Assert.Equal(0,columns[0].Level);
        Assert.Equal(new[]{2,1},columns[0].Parents.Select(p=>p.Level));
        Assert.Equal(Enumerable.Range(0,days.Count),columns.SelectMany(c=>Enumerable.Range(c.Start,c.End-c.Start+1)));
        Assert.Equal(2,columns.Count(c=>c.Level==2));
        Assert.All(Forecast.CalendarColumns(days,0,expanded),c=>Assert.Equal(c.Start,c.End));
        Assert.Empty(Forecast.CalendarColumns([],1,expanded));
        Forecast.CollapseCalendar(columns[0].Parents[1],expanded);
        Assert.Equal(1,Forecast.CalendarColumns(days,2,expanded)[0].Level);
        Forecast.CollapseCalendar(months[0],expanded);
        Assert.Empty(expanded);
        Assert.Equal(3,Forecast.CalendarColumns(days,2,expanded).Count);
    }

    [Fact]
    public void Totals_sum_flows_but_never_sum_cumulative_backorders_or_forecast_balances()
    {
        var row=Material([
            new(10,2,0,-3,2){BackOrder=5,OrderPlan=5},
            new(20,30,0,7,17){BackOrder=10,OrderPlan=5}]);
        var column=new Forecast.CalendarColumn(0,1,1);
        Assert.Equal(30,Forecast.CalendarValue(row,Forecast.Metric.Requirements,column));
        Assert.Equal(32,Forecast.CalendarValue(row,Forecast.Metric.OnTheWay,column));
        Assert.Equal(10,Forecast.CalendarValue(row,Forecast.Metric.BackOrder,column));
        Assert.Equal(17,Forecast.CalendarValue(row,Forecast.Metric.Forecast,column));
        Assert.Equal(-3,Forecast.CalendarValue(row,Forecast.Metric.Shortage,column));
        Assert.Equal(10,Forecast.CalendarValue(row,Forecast.Metric.OrderPlan,column));
    }

    [Fact]
    public void Summary_retains_intermediate_deficits_and_only_marks_fully_covered_periods_green()
    {
        var row=Material([new(10,0,0,-10,-5),new(0,20,0,10,15){IsCovered=true}]);
        var column=new Forecast.CalendarColumn(0,1,1);
        Assert.Equal("shortage",Forecast.CalendarState(row,Forecast.Metric.Shortage,column));
        Assert.Equal("forecast",Forecast.CalendarState(row,Forecast.Metric.Forecast,column));
        var covered=row with{Periods=row.Periods.Select(p=>p with{IsCovered=true}).ToList()};
        Assert.Equal("covered",Forecast.CalendarState(covered,Forecast.Metric.Forecast,column));
        var past=row with{Periods=row.Periods.Select(p=>p with{IsPast=true}).ToList()};
        Assert.Equal("past",Forecast.CalendarState(past,Forecast.Metric.Shortage,column));
        Assert.False(Forecast.CalendarCovered(row,column));
        var coveredByPo=row with{Periods=[new(10,0,0,-10,0){BackOrder=10},new(0,20,0,10,20)]};
        Assert.True(Forecast.CalendarCovered(coveredByPo,column));
    }

    [Fact]
    public void Brief_reports_the_shortage_with_a_minus_sign_or_the_period_end_balance()
    {
        var column=new Forecast.CalendarColumn(0,1,1);
        var row=Material([new(10,0,0,-10,-0.25m),new(0,20,0,10,15)]);
        Assert.Equal(-0.25m,Forecast.CalendarBriefBalance(row,column));
        var sufficient=row with{Periods=[new(10,20,0,10,10),new(0,5,0,15,15)]};
        Assert.Equal(15,Forecast.CalendarBriefBalance(sufficient,column));
    }

    [Fact]
    public void Selecting_a_collapsed_month_covers_all_daily_demand_through_its_last_date()
    {
        var days=Forecast.Days(new(2026,12,2),new(2027,2,28));
        var row=Material(days.Select(_=>new Forecast.Period(10,0,0,0,0)).ToList());
        var month=Forecast.CalendarColumns(days,2,new HashSet<string>())[0];
        Assert.Equal(new DateTime(2026,12,31),days[month.End].Through);
        Assert.Equal(300,Forecast.CalendarValue(row,Forecast.Metric.Requirements,month));
        Assert.Equal(300,Forecast.OrderQuantityThrough(row,days,days[0].From,days[month.End].Through));
        var projected=Forecast.ProjectPurchaseOrder(row,days,days[0].From,300);
        Assert.True(Forecast.CalendarCovered(projected,month));
        Assert.False(Forecast.CalendarCovered(projected,Forecast.CalendarColumns(days,2,new HashSet<string>())[1]));
    }

    static Forecast.Material Material(List<Forecast.Period> periods)=>new(
        new ScmRepository.PurchasePlanMaterial("TEST","Material","EA",0,0,0,0,0,true),[],periods,0,0,0,0);
}
