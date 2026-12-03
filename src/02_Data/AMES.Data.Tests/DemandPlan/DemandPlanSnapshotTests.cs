using AMES.Data.Repositories;
using AMES.Data.Services.DemandPlan;
using AMES.Data.Services.PoSync;
using Xunit;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests.DemandPlan;

/// <summary>
/// 고객 주 계획 이력(PP_DemandPlanSnap·SnapRow, 12-02) — EOS 응답 → 이력 행, 같은 기준일·차수는 한 번만, 「이력 수집」은 기준일마다.
/// 매퍼는 순수 함수, 저장은 AMES_DEV 통합(DB 미기동 시 skip).
/// </summary>
[Collection("AMES_DEV plan week")]
public class DemandPlanSnapshotTests
{
    static EosPlanRow Row(string part, int week, string start, decimal qty, string vend = "312598", int seq = 5, decimal baseQty = 36237)
        => new("2026-12-01", seq, vend, part, "1", "EA", baseQty, week, start, qty);

    [Fact]
    public void Snapshot_cells_keep_latest_sequence_of_our_vendor_including_zero_weeks()
    {
        var cells = EosPlanMapper.SnapshotCells(
        [
            Row("A", 0, "2026-11-30", 100, seq: 4), Row("A", 0, "2026-11-30", 120, seq: 5), Row("A", 1, "2026-12-07", 0, seq: 5),
            Row("B", 0, "2026-11-30", 50, vend: "999999"), Row("C", 1, "bad-date", 9),
        ], "312598");

        Assert.Equal(2, cells.Count);
        var w0 = Assert.Single(cells, c => c.WeekNo == 0);
        Assert.Equal(("A", new DateOnly(2026, 11, 30), 120m, 36237m, 5), (w0.ItemNo, w0.WeekStart, w0.PlanQty, w0.BaseQty!.Value, w0.PlanSeq));
        Assert.Contains(cells, c => c.WeekNo == 1 && c.PlanQty == 0);   // 0 도 이력에 남긴다(계획이 0 으로 바뀐 것도 변화)
    }

    sealed class FakeSource(Func<DateOnly, int> seqOf) : IDemandPlanSource
    {
        public List<DateOnly> Asked { get; } = new();
        public Task<SrmMipResponse> FetchAsync(DemandPlanSource s, DateOnly planDate, CancellationToken ct)
        {
            Asked.Add(planDate);
            var seq = seqOf(planDate);
            if (seq == 0) return Task.FromResult(EosPlanMapper.ToMip([], s.VendCd, planDate));   // 그날 계획 없음
            var rows = new List<EosPlanRow>
            {
                new(planDate.ToString("yyyy-MM-dd"), seq, "312598", "ITEST-SNAP1", "1", "EA", 1000 + planDate.Day, 0, "2026-11-30", 200 - planDate.Day),
                new(planDate.ToString("yyyy-MM-dd"), seq, "312598", "ITEST-SNAP1", "1", "EA", 1000 + planDate.Day, 1, "2026-12-07", 300),
            };
            var mip = EosPlanMapper.ToMip(rows, s.VendCd, planDate);
            mip.EosRows = rows;
            mip.RawJson = $$"""{"OUT_CURSOR":[{"PLAN_DATE":"{{planDate:yyyy-MM-dd}}","PLAN_SEQ":{{seq}}}]}""";
            return Task.FromResult(mip);
        }
    }

    static DemandPlanSource Src() => new("ITEST-SNP", "ITEST snapshot", "ITEST-SNC", "https://eos.invalid/api/data/Query", null, null,
        "", "", "312598", "", 60, null, PoSyncConfig.TypeEos);

