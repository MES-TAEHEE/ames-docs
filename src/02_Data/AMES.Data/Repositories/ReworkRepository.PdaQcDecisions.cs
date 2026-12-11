using System.Data;
using AMES.Contracts.Enums;
using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class ReworkRepository
{
    public ReworkOutcome SendPdaQcToRework(int defectId, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        if (LockOpenRow(conn, tx, defectId, out var outcome) is null) return outcome;
        using var cmd = new SqlCommand("""
            UPDATE dbo.PR_DefectDetail
            SET QcReworkRequestedAt=SYSDATETIME(),ModifiedBy=@Actor,ModifiedTS=SYSDATETIME()
            WHERE DefectID=@Defect AND QcReworkRequestedAt IS NULL;
            IF @@ROWCOUNT>0
                INSERT dbo.SYS_AuditLog(EventTS,ModuleCode,ScreenCode,ActionType,TargetEntity,TargetID,Result,Note,CreatedBy,CreatedTS)
                VALUES(SYSDATETIME(),'FG','FG-DEFECT','UPDATE','PR_DefectDetail',CONVERT(varchar(20),@Defect),'OK',
                    N'Sent to rework',@Actor,SYSDATETIME());
            """, conn, tx);
        cmd.Parameters.Add("@Defect", SqlDbType.Int).Value = defectId;
        ColumnParams.Add(cmd, "@Actor", "PR_DefectDetail.ModifiedBy", actor);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return ReworkOutcome.Done;
    }

    public ReworkOutcome PassPdaQc(int defectId, string operatorId, int? sessionId, string employeeNo)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var row = LockOpenRow(conn, tx, defectId, out var outcome);
        if (row is null) return outcome;
        var (lotId, woId, process, itemNo, lineId, priorStatus) = row.Value;
        if (priorStatus != LotDefectRules.Confirmed)
            throw new InvalidOperationException("Pass requires a previously confirmed production LOT.");

        using (var cmd = new SqlCommand("""
            IF EXISTS(SELECT 1 FROM dbo.PR_DefectDetail WHERE DefectID=@Defect AND QcReworkRequestedAt IS NOT NULL)
                THROW 52741,'This LOT has already been sent to rework.',1;
            -- Restore the reversed posting in its original reporting bucket.
            DECLARE @Restored TABLE(ResultID int);
            INSERT dbo.PR_ProductionResult
                (EntryNo,WoID,LotID,LineID,ProcessCode,GoodQty,CycleSec,MoldID,OperatorID,SessionID,DefectFlag,
                    EntryAt,ProdDate,ShiftCode,CreatedBy,CreatedTS)
            OUTPUT INSERTED.ResultID INTO @Restored
            SELECT CONCAT('QCP-',@Defect),R.WoID,R.LotID,R.LineID,R.ProcessCode,-R.GoodQty,0,R.MoldID,@Op,@Session,0,
                R.EntryAt,R.ProdDate,R.ShiftCode,@Employee,SYSDATETIME()
            FROM dbo.PR_DefectDetail D
            JOIN dbo.PR_ProductionResult R ON R.ResultID=D.ReversalResultID AND R.LotID=D.LotID
            WHERE D.DefectID=@Defect AND R.GoodQty=-1;
            IF @@ROWCOUNT<>1 THROW 52741,'The original production reversal was not found. Review this LOT before passing it.',1;
            IF COL_LENGTH(N'dbo.PR_ProductionResult',N'StationCode') IS NOT NULL
            BEGIN
                DECLARE @RestoredId int=(SELECT ResultID FROM @Restored);
                EXEC sys.sp_executesql N'UPDATE P SET StationCode=R.StationCode
                    FROM dbo.PR_ProductionResult P JOIN dbo.PR_DefectDetail D ON D.DefectID=@Defect
                    JOIN dbo.PR_ProductionResult R ON R.ResultID=D.ReversalResultID WHERE P.ResultID=@RestoredId;',
                    N'@Defect int,@RestoredId int',@Defect,@RestoredId;
            END;
            EXEC dbo.SP_POP_RWK_Rework_UpdLotConfirm @ProcessCode=@Process,@Op=@Op,@Sess=@Session,@Lot=@Lot,@WoID=@Wo;
            """, conn, tx))
        {
            cmd.Parameters.Add("@Defect", SqlDbType.Int).Value = defectId;
            cmd.Parameters.Add("@Lot", SqlDbType.Int).Value = lotId;
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = (object?)woId ?? DBNull.Value;
            cmd.Parameters.Add("@Process", SqlDbType.VarChar, 10).Value = process;
            cmd.Parameters.Add("@Session", SqlDbType.Int).Value = (object?)sessionId ?? DBNull.Value;
            ColumnParams.Add(cmd, "@Op", "PR_DefectDetail.ModifiedBy", operatorId);
            ColumnParams.Add(cmd, "@Employee", "PR_DefectDetail.CreatedBy", employeeNo);
            cmd.ExecuteNonQuery();
        }
        if (woId is int workOrder && WorkOrderRepository.FindStepId(conn, tx, workOrder, lineId) is int step)
            WorkOrderRepository.BumpStepCompleted(conn, tx, step, 1m, operatorId);
        PalletStockRepository.RestoreReworkedAssy(conn, tx, lotId, ReadLotCode(conn, tx, lotId), itemNo,
            operatorId, employeeNo, restoreSemiFinished: true, passedInspection: true);
        CloseRow(conn, tx, defectId, "PASSED", null, null, operatorId, employeeNo, null);
        tx.Commit();
        WarehouseRepository.RecheckLinePicking(_factory);
        return ReworkOutcome.Done;
    }
}
