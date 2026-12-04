using AMES.Data.Connection;
using AMES.Data.Repositories;
using AMES.Pop.Common;
using AMES.Pop.Services;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Pop.Tests;

/// <summary>
/// 투입 체크 오프라인(11-30 2단계) — DB 가 끊긴 동안 찍은 체크인·체크아웃이 화면(지금 투입 중)에 바로 보이고, 복구 뒤 찍은 시각 그대로
/// HR_Attendance 에 반영되며 처음 보는 EOS 배지는 그때 작업자로 등록된다. AMES_TEST_CONN 이 닿을 때만 돈다(쓰기 — 로컬 DB 권장).
/// </summary>
[Collection("OfflineAuth")]
public sealed class OfflineAttendReplayDbTests : IDisposable
{
    private const string No = "ITEST-ATT-OFF", Pos = "ITEST-ATT-OFFP", Line = "ITEST-ATT-L", Station = "ITEST-ATT-S";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ames-attreplay-" + Guid.NewGuid().ToString("N"));
    private readonly string _origDir = OfflineStore.Dir;
    private readonly AmesConnectionFactory? _factory;
    private static readonly string Conn = Environment.GetEnvironmentVariable("AMES_TEST_CONN") ?? "";

    public OfflineAttendReplayDbTests()
    {
        OfflineStore.Dir = _dir;
        OfflineWork.ResetForTests();
        OfflineReads.ResetForTests();
        try
        {
            var f = new AmesConnectionFactory(Conn);
            using (f.OpenConnection()) { }
            _factory = f;
            PopServices.Initialize(Conn);
            Clean();
        }
        catch { _factory = null; }
    }

    public void Dispose()
    {
        DbHealth.RecordSuccess();
        if (_factory is not null) Clean();
        OfflineStore.Dir = _origDir;
        OfflineWork.ResetForTests();
        OfflineReads.ResetForTests();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Clean()
    {
        using var conn = _factory!.OpenConnection();
        using var cmd = new SqlCommand("""
            DELETE a FROM dbo.HR_Attendance a JOIN dbo.MD_Worker w ON w.WorkerID = a.WorkerID WHERE w.EmployeeNo = @No;
            DELETE dbo.MD_LaborPosition WHERE PositionID = @P;
            DELETE dbo.MD_Worker WHERE EmployeeNo = @No;
            """, conn);
        cmd.Parameters.AddWithValue("@No", No);
        cmd.Parameters.AddWithValue("@P", Pos);
        cmd.ExecuteNonQuery();
    }

    private static List<DateTime> SpreadTimes(params int[] minutesAgo)
    {
        var file = OfflineStore.Load<WorkOpsFile>("work-ops.bin")!;
        var now = DateTime.Now;
        var times = minutesAgo.Select(m => new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0).AddMinutes(-m)).ToList();
        for (var i = 0; i < file.Ops.Count; i++) file.Ops[i].At = times[i];
        OfflineStore.Save("work-ops.bin", file);
        OfflineWork.ResetForTests();
        return times;
    }

    [SkippableFact]
    public void Offline_check_in_and_out_show_at_once_and_replay_at_their_scan_times()
    {
        Skip.If(_factory is null, "AMES_DEV unreachable");
        var position = new LaborRepository.PositionRow(Pos, "IMG", "오프라인 포지션", null, Line, Station, false, 0, true, null, null, null, null);
        PopServices.Labor.InsertPosition(position, "ITEST");

        DbHealth.RecordFailure();
        OfflineReads.Put("attend.positions", new List<LaborRepository.PositionRow> { position });   // 온라인 때 받아 둔 사본
        var loc = new AttendLocation(Line, Station, "IMG");
        Assert.Equal(Pos, Assert.Single(OfflineAttend.Candidates(loc)).PositionID);
        Assert.Null(OfflineAttend.OpenOf(No, loc).PositionID);

        OfflineAttend.Enqueue(OfflineAttend.KindIn, No, "오프라인 작업자", Pos, loc, eosBadge: true);
        Assert.Equal(Pos, OfflineAttend.OpenOf(No, loc).PositionID);
        Assert.True(Assert.Single(OfflineAttend.OpenAt(loc)).Pending);

        OfflineAttend.Enqueue(OfflineAttend.KindOut, No, "오프라인 작업자", null, loc, eosBadge: true);
        Assert.Empty(OfflineAttend.OpenAt(loc));
        var t = SpreadTimes(60, 10);

        DbHealth.RecordSuccess();
        OfflineWork.Replay();
        Assert.Equal(0, OfflineWork.PendingCount);
        Assert.Empty(OfflineWork.Conflicts);

        var row = Assert.Single(PopServices.Labor.ListAttendance(DateOnly.FromDateTime(t[0]).AddDays(-1), DateOnly.FromDateTime(t[1]).AddDays(1)),
                                r => r.EmployeeNo == No);
        Assert.Equal(t[0], row.InTS);
        Assert.Equal(t[1], row.OutTS);
        Assert.Equal(LaborRepository.SourceBadge, row.Source);
        Assert.Equal("오프라인 작업자", row.EmployeeName);   // 처음 보는 EOS 배지 — 복구 때 작업자로 등록
        Assert.Null(PopServices.Labor.FindOpen(No));
    }
    // 12-02 POP 로그인 = 자동 투입 — 오프라인에서 큐에 올린 로그인 투입은 복구 때 출처 LOGIN 으로 남는다
    [SkippableFact]
    public void Offline_login_check_in_replays_with_the_login_source()
    {
        Skip.If(_factory is null, "AMES_DEV unreachable");
        var position = new LaborRepository.PositionRow(Pos, "IMG", "오프라인 포지션", null, Line, Station, false, 0, true, null, null, null, null);
        PopServices.Labor.InsertPosition(position, "ITEST");

        DbHealth.RecordFailure();
        var loc = new AttendLocation(Line, Station, "IMG");
        OfflineAttend.Enqueue(OfflineAttend.KindIn, No, "오프라인 작업자", Pos, loc, eosBadge: true, LaborRepository.SourceLogin);
        var t = SpreadTimes(30);

        DbHealth.RecordSuccess();
        OfflineWork.Replay();
        Assert.Empty(OfflineWork.Conflicts);
        var open = PopServices.Labor.FindOpen(No);
        Assert.NotNull(open);
        Assert.Equal(LaborRepository.SourceLogin, open!.Source);
        Assert.Equal(t[0], open.InTS);
    }
}
