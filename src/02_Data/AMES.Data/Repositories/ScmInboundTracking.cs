using System.Data;
using AMES.Contracts.Dto;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ScmRepository
{
    public bool HasPendingInboundReceipts()
    {
        using var connection = factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT CONVERT(bit, CASE WHEN EXISTS(
                SELECT 1 FROM dbo.SCM_DeliveryNote n
                JOIN dbo.SCM_DeliveryNoteDelivery x ON x.NoteID=n.NoteID
                JOIN dbo.SCM_Delivery d ON d.DeliveryID=x.DeliveryID AND d.Status IN('Shipped','Received')
                JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
                LEFT JOIN dbo.SCM_DeliveryBox b ON b.DeliveryLineID=l.DeliveryLineID AND b.ActiveFlag=1
                OUTER APPLY(
                    SELECT TOP(1) t.TransactionType FROM dbo.WH_InventoryTransaction t
                    WHERE t.LotNo=b.BoxNumber AND ((t.TransactionType='IN' AND t.SourceType='SCM_DeliveryLine'
                        AND t.SourceID=l.DeliveryLineID) OR t.ReasonCode='INBOUND_CANCEL')
                    ORDER BY t.TransactionID DESC
                ) receipt
                WHERE n.ArrivedAt IS NOT NULL AND (l.ReceivedQty<l.Quantity
                    OR (b.BoxID IS NOT NULL AND COALESCE(receipt.TransactionType,'')<>'IN'))
            ) THEN 1 ELSE 0 END);
            """, connection);
        return (bool)cmd.ExecuteScalar()!;
    }

    public InboundArrivalDto CheckInboundArrival(string number)
    {
        number = number.Trim();
        if (number.Length is < 1 or > 30)
            throw new ArgumentException("Enter a valid Delivery Note barcode.");
        using var connection = factory.OpenConnection();
        using var cmd = new SqlCommand($"""
            DECLARE @NoteID int=(SELECT NoteID FROM dbo.SCM_DeliveryNote WHERE NoteNumber=@Number);
            {ValidateInboundNoteSql}
            SELECT n.NoteNumber,COALESCE(v.VendorName,n.VendorID),n.ArrivedAt
            FROM dbo.SCM_DeliveryNote n LEFT JOIN dbo.MD_Vendor v ON v.VendorID=n.VendorID
            WHERE n.NoteID=@NoteID;
            """, connection);
        Add(cmd, ("@Number", "SCM_DeliveryNote.NoteNumber", number));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new ArgumentException("Delivery Note is no longer available.");
        return new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    public bool SaveInboundTracking(string number, string actor, long? receiptVersion = null)
    {
        number = number.Trim();
        if (number.Length is < 1 or > 30 || string.IsNullOrWhiteSpace(actor) || actor.Length > 20 || receiptVersion is <= 0)
            throw new ArgumentException("Enter a valid Delivery Note barcode.");
        using var connection = factory.OpenConnection();
        using var transaction = connection.BeginTransaction(IsolationLevel.Serializable);
        using var cmd = new SqlCommand(SaveInboundTrackingSql, connection, transaction);
        Add(cmd, ("@Number", "SCM_DeliveryNote.NoteNumber", number),
            ("@Actor", "SCM_DeliveryNote.IssuedBy", actor), ("@Version", "WH_InventoryTransaction.TransactionID", (object?)receiptVersion ?? DBNull.Value));
        var changed = (bool)cmd.ExecuteScalar()!;
        transaction.Commit();
        return changed;
    }

    private const string ValidateInboundNoteSql = """
        DECLARE @Deliveries table(DeliveryID int PRIMARY KEY,Status varchar(20));
        INSERT @Deliveries
        SELECT d.DeliveryID,d.Status FROM dbo.SCM_DeliveryNoteDelivery x
        JOIN dbo.SCM_Delivery d ON d.DeliveryID=x.DeliveryID WHERE x.NoteID=@NoteID;
        IF NOT EXISTS(SELECT 1 FROM @Deliveries)
            THROW 51461,'Delivery Note was not found.',1;
        IF EXISTS(SELECT 1 FROM @Deliveries WHERE Status NOT IN('Shipped','Received'))
            THROW 51462,'Only shipped delivery notes can be tracked.',1;
        IF NOT EXISTS(SELECT 1 FROM @Deliveries d JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
                      JOIN dbo.SCM_DeliveryBox b ON b.DeliveryLineID=l.DeliveryLineID WHERE b.ActiveFlag=1)
            THROW 51462,'This delivery note has no active unit items.',1;
        """;

    internal static readonly string SaveInboundTrackingSql = $"""
        SET QUOTED_IDENTIFIER ON;
        SET ANSI_NULLS ON;
        SET XACT_ABORT ON;

        DECLARE @NoteID int, @Arrived datetime2(7), @ConfirmedVersion bigint;
        SELECT @NoteID=NoteID,@Arrived=ArrivedAt,@ConfirmedVersion=ConfirmedReceiptVersion
        FROM dbo.SCM_DeliveryNote WITH(UPDLOCK) WHERE NoteNumber=@Number;

        {ValidateInboundNoteSql}

        IF @Version IS NULL
        BEGIN
            IF @Arrived IS NOT NULL BEGIN SELECT CONVERT(bit,0); RETURN; END;
            UPDATE dbo.SCM_DeliveryNote SET ArrivedAt=SYSDATETIME(),ArrivedBy=@Actor WHERE NoteID=@NoteID;
        END
        ELSE
        BEGIN
            IF @Arrived IS NULL
                THROW 51463,'Scan the delivery note to record its arrival first.',1;

            IF EXISTS(SELECT 1 FROM @Deliveries d JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
                      WHERE l.ReceivedQty<l.Quantity)
                THROW 51464,'Some items have not been received. Refresh the list.',1;

            DECLARE @LatestVersion bigint, @MissingItems int;
            SELECT @LatestVersion=MAX(receipt.TransactionID),
                @MissingItems=SUM(CASE WHEN receipt.TransactionType='IN' THEN 0 ELSE 1 END)
            FROM @Deliveries d JOIN dbo.SCM_DeliveryLine l ON l.DeliveryID=d.DeliveryID
            JOIN dbo.SCM_DeliveryBox b ON b.DeliveryLineID=l.DeliveryLineID AND b.ActiveFlag=1
            OUTER APPLY(SELECT TOP(1) t.TransactionID,t.TransactionType FROM dbo.WH_InventoryTransaction t
                WHERE t.LotNo=b.BoxNumber AND ((t.TransactionType='IN' AND t.SourceType='SCM_DeliveryLine'
                    AND t.SourceID=l.DeliveryLineID) OR t.ReasonCode='INBOUND_CANCEL')
                ORDER BY t.TransactionID DESC) receipt;
            IF @MissingItems<>0 OR @LatestVersion IS NULL
                THROW 51464,'Some items have not been received. Refresh the list.',1;
            IF @LatestVersion<>@Version
                THROW 51465,'The receipt changed. Refresh the list before confirming.',1;
            IF @ConfirmedVersion=@Version BEGIN SELECT CONVERT(bit,0); RETURN; END;

            UPDATE dbo.SCM_DeliveryNote
            SET ReceiptConfirmedAt=SYSDATETIME(),ReceiptConfirmedBy=@Actor,ConfirmedReceiptVersion=@Version
            WHERE NoteID=@NoteID;
        END;
        SELECT CONVERT(bit,1);
        """;
}
