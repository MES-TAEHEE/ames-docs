using AMES.Data.Repositories;

namespace AMES.Data.Services;

/// <summary>
/// WO 팝업 「시간별 생산」 표 만들기(12-01 사용자 결정, 1단계 = 실적만). 정본 테스트 WoHourlyRulesTests.
/// 행 = WO 라우팅 단계(공정·라인, 실적은 있는데 단계에 없는 공정·라인은 뒤에), 열 = 시간·교대·일, 칸 = 그 구간 양품 합계와 불량 수량.
///  · 2단계(12-01): 계획(<see cref="SpreadSlot"/> 로 나눈 라인 슬롯 수량, WoHourCell.PlanQty)을 같은 칸에 더해 「실적/계획」, 끝난 구간이 계획보다 적으면 미달(<see cref="IsShort"/>).
///  · 단위 자동(<see cref="Unit.Auto"/>): 첫~마지막 실적이 <see cref="HourSpanMax"/> 이내면 시간, 교대가 <see cref="ShiftMax"/> 개 이내면 교대, 그보다 길면 일.
///  · 시간 단위: 첫~마지막 시각의 모든 정시를 열로 두되, 빈 시간이 <see cref="GapHours"/> 시간 이상 이어지면 접은 열(IsGap) 하나로.
///  · 교대 단위: 생산일(ProdDate, 없으면 달력 날짜) + 교대 코드마다 한 열(실적 있는 교대만).
///  · 일 단위: 생산일마다 한 열, 건너뛴 날이 있으면 접은 열 하나.
/// 칸을 누르면 화면이 열의 [From, To) 와 (교대·일이면) 생산일·교대로 실적을 다시 읽는다.
/// </summary>
public static class WoHourlyRules
{
    public enum Unit { Auto, Hour, Shift, Day }

    public static readonly TimeSpan HourSpanMax = TimeSpan.FromHours(36);
    public const int ShiftMax = 21;
    public const int GapHours = 3;

    /// <summary>열 — Key 로 칸을 찾는다. Group 은 열 머리 윗줄(날짜·교대), Label 은 아랫줄(시·교대·일).</summary>
    public sealed record Column(string Key, DateTime From, DateTime To, string Group, string Label, bool IsGap, DateTime? ProdDate = null, string? Shift = null);

    /// <summary>칸 — Plan 은 계획(APS·라인 슬롯 수량을 그 시간과 겹친 분만큼 나눈 값, 2단계 12-01).</summary>
    public sealed record Cell(decimal Good, decimal Defect, int Results, decimal Plan = 0);

    /// <summary>행 — From·To 는 실적(양품·불량)이 있는 범위(계획만 있는 시간은 넣지 않는다).</summary>
    public sealed record Row(int? StepSeq, string ProcessCode, string? LineId, IReadOnlyDictionary<string, Cell> Cells, decimal Good, decimal Defect, DateTime? From, DateTime? To, decimal Plan = 0);

    public sealed record Grid(Unit Unit, IReadOnlyList<Column> Columns, IReadOnlyList<Row> Rows, decimal MaxCell)
    {
        public bool IsEmpty => Rows.All(r => r.Cells.Count == 0);
        public bool HasActual => Rows.Any(r => r.From is not null);
        public bool HasPlan => Rows.Any(r => r.Plan > 0);
    }

    public sealed record Step(int StepSeq, string ProcessCode, string? LineId);

    public static Unit Resolve(Unit unit, IReadOnlyCollection<WorkOrderRepository.WoHourCell> cells)
    {
        if (unit != Unit.Auto) return unit;
        if (cells.Count == 0) return Unit.Hour;
        var first = cells.Min(c => c.Hour);
        var last = cells.Max(c => c.Hour);
        if (last - first <= HourSpanMax) return Unit.Hour;
        return cells.Select(ShiftKey).Distinct().Count() <= ShiftMax ? Unit.Shift : Unit.Day;
    }

