using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmPurchaseIncomingTests
{
    [SqlServerFact]
    public void Incoming_buckets_separate_unshipped_in_transit_and_received_without_double_counting()
    {
        using var c=new SqlConnection(SqlServerFactAttribute.Settings().ConnectionString);c.Open();
        const string fixture="""
            DECLARE @Orders TABLE(PoID int IDENTITY,ItemNo varchar(20),PoNumber varchar(30),PoLineNo int,VendorID varchar(20),UnitCode varchar(10),
                OrderQty decimal(18,3),ReceivedQty decimal(18,3),DueDate date,Status varchar(30));
            DECLARE @Deliveries TABLE(DeliveryID int,Status varchar(30),ShippedAt datetime2);
            DECLARE @Lines TABLE(DeliveryID int,PoID int,Quantity decimal(18,3),ReceivedQty decimal(18,3));
            INSERT @Deliveries VALUES(1,'Shipped','20261130'),(2,'Cancelled','20261130'),(3,'Registered',NULL);
            INSERT @Lines VALUES(1,1,70,40),(2,1,100,0),(3,2,20,0);
            DECLARE @Vendors TABLE(VendorID varchar(20),VendorName nvarchar(100));
            INSERT @Vendors VALUES('V1','Vendor One');
            INSERT @Orders VALUES('MAT','PO-OLD',1,'V1','g',100,40,'20000101','Partial'),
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
