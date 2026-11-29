namespace AMES.Data.Services;

public static class PurchasePlanCalculator
{
    public sealed record Demand(int SoId,string ItemNo,decimal Quantity,DateTime DueDate,string CustomerId="");

    public sealed record DailyDemand(DateTime Date,decimal RequiredQty);
    public sealed record CoverageDay(DateTime Date,decimal RequiredQty,decimal CumulativeQty)
    {
        public decimal CoveredQty(decimal stock,decimal orderQuantity)=>Math.Min(RequiredQty,
            Math.Max(0,Math.Max(0,stock)+Math.Max(0,orderQuantity)-(CumulativeQty-RequiredQty)));
        public bool IsCovered(decimal stock,decimal orderQuantity)=>CumulativeQty<=Math.Max(0,stock)+Math.Max(0,orderQuantity);
    }

    public static List<CoverageDay> Coverage(IEnumerable<DailyDemand> demand,DateTime from,DateTime through)
    {
        var daily=demand.Where(d=>d.RequiredQty>0).GroupBy(d=>d.Date.Date).ToDictionary(g=>g.Key,g=>g.Sum(d=>d.RequiredQty));
        var cumulative=daily.Where(d=>d.Key<from.Date).Sum(d=>d.Value);
        var result=new List<CoverageDay>();
        for(var date=from.Date;date<=through.Date;date=date.AddDays(1))
        {
            var required=daily.GetValueOrDefault(date);cumulative+=required;
            result.Add(new(date,required,cumulative));
        }
        return result;
    }

    public static MrpCalculator.Result Calculate(IEnumerable<Demand> orders,IEnumerable<MrpCalculator.BomLine> bom,
        IReadOnlyDictionary<string,MrpCalculator.Supply> stock,IReadOnlyDictionary<string,int> weeks,DateTime today)
    {
        var demand=orders.Where(o=>o.Quantity>0 && o.DueDate>=today.Date
                && o.DueDate<today.Date.AddDays(7*weeks.GetValueOrDefault(o.ItemNo,3)))
            .Select(o=>new MrpCalculator.Demand(o.SoId,o.ItemNo,o.Quantity,o.DueDate));
        // Purchase planning uses the requested stock-only formula, independent of WO MRP snapshots and open POs.
        var supply=stock.ToDictionary(p=>p.Key,p=>p.Value with{OnOrder=0},StringComparer.OrdinalIgnoreCase);
        return MrpCalculator.Explode(demand,bom,supply,today.Date);
    }
}
