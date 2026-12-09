using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests;

/// <summary>
/// WO 생성 시 품목 RoutingType 필수 규칙. AMES_DEV 통합 테스트, DB 미기동 시 skip.
/// </summary>
public class WorkOrderRepositoryTests
{
    static readonly string Conn =
        Environment.GetEnvironmentVariable("AMES_TEST_CONN")
        ?? "";   // 접속 정보는 소스에 두지 않는다 — 없으면 DB 테스트는 건너뛴다

    const string ItemNoRouting = "ITEST-WO-NORT";
    const string ItemRoutingA  = "ITEST-WO-RTA";
    const string ItemRoutingB  = "ITEST-WO-RTB";
    const string ItemFg      = "ITEST-WO-FG";      // ASSY, BOM → 코어
    const string ItemCore    = "ITEST-WO-CORE";    // SUB, 품명 CORE-…
    const string ItemNoCore  = "ITEST-WO-NOCORE";  // ASSY, SUB 자식(RAIL)만 → Missing
    const string ItemRail    = "ITEST-WO-RAIL";

    /// <summary>코어 구조 시드: FG(A) → CORE, NOCORE(A) → RAIL. BOP: CORE@ST-INJ-01, FG@ST-IMG-01, NOCORE@ST-IMG-01.</summary>
    static void SeedCoreItems(AmesConnectionFactory f)
    {
        CleanupCoreItems(f);
        Exec(f, """
            INSERT INTO dbo.MD_Item (ItemNo, ItemName, ItemType, RoutingType, ActiveFlag, CreatedBy) VALUES
              (@Fg,   N'ITEST wo fg',        'ASSY', 'A', 1, 'ITEST'),
              (@Core, N'CORE-ITEST wo core', 'SUB',  NULL, 1, 'ITEST'),
              (@Nc,   N'ITEST wo nocore',    'ASSY', 'A', 1, 'ITEST'),
              (@Rail, N'RAIL-ITEST wo rail', 'SUB',  NULL, 1, 'ITEST');
            UPDATE dbo.MD_Item SET InjFlag = 1 WHERE ItemNo = @Core;   -- 코어는 사출품(웹 WO 발행은 InjFlag 기준, 10-14)
            INSERT INTO dbo.MD_BomVersion (VersionID, RootItemNo, VersionNo, EffFrom, Status, CreatedBy) VALUES
              ('ITEST-WO-V-FG', @Fg, 'V1', '2026-01-01', 'APPROVED', 'ITEST'),
              ('ITEST-WO-V-NC', @Nc, 'V1', '2026-01-01', 'APPROVED', 'ITEST');
            INSERT INTO dbo.MD_Bom (BOMID, ParentItemNo, CompItemNo, BOMLevel, QtyPer, UOM, VersionID, ActiveFlag, CreatedBy) VALUES
              ('ITEST-WO-B-FG', @Fg, @Core, 1, 1, 'EA', 'ITEST-WO-V-FG', 1, 'ITEST'),
              ('ITEST-WO-B-NC', @Nc, @Rail, 1, 1, 'EA', 'ITEST-WO-V-NC', 1, 'ITEST');
            INSERT INTO dbo.MD_Bop (BOPID, ItemNo, RoutingType, StepSeq, StationCode, StdCycleTime, ActiveFlag, CreatedBy) VALUES
              ('ITEST-BOP-CORE-10', @Core, 'A', 10, 'ST-INJ-01', 45, 1, 'ITEST'),
              ('ITEST-BOP-FG-20',   @Fg,   'A', 20, 'ST-IMG-01', 90, 1, 'ITEST'),
              ('ITEST-BOP-NC-20',   @Nc,   'A', 20, 'ST-IMG-01', 90, 1, 'ITEST');
            """, ("@Fg", ItemFg), ("@Core", ItemCore), ("@Nc", ItemNoCore), ("@Rail", ItemRail));
    }

    static void CleanupCoreItems(AmesConnectionFactory f)
    {
        Exec(f, """
            DELETE r FROM dbo.PP_WorkOrderRouting r JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID WHERE w.ItemNo IN (@Fg, @Nc);
            DELETE FROM dbo.PP_WorkOrder     WHERE ItemNo IN (@Fg, @Nc);
            DELETE FROM dbo.MD_Bop           WHERE ItemNo IN (@Fg, @Core, @Nc, @Rail);
            DELETE FROM dbo.MD_Bom           WHERE ParentItemNo IN (@Fg, @Nc);
            DELETE FROM dbo.MD_BomVersion    WHERE RootItemNo IN (@Fg, @Nc);
            DELETE FROM dbo.MD_Item          WHERE ItemNo IN (@Fg, @Core, @Nc, @Rail);
            """, ("@Fg", ItemFg), ("@Core", ItemCore), ("@Nc", ItemNoCore), ("@Rail", ItemRail));
    }

    // ── 코어 품번 단계 ─────────────────────────────────────────────

