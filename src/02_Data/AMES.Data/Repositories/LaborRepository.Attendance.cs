using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// 투입 완료(HR_Attendance) — POP 투입 체크(작업자 본인 배지)와 웹 MD-038 보정(11-30 2단계).
/// 근무일·교대는 체크인 시각으로 실적과 같은 규칙(<see cref="ProdCalendar.ResolveNow"/>)으로 정한다. 시각은 DB 서버 시각이고,
/// 오프라인에서 찍은 것은 복구 때 발생 시각(<c>at</c>)으로 반영한다. 한 사람은 열린 행 1개(필터 유니크 UX_HR_Attendance_Open).
/// </summary>
public sealed partial class LaborRepository
{
    public const string SourceBadge = "BADGE", SourceLogin = "LOGIN", SourceWeb = "WEB";   // LOGIN = POP 로그인 자동 투입(12-02)
    const string AutoCloseActor = "AUTO-CLOSE";

    public sealed record AttendanceRow(
        int AttendanceID, int WorkerID, string EmployeeNo, string EmployeeName, DateOnly WorkDate, string ShiftCode, string PositionID,
        DateTime InTS, DateTime? OutTS, int? BreakMin, string Source, bool AutoCloseFlag, string? TerminalID, string? Note,
        string? CreatedBy, DateTime? CreatedTS, string? ModifiedBy, DateTime? ModifiedTS);

    const string AttSelect = """
        SELECT a.AttendanceID, a.WorkerID, w.EmployeeNo, w.EmployeeName, a.WorkDate, a.ShiftCode, a.PositionID,
               a.InTS, a.OutTS, a.BreakMin, a.Source, a.AutoCloseFlag, a.TerminalID, a.Note,
               a.CreatedBy, a.CreatedTS, a.ModifiedBy, a.ModifiedTS
        FROM   dbo.HR_Attendance a
        JOIN   dbo.MD_Worker w ON w.WorkerID = a.WorkerID
        """;

