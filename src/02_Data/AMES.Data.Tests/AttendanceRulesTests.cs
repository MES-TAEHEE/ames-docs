using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.AttendanceRules;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests;

// 11-30 2단계 — POP 투입 체크(배지 토글·이동·두 번 찍기 확인)·교대 끝 자동 마감·포지션 후보·MD-038 보정 겹침
public class AttendanceRulesTests
{
    static readonly DateTime T0 = new(2026, 12, 1, 8, 0, 0);

    [Fact]
    public void A_badge_scan_toggles_check_in_out_and_moves_between_positions()
    {
        Assert.Equal(AttendanceRules.Action.CheckIn, Decide(null, null, "IMG-CWRAP", T0));
        Assert.Equal(AttendanceRules.Action.CheckOut, Decide("IMG-CWRAP", T0, "img-cwrap", T0.AddHours(8)));
        Assert.Equal(AttendanceRules.Action.Move, Decide("IMG-CWRAP", T0, "IMG-TRIM", T0.AddSeconds(30)));
        // 방금 체크인한 자리에서 다시 찍으면 실수일 수 있다 — 확인
        Assert.Equal(AttendanceRules.Action.ConfirmCheckOut, Decide("IMG-CWRAP", T0, "IMG-CWRAP", T0.AddSeconds(90)));
        Assert.Equal(AttendanceRules.Action.CheckOut, Decide("IMG-CWRAP", T0, "IMG-CWRAP", T0 + DoubleScanGuard));
    }

    [Theory]
    // A 0700-1630 창 · 실제 0730-1630
    [InlineData("2026-12-01 07:10", "0700-1630", "0730-1630", "2026-12-01 16:30")]
    // B 1630-0200(자정 넘김) · 실제 1630-0130 — 다음 날 01:30
    [InlineData("2026-12-01 16:40", "1630-0200", "1630-0130", "2026-12-02 01:30")]
    [InlineData("2026-12-02 00:20", "1630-0200", "1630-0130", "2026-12-02 01:30")]
    // 실제 근무 끝 뒤에 찍었으면 창 끝
    [InlineData("2026-12-02 01:45", "1630-0200", "1630-0130", "2026-12-02 02:00")]
    // 판정 창을 앞당김(A 0700-1600 · 실제 0730-1630) — 실제 끝 16:30, B 1600-0200 에 16:15 조기 출근 → 다음 날 01:30
    [InlineData("2026-12-01 07:10", "0700-1600", "0730-1630", "2026-12-01 16:30")]
    [InlineData("2026-12-01 16:15", "1600-0200", "1630-0130", "2026-12-02 01:30")]
    // 실제 근무가 없으면 창 끝, C 0200-0700
    [InlineData("2026-12-02 02:05", "0200-0700", null, "2026-12-02 07:00")]
    public void Missed_check_out_closes_at_the_end_of_that_shift(string inTs, string window, string? actual, string expected)
        => Assert.Equal(DateTime.Parse(expected), ShiftEnd(DateTime.Parse(inTs), window, actual));

    [Fact]
    public void Unreadable_shift_window_is_not_auto_closed()
        => Assert.Null(ShiftEnd(T0, null, "0730-1630"));

    sealed record P(string Id, string? Line, string? Station, string Proc);

    [Fact]
    public void Position_candidates_prefer_station_then_line_then_unplaced_positions_of_the_process()
    {
        var all = new List<P>
        {
            new("IMG-CWRAP", "IMG-01", "ST-03", "IMG"), new("IMG-LEAD", "IMG-01", null, "IMG"),
            new("IMG-FLOAT", null, null, "IMG"), new("INJ-1800", "INJ-01", "ST-01", "INJ"),
        };
        List<string> Ids(string line, string? st, string? proc) =>
            CandidatePositions(all, p => p.Line, p => p.Station, p => p.Proc, line, st, proc).Select(p => p.Id).ToList();
        Assert.Equal(["IMG-CWRAP"], Ids("IMG-01", "ST-03", "IMG"));
        Assert.Equal(["IMG-LEAD"], Ids("IMG-01", "ST-09", "IMG"));     // 스테이션에 연결된 포지션이 없으면 라인
        Assert.Equal(["IMG-FLOAT"], Ids("IMG-02", "ST-01", "IMG"));    // 라인에도 없으면 그 공정의 위치 미지정
        Assert.Empty(Ids("PNT-01", null, "PNT"));
    }

    [Fact]
    public void Intervals_overlap_including_open_ones()
    {
        Assert.True(Overlaps(T0, T0.AddHours(8), T0.AddHours(7), null));
        Assert.False(Overlaps(T0, T0.AddHours(8), T0.AddHours(8), T0.AddHours(9)));   // 끝 = 다음 시작은 겹치지 않음
        Assert.True(Overlaps(T0, null, T0.AddDays(1), T0.AddDays(1).AddHours(1)));
    }

    // ── AMES_DEV 저장 경로 ───────────────────────────────────────────────────
    const string WriteSkip = "set AMES_TEST_CONN (local DB) to run — creates and removes a test worker, positions and attendance";
    const string Actor = "itest-att";

