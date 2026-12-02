using AMES.Data.Repositories;

namespace AMES.Web.Services;

public static class MaterialForecastCalculator
{
    public sealed record Week(DateTime From,DateTime Through);
    public sealed record Period(decimal Required,decimal InTransit,decimal OpenPo,decimal StockBalance,decimal Forecast)
    {
        public decimal ConfirmedRequired {get;init;}
        public decimal BackOrder {get;init;}
        public decimal OrderPlan {get;init;}
        public bool IsPast {get;init;}
        public bool IsCovered {get;init;}
    }
    public sealed record Supplier(string Code,string Name);
    public sealed record Material(ScmRepository.PurchasePlanMaterial Data,List<Supplier> Suppliers,List<Period> Periods,
        decimal OpenPo,decimal InTransit,decimal Unscheduled,int UnitMismatches)
    {
        public Supplier? GroupSupplier {get;init;}
        public decimal TransitBeforePeriod {get;init;}
        public decimal TransitWithoutDate {get;init;}
        public string SupplierKey=>GroupSupplier is {} supplier?$"{supplier.Code} · {supplier.Name}":string.Join(" / ",Suppliers.Select(s=>$"{s.Code} · {s.Name}"));
        public string CarType=>string.IsNullOrWhiteSpace(Data.CarType)?"Unassigned":Data.CarType;
        public decimal CurrentQty=>Math.Max(0,Data.StockQty);
        public bool HasStockShortage=>Periods.Any(p=>!p.IsPast && p.StockBalance<0);
        public bool IsShort=>Periods.Any(p=>!p.IsPast && p.Forecast<0);
        public decimal Required=>Periods.Sum(p=>p.Required);
        public DateTime? FirstShortage(IReadOnlyList<Week> weeks)
        {
            var index=Periods.FindIndex(p=>!p.IsPast && p.Forecast<0);
            return index<0?null:weeks[index].From;
        }
    }
    public sealed record PrefixTotals(decimal[] Required,decimal[] InTransit)
    {
        public static PrefixTotals Build(Material material)
        {
            var required=new decimal[material.Periods.Count+1];var transit=new decimal[required.Length];
            for(var i=0;i<material.Periods.Count;i++)
            {
                var p=material.Periods[i];required[i+1]=required[i]+(p.IsPast?0:p.Required);
                transit[i+1]=transit[i]+(p.IsPast?0:p.InTransit);
            }
            return new(required,transit);
        }
    }
    public sealed record Coverage(decimal Required,decimal Shortage);
    public enum Metric { Requirements, OnTheWay, BackOrder, Forecast, Shortage, OrderPlan }
    public sealed record CalendarColumn(int Start,int End,int Level)
    {
        public string Key=>$"{Level}:{Start}";
        public IReadOnlyList<CalendarColumn> Parents {get;init;}=[];
    }
    public static List<CalendarColumn> CalendarColumns(IReadOnlyList<Week> days,int level,IReadOnlySet<string> expanded)
    {
        if(level is <0 or >2)throw new ArgumentOutOfRangeException(nameof(level));
        var columns=new List<CalendarColumn>();
        void Add(int start,int end,int depth,IReadOnlyList<CalendarColumn> parents)
        {
            for(var i=start;i<=end;)
            {
                var last=i;
                while(last<end && depth>0 && (depth==2
                    ?days[last+1].From.Year==days[i].From.Year && days[last+1].From.Month==days[i].From.Month
                    :days[last+1].From.AddDays(-((int)days[last+1].From.DayOfWeek+6)%7)==days[i].From.AddDays(-((int)days[i].From.DayOfWeek+6)%7)))last++;
                var column=new CalendarColumn(i,last,depth);
                if(depth>0 && expanded.Contains(column.Key))Add(i,last,depth-1,[..parents,column]);else columns.Add(column with{Parents=parents});
                i=last+1;
            }
        }
        if(days.Count>0)Add(0,days.Count-1,level,[]);
        return columns;
    }
    public static void CollapseCalendar(CalendarColumn column,ISet<string> expanded)
    {
        // Clear descendants too, so reopening a month starts with its weeks again.
        foreach(var key in expanded.ToList())
        {
            var parts=key.Split(':');
            if(parts.Length==2 && int.TryParse(parts[0],out var level) && int.TryParse(parts[1],out var start)
                && level<=column.Level && start>=column.Start && start<=column.End)expanded.Remove(key);
        }
    }
    public static bool CalendarCovered(Material material,CalendarColumn column)
        =>CalendarBriefBalance(material,column)>=0;
    public static decimal CalendarBriefBalance(Material material,CalendarColumn column)
        =>material.Periods.Skip(column.Start).Take(column.End-column.Start+1)
            .Where(p=>!p.IsPast && p.Forecast<0).Select(p=>p.Forecast).DefaultIfEmpty(material.Periods[column.End].Forecast).Min();
    public static decimal CalendarValue(Material material,Metric metric,CalendarColumn column)
    {
        var periods=material.Periods.Skip(column.Start).Take(column.End-column.Start+1);
        return metric switch
        {
            Metric.Requirements=>periods.Sum(p=>p.Required),Metric.OnTheWay=>periods.Sum(p=>p.InTransit),
            Metric.OrderPlan=>periods.Sum(p=>p.OrderPlan),Metric.BackOrder=>material.Periods[column.End].BackOrder,
            Metric.Forecast=>material.Periods[column.End].Forecast,_=>periods.Min(p=>Math.Min(0,p.StockBalance))
        };
    }
    public static string CalendarState(Material material,Metric? metric,CalendarColumn column)
    {
        var periods=material.Periods.Skip(column.Start).Take(column.End-column.Start+1).Where(p=>!p.IsPast).ToList();
        if(periods.Count==0)return "past";
        if(periods.All(p=>p.IsCovered))return "covered";
        // Preserve an earlier deficit even when a later arrival restores the period-end balance.
        if(metric==Metric.Shortage && periods.Any(p=>!p.IsCovered && p.StockBalance<0))return "shortage";
        if(metric==Metric.Forecast && periods.Any(p=>!p.IsCovered && p.Forecast<0))return "forecast";
        return "neutral";
    }
    public sealed record DisplayRow(Material Material,Metric Metric)
    {
        public string SupplierKey=>Material.SupplierKey;
        public string CarType=>Material.CarType;
        public string Key=>$"{SupplierKey}\0{Material.Data.ItemNo}\0{Metric}";
        public decimal Value(int index)=>Metric switch
        {
            Metric.Requirements=>Material.Periods[index].Required,
            Metric.OnTheWay=>Material.Periods[index].InTransit,
            Metric.BackOrder=>Material.Periods[index].BackOrder,
            Metric.Forecast=>Material.Periods[index].Forecast,
            Metric.OrderPlan=>Material.Periods[index].OrderPlan,
            _=>Math.Min(0,Material.Periods[index].StockBalance)
        };
        public bool HasValue(int index)=>!Material.Periods[index].IsPast || Metric is Metric.Requirements or Metric.OnTheWay or Metric.BackOrder;
        public string CellClass(int index,bool expanded)
        {
            var period=Material.Periods[index];
            if(period.IsPast)return "material-forecast-past";
            if(period.IsCovered)return expanded?"material-forecast-date material-forecast-covered-expanded":"material-forecast-date material-forecast-covered";
            if(Metric==Metric.Forecast && period.Forecast<0)return "material-forecast-date material-forecast-forecast-negative";
            if(Metric==Metric.Shortage && Material.Periods.Take(index+1).Any(p=>!p.IsPast && p.StockBalance<0))return "material-forecast-date material-forecast-shortage-negative";
            return "material-forecast-date";
        }
    }
    public static IEnumerable<DisplayRow> DisplayRows(IEnumerable<Material> materials,IReadOnlySet<string> expanded)
        =>materials.SelectMany(m=>(expanded.Contains(m.Data.ItemNo)?Enum.GetValues<Metric>():[Metric.Requirements]).Select(metric=>new DisplayRow(m,metric)));
    public static Coverage Through(Material material,IReadOnlyList<Week> periods,DateTime through)
    {
        var index=periods.ToList().FindLastIndex(p=>p.Through<=through.Date);
        return index<0?new(0,0):new(material.Periods.Take(index+1).Where(p=>!p.IsPast).Sum(p=>p.Required),Math.Max(0,-material.Periods[index].StockBalance));
    }

