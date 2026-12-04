using AMES.Data.Connection;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>PP-LSB 일정 칸의 생산 진행·완료와 마친 생산 내용(12-04). 읽기 전용.</summary>
public sealed partial class LineScheduleRepository
{
    /// <summary>저장된 일정 칸 하나의 진행. 화면의 칸과는 (WoId, StartMin, EndMin) 으로 맞춘다.</summary>
    public sealed record SlotProgress(int WoId, int StartMin, int EndMin, decimal PlannedQty, decimal DoneQty, SlotProgressRules.State State);

    /// <param name="CompletedQty">이 라인의 양품 수량. <paramref name="ScrapQty"/> 는 WO 전체 폐기 수량.</param>
    public sealed record WoProgress(int WoId, string? WoStatus, string? StepStatus, decimal OrderQty, decimal CompletedQty,
        decimal ScrapQty, bool Finished, DateTime? ActualStart, DateTime? ActualEnd);

    /// <summary>이 라인에서 생산일·공정별로 마친 수량.</summary>
    public sealed record DayResult(int WoId, DateTime ProdDate, string ProcessCode, decimal GoodQty, DateTime FirstAt, DateTime LastAt);

    public sealed record BoardProgress(IReadOnlyList<SlotProgress> Slots, IReadOnlyDictionary<int, WoProgress> Wos, IReadOnlyList<DayResult> Results)
    {
        public static readonly BoardProgress Empty = new([], new Dictionary<int, WoProgress>(), []);
        public SlotProgress? Slot(int woId, int startMin, int endMin)
            => Slots.FirstOrDefault(s => s.WoId == woId && s.StartMin == startMin && s.EndMin == endMin);
    }

    public BoardProgress GetBoardProgress(string lineId, DateTime date)
    {
        using var conn = _f.OpenConnection();
        return ReadBoardProgress(conn, null, lineId, date, d => GetDayCapacity(lineId, d).DayStart);
    }

