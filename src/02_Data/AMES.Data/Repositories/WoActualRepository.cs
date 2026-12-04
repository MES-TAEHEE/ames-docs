using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// WO 의 「실제 작업 이력」(12-04) — 라인·공정별 가동 구간·정지·비가동 시간대 가동·계획 대비·작업자. 읽기 전용.
/// 가동 구간은 LOT 생산 시각(tbl_Lot.ProducedAt — 사출은 샷 시각), LOT 이 없으면 확정 시각으로 <b>추정</b>한 값이다.
/// </summary>
public sealed class WoActualRepository(AmesConnectionFactory factory)
{
    /// <param name="Reasons">그 정지에 겹치는 비가동 기록(PP_LineDowntimeLog)의 사유. 비면 기록 없음.</param>
    public sealed record Stop(DateTime Start, DateTime End, IReadOnlyList<string> Reasons);

    /// <param name="Source">HR_Attendance.Source — BADGE·LOGIN·WEB</param>
    public sealed record Worker(string EmployeeNo, string Name, string PositionName, DateTime InTs, DateTime? OutTs, string Source);

    /// <param name="FromShots">true = LOT 생산 시각, false = 확정 시각.</param>
    /// <param name="OutsideOperatingMin">가동 구간 중 라인 시간 패턴의 가동 시간 밖(휴게·비가동)에 돌린 분.</param>
    /// <param name="PlannedEnd">라인 일정의 마지막 슬롯 끝. 일정이 없으면 null.</param>
    public sealed record LineActual(string LineId, string ProcessCode, bool FromShots, DateTime Start, DateTime End,
        IReadOnlyList<ActualRunRules.Run> Runs, IReadOnlyList<Stop> Stops, int RunMin, int OutsideOperatingMin,
        DateTime? PlannedEnd, IReadOnlyList<Worker> Workers);

    public List<LineActual> Get(int woId, TimeSpan? gap = null)
    {
        var threshold = gap ?? ActualRunRules.DefaultGap;
        using var conn = factory.OpenConnection();

        var lots     = Events(conn, woId, "SELECT LineID, ProcessCode, ProducedAt FROM dbo.tbl_Lot WHERE WoID = @Wo AND ProducedAt IS NOT NULL;");
        var confirms = Events(conn, woId, "SELECT LineID, ProcessCode, EntryAt FROM dbo.PR_ProductionResult WHERE WoID = @Wo AND EntryAt IS NOT NULL;");

        var schedule = new LineScheduleRepository(factory);
        var result = new List<LineActual>();
        foreach (var key in lots.Keys.Union(confirms.Keys))
        {
            bool fromShots = lots.ContainsKey(key);
            var runs  = ActualRunRules.Runs(fromShots ? lots[key] : confirms[key], threshold);
            var start = runs[0].Start;
            var end   = runs[^1].End;

            var stops = runs.Zip(runs.Skip(1), (a, b) => (From: a.End, To: b.Start))
                .Select(g => new Stop(g.From, g.To, Reasons(conn, key.Line, g.From, g.To))).ToList();

            var days    = new Dictionary<DateTime, LineScheduleRepository.DayCapacity>();
            var outside = runs.Sum(r =>
            {
                if (!days.TryGetValue(r.Start.Date, out var cap)) days[r.Start.Date] = cap = schedule.GetDayCapacity(key.Line, r.Start.Date);
                return ActualRunRules.OutsideOperatingMin(r.Start, r.End, cap.OperatingBands);
            });

            result.Add(new LineActual(key.Line, key.Process, fromShots, start, end, runs, stops,
                (int)runs.Sum(r => (r.End - r.Start).TotalMinutes), outside,
                PlannedEnd(conn, schedule, woId, key.Line), Workers(conn, key.Line, start, end)));
        }
        return result.OrderBy(r => r.Start).ToList();
    }

    static Dictionary<(string Line, string Process), List<DateTime>> Events(SqlConnection conn, int woId, string sql)
    {
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Wo", "PP_WorkOrder.WoID", woId);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<(string, string), List<DateTime>>();
        while (r.Read())
        {
            var key = (r[0] as string ?? "", r[1] as string ?? "");
            if (!map.TryGetValue(key, out var list)) map[key] = list = new();
            list.Add(r.GetDateTime(2));
        }
        return map;
    }

    static List<string> Reasons(SqlConnection conn, string lineId, DateTime from, DateTime to)
    {
        using var cmd = new SqlCommand("""
            SELECT DISTINCT ReasonCode FROM dbo.PP_LineDowntimeLog
            WHERE  LineID = @Line AND ReasonCode IS NOT NULL AND StartTS < @To AND ISNULL(EndTS, '9999-12-31') > @From;
            """, conn);
        ColumnParams.AddFilter(cmd, "@Line", "PP_LineDowntimeLog.LineID", lineId);
        ColumnParams.AddFilter(cmd, "@From", "PP_LineDowntimeLog.StartTS", from);
        ColumnParams.AddFilter(cmd, "@To",   "PP_LineDowntimeLog.StartTS", to);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    static DateTime? PlannedEnd(SqlConnection conn, LineScheduleRepository schedule, int woId, string lineId)
    {
        var slots = new List<(DateTime Date, int Start, int End)>();
        using (var cmd = new SqlCommand("""
            SELECT ScheduleDate, StartMin, EndMin FROM dbo.PP_LineSchedule
            WHERE  WoID = @Wo AND LineID = @Line AND EntryType = 'WO' AND ISNULL(Status,'') <> 'CANCELLED' AND EndMin > StartMin;
            """, conn))
        {
            ColumnParams.AddFilter(cmd, "@Wo",   "PP_LineSchedule.WoID", woId);
            ColumnParams.AddFilter(cmd, "@Line", "PP_LineSchedule.LineID", lineId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) slots.Add((r.GetDateTime(0), Convert.ToInt32(r[1]), Convert.ToInt32(r[2])));
        }
        // 하루 시작 전 시각의 슬롯은 달력으로는 다음 날 새벽이다
        return slots.Count == 0 ? null : slots.Max(s =>
            s.Date.AddMinutes(s.End + (s.Start < schedule.GetDayCapacity(lineId, s.Date).DayStart ? 1440 : 0)));
    }

    static List<Worker> Workers(SqlConnection conn, string lineId, DateTime from, DateTime to)
    {
        using var cmd = new SqlCommand("""
            IF OBJECT_ID('dbo.HR_Attendance','U') IS NOT NULL
                SELECT w.EmployeeNo, w.EmployeeName, p.PositionName, a.InTS, a.OutTS, a.Source
                FROM   dbo.HR_Attendance a
                JOIN   dbo.MD_Worker w        ON w.WorkerID = a.WorkerID
                JOIN   dbo.MD_LaborPosition p ON p.PositionID = a.PositionID
                WHERE  p.LineID = @Line AND a.InTS <= @To AND ISNULL(a.OutTS, '9999-12-31') >= @From
                ORDER  BY a.InTS, w.EmployeeNo;
            """, conn);
        ColumnParams.AddFilter(cmd, "@Line", "PP_LineSchedule.LineID", lineId);
        cmd.Parameters.Add("@From", System.Data.SqlDbType.DateTime2).Value = from;
        cmd.Parameters.Add("@To",   System.Data.SqlDbType.DateTime2).Value = to;
        using var r = cmd.ExecuteReader();
        var list = new List<Worker>();
        while (r.Read())
            list.Add(new Worker(r.GetString(0), r["EmployeeName"] as string ?? "", r["PositionName"] as string ?? "",
                                r.GetDateTime(3), r[4] as DateTime?, r.GetString(5)));
        return list;
    }
}
