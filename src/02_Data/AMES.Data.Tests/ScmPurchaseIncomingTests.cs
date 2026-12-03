using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmPurchaseIncomingTests
{
    [Fact]
    public void Sheet_aliases_share_one_set_of_incoming_buckets()
    {
        ScmRepository.PurchaseIncomingOrder[] orders=[
            new("D0111-DW010WK","PO-OLD",1,"V1","Vendor"," SH ",150,150,null),
            new("D0111-DW010WK","PO-NEW",1,"V1","Vendor","sht",1500,1500,null),
            new("D0111-DW010WK","PO-PENDING",1,"V1","Vendor","SHT",1000,0,null)];
        var summary=Assert.Single(ScmRepository.SummarizeIncomingOrders(orders));
        Assert.Equal(new("SH",1000,0,1650),summary);
    }

    [Fact]
    public void Different_units_are_not_added_or_relabelled_as_the_item_master_unit()
    {
        ScmRepository.PurchaseIncomingOrder[] orders=[
            new("MAT","PO-G",1,"V1","Vendor","g",1000.000001m,100,null,200),
            new("MAT","PO-KG",1,"V1","Vendor","KG",2,0,null,1),
            new("MAT","PO-BOX",1,"V1","Vendor","BOX",3,0,null)];
        var summary=ScmRepository.SummarizeIncomingOrders(orders);
        Assert.Equal(3,summary.Count);
        Assert.Equal(new("G",700.000001m,200,100),summary.Single(s=>s.Unit=="G"));
        Assert.Equal(new("KG",1,1,0),summary.Single(s=>s.Unit=="KG"));
        Assert.Equal(new("BOX",3,0,0),summary.Single(s=>s.Unit=="BOX"));
        Assert.Empty(ScmRepository.SummarizeIncomingOrders([]));
    }

    [SqlServerFact]
    public void Incoming_buckets_separate_unshipped_in_transit_and_received_without_double_counting()
    {
        using var c=new SqlConnection(SqlServerFactAttribute.Settings().ConnectionString);c.Open();
        const string fixture="""
            DECLARE @Orders TABLE(PoID int IDENTITY,ItemNo varchar(20),PoNumber varchar(30),PoLineNo int,VendorID varchar(20),UnitCode varchar(10),
                OrderQty decimal(18,3),ReceivedQty decimal(18,3),DueDate date,Status varchar(30),OrderDate date);
            DECLARE @Deliveries TABLE(DeliveryID int,Status varchar(30),ShippedAt datetime2);
            DECLARE @Lines TABLE(DeliveryID int,PoID int,Quantity decimal(18,3),ReceivedQty decimal(18,3));
            INSERT @Deliveries VALUES(1,'Shipped','20261130'),(2,'Cancelled','20261130'),(3,'Registered',NULL);
            INSERT @Lines VALUES(1,1,70,40),(2,1,100,0),(3,2,20,0);
            DECLARE @Vendors TABLE(VendorID varchar(20),VendorName nvarchar(100));
            INSERT @Vendors VALUES('V1','Vendor One');
            INSERT @Orders(ItemNo,PoNumber,PoLineNo,VendorID,UnitCode,OrderQty,ReceivedQty,DueDate,Status) VALUES('MAT','PO-OLD',1,'V1','g',100,40,'20000101','Partial'),
                ('MAT','PO-OPEN',1,'V1','g',20,NULL,'20990101','Open'),('MAT','PO-SHIPPED',1,'V1','g',10,0,NULL,'Shipped'),
                ('MAT','PO-CANCELLED',1,'V1','g',100,0,NULL,'Cancelled'),('MAT','PO-DRAFT',1,'V1','g',100,0,NULL,'Draft'),
                ('MAT','PO-FULL',1,'V1','g',100,100,NULL,'Open'),('MAT','PO-CLOSED',1,'V1','g',100,0,NULL,'Closed'),
                ('MAT','PO-OVER',1,'V1','g',10,11,NULL,'Partial'),('MAT','',1,'V1','g',100,0,NULL,'Open');
            """;
        using var cmd=new SqlCommand(fixture+ScmRepository.PurchaseIncomingSql.Replace("dbo.WH_PurchaseOrder","@Orders").Replace("dbo.MD_Vendor","@Vendors").Replace("dbo.SCM_DeliveryLine","@Lines").Replace("dbo.SCM_Delivery","@Deliveries"),c);
        using var r=cmd.ExecuteReader();var rows=new Dictionary<string,ScmRepository.PurchaseIncomingOrder>();
        while(r.Read())rows.Add(r.GetString(1),new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetString(3),r.GetString(4),r.GetString(5),r.GetDecimal(6),r.GetDecimal(7),r.IsDBNull(8)?null:r.GetDateTime(8),r.GetDecimal(9)));
        Assert.Equal(5,rows.Count);
        Assert.Equal((30m,30m,40m),(rows["PO-OLD"].Unshipped,rows["PO-OLD"].InTransit,rows["PO-OLD"].ReceivedQuantity));
        Assert.Equal((20m,0m,0m),(rows["PO-OPEN"].Unshipped,rows["PO-OPEN"].InTransit,rows["PO-OPEN"].ReceivedQuantity));
        Assert.Equal(10m,rows["PO-SHIPPED"].InTransit);Assert.Equal(100m,rows["PO-FULL"].ReceivedQuantity);
        Assert.Equal(11m,rows["PO-OVER"].ReceivedQuantity);
    }
}
