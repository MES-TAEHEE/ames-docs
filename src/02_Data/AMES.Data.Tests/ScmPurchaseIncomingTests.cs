using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmPurchaseIncomingTests
{
    [SqlServerFact]
    public void Incoming_orders_include_only_active_unreceived_balances_without_a_date_cutoff()
    {
        using var c=new SqlConnection(SqlServerFactAttribute.Settings().ConnectionString);c.Open();
        const string fixture="""
            DECLARE @Orders TABLE(ItemNo varchar(20),PoNumber varchar(30),PoLineNo int,VendorID varchar(20),UnitCode varchar(10),
                OrderQty decimal(18,3),ReceivedQty decimal(18,3),DueDate date,Status varchar(30));
            DECLARE @Vendors TABLE(VendorID varchar(20),VendorName nvarchar(100));
            INSERT @Vendors VALUES('V1','Vendor One');
            INSERT @Orders VALUES('MAT','PO-OLD',1,'V1','g',100,40,'20000101','Partial'),
                ('MAT','PO-OPEN',1,'V1','g',20,NULL,'20990101','Open'),('MAT','PO-SHIPPED',1,'V1','g',10,0,NULL,'Shipped'),
                ('MAT','PO-CANCELLED',1,'V1','g',100,0,NULL,'Cancelled'),('MAT','PO-DRAFT',1,'V1','g',100,0,NULL,'Draft'),
                ('MAT','PO-FULL',1,'V1','g',100,100,NULL,'Open'),('MAT','PO-CLOSED',1,'V1','g',100,0,NULL,'Closed'),
                ('MAT','PO-OVER',1,'V1','g',10,11,NULL,'Partial'),('MAT','',1,'V1','g',100,0,NULL,'Open');
            """;
        using var cmd=new SqlCommand(fixture+ScmRepository.PurchaseIncomingSql.Replace("dbo.WH_PurchaseOrder","@Orders").Replace("dbo.MD_Vendor","@Vendors"),c);
        using var r=cmd.ExecuteReader();var rows=new Dictionary<string,decimal>();
        while(r.Read()){rows.Add(r.GetString(1),r.GetDecimal(6)-r.GetDecimal(7));Assert.Equal("g",r.GetString(5));Assert.Equal("Vendor One",r.GetString(4));}
        Assert.Equal(3,rows.Count);Assert.Equal(60m,rows["PO-OLD"]);Assert.Equal(20m,rows["PO-OPEN"]);Assert.Equal(10m,rows["PO-SHIPPED"]);
    }
}