    public static Grid Build(IEnumerable<WorkOrderRepository.WoHourCell> source, IEnumerable<Step> steps, Unit unit = Unit.Auto)
    {
        var cells = source.ToList();
        var u = Resolve(unit, cells);
        var columns = u switch
        {
            Unit.Shift => ShiftColumns(cells),
            Unit.Day => DayColumns(cells),
            _ => HourColumns(cells),
        };
        string KeyOf(WorkOrderRepository.WoHourCell c) => u switch
        {
            Unit.Shift => ShiftKey(c),
            Unit.Day => DayKey(c),
            _ => HourKey(c.Hour),
        };

        // 행 — 라우팅 단계 순서, 그다음 단계에 없는 공정·라인
        var rows = new List<(int? Seq, string Proc, string? Line)>();
        foreach (var s in steps.OrderBy(s => s.StepSeq))
            if (!rows.Any(x => Same(x.Proc, x.Line, s.ProcessCode, s.LineId))) rows.Add((s.StepSeq, s.ProcessCode, s.LineId));
        foreach (var c in cells.OrderBy(c => c.Hour))
        {
            if (rows.Any(x => Same(x.Proc, x.Line, c.ProcessCode, c.LineId))) continue;
            // 단계에 라인이 비어 있으면(라인 미정) 같은 공정 실적을 그 단계에 넣는다
            var open = rows.FindIndex(x => x.Line is null && string.Equals(x.Proc, c.ProcessCode, StringComparison.OrdinalIgnoreCase) && x.Seq is not null
                                           && !cells.Any(o => Same(o.ProcessCode, o.LineId, x.Proc, null)));
            if (open >= 0) rows[open] = (rows[open].Seq, rows[open].Proc, c.LineId);
            else rows.Add((null, c.ProcessCode, c.LineId));
        }

        var outRows = new List<Row>();
        decimal max = 0;
        foreach (var (seq, proc, line) in rows)
        {
            var mine = cells.Where(c => Same(c.ProcessCode, c.LineId, proc, line)).ToList();
            var map = new Dictionary<string, Cell>(StringComparer.Ordinal);
            foreach (var g in mine.GroupBy(KeyOf))
            {
                var cell = new Cell(g.Sum(c => c.GoodQty), g.Sum(c => c.DefectQty), g.Sum(c => c.ResultCount), g.Sum(c => c.PlanQty));
                map[g.Key] = cell;
                max = Math.Max(max, cell.Good);
            }
            var act = mine.Where(c => c.GoodQty > 0 || c.DefectQty > 0 || c.ResultCount > 0).ToList();
            outRows.Add(new Row(seq, proc, line, map, mine.Sum(c => c.GoodQty), mine.Sum(c => c.DefectQty),
                act.Count == 0 ? null : act.Min(c => c.Hour), act.Count == 0 ? null : act.Max(c => c.Hour).AddHours(1), mine.Sum(c => c.PlanQty)));
        }
        return new Grid(u, columns, outRows, max);
    }

    /// <summary>
    /// 계획 슬롯 하나(PP_LineSchedule — 날짜 + 자정부터 분 [StartMin, EndMin) + 계획 수량)를 정시마다 겹친 분만큼 나눈다.
    /// 길이 0 슬롯(APS 형제 품번 — StartMin = EndMin 에 수량만)은 그 시각이 속한 시간에 수량 전부. 나머지 오차는 마지막 시간에 더해 합이 계획 수량과 같다.
    /// </summary>
    public static List<(DateTime Hour, decimal Qty)> SpreadSlot(DateTime date, int startMin, int endMin, decimal qty)
    {
        var list = new List<(DateTime, decimal)>();
        if (qty <= 0) return list;
        var start = date.Date.AddMinutes(startMin);
        if (endMin <= startMin)
        {
            list.Add((Floor(start), qty));
            return list;
        }
        var end = date.Date.AddMinutes(endMin);
        var total = (decimal)(end - start).TotalMinutes;
        decimal used = 0;
        for (var h = Floor(start); h < end; h = h.AddHours(1))
        {
            var a = start > h ? start : h;
            var b = end < h.AddHours(1) ? end : h.AddHours(1);
            var part = Math.Round(qty * (decimal)(b - a).TotalMinutes / total, 3);
            list.Add((h, part));
            used += part;
        }
        if (list.Count > 0 && used != qty) list[^1] = (list[^1].Item1, list[^1].Item2 + qty - used);
        return list;
    }

    static DateTime Floor(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind);

    /// <summary>계획 미달 — 계획이 있고 구간이 이미 끝났는데(To ≤ now) 양품이 계획보다 적다. 진행 중·앞으로의 구간은 미달로 보지 않는다.</summary>
    public static bool IsShort(Cell? cell, Column col, DateTime now)
        => cell is { Plan: > 0 } c && !col.IsGap && col.To <= now && c.Good < Math.Round(c.Plan, 0, MidpointRounding.AwayFromZero);

