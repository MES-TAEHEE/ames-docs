using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record ForecastReceipt(string ItemNo,string Number,int Line,string Vendor,string Unit,DateTime Date,decimal Quantity);

    public List<ForecastReceipt> ListForecastReceipts()
    {
        using var c=factory.OpenConnection();
        using var cmd=new SqlCommand("""
            WITH Orders(ItemNo,Number,Line,Vendor,VendorName,Unit,Ordered,Received,Due,ShippedRemaining,PoID,OrderDate) AS (
            """+PurchaseIncomingRowsSql+"""
            )
            SELECT O.ItemNo,O.Number,O.Line,O.Vendor,O.Unit,D.DeliveryDate,L.Quantity-L.ReceivedQty
            FROM Orders O JOIN dbo.SCM_DeliveryLine L ON L.PoID=O.PoID
            JOIN dbo.SCM_Delivery D ON D.DeliveryID=L.DeliveryID
            WHERE D.Status<>'Cancelled' AND (D.ShippedAt IS NOT NULL OR D.Status IN('Shipped','Received'))
                AND L.Quantity>L.ReceivedQty
            ORDER BY O.ItemNo,O.Number,O.Line,D.DeliveryDate,L.DeliveryLineID;
            """,c);
        using var r=cmd.ExecuteReader();var rows=new List<ForecastReceipt>();
        while(r.Read())rows.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetString(3),r.GetString(4),r.GetDateTime(5),r.GetDecimal(6)));
        return rows;
    }
}
