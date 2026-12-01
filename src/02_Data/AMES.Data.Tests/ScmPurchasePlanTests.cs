using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmPurchasePlanTests
{
    [SqlServerFact]
    public void Supply_plans_use_open_customer_demand_effective_BOM_and_current_stock_without_writing_MRP()
    {
        var database="AMES_SCM_PLAN_TEST_"+Guid.NewGuid().ToString("N");
        var settings=SqlServerFactAttribute.Settings();
        using var master=new SqlConnection(settings.ConnectionString);master.Open();
        using(var create=new SqlCommand($"CREATE DATABASE [{database}]",master))create.ExecuteNonQuery();
        try
        {
            settings.InitialCatalog=database;var factory=new AmesConnectionFactory(settings.ConnectionString);
            void Sql(string text){using var c=factory.OpenConnection();using var cmd=new SqlCommand(text,c);cmd.ExecuteNonQuery();}
            Sql("""
                CREATE TABLE MD_Item(ItemNo varchar(20) PRIMARY KEY,ItemName nvarchar(100),ItemType varchar(20),DefaultUOM varchar(10),UnitCost decimal(18,4),ActiveFlag bit);
                INSERT MD_Item VALUES('A','Assembly A','ASSY','EA',0,1),('B','Assembly B','ASSY','EA',0,1),('NOBOM','No BOM','ASSY','EA',0,1),('MAT','Material','MATERIAL','EA',2,1),
                    ('UNUSED','No demand','MATERIAL','EA',1,1),('INACTIVE','Inactive material','MATERIAL','EA',1,0);
                CREATE TABLE PP_CustomerOrder(SoID int PRIMARY KEY,ItemNo varchar(20),OrderQty decimal(18,3),ShippedQty decimal(18,3),RequestedDeliveryDate datetime2,Status varchar(20),CustomerID varchar(20),SoNumber varchar(20) NULL,SoLineNo int NULL);
                INSERT PP_CustomerOrder(SoID,ItemNo,OrderQty,ShippedQty,RequestedDeliveryDate,Status,CustomerID) VALUES(1,'A',10,2,'20261129','Confirmed','GEO'),(2,'A',5,0,'20261219','Open','GEO'),(3,'A',100,0,'20261220','Open','GEO'),
                    (4,'B',4,0,'20261205','Open','SAV'),(5,'B',100,0,'20261206','Open','SAV'),(6,'B',50,0,'20261130','Cancelled','SAV'),(7,'A',50,50,'20261130','Shipped','GEO'),
                    (8,'NOBOM',1,0,'20261130','Open','SAV'),(9,'A',50,0,'20261128','Open','GEO');
                CREATE TABLE MD_BomVersion(VersionID varchar(20),Status varchar(20),EffFrom date,EffTo date);
                INSERT MD_BomVersion VALUES('VA','APPROVED','20261101',NULL),('VA-OLD','APPROVED','20261001',NULL),('VB','APPROVED',NULL,NULL);
                CREATE TABLE MD_Bom(ParentItemNo varchar(20),CompItemNo varchar(20),QtyPer decimal(18,3),ScrapPct decimal(18,3),VersionID varchar(20),ActiveFlag bit);
                INSERT MD_Bom VALUES('A','MAT',2,0,'VA',1),('A','MAT',99,0,'VA-OLD',1),('B','MAT',3,0,'VB',1);
                CREATE TABLE WH_Inventory(LotNo nvarchar(50) PRIMARY KEY,PartNo varchar(20),Qty decimal(18,3),LocationNo varchar(20));
                INSERT WH_Inventory VALUES('FLOOR','MAT',7,NULL),('STORED','MAT',3,'WH-1'),('LINE','MAT',4,'LINE-1'),('BF-NEG','MAT',-9,NULL),('INSPECT','MAT',5,NULL);
                CREATE TABLE FG_CustomerReturn(LotNo nvarchar(50),Status varchar(20));
                INSERT FG_CustomerReturn VALUES('INSPECT','Inspecting');
                CREATE TABLE MD_Vendor(VendorID varchar(20),VendorName nvarchar(100));
                CREATE TABLE WH_PurchaseOrder(ItemNo varchar(20),PoNumber varchar(30),PoLineNo int,VendorID varchar(20),UnitCode varchar(10),
                    OrderQty decimal(18,3),ReceivedQty decimal(18,3),DueDate date,Status varchar(30));
                INSERT MD_Vendor VALUES('V1','Vendor 1');
                INSERT WH_PurchaseOrder VALUES('MAT','PO-PARTIAL',1,'V1','EA',10,2,'20261201','Partial'),
                    ('MAT','PO-CANCELLED',1,'V1','EA',100,0,'20261201','Cancelled'),('MAT','PO-DRAFT',1,'V1','EA',100,0,'20261201','Draft');
                """);
            Sql("ALTER TABLE dbo.MD_Item ADD ItemCategory varchar(20) NULL; ALTER TABLE dbo.WH_PurchaseOrder ADD PoID int IDENTITY; CREATE TABLE SCM_Delivery(DeliveryID int,Status varchar(30),ShippedAt datetime2); CREATE TABLE SCM_DeliveryLine(DeliveryID int,PoID int,Quantity decimal(18,3),ReceivedQty decimal(18,3));");
            var root=new DirectoryInfo(AppContext.BaseDirectory);while(root is not null&&!File.Exists(Path.Combine(root.FullName,"dist","migrate_scm_purchase_policy.sql")))root=root.Parent;
            Assert.NotNull(root);Sql(File.ReadAllText(Path.Combine(root.FullName,"dist","migrate_scm_purchase_policy.sql")));
            var repo=new ScmRepository(factory);
            repo.SavePurchasePolicy(new("A",3,0),"ADMIN");repo.SavePurchasePolicy(new("B",1,0),"ADMIN");repo.SavePurchasePolicy(new("MAT",3,30),"ADMIN");
            var plan=repo.GetPurchasePlan(new DateTime(2026,11,29));
            Assert.Equal(2,plan.Materials.Count);
            var unused=plan.Materials.Single(m=>m.ItemNo=="UNUSED");
            Assert.Equal(0m,unused.RequiredQty);Assert.Equal(0m,unused.ShortageQty);
            Assert.DoesNotContain(plan.Materials,m=>m.ItemNo=="INACTIVE");
            var material=plan.Materials.Single(m=>m.ItemNo=="MAT");
            Assert.Equal("MAT",material.ItemNo);Assert.True(material.Purchasable);
            Assert.Equal(38m,material.RequiredQty);Assert.Equal(14m,material.StockQty);Assert.Equal(24m,material.ShortageQty);
            Assert.Equal(30m,material.MinimumOrderQty);
            var incoming=Assert.Single(material.IncomingOrders);
            Assert.Equal("PO-PARTIAL",incoming.Number);Assert.Equal(8m,incoming.Remaining);
            Assert.Equal(13m,plan.Products.Single(p=>p.ItemNo=="A").PlannedQty);
            var a=Assert.Single(plan.Products.Single(p=>p.ItemNo=="A").Materials);
            Assert.Equal("MAT",a.ItemNo);Assert.Equal(26m,a.RequiredQty);Assert.Equal(2m,a.PerUnit);
            var product=plan.Products.Single(p=>p.ItemNo=="A");
            Assert.Equal(13m,product.Daily.Sum(d=>d.RequiredQty));
            Assert.Equal(new[]{1,2,3},product.Orders.Select(o=>o.SoId));Assert.Equal(8m,product.Orders[0].Quantity);
            Assert.Equal(8m,product.Daily.Single(d=>d.Date==new DateTime(2026,11,29)).RequiredQty);
            Assert.Equal(16m,material.Daily.Single(d=>d.Date==new DateTime(2026,11,29)).RequiredQty);
            Assert.Equal(12m,Assert.Single(plan.Products.Single(p=>p.ItemNo=="B").Materials).RequiredQty);
            Assert.Equal(38m,material.Daily.Sum(d=>d.RequiredQty));
            Assert.Equal(material.RequiredQty,material.RequirementSources.Sum(s=>s.RequiredQty));
            Assert.Equal(3,material.RequirementSources.Count);
            Assert.All(material.RequirementSources.Where(s=>s.ProductNo=="A"),s=>Assert.Equal(3,s.CoverageWeeks));
            Assert.All(material.RequirementSources.Where(s=>s.ProductNo=="B"),s=>Assert.Equal(1,s.CoverageWeeks));
            Assert.Equal(13m,material.RequirementSources.Where(s=>s.ProductNo=="A").Sum(s=>s.PlannedQty));
            Assert.Equal(26m,material.RequirementSources.Where(s=>s.ProductNo=="A").Sum(s=>s.RequiredQty));
            foreach(var day in material.Daily)Assert.Equal(day.RequiredQty,material.RequirementSources.Where(s=>s.Date==day.Date).Sum(s=>s.RequiredQty));
            Assert.Equal(new[]{"GEO","SAV"},plan.Customers);
            var geo=repo.GetPurchasePlan(new DateTime(2026,11,29),"GEO");
            Assert.Equal("A",Assert.Single(geo.Products).ItemNo);
            Assert.Equal(26m,geo.Materials.Single(m=>m.ItemNo=="MAT").RequiredQty);
            Assert.Equal(12m,geo.Materials.Single(m=>m.ItemNo=="MAT").ShortageQty);
            Assert.Equal(26m,geo.Materials.Single(m=>m.ItemNo=="MAT").Daily.Sum(d=>d.RequiredQty));
            Assert.Equal(new[]{"GEO","SAV"},geo.Customers);
            Assert.Empty(plan.Products.Single(p=>p.ItemNo=="NOBOM").Materials);
            Assert.Equal(4m,plan.Products.Single(p=>p.ItemNo=="B").PlannedQty);
            Assert.Equal(new DateTime(2026,12,19),plan.Products.Single(p=>p.ItemNo=="A").Through);
            Assert.Equal(new[]{"NOBOM"},plan.MissingBomItems);
            var warning=Assert.Single(repo.GetPurchaseMinimumWarnings([new(1,"MAT","Material","EA",12,2,0),new(2,"MAT","Material","EA",12,2,0)]));
            Assert.Equal(24m,warning.Quantity);Assert.Equal(30m,warning.Minimum);
            Assert.Empty(repo.GetPurchaseMinimumWarnings([new(1,"MAT","Material","EA",30,2,0)]));
            Sql("INSERT PP_CustomerOrder(SoID,ItemNo,OrderQty,ShippedQty,RequestedDeliveryDate,Status,CustomerID) VALUES(10,'A',1,0,'20261130','Open','SAV');");
            var sharedProduct=repo.GetPurchasePlan(new DateTime(2026,11,29),"SAV");
            Assert.Equal(2m,sharedProduct.Products.Single(p=>p.ItemNo=="A").Materials.Single().RequiredQty);
            Assert.Equal(14m,sharedProduct.Materials.Single(m=>m.ItemNo=="MAT").RequiredQty);
            Assert.Equal(0m,sharedProduct.Materials.Single(m=>m.ItemNo=="MAT").ShortageQty);
            Assert.Equal(26m,repo.GetPurchasePlan(new DateTime(2026,11,29),"GEO").Materials.Single(m=>m.ItemNo=="MAT").RequiredQty);
        }
        finally
        {
            SqlConnection.ClearAllPools();
            using var drop=new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];",master);drop.ExecuteNonQuery();
        }
    }
}
