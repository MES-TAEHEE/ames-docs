using AMES.Data.Connection;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public record PurchaseLine(int Id, string Item, string Name, string Unit, decimal Quantity,
        decimal Price, decimal Received, int PoID = 0, string Version = "", bool ItemExists = true,
        bool ItemActive = true, string? MasterUnit = null, bool SupplierItemLinked = true);
    public record PurchaseOrder(string Number, string Vendor, DateTime Ordered, DateTime Due,
        string Destination, string Status, string Currency, List<PurchaseLine> Lines, string VendorName = "",
        DateTime? SupplierConfirmedAt = null, string? SupplierConfirmedBy = null, string CreatedBy = "", string? DataIssue = null);

    public sealed class PurchaseSupplierItemsException(string vendor, IReadOnlyList<string> items)
        : InvalidOperationException($"Supplier {vendor} cannot order these items: {string.Join(", ", items)}.")
    {
        public string Vendor { get; } = vendor;
        public IReadOnlyList<string> Items { get; } = items;
    }

    public static string PortalOrderStatus(bool cancelled, IEnumerable<(decimal Ordered, decimal Shipped, decimal Received)> lines)
    {
        if (cancelled) return "Cancelled";
        var items = lines.ToList();
        if (items.Count > 0 && items.All(x => x.Received >= x.Ordered)) return "Received";
        if (items.Any(x => x.Received > 0)) return "PartiallyReceived";
        if (items.Any(x => x.Shipped > 0)) return "Shipped";
        return "Published";
    }

    // SCM_Delivery.Status stays Shipped until the whole delivery is received, so a partial receipt is read from the quantities.
    public static string DeliveryNoteStatus(IEnumerable<(string Status, decimal Received)> deliveries)
    {
        var active = deliveries.Where(x => x.Status != "Cancelled").ToList();
        if (active.Count == 0) return "Cancelled";
        if (active.All(x => x.Status == "Received")) return "Received";
        if (active.Any(x => x.Status == "Received" || x.Received > 0)) return "PartiallyReceived";
        if (active.Any(x => x.Status == "Shipped")) return "Shipped";
        return "Registered";
    }

    public static string ProgressOrderStatus(string status, bool confirmed,
        IEnumerable<(decimal Ordered, decimal Shipped, decimal Received, decimal Registered)> lines)
    {
        if (status is "Draft" or "Cancelled") return status;
        var items = lines.ToList();
        if (items.Count > 0 && items.All(x => x.Received >= x.Ordered)) return "Received";
        if (items.Any(x => x.Received > 0)) return "PartiallyReceived";
        if (items.Any(x => x.Shipped > 0)) return "Shipped";
        if (items.Any(x => x.Registered > 0)) return "PreparingDelivery";
        return "Published";
    }

    public record PurchaseOrderFilter(string Search = "", string Vendor = "", string Creator = "", DateTime? From = null, DateTime? To = null, bool ByOrderDate = false);

    public List<PurchaseOrder> ListPurchaseOrders(bool portal = false, string? portalUserId = null, bool confirmedOnly = false, bool packableOnly = false, PurchaseOrderFilter? filter = null, bool hideConfiguredPortalOrders = false)
    {
        using var conn = factory.OpenConnection();
        var portalVisibility = portal && hideConfiguredPortalOrders
            ? """
              AND NOT EXISTS (
                  SELECT 1 FROM dbo.SYS_Config c
                  CROSS APPLY STRING_SPLIT(c.ConfigValue, ',') hidden
                  WHERE c.ConfigKey=CONCAT('PORTAL_HIDE_PO_',p.VendorID)
                    AND c.IsActive=1 AND TRIM(hidden.value)=p.PoNumber)
              """
            : "";
        using var cmd = new SqlCommand($"""
            SELECT p.PoID,p.PoNumber,p.PoLineNo,p.VendorID,p.ItemNo,i.ItemName,p.UnitCode,
                   p.OrderQty,p.UnitPrice,p.ReceivedQty,p.OrderDate,p.DueDate,p.Status,
                   p.Currency,p.DeliveryDestination,p.ScmRowVersion,v.VendorName,p.SupplierConfirmedAt,p.SupplierConfirmedBy,
                   CAST(CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS bit),p.CreatedBy,
                   ISNULL(i.ActiveFlag,1),i.DefaultUOM,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.SCM_ItemVendor m
                        WHERE m.ItemNo=p.ItemNo AND m.VendorID=p.VendorID AND m.ActiveFlag=1)
                        THEN 1 ELSE 0 END AS bit)
            FROM dbo.WH_PurchaseOrder p LEFT JOIN dbo.MD_Item i ON i.ItemNo=p.ItemNo
            LEFT JOIN dbo.MD_Vendor v ON v.VendorID=p.VendorID
            WHERE NULLIF(p.PoNumber,'') IS NOT NULL
              AND (@Vendor='' OR EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder q WHERE q.PoNumber=p.PoNumber AND q.VendorID=@Vendor))
              AND (@Creator='' OR EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder q WHERE q.PoNumber=p.PoNumber AND q.CreatedBy=@Creator))
              AND ((@From IS NULL AND @To IS NULL) OR EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder q
                  WHERE q.PoNumber=p.PoNumber AND (
                      (@ByOrderDate=1 AND (@From IS NULL OR q.OrderDate>=@From) AND (@To IS NULL OR q.OrderDate<DATEADD(day,1,@To)))
                      OR (@ByOrderDate=0 AND (@From IS NULL OR q.DueDate>=@From) AND (@To IS NULL OR q.DueDate<DATEADD(day,1,@To))))))
              AND (@Search='' OR CHARINDEX(@Search,p.PoNumber)>0 OR EXISTS (
                  SELECT 1 FROM dbo.WH_PurchaseOrder q LEFT JOIN dbo.MD_Item qi ON qi.ItemNo=q.ItemNo
                  LEFT JOIN dbo.MD_Vendor qv ON qv.VendorID=q.VendorID
                  WHERE q.PoNumber=p.PoNumber AND (CHARINDEX(@Search,q.ItemNo)>0 OR CHARINDEX(@Search,qi.ItemName)>0
                      OR CHARINDEX(@Search,q.VendorID)>0 OR CHARINDEX(@Search,qv.VendorName)>0)))
              AND (@ConfirmedOnly=0 OR (p.Status IN ('Open','Partial','Complete','Received')
                  AND NOT EXISTS (SELECT 1 FROM dbo.WH_PurchaseOrder d WHERE d.PoNumber=p.PoNumber
                      AND (d.Status IS NULL OR d.Status NOT IN ('Open','Partial','Complete','Received')))))
              AND (@PackableOnly=0 OR EXISTS (
                  SELECT 1 FROM dbo.WH_PurchaseOrder q
                  JOIN dbo.MD_Item qi ON qi.ItemNo=q.ItemNo AND ISNULL(qi.ActiveFlag,1)=1
                  LEFT JOIN dbo.SCM_ItemVendor qm ON qm.ItemNo=q.ItemNo AND qm.VendorID=q.VendorID
                  OUTER APPLY (SELECT COALESCE(SUM(l.Quantity-l.ReceivedQty),0) Qty FROM dbo.SCM_DeliveryLine l
                      JOIN dbo.SCM_Delivery d ON d.DeliveryID=l.DeliveryID WHERE l.PoID=q.PoID AND d.Status<>'Cancelled') pending
                  OUTER APPLY (SELECT COALESCE(SUM(b.Quantity),0) Qty FROM dbo.SCM_DeliveryBox b
                      WHERE b.PoID=q.PoID AND b.CaseNo IS NOT NULL AND b.DeliveryLineID IS NULL AND b.ActiveFlag=1) prepared
                  WHERE q.PoNumber=p.PoNumber AND q.Status IN ('Open','Partial')
                      AND ISNULL(qm.ActiveFlag,1)=1
                      AND COALESCE(q.OrderQty,0)-COALESCE(q.ReceivedQty,0)-pending.Qty-prepared.Qty>0))
              AND (@Portal=0 OR (
                  p.Status IN ('Open','Partial','Complete','Received','Cancelled')
                  AND NOT EXISTS (SELECT 1 FROM dbo.WH_PurchaseOrder d WHERE d.PoNumber=p.PoNumber AND (d.Status='Draft' OR d.Status IS NULL))
                  {portalVisibility}
                  AND ((
                      ISNULL(v.ActiveFlag,1)=1 AND EXISTS (
                          SELECT 1 FROM dbo.SCM_PortalVendorUser u
                          WHERE u.UserID=@UserID AND u.VendorID=p.VendorID AND u.ActiveFlag=1 AND u.LockedFlag=0
                      )
                  ))
              ))
            ORDER BY p.OrderDate DESC,p.PoNumber DESC,p.PoLineNo,p.PoID;
            """, conn);
        Filter(cmd,("@Portal", null,portal),("@UserID", "SCM_PortalVendorUser.UserID",portalUserId ?? ""),("@ConfirmedOnly", null,confirmedOnly),("@PackableOnly", null,packableOnly),("@ByOrderDate",null,filter?.ByOrderDate??false));
        Filter(cmd,("@Vendor","WH_PurchaseOrder.VendorID",filter?.Vendor ?? ""),("@Creator","WH_PurchaseOrder.CreatedBy",filter?.Creator ?? ""),
            ("@From","WH_PurchaseOrder.DueDate",(object?)filter?.From?.Date ?? DBNull.Value),("@To","WH_PurchaseOrder.DueDate",(object?)filter?.To?.Date ?? DBNull.Value));
        cmd.Parameters.Add("@Search",System.Data.SqlDbType.NVarChar,-1).Value=filter?.Search.Trim() ?? "";
        using var r = cmd.ExecuteReader();
        var orders = new Dictionary<string, PurchaseOrder>();
        while (r.Read())
        {
            string S(int i) => r.IsDBNull(i) ? "" : r.GetString(i);
            decimal D(int i) => r.IsDBNull(i) ? 0 : r.GetDecimal(i);
            var number = S(1);
            if (!orders.TryGetValue(number, out var order))
            {
                order = new(number, S(3), r.IsDBNull(10) ? DateTime.MinValue : r.GetDateTime(10),
                    r.IsDBNull(11) ? DateTime.MinValue : r.GetDateTime(11), S(14), S(12), S(13), [], S(16),
                    r.IsDBNull(17) ? null : r.GetDateTime(17), S(18), S(20));
                orders.Add(number, order);
            }
            // Mixed legacy line states are displayed as an in-progress order until every line is complete.
            if (order.Vendor != S(3) || order.Currency != S(13) || order.Destination != S(14)
                || order.Due != (r.IsDBNull(11) ? DateTime.MinValue : r.GetDateTime(11)))
                orders[number] = order = order with { DataIssue = "PO lines have different suppliers, destinations, currencies or due dates. Correct the source data before editing." };
            if (order.Status != S(12)) orders[number] = order = order with { Status = "Partial" };
            if (r.IsDBNull(17)) orders[number] = order = order with { SupplierConfirmedAt = null, SupplierConfirmedBy = null };
            order.Lines.Add(new(r.IsDBNull(2) ? r.GetInt32(0) : r.GetInt32(2), S(4), S(5), S(6),
                D(7), D(8), D(9), r.GetInt32(0), Convert.ToHexString((byte[])r[15]),r.GetBoolean(19),r.GetBoolean(21),S(22),r.GetBoolean(23)));
        }
        return orders.Values.ToList();
    }

    /// <summary>최소 주문수량(MD_Item.PoMinStock)보다 적은 줄이 있으면 저장하지 않는다(12-01 — 예외 승인 없음).</summary>
    public string SavePurchaseOrder(PurchaseOrder order, IReadOnlyDictionary<int,string> expectedVersions, string actor)
    {
        ValidateOrderValues(order);
        var number = string.IsNullOrEmpty(order.Number) ? ReservePurchaseOrderNumber() : order.Number;
        using var conn = factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var existing = LockPurchaseOrder(conn, tx, number, expectedVersions);
        if (existing.Any(x => x.Status != "Draft" || x.Received != 0))
            throw new InvalidOperationException("Only unreceived drafts may be edited.");
        if (existing.Count > 0) EnsureNoInboundReferences(conn, tx, number);
        ValidateOrderMasters(conn, tx, order);
        var minimums=ReadPurchaseMinimums(conn,tx,order.Lines);
        if(minimums.Count>0)throw new PurchaseMinimumException(minimums);
        foreach (var line in order.Lines)
        {
            using var cmd = new SqlCommand("""
                UPDATE dbo.WH_PurchaseOrder
                SET VendorID=@Vendor,ItemNo=@Item,OrderQty=@Qty,UnitCode=@Unit,UnitPrice=@Price,
                    OrderDate=@Ordered,DueDate=@Due,DeliveryDestination=@Destination,Status='Open',
                    ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
                WHERE PoNumber=@Number AND PoLineNo=@Line;
                IF @@ROWCOUNT=0
                    INSERT dbo.WH_PurchaseOrder(PoNumber,PoLineNo,VendorID,ItemNo,OrderQty,ReceivedQty,
                        UnitCode,UnitPrice,Currency,OrderDate,DueDate,Status,DeliveryDestination,CreatedBy,CreatedTS)
                    SELECT @Number,@Line,@Vendor,@Item,@Qty,0,@Unit,@Price,'USD',@Ordered,@Due,'Open',@Destination,@Actor,SYSDATETIME()
                    FROM dbo.MD_Item i WHERE i.ItemNo=@Item;
                """, conn, tx);
            Add(cmd, ("@Number", "WH_PurchaseOrder.PoNumber",number),("@Line", "WH_PurchaseOrder.PoLineNo",line.Id),("@Vendor", "WH_PurchaseOrder.VendorID",order.Vendor),("@Item", "WH_PurchaseOrder.ItemNo",line.Item),
                ("@Qty", "WH_PurchaseOrder.OrderQty",line.Quantity),("@Unit", "WH_PurchaseOrder.UnitCode",line.Unit),("@Price", "WH_PurchaseOrder.UnitPrice",line.Price),("@Ordered", "WH_PurchaseOrder.OrderDate",order.Ordered.Date),
                ("@Due", "WH_PurchaseOrder.DueDate",order.Due.Date),("@Destination", "WH_PurchaseOrder.DeliveryDestination",order.Destination.Trim()),("@Actor", "WH_PurchaseOrder.CreatedBy",actor));
            cmd.ExecuteNonQuery();
        }
        foreach (var removed in existing.Where(x => !order.Lines.Any(l => l.Id == x.LineNo)))
        {
            using var cmd = new SqlCommand("DELETE dbo.WH_PurchaseOrder WHERE PoID=@Id",conn,tx);
            Filter(cmd,("@Id", "WH_PurchaseOrder.PoID",removed.Id)); cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return number;
    }

    public decimal? FindPurchasePrice(string vendor, string item, string unit)
    {
        using var conn=factory.OpenConnection();
        using var cmd=new SqlCommand("""
            SELECT TOP(1) UnitPrice FROM dbo.WH_PurchaseOrder
            WHERE VendorID=@Vendor AND ItemNo=@Item AND UnitCode=@Unit AND Currency='USD'
                AND Status<>'Cancelled' AND UnitPrice>0
            ORDER BY OrderDate DESC,PoNumber DESC,PoID DESC;
            """,conn);
        Filter(cmd,("@Vendor","WH_PurchaseOrder.VendorID",vendor),("@Item","WH_PurchaseOrder.ItemNo",item),("@Unit","WH_PurchaseOrder.UnitCode",unit));
        return cmd.ExecuteScalar() is decimal price ? price : null;
    }

    public bool ConfirmSupplierOrder(string number, IReadOnlyDictionary<int,string> versions, string userId, string actor)
    {
        using var conn = factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var lines = LockPurchaseOrder(conn,tx,number,versions);
        if (lines.Count == 0 || lines.Any(x => x.Status is not ("Open" or "Partial")))
            throw new InvalidOperationException("Only issued orders can be confirmed.");
        using var cmd = new SqlCommand("""
            IF (SELECT COUNT(DISTINCT VendorID) FROM dbo.WH_PurchaseOrder WHERE PoNumber=@Number)<>1
                THROW 50030,'Order must belong to one vendor.',1;
            IF EXISTS (
                SELECT 1 FROM dbo.WH_PurchaseOrder p
                WHERE p.PoNumber=@Number AND NOT EXISTS (
                    SELECT 1 FROM dbo.SCM_PortalVendorUser m WITH(HOLDLOCK)
                    JOIN dbo.MD_Vendor v WITH(HOLDLOCK) ON v.VendorID=m.VendorID
                    WHERE m.UserID=@User AND m.VendorID=p.VendorID AND m.ActiveFlag=1 AND m.LockedFlag=0 AND ISNULL(v.ActiveFlag,1)=1
                )
            ) THROW 50031,'No confirmation permission.',1;
            IF EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder p WHERE p.PoNumber=@Number
                AND NOT EXISTS(SELECT 1 FROM dbo.MD_Item i WITH(HOLDLOCK) WHERE i.ItemNo=p.ItemNo))
                THROW 50032,'Order contains an item missing from Item Master. Ask EOS to correct the order.',1;
            IF NOT EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder WHERE PoNumber=@Number AND SupplierConfirmedAt IS NULL)
            BEGIN SELECT CAST(0 AS bit); RETURN; END;
            DECLARE @Now datetime2(7)=SYSDATETIME();
            UPDATE dbo.WH_PurchaseOrder SET SupplierConfirmedAt=@Now,SupplierConfirmedBy=@Actor,
                SupplierConfirmedUserID=@User,ModifiedBy=@Actor,ModifiedTS=@Now WHERE PoNumber=@Number;
            SELECT CAST(1 AS bit);
            """,conn,tx);
        Add(cmd,("@Number", "WH_PurchaseOrder.PoNumber",number),("@User", "WH_PurchaseOrder.SupplierConfirmedUserID",userId),("@Actor", "WH_PurchaseOrder.SupplierConfirmedBy",actor));
        var changed=(bool)cmd.ExecuteScalar()!;
        tx.Commit();
        return changed;
    }

    public void ChangePurchaseOrderStatus(PurchaseOrder order, IReadOnlyDictionary<int,string> expectedVersions, string status, string actor)
    {
        if (status is not ("Open" or "Cancelled")) throw new ArgumentException("Unsupported status.");
        using var conn = factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var existing = LockPurchaseOrder(conn, tx, order.Number, expectedVersions);
        if (existing.Count == 0 || existing.Any(x => x.Received != 0 ||
            (status == "Open" ? x.Status != "Draft" : x.Status is not ("Draft" or "Open"))))
            throw new InvalidOperationException("Order state changed or receipts already exist.");
        EnsureNoInboundReferences(conn, tx, order.Number);
        if (status == "Open") { ValidateOrderValues(order); ValidateOrderMasters(conn, tx, order); }
        using var cmd = new SqlCommand("UPDATE dbo.WH_PurchaseOrder SET Status=@Status,ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE PoNumber=@Number",conn,tx);
        Add(cmd,("@Status", "WH_PurchaseOrder.Status",status),("@Actor", "WH_PurchaseOrder.ModifiedBy",actor),("@Number", "WH_PurchaseOrder.PoNumber",order.Number));
        cmd.ExecuteNonQuery(); tx.Commit();
    }

    record LockedLine(int Id,int LineNo,string Status,decimal Received);
    static List<LockedLine> LockPurchaseOrder(SqlConnection conn, SqlTransaction tx, string number, IReadOnlyDictionary<int,string> versions)
    {
        using var cmd = new SqlCommand("SELECT PoID,PoLineNo,Status,ISNULL(ReceivedQty,0),ScmRowVersion FROM dbo.WH_PurchaseOrder WITH (UPDLOCK,HOLDLOCK) WHERE PoNumber=@Number",conn,tx);
        Filter(cmd,("@Number", "WH_PurchaseOrder.PoNumber",number));
        using var r = cmd.ExecuteReader();
        var result = new List<LockedLine>();
        while(r.Read())
        {
            var id = r.GetInt32(0);
            if (!versions.TryGetValue(id,out var version) || version != Convert.ToHexString((byte[])r[4]))
                throw new InvalidOperationException("Order changed. Reload before editing.");
            result.Add(new(id,r.IsDBNull(1) ? id : r.GetInt32(1),r.IsDBNull(2) ? "" : r.GetString(2),r.GetDecimal(3)));
        }
        if (result.Count != versions.Count) throw new InvalidOperationException("Order lines changed. Reload before editing.");
        return result;
    }

    static void EnsureNoInboundReferences(SqlConnection conn, SqlTransaction tx, string number)
    {
        // Zero stock still records a receipt; cancellation removes the inventory row.
        using var cmd = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.WH_Inventory w WITH (HOLDLOCK)
            WHERE w.InvoiceNo=@Number OR EXISTS (
                SELECT 1 FROM dbo.SCM_DeliveryBox b
                JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID
                JOIN dbo.WH_PurchaseOrder p ON p.PoID=l.PoID
                WHERE b.BoxNumber=w.LotNo AND p.PoNumber=@Number);
            """,conn,tx);
        Filter(cmd,("@Number", "WH_Inventory.InvoiceNo",number));
        if ((int)cmd.ExecuteScalar()! > 0) throw new InvalidOperationException("Order is linked to receiving.");
        using var deliveries = new SqlCommand("SELECT COUNT(*) FROM dbo.SCM_Delivery WHERE PoNumber=@Number AND Status<>'Cancelled'",conn,tx);
        Filter(deliveries,("@Number", "SCM_Delivery.PoNumber",number));
        if ((int)deliveries.ExecuteScalar()! > 0) throw new InvalidOperationException("Order has registered deliveries.");
    }

    static void ValidateOrderValues(PurchaseOrder order)
    {
        if (order.Currency != "USD" || string.IsNullOrWhiteSpace(order.Destination) || order.Destination.Length > 200 ||
            order.DataIssue is not null ||
            order.Ordered.Year < 1900 || order.Due < order.Ordered || order.Lines.Count == 0 ||
            order.Lines.Select(x => x.Id).Distinct().Count() != order.Lines.Count || order.Lines.Any(x => x.Id <= 0 ||
                !MasterDataRepository.IsQuantityUnit(x.Unit) || x.Quantity <= 0 || x.Quantity > 999999999.999m || decimal.Round(x.Quantity,string.Equals(x.Unit,"KG",StringComparison.OrdinalIgnoreCase)?6:3) != x.Quantity ||
                // 단가 소수 8자리(11-30, UnitPrice decimal(18,8)) — 운영 단위(KG) 단가를 기본 단위(G)로 바꿔 저장해도 금액이 그대로
                x.Price < 0 || x.Price > 9999999999.99999999m || decimal.Round(x.Price,8) != x.Price))
            throw new ArgumentException("Invalid order fields, quantity or price precision.");
    }

    static void ValidateOrderMasters(SqlConnection conn, SqlTransaction tx, PurchaseOrder order)
    {
        var unavailable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool unitMismatch = false;
        foreach(var line in order.Lines)
        {
            using var cmd = new SqlCommand("""
                SELECT CASE WHEN COUNT(*) <> 1 THEN -1
                            WHEN MAX(CASE WHEN ISNULL(i.DefaultUOM,'')=@Unit THEN 1 ELSE 0 END)=1 THEN 1
                            ELSE 0 END
                FROM dbo.SCM_ItemVendor m WITH (HOLDLOCK)
                JOIN dbo.MD_Item i WITH (HOLDLOCK) ON i.ItemNo=m.ItemNo
                JOIN dbo.MD_Vendor v WITH (HOLDLOCK) ON v.VendorID=m.VendorID
                WHERE m.VendorID=@Vendor AND m.ItemNo=@Item AND m.ActiveFlag=1
                  AND i.ItemType='MATERIAL' AND ISNULL(i.ActiveFlag,1)=1 AND ISNULL(v.ActiveFlag,1)=1;
                """,conn,tx);
            Filter(cmd,("@Vendor", "SCM_ItemVendor.VendorID",order.Vendor),("@Item", "SCM_ItemVendor.ItemNo",line.Item),("@Unit", "MD_Item.DefaultUOM",line.Unit));
            var result = (int)cmd.ExecuteScalar()!;
            if (result == -1) unavailable.Add(line.Item);
            if (result == 0) unitMismatch = true;
        }
        if (unavailable.Count > 0) throw new PurchaseSupplierItemsException(order.Vendor, unavailable.Order(StringComparer.OrdinalIgnoreCase).ToArray());
        if (unitMismatch) throw new InvalidOperationException("Vendor/item mapping or unit changed. Reload before saving.");
    }

    // SCM 공용 — 저장하는 명령은 Add(컬럼에 맞지 않는 값은 저장 전에 거부, ColumnParams.Add), 조회만 하는 명령은 Filter
    static void Add(SqlCommand cmd, params (string Name, string? Column, object? Value)[] values)
    { foreach(var (name,column,value) in values) { if (column is null) ColumnParams.AddFilter(cmd,name,null,value); else ColumnParams.Add(cmd,name,column,value); } }

    static void Filter(SqlCommand cmd, params (string Name, string? Column, object? Value)[] values)
    { foreach(var (name,column,value) in values) ColumnParams.AddFilter(cmd,name,column,value); }
}
