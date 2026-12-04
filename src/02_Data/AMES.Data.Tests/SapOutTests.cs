using AMES.Data.Repositories;
using AMES.Data.Services.SapIf;
using Xunit;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests;

/// <summary>SAP B1 송신(아웃박스 → EOS_IF) — 명세·페이로드·SQL 생성은 순수 함수, 처리 순서 게이트는 로컬 DB(AMES_TEST_CONN).</summary>
public class SapOutTests
{
    static SapOutSpec Spec(string id) => SapOutSpecs.Find(id)!;

    [Fact]
    public void Specs_cover_the_seven_outbound_interfaces_with_unique_ids_and_tables()
    {
        var ids = SapOutSpecs.All.Select(s => s.IfId).ToList();
        Assert.Equal(["IF-T01", "IF-T02", "IF-T03", "IF-T05", "IF-T06", "IF-T07", "IF-T09"], ids);
        Assert.Equal(ids.Count, SapOutSpecs.All.Select(s => s.HdrTable).Distinct().Count());
        Assert.All(SapOutSpecs.All, s => Assert.Contains(s.KeyCol, s.HdrCols));
        Assert.True(Spec("IF-T01").KeyWithAction);                 // EOS_IF UQ = (MES_WO_NO, IF_ACTION, CREATED_TS)
        Assert.All(SapOutSpecs.All.Where(s => s.IfId != "IF-T01"), s => Assert.False(s.KeyWithAction));
    }

    [Fact]
    public void Specs_never_write_control_columns()
    {
        string[] control = ["IF_SEQ", "IF_ACTION", "IF_STATUS", "IF_MSG", "MES_TS", "CREATED_TS", "PROC_TS", "B1_DOCNUM", "B1_DOCTYPE", "HDR_SEQ"];
        foreach (var s in SapOutSpecs.All)
        {
            Assert.All(s.HdrCols, c => Assert.DoesNotContain(c, control));
            Assert.DoesNotContain("B1_DOCENTRY", s.HdrCols);     // 웅진이 되쓰는 컬럼 — 헤더에는 쓰지 않는다(T05 라인의 PO 참조만 예외)
            Assert.All(s.LineCols ?? [], c => Assert.DoesNotContain(c, control));
        }
        Assert.Contains("B1_DOCENTRY", Spec("IF-T05").LineCols!);  // GRPO 라인은 PO(BaseEntry)를 가리킨다
    }

    const string Good = """
        {"hdr":{"MES_ISSUE_NO":"TST-IS-0001","MES_WO_NO":"TST-WO-0001","PostDate":"2026-11-20","Remarks":"한글 비고"},
         "lines":[{"CompItemNo":"D0103-NV010","Qty":100,"WhsCode":"W1MN","ExtraFlag":0},
                  {"CompItemNo":"D0102-NV000NNB","Qty":25.5,"WhsCode":"W1MN","ExtraFlag":1,"LineRemarks":"BOM 외"}]}
        """;

    [Fact]
    public void Payload_parses_types_dates_and_lines()
    {
        var p = SapOutPayload.Parse(Spec("IF-T02"), Good);
        Assert.Equal("TST-WO-0001", p.Hdr["MES_WO_NO"]);
        Assert.Equal(new DateTime(2026, 11, 20), p.Hdr["PostDate"]);       // Date 로 끝나는 컬럼은 날짜
        Assert.Equal("한글 비고", p.Hdr["Remarks"]);
        Assert.Equal(2, p.Lines.Count);
        Assert.Equal(25.5m, p.Lines[1]["Qty"]);
        Assert.Equal(1m, p.Lines[1]["ExtraFlag"]);
    }

    [Theory]
    [InlineData("""{"hdr":{"MES_ISSUE_NO":"X","IF_STATUS":"Y"}}""", "쓸 수 없는 컬럼")]               // 제어 컬럼 주입 금지
    [InlineData("""{"hdr":{"MES_ISSUE_NO":"X","B1_DOCENTRY":5}}""", "쓸 수 없는 컬럼")]               // 웅진 결과 컬럼 주입 금지
    [InlineData("""{"hdr":{"MES_WO_NO":"X"}}""", "MES_ISSUE_NO")]                                      // 키 없음
    [InlineData("""{"hdr":{"MES_ISSUE_NO":"  "}}""", "MES_ISSUE_NO")]                                  // 키 공백
    [InlineData("""{"lines":[]}""", "hdr")]                                                            // hdr 없음
    [InlineData("""{"hdr":{"MES_ISSUE_NO":"X","PostDate":"20/11/2026"}}""", "yyyy-MM-dd")]             // 날짜 형식
    [InlineData("""{"hdr":{"MES_ISSUE_NO":"X"},"lines":[{"Bogus":1}]}""", "쓸 수 없는 컬럼")]          // 라인 컬럼 화이트리스트
    public void Payload_rejects_bad_input(string json, string expectedFragment)
    {
        var ex = Assert.Throws<FormatException>(() => SapOutPayload.Parse(Spec("IF-T02"), json));
        Assert.Contains(expectedFragment, ex.Message);
    }

    [Fact]
    public void Payload_without_line_table_rejects_lines()
    {
        var ex = Assert.Throws<FormatException>(() =>
            SapOutPayload.Parse(Spec("IF-T03"), """{"hdr":{"MES_RESULT_NO":"R1"},"lines":[{"ItemNo":"X"}]}"""));
        Assert.Contains("라인이 없는", ex.Message);
    }