    [SkippableFact]
    public void PreviewRouting_puts_core_item_on_inj_step_and_reads_core_bop()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedCoreItems(f);
        try
        {
            var steps = new WorkOrderRepository(f).PreviewRouting(ItemFg, "A");
            var inj = steps[0]; var img = steps[1];
            Assert.Equal((ItemCore, "LINE-INJ-01", 45, false), (inj.ItemNo, inj.BopLineId, inj.StdCycleSec, inj.NoCore));
            Assert.Equal((ItemFg,   "LINE-IMG-01", 90, false), (img.ItemNo, img.BopLineId, img.StdCycleSec, img.NoCore));

            var nc = new WorkOrderRepository(f).PreviewRouting(ItemNoCore, "A");
            Assert.True(nc[0].NoCore);
            Assert.Equal(ItemNoCore, nc[0].ItemNo);   // 코어 없음 → 단계 품번은 WO 품번
            Assert.False(nc[1].NoCore);

            // BOM 없는 품번은 종전 그대로(Self)
            SeedItems(f);
            var legacy = new WorkOrderRepository(f).PreviewRouting(ItemRoutingA, "A");
            Assert.All(legacy, s => { Assert.Equal(ItemRoutingA, s.ItemNo); Assert.False(s.NoCore); });
        }
        finally { CleanupCoreItems(f); CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_snapshots_core_item_on_inj_step_only()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedCoreItems(f);
        try
        {
            var woId = CreateDraft(f, ItemFg);
            Assert.Equal(1, new WorkOrderRepository(f).ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest"));

            var steps = new WorkOrderRepository(f).ListSteps(woId);
            Assert.Equal(ItemCore, steps[0].ItemNo);
            Assert.Equal(45, (int)Scalar(f, "SELECT StdCycleSec FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID=@R;", ("@R", steps[0].RoutingLineId))!);
            Assert.Equal(ItemFg, steps[1].ItemNo);
            // 원본 컬럼: INJ = 코어, IMG = NULL(WO 품번)
            Assert.Equal(ItemCore,     Scalar(f, "SELECT ItemNo FROM dbo.PP_WorkOrderRouting WHERE WoID=@W AND StepSeq=1;", ("@W", woId)));
            Assert.Equal(DBNull.Value, Scalar(f, "SELECT ItemNo FROM dbo.PP_WorkOrderRouting WHERE WoID=@W AND StepSeq=2;", ("@W", woId)));
        }
        finally { CleanupCoreItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_rejects_item_whose_core_is_unresolved()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedCoreItems(f);
        try
        {
            var woId = CreateDraft(f, ItemNoCore);
            var ex = Assert.Throws<InvalidOperationException>(
                () => new WorkOrderRepository(f).ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest"));
            Assert.Contains("core", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("Draft", Scalar(f, "SELECT Status FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));
            Assert.Empty(new WorkOrderRepository(f).ListSteps(woId));
        }
        finally { CleanupCoreItems(f); }
    }

    [SkippableFact]
    public void FindOpenForItem_matches_step_item_and_reports_it()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedCoreItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemFg);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");

            var inj = repo.FindOpenForItem("LINE-INJ-01", ItemCore);
            Assert.NotNull(inj);
            Assert.Equal((woId, ItemFg, ItemCore, "INJ"), (inj!.WoId, inj.ItemNo, inj.StepItemNo, inj.ProcessCode));
            Assert.Null(repo.FindOpenForItem("LINE-INJ-01", ItemFg));           // INJ 라인에서 완제품 품번으로는 못 찾는다

            var img = repo.FindOpenForItem("LINE-IMG-01", ItemFg);
            Assert.Equal((woId, ItemFg), (img!.WoId, img.StepItemNo));
            Assert.Null(repo.FindOpenForItem("LINE-IMG-01", ItemCore));

            var list = repo.ListForItemOnLine("LINE-INJ-01", ItemCore);
            Assert.Contains(list, w => w.WoId == woId && w.StepItemNo == ItemCore);
        }
        finally { CleanupCoreItems(f); }
    }

    [SkippableFact]
    public void ListScheduledForDate_returns_wo_of_that_day_with_line_step_item()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedCoreItems(f);
        var day = new DateTime(2099, 1, 5);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemFg);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            Exec(f, """
                DELETE FROM dbo.PP_LineSchedule WHERE WoID = @W;
                INSERT INTO dbo.PP_LineSchedule (LineID, ScheduleDate, WoID, StartMin, EndMin, PlannedQty, EntryType, Status, CreatedBy, CreatedTS)
                VALUES ('LINE-INJ-01', @D, @W, 480, 540, 30, 'WO', 'DRAFT', 'ITEST', SYSDATETIME()),
                       ('LINE-INJ-01', @D, @W, 600, 660, 20, 'WO', 'DRAFT', 'ITEST', SYSDATETIME()),
                       ('LINE-IMG-01', @D, @W, 480, 540, 50, 'WO', 'DRAFT', 'ITEST', SYSDATETIME());
                """, ("@W", woId), ("@D", day));

            // 사출 라인 → 이 라인 단계 품번(코어)으로, 같은 WO 두 줄은 수량을 합친다
            var inj = repo.ListScheduledForDate("LINE-INJ-01", day).Single(x => x.WoId == woId);
            Assert.Equal((ItemCore, 50m), (inj.ItemNo, inj.PlannedQty));
            // 이미징 라인 → 완제품 품번
            Assert.Equal(ItemFg, repo.ListScheduledForDate("LINE-IMG-01", day).Single(x => x.WoId == woId).ItemNo);
            // 다른 날은 비어 있다
            Assert.DoesNotContain(repo.ListScheduledForDate("LINE-INJ-01", day.AddDays(1)), x => x.WoId == woId);
        }
        finally
        {
            Exec(f, "DELETE FROM dbo.PP_LineSchedule WHERE CreatedBy = 'ITEST' AND ScheduleDate = @D;", ("@D", day));
            CleanupCoreItems(f);
        }
    }

