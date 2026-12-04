using AMES.Data.Repositories;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

/// <summary>PP-LSB 일정 진행 조회 통합 테스트 — 모든 쓰기는 트랜잭션 안에서 하고 되돌린다.</summary>
[Collection(BackflushDbCollection.Name)]
public class LineScheduleProgressDbTests
{
    const string Line = "ZLP-LINE";

    [SkippableFact]
    public void Allocates_line_quantity_over_slots_across_days_and_lists_results()
    {
        var f = Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null ? null : AmesDevDb.TryFactory();
        Skip.If(f is null, "set AMES_TEST_CONN to run — writes inside a transaction that is rolled back");
        using var conn = f!.OpenConnection();
        using var tx = conn.BeginTransaction();
        int wo;
        using (var cmd = new SqlCommand($"""
            INSERT dbo.PP_WorkOrder (WoNumber, ItemNo, OrderQty, Status, CreatedBy) VALUES ('ZLP-WO-1', 'ZLP-ITEM', 200, 'In Progress', 'ZLP');
            DECLARE @Wo int = SCOPE_IDENTITY();
            INSERT dbo.PP_WorkOrderRouting (WoID, StepSeq, ProcessCode, LineID, Status, CompletedQty, CreatedBy)
            VALUES (@Wo, 1, 'INJ', '{Line}', 'In Progress', 130, 'ZLP');
            INSERT dbo.PP_LineSchedule (LineID, ScheduleDate, WoID, StartMin, EndMin, PlannedQty, EntryType, CreatedBy)
            VALUES ('{Line}', '2030-01-01', @Wo, 480, 600, 100, 'WO', 'ZLP'),
                   ('{Line}', '2030-01-02', @Wo, 60, 120, 40, 'WO', 'ZLP'),
                   ('{Line}', '2030-01-02', @Wo, 480, 600, 60, 'WO', 'ZLP');
            INSERT dbo.PR_ProductionResult (WoID, LineID, ProcessCode, GoodQty, EntryAt, ProdDate, CreatedBy)
            VALUES (@Wo, '{Line}', 'INJ', 100, '2030-01-01T09:00:00', '2030-01-01', 'ZLP'),
                   (@Wo, '{Line}', 'INJ', 30, '2030-01-02T09:00:00', '2030-01-02', 'ZLP');
            SELECT @Wo;
            """, conn, tx))
            wo = (int)cmd.ExecuteScalar()!;

        // 하루 시작 06:00 — 1/2 의 01:00 칸은 다음 날 새벽이라 08:00 칸보다 뒤에 채운다
        var p = LineScheduleRepository.ReadBoardProgress(conn, tx, Line, new DateTime(2030, 1, 2), _ => 360);

        Assert.Equal(30m, p.Slot(wo, 480, 600)!.DoneQty);
        Assert.Equal(SlotProgressRules.State.Partial, p.Slot(wo, 480, 600)!.State);
        Assert.Equal(SlotProgressRules.State.None, p.Slot(wo, 60, 120)!.State);
        Assert.Equal(2, p.Slots.Count);
        Assert.Equal(130m, p.Wos[wo].CompletedQty);
        Assert.False(p.Wos[wo].Finished);
        Assert.Equal(2, p.Results.Count);
        tx.Rollback();
    }
}