    [Fact]
    public void Payload_roundtrips_through_json_with_dates_as_text_and_korean_intact()
    {
        var hdr = new Dictionary<string, object?> { ["MES_ISSUE_NO"] = "R-1", ["PostDate"] = new DateTime(2026, 11, 20), ["Remarks"] = "한글" };
        var line = new Dictionary<string, object?> { ["CompItemNo"] = "X", ["Qty"] = 3.5m };
        var json = SapOutPayload.ToJson(hdr, [line]);
        Assert.Contains("\"PostDate\":\"2026-11-20\"", json);
        Assert.Contains("한글", json);                                   // 유니코드 이스케이프 없이 저장(읽기 쉽게)
        var p = SapOutPayload.Parse(Spec("IF-T02"), json);
        Assert.Equal(new DateTime(2026, 11, 20), p.Hdr["PostDate"]);
        Assert.Equal(3.5m, p.Lines[0]["Qty"]);
    }

    [Fact]
    public void Header_insert_sets_control_columns_and_returns_the_new_seq()
    {
        var p = SapOutPayload.Parse(Spec("IF-T02"), Good);
        var (sql, ps) = SapOutSql.HeaderInsert(Spec("IF-T02"), "C", new DateTime(2026, 11, 20, 9, 0, 0), p.Hdr);
        Assert.StartsWith("INSERT dbo.IF_TX_PRODISSUE (IF_ACTION, IF_STATUS, MES_TS, MES_ISSUE_NO, MES_WO_NO, PostDate, Remarks)", sql);
        Assert.Contains("OUTPUT inserted.IF_SEQ VALUES (@act, 'N', @ts, @h0, @h1, @h2, @h3)", sql);
        Assert.Equal(6, ps.Count);                                      // @act @ts + 4 업무 컬럼
        Assert.Contains(ps, x => x.Column == "MES_TS" && x.Table == "IF_TX_PRODISSUE");
    }

    [Fact]
    public void Line_insert_links_to_the_header_seq_and_skips_absent_columns()
    {
        var p = SapOutPayload.Parse(Spec("IF-T02"), Good);
        var (sql, ps) = SapOutSql.LineInsert(Spec("IF-T02"), 77, p.Lines[0]);
        Assert.Equal("INSERT dbo.IF_TX_PRODISSUE_LINE (HDR_SEQ, CompItemNo, Qty, WhsCode, ExtraFlag) VALUES (@hdr, @l0, @l1, @l2, @l3)", sql);
        Assert.Equal(4, ps.Count);
    }

    [Fact]
    public void Exists_check_uses_action_only_for_production_orders()
    {
        Assert.Equal("SELECT TOP (1) IF_SEQ FROM dbo.IF_TX_PRODORDER WHERE MES_WO_NO = @key AND IF_ACTION = @act ORDER BY IF_SEQ DESC",
            SapOutSql.ExistsSql(Spec("IF-T01")));
        Assert.Equal("SELECT TOP (1) IF_SEQ FROM dbo.IF_TX_PRODRECEIPT WHERE MES_RESULT_NO = @key ORDER BY IF_SEQ DESC",
            SapOutSql.ExistsSql(Spec("IF-T03")));
    }

    [Fact]
    public void Gate_follows_the_spec_order_create_issue_receipt_close()
    {
        Assert.Contains("g.IfID = 'IF-T01' AND g.Action = 'C'", SapIfOutboxRepository.GateSql("IF-T02"));
        Assert.Contains("g.IfID = 'IF-T02'", SapIfOutboxRepository.GateSql("IF-T03"));
        Assert.Contains("x.Action <> 'L'", SapIfOutboxRepository.GateSql("IF-T01"));
        Assert.Equal("", SapIfOutboxRepository.GateSql("IF-T05"));     // 나머지는 앞 단계가 없다
    }

    // ── 처리 순서 게이트(로컬 DB, 커밋하는 시험 행을 끝에 지운다) ─────────────────────────────
    const string Skipped = "set AMES_TEST_CONN (local DB) to run — inserts and removes ITEST-SAPOUT outbox rows";
    const string Wo = "ITEST-SAPOUT-W1";

    static string Pay(string ifId) => ifId switch
    {
        "IF-T01" => $$"""{"hdr":{"MES_WO_NO":"{{Wo}}","ItemNo":"X","PlannedQty":1,"WhsCode":"W1MN","DueDate":"2026-11-30"},"lines":[]}""",
        "IF-T02" => $$"""{"hdr":{"MES_ISSUE_NO":"ITEST-SAPOUT-I1","MES_WO_NO":"{{Wo}}","PostDate":"2026-11-20"},"lines":[]}""",
        _ => $$"""{"hdr":{"MES_RESULT_NO":"ITEST-SAPOUT-R1","MES_WO_NO":"{{Wo}}","ItemNo":"X","CompleteQty":1,"RejectQty":0,"WhsCode":"W1MN","PostDate":"2026-11-20"},"lines":[]}""",
    };

