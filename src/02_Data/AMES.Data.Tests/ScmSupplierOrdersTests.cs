using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmSupplierOrdersTests
{
    [Fact]
    public void One_note_merges_multiple_deliveries_but_cancelled_quantities_are_not_added_to_active_totals()
    {
        var date=new DateTime(2026,12,1);
        var notes=ScmRepository.MergeSupplierDeliveries([
            new("DLN-1",date,"Shipped",30,10),new("DLN-1",date,"Shipped",20,0),
            new("DLN-1",date,"Cancelled",100,0),new("DLN-2",date,"Cancelled",80,0)]);
        Assert.Equal(2,notes.Count);
        Assert.Equal(("PartiallyReceived",50m,10m),(notes[0].Status,notes[0].Quantity,notes[0].Received));
        Assert.Equal(("Cancelled",80m,0m),(notes[1].Status,notes[1].Quantity,notes[1].Received));
    }

    [SqlServerFact]
    public void Pending_lines_keep_multiple_dl_notes_without_duplicating_balances_or_matching_another_po_line()
    {
        using var c=new SqlConnection(SqlServerFactAttribute.Settings().ConnectionString);c.Open();
        const string fixture="""
            DECLARE @Orders TABLE(PoID int,ItemNo varchar(20),PoNumber varchar(30),PoLineNo int,VendorID varchar(20),UnitCode varchar(10),
                OrderQty decimal(18,6),ReceivedQty decimal(18,6),DueDate date,Status varchar(30));
            INSERT @Orders VALUES(1,'MAT','PO-1',10,'V1','KG',100,10,'20261201','Partial'),
                (2,'MAT','PO-1',20,'V1','KG',20,0,'20261201','Open'),
                (3,'MAT','PO-2',10,'V2','KG',50,0,'20261201','Open'),
                (4,'MAT','PO-CANCEL',10,'V1','KG',100,0,NULL,'Cancelled'),
                (5,'MAT','PO-DRAFT',10,'V1','KG',100,0,NULL,'Draft'),
                (6,'MAT','PO-FULL',10,'V1','KG',30,30,NULL,'Received'),
                (7,'MAT','PO-LEGACY-SHIPPED',10,'V1','KG',30,0,NULL,'Shipped'),
                (8,'MAT','PO-TINY',10,'V1','KG',0.000001,0,NULL,'Open');
            DECLARE @Deliveries TABLE(DeliveryID int,DeliveryNumber varchar(30),DeliveryDate date,Status varchar(30),ShippedAt datetime2);
            INSERT @Deliveries VALUES(11,'DEL-1','20261201','Shipped','20261130'),
                (12,'DEL-2','20261202','Shipped','20261130'),(13,'DEL-CANCEL','20261202','Cancelled','20261130'),
                (14,'DEL-REGISTERED','20261203','Registered',NULL),(15,'DEL-FULL','20261201','Shipped','20261130');
            DECLARE @Lines TABLE(DeliveryLineID int,DeliveryID int,PoID int,Quantity decimal(18,6),ReceivedQty decimal(18,6));
            INSERT @Lines VALUES(1,11,1,30,10),(2,12,1,20,0),(3,13,1,100,0),(4,14,1,5,0),
                (5,11,2,20,0),(6,15,3,50,0);
            DECLARE @Vendors TABLE(VendorID varchar(20),VendorName nvarchar(100));
            INSERT @Vendors VALUES('V1','Vendor 1'),('V2','Vendor 2');
            DECLARE @Items TABLE(ItemNo varchar(20),ItemName nvarchar(100),ItemCategory varchar(20));
            INSERT @Items VALUES('MAT','Material','RESIN');
            DECLARE @Notes TABLE(NoteID int,NoteNumber varchar(30));
            INSERT @Notes VALUES(1,'DLN-1'),(2,'DLN-2');
            DECLARE @Links TABLE(NoteID int,DeliveryID int);
            INSERT @Links VALUES(1,11),(2,12);
            """;
        var sql=ScmRepository.SupplierPendingOrdersSql.Replace("dbo.WH_PurchaseOrder","@Orders")
            .Replace("dbo.MD_Vendor","@Vendors").Replace("dbo.MD_Item","@Items")
            .Replace("dbo.SCM_DeliveryNoteDelivery","@Links").Replace("dbo.SCM_DeliveryNote","@Notes")
            .Replace("dbo.SCM_DeliveryLine","@Lines").Replace("dbo.SCM_Delivery","@Deliveries");
        using var cmd=new SqlCommand(fixture+sql,c);using var r=cmd.ExecuteReader();
        var balances=new Dictionary<int,ScmRepository.PurchaseIncomingOrder>();var notes=new List<string>();
        while(r.Read())
        {
            var id=r.GetInt32(0);
            balances[id]=new(r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetString(4),r.GetString(5),r.GetString(6),r.GetDecimal(7),r.GetDecimal(8),null,r.GetDecimal(10));
            if(id==1)notes.Add(r.GetString(13));
        }
        Assert.Equal(new[]{1,8},balances.Keys.Order().ToArray());
        Assert.Equal((50m,40m,10m),(balances[1].Unshipped,balances[1].InTransit,balances[1].ReceivedQuantity));
        Assert.Equal(new[]{"DEL-CANCEL","DEL-REGISTERED","DLN-1","DLN-2"},notes.Order().ToArray());
        Assert.Equal(0.000001m,balances[8].Unshipped);
    }
}
