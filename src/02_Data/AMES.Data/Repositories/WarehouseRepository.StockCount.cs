using AMES.Contracts.Dto;
using AMES.Contracts.Formatting;
using AMES.Data.Connection;
using Microsoft.Data.SqlClient;
using System.Data;

namespace AMES.Data.Repositories;

public sealed partial class WarehouseRepository
{
    public sealed record StockCountAdjustmentLog(DateTime? At, string? Worker, decimal? QtyBefore,
        decimal? QtyAfter, string? ReasonCode, string? Note);
    public sealed record StockCountDetail(StockCountRow Count, string AreaCode, string AreaName, string ItemCategory,
        string? VendorCode, DateTime? ReceivedAt, string? NoteNo, string? InvoiceNo);

    const string CountableStock = """
        INNER JOIN dbo.MD_Item M ON M.ItemNo COLLATE DATABASE_DEFAULT=W.PartNo COLLATE DATABASE_DEFAULT
        WHERE W.Qty>=0 AND W.UnitType<>'PALLET'
          AND (CASE WHEN UPPER(TRIM(M.ItemType)) IN('ASSY','SUB') THEN 1 ELSE 0 END)=@FinishedGoods
          AND NOT EXISTS(SELECT 1 FROM dbo.WH_Inventory child WHERE child.ParentLotNo=W.LotNo)
        """;

    const string StockCountColumns = """
        W.LotNo,W.PartNo,COALESCE(NULLIF(W.PartName,''),M.ItemName,W.PartNo),W.LocationNo,W.Qty,
        COALESCE(NULLIF(TRIM(M.DefaultUOM),''),'EA'),COALESCE(UPPER(TRIM(M.ItemType)),'')
        """;

