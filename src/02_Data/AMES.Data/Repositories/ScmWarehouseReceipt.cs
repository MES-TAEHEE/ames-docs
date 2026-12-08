using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public sealed record WarehouseReceiptItem(string Barcode, string PartNo, string PartName, decimal Quantity,
        string Unit, bool Received, bool ScanRequired, string? Location);
    public sealed record WarehouseReceipt(string Barcode, string NoteNumber, bool IsDeliveryNote,
        IReadOnlyList<WarehouseReceiptItem> Items);

    public WarehouseReceipt? FindWarehouseReceipt(string barcode)
    {
        barcode = WarehouseReceiptBarcode(barcode);
        using var connection = factory.OpenConnection();
        using var command = new SqlCommand("""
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
                ISNULL(i.ScanRequired,1),stock.LocationNo
            FROM dbo.SCM_DeliveryNote n
            JOIN dbo.SCM_DeliveryNoteDelivery nd ON nd.NoteID=n.NoteID
            JOIN dbo.SCM_Delivery d ON d.DeliveryID=nd.DeliveryID AND d.Status IN('Shipped','Received')
            JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
            JOIN dbo.SCM_DeliveryBox b ON b.DeliveryLineID=l.DeliveryLineID AND b.ActiveFlag=1
            LEFT JOIN dbo.MD_Item i ON i.ItemNo=b.ItemNo
            LEFT JOIN dbo.WH_Inventory stock ON stock.LotNo=b.BoxNumber AND stock.Qty>0
            OUTER APPLY(SELECT TOP(1) t.TransactionType FROM dbo.WH_InventoryTransaction t
                WHERE t.LotNo=b.BoxNumber AND ((t.TransactionType='IN' AND t.SourceType='SCM_DeliveryLine'
                    AND t.SourceID=l.DeliveryLineID) OR t.ReasonCode='INBOUND_CANCEL')
                ORDER BY t.TransactionID DESC) receipt
            WHERE n.NoteID=@NoteId AND (@IsNote=1 OR b.BoxNumber=@Barcode)
                AND NOT EXISTS(SELECT 1 FROM dbo.SCM_DeliveryNoteDelivery related
                    JOIN dbo.SCM_Delivery header ON header.DeliveryID=related.DeliveryID
                    WHERE related.NoteID=n.NoteID AND header.Status NOT IN('Shipped','Received'))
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
                reader.GetString(6),reader.GetBoolean(7),reader.GetBoolean(8),reader.IsDBNull(9)?null:reader.GetString(9)));
        } while (reader.Read());
        return new(barcode,note,isNote,items);
    }

    public int ReceiveWarehouseDelivery(string barcode, bool isDeliveryNote, string actor,
        IReadOnlyCollection<string> scannedItems, string? location)
    {
        barcode = WarehouseReceiptBarcode(barcode);
        location = location?.Trim();
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 20 || location?.Length > 50)
            throw new ArgumentException("Enter a valid operator and warehouse location.");
        return ReceiveInboundDocument(barcode,"LOCAL",actor,isDeliveryNote?scannedItems:[barcode],
            isDeliveryNote,confirmUnscanned:true,location:location ?? "",isUnitItem:!isDeliveryNote);
    }

    static string WarehouseReceiptBarcode(string barcode)
    {
        barcode = barcode.Trim();
        if (barcode.Length is < 1 or > 50) throw new ArgumentException("Enter a valid inbound barcode.");
        return barcode;
    }
}