    public static Material Project(Material original,IReadOnlyList<Week> days,DateTime today,IReadOnlyDictionary<DateTime,decimal>? orderPlans=null)
    {
        orderPlans??=new Dictionary<DateTime,decimal>();
        foreach(var (date,qty) in orderPlans)
        {
            if(date!=date.Date || date<today.Date || !days.Any(d=>date>=d.From && date<=d.Through)
                || qty is <0 or >999999999.999999m || decimal.Round(qty,6)!=qty)
                throw new ArgumentOutOfRangeException(nameof(orderPlans));
        }
        decimal balance=original.CurrentQty,planned=0;
        var periods=new List<Period>();
        for(var i=0;i<days.Count;i++)
        {
            var p=original.Periods[i];var past=days[i].Through<today.Date;
            if(past){periods.Add(p with{IsPast=true});continue;}
            var order=orderPlans.Where(o=>o.Key>=days[i].From && o.Key<=days[i].Through).Sum(o=>o.Value);
            planned+=order;
            balance+=p.InTransit+order-p.Required;
            // BackOrder is already cumulative. Add it once to the current balance, never once per prior date.
            var forecast=balance+p.BackOrder;
            periods.Add(p with{StockBalance=balance,Forecast=forecast,OrderPlan=order,IsPast=false,
                IsCovered=planned>0 && balance>=0 && forecast>=0});
        }
        return original with{Periods=periods};
    }