    [SkippableFact]
    public void Check_in_move_out_and_manual_correction_roundtrip()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, WriteSkip);
        var f = TryFactory(); Skip.If(f is null, WriteSkip);
        var repo = new LaborRepository(f!);
        const string no = "ITEST-ATT-01", p1 = "ITEST-ATT-P1", p2 = "ITEST-ATT-P2";
        void Cleanup() => Exec(f!, """
            DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_Worker w ON w.WorkerID = a.WorkerID WHERE w.EmployeeNo = @No;
            DELETE dbo.MD_LaborPosition WHERE PositionID IN (@P1, @P2);
            DELETE dbo.MD_Worker WHERE EmployeeNo = @No;
            """, ("@No", no), ("@P1", p1), ("@P2", p2));
        Cleanup();
        try
        {
            Exec(f!, "INSERT dbo.MD_Worker (EmployeeNo, EmployeeName, ActiveFlag, CreatedBy, CreatedTS) VALUES (@No, N'테스트 작업자', 1, @A, SYSDATETIME())",
                ("@No", no), ("@A", Actor));
            foreach (var p in new[] { p1, p2 })
                repo.InsertPosition(new(p, "IMG", p, null, null, null, false, 0, true, null, null, null, null), Actor);

            var t = new DateTime(2026, 12, 1, 8, 0, 0);   // 복구 반영과 같은 경로 — 시각을 넘긴다
            var a = repo.CheckIn(no, p1, "ST-T", LaborRepository.SourceBadge, no, "A", t);
            Assert.Equal(AttendanceRules.Action.CheckIn, a.Action);
            Assert.Equal("A", a.Row.ShiftCode);
            Assert.Equal(new DateOnly(2026, 12, 1), a.Row.WorkDate);
            Assert.Equal("테스트 작업자", a.Row.EmployeeName);

            var m = repo.CheckIn(no, p2, "ST-T", LaborRepository.SourceBadge, no, "A", t.AddHours(2));
            Assert.Equal(AttendanceRules.Action.Move, m.Action);
            Assert.Equal(p1, m.FromPositionID);
            Assert.Equal(p2, Assert.Single(repo.ListOpen([p1, p2])).PositionID);

            var o = repo.CheckOut(no, no, t.AddHours(8));
            Assert.Equal(t.AddHours(8), o!.OutTS);
            Assert.Null(repo.FindOpen(no));
            Assert.Null(repo.CheckOut(no, no, t.AddHours(9)));   // 재전송 — 무해

            var rows = repo.ListAttendance(new(2026, 12, 1), new(2026, 12, 1)).Where(r => r.EmployeeNo == no).ToList();
            Assert.Equal(2, rows.Count);
            Assert.Equal(t.AddHours(2), rows.Single(r => r.PositionID == p1).OutTS);

            // 보정: 겹치는 수기 추가는 거부, 겹치지 않으면 저장
            var wid = rows[0].WorkerID;
            Assert.Throws<LaborRepository.AttendanceOverlapException>(() =>
                repo.InsertManual(wid, p1, t.AddHours(1), t.AddHours(3), null, null, Actor, "A"));
            var mid = repo.InsertManual(wid, p1, t.AddHours(9), t.AddHours(10), 0, "web", Actor, "A");
            repo.UpdateAttendance(mid, p2, t.AddHours(9), t.AddHours(11), 15, "fixed", Actor, "A");
            Assert.Equal(15, repo.ListAttendance(new(2026, 12, 1), new(2026, 12, 1)).Single(r => r.AttendanceID == mid).BreakMin);
            repo.DeleteAttendance(mid);

            Assert.Throws<LaborRepository.UnknownWorkerException>(() =>
                repo.CheckIn("ITEST-NO-SUCH", p1, null, LaborRepository.SourceBadge, Actor, "A", t));
            Assert.Throws<LaborRepository.PositionInUseException>(() => repo.DeletePosition(p1));
        }
        finally { Cleanup(); }
    }
    // 12-02 POP 로그인 = 자동 투입 · 직접 로그아웃 = 투입 종료
    [Fact]
    public void Login_checks_in_only_a_shop_worker_at_a_single_position_station()
    {
        var one = new[] { "IMG-L1-MOLD" };
        Assert.Equal("IMG-L1-MOLD", LoginCheckInPosition(true, "IMG", one, null));
        Assert.Equal("IMG-L1-MOLD", LoginCheckInPosition(true, "img", one, "INJ-03"));      // 다른 자리에 열려 있음 → 이동
        Assert.Null(LoginCheckInPosition(true, "IMG", one, "img-l1-mold"));                  // 이미 투입 중 — 새 행 없음
        Assert.Null(LoginCheckInPosition(false, "IMG", one, null));                          // 웹 계정 등 현장 작업자 아님
        Assert.Null(LoginCheckInPosition(true, "IMG", new[] { "IMG-L1-MOLD", "IMG-L1-WRAP" }, null)); // 자리가 하나로 안 정해짐
        Assert.Null(LoginCheckInPosition(true, "IMG", Array.Empty<string>(), null));
        Assert.Null(LoginCheckInPosition(true, "QC", one, null));                            // 간접 인원 보류
    }

    [Fact]
    public void Only_a_manual_logout_ends_the_workers_attendance()
    {
        Assert.True(LogoutEndsAttendance(true, "USER", "INJ-03"));
        Assert.False(LogoutEndsAttendance(true, "IDLE", "INJ-03"));   // 화면을 안 만졌을 뿐 — 일은 계속
        Assert.False(LogoutEndsAttendance(true, "USER", null));       // 투입 중 아님
        Assert.False(LogoutEndsAttendance(false, "USER", "INJ-03"));
    }
}