    static void Cleanup(AMES.Data.Connection.AmesConnectionFactory f) => Exec(f, """
        DELETE FROM dbo.PP_DemandPlanSnapRow WHERE SnapID IN (SELECT SnapID FROM dbo.PP_DemandPlanSnap WHERE SourceKey = 'ITEST-SNP');
        DELETE FROM dbo.PP_DemandPlanSnap WHERE SourceKey = 'ITEST-SNP';
        DELETE FROM dbo.PP_DemandPlan WHERE CustomerID = 'ITEST-SNC';
        DELETE FROM dbo.PP_DemandPlanBatch WHERE CustomerID = 'ITEST-SNC';
        DELETE FROM dbo.SYS_InterfaceMonitor WHERE InterfaceCode = 'DPSYNC-ITEST-SNP';
        """);

    [SkippableFact]
    public async Task Regular_run_saves_one_snapshot_per_sequence_and_raw_round_trips()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        Cleanup(f!);
        try
        {
            var runner = new DemandPlanRunner(f!, new FakeSource(_ => 6));
            var r1 = await runner.RunAsync(Src(), CancellationToken.None);
            var r2 = await runner.RunAsync(Src(), CancellationToken.None);   // 같은 차수 — 쌓지 않는다
            Assert.True(r1.Ok, r1.Error);
            Assert.Equal((1, 2), (r1.SnapSaved, r1.SnapRows));
            Assert.Equal(0, r2.SnapSaved);

            var pp = new PpRepository(f!);
            var head = Assert.Single(pp.ListDemandPlanSnapshots("ITEST-SNP"));
            Assert.Equal((6, 1, 2), (head.PlanSeq, head.ItemCount, head.RowCount));
            Assert.Contains("\"PLAN_SEQ\":6", pp.GetDemandPlanSnapRaw(head.SnapId));
            var rows = pp.ListDemandPlanSnapRows([head.SnapId]);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, x => x.WeekNo == 1 && x.PlanQty == 300 && x.WeekStart == new DateOnly(2026, 12, 7));
        }
        finally { Cleanup(f!); }
    }

    [SkippableFact]
    public async Task History_collection_fetches_each_day_skips_empty_and_known_sequences_and_leaves_the_plan_alone()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        Cleanup(f!);
        try
        {
            // 11-28 은 계획 없음, 11-29·11-30 은 차수 1·2
            var src = new FakeSource(d => d.Day == 28 ? 0 : d.Day == 29 ? 1 : 2);
            var runner = new DemandPlanRunner(f!, src);
            var s = Src() with { HistoryFrom = new DateOnly(2026, 11, 28), HistoryTo = new DateOnly(2026, 11, 30) };

            var r1 = await runner.RunAsync(s, CancellationToken.None);
            Assert.True(r1.Ok, r1.Error);
            Assert.Equal((2, 4, 0), (r1.SnapSaved, r1.SnapRows, r1.SnapSkipped));
            Assert.Equal(3, src.Asked.Count);

            var r2 = await runner.RunAsync(s, CancellationToken.None);
            Assert.Equal((0, 2), (r2.SnapSaved, r2.SnapSkipped));

            Assert.Equal(0, Scalar(f!, "SELECT COUNT(*) FROM dbo.PP_DemandPlan WHERE CustomerID = 'ITEST-SNC'"));
            Assert.Equal(0, Scalar(f!, "SELECT COUNT(*) FROM dbo.SYS_InterfaceMonitor WHERE InterfaceCode = 'DPSYNC-ITEST-SNP'"));
            var heads = new PpRepository(f!).ListDemandPlanSnapshots("ITEST-SNP");
            Assert.Equal([new DateOnly(2026, 11, 30), new DateOnly(2026, 11, 29)], heads.Select(h => h.PlanDate));
        }
        finally { Cleanup(f!); }
    }

    [SkippableFact]
    public async Task History_collection_is_refused_for_srm_sources()
    {
        var f = TryFactory(); Skip.If(f is null, "AMES_DEV unreachable");
        var s = Src() with { Type = PoSyncConfig.TypeSrm, HistoryFrom = new DateOnly(2026, 11, 30) };
        var r = await new DemandPlanRunner(f!, new FakeSource(_ => 1)).RunAsync(s, CancellationToken.None);
        Assert.False(r.Ok);
        Assert.Contains("EOS", r.Error);
    }
}