    public static DateTime? CoveredThrough(Material material,IReadOnlyList<Week> days,DateTime from)
    {
        DateTime? end=null;
        for(var i=0;i<days.Count;i++)
        {
            if(days[i].Through<from.Date)continue;
            if(!material.Periods[i].IsCovered)break;
            end=days[i].Through;
        }
        return end;
    }

    public static decimal OrderQuantityThrough(Material original,IReadOnlyList<Week> days,DateTime today,DateTime through)
    {
        if(through.Date<today.Date || !days.Any(d=>through.Date>=d.From && through.Date<=d.Through))
            throw new ArgumentOutOfRangeException(nameof(through));
        var baseline=Project(original,days,today);
        // Cover every day through the selected date, even if a later arrival clears an earlier deficit.
        return baseline.Periods.Where((p,i)=>!p.IsPast && days[i].From<=through.Date)
            .Select(p=>Math.Max(0,-p.Forecast)).DefaultIfEmpty(0).Max();
    }

    public static Material ProjectPurchaseOrder(Material original,IReadOnlyList<Week> days,DateTime today,decimal quantity)
    {
        var projected=Project(original,days,today,new Dictionary<DateTime,decimal>{{today.Date,quantity}});
        decimal previous=0,incoming=0;
        return projected with{Periods=projected.Periods.Select(p=>
        {
            if(p.IsPast)return p;
            // Existing unshipped POs appear once in Order Plan; BackOrder already holds their cumulative quantity.
            var existing=Math.Max(0,p.BackOrder-previous);previous=p.BackOrder;incoming+=p.InTransit;
            return p with{OrderPlan=p.OrderPlan+existing,IsCovered=original.CurrentQty+quantity+incoming+p.BackOrder>0 && p.Forecast>=0};
        }).ToList()};
    }

    public sealed record StockShortage(DateTime Date,decimal Quantity);
    public static StockShortage? FirstStockShortage(Material material,IReadOnlyList<Week> days)
    {
        var index=material.Periods.FindIndex(p=>!p.IsPast && p.StockBalance<0);
        return index<0?null:new(days[index].From,-material.Periods[index].StockBalance);
    }

    public static List<Material> BySupplier(IEnumerable<Material> materials)=>materials.SelectMany(m=>m.Suppliers.Count==0
        ?new[]{m}:m.Suppliers.Select(s=>m with{GroupSupplier=s})).ToList();

    public static List<Week> Days(DateTime from,DateTime through)
    {
        _=Weeks(from,through);
        return Enumerable.Range(0,(through.Date-from.Date).Days+1).Select(i=>new Week(from.Date.AddDays(i),from.Date.AddDays(i))).ToList();
    }

    public static List<Week> Weeks(DateTime from,DateTime through)
    {
        from=from.Date;through=through.Date;
        if(through<from || through>from.AddDays(363))throw new ArgumentOutOfRangeException(nameof(through));
        var result=new List<Week>();
        for(var date=from;date<=through;)
        {
            var sunday=date.AddDays((7-(int)date.DayOfWeek)%7);
            var end=sunday<through?sunday:through;
            result.Add(new(date,end));date=end.AddDays(1);
        }
        return result;
    }

