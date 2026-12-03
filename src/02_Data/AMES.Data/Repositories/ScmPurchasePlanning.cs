using System.Data;
using System.Text;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record PurchasePlanProduct(string ItemNo,string ItemName,int CoverageWeeks,decimal PlannedQty,DateTime Through)
    {
        public List<PurchasePlanComponent> Materials {get;init;}=[];
        public List<string> Customers {get;init;}=[];
        public List<PurchasePlanCalculator.DailyDemand> Daily {get;init;}=[];
        public List<PurchasePlanCalculator.DailyDemand> SupplyDaily {get;init;}=[];
        public decimal? CustomQuantity {get;init;}
        /// <summary>이 제품의 공급계획 줄(수주 번호·라인·고객·납기·미출하 잔량) — 납기 순(11-30).</summary>
        public List<PurchasePlanOrder> Orders {get;init;}=[];
    }
    public sealed record PurchasePlanOrder(int SoId,string SoNumber,int? SoLineNo,string CustomerId,DateTime DueDate,decimal Quantity);
    public sealed record PurchasePlanComponent(string ItemNo,decimal RequiredQty)
    {
        /// <summary>제품 1개당 원자재 소요(BOM 환산, 불량률 포함) — 화면에서 수량을 바꾸면 이것 × 수량으로 다시 센다.</summary>
        public decimal PerUnit {get;init;}
    }
    public sealed record PurchasePlanRequirementSource(string ProductNo,string CustomerId,int CoverageWeeks,DateTime Date,
        decimal PlannedQty,decimal RequiredQty)
    {
        public string Source {get;init;}=PpRepository.EffectiveSourcePo;
    }
    public sealed record PurchasePlanMaterial(string ItemNo,string ItemName,string Unit,decimal RequiredQty,decimal StockQty,
        decimal ShortageQty,decimal MinimumOrderQty,decimal UnitCost,bool Purchasable)
    {
        public List<PurchasePlanCalculator.DailyDemand> Daily {get;init;}=[];
        public List<PurchaseIncomingOrder> IncomingOrders {get;init;}=[];
        public List<PurchasePlanRequirementSource> RequirementSources {get;init;}=[];
        public bool IsResin {get;init;}
        public string CarType {get;init;}="";
    }
    public sealed record PurchaseIncomingOrder(string ItemNo,string Number,int Line,string Vendor,string VendorName,string Unit,
        decimal Ordered,decimal Received,DateTime? Due,decimal ShippedRemaining=0)
    {
        public DateTime? OrderDate {get;init;}
        public decimal Remaining=>Math.Max(0,Ordered-Received);
        public decimal InTransit=>Math.Min(Remaining,Math.Max(0,ShippedRemaining));
        public decimal Unshipped=>Math.Max(0,Remaining-InTransit);
        public decimal ReceivedQuantity=>Math.Max(0,Received);
    }
    public sealed record PurchaseIncomingQuantity(string Unit,decimal Unshipped,decimal InTransit,decimal Received);
    public static List<PurchaseIncomingQuantity> SummarizeIncomingOrders(IEnumerable<PurchaseIncomingOrder> orders)
        =>orders.GroupBy(p=>p.Unit.Trim().ToUpperInvariant() switch{"SHT" or "SHEET"=>"SH",var unit=>unit})
            .OrderBy(g=>g.Key,StringComparer.OrdinalIgnoreCase)
            .Select(g=>new PurchaseIncomingQuantity(g.Key,g.Sum(p=>p.Unshipped),g.Sum(p=>p.InTransit),g.Sum(p=>p.ReceivedQuantity))).ToList();
    internal const string PurchaseIncomingRowsSql="""
        SELECT P.ItemNo,P.PoNumber,CAST(COALESCE(P.PoLineNo,0) AS int),COALESCE(P.VendorID,''),COALESCE(V.VendorName,P.VendorID,''),
            COALESCE(P.UnitCode,''),P.OrderQty,COALESCE(P.ReceivedQty,0),P.DueDate,
            CASE WHEN S.ActiveCount=0 AND P.Status='Shipped' THEN P.OrderQty-COALESCE(P.ReceivedQty,0) ELSE COALESCE(S.Qty,0) END,P.PoID,P.OrderDate
        FROM dbo.WH_PurchaseOrder P LEFT JOIN dbo.MD_Vendor V ON V.VendorID=P.VendorID
        OUTER APPLY(SELECT COUNT(CASE WHEN D.Status<>'Cancelled' THEN 1 END) ActiveCount,
            SUM(CASE WHEN D.Status<>'Cancelled' AND (D.ShippedAt IS NOT NULL OR D.Status IN('Shipped','Received'))
                AND L.Quantity>L.ReceivedQty THEN L.Quantity-L.ReceivedQty ELSE 0 END) Qty
            FROM dbo.SCM_DeliveryLine L JOIN dbo.SCM_Delivery D ON D.DeliveryID=L.DeliveryID WHERE L.PoID=P.PoID) S
        WHERE NULLIF(LTRIM(RTRIM(P.PoNumber)),'') IS NOT NULL
          AND NULLIF(LTRIM(RTRIM(P.ItemNo)),'') IS NOT NULL
          AND P.Status IN('Open','Partial','Published','Shipped','PartiallyReceived','Received','Complete')
          AND P.OrderQty>0
        """;
    internal const string PurchaseIncomingSql=PurchaseIncomingRowsSql+" ORDER BY P.DueDate,P.PoNumber,P.PoLineNo;";
    public sealed record PurchasePlan(DateTime From,List<PurchasePlanProduct> Products,List<PurchasePlanMaterial> Materials,List<string> MissingBomItems)
    {
        public List<string> Customers {get;init;}=[];
    }

    public PurchasePlan GetPurchasePlan(DateTime today,string? customerId=null,DateTime? forecastThrough=null)
    {
        today=today.Date;
        if(forecastThrough is {} end && (end.Date<today || end.Date>today.AddDays(363)))
            throw new ArgumentOutOfRangeException(nameof(forecastThrough));
        var policies=ListPurchasePolicies().ToDictionary(p=>p.ItemNo,StringComparer.OrdinalIgnoreCase);
        using var c=factory.OpenConnection();
        var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var orders=new List<PurchasePlanCalculator.Demand>();
        var demandSources=new Dictionary<int,string>();
        var soInfo=new Dictionary<int,(string Number,int? Line)>();
        using(var cmd=new SqlCommand(forecastThrough.HasValue?"""
            SELECT DISTINCT S.ItemNo,COALESCE(I.ItemName,S.ItemNo)
            FROM dbo.PP_CustomerOrder S LEFT JOIN dbo.MD_Item I ON I.ItemNo=S.ItemNo
            WHERE S.RequestedDeliveryDate>=@Today AND S.RequestedDeliveryDate<DATEADD(week,52,@Today)
              AND S.OrderQty>ISNULL(S.ShippedQty,0)
              AND UPPER(LTRIM(RTRIM(COALESCE(S.Status,'')))) NOT IN('CANCELLED','CANCELED','CLOSED','COMPLETED','SHIPPED');
            """:"""
            SELECT S.SoID,S.ItemNo,COALESCE(I.ItemName,S.ItemNo),S.OrderQty-ISNULL(S.ShippedQty,0),S.RequestedDeliveryDate,COALESCE(S.CustomerID,''),COALESCE(S.SoNumber,''),S.SoLineNo
            FROM dbo.PP_CustomerOrder S LEFT JOIN dbo.MD_Item I ON I.ItemNo=S.ItemNo
            WHERE S.RequestedDeliveryDate>=@Today AND S.RequestedDeliveryDate<DATEADD(week,52,@Today)
              AND S.OrderQty>ISNULL(S.ShippedQty,0)
              AND UPPER(LTRIM(RTRIM(COALESCE(S.Status,'')))) NOT IN('CANCELLED','CANCELED','CLOSED','COMPLETED','SHIPPED')
            ORDER BY S.ItemNo,S.RequestedDeliveryDate,S.SoID;
            """,c))
        {
            cmd.Parameters.Add("@Today",SqlDbType.Date).Value=today;
            using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                if(forecastThrough.HasValue)names[r.GetString(0)]=r.GetString(1);
                else
                {
                    names[r.GetString(1)]=r.GetString(2);orders.Add(new(r.GetInt32(0),r.GetString(1),r.GetDecimal(3),r.GetDateTime(4),r.GetString(5)));
                    soInfo[r.GetInt32(0)]=(r.GetString(6),r.IsDBNull(7)?null:r.GetInt32(7));
                }
            }
        }
        if(forecastThrough is {} sourceEnd)
        {
            // Match PP forecast: customer PO > daily customer PO > daily forecast, once per customer/product/date.
            var effective=new PpRepository(factory).ListEffectiveDaily(customerId,DateOnly.FromDateTime(today),DateOnly.FromDateTime(sourceEnd));
            orders=[];
            foreach(var row in effective)
            {
                var id=-(orders.Count+1);
                orders.Add(new(id,row.ItemNo,row.Qty,row.PlanDate.ToDateTime(TimeOnly.MinValue),row.CustomerId));
                demandSources[id]=row.Source;
                names[row.ItemNo]=row.ItemName??row.ItemNo;
            }
        }
        var bom=new List<MrpCalculator.BomLine>();
        using(var cmd=new SqlCommand(PpRepository.EffectiveBomSql,c))
        {
            cmd.Parameters.Add("@Today",SqlDbType.Date).Value=today;
            using var r=cmd.ExecuteReader();while(r.Read())bom.Add(new(r.GetString(0),r.GetString(1),r.GetDecimal(2),r.GetDecimal(3)));
        }
        var masterMinimum=HasItemPurchaseMinimum(c);
        var metadata=new Dictionary<string,(string Name,string Unit,decimal Cost,bool Active,bool Resin,decimal Minimum,string CarType)>(StringComparer.OrdinalIgnoreCase);
        var stocks=new Dictionary<string,MrpCalculator.Supply>(StringComparer.OrdinalIgnoreCase);
        using(var cmd=new SqlCommand($"""
            WITH Stock AS(
                SELECT W.PartNo,SUM(W.Qty) Qty FROM dbo.WH_Inventory W
                WHERE W.Qty>0 AND W.PartNo IS NOT NULL
                  AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=W.LotNo AND R.Status IN('Open','Inspecting'))
                GROUP BY W.PartNo)
            SELECT I.ItemNo,I.ItemName,I.DefaultUOM,ISNULL(I.UnitCost,0),
                CASE WHEN I.ItemType='MATERIAL' AND ISNULL(I.ActiveFlag,1)=1 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END,
                COALESCE(S.Qty,0),COALESCE(I.ItemType,''),ISNULL(I.ActiveFlag,1),COALESCE(I.ItemCategory,''),
                {(masterMinimum?"I.PoMinStock":"CAST(0 AS decimal(21,6))")},COALESCE(I.CarType,'')
            FROM dbo.MD_Item I LEFT JOIN Stock S ON S.PartNo COLLATE DATABASE_DEFAULT=I.ItemNo COLLATE DATABASE_DEFAULT;
            """,c))
        {
            using var r=cmd.ExecuteReader();while(r.Read())
            {
                var item=r.GetString(0);metadata[item]=(r.GetString(1),r.IsDBNull(2)?"":r.GetString(2),r.GetDecimal(3),r.GetBoolean(4),string.Equals(r.GetString(8),"RESIN",StringComparison.OrdinalIgnoreCase),r.GetDecimal(9),r.GetString(10).Trim());
                stocks[item]=new(item,r.GetDecimal(5),0,null);
            }
        }
        var customers=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        using(var cmd=new SqlCommand("SELECT DISTINCT ItemNo,CustomerID FROM dbo.PP_CustomerOrder WHERE NULLIF(LTRIM(RTRIM(CustomerID)),'') IS NOT NULL AND NULLIF(LTRIM(RTRIM(ItemNo)),'') IS NOT NULL;",c))
        {
            using var r=cmd.ExecuteReader();while(r.Read())
            {
                var item=r.GetString(0);if(!customers.TryGetValue(item,out var list))customers[item]=list=[];
                list.Add(r.GetString(1));
            }
        }
        var weeks=policies.ToDictionary(p=>p.Key,p=>p.Value.CoverageWeeks,StringComparer.OrdinalIgnoreCase);
        var through=policies.Where(p=>p.Value.CoverageThrough.HasValue)
            .ToDictionary(p=>p.Key,p=>p.Value.CoverageThrough!.Value,StringComparer.OrdinalIgnoreCase);
        var custom=policies.Where(p=>p.Value.CoverageQuantity.HasValue).ToDictionary(p=>p.Key,p=>p.Value.CoverageQuantity!.Value,StringComparer.OrdinalIgnoreCase);
        if(forecastThrough is {} forecastEnd)
        {
            // A forecast shows the full source schedule; saved purchasing overrides belong to the order editor.
            through=names.Keys.ToDictionary(item=>item,_=>forecastEnd.Date,StringComparer.OrdinalIgnoreCase);
            weeks=names.Keys.ToDictionary(item=>item,_=>(int)Math.Ceiling(((forecastEnd.Date-today).Days+1)/7m),StringComparer.OrdinalIgnoreCase);
            custom.Clear();
        }
        var supplyOrders=orders;
        orders=PurchasePlanCalculator.ApplyQuantities(orders,weeks,today,through,custom);
        if(!string.IsNullOrEmpty(customerId))
        {
            orders=orders.Where(o=>string.Equals(o.CustomerId,customerId,StringComparison.OrdinalIgnoreCase)).ToList();
            supplyOrders=supplyOrders.Where(o=>string.Equals(o.CustomerId,customerId,StringComparison.OrdinalIgnoreCase)).ToList();
        }
        var result=PurchasePlanCalculator.Calculate(orders,bom,stocks,weeks,today,through);
        var byProduct=orders.ToLookup(o=>o.ItemNo,StringComparer.OrdinalIgnoreCase);
        var supplyByProduct=supplyOrders.ToLookup(o=>o.ItemNo,StringComparer.OrdinalIgnoreCase);
        var products=names.Where(p=>supplyByProduct.Contains(p.Key)).OrderBy(p=>p.Key,StringComparer.OrdinalIgnoreCase).Select(p=>
        {
            var count=weeks.GetValueOrDefault(p.Key,1);var until=PurchasePlanCalculator.CoverageThrough(p.Key,weeks,today,through).AddDays(1);
            var quantity=byProduct[p.Key].Where(o=>o.DueDate<until).Sum(o=>o.Quantity);
            // Explode one unit to retain BOM children even when the product has no future demand.
            var components=MrpCalculator.Explode([new(0,p.Key,1,null)],bom,
                new Dictionary<string,MrpCalculator.Supply>(),today).Materials;
            return new PurchasePlanProduct(p.Key,p.Value,count,quantity,until.AddDays(-1))
            {
                Customers=customers.GetValueOrDefault(p.Key)??[],
                CustomQuantity=policies.GetValueOrDefault(p.Key)?.CoverageQuantity,
                SupplyDaily=supplyByProduct[p.Key].GroupBy(o=>o.DueDate.Date).OrderBy(g=>g.Key)
                    .Select(g=>new PurchasePlanCalculator.DailyDemand(g.Key,g.Sum(o=>o.Quantity))).ToList(),
                Daily=byProduct[p.Key].Where(o=>o.DueDate<until).GroupBy(o=>o.DueDate.Date)
                    .OrderBy(g=>g.Key).Select(g=>new PurchasePlanCalculator.DailyDemand(g.Key,g.Sum(o=>o.Quantity))).ToList(),
                Materials=components.Select(m=>new PurchasePlanComponent(m.ItemNo,m.Required*quantity){PerUnit=m.Required}).ToList(),
                Orders=supplyByProduct[p.Key].OrderBy(o=>o.DueDate).ThenBy(o=>o.SoId).Select(o=>
                {
                    var so=soInfo.GetValueOrDefault(o.SoId);
                    return new PurchasePlanOrder(o.SoId,so.Number??"",so.Line,o.CustomerId,o.DueDate.Date,o.Quantity);
                }).ToList()
            };
        }).ToList();
        var requirements=result.Materials.ToDictionary(m=>m.ItemNo,StringComparer.OrdinalIgnoreCase);
        var demandById=orders.ToDictionary(o=>o.SoId);
        var incoming=new List<PurchaseIncomingOrder>();
        using(var cmd=new SqlCommand(PurchaseIncomingSql,c))
        {
            using var r=cmd.ExecuteReader();
            while(r.Read())incoming.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetString(3),r.GetString(4),
                r.GetString(5),r.GetDecimal(6),r.GetDecimal(7),r.IsDBNull(8)?null:r.GetDateTime(8),r.GetDecimal(9))
                {OrderDate=r.IsDBNull(11)?null:r.GetDateTime(11)});
        }
        var incomingByItem=incoming.ToLookup(p=>p.ItemNo,StringComparer.OrdinalIgnoreCase);
        var materialItems=metadata.Where(p=>p.Value.Active).Select(p=>p.Key)
            .Union(requirements.Keys,StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
        var materials=materialItems.Select(itemNo=>
        {
            metadata.TryGetValue(itemNo,out var item);
            var required=requirements.GetValueOrDefault(itemNo)?.Required??0;
            var stock=stocks.GetValueOrDefault(itemNo)?.Stock??0;
            return new PurchasePlanMaterial(itemNo,item.Name??itemNo,item.Unit??"",required,stock,required-stock,
                masterMinimum?item.Minimum:policies.GetValueOrDefault(itemNo)?.MinimumOrderQty??0,item.Cost,
                item.Active && MasterDataRepository.IsQuantityUnit(item.Unit))
            {
                IsResin=item.Resin,
                CarType=item.CarType??"",
                IncomingOrders=incomingByItem[itemNo].ToList(),
                RequirementSources=(requirements.GetValueOrDefault(itemNo)?.Wos??[]).Select(w=>
                {
                    var source=demandById[w.WoId];
                    return new PurchasePlanRequirementSource(source.ItemNo,source.CustomerId,weeks.GetValueOrDefault(source.ItemNo,1),
                        source.DueDate.Date,source.Quantity,w.Qty){Source=demandSources.GetValueOrDefault(source.SoId,PpRepository.EffectiveSourcePo)};
                }).ToList(),
                Daily=(requirements.GetValueOrDefault(itemNo)?.Wos??[]).GroupBy(w=>w.DueDate!.Value.Date)
                    .OrderBy(g=>g.Key).Select(g=>new PurchasePlanCalculator.DailyDemand(g.Key,g.Sum(w=>w.Qty))).ToList()
            };
        }).ToList();
        var skipped=result.SkippedNoBom.ToHashSet();
        return new(today,products,materials,orders.Where(o=>skipped.Contains(o.SoId)).Select(o=>o.ItemNo).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
        {
            Customers=customers.Values.SelectMany(v=>v).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList()
        };
    }

    public sealed record PurchasePolicy(string ItemNo,int CoverageWeeks,decimal MinimumOrderQty,string Version="",DateTime? CoverageThrough=null,decimal? CoverageQuantity=null);

    public List<PurchasePolicy> ListPurchasePolicies()
    {
        using var c=factory.OpenConnection();
        using(var exists=new SqlCommand("SELECT OBJECT_ID('dbo.SCM_PurchasePolicy','U');",c))
            if(exists.ExecuteScalar() is DBNull)return [];
        using var column=new SqlCommand("SELECT COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageThrough');",c);
        var dateColumn=column.ExecuteScalar() is not DBNull ? "CoverageThrough" : "CAST(NULL AS date)";
        column.CommandText="SELECT COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageQuantity');";
        var quantityColumn=column.ExecuteScalar() is not DBNull ? "CoverageQuantity" : "CAST(NULL AS decimal(18,3))";
        var minimumColumn=HasItemPurchaseMinimum(c)?"(SELECT I.PoMinStock FROM dbo.MD_Item I WHERE I.ItemNo=P.ItemNo)":"MinimumOrderQty";
        using var cmd=new SqlCommand($"SELECT ItemNo,CoverageWeeks,COALESCE({minimumColumn},0),RowVersion,{dateColumn},{quantityColumn} FROM dbo.SCM_PurchasePolicy P ORDER BY ItemNo;",c);
        using var r=cmd.ExecuteReader();var rows=new List<PurchasePolicy>();
        while(r.Read())rows.Add(new(r.GetString(0),r.GetInt32(1),r.GetDecimal(2),Convert.ToBase64String((byte[])r[3]),r.IsDBNull(4)?null:r.GetDateTime(4),r.IsDBNull(5)?null:r.GetDecimal(5)));
        return rows;
    }

    public string SavePurchasePolicy(PurchasePolicy policy,string actor,bool saveMinimum=true)
    {
        if(string.IsNullOrWhiteSpace(policy.ItemNo)||Encoding.UTF8.GetByteCount(policy.ItemNo)>20
            || policy.CoverageWeeks is <1 or >52
            || policy.MinimumOrderQty is <0 or >999999999.999m
            || policy.CoverageQuantity is <0 or >999999999.999m
            || policy.CoverageQuantity.HasValue && decimal.Round(policy.CoverageQuantity.Value,3)!=policy.CoverageQuantity.Value
            || policy.CoverageThrough is DateTime date && (date<new DateTime(2000,1,1)||date>new DateTime(9998,12,31))
            || decimal.Round(policy.MinimumOrderQty,6)!=policy.MinimumOrderQty)
            throw new ArgumentException("Invalid item, planning period or minimum order quantity.",nameof(policy));
        if(string.IsNullOrWhiteSpace(actor)||Encoding.UTF8.GetByteCount(actor)>20)
            throw new ArgumentException("A user ID of up to 20 bytes is required.",nameof(actor));
        byte[]? version=null;
        if(policy.Version.Length>0)
        {
            try{version=Convert.FromBase64String(policy.Version);}
            catch(FormatException){throw new ArgumentException("Invalid purchase policy version.",nameof(policy));}
            if(version.Length!=8)throw new ArgumentException("Invalid purchase policy version.",nameof(policy));
        }
        using var c=factory.OpenConnection();
        using var column=new SqlCommand("SELECT COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageThrough');",c);
        var hasDate=column.ExecuteScalar() is not DBNull;
        column.CommandText="SELECT COL_LENGTH('dbo.SCM_PurchasePolicy','CoverageQuantity');";
        var hasQuantity=column.ExecuteScalar() is not DBNull;
        var masterMinimum=HasItemPurchaseMinimum(c);
        if(!hasQuantity && policy.CoverageQuantity.HasValue)throw new InvalidOperationException("Apply migrate_scm_purchase_coverage_quantity.sql before saving custom quantities.");
        if(!hasDate && policy.CoverageThrough.HasValue)throw new InvalidOperationException("Apply migrate_scm_purchase_coverage_date.sql before saving coverage dates.");
        using var tx=c.BeginTransaction();
        using var cmd=new SqlCommand($"""
            SET XACT_ABORT ON;
            IF NOT EXISTS(SELECT 1 FROM dbo.MD_Item WITH(UPDLOCK,HOLDLOCK) WHERE ItemNo=@Item AND ISNULL(ActiveFlag,1)=1)
                THROW 52020,'An active item is required.',1;
            DECLARE @Current binary(8);
            SELECT @Current=RowVersion FROM dbo.SCM_PurchasePolicy WITH(UPDLOCK,HOLDLOCK) WHERE ItemNo=@Item;
            IF (@Current IS NULL AND @Version IS NOT NULL) OR (@Current IS NOT NULL AND (@Version IS NULL OR @Current<>@Version))
                THROW 52020,'Purchase settings changed. Refresh before saving.',1;
            {(masterMinimum && saveMinimum?"UPDATE dbo.MD_Item SET PoMinStock=@Minimum,ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE ItemNo=@Item;":"")}
            IF @Current IS NULL
                INSERT dbo.SCM_PurchasePolicy(ItemNo,CoverageWeeks,MinimumOrderQty{(hasDate?",CoverageThrough":"")}{(hasQuantity?",CoverageQuantity":"")},CreatedBy)
                OUTPUT inserted.RowVersion VALUES(@Item,@Weeks,@Minimum{(hasDate?",@Through":"")}{(hasQuantity?",@CoverageQuantity":"")},@Actor);
            ELSE
                UPDATE dbo.SCM_PurchasePolicy SET CoverageWeeks=@Weeks,MinimumOrderQty=@Minimum,
                    {(hasDate?"CoverageThrough=@Through,":"")}
                    {(hasQuantity?"CoverageQuantity=@CoverageQuantity,":"")}
                    ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
                OUTPUT inserted.RowVersion WHERE ItemNo=@Item;
            """,c,tx);
        cmd.Parameters.Add("@Item",SqlDbType.VarChar,20).Value=policy.ItemNo;
        cmd.Parameters.Add("@Weeks",SqlDbType.Int).Value=policy.CoverageWeeks;
        cmd.Parameters.Add("@Through",SqlDbType.Date).Value=(object?)policy.CoverageThrough?.Date??DBNull.Value;
        var quantity=cmd.Parameters.Add("@CoverageQuantity",SqlDbType.Decimal);quantity.Precision=18;quantity.Scale=3;quantity.Value=(object?)policy.CoverageQuantity??DBNull.Value;
        var minimum=cmd.Parameters.Add("@Minimum",SqlDbType.Decimal);minimum.Precision=21;minimum.Scale=6;minimum.Value=policy.MinimumOrderQty;
        cmd.Parameters.Add("@Actor",SqlDbType.VarChar,20).Value=actor;
        cmd.Parameters.Add("@Version",SqlDbType.Binary,8).Value=(object?)version??DBNull.Value;
        var saved=(byte[])cmd.ExecuteScalar()!;tx.Commit();return Convert.ToBase64String(saved);
    }
}
