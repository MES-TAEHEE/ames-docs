using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record SupplierPendingOrder(int PoID,PurchaseIncomingOrder Balance,string PartName,bool IsResin)
    {
        public List<SupplierOrderDelivery> Deliveries {get;init;}=[];
        public string Number=>Balance.Number;
        public string PartNo=>Balance.ItemNo;
        public int Line=>Balance.Line;
        public DateTime? Due=>Balance.Due;
        public decimal Ordered=>Balance.Ordered;
        public decimal Unshipped=>Balance.Unshipped;
        public decimal InTransit=>Balance.InTransit;
        public decimal Received=>Balance.ReceivedQuantity;
        public string Supplier=>$"{Balance.Vendor} · {Balance.VendorName}";
    }
    public sealed record SupplierOrderDelivery(string Number,DateTime Date,string Status,decimal Quantity,decimal Received);

    // Reuse incoming balances before joining DLNs: a PO line must not be counted once per delivery.
    internal const string SupplierPendingOrdersSql="""
        WITH Orders(ItemNo,Number,Line,Vendor,VendorName,Unit,Ordered,Received,Due,ShippedRemaining,PoID) AS (
        """+PurchaseIncomingRowsSql+"""
        )
        SELECT O.PoID,O.ItemNo,O.Number,O.Line,O.Vendor,O.VendorName,O.Unit,O.Ordered,O.Received,O.Due,O.ShippedRemaining,
            COALESCE(I.ItemName,O.ItemNo),CONVERT(bit,CASE WHEN I.ItemCategory='RESIN' THEN 1 ELSE 0 END),
            COALESCE(N.NoteNumber,D.DeliveryNumber),D.DeliveryDate,D.Status,L.Quantity,L.ReceivedQty
        FROM Orders O LEFT JOIN dbo.MD_Item I ON I.ItemNo=O.ItemNo
        LEFT JOIN dbo.SCM_DeliveryLine L ON L.PoID=O.PoID
        LEFT JOIN dbo.SCM_Delivery D ON D.DeliveryID=L.DeliveryID
        OUTER APPLY(SELECT TOP(1) Note.NoteNumber FROM dbo.SCM_DeliveryNoteDelivery Link
            JOIN dbo.SCM_DeliveryNote Note ON Note.NoteID=Link.NoteID
            WHERE Link.DeliveryID=D.DeliveryID ORDER BY Note.NoteID DESC) N
        WHERE O.Ordered-O.Received>CASE WHEN O.ShippedRemaining>0 THEN O.ShippedRemaining ELSE 0 END
        ORDER BY O.Due,O.Number,O.Line,O.PoID,D.DeliveryDate,D.DeliveryID,L.DeliveryLineID;
        """;

    public List<SupplierPendingOrder> ListSupplierPendingOrders()
    {
        using var c=factory.OpenConnection();
        using var cmd=new SqlCommand(SupplierPendingOrdersSql,c);
        using var r=cmd.ExecuteReader();
        var orders=new Dictionary<int,SupplierPendingOrder>();
        while(r.Read())
        {
            var id=r.GetInt32(0);
            if(!orders.TryGetValue(id,out var order))
            {
                var balance=new PurchaseIncomingOrder(r.GetString(1),r.GetString(2),r.GetInt32(3),r.GetString(4),
                    r.GetString(5),r.GetString(6),r.GetDecimal(7),r.GetDecimal(8),r.IsDBNull(9)?null:r.GetDateTime(9),r.GetDecimal(10));
                orders.Add(id,order=new(id,balance,r.GetString(11),r.GetBoolean(12)));
            }
            if(!r.IsDBNull(13))
                order.Deliveries.Add(new(r.GetString(13),r.GetDateTime(14),r.GetString(15),r.GetDecimal(16),r.GetDecimal(17)));
        }
        return orders.Values.Select(o=>o with{Deliveries=MergeSupplierDeliveries(o.Deliveries)}).ToList();
    }

    internal static List<SupplierOrderDelivery> MergeSupplierDeliveries(IEnumerable<SupplierOrderDelivery> deliveries)
        =>deliveries.GroupBy(d=>d.Number,StringComparer.OrdinalIgnoreCase).Select(g=>
        {
            var active=g.Where(d=>d.Status!="Cancelled").ToList();
            var quantities=active.Count>0?active:g.ToList();
            return new SupplierOrderDelivery(g.Key,g.Max(d=>d.Date),DeliveryNoteStatus(g.Select(d=>(d.Status,d.Received))),
                quantities.Sum(d=>d.Quantity),quantities.Sum(d=>d.Received));
        }).OrderBy(d=>d.Date).ThenBy(d=>d.Number).ToList();
}