    internal static BoardProgress ReadBoardProgress(SqlConnection conn, SqlTransaction? tx, string lineId, DateTime date, Func<DateTime, int> dayStartOf)
    {
        // 그 날 보드에 있는 WO 의 이 라인 전체 일정(다른 날 포함)·진행·실적을 한 번에 읽는다
        const string sql = """
            SELECT DISTINCT WoID INTO #BoardWo FROM dbo.PP_LineSchedule
            WHERE  LineID = @Line AND ScheduleDate = @Date AND WoID IS NOT NULL AND ISNULL(EntryType,'WO') = 'WO';

            SELECT s.WoID, s.ScheduleDate, s.StartMin, s.EndMin, ISNULL(s.PlannedQty,0) AS PlannedQty, s.ScheduleID
            FROM   dbo.PP_LineSchedule s JOIN #BoardWo b ON b.WoID = s.WoID
            WHERE  s.LineID = @Line AND ISNULL(s.EntryType,'WO') = 'WO' AND ISNULL(s.Status,'') <> 'CANCELLED' AND s.EndMin > s.StartMin;

            SELECT w.WoID, w.Status, ISNULL(w.OrderQty,0) AS OrderQty, ISNULL(w.ScrapQty,0) AS ScrapQty,
                   r.Status AS StepStatus, r.CompletedQty, r.ActualStart, r.ActualEnd
            FROM   dbo.PP_WorkOrder w
            JOIN   #BoardWo b ON b.WoID = w.WoID
            LEFT JOIN dbo.PP_WorkOrderRouting r ON r.WoID = w.WoID AND r.LineID = @Line
            ORDER  BY w.WoID, r.StepSeq;

            SELECT p.WoID, ISNULL(p.ProdDate, CAST(p.EntryAt AS date)) AS ProdDate, ISNULL(p.ProcessCode,'') AS ProcessCode,
                   SUM(ISNULL(p.GoodQty,0)) AS GoodQty, MIN(p.EntryAt) AS FirstAt, MAX(p.EntryAt) AS LastAt
            FROM   dbo.PR_ProductionResult p JOIN #BoardWo b ON b.WoID = p.WoID
            WHERE  p.LineID = @Line AND p.EntryAt IS NOT NULL
            GROUP  BY p.WoID, ISNULL(p.ProdDate, CAST(p.EntryAt AS date)), ISNULL(p.ProcessCode,'')
            ORDER  BY p.WoID, ProdDate, ProcessCode;

            DROP TABLE #BoardWo;
            """;
        var rows = new List<(int Wo, DateTime Date, int Start, int End, decimal Qty, int Id)>();
        var steps = new List<(int Wo, string? WoStatus, decimal Order, decimal Scrap, string? Step, decimal? Done, DateTime? From, DateTime? To)>();
        var results = new List<DayResult>();
        using (var cmd = new SqlCommand(sql, conn, tx))
        {
            ColumnParams.AddFilter(cmd, "@Line", "PP_LineSchedule.LineID", lineId);
            ColumnParams.AddFilter(cmd, "@Date", "PP_LineSchedule.ScheduleDate", date.Date);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetInt32(0), r.GetDateTime(1), Convert.ToInt32(r[2]), Convert.ToInt32(r[3]), r.GetDecimal(4), r.GetInt32(5)));
            r.NextResult();
            while (r.Read())
                steps.Add((r.GetInt32(0), r[1] as string, r.GetDecimal(2), r.GetDecimal(3), r[4] as string,
                           r[5] as decimal?, r[6] as DateTime?, r[7] as DateTime?));
            r.NextResult();
            while (r.Read())
                results.Add(new DayResult(r.GetInt32(0), r.GetDateTime(1), r.GetString(2), Convert.ToDecimal(r[3]), r.GetDateTime(4), r.GetDateTime(5)));
        }

        // 같은 라인에 같은 WO 단계가 둘 이상이면 모두 끝나야 끝난 것이고, 수량은 가장 적은 단계를 따른다
        var wos = steps.GroupBy(s => s.Wo).ToDictionary(g => g.Key, g =>
        {
            var first = g.First();
            var onLine = g.Where(s => s.Done.HasValue).ToList();
            bool cancelled = string.Equals(first.WoStatus, "Cancelled", StringComparison.OrdinalIgnoreCase);
            bool finished = !cancelled && (WoStatusRules.IsFinished(first.WoStatus)
                            || (onLine.Count > 0 && onLine.All(s => WoStatusRules.IsFinished(s.Step))));
            var open = onLine.FirstOrDefault(s => !WoStatusRules.IsFinished(s.Step));
            return new WoProgress(g.Key, first.WoStatus, open.Step ?? onLine.LastOrDefault().Step, first.Order,
                onLine.Count == 0 ? 0m : onLine.Min(s => s.Done!.Value), first.Scrap, finished,
                onLine.Min(s => s.From), finished ? onLine.Max(s => s.To) : null);
        });

        // 하루 시작 전 시각의 칸은 달력으로는 다음 날 새벽이다 — 시간 순서대로 채운다
        var starts = new Dictionary<DateTime, int>();
        int DayStart(DateTime d) => starts.TryGetValue(d, out var v) ? v : starts[d] = dayStartOf(d);
        var slots = new List<SlotProgress>();
        foreach (var g in rows.GroupBy(x => x.Wo))
        {
            if (!wos.TryGetValue(g.Key, out var wo)) continue;
            var ordered = g.OrderBy(x => x.Date).ThenBy(x => x.Start < DayStart(x.Date) ? x.Start + 1440 : x.Start).ThenBy(x => x.Id).ToList();
            var alloc = SlotProgressRules.Allocate(ordered.Select(x => x.Qty).ToList(), wo.CompletedQty, wo.Finished);
            for (var i = 0; i < ordered.Count; i++)
                if (ordered[i].Date.Date == date.Date)
                    slots.Add(new SlotProgress(g.Key, ordered[i].Start, ordered[i].End, ordered[i].Qty, alloc[i].DoneQty, alloc[i].State));
        }
        return new BoardProgress(slots, wos, results);
    }
}
