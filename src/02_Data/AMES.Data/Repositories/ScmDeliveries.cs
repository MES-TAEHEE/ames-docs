using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public record DeliveryInput(int PoID, decimal Quantity, string? VendorLotNo=null, DateTime? ProductionDate=null);
    public record ShipmentDelivery(string Number, string OrderNumber, string Version, IReadOnlyList<DeliveryInput> Lines);
    public sealed class PackingQuantityRequiredException() : InvalidOperationException("A positive packing quantity is required for every selected item.");
    public record SupplierDelivery(string Number, string OrderNumber, int PoID, int LineId,
        string Item, string Unit, DateTime Date, decimal Quantity, decimal Received, string Status, string Version, DateTime? ShipDate, DateTime? ShippedAt, string? ShippedBy, string VendorLotNo, DateTime ProductionDate, DateTime? LastReceivedAt = null);

    public List<SupplierDelivery> ListSupplierDeliveries(bool portal, string? userId, IReadOnlyCollection<int>? poIds = null,
        bool hideConfiguredDeliveries = false)
    {
        using var conn=factory.OpenConnection();
        var visibility = portal && hideConfiguredDeliveries
            ? """
              AND NOT EXISTS (
                  SELECT 1 FROM dbo.SYS_Config c
                  CROSS APPLY STRING_SPLIT(c.ConfigValue, ',') hidden
                  WHERE c.ConfigKey=CONCAT('PORTAL_HIDE_DELIVERY_',d.VendorID)
                    AND c.IsActive=1 AND TRIM(hidden.value)=d.DeliveryNumber)
              """
            : "";
        using var cmd=new SqlCommand($"""
            SELECT d.DeliveryNumber,d.PoNumber,p.PoID,ISNULL(p.PoLineNo,p.PoID),p.ItemNo,ISNULL(p.UnitCode,''),
                d.DeliveryDate,l.Quantity,l.ReceivedQty,d.Status,d.Version,d.ShipDate,d.ShippedAt,d.ShippedBy,
                COALESCE(l.VendorLotNo,CONVERT(char(8),d.DeliveryDate,112)),COALESCE(l.ProductionDate,d.DeliveryDate),receipt.LastReceivedAt
            FROM dbo.SCM_Delivery d JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
            JOIN dbo.WH_PurchaseOrder p ON p.PoID=l.PoID
            OUTER APPLY(SELECT MAX(t.CreatedTS) LastReceivedAt FROM dbo.WH_InventoryTransaction t
                WHERE t.SourceType='SCM_DeliveryLine' AND t.SourceID=l.DeliveryLineID AND t.TransactionType='IN') receipt
            WHERE (@PoIds IS NULL OR p.PoID IN (SELECT CONVERT(int,value) FROM OPENJSON(@PoIds)))
            AND (@Portal=0 OR EXISTS(
                SELECT 1 FROM dbo.SCM_PortalVendorUser m JOIN dbo.MD_Vendor v ON v.VendorID=m.VendorID
                WHERE m.UserID=@User AND m.VendorID=d.VendorID AND m.ActiveFlag=1 AND m.LockedFlag=0 AND ISNULL(v.ActiveFlag,1)=1))
            {visibility}
            ORDER BY d.DeliveryID DESC,l.DeliveryLineID
            """,conn);
        Filter(cmd,("@Portal", null,portal),("@User", "SCM_PortalVendorUser.UserID",userId??""));
        cmd.Parameters.Add("@PoIds",System.Data.SqlDbType.NVarChar,-1).Value=poIds is null ? DBNull.Value : System.Text.Json.JsonSerializer.Serialize(poIds);
        using var r=cmd.ExecuteReader(); var result=new List<SupplierDelivery>();
        while(r.Read()) result.Add(new(r.GetString(0),r.GetString(1),r.GetInt32(2),r.GetInt32(3),r.GetString(4),r.GetString(5),r.GetDateTime(6),r.GetDecimal(7),r.GetDecimal(8),r.GetString(9),Convert.ToHexString((byte[])r[10]),r.IsDBNull(11)?null:r.GetDateTime(11),r.IsDBNull(12)?null:r.GetDateTime(12),r.IsDBNull(13)?null:r.GetString(13),r.GetString(14),r.GetDateTime(15),r.IsDBNull(16)?null:r.GetDateTime(16)));
        return result;
    }

    public string RegisterSupplierDelivery(string number, DateTime date, IReadOnlyList<DeliveryInput> items,
        IReadOnlyDictionary<int,string> versions, Guid requestId, string userId, string actor,
        IReadOnlyList<string>? caseNumbers = null,
        IReadOnlyList<IReadOnlyList<CaseBoxInput>>? draftCases = null)
    {
        using var conn=factory.OpenConnection(); using var tx=conn.BeginTransaction();
        var result=RegisterSupplierDelivery(conn,tx,number,date,items,versions,requestId,userId,actor,caseNumbers,draftCases);
        tx.Commit(); return result;
    }

    static string RegisterSupplierDelivery(SqlConnection conn,SqlTransaction tx,string number,DateTime date,
        IReadOnlyList<DeliveryInput> items,IReadOnlyDictionary<int,string> versions,Guid requestId,string userId,string actor,
        IReadOnlyList<string>? caseNumbers=null,IReadOnlyList<IReadOnlyList<CaseBoxInput>>? draftCases=null,bool caseBatch=false,
        IReadOnlyList<LooseItemInput>? looseItems=null,bool shipImmediately=false)
    {
        if(requestId==Guid.Empty || items.Count==0 || items.Select(x=>x.PoID).Distinct().Count()!=items.Count ||
            items.Any(x=>x.Quantity<=0 || x.Quantity>999999999.999m || decimal.Round(x.Quantity,3)!=x.Quantity))
            throw new ArgumentException("Select lines and positive quantities with up to three decimal places.");
        ValidateDeliveryTrace(items);
        if(draftCases is not null && (caseNumbers is not null || draftCases.Count is <1 or >1000
            || draftCases.Any(c=>c is null || c.Count==0) || draftCases.Sum(c=>c.Count)>1000))
            throw new ArgumentException("Create 1 to 1,000 pallets containing at most 1,000 boxes.");
        // Serialize all registrations and cancellations for this PO before checking balances.
        using(var gate=new SqlCommand("SELECT PoID FROM dbo.WH_PurchaseOrder WITH(UPDLOCK,HOLDLOCK) WHERE PoNumber=@N",conn,tx))
        { Filter(gate,("@N", "WH_PurchaseOrder.PoNumber",number)); using var reader=gate.ExecuteReader(); while(reader.Read()){} }
        using(var auth=new SqlCommand("""
            IF NOT EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder WHERE PoNumber=@N)
                THROW 50032,'Order not found.',1;
            IF (SELECT COUNT(DISTINCT VendorID) FROM dbo.WH_PurchaseOrder WHERE PoNumber=@N)<>1
                THROW 50032,'Order must belong to one vendor.',1;
            IF EXISTS(SELECT 1 FROM dbo.WH_PurchaseOrder p WHERE p.PoNumber=@N AND NOT EXISTS(
                SELECT 1 FROM dbo.SCM_PortalVendorUser m WITH(HOLDLOCK)
                JOIN dbo.MD_Vendor v WITH(HOLDLOCK) ON v.VendorID=m.VendorID
                WHERE m.UserID=@U AND m.VendorID=p.VendorID AND m.ActiveFlag=1 AND m.LockedFlag=0 AND ISNULL(v.ActiveFlag,1)=1))
                THROW 50031,'Vendor access denied.',1;
            SELECT DeliveryNumber FROM dbo.SCM_Delivery WHERE RequestID=@Request AND PoNumber=@N AND CreatedUserID=@U;
            """,conn,tx))
        {
            Filter(auth,("@N", "WH_PurchaseOrder.PoNumber",number),("@U", "SCM_PortalVendorUser.UserID",userId),("@Request", "SCM_Delivery.RequestID",requestId));
            if(auth.ExecuteScalar() is string previous)return previous;
        }
        var locked=LockPurchaseOrder(conn,tx,number,versions);
        if(locked.Any(x=>x.Status is not ("Open" or "Partial" or "Complete" or "Received")))
            throw new InvalidOperationException("Order is not issued.");
        using(var confirmed=new SqlCommand("""
            SELECT COUNT(*) FROM dbo.WH_PurchaseOrder WHERE PoNumber=@N
              AND (@Date<OrderDate OR @Date<CONVERT(date,SYSDATETIME())
                   OR (@Ship=1 AND OrderDate>CONVERT(date,SYSDATETIME())));
            """,conn,tx))
        {Filter(confirmed,("@N", "WH_PurchaseOrder.PoNumber",number),("@Date", "WH_PurchaseOrder.OrderDate",date.Date),("@Ship", null,shipImmediately));if((int)confirmed.ExecuteScalar()!>0)throw new InvalidOperationException("Check the order and delivery dates.");}
        if(draftCases is not null)
            caseNumbers=draftCases.Select(boxes=>CreatePreparedCase(conn,tx,number,boxes,userId)).ToArray();
        if(caseNumbers is not null) ValidatePreparedCases(conn,tx,number,caseNumbers,items,caseBatch);
        foreach(var item in items)
        {
            if(caseNumbers is null && looseItems is null)
            using(var packing=new SqlCommand("""
                SELECT m.PackingQty FROM dbo.WH_PurchaseOrder p
                JOIN dbo.SCM_ItemVendor m WITH(HOLDLOCK) ON m.ItemNo=p.ItemNo AND m.VendorID=p.VendorID
                WHERE p.PoID=@ID AND p.PoNumber=@N AND m.ActiveFlag=1 AND m.PackingQty>0;
                """,conn,tx))
            {
                Filter(packing,("@ID", "WH_PurchaseOrder.PoID",item.PoID),("@N", "WH_PurchaseOrder.PoNumber",number));
                if(packing.ExecuteScalar() is not decimal) throw new PackingQuantityRequiredException();
            }
            using var available=new SqlCommand("""
                SELECT p.OrderQty-ISNULL(p.ReceivedQty,0)-ISNULL((
                    SELECT SUM(l.Quantity-l.ReceivedQty) FROM dbo.SCM_DeliveryLine l
                    JOIN dbo.SCM_Delivery d ON d.DeliveryID=l.DeliveryID
                    WHERE l.PoID=p.PoID AND d.Status<>'Cancelled'),0)
                    -CASE WHEN @FromCases=1 THEN 0 ELSE COALESCE((SELECT SUM(b.Quantity) FROM dbo.SCM_DeliveryBox b
                        WHERE b.PoID=p.PoID AND b.CaseNo IS NOT NULL AND b.DeliveryLineID IS NULL AND b.ActiveFlag=1),0) END
                FROM dbo.WH_PurchaseOrder p JOIN dbo.MD_Item i WITH(HOLDLOCK) ON i.ItemNo=p.ItemNo
                WHERE p.PoID=@ID AND p.PoNumber=@N AND p.Status IN ('Open','Partial');
                """,conn,tx);
            Filter(available,("@ID", "WH_PurchaseOrder.PoID",item.PoID),("@N", "WH_PurchaseOrder.PoNumber",number),("@FromCases", null,caseNumbers is not null));
            if(available.ExecuteScalar() is not decimal remaining || item.Quantity>remaining)
                throw new InvalidOperationException("Line unavailable or delivery quantity exceeds remaining balance.");
        }
        // Temporary unique number is replaced in the same transaction with the generated identity.
        using var header=new SqlCommand("""
            DECLARE @Now datetime2=SYSDATETIME();
            INSERT dbo.SCM_Delivery(DeliveryNumber,RequestID,PoNumber,VendorID,DeliveryDate,CreatedBy,CreatedUserID,
                Status,ShipDate,ShippedAt,ShippedBy,ShippedUserID)
            OUTPUT INSERTED.DeliveryID
            SELECT @Temp,@Request,@N,MIN(VendorID),@Date,@Actor,@User,
                CASE WHEN @Ship=1 THEN 'Shipped' ELSE 'Registered' END,
                CASE WHEN @Ship=1 THEN CONVERT(date,@Now) END,CASE WHEN @Ship=1 THEN @Now END,
                CASE WHEN @Ship=1 THEN @Actor END,CASE WHEN @Ship=1 THEN @User END
            FROM dbo.WH_PurchaseOrder WHERE PoNumber=@N;
            """,conn,tx);
        Add(header,("@Temp", "SCM_Delivery.DeliveryNumber",Guid.NewGuid().ToString("N")[..30]),("@Request", "SCM_Delivery.RequestID",requestId),("@N", "SCM_Delivery.PoNumber",number),("@Date", "SCM_Delivery.DeliveryDate",date.Date),("@Actor", "SCM_Delivery.CreatedBy",actor),("@User", "SCM_Delivery.CreatedUserID",userId));
        Filter(header,("@Ship", null,shipImmediately));
        var id=(int)header.ExecuteScalar()!;
        using var assign=new SqlCommand("UPDATE dbo.SCM_Delivery SET DeliveryNumber=CONCAT('DN-',CONVERT(char(8),CreatedTS,112),'-',@ID) OUTPUT INSERTED.DeliveryNumber WHERE DeliveryID=@ID",conn,tx);
        Filter(assign,("@ID", "SCM_Delivery.DeliveryID",id)); var deliveryNumber=(string)assign.ExecuteScalar()!;
        foreach(var item in items)
        {
            using var line=new SqlCommand("INSERT dbo.SCM_DeliveryLine(DeliveryID,PoID,Quantity,VendorLotNo,ProductionDate) VALUES(@D,@P,@Q,@Lot,@Prod)",conn,tx);
            Add(line,("@D", "SCM_DeliveryLine.DeliveryID",id),("@P", "SCM_DeliveryLine.PoID",item.PoID),("@Q", "SCM_DeliveryLine.Quantity",item.Quantity),("@Lot", "SCM_DeliveryLine.VendorLotNo",DeliveryLot(item,date)),("@Prod", "SCM_DeliveryLine.ProductionDate",(item.ProductionDate??date).Date));line.ExecuteNonQuery();
        }
        if(looseItems is not null) InsertLooseLabels(conn,tx,id,looseItems);
        else if(caseNumbers is null) SyncDeliveryBoxes(conn,tx,id);
        else AttachPreparedCases(conn,tx,id,caseNumbers,!caseBatch);
        using var touch=new SqlCommand("UPDATE dbo.WH_PurchaseOrder SET ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE PoNumber=@N",conn,tx);
        Add(touch,("@Actor", "WH_PurchaseOrder.ModifiedBy",actor),("@N", "WH_PurchaseOrder.PoNumber",number));touch.ExecuteNonQuery();
        return deliveryNumber;
    }
    public void UpdateSupplierDelivery(string deliveryNumber, DateTime date, IReadOnlyList<DeliveryInput> items,
        string version, IReadOnlyDictionary<int,string> orderVersions, string userId, string actor,
        bool cancel=false, bool ship=false)
    {
        ValidateDeliveryUpdate(items,cancel,ship);
        using var conn=factory.OpenConnection(); using var tx=conn.BeginTransaction();
        UpdateSupplierDelivery(conn,tx,deliveryNumber,date,items,version,orderVersions,userId,actor,cancel,ship);
        tx.Commit();
    }

    public void ConfirmSupplierShipment(IReadOnlyList<ShipmentDelivery> deliveries, DateTime date,
        IReadOnlyDictionary<string,IReadOnlyDictionary<int,string>> orderVersions, string userId, string actor)
    {
        if (deliveries.Count==0 || deliveries.Select(d=>d.Number).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=deliveries.Count)
            throw new ArgumentException("Select deliveries to confirm shipment.");
        foreach(var delivery in deliveries)ValidateDeliveryUpdate(delivery.Lines,false,true);
        using var conn=factory.OpenConnection(); using var tx=conn.BeginTransaction();
        // Lock and validate each PO once: several deliveries in a note may share it.
        var lockedOrders=new Dictionary<string,List<LockedLine>>(StringComparer.OrdinalIgnoreCase);
        foreach(var number in deliveries.Select(d=>d.OrderNumber).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if(!orderVersions.TryGetValue(number,out var versions)) throw new InvalidOperationException("Order changed. Refresh the list.");
            lockedOrders.Add(number,LockPurchaseOrder(conn,tx,number,versions));
        }
        foreach(var delivery in deliveries.OrderBy(d=>d.Number,StringComparer.OrdinalIgnoreCase))
            UpdateSupplierDelivery(conn,tx,delivery.Number,date,delivery.Lines,delivery.Version,
                orderVersions[delivery.OrderNumber],userId,actor,ship:true,lockedOrders:lockedOrders);
        tx.Commit();
    }

    static void UpdateSupplierDelivery(SqlConnection conn, SqlTransaction tx, string deliveryNumber, DateTime date,
        IReadOnlyList<DeliveryInput> items, string version, IReadOnlyDictionary<int,string> orderVersions,
        string userId, string actor, bool cancel=false, bool ship=false,
        IReadOnlyDictionary<string,List<LockedLine>>? lockedOrders=null)
    {
        string number;
        using(var lookup=new SqlCommand("SELECT PoNumber FROM dbo.SCM_Delivery WHERE DeliveryNumber=@D",conn,tx))
        {Filter(lookup,("@D", "SCM_Delivery.DeliveryNumber",deliveryNumber));number=lookup.ExecuteScalar() as string ?? throw new InvalidOperationException("Delivery not found.");}
        var locked=lockedOrders is null ? LockPurchaseOrder(conn,tx,number,orderVersions)
            : lockedOrders.TryGetValue(number,out var order) ? order : throw new InvalidOperationException("Delivery order changed. Refresh the list.");
        using var check=new SqlCommand("""
            IF EXISTS(SELECT 1 FROM dbo.SCM_Delivery d WHERE d.DeliveryNumber=@D AND NOT EXISTS(
                SELECT 1 FROM dbo.SCM_PortalVendorUser m WITH(HOLDLOCK) JOIN dbo.MD_Vendor v WITH(HOLDLOCK) ON v.VendorID=m.VendorID
                WHERE m.UserID=@U AND m.VendorID=d.VendorID AND m.ActiveFlag=1 AND m.LockedFlag=0 AND ISNULL(v.ActiveFlag,1)=1))
                THROW 50031,'Vendor access denied.',1;
            SELECT DeliveryID,Version,Status FROM dbo.SCM_Delivery WITH(UPDLOCK,HOLDLOCK) WHERE DeliveryNumber=@D;
            """,conn,tx);
        Filter(check,("@D", "SCM_Delivery.DeliveryNumber",deliveryNumber),("@U", "SCM_PortalVendorUser.UserID",userId));
        int id;
        using(var r=check.ExecuteReader())
        {
            if(!r.Read() || Convert.ToHexString((byte[])r[1])!=version || r.GetString(2)!="Registered")
                throw new InvalidOperationException("Delivery changed or is no longer editable. Reload.");
            id=r.GetInt32(0);
        }
        if(!cancel && !ship)
        {
            using var issued=new SqlCommand("SELECT COUNT(*) FROM dbo.SCM_Delivery d WHERE d.DeliveryID=@ID AND (d.NoteSnapshot IS NOT NULL OR EXISTS(SELECT 1 FROM dbo.SCM_DeliveryNoteDelivery n WHERE n.DeliveryID=d.DeliveryID))",conn,tx);
            Filter(issued,("@ID", "SCM_Delivery.DeliveryID",id));
            if((int)issued.ExecuteScalar()!>0)
                throw new InvalidOperationException("The Delivery Note has been issued. Cancel and recreate the delivery to change its contents.");
        }
        // Include depleted stock and voided boxes so receipt links cannot be edited away.
        using(var inbound=new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.SCM_DeliveryLine WITH(UPDLOCK,HOLDLOCK) WHERE DeliveryID=@ID AND ReceivedQty>0)
                 + (SELECT COUNT(*) FROM dbo.WH_Inventory w WITH(HOLDLOCK)
                    JOIN dbo.SCM_DeliveryBox b ON b.BoxNumber=w.LotNo
                    JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID
                    WHERE l.DeliveryID=@ID);
            """,conn,tx))
        {Filter(inbound,("@ID", "SCM_DeliveryLine.DeliveryID",id));if((int)inbound.ExecuteScalar()!>0)throw new InvalidOperationException("Delivery is linked to receiving.");}
        if(!cancel)
        {
            if(locked.Count==0 || locked.Any(x=>x.Status is not ("Open" or "Partial" or "Complete" or "Received")))
                throw new InvalidOperationException("Order is no longer issued.");
            using(var dates=new SqlCommand("SELECT COUNT(*) FROM dbo.WH_PurchaseOrder WHERE PoNumber=@N AND (@Date<OrderDate OR (@Ship=0 AND @Date<CONVERT(date,SYSDATETIME())) OR (@Ship=1 AND @Date>CONVERT(date,SYSDATETIME())))",conn,tx))
            {Filter(dates,("@N", "WH_PurchaseOrder.PoNumber",number),("@Date", "WH_PurchaseOrder.OrderDate",date.Date),("@Ship", null,ship));if((int)dates.ExecuteScalar()!>0)throw new InvalidOperationException("Invalid delivery date.");}
            var existing=new HashSet<int>();
            using(var lineIds=new SqlCommand("SELECT PoID FROM dbo.SCM_DeliveryLine WHERE DeliveryID=@ID",conn,tx))
            {Filter(lineIds,("@ID", "SCM_DeliveryLine.DeliveryID",id));using var r=lineIds.ExecuteReader();while(r.Read())existing.Add(r.GetInt32(0));}
            if(!existing.SetEquals(items.Select(x=>x.PoID)))throw new InvalidOperationException("Delivery lines changed. Reload.");
            using(var cases=new SqlCommand("""
                SELECT COUNT(*) FROM dbo.SCM_DeliveryBox b JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID
                WHERE l.DeliveryID=@ID AND b.CaseNo IS NOT NULL AND b.ActiveFlag=1;
                """,conn,tx))
            {
                Filter(cases,("@ID", "SCM_DeliveryLine.DeliveryID",id));
                if((int)cases.ExecuteScalar()!>0)
                {
                    using var totals=new SqlCommand("SELECT PoID,Quantity FROM dbo.SCM_DeliveryLine WHERE DeliveryID=@ID",conn,tx);
                    Filter(totals,("@ID", "SCM_DeliveryLine.DeliveryID",id));using var r=totals.ExecuteReader();
                    while(r.Read()) if(!items.Any(i=>i.PoID==r.GetInt32(0)&&i.Quantity==r.GetDecimal(1)))
                        throw new InvalidOperationException("Pallet delivery quantities are fixed. Cancel the delivery to select different pallets.");
                }
            }
            foreach(var item in items)
            {
                using var balance=new SqlCommand("""
                    SELECT p.OrderQty-ISNULL(p.ReceivedQty,0)-ISNULL((
                        SELECT SUM(l.Quantity-l.ReceivedQty) FROM dbo.SCM_DeliveryLine l JOIN dbo.SCM_Delivery d ON d.DeliveryID=l.DeliveryID
                        WHERE l.PoID=p.PoID AND d.Status<>'Cancelled' AND d.DeliveryID<>@ID),0)
                        -COALESCE((SELECT SUM(b.Quantity) FROM dbo.SCM_DeliveryBox b WHERE b.PoID=p.PoID
                            AND b.CaseNo IS NOT NULL AND b.DeliveryLineID IS NULL AND b.ActiveFlag=1),0)
                    FROM dbo.WH_PurchaseOrder p JOIN dbo.SCM_Delivery d ON d.DeliveryID=@ID AND d.VendorID=p.VendorID
                    WHERE p.PoID=@P AND p.PoNumber=@N AND p.Status IN ('Open','Partial');
                    """,conn,tx);
                Filter(balance,("@ID", "SCM_Delivery.DeliveryID",id),("@P", "WH_PurchaseOrder.PoID",item.PoID),("@N", "WH_PurchaseOrder.PoNumber",number));
                if(balance.ExecuteScalar() is not decimal available || item.Quantity>available)
                    throw new InvalidOperationException("Quantity exceeds available balance.");
                using var update=new SqlCommand("""
                    IF @Ship=1 AND NOT EXISTS(SELECT 1 FROM dbo.SCM_DeliveryLine WHERE DeliveryID=@ID AND PoID=@P AND Quantity=@Q)
                        THROW 50032,'Ship only saved delivery quantities. Reload.',1;
                    IF @Ship=0 UPDATE dbo.SCM_DeliveryLine SET Quantity=@Q,VendorLotNo=@Lot,ProductionDate=@Prod WHERE DeliveryID=@ID AND PoID=@P;
                    """,conn,tx);
                Add(update,("@Q", "SCM_DeliveryLine.Quantity",item.Quantity),("@ID", "SCM_DeliveryLine.DeliveryID",id),("@P", "SCM_DeliveryLine.PoID",item.PoID),("@Ship", null,ship),("@Lot", "SCM_DeliveryLine.VendorLotNo",DeliveryLot(item,date)),("@Prod", "SCM_DeliveryLine.ProductionDate",(item.ProductionDate??date).Date));update.ExecuteNonQuery();
            }
        }
        if(!cancel && !ship) SyncDeliveryBoxes(conn,tx,id);
        if(cancel)
        {
            using var sharedCase=new SqlCommand("""
                SELECT COUNT(*) FROM dbo.SCM_DeliveryBox b
                JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID
                WHERE l.DeliveryID=@ID AND b.ActiveFlag=1 AND EXISTS(
                    SELECT 1 FROM dbo.SCM_DeliveryBox otherBox
                    JOIN dbo.SCM_DeliveryLine otherLine ON otherLine.DeliveryLineID=otherBox.DeliveryLineID
                    WHERE otherBox.CaseNo=b.CaseNo AND otherBox.ActiveFlag=1 AND otherLine.DeliveryID<>@ID);
                """,conn,tx);
            Filter(sharedCase,("@ID", "SCM_DeliveryLine.DeliveryID",id));
            if((int)sharedCase.ExecuteScalar()!>0)
                throw new InvalidOperationException("This delivery shares a Pallet with another PO. It cannot be cancelled separately.");
            // Keep the cancelled document links for history; do not leave orphaned prepared cases.
            using var voidBoxes=new SqlCommand("UPDATE b SET ActiveFlag=0,VoidedTS=SYSDATETIME() FROM dbo.SCM_DeliveryBox b JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID WHERE l.DeliveryID=@ID AND b.ActiveFlag=1",conn,tx);
            Filter(voidBoxes,("@ID", "SCM_DeliveryLine.DeliveryID",id));voidBoxes.ExecuteNonQuery();
        }
        using var header=new SqlCommand("""
            UPDATE dbo.SCM_Delivery SET DeliveryDate=CASE WHEN @Cancel=1 OR @Ship=1 THEN DeliveryDate ELSE @Date END,
                Status=CASE WHEN @Cancel=1 THEN 'Cancelled' WHEN @Ship=1 THEN 'Shipped' ELSE Status END,
                ShipDate=CASE WHEN @Ship=1 THEN @Date ELSE ShipDate END,
                ShippedAt=CASE WHEN @Ship=1 THEN SYSDATETIME() ELSE ShippedAt END,
                ShippedBy=CASE WHEN @Ship=1 THEN @Actor ELSE ShippedBy END,
                ShippedUserID=CASE WHEN @Ship=1 THEN @U ELSE ShippedUserID END,
                ModifiedBy=@Actor,ModifiedUserID=@U,ModifiedTS=SYSDATETIME() WHERE DeliveryID=@ID;
            UPDATE dbo.WH_PurchaseOrder SET ModifiedBy=@Actor,ModifiedTS=SYSDATETIME() WHERE PoNumber=@N;
            """,conn,tx);
        Add(header,("@ID", "SCM_Delivery.DeliveryID",id),("@Date", null,date.Date),("@Cancel", null,cancel),("@Ship", null,ship),("@Actor", "SCM_Delivery.ModifiedBy",actor),("@U", "SCM_Delivery.ModifiedUserID",userId),("@N", "SCM_Delivery.PoNumber",number));header.ExecuteNonQuery();
    }

    static void ValidateDeliveryUpdate(IReadOnlyList<DeliveryInput> items,bool cancel,bool ship)
    {
        if(ship && cancel)throw new ArgumentException("Invalid shipping date or operation.");
        if(!cancel && (items.Count==0 || items.Select(x=>x.PoID).Distinct().Count()!=items.Count ||
            items.Any(x=>x.Quantity<=0 || x.Quantity>999999999.999m || decimal.Round(x.Quantity,3)!=x.Quantity)))
            throw new ArgumentException("Invalid delivery quantities.");
        ValidateDeliveryTrace(items);
    }

    static string DeliveryLot(DeliveryInput item,DateTime date) => string.IsNullOrWhiteSpace(item.VendorLotNo)
        ? date.ToString("yyyyMMdd",System.Globalization.CultureInfo.InvariantCulture) : item.VendorLotNo.Trim();
    static void ValidateDeliveryTrace(IReadOnlyList<DeliveryInput> items)
    {
        if(items.Any(x=>(x.VendorLotNo?.Trim().Length??0)>30))
            throw new ArgumentException("Vendor LOT must be at most 30 characters.");
    }

}
