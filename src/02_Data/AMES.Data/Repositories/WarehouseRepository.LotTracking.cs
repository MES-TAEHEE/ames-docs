namespace AMES.Data.Repositories;

public sealed partial class WarehouseRepository
{
    public sealed record TrackedLot(string LotNo, string PartNo, string PartName, string? LocationNo, string? Origin,
        decimal? StockQty, string Unit, string? ReferenceNo, string State, DateTime? ProducedAt, DateTime? LastActivity,
        DateTime? ReceivedAt)
    {
        public string Key => $"{LotNo}:{PartNo}";
    }

    public sealed record LotTrackingEvent(int Sequence, DateTime At, string Event, string? LocationNo, decimal? Qty,
        decimal? Balance, string? Worker, string? ReferenceNo, string? Note);

    public (List<TrackedLot> Rows, int Total) FindTrackedLots(string? lot, string? part, bool finishedGoods,
        string? origin, int offset, int pageSize, string? sortProperty, bool descending)
    {
        lot = NullIfBlank(lot);
        part = NullIfBlank(part);
        if (lot?.Length > 50 || part?.Length > 20) throw new ArgumentException("Invalid LOT or part number.");

        var orderBy = sortProperty switch
        {
            nameof(TrackedLot.LotNo) or nameof(TrackedLot.PartNo) or nameof(TrackedLot.PartName)
                or nameof(TrackedLot.LocationNo) or nameof(TrackedLot.Origin) or nameof(TrackedLot.StockQty)
                or nameof(TrackedLot.ReferenceNo) or nameof(TrackedLot.State) or nameof(TrackedLot.ProducedAt)
                or nameof(TrackedLot.LastActivity) or nameof(TrackedLot.ReceivedAt)
                => $"{sortProperty} {(descending ? "DESC" : "ASC")}",
            _ => "LastActivity DESC"
        };
        var tieBreakers = sortProperty switch
        {
            nameof(TrackedLot.LotNo) => "C.PartNo",
            nameof(TrackedLot.PartNo) => "C.LotNo",
            _ => "C.LotNo, C.PartNo"
        };
        var sql = LotTrackingSearchSql + $"\nORDER BY {orderBy}, {tieBreakers}"
            + "\nOFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY OPTION (RECOMPILE);";
        var total = 0;
        var rows = Query(sql, r =>
        {
            total = r.GetInt32(r.GetOrdinal("TotalLots"));
            return new TrackedLot(GetString(r, "LotNo")!, GetString(r, "PartNo")!, GetString(r, "PartName") ?? "",
                GetString(r, "LocationNo"), GetString(r, "Origin"), GetNullableDecimal(r, "StockQty"),
                GetString(r, "Unit") ?? "", GetString(r, "ReferenceNo"), GetString(r, "State") ?? "",
                GetDateTime(r, "ProducedAt"), GetDateTime(r, "LastActivity"), GetDateTime(r, "ReceivedAt"));
        },
            ("@Lot", null, TrackingPrefix(lot)), ("@Part", null, TrackingPrefix(part)),
            ("@FinishedGoods", null, finishedGoods), ("@Origin", null, NullIfBlank(origin)),
            ("@Offset", null, Math.Max(offset, 0)), ("@PageSize", null, Math.Max(pageSize, 1)));
        return (rows, total);
    }

    public List<LotTrackingEvent> ListLotTrackingEvents(string lot, string part, bool finishedGoods)
    {
        if (string.IsNullOrWhiteSpace(lot) || string.IsNullOrWhiteSpace(part) || lot.Length > 50 || part.Length > 20)
            return [];
        return Query(LotTrackingEventsSql, r => new LotTrackingEvent(
            (int)GetLong(r, "Seq"), GetDateTime(r, "At")!.Value, GetString(r, "EventCode") ?? "",
            GetString(r, "LocationNo"), GetNullableDecimal(r, "Qty"), GetNullableDecimal(r, "Balance"),
            GetString(r, "Worker"), GetString(r, "ReferenceNo"), GetString(r, "Note")),
            ("@Lot", "WH_InventoryTransaction.LotNo", lot), ("@Part", "WH_InventoryTransaction.PartNo", part),
            ("@FinishedGoods", null, finishedGoods));
    }

