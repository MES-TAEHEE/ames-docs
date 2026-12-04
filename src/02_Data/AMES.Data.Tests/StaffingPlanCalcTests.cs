using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.StaffingPlanCalc;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests;

// 11-30 — MD-037 인력 운영계획: 필요 인원(적용일 이력)·계획 인원 누적(신규·교대 전환)·교대 열(1~3교대 유동)
public class StaffingPlanCalcTests
{
    static DateOnly D(int y, int m, int d) => new(y, m, d);
    static readonly string[] Order = ["A", "B", "C"];

    // 호기 증설마다 필요 인원이 늘고, 3교대 C 는 2월부터 생겼다가 4월에 0 으로 끝난다
    static readonly List<Requirement> Reqs =
    [
        new("IMG-CWRAP", "A", D(2026, 12, 28), 6),
        new("IMG-CWRAP", "A", D(2027, 1, 4), 12),
        new("IMG-CWRAP", "B", D(2027, 1, 4), 6),
        new("IMG-CWRAP", "C", D(2027, 2, 8), 6),
        new("IMG-CWRAP", "C", D(2027, 4, 1), 0),
    ];

    [Fact]
    public void Required_is_the_latest_row_on_or_before_the_date()
    {
        Assert.Equal(0,  RequiredOn(Reqs, "IMG-CWRAP", "A", D(2026, 12, 27)));
        Assert.Equal(6,  RequiredOn(Reqs, "IMG-CWRAP", "A", D(2026, 12, 28)));
        Assert.Equal(12, RequiredOn(Reqs, "img-cwrap", "a", D(2027, 3, 1)));   // 코드는 대소문자 무시(DB 콜레이션과 같게)
        Assert.Equal(0,  RequiredOn(Reqs, "IMG-CWRAP", "C", D(2027, 4, 30)));
    }

    [Fact]
    public void Planned_counts_hires_and_moves_transfers_between_shifts_but_not_cancelled()
    {
        var plans = new List<Plan>
        {
            new(Hire, "IMG-CWRAP", "A", null, D(2026, 12, 28), Planned),
            new(Hire, "IMG-CWRAP", "A", null, D(2026, 12, 28), Filled),
            new(Hire, "IMG-CWRAP", "A", null, D(2026, 12, 28), Cancelled),
            new(Transfer, "IMG-CWRAP", "B", "A", D(2027, 1, 11), Planned),
            new(Hire, "IMG-OTHER", "A", null, D(2026, 12, 1), Planned),
        };
        Assert.Equal(2, PlannedOn(plans, "IMG-CWRAP", "A", D(2026, 12, 31)));
        Assert.Equal(1, PlannedOn(plans, "IMG-CWRAP", "A", D(2027, 1, 31)));
        Assert.Equal(1, PlannedOn(plans, "IMG-CWRAP", "B", D(2027, 1, 31)));
        Assert.Equal(0, PlannedOn(plans, "IMG-CWRAP", "B", D(2027, 1, 10)));
    }

    [Fact]
    public void Month_cell_uses_month_end_and_counts_moves_inside_the_month()
    {
        var plans = new List<Plan>
        {
            new(Hire, "IMG-CWRAP", "A", null, D(2026, 12, 28), Planned),
            new(Hire, "IMG-CWRAP", "A", null, D(2027, 1, 4), Planned),
            new(Hire, "IMG-CWRAP", "A", null, D(2027, 1, 4), Planned),
            new(Transfer, "IMG-CWRAP", "B", "A", D(2027, 1, 20), Planned),
        };
        var jan = MonthCell(Reqs, plans, "IMG-CWRAP", "A", D(2027, 1, 15));
        Assert.Equal(new Cell(12, 2, 2, 0, 1), jan);
        Assert.Equal(-10, jan.Gap);
        Assert.Equal(new Cell(6, 1, 0, 1, 0), MonthCell(Reqs, plans, "IMG-CWRAP", "B", D(2027, 1, 1)));
    }

