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
        IReadOnlyDictionary<string,MrpCalculator.Supply> stock,IReadOnlyDictionary<string,int> weeks,DateTime today,
        IReadOnlyDictionary<string,DateTime>? through=null)
    {
        var demand=orders.Where(o=>o.Quantity>0 && o.DueDate>=today.Date
                && o.DueDate.Date<=CoverageThrough(o.ItemNo,weeks,today,through))
            .Select(o=>new MrpCalculator.Demand(o.SoId,o.ItemNo,o.Quantity,o.DueDate));
        // Purchase planning uses the requested stock-only formula, independent of WO MRP snapshots and open POs.
        var supply=stock.ToDictionary(p=>p.Key,p=>p.Value with{OnOrder=0},StringComparer.OrdinalIgnoreCase);
        return MrpCalculator.Explode(demand,bom,supply,today.Date);
    }

    public static DateTime CoverageThrough(string item,IReadOnlyDictionary<string,int> weeks,DateTime today,
        IReadOnlyDictionary<string,DateTime>? through=null)=>through is not null && through.TryGetValue(item,out var date)
            ?date.Date:today.Date.AddDays(7*weeks.GetValueOrDefault(item,1)-1);

    public static List<Demand> ApplyQuantities(IEnumerable<Demand> orders,IReadOnlyDictionary<string,int> weeks,DateTime today,
        IReadOnlyDictionary<string,DateTime> through,IReadOnlyDictionary<string,decimal> quantities)
    {
        var result=orders.ToList();var nextId=Math.Min(0,result.Select(o=>o.SoId).DefaultIfEmpty(0).Min())-1;
        foreach(var (item,quantity) in quantities)
        {
            if(quantity<0)throw new ArgumentOutOfRangeException(nameof(quantities));
            var until=CoverageThrough(item,weeks,today,through);
            if(until<today.Date)continue;
            var selected=result.Where(o=>string.Equals(o.ItemNo,item,StringComparison.OrdinalIgnoreCase)
                &&o.Quantity>0&&o.DueDate.Date>=today.Date&&o.DueDate.Date<=until).OrderBy(o=>o.DueDate).ThenBy(o=>o.SoId).ToList();
            foreach(var demand in selected)result.Remove(demand);
            if(quantity==0)continue;
            if(selected.Count==0){result.Add(new(nextId--,item,quantity,today.Date));continue;}
            var total=selected.Sum(o=>o.Quantity);var remaining=quantity;
            for(var i=0;i<selected.Count;i++)
            {
                var allocated=i==selected.Count-1?remaining:Math.Min(remaining,decimal.Round(quantity*selected[i].Quantity/total,8));
                remaining-=allocated;
                if(allocated>0)result.Add(selected[i] with{Quantity=allocated});
            }
        }
        return result;
    }
}