    private static string? TrackingPrefix(string? value) => value is null ? null : value.Replace("~", "~~").Replace("%", "~%")
        .Replace("_", "~_").Replace("[", "~[") + "%";

    // Same item-type split as the WH and FG inventory screens.
    private const string TrackingScope = """
        (CASE WHEN UPPER(LTRIM(RTRIM(M.ItemType))) IN ('ASSY','SUB') THEN 1 ELSE 0 END = @FinishedGoods)
        """;

    private const string TrackingEventCode = """
        CASE
          WHEN T.ReasonCode='INBOUND_CANCEL' OR T.TransactionType='CANCEL' THEN 'CANCEL_RECEIPT'
          WHEN T.SourceType IN ('FG_DEFECT','INV_DEFECT') THEN 'DEFECTIVE'
          WHEN T.SourceType='FG_RETURN' AND T.TransactionType='IN' THEN 'CUSTOMER_RETURN'
          WHEN T.SourceType='PROD_CONFIRM' AND T.TransactionType='IN' THEN 'PRODUCED'
          WHEN T.SourceType IN ('FG_OUTBOUND','FG_LEGACY_LOAD') AND T.TransactionType='OUT' THEN 'SHIPPED'
          WHEN T.TransactionType='MOVE' OR (T.SourceType='FG_PUTAWAY' AND T.TransactionType='IN') THEN 'MOVE_LOCATION'
          WHEN T.TransactionType='OUT' AND T.SourceType='BACKFLUSH' THEN 'CONSUMED'
          WHEN T.TransactionType='OUT' AND (T.SourceType IN ('PICK_SLIP','DIRECT_OUTGOING','WH_RELEASE') OR T.ReasonCode='RELEASE_PICK') THEN 'RELEASE_PICK'
          WHEN T.TransactionType='IN' AND T.SourceType='PICK_SLIP' THEN 'LINE_RECEIVE'
          WHEN T.TransactionType='IN' THEN 'RECEIVE'
          WHEN T.TransactionType='OUT' THEN 'OUTBOUND'
          WHEN T.TransactionType='ADJ' THEN 'ADJUST_SAVE'
          ELSE UPPER(T.TransactionType) END
        """;