    [SkippableFact]
    public void Outbox_releases_each_step_only_after_the_previous_one_succeeded_in_b1()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, Skipped);
        var f = TryFactory(); Skip.If(f is null, Skipped);
        var repo = new SapIfOutboxRepository(f!);
        void Clean() => Exec(f!, "DELETE dbo.SAP_IfOutbox WHERE MesKey LIKE 'ITEST-SAPOUT-%'");
        List<SapIfOutboxRepository.Row> Due(string ifId) => repo.PeekDue(ifId, 50).Where(r => r.MesKey.StartsWith("ITEST-SAPOUT-")).ToList();
        Clean();
        try
        {
            using (var c = f!.OpenConnection())
            {
                var t01 = SapIfOutboxRepository.Enqueue(c, null, "IF-T01", Wo, "C", Pay("IF-T01"));
                Assert.NotNull(t01);
                Assert.Null(SapIfOutboxRepository.Enqueue(c, null, "IF-T01", Wo, "C", Pay("IF-T01")));   // 같은 이벤트는 한 번만
                SapIfOutboxRepository.Enqueue(c, null, "IF-T02", "ITEST-SAPOUT-I1", "C", Pay("IF-T02"));
                SapIfOutboxRepository.Enqueue(c, null, "IF-T03", "ITEST-SAPOUT-R1", "C", Pay("IF-T03"));
                SapIfOutboxRepository.Enqueue(c, null, "IF-T01", Wo, "L", Pay("IF-T01"));
            }

            // 1) 처음엔 생성(C)만 나갈 수 있다 — 투입·실적·종료는 기다린다
            Assert.Equal(["C"], Due("IF-T01").Select(r => r.Action));
            Assert.Empty(Due("IF-T02"));
            Assert.Empty(Due("IF-T03"));

            // 2) 생성을 EOS_IF 에 썼어도(Y) 웅진이 B1 에서 끝내기(B1Status Y) 전에는 투입이 나가지 않는다
            var first = repo.ClaimDue("IF-T01", 10).Single(r => r.MesKey == Wo && r.Action == "C");
            Assert.Equal("P", first.Status);
            Assert.Empty(repo.ClaimDue("IF-T01", 10).Where(r => r.Action == "C"));                    // 같은 행을 두 번 잡지 못한다
            repo.MarkSent(first.OutboxID, 101);
            Assert.Empty(Due("IF-T02"));
            Assert.Single(repo.PendingResults("IF-T01").Where(x => x.OutboxID == first.OutboxID));   // 웅진 결과 대기

            // 3) 웅진이 Y 를 되쓰면 투입이 열린다
            repo.UpdateB1(first.OutboxID, "Y", 5001, 6001, null);
            var issue = Assert.Single(Due("IF-T02"));
            Assert.Empty(Due("IF-T03"));

            // 4) 투입이 B1 에서 끝나면 실적, 실적이 끝나면 종료(L)
            repo.MarkSent(issue.OutboxID, 102); repo.UpdateB1(issue.OutboxID, "Y", 5002, 6002, null);
            var receipt = Assert.Single(Due("IF-T03"));
            Assert.DoesNotContain(Due("IF-T01"), r => r.Action == "L");
            repo.MarkSent(receipt.OutboxID, 103); repo.UpdateB1(receipt.OutboxID, "Y", 5003, 6003, null);
            Assert.Contains(Due("IF-T01"), r => r.Action == "L");

            // 5) 실패하면 재시도 시각 전까지는 다시 나가지 않는다
            var close = Due("IF-T01").Single(r => r.Action == "L");
            repo.MarkFailed(close.OutboxID, 1, DateTime.Now.AddMinutes(30), "boom", final: false);
            Assert.DoesNotContain(Due("IF-T01"), r => r.Action == "L");
            repo.MarkFailed(close.OutboxID, 8, null, "boom", final: true);
            Assert.Equal("E", Scalar(f!, "SELECT Status FROM dbo.SAP_IfOutbox WHERE OutboxID = @I", ("@I", close.OutboxID)) as string);
        }
        finally { Clean(); }
    }

    [SkippableFact]
    public void Dry_run_note_is_written_once_and_the_row_stays_queued()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, Skipped);
        var f = TryFactory(); Skip.If(f is null, Skipped);
        var repo = new SapIfOutboxRepository(f!);
        Exec(f!, "DELETE dbo.SAP_IfOutbox WHERE MesKey LIKE 'ITEST-SAPOUT-%'");
        try
        {
            long id;
            using (var c = f!.OpenConnection()) id = SapIfOutboxRepository.Enqueue(c, null, "IF-T01", Wo, "C", Pay("IF-T01"))!.Value;
            Assert.True(repo.SetDryNote(id, "[DRYRUN] first"));
            Assert.False(repo.SetDryNote(id, "[DRYRUN] first"));       // 같은 메모는 다시 쓰지 않는다(5분마다 쓰기 방지)
            Assert.True(repo.SetDryNote(id, "[DRYRUN] changed"));
            Assert.Equal("N", Scalar(f!, "SELECT Status FROM dbo.SAP_IfOutbox WHERE OutboxID = @I", ("@I", id)) as string);
        }
        finally { Exec(f!, "DELETE dbo.SAP_IfOutbox WHERE MesKey LIKE 'ITEST-SAPOUT-%'"); }
    }

    [SkippableFact]
    public void Released_wo_enqueues_one_T01_create_row_with_a_parsable_payload()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, Skipped);
        var f = TryFactory(); Skip.If(f is null, Skipped);
        using var conn = f!.OpenConnection();
        using var tx = conn.BeginTransaction();          // 끝에 롤백 — 아무것도 남기지 않는다
        try
        {
            int woId;
            using (var ins = new Microsoft.Data.SqlClient.SqlCommand("""
                INSERT INTO dbo.PP_WorkOrder (WoNumber, ItemNo, OrderQty, OpenQty, DueDate, RoutingType, Status, SourceType, CreatedBy, CreatedTS)
                OUTPUT INSERTED.WoID
                VALUES ('ITEST-SAPOUT-WO1', 'ITEST-ITEM', 12.5, 12.5, '2026-12-20', 'A', 'Released', 'MANUAL', 'ITEST', SYSDATETIME());
                """, conn, tx))
                woId = (int)ins.ExecuteScalar()!;

            Assert.True(SapOutHooks.WoReleased(conn, tx, woId));
            Assert.False(SapOutHooks.WoReleased(conn, tx, woId));     // 같은 WO 는 한 번만

            using var q = new Microsoft.Data.SqlClient.SqlCommand(
                "SELECT IfID, Action, Status, PayloadJson FROM dbo.SAP_IfOutbox WHERE MesKey = 'ITEST-SAPOUT-WO1';", conn, tx);
            using var r = q.ExecuteReader();
            Assert.True(r.Read());
            Assert.Equal("IF-T01", r.GetString(0));
            Assert.Equal("C", r.GetString(1));
            Assert.Equal("N", r.GetString(2));
            var p = SapOutPayload.Parse(SapOutSpecs.Find("IF-T01")!, r.GetString(3));
            Assert.Equal("ITEST-ITEM", p.Hdr["ItemNo"]);
            Assert.Equal(12.5m, Convert.ToDecimal(p.Hdr["PlannedQty"]));
            Assert.Equal(SapOutHooks.DefaultWhsCode, p.Hdr["WhsCode"]);
            Assert.Equal(new DateTime(2026, 12, 20), p.Hdr["DueDate"]);
            Assert.False(r.Read());
        }
        finally { tx.Rollback(); }
    }

    [SkippableFact]
    public void Collector_turns_confirmed_backflush_results_and_wo_end_into_outbox_rows_once()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, Skipped);
        var f = TryFactory(); Skip.If(f is null, Skipped);
        const string Wo = "ITEST-COL-WO";
        void Clean()
        {
            Exec(f!, "DELETE dbo.SAP_IfOutbox WHERE JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = 'ITEST-COL-WO' OR MesKey = 'ITEST-COL-WO'");
            Exec(f!, "DELETE dbo.MD_Bom WHERE BOMID IN ('ITEST-COL-B1', 'ITEST-COL-B2')");
            Exec(f!, "DELETE r FROM dbo.PR_ProductionResult r JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID WHERE w.WoNumber = 'ITEST-COL-WO'");
            Exec(f!, "DELETE t FROM dbo.WH_InventoryTransaction t JOIN dbo.tbl_Lot l ON l.LotID = t.SourceID JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID WHERE t.SourceType IN ('BACKFLUSH', 'IMG_CORE') AND w.WoNumber = 'ITEST-COL-WO'");
            Exec(f!, "DELETE l FROM dbo.tbl_Lot l JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID WHERE w.WoNumber = 'ITEST-COL-WO'");
            Exec(f!, "DELETE r FROM dbo.PP_WorkOrderRouting r JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID WHERE w.WoNumber = 'ITEST-COL-WO'");
            Exec(f!, "DELETE dbo.PP_WorkOrder WHERE WoNumber = 'ITEST-COL-WO'");
        }
        Clean();
        try
        {
            var woId = Convert.ToInt32(Scalar(f!, """
                INSERT INTO dbo.PP_WorkOrder (WoNumber, ItemNo, OrderQty, OpenQty, DueDate, RoutingType, Status, SourceType, CreatedBy, CreatedTS)
                OUTPUT INSERTED.WoID
                VALUES ('ITEST-COL-WO', 'ITEST-ITEM', 10, 10, '2026-12-20', 'A', 'Released', 'MANUAL', 'ITEST', SYSDATETIME());
                """));
            Exec(f!, "INSERT dbo.PP_WorkOrderRouting (WoID, StepSeq, ProcessCode, LineID, Status, CompletedQty, CreatedBy, CreatedTS) VALUES (@W, 1, 'IMG', 'ITEST-LINE', 'Released', 0, 'ITEST', SYSDATETIME())", ("@W", woId));
            var lotId = Convert.ToInt32(Scalar(f!, """
                INSERT INTO dbo.tbl_Lot (LotCode, ItemNo, WoID, CreatedBy, CreatedTS) OUTPUT INSERTED.LotID
                VALUES ('ITEST-COL-LOT', 'ITEST-ITEM', @W, 'ITEST', SYSDATETIME());
                """, ("@W", woId)));
            Exec(f!, """
                INSERT dbo.WH_InventoryTransaction (TransactionType, SourceType, SourceID, PartNo, LotNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES ('OUT', 'BACKFLUSH', @L, 'ITEST-COMP', 'X', -2, DATEADD(MINUTE, -10, SYSDATETIME()), 'ITEST', SYSDATETIME());
                INSERT dbo.WH_InventoryTransaction (TransactionType, SourceType, SourceID, PartNo, LotNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES ('OUT', 'BACKFLUSH', @L, 'ITEST-COMP', 'X', -1, DATEADD(MINUTE, -10, SYSDATETIME()), 'ITEST', SYSDATETIME());
                INSERT dbo.WH_InventoryTransaction (TransactionType, SourceType, SourceID, PartNo, LotNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES ('OUT', 'IMG_CORE', @L, 'ITEST-CORE', 'ITEST-CORE-LOT', -1, DATEADD(MINUTE, -10, SYSDATETIME()), 'ITEST', SYSDATETIME());
                INSERT dbo.PR_ProductionResult (WoID, LotID, ProcessCode, GoodQty, ProdDate, ShiftCode, LineID, CreatedBy, CreatedTS)
                VALUES (@W, @L, 'IMG', 3, '2026-11-20', 'A', 'ITEST-LINE', 'ITEST', DATEADD(MINUTE, -10, SYSDATETIME()));
                """, ("@L", lotId), ("@W", woId));
            // 코어(ITEST-CORE)는 완제품의 직접 구성품이라 나간다. 직접 구성품이 아닌 코어(ITEST-CORE2, 서브조립 아래)는 보내지 않는다
            Exec(f!, "INSERT dbo.MD_Bom (BOMID, ParentItemNo, CompItemNo, QtyPer, ActiveFlag, CreatedBy, CreatedTS) VALUES ('ITEST-COL-B1', 'ITEST-ITEM', 'ITEST-CORE', 1, 1, 'ITEST', SYSDATETIME())");
            Exec(f!, """
                INSERT dbo.WH_InventoryTransaction (TransactionType, SourceType, SourceID, PartNo, LotNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES ('OUT', 'IMG_CORE', @L, 'ITEST-CORE2', 'ITEST-CORE2-LOT', -1, DATEADD(MINUTE, -10, SYSDATETIME()), 'ITEST', SYSDATETIME());
                """, ("@L", lotId));
            // 생성(C)이 아웃박스에 있어야 수집 대상
            using (var c = f!.OpenConnection())
                SapIfOutboxRepository.Enqueue(c, null, "IF-T01", Wo, "C", SapOutPayload.ToJson(new Dictionary<string, object?>
                { ["MES_WO_NO"] = Wo, ["ItemNo"] = "ITEST-ITEM", ["PlannedQty"] = 10m, ["WhsCode"] = "W1MN", ["DueDate"] = new DateTime(2026, 12, 20) }));

            var col = new SapOutCollector(f!, new SapIfLogRepository(f!));
            var r1 = col.Collect();
            Assert.Null(r1.Error);
            Assert.Equal(2, r1.Issues);                                // BOM 자동 차감 행 + 스캔 코어 행(11-24)
            Assert.Equal(1, r1.Receipts);
            Assert.Equal(0, r1.Closes);

            // 투입은 같은 구성품을 합친다(2+1=3), 실적은 3
            var issue = Scalar(f!, "SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T02' AND MesKey LIKE 'I%' AND JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = 'ITEST-COL-WO'") as string;
            var pi = SapOutPayload.Parse(SapOutSpecs.Find("IF-T02")!, issue!);
            Assert.Single(pi.Lines);
            Assert.Equal(3m, Convert.ToDecimal(pi.Lines[0]["Qty"]));
            // 스캔해서 쓴 코어는 BACKFLUSH 에 없으므로 별도 행(키 C…)으로 나간다 — 그 WO 의 B1 생산오더에서 코어도 투입돼야 B1 코어 재고가 맞는다
            var coreRow = Scalar(f!, "SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T02' AND MesKey LIKE 'C%' AND JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = 'ITEST-COL-WO'") as string;
            var pc = SapOutPayload.Parse(SapOutSpecs.Find("IF-T02")!, coreRow!);
            Assert.Single(pc.Lines);
            Assert.Equal("ITEST-CORE", (string)pc.Lines[0]["CompItemNo"]!);
            Assert.Equal(1m, Convert.ToDecimal(pc.Lines[0]["Qty"]));
            Assert.Equal(1, Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T02' AND MesKey LIKE 'C%' AND JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = 'ITEST-COL-WO'")));   // ITEST-CORE2 는 행을 만들지 않는다
            var rcpt = Scalar(f!, "SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T03' AND JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = 'ITEST-COL-WO'") as string;
            var pr = SapOutPayload.Parse(SapOutSpecs.Find("IF-T03")!, rcpt!);
            Assert.Equal(3m, Convert.ToDecimal(pr.Hdr["CompleteQty"]));

            Assert.Equal(0, col.Collect().Total);                      // 다시 훑어도 중복되지 않는다

            Exec(f!, "UPDATE dbo.PP_WorkOrder SET Status = 'Completed' WHERE WoID = @W", ("@W", woId));
            Assert.Equal(1, col.Collect().Closes);
            Assert.Equal(1, Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T01' AND Action = 'L' AND MesKey = 'ITEST-COL-WO'")));
            Assert.Equal(0, col.Collect().Total);                      // 종료된 WO 는 더 수집하지 않는다
        }
        finally { Clean(); }
    }
    [SkippableFact]
    public void Collector_turns_a_shipped_DCR_into_one_T07_delivery_row_and_holds_unmapped_customers()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, Skipped);
        var f = TryFactory(); Skip.If(f is null, Skipped);
        var before = Convert.ToInt64(Scalar(f!, "SELECT ISNULL(MAX(OutboxID), 0) FROM dbo.SAP_IfOutbox"));
        void Clean()
        {
            // 이 테스트 동안 생긴 출하 행만 지운다(로컬에 오늘 출하된 다른 DCR 이 있어도 함께 적재됐다가 지워진다)
            Exec(f!, "DELETE dbo.SAP_IfOutbox WHERE IfID = 'IF-T07' AND OutboxID > @B", ("@B", before));
            Exec(f!, "DELETE dbo.SAP_IfLog WHERE IfID = 'IF-T07' AND KeyValue LIKE 'ITEST-DCR-%'");
            Exec(f!, "DELETE l FROM dbo.FG_DeliveryLoad l JOIN dbo.FG_Delivery d ON d.DeliveryID = l.DeliveryID WHERE d.DeliveryNo LIKE 'ITEST-DCR-%'");
            Exec(f!, "DELETE dbo.FG_Delivery WHERE DeliveryNo LIKE 'ITEST-DCR-%'");
            Exec(f!, "DELETE dbo.SYS_Config WHERE CreatedBy = 'ITEST' AND (ConfigKey = 'SAP_IF_DELIVERY_FROM' OR ConfigKey LIKE 'SAP_IF_CARDCODE_ITEST%')");
        }
        Clean();
        try
        {
            int NewDelivery(string no, string cust) => Convert.ToInt32(Scalar(f!, """
                INSERT dbo.FG_Delivery (DeliveryNo, CustomerID, ShipDate, TrailerNo, Status, ShippedBy, ShippedAt, CreatedBy, CreatedTS)
                OUTPUT INSERTED.DeliveryID
                VALUES (@N, @C, CAST(SYSDATETIME() AS date), N'TRL-01', 'Shipped', 'ITEST', DATEADD(MINUTE, -10, SYSDATETIME()), 'ITEST', SYSDATETIME());
                """, ("@N", no), ("@C", cust)));
            var d1 = NewDelivery("ITEST-DCR-1", "ITEST-CUS");
            var d2 = NewDelivery("ITEST-DCR-2", "ITEST-NOMAP");
            foreach (var (d, root, lot, part, qty, shipped) in new[]
            {
                (d1, "ITEST-PLT-1", "ITEST-DL-1", "ITEST-FG-A", 12m, true),
                (d1, "ITEST-PLT-1", "ITEST-DL-2", "ITEST-FG-A", 8m, true),
                (d1, "ITEST-PLT-2", "ITEST-DL-3", "ITEST-FG-A", 5m, true),
                (d1, "ITEST-PLT-3", "ITEST-DL-4", "ITEST-FG-B", 3m, true),
                (d1, "ITEST-PLT-4", "ITEST-DL-5", "ITEST-FG-C", 9m, false),   // 실리지 않은(출하 안 된) 단위는 빠진다
                (d2, "ITEST-PLT-5", "ITEST-DL-6", "ITEST-FG-A", 1m, true),
            })
                Exec(f!, """
                    INSERT dbo.FG_DeliveryLoad (DeliveryID, RootLotNo, LotNo, PartNo, Qty, LoadedBy, LoadedAt, ShipmentID)
                    VALUES (@D, @R, @L, @P, @Q, 'ITEST', SYSDATETIME(), CASE WHEN @S = 1 THEN -1 END);
                    """, ("@D", d), ("@R", root), ("@L", lot), ("@P", part), ("@Q", qty), ("@S", shipped ? 1 : 0));

            var col = new SapOutCollector(f!, new SapIfLogRepository(f!));
            int T07(string no) => Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T07' AND MesKey = @N", ("@N", no)));

            col.Collect();
            Assert.Equal(0, T07("ITEST-DCR-1"));                       // 시작일 설정이 없으면 출하는 수집하지 않는다

            Exec(f!, "INSERT dbo.SYS_Config (ConfigKey, ConfigType, Category, ConfigValue, IsActive, CreatedBy, CreatedTS) VALUES ('SAP_IF_DELIVERY_FROM', 'TEXT', 'SAP_IF', CONVERT(char(10), SYSDATETIME(), 23), 1, 'ITEST', SYSDATETIME())");
            Exec(f!, "INSERT dbo.SYS_Config (ConfigKey, ConfigType, Category, ConfigValue, IsActive, CreatedBy, CreatedTS) VALUES ('SAP_IF_CARDCODE_ITEST-CUS', 'TEXT', 'SAP_IF', 'C-ITEST', 1, 'ITEST', SYSDATETIME())");

            var r1 = col.Collect();
            Assert.True(r1.Deliveries >= 1);
            Assert.Equal(1, T07("ITEST-DCR-1"));
            Assert.Equal(0, T07("ITEST-DCR-2"));                       // B1 거래처를 모르는 고객은 보류
            Assert.Equal(1, Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfLog WHERE IfID = 'IF-T07' AND KeyValue = 'ITEST-DCR-2' AND Result = 'SKIP'")));

            var json = Scalar(f!, "SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T07' AND MesKey = 'ITEST-DCR-1'") as string;
            var p = SapOutPayload.Parse(SapOutSpecs.Find("IF-T07")!, json!);
            Assert.Equal("ITEST-DCR-1", p.Hdr["MES_SHIP_NO"]);
            Assert.Equal("C-ITEST", p.Hdr["CustomerID"]);
            Assert.Equal("TRL-01", p.Hdr["Carrier"]);
            Assert.Equal(2, p.Lines.Count);
            Assert.Equal("ITEST-FG-A", p.Lines[0]["ItemNo"]);
            Assert.Equal(25m, Convert.ToDecimal(p.Lines[0]["Qty"]));     // 12 + 8 + 5
            Assert.Equal(2m, Convert.ToDecimal(p.Lines[0]["PalletCount"]));
            Assert.Equal(SapOutHooks.DefaultWhsCode, p.Lines[0]["WhsCode"]);
            Assert.Equal(3m, Convert.ToDecimal(p.Lines[1]["Qty"]));

            col.Collect();
            Assert.Equal(1, T07("ITEST-DCR-1"));                       // 다시 훑어도 중복되지 않는다
            Assert.Equal(1, Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfLog WHERE IfID = 'IF-T07' AND KeyValue = 'ITEST-DCR-2' AND Result = 'SKIP'")));   // 보류 안내도 한 번만
        }
        finally { Clean(); }
    }

    // ── IF-T05 PO 입고: SAP PO 의 PDA 입고(납품 묶음) → 아웃박스 ───────────────────────────────────
    [SkippableFact]
    public void Po_receipts_of_sap_orders_are_enqueued_once_and_only_for_the_net_quantity()
    {
        var f = TryFactory(); Skip.If(f is null, Skipped);
        const int Doc = 987654;
        void Clean() => Exec(f!, """
            DELETE o FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T05' AND o.PayloadJson LIKE '%"B1_DOCENTRY":987654%';
            DELETE dbo.SAP_IfLog WHERE IfID = 'IF-T05' AND KeyValue IN (SELECT CONCAT('G', DeliveryID) FROM dbo.SCM_Delivery WHERE DeliveryNumber = 'ITEST-GR-DN');
            DELETE dbo.WH_InventoryTransaction WHERE LotNo LIKE 'ITEST-GR-%';
            DELETE l FROM dbo.SCM_DeliveryLine l JOIN dbo.SCM_Delivery d ON d.DeliveryID = l.DeliveryID WHERE d.DeliveryNumber = 'ITEST-GR-DN';
            DELETE dbo.SCM_Delivery WHERE DeliveryNumber = 'ITEST-GR-DN';
            DELETE dbo.WH_PurchaseOrder WHERE B1DocEntry = 987654;
            DELETE dbo.SYS_Config WHERE ConfigKey IN ('SAP_IF_GRPO_FROM', 'SAP_IF_GRPO_WAIT_MIN') AND CreatedBy = 'ITEST';
            """);
        Clean();
        try
        {
            var vendor = Scalar(f!, "SELECT TOP 1 VendorID FROM dbo.MD_Vendor ORDER BY VendorID") as string;
            Skip.If(vendor is null, "no vendor in the local DB");
            var po = Convert.ToInt32(Scalar(f!, """
                INSERT dbo.WH_PurchaseOrder (PoNumber, PoLineNo, VendorID, ItemNo, UnitCode, OrderQty, ReceivedQty, Status, B1DocEntry, B1LineNum, CreatedBy)
                OUTPUT inserted.PoID VALUES ('ITEST-GR', 1, @V, 'ITEST-GR-ITEM', 'EA', 100, 0, 'Open', 987654, 0, 'ITEST');
                """, ("@V", vendor!)));
            var dlv = Convert.ToInt32(Scalar(f!, """
                INSERT dbo.SCM_Delivery (DeliveryNumber, RequestID, PoNumber, VendorID, DeliveryDate, Status, CreatedUserID, CreatedBy, CreatedTS)
                OUTPUT inserted.DeliveryID VALUES ('ITEST-GR-DN', NEWID(), 'ITEST-GR', @V, SYSDATETIME(), 'Shipped', 'ITEST', 'ITEST', SYSDATETIME());
                """, ("@V", vendor!)));
            var line = Convert.ToInt32(Scalar(f!, "INSERT dbo.SCM_DeliveryLine (DeliveryID, PoID, Quantity, ReceivedQty) OUTPUT inserted.DeliveryLineID VALUES (@D, @P, 100, 0)",
                ("@D", dlv), ("@P", po)));
            void Move(string lot, decimal qty, bool cancel = false) => Exec(f!, """
                INSERT dbo.WH_InventoryTransaction (TransactionType, ReasonCode, SourceType, SourceID, PartNo, LotNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES (@T, @R, 'SCM_DeliveryLine', @L, 'ITEST-GR-ITEM', @Lot, @Q, DATEADD(MINUTE, -30, SYSDATETIME()), 'ITEST', SYSDATETIME());
                """, ("@T", cancel ? "ADJ" : "IN"), ("@R", cancel ? "INBOUND_CANCEL" : "INBOUND_RECEIVE"), ("@L", line), ("@Lot", lot), ("@Q", qty));
            void Config(string key, string value) => Exec(f!,
                "INSERT dbo.SYS_Config (ConfigKey, ConfigType, Category, ConfigValue, IsActive, CreatedBy, CreatedTS) VALUES (@K, 'TEXT', 'SAP_IF', @V, 1, 'ITEST', SYSDATETIME())",
                ("@K", key), ("@V", value));
            List<SapOutPayload> Sent()
            {
                var list = new List<SapOutPayload>();
                using var c = f!.OpenConnection();
                using var cmd = new Microsoft.Data.SqlClient.SqlCommand(
                    $"SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T05' AND MesKey LIKE 'G{dlv}-%' ORDER BY OutboxID", c);
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(SapOutPayload.Parse(SapOutSpecs.Find("IF-T05")!, r.GetString(0)));
                return list;
            }

            Move("ITEST-GR-A", 40m);
            Move("ITEST-GR-B", 30m);
            Move("ITEST-GR-B", -30m, cancel: true);       // 취소한 박스는 빠진다
            var col = new SapOutCollector(f!, new SapIfLogRepository(f!));
            col.Collect();
            Assert.Empty(Sent());                          // 시작일 설정이 없으면 수집하지 않는다

            Config("SAP_IF_GRPO_FROM", "2026-01-01");
            Config("SAP_IF_GRPO_WAIT_MIN", "60");
            col.Collect();
            Assert.Empty(Sent());                          // 30분 전 입고 — 대기 60분이 안 지났다

            Exec(f!, "UPDATE dbo.SYS_Config SET ConfigValue = '10' WHERE ConfigKey = 'SAP_IF_GRPO_WAIT_MIN' AND CreatedBy = 'ITEST'");
            col.Collect();
            var p = Assert.Single(Sent());
            Assert.Equal(vendor, p.Hdr["VendorID"]);
            var l = Assert.Single(p.Lines);
            Assert.Equal(Doc, Convert.ToInt32(l["B1_DOCENTRY"]));
            Assert.Equal(0, Convert.ToInt32(l["LINENUM"]));
            Assert.Equal(40m, Convert.ToDecimal(l["Qty"]));
            col.Collect();
            Assert.Single(Sent());                         // 다시 훑어도 중복되지 않는다

            Move("ITEST-GR-B", 30m);                       // 취소했던 박스를 다시 입고 → 새 문서에 그 수량만
            col.Collect();
            Assert.Equal(2, Sent().Count);
            Assert.Equal(30m, Convert.ToDecimal(Assert.Single(Sent()[1].Lines)["Qty"]));

            Move("ITEST-GR-A", -40m, cancel: true);        // 이미 보낸 입고를 취소 — 보내지 않고 한 번만 알린다
            col.Collect();
            col.Collect();
            Assert.Equal(2, Sent().Count);
            Assert.Equal(1, Convert.ToInt32(Scalar(f!, "SELECT COUNT(*) FROM dbo.SAP_IfLog WHERE IfID = 'IF-T05' AND KeyValue = @K AND Result = 'SKIP'", ("@K", $"G{dlv}"))));
        }
        finally { Clean(); }
    }

    // ── IF-T09 재고 조정: 사람이 한 조정·보관 불량만, 거래 한 건씩 ─────────────────────────────────
    [SkippableFact]
    public void Manual_adjustments_and_stock_defects_are_enqueued_once_with_signed_qty_and_approver()
    {
        var f = TryFactory(); Skip.If(f is null, Skipped);
        void Clean() => Exec(f!, """
            DELETE dbo.SAP_IfOutbox WHERE IfID = 'IF-T09' AND PayloadJson LIKE '%ITEST-ADJ-%';
            DELETE dbo.WH_InventoryTransaction WHERE LotNo LIKE 'ITEST-ADJ-%';
            DELETE dbo.SYS_Config WHERE ConfigKey IN ('SAP_IF_ADJ_FROM', 'SAP_IF_ADJ_WHSCODE', 'SAP_IF_ADJ_FG_WHSCODE') AND CreatedBy = 'ITEST';
            """);
        Clean();
        try
        {
            var raw = Scalar(f!, "SELECT TOP 1 ItemNo FROM dbo.MD_Item WHERE SAPFlag = 1 AND ItemType = 'MATERIAL' ORDER BY ItemNo") as string;
            var fg = Scalar(f!, "SELECT TOP 1 ItemNo FROM dbo.MD_Item WHERE SAPFlag = 1 AND ItemType = 'ASSY' ORDER BY ItemNo") as string;
            Skip.If(raw is null || fg is null, "no SAP items in the local DB");
            void Move(string lot, string part, decimal qty, string reason, string source) => Exec(f!, """
                INSERT dbo.WH_InventoryTransaction (TransactionType, ReasonCode, SourceType, PartNo, LotNo, LocationNo, QtyChange, TransactionTime, CreatedBy, CreatedTS)
                VALUES ('ADJ', @R, @S, @P, @Lot, 'ITEST-LOC', @Q, DATEADD(MINUTE, -30, SYSDATETIME()), 'ITEST', SYSDATETIME());
                """, ("@R", reason), ("@S", source), ("@P", part), ("@Lot", lot), ("@Q", qty));
            void Config(string key, string value) => Exec(f!,
                "INSERT dbo.SYS_Config (ConfigKey, ConfigType, Category, ConfigValue, IsActive, CreatedBy, CreatedTS) VALUES (@K, 'TEXT', 'SAP_IF', @V, 1, 'ITEST', SYSDATETIME())",
                ("@K", key), ("@V", value));
            List<SapOutPayload> Sent()
            {
                var list = new List<SapOutPayload>();
                using var c = f!.OpenConnection();
                using var cmd = new Microsoft.Data.SqlClient.SqlCommand("SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T09' AND PayloadJson LIKE '%ITEST-ADJ-%' ORDER BY OutboxID", c);
                using var r = cmd.ExecuteReader();
                while (r.Read()) list.Add(SapOutPayload.Parse(SapOutSpecs.Find("IF-T09")!, r.GetString(0)));
                return list;
            }

            Move("ITEST-ADJ-1", raw!, -3m, "COUNT_DIFF", "LOT");
            Move("ITEST-ADJ-2", fg!, -2m, "DEFECT", "INV_DEFECT");          // 보관 불량 → DAMAGED
            Move("ITEST-ADJ-3", raw!, -5m, "INBOUND_CANCEL", "SCM_DeliveryLine");  // 제외
            Move("ITEST-ADJ-4", fg!, -1m, "FG_DEFECT_REG", "FG_DEFECT_REG");       // 제외
            var col = new SapOutCollector(f!, new SapIfLogRepository(f!));
            col.Collect();
            Assert.Empty(Sent());                                            // 시작일 설정 전에는 꺼져 있다

            Config("SAP_IF_ADJ_FROM", DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd"));
            Config("SAP_IF_ADJ_WHSCODE", "RAWWH");
            Config("SAP_IF_ADJ_FG_WHSCODE", "FGWH");
            col.Collect();
            col.Collect();                                                   // 다시 훑어도 중복되지 않는다
            var sent = Sent();
            Assert.Equal(2, sent.Count);
            Assert.Equal("COUNT_DIFF", sent[0].Hdr["ReasonCode"]?.ToString());
            Assert.Equal(-3m, Convert.ToDecimal(sent[0].Hdr["AdjQty"]));
            Assert.Equal("RAWWH", sent[0].Hdr["WhsCode"]?.ToString());
            Assert.Equal("ITEST", sent[0].Hdr["ApprovedBy"]?.ToString());
            Assert.Equal("DAMAGED", sent[1].Hdr["ReasonCode"]?.ToString());
            Assert.Equal("FGWH", sent[1].Hdr["WhsCode"]?.ToString());
        }
        finally { Clean(); }
    }
}
