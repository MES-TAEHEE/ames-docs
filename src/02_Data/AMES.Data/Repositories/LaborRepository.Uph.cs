using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// MD-039 라인 생산성(UPH) 분석 조회(12-03) — 한 라인·기간의 시간별 실적·투입·정지·불량을 읽어 <see cref="LineUphCalc"/> 입력으로 돌려준다.
/// 실적 = PR_ProductionResult(EntryAt), 불량 = PR_DefectDetail(DetectedAt — 실적 행 또는 LOT 의 라인), 투입 = HR_Attendance(라인에 묶인 포지션),
/// 정지 = PP_LineDowntimeLog(고장 연결 행은 FAIL) + PR_MoldChange(MOLD), 고장 등록만 있고 비가동 기록이 없는 고장은 시간 없는 점 이벤트.
/// </summary>
public sealed partial class LaborRepository
{
    public sealed record UphLine(string LineID, string LineName, string? ProcessCode);

    /// <param name="StdUph">기준 UPH — 그 라인 금형 기준(MD_MoldLine.UPH) 평균, 없으면 null.</param>
    public sealed record UphData(DateTime Now, TimeSpan Cutoff, decimal? StdUph, IReadOnlyList<LineUphCalc.ShiftWin> Shifts,
                                 List<LineUphCalc.ProdHour> Prod, List<LineUphCalc.Presence> Presences,
                                 List<LineUphCalc.Stop> Stops, List<LineUphCalc.PointEvent> Points);