    internal const string LotTrackingSearchSql = """
        WITH Candidates AS (
            SELECT W.LotNo,W.PartNo FROM dbo.WH_Inventory W
            WHERE (@Lot IS NULL OR W.LotNo LIKE @Lot ESCAPE '~') AND (@Part IS NULL OR W.PartNo LIKE @Part ESCAPE '~')
            UNION
            SELECT T.LotNo,T.PartNo FROM dbo.WH_InventoryTransaction T
            WHERE (@Lot IS NULL OR T.LotNo LIKE @Lot ESCAPE '~') AND (@Part IS NULL OR T.PartNo LIKE @Part ESCAPE '~')
            UNION
            SELECT CONVERT(nvarchar(50),P.LotCode),P.ItemNo FROM dbo.tbl_Lot P
            WHERE @FinishedGoods=1 AND P.LotCode IS NOT NULL
              AND (@Lot IS NULL OR P.LotCode LIKE @Lot ESCAPE '~') AND (@Part IS NULL OR P.ItemNo LIKE @Part ESCAPE '~')
            UNION
            SELECT R.LotNo,R.PartNo FROM dbo.FG_CustomerReturn R
            WHERE @FinishedGoods=1 AND R.LotNo IS NOT NULL
              AND (@Lot IS NULL OR R.LotNo LIKE @Lot ESCAPE '~') AND (@Part IS NULL OR R.PartNo LIKE @Part ESCAPE '~')
        )
        SELECT COUNT(*) OVER() AS TotalLots,C.LotNo,C.PartNo,COALESCE(NULLIF(W.PartName,''),M.ItemName,'') AS PartName,
            CASE WHEN W.Qty>0 THEN W.LocationNo ELSE COALESCE(W.LocationNo,T.LocationNo) END AS LocationNo,
            O.Origin,COALESCE(W.Qty,CASE WHEN T.TransactionID IS NOT NULL THEN 0 END) AS StockQty,M.DefaultUOM AS Unit,
            COALESCE(D.DeliveryNo,NULLIF(W.DeliveryNoteNo,''),NULLIF(W.InvoiceNo,''),Rcv.DeliveryNumber) AS ReferenceNo,
            COALESCE(P.ProducedAt,Rcv.ProductionDate) AS ProducedAt,
            A.LastActivity,W.ReceivedAt,
            CASE WHEN R.Status IN ('Open','Inspecting') THEN 'INSPECTING'
                 WHEN D.LoadState='Loaded' AND D.ShipmentID IS NULL AND W.Qty>0 THEN 'LOADED'
                 WHEN D.LoadState='Prepared' AND D.ShipmentID IS NULL AND W.Qty>0 THEN 'STAGED'
                 WHEN W.Qty>0 AND NULLIF(W.LocationNo,'0000') IS NOT NULL AND W.LocationNo<>'' THEN 'STORED'
                 WHEN W.Qty>0 THEN 'FLOOR'
                 WHEN T.TransactionID IS NOT NULL THEN
        """ + "\n" + TrackingEventCode + "\n" + """
                 ELSE COALESCE(P.Status,'') END AS State
        FROM Candidates C
        LEFT JOIN dbo.MD_Item M ON M.ItemNo=C.PartNo
        LEFT JOIN dbo.WH_Inventory W ON W.LotNo=C.LotNo AND W.PartNo=C.PartNo
        OUTER APPLY (SELECT TOP(1) T.* FROM dbo.WH_InventoryTransaction T
            WHERE T.LotNo=C.LotNo AND (T.PartNo=C.PartNo OR T.PartNo IS NULL)
            ORDER BY T.TransactionTime DESC,T.TransactionID DESC) T
        OUTER APPLY (SELECT TOP(1) P.ProducedAt,P.Status FROM dbo.tbl_Lot P
            WHERE P.LotCode=C.LotNo AND P.ItemNo=C.PartNo ORDER BY P.LotID DESC) P
        OUTER APPLY (SELECT TOP(1) R.Status,R.ReceivedAt FROM dbo.FG_CustomerReturn R
            WHERE @FinishedGoods=1 AND R.LotNo=C.LotNo AND R.PartNo=C.PartNo ORDER BY R.ReturnID DESC) R
        OUTER APPLY (SELECT TOP(1) LD.LoadState,LD.ShipmentID,LD.PreparedAt,LD.LoadedAt,D.DeliveryNo
            FROM dbo.FG_DeliveryLoad LD JOIN dbo.FG_Delivery D ON D.DeliveryID=LD.DeliveryID
            WHERE @FinishedGoods=1 AND LD.LotNo=C.LotNo AND LD.PartNo=C.PartNo
            ORDER BY LD.LoadID DESC) D
        CROSS APPLY (SELECT MAX(V.At) AS LastActivity
            FROM (VALUES (T.TransactionTime),(W.UpdatedAt),(P.ProducedAt),(D.PreparedAt),(D.LoadedAt),(R.ReceivedAt)) V(At) WHERE V.At IS NOT NULL) A
        OUTER APPLY (SELECT TOP(1) V.VendorType,L.ProductionDate,Header.DeliveryNumber
            FROM dbo.SCM_DeliveryBox B
            LEFT JOIN dbo.SCM_DeliveryLine L ON L.DeliveryLineID=B.DeliveryLineID
            LEFT JOIN dbo.SCM_Delivery Header ON Header.DeliveryID=L.DeliveryID
            LEFT JOIN dbo.WH_PurchaseOrder PO ON PO.PoID=B.PoID
            LEFT JOIN dbo.MD_Vendor V ON V.VendorID=COALESCE(Header.VendorID,PO.VendorID)
            WHERE B.BoxNumber=C.LotNo AND B.ItemNo=C.PartNo ORDER BY B.BoxID DESC) Rcv
        CROSS APPLY (SELECT UPPER(NULLIF(LTRIM(RTRIM(Rcv.VendorType)),'')) AS Origin) O
        WHERE NULLIF(C.PartNo,'') IS NOT NULL AND
        """ + "\n" + TrackingScope + "\n" + """
          AND (@Origin IS NULL OR O.Origin=@Origin)
        """;

