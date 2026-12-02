using AMES.Web.Services;
using Xunit;
using Forecast=AMES.Web.Services.MaterialForecastCalculator;

namespace AMES.Data.Tests;

public sealed class PurchasePlanViewportTests
{
    [Fact]
    public void Row_windows_handle_expanded_heights_and_reach_last_material()
    {
        double[] offsets=[0,116,432,548,664,980,1096];
        Assert.Equal(new(1,4),PurchasePlanViewport.Rows(offsets,130,430,0));
        Assert.Equal(new(0,6),PurchasePlanViewport.Rows(offsets,130,430));
        Assert.Equal(new(4,6),PurchasePlanViewport.Rows(offsets,950,480,0));
        Assert.Equal(new(0,0),PurchasePlanViewport.Rows([0],0,480));
        Assert.Equal(new(0,1),PurchasePlanViewport.Rows([0,316],0,480));
    }
    [Fact]
    public void Date_windows_are_bounded_and_keep_the_full_logical_scroll_width()
    {
        var first=PurchasePlanViewport.Columns(89,0,660,90);
        var last=PurchasePlanViewport.Columns(89,89*90-660,660,90);
        Assert.Equal(0,first.Start);Assert.InRange(first.End,8,10);Assert.Equal(89,last.End);
        Assert.Equal(89*90,last.Start*90+(last.End-last.Start)*90+(89-last.End)*90);
        Assert.Equal(new(0,3),PurchasePlanViewport.Columns(3,0,660,200));
        Assert.Equal(new(0,0),PurchasePlanViewport.Columns(0,0,660,90));
    }
    [Fact]
    public void Prefix_totals_match_future_only_formulas_at_every_date()
    {
        var material=new Forecast.Material(new("M","Material","EA",0,0,0,0,0,true),[],
            [new(100,50,0,0,0){IsPast=true},new(10,2,0,0,0),new(20,3,0,0,0)],0,0,0,0);
        var prefix=Forecast.PrefixTotals.Build(material);
        for(var i=0;i<material.Periods.Count;i++)
        {
            Assert.Equal(material.Periods.Take(i+1).Where(p=>!p.IsPast).Sum(p=>p.Required),prefix.Required[i+1]);
            Assert.Equal(material.Periods.Take(i+1).Where(p=>!p.IsPast).Sum(p=>p.InTransit),prefix.InTransit[i+1]);
        }
    }
}