    /// <summary>분석 대상 라인 — 사출·IMG·도장 공정의 사용 중 라인.</summary>
    public List<UphLine> ListUphLines()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("""
            SELECT l.LineID, ISNULL(l.LineName, l.LineID), wc.ProcessCode, l.LineNameEn
            FROM   dbo.MD_Line l
            LEFT JOIN dbo.MD_WorkCenter wc ON wc.WCID = l.WCID
            WHERE  ISNULL(l.Status, 'ACTIVE') <> 'INACTIVE' AND wc.ProcessCode IN ('INJ','IMG','PNT')
            ORDER  BY CASE wc.ProcessCode WHEN 'INJ' THEN 1 WHEN 'IMG' THEN 2 ELSE 3 END, l.LineID
            """, conn);
        using var r = cmd.ExecuteReader();
        var list = new List<UphLine>();
        while (r.Read()) list.Add(new UphLine(r.GetString(0), MasterDataRepository.LocalName(r.GetString(1), Str(r, 3)), Str(r, 2)));
        return list;
    }

    /// <summary>
    /// [<paramref name="from"/>, <paramref name="to"/>) 시각 범위의 분석 입력. 열린 투입 행·끝나지 않은 정지는 DB 지금 시각으로 닫아 넘긴다.
    /// </summary>
    public UphData LoadUph(string lineId, DateTime from, DateTime to)
    {
        using var conn = _factory.OpenConnection();
        DateTime now;
        using (var nc = new SqlCommand("SELECT SYSDATETIME()", conn)) now = (DateTime)nc.ExecuteScalar()!;
        var cutoff = ProdCalendar.ReadCutoff(conn, null);

        var shifts = new List<LineUphCalc.ShiftWin>();
        using (var sc = new SqlCommand("""
            SELECT CodeValue, ISNULL(NULLIF(Attribute2, ''), Attribute1) FROM dbo.MD_CodeItem
            WHERE  GroupCode = 'WORK_SHIFT' AND ISNULL(UseFlag, 1) = 1 ORDER BY SortOrder
            """, conn))
        using (var r = sc.ExecuteReader())
            while (r.Read()) if (!r.IsDBNull(0)) shifts.Add(new LineUphCalc.ShiftWin(r.GetString(0), Str(r, 1)));

        SqlCommand Cmd(string sql, string lineCol, string tsCol)
        {
            var c = new SqlCommand(sql, conn) { CommandTimeout = 120 };
            ColumnParams.AddFilter(c, "@Line", lineCol, lineId);
            ColumnParams.AddFilter(c, "@From", tsCol, from);
            ColumnParams.AddFilter(c, "@To", tsCol, to);
            return c;
        }

        // 실적·불량 — 시간 칸
        var prod = new Dictionary<DateTime, (int Good, int Defect)>();
        using (var c = Cmd("""
            SELECT DATEADD(hour, DATEDIFF(hour, 0, EntryAt), 0), SUM(ISNULL(GoodQty, 0))
            FROM   dbo.PR_ProductionResult
            WHERE  LineID = @Line AND EntryAt >= @From AND EntryAt < @To
            GROUP  BY DATEADD(hour, DATEDIFF(hour, 0, EntryAt), 0)
            """, "PR_ProductionResult.LineID", "PR_ProductionResult.EntryAt"))
        using (var r = c.ExecuteReader())
            while (r.Read()) { var h = r.GetDateTime(0); var v = prod.GetValueOrDefault(h); prod[h] = (v.Good + Convert.ToInt32(r.GetValue(1)), v.Defect); }

        const string defectFrom = """
            FROM   dbo.PR_DefectDetail d
            LEFT JOIN dbo.PR_ProductionResult pr ON pr.ResultID = d.ResultID
            LEFT JOIN dbo.tbl_Lot l ON l.LotID = d.LotID
            WHERE  COALESCE(pr.LineID, l.LineID) = @Line AND d.DetectedAt >= @From AND d.DetectedAt < @To
              AND  d.ReversalResultID IS NULL
            """;
        using (var c = Cmd($"""
            SELECT DATEADD(hour, DATEDIFF(hour, 0, d.DetectedAt), 0), SUM(ISNULL(d.Qty, 0))
            {defectFrom}
            GROUP  BY DATEADD(hour, DATEDIFF(hour, 0, d.DetectedAt), 0)
            """, "PR_ProductionResult.LineID", "PR_DefectDetail.DetectedAt"))
        using (var r = c.ExecuteReader())
            while (r.Read()) { var h = r.GetDateTime(0); var v = prod.GetValueOrDefault(h); prod[h] = (v.Good, v.Defect + Convert.ToInt32(r.GetValue(1))); }

        var points = new List<LineUphCalc.PointEvent>();
        using (var c = Cmd($"""
            SELECT CAST(d.DetectedAt AS date), MIN(d.DetectedAt), d.DefectCode, MAX(dc.DefectName), SUM(ISNULL(d.Qty, 0))
            {defectFrom.Replace("WHERE", "LEFT JOIN dbo.MD_DefectCode dc ON dc.DefectCode = d.DefectCode\n            WHERE")}
            GROUP  BY CAST(d.DetectedAt AS date), d.DefectCode
            """, "PR_ProductionResult.LineID", "PR_DefectDetail.DetectedAt"))
        using (var r = c.ExecuteReader())
            while (r.Read())
                points.Add(new LineUphCalc.PointEvent(LineUphCalc.KindDefect, r.GetDateTime(1), Convert.ToInt32(r.GetValue(4)),
                    Str(r, 3) is { } nm ? $"{Str(r, 2)} {nm}" : Str(r, 2)));

        // 투입 — 라인에 묶인 포지션
        var pres = new List<LineUphCalc.Presence>();
        using (var c = Cmd("""
            SELECT a.WorkerID, ISNULL(w.EmployeeName, w.EmployeeNo), a.PositionID, p.PositionName, p.StationCode,
                   a.WorkDate, a.ShiftCode, a.InTS, a.OutTS
            FROM   dbo.HR_Attendance a
            JOIN   dbo.MD_LaborPosition p ON p.PositionID = a.PositionID
            LEFT JOIN dbo.MD_Worker w ON w.WorkerID = a.WorkerID
            WHERE  p.LineID = @Line AND a.InTS < @To AND (a.OutTS IS NULL OR a.OutTS > @From)
            """, "MD_LaborPosition.LineID", "HR_Attendance.InTS"))
        using (var r = c.ExecuteReader())
            while (r.Read())
            {
                var open = r.IsDBNull(8);
                var outTs = open ? (now < to ? now : to) : r.GetDateTime(8);
                pres.Add(new LineUphCalc.Presence(r.GetInt32(0), Str(r, 1) ?? "#" + r.GetInt32(0), r.GetString(2), r.GetString(3), Str(r, 4),
                    DateOnly.FromDateTime(r.GetDateTime(5)), r.GetString(6), r.GetDateTime(7), outTs, open));
            }

        // 정지 — 비가동(고장 연결이면 FAIL)·몰드 교체, 비가동 없는 고장은 점 이벤트
        var stops = new List<LineUphCalc.Stop>();
        using (var c = Cmd("""
            SELECT d.StartTS, ISNULL(d.EndTS, CASE WHEN d.DurationMin IS NOT NULL THEN DATEADD(minute, d.DurationMin, d.StartTS) END),
                   d.ReasonCode, d.Comment, d.FailureID, f.FailureNumber, f.Symptom
            FROM   dbo.PP_LineDowntimeLog d
            LEFT JOIN dbo.MNT_FailureRegister f ON f.FailureID = d.FailureID
            WHERE  d.LineID = @Line AND d.StartTS < @To AND (d.EndTS IS NULL OR d.EndTS > @From)
            """, "PP_LineDowntimeLog.LineID", "PP_LineDowntimeLog.StartTS"))
        using (var r = c.ExecuteReader())
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                var end = r.IsDBNull(1) ? now : r.GetDateTime(1);
                var fail = !r.IsDBNull(4);
                var text = fail ? Join(Str(r, 5), Str(r, 6) ?? Str(r, 3)) : Join(Str(r, 2), Str(r, 3));
                stops.Add(new LineUphCalc.Stop(fail ? LineUphCalc.KindFail : LineUphCalc.KindDown, r.GetDateTime(0), end, text));
            }

        using (var c = Cmd("""
            SELECT m.StartedAt, ISNULL(m.CompletedAt, DATEADD(minute, ISNULL(m.DowntimeMin, 0), m.StartedAt)), m.OldMoldID, m.NewMoldID, m.Reason
            FROM   dbo.PR_MoldChange m
            WHERE  (m.LineID = @Line OR m.EquipID IN (SELECT EquipID FROM dbo.MD_Equipment WHERE LineID = @Line))
              AND  m.StartedAt < @To AND ISNULL(m.CompletedAt, m.StartedAt) >= @From
            """, "PR_MoldChange.LineID", "PR_MoldChange.StartedAt"))
        using (var r = c.ExecuteReader())
            while (r.Read())
                if (!r.IsDBNull(0))
                    stops.Add(new LineUphCalc.Stop(LineUphCalc.KindMold, r.GetDateTime(0), r.GetDateTime(1),
                        Join($"{Str(r, 2) ?? "-"} → {Str(r, 3) ?? "-"}", Str(r, 4))));

        using (var c = Cmd("""
            SELECT f.ReportedAt, f.FailureNumber, f.Symptom, f.Severity
            FROM   dbo.MNT_FailureRegister f
            JOIN   dbo.MD_Equipment e ON e.EquipID = f.EquipID
            WHERE  e.LineID = @Line AND f.ReportedAt >= @From AND f.ReportedAt < @To
              AND  NOT EXISTS (SELECT 1 FROM dbo.PP_LineDowntimeLog d WHERE d.FailureID = f.FailureID)
            """, "MD_Equipment.LineID", "MNT_FailureRegister.ReportedAt"))
        using (var r = c.ExecuteReader())
            while (r.Read())
                if (!r.IsDBNull(0))
                    points.Add(new LineUphCalc.PointEvent(LineUphCalc.KindFail, r.GetDateTime(0), null, Join(Str(r, 1), Str(r, 2))));

        decimal? std;
        using (var c = new SqlCommand("SELECT AVG(UPH) FROM dbo.MD_MoldLine WHERE LineCode = @Line AND UPH > 0", conn))
        {
            ColumnParams.AddFilter(c, "@Line", "MD_MoldLine.LineCode", lineId);
            std = c.ExecuteScalar() is decimal d ? Math.Round(d, 1) : null;
        }

        return new UphData(now, cutoff, std, shifts,
            prod.Select(kv => new LineUphCalc.ProdHour(kv.Key, kv.Value.Good, kv.Value.Defect)).OrderBy(p => p.Hour).ToList(),
            pres, stops, points);
    }

    static string? Join(string? a, string? b)
        => string.IsNullOrWhiteSpace(a) ? b : string.IsNullOrWhiteSpace(b) ? a : $"{a} · {b}";
}
