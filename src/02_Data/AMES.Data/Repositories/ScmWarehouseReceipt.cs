using System.Data;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record WarehouseReceiptItem(string Barcode, string PartNo, string PartName, decimal Quantity,
        string Unit, bool Received, bool ScanRequired, string? Location, bool HasStock)
    {
        public bool NeedsLocation => Received && HasStock && string.IsNullOrWhiteSpace(Location);
    }
    public sealed record WarehouseReceipt(string Barcode, string NoteNumber, bool IsDeliveryNote,
        IReadOnlyList<WarehouseReceiptItem> Items);
    public sealed record WarehouseReceiptNote(string Number, string Vendor, DateTime? ShipDate,
        int UnitItems, int ReceivedItems, int UnassignedItems);

    const string WarehouseReceiptRows = """
        FROM dbo.SCM_DeliveryNote n
        JOIN dbo.SCM_DeliveryNoteDelivery nd ON nd.NoteID=n.NoteID
        JOIN dbo.SCM_Delivery d ON d.DeliveryID=nd.DeliveryID AND d.Status IN('Shipped','Received')
        JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
        JOIN dbo.SCM_DeliveryBox b ON b.DeliveryLineID=l.DeliveryLineID AND b.ActiveFlag=1
        LEFT JOIN dbo.WH_Inventory stock ON stock.LotNo=b.BoxNumber AND stock.Qty>0
        OUTER APPLY(SELECT TOP(1) t.TransactionType FROM dbo.WH_InventoryTransaction t
            WHERE t.LotNo=b.BoxNumber AND ((t.TransactionType='IN' AND t.SourceType='SCM_DeliveryLine'
                AND t.SourceID=l.DeliveryLineID) OR t.ReasonCode='INBOUND_CANCEL')
            ORDER BY t.TransactionID DESC) receipt
        WHERE NOT EXISTS(SELECT 1 FROM dbo.SCM_DeliveryNoteDelivery related
            JOIN dbo.SCM_Delivery header ON header.DeliveryID=related.DeliveryID
            WHERE related.NoteID=n.NoteID AND header.Status NOT IN('Shipped','Received'))
        """;

    public List<WarehouseReceiptNote> ListWarehouseReceiptNotes()
    {
        using var connection = factory.OpenConnection();
        using var command = new SqlCommand($"""
            SET QUOTED_IDENTIFIER ON;
            SET ANSI_NULLS ON;
            WITH Notes AS (
                SELECT n.NoteNumber,MIN(d.VendorID) AS Vendor,MAX(COALESCE(d.ShipDate,CONVERT(date,d.ShippedAt))) AS ShipDate,
                    COUNT(*) AS UnitItems,SUM(CASE WHEN receipt.TransactionType='IN' THEN 1 ELSE 0 END) AS ReceivedItems,
                    SUM(CASE WHEN receipt.TransactionType='IN' AND stock.LotNo IS NOT NULL
                        AND NULLIF(LTRIM(RTRIM(stock.LocationNo)),'') IS NULL THEN 1 ELSE 0 END) AS UnassignedItems
                {WarehouseReceiptRows}
                GROUP BY n.NoteNumber
            )
            SELECT NoteNumber,Vendor,ShipDate,UnitItems,ReceivedItems,UnassignedItems
            FROM Notes
            ORDER BY CASE WHEN ReceivedItems<UnitItems THEN 0 WHEN UnassignedItems>0 THEN 1 ELSE 2 END,
                ShipDate DESC,NoteNumber DESC;
            """, connection);
        using var reader = command.ExecuteReader();
        var notes = new List<WarehouseReceiptNote>();
        while (reader.Read())
            notes.Add(new(reader.GetString(0),reader.GetString(1),reader.IsDBNull(2)?null:reader.GetDateTime(2),
                reader.GetInt32(3),reader.GetInt32(4),reader.GetInt32(5)));
        return notes;
    }

    public WarehouseReceipt? FindWarehouseReceipt(string barcode)
    {
        barcode = WarehouseReceiptBarcode(barcode);
        using var connection = factory.OpenConnection();
        using var command = new SqlCommand($"""
            SET QUOTED_IDENTIFIER ON;
            SET ANSI_NULLS ON;
            DECLARE @NoteId int=(SELECT NoteID FROM dbo.SCM_DeliveryNote WHERE NoteNumber=@Barcode);
            DECLARE @IsNote bit=CASE WHEN @NoteId IS NOT NULL THEN 1 ELSE 0 END;
            IF @IsNote=0
                SELECT TOP(1) @NoteId=n.NoteID
                FROM dbo.SCM_DeliveryBox b
                JOIN dbo.SCM_DeliveryLine l ON l.DeliveryLineID=b.DeliveryLineID
                JOIN dbo.SCM_DeliveryNoteDelivery n ON n.DeliveryID=l.DeliveryID
                WHERE b.BoxNumber=@Barcode AND b.ActiveFlag=1
                ORDER BY n.NoteID DESC;

            SELECT n.NoteNumber,@IsNote,b.BoxNumber,b.ItemNo,COALESCE(b.ItemName,b.ItemNo),b.Quantity,
                COALESCE(b.UnitCode,''),CAST(CASE WHEN receipt.TransactionType='IN' THEN 1 ELSE 0 END AS bit),
                ISNULL((SELECT i.ScanRequired FROM dbo.MD_Item i WHERE i.ItemNo=b.ItemNo),1),
                stock.LocationNo,CONVERT(bit,CASE WHEN stock.LotNo IS NOT NULL THEN 1 ELSE 0 END)
            {WarehouseReceiptRows}
                AND n.NoteID=@NoteId AND (@IsNote=1 OR b.BoxNumber=@Barcode)
            ORDER BY b.CaseNo,b.BoxSeq,b.BoxNumber;
            """, connection);
        Filter(command,("@Barcode",null,barcode));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var note = reader.GetString(0);
        var isNote = reader.GetBoolean(1);
        var items = new List<WarehouseReceiptItem>();
        do
        {
            items.Add(new(reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetDecimal(5),
                reader.GetString(6),reader.GetBoolean(7),reader.GetBoolean(8),reader.IsDBNull(9)?null:reader.GetString(9),reader.GetBoolean(10)));
        } while (reader.Read());
        return new(barcode,note,isNote,items);
    }

    public int ReceiveWarehouseDelivery(string barcode, bool isDeliveryNote, string actor, string? location)
    {
        barcode = WarehouseReceiptBarcode(barcode);
        location = location?.Trim();
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 20 || location?.Length > 50)
            throw new ArgumentException("Enter a valid operator and warehouse location.");
        return ReceiveInboundDocument(barcode,"LOCAL",actor,isDeliveryNote?null:[barcode],
            isDeliveryNote,confirmUnscanned:false,location:location ?? "",isUnitItem:!isDeliveryNote,
            receiveWholeNote:isDeliveryNote);
    }

    public int AssignWarehouseReceiptLocation(string noteNumber, IReadOnlyCollection<string> barcodes, string location, string actor)
    {
        noteNumber = WarehouseReceiptBarcode(noteNumber);
        location = WarehouseReceiptBarcode(location);
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 20)
            throw new ArgumentException("A signed-in operator is required.");

        var lots = barcodes.Select(WarehouseReceiptBarcode).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (lots.Length == 0) return 0;
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        WarehouseRepository.LockLinePicking(connection,transaction);
        foreach (var lot in lots)
        {
            using var check = new SqlCommand("""
                SELECT 1 FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK)
                WHERE LotNo=@Lot AND DeliveryNoteNo=@Note AND Qty>0 AND NULLIF(LTRIM(RTRIM(LocationNo)),'') IS NULL;
                """,connection,transaction);
            Filter(check,("@Lot","WH_Inventory.LotNo",lot),("@Note","WH_Inventory.DeliveryNoteNo",noteNumber));
            if (check.ExecuteScalar() is null)
                throw new InvalidOperationException("This Unit Item no longer has unassigned stock.");

            using var move = new SqlCommand(PdaWarehouseSql.InboundMove,connection,transaction){CommandTimeout=30};
            move.Parameters.Add("@ReceiveMode",SqlDbType.VarChar,10).Value = "LOCAL";
            move.Parameters.Add("@LotBarcode",SqlDbType.NVarChar,50).Value = lot;
            move.Parameters.Add("@LocationId",SqlDbType.VarChar,50).Value = location;
            move.Parameters.Add("@UserId",SqlDbType.VarChar,20).Value = actor;
            move.ExecuteNonQuery();
        }
        transaction.Commit();
        return lots.Length;
    }

    static string WarehouseReceiptBarcode(string barcode)
    {
        barcode = barcode.Trim();
        if (barcode.Length is < 1 or > 50) throw new ArgumentException("Enter a valid inbound barcode.");
        return barcode;
    }
}