    static AttendanceRow MapAtt(SqlDataReader r) => new(
        r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), DateOnly.FromDateTime(r.GetDateTime(4)), r.GetString(5), r.GetString(6),
        r.GetDateTime(7), r.IsDBNull(8) ? null : r.GetDateTime(8), r.IsDBNull(9) ? null : r.GetInt32(9), r.GetString(10), r.GetBoolean(11),
        Str(r, 12), Str(r, 13), Str(r, 14), Dt(r, 15), Str(r, 16), Dt(r, 17));

    static List<AttendanceRow> ReadAtt(SqlCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<AttendanceRow>();
        while (r.Read()) list.Add(MapAtt(r));
        return list;
    }

    /// <summary>그 사람의 열린 투입(작업 중) — 없으면 null.</summary>
    public AttendanceRow? FindOpen(string employeeNo)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(AttSelect + " WHERE w.EmployeeNo = @No AND a.OutTS IS NULL", conn);
        ColumnParams.AddFilter(cmd, "@No", "MD_Worker.EmployeeNo", employeeNo);
        return ReadAtt(cmd).FirstOrDefault();
    }

    /// <summary>이 포지션들에 지금 투입 중인 사람(POP 「지금 투입 중」).</summary>
    public List<AttendanceRow> ListOpen(IReadOnlyCollection<string> positionIds)
    {
        if (positionIds.Count == 0) return new();
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("", conn);
        var names = new List<string>();
        var i = 0;
        foreach (var id in positionIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var n = "@P" + i++;
            names.Add(n);
            ColumnParams.AddFilter(cmd, n, "HR_Attendance.PositionID", id);
        }
        cmd.CommandText = AttSelect + $" WHERE a.OutTS IS NULL AND a.PositionID IN ({string.Join(",", names)}) ORDER BY a.InTS";
        return ReadAtt(cmd);
    }

    /// <summary>근무일 범위의 투입 기록(MD-038).</summary>
    public List<AttendanceRow> ListAttendance(DateOnly from, DateOnly to)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(AttSelect + " WHERE a.WorkDate BETWEEN @From AND @To ORDER BY a.WorkDate, a.ShiftCode, a.PositionID, a.InTS", conn);
        ColumnParams.AddFilter(cmd, "@From", "HR_Attendance.WorkDate", from.ToDateTime(TimeOnly.MinValue));
        ColumnParams.AddFilter(cmd, "@To",   "HR_Attendance.WorkDate", to.ToDateTime(TimeOnly.MinValue));
        return ReadAtt(cmd);
    }

    public sealed record ScanResult(AttendanceRules.Action Action, AttendanceRow Row, string? FromPositionID);

    /// <summary>
    /// 체크인 — 그 사람의 열린 투입이 있으면 그 시각으로 닫고(이동) 새 행을 연다. 한 트랜잭션.
    /// 복구 반영(<paramref name="at"/>)이 이미 있는 더 늦은 열린 행보다 앞이면 그 행을 건드리지 않고 그 행 시작까지의 닫힌 구간으로 넣는다.
    /// </summary>
    /// <param name="fallbackShift">교대 창에 걸리지 않을 때(공통코드 미설정) 쓸 교대.</param>
    public ScanResult CheckIn(string employeeNo, string positionId, string? terminalId, string source, string actor,
                              string fallbackShift, DateTime? at = null)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var workerId = RequireWorker(conn, tx, employeeNo);
        RequirePosition(conn, tx, positionId);
        var (now, prodDate, shift) = ProdCalendar.ResolveNow(conn, tx, at);

        string? fromPos = null;
        DateTime? laterOpenIn = null;
        using (var open = new SqlCommand("""
            SELECT AttendanceID, PositionID, InTS FROM dbo.HR_Attendance WITH (UPDLOCK, HOLDLOCK)
            WHERE  WorkerID = @W AND OutTS IS NULL
            """, conn, tx))
        {
            ColumnParams.Add(open, "@W", "HR_Attendance.WorkerID", workerId);
            using var r = open.ExecuteReader();
            if (r.Read())
            {
                var (openId, openPos, openIn) = (r.GetInt32(0), r.GetString(1), r.GetDateTime(2));
                r.Close();
                if (openIn > now) laterOpenIn = openIn;
                else
                {
                    CloseRow(conn, tx, openId, now, autoClose: false, actor);
                    fromPos = openPos;
                }
            }
        }

        using var ins = new SqlCommand("""
            INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, TerminalID, CreatedBy, CreatedTS)
            VALUES (@W, @Day, @Shift, @Pos, @In, @Out, NULL, @Src, 0, @Term, @Actor, SYSDATETIME());
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, conn, tx);
        ColumnParams.Add(ins, "@W",     "HR_Attendance.WorkerID",   workerId);
        ColumnParams.Add(ins, "@Day",   "HR_Attendance.WorkDate",   prodDate.Date);
        ColumnParams.Add(ins, "@Shift", "HR_Attendance.ShiftCode",  shift ?? fallbackShift);
        ColumnParams.Add(ins, "@Pos",   "HR_Attendance.PositionID", positionId);
        ColumnParams.Add(ins, "@In",    "HR_Attendance.InTS",       now);
        ColumnParams.Add(ins, "@Out",   "HR_Attendance.OutTS",      laterOpenIn);
        ColumnParams.Add(ins, "@Src",   "HR_Attendance.Source",     source);
        ColumnParams.Add(ins, "@Term",  "HR_Attendance.TerminalID", Blank(terminalId));
        ColumnParams.Add(ins, "@Actor", "HR_Attendance.CreatedBy",  actor);
        var id = (int)ins.ExecuteScalar()!;
        var row = ReadOne(conn, tx, id);
        tx.Commit();
        return new ScanResult(fromPos is null ? AttendanceRules.Action.CheckIn : AttendanceRules.Action.Move, row, fromPos);
    }

    /// <summary>체크아웃 — 열린 투입을 지금(또는 <paramref name="at"/>)으로 닫는다. 열린 투입이 없으면 null(복구 재전송이면 무해).</summary>
    public AttendanceRow? CheckOut(string employeeNo, string actor, DateTime? at = null)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        var workerId = RequireWorker(conn, tx, employeeNo, activeOnly: false);
        var (now, _, _) = ProdCalendar.ResolveNow(conn, tx, at);
        int? openId = null;
        using (var open = new SqlCommand("""
            SELECT AttendanceID FROM dbo.HR_Attendance WITH (UPDLOCK, HOLDLOCK)
            WHERE  WorkerID = @W AND OutTS IS NULL AND InTS <= @Now
            """, conn, tx))
        {
            ColumnParams.Add(open, "@W", "HR_Attendance.WorkerID", workerId);
            ColumnParams.Add(open, "@Now", "HR_Attendance.InTS", now);
            if (open.ExecuteScalar() is int v) openId = v;
        }
        if (openId is null) { tx.Commit(); return null; }
        CloseRow(conn, tx, openId.Value, now, autoClose: false, actor);
        var row = ReadOne(conn, tx, openId.Value);
        tx.Commit();
        return row;
    }

    /// <summary>
    /// 체크아웃을 빠뜨린 행을 교대 끝(<see cref="AttendanceRules.ShiftEnd"/>)에 닫는다(AutoCloseFlag=1 — MD-038 에서 보정).
    /// POP 투입 체크·MD-038 조회 때 부른다. 닫은 행 수.
    /// </summary>
    public int CloseExpired()
    {
        using var conn = _factory.OpenConnection();
        var shifts = new Dictionary<string, (string? Window, string? Actual)>(StringComparer.OrdinalIgnoreCase);
        using (var sc = new SqlCommand("SELECT CodeValue, Attribute1, Attribute2 FROM dbo.MD_CodeItem WHERE GroupCode = 'WORK_SHIFT'", conn))
        using (var r = sc.ExecuteReader())
            while (r.Read()) if (!r.IsDBNull(0)) shifts[r.GetString(0)] = (Str(r, 1), Str(r, 2));

        DateTime now;
        var due = new List<(int Id, DateTime End)>();
        using (var oc = new SqlCommand("SELECT SYSDATETIME(); SELECT AttendanceID, ShiftCode, InTS FROM dbo.HR_Attendance WHERE OutTS IS NULL", conn))
        using (var r = oc.ExecuteReader())
        {
            r.Read(); now = r.GetDateTime(0);
            r.NextResult();
            while (r.Read())
            {
                var shift = shifts.TryGetValue(r.GetString(1), out var s) ? s : default;
                if (AttendanceRules.ShiftEnd(r.GetDateTime(2), shift.Window, shift.Actual) is { } end && end <= now)
                    due.Add((r.GetInt32(0), end));
            }
        }
        var n = 0;
        foreach (var (id, end) in due)
        {
            using var up = new SqlCommand("""
                UPDATE dbo.HR_Attendance SET OutTS = @End, AutoCloseFlag = 1, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
                WHERE  AttendanceID = @Id AND OutTS IS NULL AND InTS < @End
                """, conn);
            ColumnParams.Add(up, "@Id",    "HR_Attendance.AttendanceID", id);
            ColumnParams.Add(up, "@End",   "HR_Attendance.OutTS",        end);
            ColumnParams.Add(up, "@Actor", "HR_Attendance.ModifiedBy",   AutoCloseActor);
            n += up.ExecuteNonQuery();
        }
        return n;
    }

    // ── 웹 보정(MD-038) ──────────────────────────────────────────────────────

    public sealed class AttendanceOverlapException() : InvalidOperationException("The worker already has attendance in this time range.");

    /// <summary>수기 추가(Source=WEB) — 같은 사람의 다른 구간과 겹치면 <see cref="AttendanceOverlapException"/>.</summary>
    public int InsertManual(int workerId, string positionId, DateTime inTs, DateTime? outTs, int? breakMin, string? note,
                            string actor, string fallbackShift)
    {
        CheckRange(inTs, outTs, breakMin);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        RequirePosition(conn, tx, positionId);
        RequireNoOverlap(conn, tx, workerId, null, inTs, outTs);
        var (_, day, shift) = ProdCalendar.ResolveNow(conn, tx, inTs);
        using var ins = new SqlCommand("""
            INSERT dbo.HR_Attendance (WorkerID, WorkDate, ShiftCode, PositionID, InTS, OutTS, BreakMin, Source, AutoCloseFlag, Note, CreatedBy, CreatedTS)
            VALUES (@W, @Day, @Shift, @Pos, @In, @Out, @Brk, @Src, 0, @Note, @Actor, SYSDATETIME());
            SELECT CAST(SCOPE_IDENTITY() AS int);
            """, conn, tx);
        ColumnParams.Add(ins, "@W",     "HR_Attendance.WorkerID",   workerId);
        ColumnParams.Add(ins, "@Day",   "HR_Attendance.WorkDate",   day.Date);
        ColumnParams.Add(ins, "@Shift", "HR_Attendance.ShiftCode",  shift ?? fallbackShift);
        ColumnParams.Add(ins, "@Pos",   "HR_Attendance.PositionID", positionId);
        ColumnParams.Add(ins, "@In",    "HR_Attendance.InTS",       inTs);
        ColumnParams.Add(ins, "@Out",   "HR_Attendance.OutTS",      outTs);
        ColumnParams.Add(ins, "@Brk",   "HR_Attendance.BreakMin",   breakMin);
        ColumnParams.Add(ins, "@Src",   "HR_Attendance.Source",     SourceWeb);
        ColumnParams.Add(ins, "@Note",  "HR_Attendance.Note",       Blank(note));
        ColumnParams.Add(ins, "@Actor", "HR_Attendance.CreatedBy",  actor);
        var id = (int)ins.ExecuteScalar()!;
        tx.Commit();
        return id;
    }

    /// <summary>보정 — 포지션·시각·휴게·메모. 근무일·교대는 체크인 시각으로 다시 정하고, 사람이 확인했으므로 자동 마감 표시를 끈다.</summary>
    public void UpdateAttendance(int attendanceId, string positionId, DateTime inTs, DateTime? outTs, int? breakMin, string? note,
                                 string actor, string fallbackShift)
    {
        CheckRange(inTs, outTs, breakMin);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        RequirePosition(conn, tx, positionId);
        var cur = ReadOne(conn, tx, attendanceId);
        RequireNoOverlap(conn, tx, cur.WorkerID, attendanceId, inTs, outTs);
        var (_, day, shift) = ProdCalendar.ResolveNow(conn, tx, inTs);
        using var up = new SqlCommand("""
            UPDATE dbo.HR_Attendance
            SET    WorkDate = @Day, ShiftCode = @Shift, PositionID = @Pos, InTS = @In, OutTS = @Out, BreakMin = @Brk, Note = @Note,
                   AutoCloseFlag = 0, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  AttendanceID = @Id
            """, conn, tx);
        ColumnParams.Add(up, "@Id",    "HR_Attendance.AttendanceID", attendanceId);
        ColumnParams.Add(up, "@Day",   "HR_Attendance.WorkDate",     day.Date);
        ColumnParams.Add(up, "@Shift", "HR_Attendance.ShiftCode",    shift ?? fallbackShift);
        ColumnParams.Add(up, "@Pos",   "HR_Attendance.PositionID",   positionId);
        ColumnParams.Add(up, "@In",    "HR_Attendance.InTS",         inTs);
        ColumnParams.Add(up, "@Out",   "HR_Attendance.OutTS",        outTs);
        ColumnParams.Add(up, "@Brk",   "HR_Attendance.BreakMin",     breakMin);
        ColumnParams.Add(up, "@Note",  "HR_Attendance.Note",         Blank(note));
        ColumnParams.Add(up, "@Actor", "HR_Attendance.ModifiedBy",   actor);
        up.ExecuteNonQuery();
        tx.Commit();
    }

    public void DeleteAttendance(int attendanceId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("DELETE dbo.HR_Attendance WHERE AttendanceID = @Id", conn);
        ColumnParams.Add(cmd, "@Id", "HR_Attendance.AttendanceID", attendanceId);
        cmd.ExecuteNonQuery();
    }

    static void CheckRange(DateTime inTs, DateTime? outTs, int? breakMin)
    {
        if (outTs is { } o && o <= inTs) throw new InvalidOperationException("MD.Attend.Err.OutBeforeIn");
        if (breakMin is < 0 or > 1440) throw new InvalidOperationException("MD.Attend.Err.Break");
    }

    static void RequireNoOverlap(SqlConnection conn, SqlTransaction tx, int workerId, int? exceptId, DateTime inTs, DateTime? outTs)
    {
        using var cmd = new SqlCommand("""
            SELECT COUNT(*) FROM dbo.HR_Attendance WITH (UPDLOCK, HOLDLOCK)
            WHERE  WorkerID = @W AND (@Ex IS NULL OR AttendanceID <> @Ex)
              AND  InTS < ISNULL(@Out, '9999-12-31') AND @In < ISNULL(OutTS, '9999-12-31')
            """, conn, tx);
        ColumnParams.Add(cmd, "@W",   "HR_Attendance.WorkerID",     workerId);
        ColumnParams.Add(cmd, "@Ex",  "HR_Attendance.AttendanceID", exceptId);
        ColumnParams.Add(cmd, "@In",  "HR_Attendance.InTS",         inTs);
        ColumnParams.Add(cmd, "@Out", "HR_Attendance.OutTS",        outTs);
        if ((int)cmd.ExecuteScalar()! > 0) throw new AttendanceOverlapException();
    }

    static void CloseRow(SqlConnection conn, SqlTransaction tx, int id, DateTime at, bool autoClose, string actor)
    {
        // 같은 초에 다시 찍어도 구간이 0 이하가 되지 않게(CK_HR_Attendance_Range: OutTS > InTS)
        using var cmd = new SqlCommand("""
            UPDATE dbo.HR_Attendance
            SET    OutTS = CASE WHEN @At > InTS THEN @At ELSE DATEADD(second, 1, InTS) END,
                   AutoCloseFlag = @Auto, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  AttendanceID = @Id
            """, conn, tx);
        ColumnParams.Add(cmd, "@Id",    "HR_Attendance.AttendanceID",  id);
        ColumnParams.Add(cmd, "@At",    "HR_Attendance.OutTS",         at);
        ColumnParams.Add(cmd, "@Auto",  "HR_Attendance.AutoCloseFlag", autoClose);
        ColumnParams.Add(cmd, "@Actor", "HR_Attendance.ModifiedBy",    actor);
        cmd.ExecuteNonQuery();
    }

    static AttendanceRow ReadOne(SqlConnection conn, SqlTransaction tx, int id)
    {
        using var cmd = new SqlCommand(AttSelect + " WHERE a.AttendanceID = @Id", conn, tx);
        ColumnParams.Add(cmd, "@Id", "HR_Attendance.AttendanceID", id);
        return ReadAtt(cmd).FirstOrDefault() ?? throw new InvalidOperationException($"Attendance {id} was not found.");
    }

    public sealed class UnknownWorkerException(string employeeNo)
        : InvalidOperationException($"Worker {employeeNo} is not a registered active shop-floor worker.")
    {
        public string EmployeeNo { get; } = employeeNo;
    }

    // 투입은 현장 작업자(MD_Worker)만 — 사용 안 함 작업자는 체크인 불가(체크아웃은 받는다)
    static int RequireWorker(SqlConnection conn, SqlTransaction tx, string employeeNo, bool activeOnly = true)
    {
        using var cmd = new SqlCommand("SELECT WorkerID, ActiveFlag FROM dbo.MD_Worker WHERE EmployeeNo = @No", conn, tx);
        ColumnParams.AddFilter(cmd, "@No", "MD_Worker.EmployeeNo", employeeNo);
        using var r = cmd.ExecuteReader();
        if (!r.Read() || (activeOnly && !r.GetBoolean(1))) throw new UnknownWorkerException(employeeNo);
        return r.GetInt32(0);
    }
}