    /// <summary>칸 강도 0~1 — 표에서 가장 많은 칸 대비. 0 이면 빈 칸.</summary>
    public static double Intensity(decimal good, decimal max) => good <= 0 || max <= 0 ? 0 : Math.Round(0.18 + 0.82 * (double)(good / max), 2);

    static bool Same(string p1, string? l1, string p2, string? l2)
        => string.Equals(p1, p2, StringComparison.OrdinalIgnoreCase) && string.Equals(l1 ?? "", l2 ?? "", StringComparison.OrdinalIgnoreCase);

    static string HourKey(DateTime h) => "H" + h.ToString("yyyyMMddHH");
    static DateTime ProdDay(WorkOrderRepository.WoHourCell c) => (c.ProdDate ?? c.Hour).Date;
    static string ShiftKey(WorkOrderRepository.WoHourCell c) => $"S{ProdDay(c):yyyyMMdd}:{(string.IsNullOrWhiteSpace(c.ShiftCode) ? "" : c.ShiftCode.Trim().ToUpperInvariant())}";
    static string DayKey(WorkOrderRepository.WoHourCell c) => $"D{ProdDay(c):yyyyMMdd}";

    static List<Column> HourColumns(List<WorkOrderRepository.WoHourCell> cells)
    {
        var cols = new List<Column>();
        if (cells.Count == 0) return cols;
        var busy = cells.Select(c => c.Hour).ToHashSet();
        var shiftOf = cells.Where(c => !string.IsNullOrWhiteSpace(c.ShiftCode)).GroupBy(c => c.Hour).ToDictionary(g => g.Key, g => g.First().ShiftCode!.Trim());
        var first = busy.Min();
        var last = busy.Max();
        var h = first;
        while (h <= last)
        {
            if (busy.Contains(h))
            {
                var shift = shiftOf.TryGetValue(h, out var sc) ? " " + sc : "";
                cols.Add(new Column(HourKey(h), h, h.AddHours(1), h.ToString("MM-dd") + shift, h.ToString("HH"), false));
                h = h.AddHours(1);
                continue;
            }
            var end = h;
            while (end <= last && !busy.Contains(end)) end = end.AddHours(1);
            var run = (int)(end - h).TotalHours;
            if (run >= GapHours)
                cols.Add(new Column("G" + h.ToString("yyyyMMddHH"), h, end, "", "┊", true));
            else
                for (var i = 0; i < run; i++)
                {
                    var e = h.AddHours(i);
                    cols.Add(new Column(HourKey(e), e, e.AddHours(1), e.ToString("MM-dd"), e.ToString("HH"), false));
                }
            h = end;
        }
        return cols;
    }

    static List<Column> ShiftColumns(List<WorkOrderRepository.WoHourCell> cells)
        => cells.GroupBy(ShiftKey)
            .Select(g =>
            {
                var c0 = g.First();
                var shift = string.IsNullOrWhiteSpace(c0.ShiftCode) ? "" : c0.ShiftCode.Trim().ToUpperInvariant();
                return new Column(g.Key, g.Min(c => c.Hour), g.Max(c => c.Hour).AddHours(1), ProdDay(c0).ToString("MM-dd"), shift.Length == 0 ? "—" : shift, false, ProdDay(c0), shift);
            })
            .OrderBy(c => c.From).ThenBy(c => c.Shift, StringComparer.Ordinal)
            .ToList();

    static List<Column> DayColumns(List<WorkOrderRepository.WoHourCell> cells)
    {
        var days = cells.GroupBy(ProdDay).OrderBy(g => g.Key).ToList();
        var cols = new List<Column>();
        DateTime? prev = null;
        foreach (var g in days)
        {
            if (prev is DateTime p && (g.Key - p).TotalDays > 1)
                cols.Add(new Column("G" + p.AddDays(1).ToString("yyyyMMdd"), p.AddDays(1), g.Key, "", "┊", true));
            cols.Add(new Column($"D{g.Key:yyyyMMdd}", g.Min(c => c.Hour), g.Max(c => c.Hour).AddHours(1), g.Key.ToString("yyyy"), g.Key.ToString("MM-dd"), false, g.Key));
            prev = g.Key;
        }
        return cols;
    }
}
