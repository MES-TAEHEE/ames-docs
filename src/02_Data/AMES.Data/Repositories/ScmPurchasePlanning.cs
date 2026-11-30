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
    }
    public sealed record PurchasePlanComponent(string ItemNo,decimal RequiredQty);
    public sealed record PurchasePlanRequirementSource(string ProductNo,string CustomerId,int CoverageWeeks,DateTime Date,
        decimal PlannedQty,decimal RequiredQty);
    public sealed record PurchasePlanMaterial(string ItemNo,string ItemName,string Unit,decimal RequiredQty,decimal StockQty,
        decimal ShortageQty,decimal MinimumOrderQty,decimal UnitCost,bool Purchasable)
    {
        public List<PurchasePlanCalculator.DailyDemand> Daily {get;init;}=[];
        public List<PurchaseIncomingOrder> IncomingOrders {get;init;}=[];
        public List<PurchasePlanRequirementSource> RequirementSources {get;init;}=[];
    }
    public sealed record PurchaseIncomingOrder(string ItemNo,string Number,int Line,string Vendor,string VendorName,string Unit,
        decimal Ordered,decimal Received,DateTime? Due)
    {
        public decimal Remaining=>Math.Max(0,Ordered-Received);
    }
    internal const string PurchaseIncomingSql="""
        SELECT P.ItemNo,P.PoNumber,CAST(COALESCE(P.PoLineNo,0) AS int),COALESCE(P.VendorID,''),COALESCE(V.VendorName,P.VendorID,''),
            COALESCE(P.UnitCode,''),P.OrderQty,COALESCE(P.ReceivedQty,0),P.DueDate
        FROM dbo.WH_PurchaseOrder P LEFT JOIN dbo.MD_Vendor V ON V.VendorID=P.VendorID
        WHERE NULLIF(LTRIM(RTRIM(P.PoNumber)),'') IS NOT NULL
          AND NULLIF(LTRIM(RTRIM(P.ItemNo)),'') IS NOT NULL
          AND P.Status IN('Open','Partial','Published','Shipped','PartiallyReceived')
          AND P.OrderQty>COALESCE(P.ReceivedQty,0)
        ORDER BY P.DueDate,P.PoNumber,P.PoLineNo;
        """;
    public sealed record PurchasePlan(DateTime From,List<PurchasePlanProduct> Products,List<PurchasePlanMaterial> Materials,List<string> MissingBomItems)
    {
        public List<string> Customers {get;init;}=[];
    }

    public PurchasePlan GetPurchasePlan(DateTime today,string? customerId=null)
    {
        today=today.Date;
        var policies=ListPurchasePolicies().ToDictionary(p=>p.ItemNo,StringComparer.OrdinalIgnoreCase);
        using var c=factory.OpenConnection();
        var names=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var orders=new List<PurchasePlanCalculator.Demand>();
        using(var cmd=new SqlCommand("""
            SELECT S.SoID,S.ItemNo,COALESCE(I.ItemName,S.ItemNo),S.OrderQty-ISNULL(S.ShippedQty,0),S.RequestedDeliveryDate,COALESCE(S.CustomerID,'')
            FROM dbo.PP_CustomerOrder S LEFT JOIN dbo.MD_Item I ON I.ItemNo=S.ItemNo
            WHERE S.RequestedDeliveryDate>=@Today AND S.RequestedDeliveryDate<DATEADD(week,52,@Today)
              AND S.OrderQty>ISNULL(S.ShippedQty,0)
              AND UPPER(LTRIM(RTRIM(COALESCE(S.Status,'')))) NOT IN('CANCELLED','CANCELED','CLOSED','COMPLETED','SHIPPED')
            ORDER BY S.ItemNo,S.RequestedDeliveryDate,S.SoID;
            """,c))
        {
            cmd.Parameters.Add("@Today",SqlDbType.Date).Value=today;
            using var r=cmd.ExecuteReader();
            while(r.Read()){names[r.GetString(1)]=r.GetString(2);orders.Add(new(r.GetInt32(0),r.GetString(1),r.GetDecimal(3),r.GetDateTime(4),r.GetString(5)));}
        }
        var bom=new List<MrpCalculator.BomLine>();
        using(var cmd=new SqlCommand(PpRepository.EffectiveBomSql,c))
        {
            cmd.Parameters.Add("@Today",SqlDbType.Date).Value=today;
            using var r=cmd.ExecuteReader();while(r.Read())bom.Add(new(r.GetString(0),r.GetString(1),r.GetDecimal(2),r.GetDecimal(3)));
        }
        var metadata=new Dictionary<string,(string Name,string Unit,decimal Cost,bool Active)>(StringComparer.OrdinalIgnoreCase);
        var stocks=new Dictionary<string,MrpCalculator.Supply>(StringComparer.OrdinalIgnoreCase);
        using(var cmd=new SqlCommand("""
            WITH Stock AS(
                SELECT W.PartNo,SUM(W.Qty) Qty FROM dbo.WH_Inventory W
                WHERE W.Qty>0 AND W.PartNo IS NOT NULL
                  AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=W.LotNo AND R.Status IN('Open','Inspecting'))
                GROUP BY W.PartNo)
            SELECT I.ItemNo,I.ItemName,I.DefaultUOM,ISNULL(I.UnitCost,0),
                CASE WHEN I.ItemType='MATERIAL' AND ISNULL(I.ActiveFlag,1)=1 THEN CAST(1 AS bit) ELSE CAST(0 AS bit) END,
                COALESCE(S.Qty,0),COALESCE(I.ItemType,''),ISNULL(I.ActiveFlag,1)
            FROM dbo.MD_Item I LEFT JOIN Stock S ON S.PartNo COLLATE DATABASE_DEFAULT=I.ItemNo COLLATE DATABASE_DEFAULT;
            """,c))
        {
            using var r=cmd.ExecuteReader();while(r.Read())
            {
                var item=r.GetString(0);metadata[item]=(r.GetString(1),r.IsDBNull(2)?"":r.GetString(2),r.GetDecimal(3),r.GetBoolean(4));
                stocks[item]=new(item,r.GetDecimal(5),0,null);
                if(r.GetBoolean(7) && r.GetString(6) is "ASSY" or "SUB")names.TryAdd(item,r.GetString(1));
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
        if(!string.IsNullOrEmpty(customerId))orders=orders.Where(o=>string.Equals(o.CustomerId,customerId,StringComparison.OrdinalIgnoreCase)).ToList();
        var weeks=policies.ToDictionary(p=>p.Key,p=>p.Value.CoverageWeeks,StringComparer.OrdinalIgnoreCase);
        var result=PurchasePlanCalculator.Calculate(orders,bom,stocks,weeks,today);
        var byProduct=orders.ToLookup(o=>o.ItemNo,StringComparer.OrdinalIgnoreCase);
        var products=names.Where(p=>string.IsNullOrEmpty(customerId)||customers.GetValueOrDefault(p.Key)?.Contains(customerId,StringComparer.OrdinalIgnoreCase)==true).OrderBy(p=>p.Key,StringComparer.OrdinalIgnoreCase).Select(p=>
        {
            var count=weeks.GetValueOrDefault(p.Key,3);var until=today.AddDays(count*7);
            var quantity=byProduct[p.Key].Where(o=>o.DueDate<until).Sum(o=>o.Quantity);
            // Explode one unit to retain BOM children even when the product has no future demand.
            var components=MrpCalculator.Explode([new(0,p.Key,1,null)],bom,
                new Dictionary<string,MrpCalculator.Supply>(),today).Materials;
            return new PurchasePlanProduct(p.Key,p.Value,count,quantity,until.AddDays(-1))
            {
                Customers=customers.GetValueOrDefault(p.Key)??[],
                Daily=byProduct[p.Key].Where(o=>o.DueDate<until).GroupBy(o=>o.DueDate.Date)
                    .OrderBy(g=>g.Key).Select(g=>new PurchasePlanCalculator.DailyDemand(g.Key,g.Sum(o=>o.Quantity))).ToList(),
                Materials=components.Select(m=>new PurchasePlanComponent(m.ItemNo,m.Required*quantity)).ToList()
            };
        }).ToList();
        var requirements=result.Materials.ToDictionary(m=>m.ItemNo,StringComparer.OrdinalIgnoreCase);
        var demandById=orders.ToDictionary(o=>o.SoId);
        var incoming=new List<PurchaseIncomingOrder>();
        using(var cmd=new SqlCommand(PurchaseIncomingSql,c))
        {
            using var r=cmd.ExecuteReader();
            while(r.Read())incoming.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetString(3),r.GetString(4),
                r.GetString(5),r.GetDecimal(6),r.GetDecimal(7),r.IsDBNull(8)?null:r.GetDateTime(8)));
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
                policies.GetValueOrDefault(itemNo)?.MinimumOrderQty??0,item.Cost,
                item.Active && MasterDataRepository.IsQuantityUnit(item.Unit))
            {
                IncomingOrders=incomingByItem[itemNo].ToList(),
                RequirementSources=(requirements.GetValueOrDefault(itemNo)?.Wos??[]).Select(w=>
                {
                    var source=demandById[w.WoId];
                    return new PurchasePlanRequirementSource(source.ItemNo,source.CustomerId,weeks.GetValueOrDefault(source.ItemNo,3),
                        source.DueDate.Date,source.Quantity,w.Qty);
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

    public sealed record PurchasePolicy(string ItemNo,int CoverageWeeks,decimal MinimumOrderQty,string Version="");

    public List<PurchasePolicy> ListPurchasePolicies()
    {
        using var c=factory.OpenConnection();
        using(var exists=new SqlCommand("SELECT OBJECT_ID('dbo.SCM_PurchasePolicy','U');",c))
            if(exists.ExecuteScalar() is DBNull)return [];
        using var cmd=new SqlCommand("SELECT ItemNo,CoverageWeeks,MinimumOrderQty,RowVersion FROM dbo.SCM_PurchasePolicy ORDER BY ItemNo;",c);
        using var r=cmd.ExecuteReader();var rows=new List<PurchasePolicy>();
        while(r.Read())rows.Add(new(r.GetString(0),r.GetInt32(1),r.GetDecimal(2),Convert.ToBase64String((byte[])r[3])));
        return rows;
    }

    public string SavePurchasePolicy(PurchasePolicy policy,string actor)
    {
        if(string.IsNullOrWhiteSpace(policy.ItemNo)||Encoding.UTF8.GetByteCount(policy.ItemNo)>20
            || policy.CoverageWeeks is <1 or >52
            || policy.MinimumOrderQty is <0 or >999999999.999m
            || decimal.Round(policy.MinimumOrderQty,3)!=policy.MinimumOrderQty)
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
        using var c=factory.OpenConnection();using var tx=c.BeginTransaction();
        using var cmd=new SqlCommand("""
            SET XACT_ABORT ON;
            IF NOT EXISTS(SELECT 1 FROM dbo.MD_Item WITH(HOLDLOCK) WHERE ItemNo=@Item AND ISNULL(ActiveFlag,1)=1)
                THROW 52020,'An active item is required.',1;
            DECLARE @Current binary(8);
            SELECT @Current=RowVersion FROM dbo.SCM_PurchasePolicy WITH(UPDLOCK,HOLDLOCK) WHERE ItemNo=@Item;
            IF (@Current IS NULL AND @Version IS NOT NULL) OR (@Current IS NOT NULL AND (@Version IS NULL OR @Current<>@Version))
                THROW 52020,'Purchase settings changed. Refresh before saving.',1;
            IF @Current IS NULL
                INSERT dbo.SCM_PurchasePolicy(ItemNo,CoverageWeeks,MinimumOrderQty,CreatedBy)
                OUTPUT inserted.RowVersion VALUES(@Item,@Weeks,@Minimum,@Actor);
            ELSE
                UPDATE dbo.SCM_PurchasePolicy SET CoverageWeeks=@Weeks,MinimumOrderQty=@Minimum,
                    ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
                OUTPUT inserted.RowVersion WHERE ItemNo=@Item;
            """,c,tx);
        cmd.Parameters.Add("@Item",SqlDbType.VarChar,20).Value=policy.ItemNo;
        cmd.Parameters.Add("@Weeks",SqlDbType.Int).Value=policy.CoverageWeeks;
        var minimum=cmd.Parameters.Add("@Minimum",SqlDbType.Decimal);minimum.Precision=18;minimum.Scale=3;minimum.Value=policy.MinimumOrderQty;
        cmd.Parameters.Add("@Actor",SqlDbType.VarChar,20).Value=actor;
        cmd.Parameters.Add("@Version",SqlDbType.Binary,8).Value=(object?)version??DBNull.Value;
        var saved=(byte[])cmd.ExecuteScalar()!;tx.Commit();return Convert.ToBase64String(saved);
    }
}