    internal const string LotTrackingEventsSql = """
        WITH Entries AS (
            SELECT T.TransactionID Id,1 Kind,T.TransactionTime At,
        """ + "\n" + TrackingEventCode + "\n" + """
                AS EventCode,T.LocationNo,
                CASE WHEN T.TransactionType='MOVE' THEN T.QtyAfter ELSE T.QtyChange END AS Qty,
                T.QtyAfter AS Balance,COALESCE(NULLIF(T.OperatorID,''),T.CreatedBy) AS Worker,
                COALESCE(Dcr.DeliveryNo,SCM.DeliveryNumber,Pick.PickSlipNo,S.PalletNo,
                    CASE WHEN S.ShipmentID IS NOT NULL AND S.LotNo<>@Lot THEN S.LotNo END) AS ReferenceNo,
                COALESCE(NULLIF(T.Note,''),T.ReasonCode) AS Note
            FROM dbo.WH_InventoryTransaction T
            LEFT JOIN dbo.FG_Shipment S ON T.SourceType='FG_OUTBOUND' AND S.ShipmentID=T.SourceID
            LEFT JOIN dbo.WH_PickSlip Pick ON T.SourceType='PICK_SLIP' AND Pick.PickSlipID=T.SourceID
            LEFT JOIN dbo.SCM_DeliveryLine L ON T.SourceType='SCM_DeliveryLine' AND L.DeliveryLineID=T.SourceID
            LEFT JOIN dbo.SCM_Delivery SCM ON SCM.DeliveryID=L.DeliveryID
            OUTER APPLY (SELECT TOP(1) D.DeliveryNo FROM dbo.FG_DeliveryLoad LD JOIN dbo.FG_Delivery D ON D.DeliveryID=LD.DeliveryID
                WHERE LD.ShipmentID=S.ShipmentID AND LD.LotNo=T.LotNo ORDER BY LD.LoadID DESC) Dcr
            WHERE T.LotNo=@Lot AND (T.PartNo=@Part OR T.PartNo IS NULL)

            UNION ALL
            SELECT P.LotID,0,P.ProducedAt,'PRODUCED',NULL,P.BatchSize,NULL,P.CreatedBy,NULL,NULL
            FROM dbo.tbl_Lot P WHERE @FinishedGoods=1 AND P.LotCode=@Lot AND P.ItemNo=@Part AND P.ProducedAt IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM dbo.WH_InventoryTransaction T WHERE T.LotNo=@Lot
                    AND (T.PartNo=@Part OR T.PartNo IS NULL) AND T.SourceType='PROD_CONFIRM' AND T.TransactionType='IN')

            UNION ALL
            SELECT LD.LoadID,A.Kind,A.At,A.EventCode,NULL,LD.Qty,NULL,A.Worker,D.DeliveryNo,NULL
            FROM dbo.FG_DeliveryLoad LD JOIN dbo.FG_Delivery D ON D.DeliveryID=LD.DeliveryID
            CROSS APPLY (VALUES (2,LD.PreparedAt,'STAGED',LD.PreparedBy),(3,LD.LoadedAt,'LOADED',LD.LoadedBy)) A(Kind,At,EventCode,Worker)
            WHERE @FinishedGoods=1 AND LD.LotNo=@Lot AND LD.PartNo=@Part AND A.At IS NOT NULL

            UNION ALL
            SELECT R.ReturnID,4,R.ReceivedAt,'CUSTOMER_RETURN',NULL,R.ReturnQty,NULL,R.ReceivedBy,NULL,
                   COALESCE(NULLIF(R.Note,''),R.ReturnReason)
            FROM dbo.FG_CustomerReturn R
            WHERE @FinishedGoods=1 AND R.LotNo=@Lot AND R.PartNo=@Part AND R.ReceivedAt IS NOT NULL
                AND NOT EXISTS(SELECT 1 FROM dbo.WH_InventoryTransaction T WHERE T.LotNo=@Lot
                    AND T.SourceType='FG_RETURN' AND T.SourceID=R.ReturnID AND T.TransactionType='IN')
        )
        SELECT ROW_NUMBER() OVER(ORDER BY E.At,E.Kind,E.Id) AS Seq,E.*
        FROM Entries E
        WHERE EXISTS(SELECT 1 FROM (SELECT @Part AS ItemNo) P LEFT JOIN dbo.MD_Item M ON M.ItemNo=P.ItemNo WHERE
        """ + "\n" + TrackingScope + """
        )
        ORDER BY E.At,E.Kind,E.Id;
        """;
}