    public static List<Material> Build(ScmRepository.PurchasePlan plan,DateTime through,
        IEnumerable<ScmRepository.ItemVendorRow> links,IEnumerable<ScmRepository.ForecastReceipt> receipts,bool daily=false)
    {
        var weeks=daily?Days(plan.From,through):Weeks(plan.From,through);
        var suppliers=links.Where(l=>l.VendorActive).ToLookup(l=>l.ItemNo,StringComparer.OrdinalIgnoreCase);
        var deliveryLookup=receipts.ToLookup(r=>Key(r.ItemNo,r.Number,r.Line,r.Vendor),StringComparer.OrdinalIgnoreCase);
        var result=new List<Material>();
        foreach(var material in plan.Materials.Where(m=>m.Purchasable || m.RequiredQty>0))
        {
            var scheduled=new List<(DateTime Date,decimal Transit,decimal Open)>();
            var pendingOrders=new List<(DateTime? Placed,decimal Qty)>();
            decimal open=0,transit=0,unscheduled=0,transitBeforePeriod=0,transitWithoutDate=0;var mismatches=0;
            foreach(var order in material.IncomingOrders.Where(o=>o.Remaining>0))
            {
                if(!TryQuantity(1,order.Unit,material.Unit,out var factor)){mismatches++;continue;}
                open+=order.Unshipped*factor;transit+=order.InTransit*factor;
                // Purchase plans are committed on issue, while delivery arrivals retain their due dates.
                var placed=order.OrderDate??order.Due;
                pendingOrders.Add((placed?.Date,order.Unshipped*factor));
                Add(placed,0,order.Unshipped*factor);
                var remaining=order.InTransit;
                foreach(var receipt in deliveryLookup[Key(order.ItemNo,order.Number,order.Line,order.Vendor)].OrderBy(r=>r.Date))
                {
                    var qty=Math.Min(remaining,Math.Max(0,receipt.Quantity));remaining-=qty;
                    Add(receipt.Date,qty*factor,0);
                }
                // Legacy shipped POs may have no DLN; retain their outstanding quantity at the PO due date.
                if(remaining>0)Add(order.Due,remaining*factor,0);
            }
            var periods=new List<Period>();var balance=material.StockQty;var forecast=material.StockQty;
            foreach(var week in weeks)
            {
                var required=material.Daily.Where(d=>d.Date.Date>=week.From && d.Date.Date<=week.Through).Sum(d=>d.RequiredQty);
                var arrivals=scheduled.Where(d=>d.Date>=week.From && d.Date<=week.Through).ToList();
                var incoming=arrivals.Sum(d=>d.Transit);var pending=arrivals.Sum(d=>d.Open);
                balance+=incoming-required;forecast+=incoming+pending-required;
                var confirmed=material.RequirementSources.Where(s=>s.Date.Date>=week.From && s.Date.Date<=week.Through
                    && s.Source is PpRepository.EffectiveSourcePo or PpRepository.EffectiveSourceDailyPo).Sum(s=>s.RequiredQty);
                periods.Add(new(required,incoming,pending,balance,forecast){ConfirmedRequired=confirmed,
                    BackOrder=pendingOrders.Where(o=>o.Placed is null || o.Placed<=week.Through).Sum(o=>o.Qty)});
            }
            var vendors=suppliers[material.ItemNo].Select(l=>new Supplier(l.VendorID,l.VendorName)).DistinctBy(v=>v.Code,StringComparer.OrdinalIgnoreCase).ToList();
            vendors=vendors.OrderBy(v=>v.Code,StringComparer.OrdinalIgnoreCase).ToList();
            result.Add(new(material,vendors,periods,open,transit,unscheduled,mismatches)
                {TransitBeforePeriod=transitBeforePeriod,TransitWithoutDate=transitWithoutDate});

            void Add(DateTime? date,decimal arriving,decimal pending)
            {
                // Keep outstanding late/undated shipments visible without pretending they arrived today.
                if(date is null){unscheduled+=arriving+pending;transitWithoutDate+=arriving;return;}
                if(date.Value.Date<plan.From.Date){unscheduled+=arriving+pending;transitBeforePeriod+=arriving;return;}
                scheduled.Add((date.Value.Date,arriving,pending));
            }
        }
        return result.OrderBy(m=>m.SupplierKey,StringComparer.OrdinalIgnoreCase).ThenBy(m=>m.Data.ItemNo,StringComparer.OrdinalIgnoreCase).ToList();
    }
    static string Key(string item,string number,int line,string vendor)=>$"{item}\0{number}\0{line}\0{vendor}";
    public static bool TryQuantity(decimal value,string from,string to,out decimal quantity)
    {
        static string Unit(string text)=>text.Trim().ToUpperInvariant() switch{"SHT" or "SHEET"=>"SH",var unit=>unit};
        from=Unit(from);to=Unit(to);quantity=value;
        if(from==to)return true;
        if(from=="G" && to=="KG"){quantity=value/1000;return true;}
        if(from=="KG" && to=="G"){quantity=value*1000;return true;}
        return false;
    }
}