    [SkippableFact]
    public void FindOpenForItem_with_null_step_item_still_matches_wo_item()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            Assert.Equal(DBNull.Value, Scalar(f, "SELECT ItemNo FROM dbo.PP_WorkOrderRouting WHERE WoID=@W AND StepSeq=1;", ("@W", woId)));

            var pick = repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA);
            Assert.Equal((woId, ItemRoutingA), (pick!.WoId, pick.StepItemNo));
        }
        finally { CleanupItems(f); }
    }

    /// <summary>
    /// 품목 3개(라우팅 NULL / A / 시험 라우팅 Y) + A 품목 BOP(ST-INJ-01, ST-IMG-01). Y 품목은 BOP 없음.
    /// 시험 라우팅 Y = INJ → PNT → QC → FG — 실제 B 는 10-22 부터 INJ → PNT 두 단계라, 라인 없는 공정(QC·FG)을
    /// 선택 단계로 다루는 규칙은 테스트가 만든 라우팅으로 본다.
    /// </summary>
    const string RoutingOpt = "Y";

    static void SeedItems(AmesConnectionFactory f)
    {
        CleanupItems(f);
        Exec(f, """
            INSERT INTO dbo.MD_RoutingStep (RoutingType, StepSeq, ProcessCode, QcRequiredFlag, ActiveFlag, CreatedBy)
            VALUES (@Z, 1, 'INJ', 0, 1, 'ITEST'), (@Z, 2, 'PNT', 0, 1, 'ITEST'),
                   (@Z, 3, 'QC',  0, 1, 'ITEST'), (@Z, 4, 'FG',  0, 1, 'ITEST');
            INSERT INTO dbo.MD_Item (ItemNo, ItemName, RoutingType, ActiveFlag, CreatedBy)
            VALUES (@A, N'ITEST no routing', NULL, 1, 'ITEST'),
                   (@B, N'ITEST routing A',  'A',  1, 'ITEST'),
                   (@C, N'ITEST routing Y',  @Z,   1, 'ITEST');
            INSERT INTO dbo.MD_Bop (BOPID, ItemNo, RoutingType, StepSeq, StationCode, ActiveFlag, CreatedBy)
            VALUES ('ITEST-BOP-A-10', @B, 'A', 10, 'ST-INJ-01', 1, 'ITEST'),
                   ('ITEST-BOP-A-20', @B, 'A', 20, 'ST-IMG-01', 1, 'ITEST');
            """, ("@A", ItemNoRouting), ("@B", ItemRoutingA), ("@C", ItemRoutingB), ("@Z", RoutingOpt));
    }

    static void CleanupItems(AmesConnectionFactory f)
    {
        Exec(f, """
            DELETE a FROM dbo.PR_WoAcceptance a
              JOIN dbo.PP_WorkOrder w ON w.WoID = a.WoID WHERE w.ItemNo IN (@A, @B, @C);
            DELETE r FROM dbo.PP_WorkOrderRouting r
              JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID WHERE w.ItemNo IN (@A, @B, @C);
            DELETE FROM dbo.PP_WorkOrder     WHERE ItemNo IN (@A, @B, @C);
            DELETE FROM dbo.PP_CustomerOrder WHERE ItemNo IN (@A, @B, @C);
            DELETE FROM dbo.MD_Bop           WHERE ItemNo IN (@A, @B, @C);
            DELETE FROM dbo.MD_Item          WHERE ItemNo IN (@A, @B, @C);
            DELETE FROM dbo.MD_RoutingStep   WHERE RoutingType = @Z AND CreatedBy = 'ITEST';
            """, ("@A", ItemNoRouting), ("@B", ItemRoutingA), ("@C", ItemRoutingB), ("@Z", RoutingOpt));
    }

    static int CreateDraft(AmesConnectionFactory f, string itemNo, decimal qty = 10)
    {
        var wo = new WorkOrderRepository(f).CreateManualWo(itemNo, qty, DateTime.Today.AddDays(7), "itest");
        Assert.NotEqual(string.Empty, wo);
        return (int)Scalar(f, "SELECT WoID FROM dbo.PP_WorkOrder WHERE WoNumber = @W;", ("@W", wo))!;
    }

    [SkippableFact]
    public void CreateManualWo_rejects_item_without_routing()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);

            var wo = repo.CreateManualWo(ItemNoRouting, 10, DateTime.Today.AddDays(7), "itest");

            Assert.Equal(string.Empty, wo);
            var n = (int)Scalar(f, "SELECT COUNT(*) FROM dbo.PP_WorkOrder WHERE ItemNo = @I;", ("@I", ItemNoRouting))!;
            Assert.Equal(0, n);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void CreateManualWo_copies_routing_from_item()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);

            var wo = repo.CreateManualWo(ItemRoutingA, 10, DateTime.Today.AddDays(7), "itest");

            Assert.NotEqual(string.Empty, wo);
            var rt = Scalar(f, "SELECT RoutingType FROM dbo.PP_WorkOrder WHERE WoNumber = @W;", ("@W", wo)) as string;
            Assert.Equal("A", rt);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void CreateWorkOrdersForOrders_skips_item_without_routing_and_copies_routing()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var soNoRouting = (int)Scalar(f, """
                INSERT INTO dbo.PP_CustomerOrder (SoNumber, SoLineNo, ItemNo, OrderQty, RequestedDeliveryDate, Status, CreatedBy)
                OUTPUT INSERTED.SoID
                VALUES ('SO-ITEST-NORT', 1, @I, 50, DATEADD(day, 7, CAST(GETDATE() AS date)), 'Confirmed', 'ITEST');
                """, ("@I", ItemNoRouting))!;
            var soRoutingA = (int)Scalar(f, """
                INSERT INTO dbo.PP_CustomerOrder (SoNumber, SoLineNo, ItemNo, OrderQty, RequestedDeliveryDate, Status, CreatedBy)
                OUTPUT INSERTED.SoID
                VALUES ('SO-ITEST-RTA', 1, @I, 50, DATEADD(day, 7, CAST(GETDATE() AS date)), 'Confirmed', 'ITEST');
                """, ("@I", ItemRoutingA))!;

            var repo    = new PpRepository(f);
            var created = repo.CreateWorkOrdersForOrders(new[] { soNoRouting, soRoutingA }, "itest", useNetReq: false);

            Assert.Single(created);
            var n = (int)Scalar(f, "SELECT COUNT(*) FROM dbo.PP_WorkOrder WHERE SoID = @S;", ("@S", soNoRouting))!;
            Assert.Equal(0, n);
            var rt = Scalar(f, "SELECT RoutingType FROM dbo.PP_WorkOrder WHERE SoID = @S;", ("@S", soRoutingA)) as string;
            Assert.Equal("A", rt);
        }
        finally { CleanupItems(f); }
    }

    // ── PreviewRouting ─────────────────────────────────────────────

    [SkippableFact]
    public void PreviewRouting_returns_bop_line_per_step_and_candidates()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId  = CreateDraft(f, ItemRoutingA);
            var steps = new WorkOrderRepository(f).PreviewRouting(woId);

            Assert.Equal(2, steps.Count);
            var inj = steps[0]; var img = steps[1];

            Assert.Equal(1, inj.StepSeq); Assert.Equal("INJ", inj.ProcessCode);
            Assert.Equal("LINE-INJ-01", inj.BopLineId);
            Assert.True(inj.LineRequired);
            Assert.Contains(inj.Candidates, c => c.LineId == "LINE-INJ-01");
            Assert.Contains(inj.Candidates, c => c.LineId == "LINE-INJ-02");
            Assert.DoesNotContain(inj.Candidates, c => c.LineId == "LINE-IMG-01");

            Assert.Equal(2, img.StepSeq); Assert.Equal("IMG", img.ProcessCode);
            Assert.Equal("LINE-IMG-01", img.BopLineId);
            Assert.True(img.LineRequired);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void PreviewRouting_marks_processes_without_active_line_as_optional()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId  = CreateDraft(f, ItemRoutingB);
            var steps = new WorkOrderRepository(f).PreviewRouting(woId);

            Assert.Equal(4, steps.Count);
            Assert.All(steps, s => Assert.Null(s.BopLineId));          // Y 품목은 BOP 없음
            Assert.True (steps.Single(s => s.ProcessCode == "INJ").LineRequired);
            Assert.True (steps.Single(s => s.ProcessCode == "PNT").LineRequired);
            Assert.False(steps.Single(s => s.ProcessCode == "QC").LineRequired);   // 활성 QC 라인 없음
            Assert.Empty(steps.Single(s => s.ProcessCode == "QC").Candidates);
            Assert.False(steps.Single(s => s.ProcessCode == "FG").LineRequired);   // FG 라인 없음
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void PreviewRouting_is_empty_for_non_draft_wo()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            Exec(f, "UPDATE dbo.PP_WorkOrder SET Status = 'Cancelled' WHERE WoID = @W;", ("@W", woId));
            Assert.Empty(new WorkOrderRepository(f).PreviewRouting(woId));
        }
        finally { CleanupItems(f); }
    }

    // ── ReleaseWo ──────────────────────────────────────────────────

    static WorkOrderRepository.StepLineChoice[] StepsA(string? inj, string? img) =>
        new[] { new WorkOrderRepository.StepLineChoice(1, inj), new WorkOrderRepository.StepLineChoice(2, img) };

    [SkippableFact]
    public void ReleaseWo_rejects_missing_required_line_and_changes_nothing()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            var repo = new WorkOrderRepository(f);

            var ex = Assert.Throws<InvalidOperationException>(
                () => repo.ReleaseWo(woId, StepsA(null, "LINE-IMG-01"), "itest"));
            Assert.Contains("Step 1 INJ", ex.Message);

            Assert.Equal("Draft", Scalar(f, "SELECT Status FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));
            Assert.Equal(0, (int)Scalar(f, "SELECT COUNT(*) FROM dbo.PP_WorkOrderRouting WHERE WoID = @W;", ("@W", woId))!);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_rejects_line_of_another_process()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            Assert.Throws<InvalidOperationException>(
                () => new WorkOrderRepository(f).ReleaseWo(woId, StepsA("LINE-IMG-01", "LINE-INJ-01"), "itest"));
            Assert.Equal("Draft", Scalar(f, "SELECT Status FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_rejects_step_set_mismatch()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            Assert.Throws<InvalidOperationException>(
                () => new WorkOrderRepository(f).ReleaseWo(woId,
                        new[] { new WorkOrderRepository.StepLineChoice(1, "LINE-INJ-01") }, "itest"));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_creates_released_steps_and_leaves_header_line_null()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            var n = new WorkOrderRepository(f).ReleaseWo(woId, StepsA("LINE-INJ-02", "LINE-IMG-01"), "itest");
            Assert.Equal(1, n);

            Assert.Equal("Released", Scalar(f, "SELECT Status FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));
            Assert.Equal(DBNull.Value, Scalar(f, "SELECT LineID FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));

            var steps = new WorkOrderRepository(f).ListSteps(woId);
            Assert.Equal(2, steps.Count);
            Assert.Equal(("INJ", "LINE-INJ-02", "Released", 0m), (steps[0].ProcessCode, steps[0].LineId, steps[0].Status, steps[0].CompletedQty));
            Assert.Equal(("IMG", "LINE-IMG-01", "Released", 0m), (steps[1].ProcessCode, steps[1].LineId, steps[1].Status, steps[1].CompletedQty));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_stores_null_line_for_optional_steps()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingB);
            var n = new WorkOrderRepository(f).ReleaseWo(woId, new[]
            {
                new WorkOrderRepository.StepLineChoice(1, "LINE-INJ-01"),
                new WorkOrderRepository.StepLineChoice(2, "LINE-PNT-01"),
                new WorkOrderRepository.StepLineChoice(3, "LINE-QC-01"),   // 무시되어야 함(라인 불필요 공정)
                new WorkOrderRepository.StepLineChoice(4, null),
            }, "itest");
            Assert.Equal(1, n);

            var steps = new WorkOrderRepository(f).ListSteps(woId);
            Assert.Equal(4, steps.Count);
            Assert.Null(steps.Single(s => s.ProcessCode == "QC").LineId);
            Assert.Null(steps.Single(s => s.ProcessCode == "FG").LineId);
            Assert.Equal("LINE-PNT-01", steps.Single(s => s.ProcessCode == "PNT").LineId);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ReleaseWo_returns_zero_for_already_released_wo()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var woId = CreateDraft(f, ItemRoutingA);
            var repo = new WorkOrderRepository(f);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            Assert.Equal(0, repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest"));
        }
        finally { CleanupItems(f); }
    }

    // ── BumpStepCompleted ──────────────────────────────────────────

    static decimal Bump(AmesConnectionFactory f, int routingLineId, decimal qty)
    {
        using var conn = f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var n = WorkOrderRepository.BumpStepCompleted(conn, tx, routingLineId, qty, "itest");
        tx.Commit();
        return n;
    }

    static (string Status, decimal Completed, bool HasEnd) Header(AmesConnectionFactory f, int woId)
    {
        using var conn = f.OpenConnection();
        using var cmd  = new SqlCommand(
            "SELECT Status, ISNULL(CompletedQty,0) AS C, CASE WHEN ActualEnd IS NULL THEN 0 ELSE 1 END AS E FROM dbo.PP_WorkOrder WHERE WoID = @W;", conn);
        cmd.Parameters.AddWithValue("@W", woId);
        using var r = cmd.ExecuteReader(); r.Read();
        return ((string)r["Status"], (decimal)r["C"], (int)r["E"] == 1);
    }

    [SkippableFact]
    public void BumpStepCompleted_first_result_marks_step_and_header_in_progress()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 10);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var steps = repo.ListSteps(woId);
            var inj = steps[0].RoutingLineId;

            Assert.Equal(DBNull.Value, Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", inj)));
            Assert.Equal(DBNull.Value, Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));

            Bump(f, inj, 1);

            steps = repo.ListSteps(woId);
            Assert.Equal("In Progress", steps[0].Status);
            Assert.Equal("Released",    steps[1].Status);                    // 다른 단계는 그대로
            Assert.Equal(("In Progress", 0m, false), Header(f, woId));       // 마지막 단계가 아니어도 헤더는 착수
            var stepStart   = Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", inj));
            var headerStart = Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId));
            Assert.IsType<DateTime>(stepStart);
            Assert.IsType<DateTime>(headerStart);
            Assert.Equal(DBNull.Value, Scalar(f, "SELECT TerminalLock FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", inj)));

            Bump(f, inj, 1);
            Assert.Equal(stepStart,   Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", inj)));   // 첫 실적 시각 고정
            Assert.Equal(headerStart, Scalar(f, "SELECT ActualStart FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void BumpStepCompleted_syncs_header_only_from_last_line_step()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 10);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var steps = repo.ListSteps(woId);
            var inj = steps[0].RoutingLineId; var img = steps[1].RoutingLineId;

            Assert.Equal(4m, Bump(f, inj, 4));
            Assert.Equal(("In Progress", 0m, false), Header(f, woId));      // 첫 실적 = 착수. CompletedQty 는 INJ 라 안 올라간다

            Assert.Equal(6m, Bump(f, img, 6));
            Assert.Equal(("In Progress", 6m, false), Header(f, woId));      // 마지막 라인 단계 → 동기화

            Assert.Equal(10m, Bump(f, img, 4));
            Assert.Equal(("Closed", 10m, true), Header(f, woId));           // OrderQty 도달 → Closed

            steps = repo.ListSteps(woId);
            Assert.Equal("In Progress", steps[0].Status);                     // INJ 단계는 착수 상태 유지
            Assert.Equal(("Closed", 10m), (steps[1].Status, steps[1].CompletedQty));

            var stepEndBefore   = Scalar(f, "SELECT ActualEnd FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", img));
            var headerEndBefore = Scalar(f, "SELECT ActualEnd FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId));

            Assert.Equal(11m, Bump(f, img, 1));                                // overshoot — 목표 이미 도달
            Assert.Equal(("Closed", 11m, true), Header(f, woId));
            steps = repo.ListSteps(woId);
            Assert.Equal(("Closed", 11m), (steps[1].Status, steps[1].CompletedQty));

            var stepEndAfter   = Scalar(f, "SELECT ActualEnd FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @R;", ("@R", img));
            var headerEndAfter = Scalar(f, "SELECT ActualEnd FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId));
            Assert.Equal(stepEndBefore, stepEndAfter);                         // ActualEnd 는 첫 도달 시점에 고정
            Assert.Equal(headerEndBefore, headerEndAfter);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void BumpStepCompleted_treats_last_line_step_as_last_when_later_steps_have_no_line()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingB, qty: 5);
            repo.ReleaseWo(woId, new[]
            {
                new WorkOrderRepository.StepLineChoice(1, "LINE-INJ-01"),
                new WorkOrderRepository.StepLineChoice(2, "LINE-PNT-01"),
                new WorkOrderRepository.StepLineChoice(3, null),
                new WorkOrderRepository.StepLineChoice(4, null),
            }, "itest");
            var pnt = repo.ListSteps(woId).Single(s => s.ProcessCode == "PNT").RoutingLineId;

            Bump(f, pnt, 5);
            Assert.Equal(("Closed", 5m, true), Header(f, woId));   // QC·FG 는 라인 없음 → PNT 가 마지막
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void BumpStepCompleted_throws_for_unknown_step()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        Assert.ThrowsAny<SqlException>(() => Bump(f, -1, 1));
    }

    [SkippableFact]
    public void FindStepId_resolves_step_by_wo_and_line()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var img = repo.ListSteps(woId)[1].RoutingLineId;

            using var conn = f.OpenConnection();
            using var tx   = conn.BeginTransaction();
            Assert.Equal(img, WorkOrderRepository.FindStepId(conn, tx, woId, "LINE-IMG-01"));
            Assert.Null(WorkOrderRepository.FindStepId(conn, tx, woId, "LINE-PNT-01"));
            tx.Rollback();
        }
        finally { CleanupItems(f); }
    }

    // ── 라인 범위 조회 · 접수 ─────────────────────────────────────

    [SkippableFact]
    public void ListForLine_shows_wo_on_every_step_line_with_step_values()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 10);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-02", "LINE-IMG-01"), "itest");
            Bump(f, repo.ListSteps(woId)[0].RoutingLineId, 3);

            var onInj = repo.ListForLine("LINE-INJ-02").Single(w => w.WoId == woId);
            Assert.Equal(("INJ", 1, "LINE-INJ-02", 3m, "In Progress"), (onInj.ProcessCode, onInj.StepSeq, onInj.LineId, onInj.CompletedQty, onInj.Status));
            Assert.NotNull(onInj.RoutingLineId);

            var onImg = repo.ListForLine("LINE-IMG-01").Single(w => w.WoId == woId);
            Assert.Equal(("IMG", 2, "LINE-IMG-01", 0m), (onImg.ProcessCode, onImg.StepSeq, onImg.LineId, onImg.CompletedQty));

            Assert.DoesNotContain(repo.ListForLine("LINE-INJ-01"), w => w.WoId == woId);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ListForLine_hides_earlier_step_once_header_closes()
    {
        // 10-27: 헤더가 끝난 WO 의 열린 앞 단계는 더 실적을 받지 않는다 — 한 코어를 여러 완제품 WO 가 쓰면
        // 감싸기가 먼저 끝낸 WO 의 사출 단계로 다음 스캔이 몰렸다(확인사항 문제점 34).
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 5);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");

            Bump(f, repo.ListSteps(woId)[1].RoutingLineId, 5);
            Assert.Equal(("Closed", 5m, true), Header(f, woId));

            Assert.DoesNotContain(repo.ListForLine("LINE-INJ-01"), w => w.WoId == woId);
            Assert.DoesNotContain(repo.ListForLine("LINE-IMG-01"), w => w.WoId == woId);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void Cancel_is_refused_once_a_step_has_production_and_force_close_ends_it()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 5);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            Bump(f, repo.ListSteps(woId)[0].RoutingLineId, 2);   // 사출 2 EA — 진행 중

            Assert.Equal(0, repo.CancelWo(woId, "itest"));
            Assert.Equal(WorkOrderRepository.ForceCloseResult.Closed, repo.ForceCloseWo(woId, "itest"));
            Assert.Equal("Closed", Header(f, woId).Status);
            Assert.All(repo.ListSteps(woId), s => Assert.Equal("Closed", s.Status));
            Assert.DoesNotContain(repo.ListForLine("LINE-INJ-01"), w => w.WoId == woId);
            Assert.Equal(WorkOrderRepository.ForceCloseResult.NotAllowed, repo.ForceCloseWo(woId, "itest"));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void Bump_on_a_cancelled_wo_is_refused()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 5);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var step = repo.ListSteps(woId)[0].RoutingLineId;
            Assert.Equal(1, repo.CancelWo(woId, "itest"));

            Assert.ThrowsAny<Microsoft.Data.SqlClient.SqlException>(() => Bump(f, step, 1));
            using var conn = f.OpenConnection();
            using var tx = conn.BeginTransaction();
            Assert.Null(WorkOrderRepository.FindStepId(conn, tx, woId, "LINE-INJ-01"));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ListForLine_hides_cancelled_wo()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA, qty: 5);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            Assert.Equal(1, repo.CancelWo(woId, "itest"));

            Assert.DoesNotContain(repo.ListForLine("LINE-INJ-01"), w => w.WoId == woId);
            Assert.DoesNotContain(repo.ListForLine("LINE-IMG-01"), w => w.WoId == woId);
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void AcceptWo_marks_step_and_header_in_progress_and_active_lookup_finds_it()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var img = repo.ListSteps(woId)[1].RoutingLineId;

            var acceptId = repo.AcceptWo(img, "IMG-T1", "itest-op", "E-ITEST", "{}");
            Assert.True(acceptId > 0);

            var steps = repo.ListSteps(woId);
            Assert.Equal("Released",    steps[0].Status);
            Assert.Equal("In Progress", steps[1].Status);
            Assert.Equal(("In Progress", 0m, false), Header(f, woId));
            Assert.Equal("IMG-T1", Scalar(f, "SELECT TerminalLock FROM dbo.PP_WorkOrder WHERE WoID = @W;", ("@W", woId)));

            var active = repo.GetActiveForTerminal("LINE-IMG-01", "IMG-T1");
            Assert.NotNull(active);
            Assert.Equal((woId, img, "IMG"), (active!.WoId, active.RoutingLineId, active.ProcessCode));

            Assert.NotEqual(woId, repo.GetActiveForTerminal("LINE-INJ-01", "INJ-T1")?.WoId);   // INJ 단계는 아직 Released
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void AcceptWo_on_two_lines_keeps_each_terminals_active_step()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var woId = CreateDraft(f, ItemRoutingA);
            repo.ReleaseWo(woId, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            var steps = repo.ListSteps(woId);
            var inj = steps[0].RoutingLineId; var img = steps[1].RoutingLineId;

            repo.AcceptWo(inj, "INJ-T1", "itest-op", "E-ITEST", "{}");
            repo.AcceptWo(img, "IMG-T1", "itest-op", "E-ITEST", "{}");

            var activeInj = repo.GetActiveForTerminal("LINE-INJ-01", "INJ-T1");
            Assert.NotNull(activeInj);
            Assert.Equal(("INJ", "INJ-T1"), (activeInj!.ProcessCode, activeInj.TerminalLock));

            var activeImg = repo.GetActiveForTerminal("LINE-IMG-01", "IMG-T1");
            Assert.NotNull(activeImg);
            Assert.Equal(("IMG", "IMG-T1"), (activeImg!.ProcessCode, activeImg.TerminalLock));

            Assert.NotEqual(woId, repo.GetActiveForTerminal("LINE-INJ-01", "INJ-T2")?.WoId);   // 같은 라인, 다른 터미널
        }
        finally { CleanupItems(f); }
    }

    // ── FindOpenForItem ────────────────────────────────────────────

    [SkippableFact]
    public void FindOpenForItem_prefers_in_progress_then_priority_then_due_then_id()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var wo1 = CreateDraft(f, ItemRoutingA);
            var wo2 = CreateDraft(f, ItemRoutingA);
            var wo3 = CreateDraft(f, ItemRoutingA);
            repo.ReleaseWo(wo1, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            repo.ReleaseWo(wo2, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");
            repo.ReleaseWo(wo3, StepsA("LINE-INJ-01", "LINE-IMG-01"), "itest");

            // 셋 다 Released, 우선순위 5·납기 동일 → 가장 작은 WoID
            var pick = repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA);
            Assert.NotNull(pick);
            Assert.Equal(wo1, pick!.WoId);
            Assert.Equal("INJ", pick.ProcessCode);
            Assert.Equal("LINE-INJ-01", pick.LineId);

            // 납기가 빠르면 WoID 가 더 커도 그쪽 (납기 > WoID 순)
            Exec(f, "UPDATE dbo.PP_WorkOrder SET DueDate = DATEADD(day,1,CAST(GETDATE() AS date)) WHERE WoID=@W;", ("@W", wo2));
            Assert.Equal(wo2, repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA)!.WoId);
            Exec(f, "UPDATE dbo.PP_WorkOrder SET DueDate = DATEADD(day,7,CAST(GETDATE() AS date)) WHERE WoID=@W;", ("@W", wo2));

            // 우선순위가 높으면(숫자 작음) 그쪽
            Exec(f, "UPDATE dbo.PP_WorkOrder SET Priority = 1 WHERE WoID = @W;", ("@W", wo3));
            Assert.Equal(wo3, repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA)!.WoId);

            // 취소 WO 는 못 찾는다 (CancelWo 는 Released 까지만 취소 — In Progress 는 대상 아님)
            repo.CancelWo(wo3, "itest");
            Assert.Equal(wo1, repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA)!.WoId);

            // In Progress 는 우선순위·순번보다 앞선다
            repo.AcceptWo(repo.ListSteps(wo2)[0].RoutingLineId, "INJ-T1", "itest-op", "E-ITEST", "{}");
            Assert.Equal(wo2, repo.FindOpenForItem("LINE-INJ-01", ItemRoutingA)!.WoId);

            // 다른 라인·다른 품번은 못 찾는다
            Assert.Null(repo.FindOpenForItem("LINE-INJ-02", ItemRoutingA));
            Assert.Null(repo.FindOpenForItem("LINE-INJ-01", ItemRoutingB));
        }
        finally { CleanupItems(f); }
    }

    [SkippableFact]
    public void ListAll_carries_route_lines_for_released_wo()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        SeedItems(f);
        try
        {
            var repo = new WorkOrderRepository(f);
            var draft = CreateDraft(f, ItemRoutingA);
            var rel   = CreateDraft(f, ItemRoutingB);
            repo.ReleaseWo(rel, new[]
            {
                new WorkOrderRepository.StepLineChoice(1, "LINE-INJ-01"),
                new WorkOrderRepository.StepLineChoice(2, "LINE-PNT-02"),
                new WorkOrderRepository.StepLineChoice(3, null),
                new WorkOrderRepository.StepLineChoice(4, null),
            }, "itest");

            var all = repo.ListAll();
            Assert.Null(all.Single(w => w.WoId == draft).RouteLines);
            Assert.Equal("LINE-INJ-01 → LINE-PNT-02 → QC(—) → FG(—)", all.Single(w => w.WoId == rel).RouteLines);
            Assert.Null(all.Single(w => w.WoId == rel).RoutingLineId);
        }
        finally { CleanupItems(f); }
    }
}
