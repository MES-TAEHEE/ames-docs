using System.Data;
using AMES.Contracts.Dto;
using AMES.Data.Connection;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ReworkRepository
{
    private const int QcPageSize = 40;

    internal const string PdaQcLotsSql = """
        WITH Defects AS (
            SELECT D.DefectID, D.LotID, L.LotCode, L.ItemNo, I.ItemName, I.ItemType,
                D.ProcessCode, L.LineID, COALESCE(C.DefectNameEn,C.DefectName,D.DefectCode) Issue,
                D.ReasonNote, COALESCE(D.DetectedAt,D.CreatedTS) DetectedAt, COALESCE(NULLIF(D.RegisteredBy,''),D.CreatedBy) RegisteredBy,
                NULLIF(D.Disposition,'') Disposition, D.DispositionBy, D.DispositionAt, D.CauseCode, D.CorrectiveAction, D.Qty, D.QcLocationID, D.QcPlacedAt, D.QcReworkRequestedAt,
                ROW_NUMBER() OVER(PARTITION BY D.LotID ORDER BY D.DefectID DESC) Latest,
                COUNT(CASE WHEN D.Disposition='REWORKED' THEN 1 END) OVER(PARTITION BY D.LotID) ReworkCount
            FROM dbo.PR_DefectDetail D
            JOIN dbo.tbl_Lot L ON L.LotID=D.LotID
            JOIN dbo.MD_Item I ON I.ItemNo=L.ItemNo AND I.ItemType IN ('ASSY','SUB')
            LEFT JOIN dbo.MD_DefectCode C ON C.DefectCode=D.DefectCode
            WHERE NULLIF(L.LotCode,'') IS NOT NULL AND (
                  @Search IS NULL OR (@Exact=1 AND L.LotCode=@Search)
                  OR (@Exact=0 AND (CHARINDEX(@Search,L.LotCode)>0 OR CHARINDEX(@Search,L.ItemNo)>0
                                    OR CHARINDEX(@Search,I.ItemName)>0 OR CHARINDEX(@Search,D.QcLocationID)>0)))
        )
        SELECT TOP (@Take) D.DefectID,D.LotCode,D.ItemNo,D.ItemName,D.ItemType,D.ProcessCode,D.LineID,D.Issue,
            D.ReasonNote,D.DetectedAt,D.RegisteredBy,D.Disposition,D.DispositionBy,D.DispositionAt,W.LocationNo,
            D.ReworkCount,F.Overdue,F.AwaitingLocation,CAST(CASE WHEN P.DefectID IS NULL THEN 0 ELSE 1 END AS bit) HasPhotos,
            D.CauseCode,D.CorrectiveAction,D.Qty,
            Qc.LocationID DefectLocationNo, F.ReworkRequested
        FROM Defects D
        LEFT JOIN dbo.WH_Inventory W ON W.LotNo=D.LotCode COLLATE DATABASE_DEFAULT AND W.Qty>0
        LEFT JOIN dbo.MD_Location Q ON Q.LocationID=D.QcLocationID AND Q.LocationLevel=2
            AND Q.LocationType='QUARANTINE' AND COALESCE(Q.ActiveFlag,1)=1
        LEFT JOIN dbo.FG_DefectPhoto P ON P.DefectID=D.DefectID
        CROSS APPLY (SELECT
            CAST(CASE WHEN D.Disposition IS NULL AND D.DetectedAt<DATEADD(day,-2,SYSDATETIME()) THEN 1 ELSE 0 END AS bit) Overdue,
            CAST(CASE WHEN D.Disposition IN('REWORKED','PASSED') AND W.LotNo IS NOT NULL
                AND NULLIF(W.LocationNo,'') IS NULL AND NULLIF(W.PalletNo,'') IS NULL THEN 1 ELSE 0 END AS bit) AwaitingLocation,
            CAST(CASE WHEN D.Disposition IS NULL AND (D.QcReworkRequestedAt IS NOT NULL OR P.DefectID IS NULL)
                THEN 1 ELSE 0 END AS bit) ReworkRequested
        ) F
        CROSS APPLY (SELECT CASE WHEN Q.LocationID IS NOT NULL AND
            (D.Disposition IS NULL OR D.Disposition='SCRAPPED' OR F.AwaitingLocation=1
                AND NOT EXISTS(SELECT 1 FROM dbo.WH_InventoryTransaction T WHERE T.LotNo=D.LotCode COLLATE DATABASE_DEFAULT
                    AND T.TransactionType='MOVE' AND NULLIF(T.LocationNo,'') IS NOT NULL AND T.TransactionTime>D.QcPlacedAt))
            THEN Q.LocationID END LocationID) Qc
        WHERE D.Latest=1 AND (@Before IS NULL OR D.DefectID<@Before)
            AND (@View='Status' OR (@View='Rework' AND F.ReworkRequested=1)
                OR (@View='Inventory' AND Qc.LocationID IS NOT NULL))
            AND (@Filter='All' OR (@Filter='Registered' AND D.Disposition IS NULL)
                OR (@Filter='Reworked' AND D.Disposition='REWORKED')
                OR (@Filter='Scrapped' AND D.Disposition='SCRAPPED')
                OR (@Filter='Passed' AND D.Disposition='PASSED')
                OR (@Filter='Processed' AND D.Disposition IS NOT NULL)
                OR (@Filter='ReworkedTwice' AND D.ReworkCount>=2)
                OR (@Filter='Overdue' AND F.Overdue=1))
        ORDER BY D.DefectID DESC;
        """;

    public PdaQcPage ListPdaQcLots(PdaQcView view, PdaQcFilter filter, string? search, int? before, bool exact = false)
    {
        search = search?.Trim();
        if (!Enum.IsDefined(view) || !Enum.IsDefined(filter) || before <= 0 || search?.Length > 60 || search?.Any(char.IsControl) == true)
            throw new ArgumentException("Enter a valid QC filter or LOT number.");

        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(PdaQcLotsSql, conn);
        cmd.Parameters.Add("@View", SqlDbType.VarChar, 16).Value = view.ToString();
        cmd.Parameters.Add("@Filter", SqlDbType.VarChar, 16).Value = filter.ToString();
        cmd.Parameters.Add("@Search", SqlDbType.NVarChar, 60).Value = string.IsNullOrWhiteSpace(search) ? DBNull.Value : search;
        cmd.Parameters.Add("@Before", SqlDbType.Int).Value = (object?)before ?? DBNull.Value;
        cmd.Parameters.Add("@Exact", SqlDbType.Bit).Value = exact;
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = QcPageSize + 1;
        using var r = cmd.ExecuteReader();
        var rows = new List<PdaQcLot>();
        while (r.Read())
        {
            rows.Add(new(r.GetInt32(0),r.GetString(1),r.GetString(2),r[3] as string,r.GetString(4),
                r[5] as string,r[6] as string,r[7] as string,r[8] as string,r[9] as DateTime?,
                r[10] as string,r[11] as string,r[12] as string,r[13] as DateTime?,r[14] as string,
                r.GetInt32(15),r.GetBoolean(16),r.GetBoolean(17),r.GetBoolean(18),r[19] as string,r[20] as string,r[21] as int?,r[22] as string,r.GetBoolean(23)));
        }
        if (rows.Count <= QcPageSize) return new(rows, null);
        rows.RemoveAt(QcPageSize);
        return new(rows, rows[^1].DefectId);
    }

    public void SetPdaQcLocation(int defectId, PdaQcLocationRequest request, string actor, bool checkOnly = false)
    {
        var lot = request.LotNo?.Trim();
        var location = request.LocationNo?.Trim() ?? "";
        if (defectId <= 0 || string.IsNullOrWhiteSpace(lot) || lot.Length > 50 || lot.Any(char.IsControl)
            || request.LocationNo is not null && (location.Length == 0 || location.Length > 20 || location.Any(char.IsControl)))
            throw new ArgumentException("Scan a valid location barcode.");
        location = location.ToUpperInvariant();

        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        if (!checkOnly && request.Disposition is "PASSED" or "REWORKED")
            WarehouseRepository.LockLinePicking(conn, tx);

        using var cmd = new SqlCommand("""
            SET XACT_ABORT ON;
            DECLARE @Current int, @Disposition varchar(20), @Previous varchar(20), @PartType varchar(20),
                @ReworkRequestedAt datetime2, @LocationType varchar(20), @LineId varchar(20),
                @StoredLocation varchar(20), @Pallet varchar(50), @Qty decimal(21,6);
            SELECT TOP(1) @Current=D.DefectID, @Disposition=ISNULL(D.Disposition,''), @Previous=D.QcLocationID,
                @ReworkRequestedAt=D.QcReworkRequestedAt,@PartType=I.ItemType
            FROM dbo.PR_DefectDetail D WITH(UPDLOCK,HOLDLOCK)
            JOIN dbo.tbl_Lot L ON L.LotID=D.LotID
            JOIN dbo.MD_Item I ON I.ItemNo=L.ItemNo AND I.ItemType IN('ASSY','SUB')
            WHERE L.LotCode=@Lot ORDER BY D.DefectID DESC;

            IF @Current IS NULL OR @Current<>@Defect OR @Disposition<>@Expected
                THROW 52741,'The LOT status changed. Scan the LOT again.',1;
            IF @Disposition='' AND (@Initial=0 OR @ReworkRequestedAt IS NOT NULL
                OR NOT EXISTS(SELECT 1 FROM dbo.FG_DefectPhoto WHERE DefectID=@Defect))
                THROW 52741,'Complete the quality decision before moving this LOT.',1;
            IF @Disposition NOT IN('','SCRAPPED','REWORKED','PASSED')
                THROW 52741,'This LOT has no QC move available.',1;
            IF @Location<>''
            BEGIN
                SELECT @LocationType=UPPER(COALESCE(LocationType,'')),@LineId=LineID
                FROM dbo.MD_Location WITH(UPDLOCK,HOLDLOCK)
                WHERE LocationID=@Location AND LocationLevel=2 AND COALESCE(ActiveFlag,1)=1;
                IF @@ROWCOUNT=0 THROW 52742,'Scan an active detail location.',1;
            END;

            IF @Disposition IN('PASSED','REWORKED')
            BEGIN
                IF @Location='' OR @LocationType IN('QUARANTINE','BLOCKED','HOLD','INACTIVE','INBOUND','RELEASE')
                    THROW 52742,'Passed and reworked LOTs require a normal stock location.',1;
                IF @PartType='ASSY' AND (@LocationType<>'FG' OR NULLIF(LTRIM(RTRIM(@LineId)),'') IS NOT NULL)
                    THROW 52742,'Finished goods require a normal FG location.',1;
                IF @PartType='SUB' AND @LocationType='FG'
                    THROW 52742,'Semi-finished goods require a warehouse or line location.',1;
                SELECT @StoredLocation=LocationNo,@Qty=Qty,@Pallet=PalletNo
                FROM dbo.WH_Inventory WITH(UPDLOCK,HOLDLOCK) WHERE LotNo=@Lot;
                IF COALESCE(@Qty,0)<=0 OR NULLIF(@Pallet,'') IS NOT NULL
                    OR (NULLIF(@StoredLocation,'') IS NOT NULL AND @StoredLocation<>@Location)
                    THROW 52741,'This LOT has already returned to stock or left inventory.',1;
                IF @StoredLocation=@Location RETURN;
                IF EXISTS(SELECT 1 FROM dbo.MD_Location L WHERE L.LocationID=@Location AND L.Capacity>0
                    AND COALESCE((SELECT SUM(W.Qty) FROM dbo.WH_Inventory W WITH(UPDLOCK,HOLDLOCK)
                        WHERE W.LocationNo=L.LocationID AND W.Qty>0),0)+@Qty>L.Capacity)
                    THROW 52742,'The location has insufficient capacity.',1;

                IF @CheckOnly=0 SELECT @PartType;
                RETURN;
            END;

            IF @Location<>'' AND @LocationType<>'QUARANTINE'
                THROW 52742,'Scan a defect location for a scrapped or registered LOT.',1;
            IF @CheckOnly=1 OR COALESCE(@Previous,'')=@Location RETURN;

            UPDATE dbo.PR_DefectDetail
            SET QcLocationID=NULLIF(@Location,''),QcPlacedAt=CASE WHEN @Location<>'' THEN SYSDATETIME() END,
                ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
            WHERE DefectID=@Defect;
            INSERT dbo.SYS_AuditLog(EventTS,ModuleCode,ScreenCode,ActionType,TargetEntity,TargetID,Result,Note,CreatedBy,CreatedTS)
            VALUES(SYSDATETIME(),'FG','FG-DEFECT','MOVE','PR_DefectDetail',CONVERT(varchar(20),@Defect),'OK',
                CONCAT(N'Defect location: ',COALESCE(@Previous,'unassigned'),N' → ',COALESCE(NULLIF(@Location,''),'unassigned')),@Actor,SYSDATETIME());
            """, conn, tx);
        cmd.Parameters.Add("@Defect", SqlDbType.Int).Value = defectId;
        cmd.Parameters.Add("@Expected", SqlDbType.VarChar, 20).Value = request.Disposition ?? "";
        cmd.Parameters.Add("@Initial", SqlDbType.Bit).Value = request.InitialPlacement;
        cmd.Parameters.Add("@CheckOnly", SqlDbType.Bit).Value = checkOnly;
        ColumnParams.AddFilter(cmd, "@Lot", "tbl_Lot.LotCode", lot);
        cmd.Parameters.Add("@Location", SqlDbType.VarChar, 20).Value = location;
        ColumnParams.Add(cmd, "@Actor", "PR_DefectDetail.ModifiedBy", actor);
        var stockType = cmd.ExecuteScalar() as string;
        if (stockType is not null)
        {
            using var move = new SqlCommand(stockType == "ASSY" ? PdaFinishedGoodsSql.PutAway : PdaWarehouseSql.InboundMove, conn, tx);
            if (stockType == "ASSY")
            {
                move.Parameters.Add("@Barcode", SqlDbType.NVarChar, 50).Value = lot;
                move.Parameters.Add("@Location", SqlDbType.VarChar, 50).Value = location;
                move.Parameters.Add("@OperatorID", SqlDbType.VarChar, 20).Value = actor;
            }
            else
            {
                move.Parameters.Add("@ReceiveMode", SqlDbType.NVarChar, 10).Value = "LOCAL";
                move.Parameters.Add("@LotBarcode", SqlDbType.NVarChar, 50).Value = lot;
                move.Parameters.Add("@LocationId", SqlDbType.NVarChar, 50).Value = location;
                ColumnParams.Add(move, "@UserId", "WH_InventoryTransaction.CreatedBy", actor);
            }
            move.ExecuteNonQuery();

            cmd.CommandText = "UPDATE dbo.PR_DefectDetail SET QcLocationID=NULL,QcPlacedAt=NULL WHERE DefectID=@Defect;";
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