    public List<StockCountRow> ListStockCount(bool finishedGoods)
    {
        using var connection = _factory.OpenConnection();
        using var command = new SqlCommand($"""
            SELECT {StockCountColumns},S.ScannedAt,S.ScannedBy
            FROM dbo.WH_Inventory W
            OUTER APPLY(SELECT TOP(1) ScannedAt,ScannedBy FROM dbo.WH_StockCountScan
                WHERE LotNo=W.LotNo ORDER BY ScanID DESC) S
            {CountableStock}
            ORDER BY S.ScannedAt DESC,W.PartNo,W.LotNo;
            """, connection);
        command.Parameters.Add("@FinishedGoods",SqlDbType.Bit).Value = finishedGoods;
        var rows = new List<StockCountRow>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) rows.Add(ReadStockCount(reader, reader[7] as DateTime?, reader[8] as string));
        return rows;
    }

    public List<StockCountDetail> ListStockCountDetails(bool finishedGoods)
        => Query($"""
            SELECT {StockCountColumns}, S.ScannedAt, S.ScannedBy, L.AreaCode,
                COALESCE(A.CodeName,L.AreaCode) AS AreaName,M.ItemCategory,COALESCE(LL.VendorID,D.VendorID) AS VendorID,
                W.ReceivedAt,W.DeliveryNoteNo,W.InvoiceNo
            FROM dbo.WH_Inventory W
            LEFT JOIN dbo.MD_Location L ON L.LocationID=W.LocationNo
            LEFT JOIN dbo.WH_LocalLabel LL ON LL.Barcode=W.LotNo AND LL.ItemNo=W.PartNo
            OUTER APPLY(SELECT TOP(1) CodeName FROM dbo.MD_CodeItem
                WHERE GroupCode='WH_AREA' AND CodeValue=L.AreaCode ORDER BY CodeID) A
            OUTER APPLY(SELECT TOP(1) VendorID FROM dbo.SCM_DeliveryNote
                WHERE NoteNumber=W.DeliveryNoteNo ORDER BY NoteID) D
            OUTER APPLY(SELECT TOP(1) ScannedAt,ScannedBy FROM dbo.WH_StockCountScan
                WHERE LotNo=W.LotNo ORDER BY ScanID DESC) S
            {CountableStock}
            ORDER BY S.ScannedAt DESC,W.PartNo,W.LotNo;
            """, r => new StockCountDetail(ReadStockCount(r, r[7] as DateTime?, r[8] as string),
                GetString(r,"AreaCode") ?? "", GetString(r,"AreaName") ?? "", GetString(r,"ItemCategory") ?? "",
                GetString(r,"VendorID"), GetDateTime(r,"ReceivedAt"), GetString(r,"DeliveryNoteNo"), GetString(r,"InvoiceNo")),
            ("@FinishedGoods", null, finishedGoods));

    public List<StockCountAdjustmentLog> ListStockCountAdjustments(string lot, string part)
        => Query("""
            SELECT TransactionTime,COALESCE(NULLIF(OperatorID,''),CreatedBy) AS Worker,
                QtyBefore,QtyAfter,ReasonCode,Note
            FROM dbo.WH_InventoryTransaction
            WHERE LotNo=@Lot AND PartNo=@Part AND TransactionType='ADJ'
              AND ISNULL(ReasonCode,'')<>'INBOUND_CANCEL'
            ORDER BY TransactionTime DESC,TransactionID DESC;
            """,r=>new StockCountAdjustmentLog(GetDateTime(r,"TransactionTime"),GetString(r,"Worker"),
                GetNullableDecimal(r,"QtyBefore"),GetNullableDecimal(r,"QtyAfter"),GetString(r,"ReasonCode"),GetString(r,"Note")),
            ("@Lot","WH_InventoryTransaction.LotNo",lot),("@Part","WH_InventoryTransaction.PartNo",part));

    public StockCountRow RecordStockCount(bool finishedGoods, string barcode, string actor)
    {
        barcode = StockCountBarcode(barcode);
        using var connection = _factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        var row = ReadCountLot(connection,transaction,finishedGoods,barcode);
        using var command = new SqlCommand("""
            INSERT dbo.WH_StockCountScan(LotNo,PartNo,LocationNo,Qty,ScannedBy)
            OUTPUT INSERTED.ScannedAt
            VALUES(@Lot,@Part,@Location,@Qty,@Actor);
            """,connection,transaction);
        ColumnParams.Add(command,"@Lot","WH_Inventory.LotNo",row.LotNo);
        ColumnParams.Add(command,"@Part","WH_Inventory.PartNo",row.PartNo);
        ColumnParams.Add(command,"@Location","WH_Inventory.LocationNo",row.Location);
        ColumnParams.Add(command,"@Qty","WH_Inventory.Qty",row.Qty);
        ColumnParams.Add(command,"@Actor","WH_InventoryTransaction.CreatedBy",actor);
        var scannedAt = (DateTime)command.ExecuteScalar()!;
        transaction.Commit();
        return row with { LastScannedAt = scannedAt, ScannedBy = actor };
    }

    public StockCountRow SaveStockCount(bool finishedGoods, StockCountAdjustment adjustment, string actor)
    {
        var barcode = StockCountBarcode(adjustment.Barcode);
        var reason = adjustment.ReasonCode?.Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length>30 || reason is "DAMAGED" or "DEFECT" or "DEFECTIVE")
            throw new ArgumentException("Select a valid inventory adjustment reason.");
        if (adjustment.Note?.Trim().Length>500)
            throw new ArgumentException("The adjustment note can contain up to 500 characters.");

        using var connection = _factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        // Match the PDA adjustment lock order for a given LOT.
        var row = ReadCountLot(connection,transaction,finishedGoods,barcode);
        if (row.Qty != adjustment.ExpectedQty ||
            !string.Equals(row.Location ?? "",adjustment.ExpectedLocation ?? "",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Stock quantity or location changed. Refresh or scan the LOT again.");
        var assy = row.ItemType == "ASSY";
        if (!StockCountQuantity.IsValid(adjustment.Quantity, assy ? "EA" : row.Unit))
            throw new ArgumentException("Enter a valid non-negative quantity for this unit.");
        if (adjustment.Quantity == row.Qty) throw new ArgumentException("Change the quantity before saving.");

        FinishedGoodsRepository.EnsureReturnInspected(connection,transaction,row.LotNo);
        using var command = new SqlCommand(assy ? PdaFinishedGoodsSql.AdjustSaveTransaction : PdaWarehouseSql.AdjustSave,connection,transaction)
            { CommandTimeout=15 };
        command.Parameters.Add("@ScanText",SqlDbType.NVarChar,80).Value = row.LotNo;
        var delta = command.Parameters.Add("@DeltaQty",SqlDbType.Decimal);
        delta.Precision = 21;
        delta.Scale = 6;
        delta.Value = adjustment.Quantity-row.Qty;
        command.Parameters.Add("@ReasonCode",SqlDbType.NVarChar,30).Value = reason;
        command.Parameters.Add("@ReasonNote",SqlDbType.NVarChar,500).Value =
            string.IsNullOrWhiteSpace(adjustment.Note) ? DBNull.Value : adjustment.Note.Trim();
        ColumnParams.Add(command,"@UserId","WH_InventoryTransaction.CreatedBy",actor);
        if (!assy) command.Parameters.Add("@SimulateFailure",SqlDbType.Bit).Value = false;
        command.ExecuteNonQuery();
        transaction.Commit();
        return row with { Qty = adjustment.Quantity };
    }

    static StockCountRow ReadCountLot(SqlConnection connection, SqlTransaction transaction, bool finishedGoods, string barcode)
    {
        using var command = new SqlCommand($"""
            SELECT {StockCountColumns}
            FROM dbo.WH_Inventory W WITH(UPDLOCK,HOLDLOCK)
            {CountableStock}
              AND W.LotNo=@Lot;
            """,connection,transaction);
        ColumnParams.Add(command,"@Lot","WH_Inventory.LotNo",barcode);
        command.Parameters.Add("@FinishedGoods",SqlDbType.Bit).Value = finishedGoods;
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("This LOT was not found in the selected inventory.");
        return ReadStockCount(reader,null,null);
    }

    static string StockCountBarcode(string barcode)
    {
        if (string.IsNullOrWhiteSpace(barcode) || barcode.Trim().Length>50)
            throw new ArgumentException("Scan a valid LOT barcode.");
        return barcode.Trim();
    }

    static StockCountRow ReadStockCount(SqlDataReader reader, DateTime? scannedAt, string? scannedBy)
        => new(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader[3] as string,
            reader.GetDecimal(4),reader.GetString(5),reader.GetString(6),scannedAt,scannedBy);
}
