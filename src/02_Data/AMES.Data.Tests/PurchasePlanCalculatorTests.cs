using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class PurchasePlanCalculatorTests
{
    [Fact]
    public void Each_product_has_its_own_forward_window_and_shared_material_stock_is_deducted_once()
    {
        var today=new DateTime(2026,11,29);
        PurchasePlanCalculator.Demand D(int id,string part,int offset,decimal qty)=>new(id,part,qty,today.AddDays(offset));
        var orders=new[]{D(1,"A",0,10),D(2,"A",6,5),D(3,"A",7,100),D(4,"A",-1,100),D(5,"B",20,10),D(6,"B",21,100)};
        MrpCalculator.BomLine[] bom=[new("A","M",2,10),new("B","M",3,0)];
        var stock=new Dictionary<string,MrpCalculator.Supply>{{"M",new("M",12,500,null)}};
        var result=PurchasePlanCalculator.Calculate(orders,bom,stock,new Dictionary<string,int>{{"A",1},{"B",3}},today);
        var material=Assert.Single(result.Materials);
        Assert.Equal(63m,material.Required);
        Assert.Equal(12m,material.Stock);
        Assert.Equal(51m,material.Shortage);
        Assert.Equal(0m,material.OnOrder);
        Assert.Equal(new[]{1,2,5},material.Wos.Select(w=>w.WoId));
    }

    [Fact]
    public void Nested_BOM_uses_existing_MRP_logic_and_sufficient_stock_is_not_a_shortage()
    {
        var today=new DateTime(2026,11,29);
        var stock=new Dictionary<string,MrpCalculator.Supply>{{"M",new("M",100,0,null)}};
        var result=PurchasePlanCalculator.Calculate([new(1,"A",10,today)],[new("A","SUB",2,0),new("SUB","M",3,0)],stock,new Dictionary<string,int>(),today);
        var material=Assert.Single(result.Materials);
        Assert.Equal(60m,material.Required);
        Assert.Equal(-40m,material.Shortage);
        Assert.False(material.IsShort);
    }
    [Fact]
    public void Date_coverage_uses_cumulative_demand_and_reacts_to_entered_quantity_without_resetting_stock()
    {
        var from=new DateTime(2026,11,29);
        var days=PurchasePlanCalculator.Coverage([new(from.AddDays(1),8),new(from.AddDays(1),4),new(from.AddDays(3),6)],from,from.AddDays(4));
        Assert.Equal(5,days.Count);
        Assert.Equal(new decimal[]{0,12,12,18,18},days.Select(d=>d.CumulativeQty));
        Assert.Equal(new[]{true,true,true,false,false},days.Select(d=>d.IsCovered(5,7)));
        Assert.All(days,d=>Assert.True(d.IsCovered(5,13)));
        Assert.False(days[1].IsCovered(5,-50));
        Assert.Equal(12m,days[1].RequiredQty);
        Assert.Equal(0m,days[2].RequiredQty);
    }

    [Fact]
    public void Date_coverage_deducts_earlier_demand_when_showing_a_later_period()
    {
        var from=new DateTime(2026,12,1);
        var days=PurchasePlanCalculator.Coverage([new(from.AddDays(-1),10),new(from,5)],from,from);
        Assert.Equal(15m,Assert.Single(days).CumulativeQty);
        Assert.False(days[0].IsCovered(14,0));
        Assert.Empty(PurchasePlanCalculator.Coverage([],from,from.AddDays(-1)));
    }

    [Fact]
    public void Entered_quantity_covers_partial_last_day_and_does_not_change_daily_plan()
    {
        var from=new DateTime(2026,11,29);
        var days=PurchasePlanCalculator.Coverage([new(from,10),new(from.AddDays(1),10),new(from.AddDays(2),10)],from,from.AddDays(2));
        Assert.Equal(new decimal[]{10,5,0},days.Select(d=>d.CoveredQty(3,12)));
        Assert.Equal(new decimal[]{10,10,5},days.Select(d=>d.CoveredQty(3,22)));
        Assert.Equal(new decimal[]{0,0,0},days.Select(d=>d.CoveredQty(0,0)));
        Assert.All(days,d=>Assert.Equal(10m,d.RequiredQty));
        Assert.Equal(new decimal[]{10,20,30},days.Select(d=>d.CumulativeQty));
    }

}