    [Fact]
    public void Shift_columns_follow_what_runs_in_the_period()
    {
        var none = new List<Plan>();
        Assert.Equal(["A"], ShiftsInUse(Reqs, none, D(2026, 12, 1), D(2026, 12, 31), Order));
        Assert.Equal(["A", "B", "C"], ShiftsInUse(Reqs, none, D(2027, 1, 1), D(2027, 3, 31), Order));
        // C 는 4월에 0 으로 끝났다 — 그 뒤 기간에는 열이 없다
        Assert.Equal(["A", "B"], ShiftsInUse(Reqs, none, D(2027, 5, 1), D(2027, 6, 30), Order));
        // 계획에만 나오는 교대도 열이 생긴다
        var plans = new List<Plan> { new(Transfer, "X", "C", "B", D(2027, 5, 3), Planned) };
        Assert.Equal(["A", "B", "C"], ShiftsInUse(Reqs, plans, D(2027, 5, 1), D(2027, 6, 30), Order));
    }

    [Fact]
    public void Months_start_on_the_first_day()
        => Assert.Equal([D(2026, 11, 1), D(2026, 12, 1), D(2027, 1, 1)], Months(D(2026, 11, 30), 3));

    [Theory]
    [InlineData(Hire, "A", null, Planned, false, null)]
    [InlineData(Hire, "A", null, Filled, false, "MD.Staff.Err.FilledNeedsWorker")]
    [InlineData(Hire, "A", null, Filled, true, null)]
    [InlineData(Transfer, "B", null, Planned, false, "MD.Staff.Err.FromShift")]
    [InlineData(Transfer, "B", "b", Planned, false, "MD.Staff.Err.SameShift")]
    [InlineData(Transfer, "B", "A", Planned, false, null)]
    [InlineData("MOVE", "A", null, Planned, false, "MD.Staff.Err.Type")]
    [InlineData(Hire, "A", null, "DONE", false, "MD.Staff.Err.Status")]
    public void Plans_are_validated_before_saving(string type, string shift, string? from, string status, bool worker, string? err)
        => Assert.Equal(err, Validate(type, shift, from, status, worker));

    // ── AMES_DEV 저장 경로 ───────────────────────────────────────────────────
    const string WriteSkip = "set AMES_TEST_CONN (local DB) to run — creates and removes a test labor position and plans";
    const string Actor = "itest-hr";

    [SkippableFact]
    public void Position_requirements_and_plans_roundtrip_and_delete_is_refused_while_used()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, WriteSkip);
        var f = TryFactory(); Skip.If(f is null, WriteSkip);
        var repo = new LaborRepository(f!);
        const string id = "ITEST-HR-POS";
        void Cleanup() => Exec(f!, """
            DELETE dbo.HR_HirePlan WHERE PositionID = @Id;
            DELETE dbo.MD_LaborRequirement WHERE PositionID = @Id;
            DELETE dbo.MD_LaborPosition WHERE PositionID = @Id;
            """, ("@Id", id));
        Cleanup();
        try
        {
            repo.InsertPosition(new(id, "IMG", "테스트 포지션", "Test Position", null, null, false, 1, true, null, null, null, null), Actor);
            Assert.True(repo.PositionExists(id));
            Assert.Equal("테스트 포지션", Assert.Single(repo.ListPositions(), p => p.PositionID == id).PositionName);   // nvarchar 한글

            var rid = repo.InsertRequirement(id, "A", D(2027, 1, 4), 6, "2호기", Actor);
            Assert.Throws<LaborRepository.DuplicateRequirementException>(() => repo.InsertRequirement(id, "A", D(2027, 1, 4), 9, null, Actor));
            repo.UpdateRequirement(rid, 12, null, Actor);
            Assert.Equal(12, Assert.Single(repo.ListRequirements(id)).ReqHeadcount);

            var ids = repo.InsertHirePlans(new(Hire, id, "A", null, D(2027, 1, 4), null, null, Planned, null), 3, Actor);
            Assert.Equal(3, ids.Count);
            Assert.Throws<InvalidOperationException>(() =>
                repo.InsertHirePlans(new(Hire, "ITEST-NO-SUCH", "A", null, D(2027, 1, 4), null, null, Planned, null), 1, Actor));
            var plans = repo.ListHirePlans(D(2027, 1, 31)).Where(p => p.PositionID == id).Select(p => p.ToCalc()).ToList();
            Assert.Equal(3, PlannedOn(plans, id, "A", D(2027, 1, 31)));

            var e = Assert.Throws<LaborRepository.PositionInUseException>(() => repo.DeletePosition(id));
            Assert.Equal(3, e.Plans);
            foreach (var pid in ids) repo.DeleteHirePlan(pid);
            repo.DeletePosition(id);
            Assert.False(repo.PositionExists(id));
            Assert.Empty(repo.ListRequirements(id));
        }
        finally { Cleanup(); }
    }
}
