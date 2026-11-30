namespace AMES.Data.Services;

/// <summary>
/// PP-005 MRP 기간별 현황(일·주·월) 계산 규칙(순수 함수). DB 는 <c>PpRepository.GetMrpTimeline</c> 가 읽는다.
/// <para>
/// 예상 재고는 <b>오늘</b> 에서 출발한다 — 현재 재고(오늘 입고분 포함)에 오늘 이후 칸마다 (입고 예정 − 소요)를 누적한다.
/// 납기가 오늘 전이거나 없는 소요·입고 예정(지연분)은 오늘이 든 칸에 넣는다(아직 처리되지 않았으니 지금 필요/지금 들어와야 함).
/// 오늘보다 앞선 칸은 입고 실적만 보이고 소요·입고 예정·예상 재고는 비운다(null).
/// 기간이 오늘 뒤에서 시작하면 오늘 ~ 시작 전의 소요·입고 예정은 첫 칸의 기초에 넣는다. 마지막 칸 뒤의 양은 <see cref="ItemRow.AfterRequired"/>·<see cref="ItemRow.AfterIncoming"/>.
/// </para>
/// 주는 월요일 시작, 월은 1일 시작. 입고 실적은 달력 날짜(전기일 07시 기준이 아님).
/// </summary>
public static class MrpTimeline
{
    public enum Grain { Day, Week, Month }

    /// <summary>한 칸 — <see cref="End"/> 는 다음 칸 시작(배타).</summary>
    public sealed record Bucket(DateTime Start, DateTime End);

    /// <summary>날짜가 있는 수량 한 건. 날짜 없음은 오늘로 본다.</summary>
    public sealed record Event(DateTime? Date, decimal Qty);

    public sealed record ItemInput(string ItemNo, decimal Stock,
        IReadOnlyList<Event> Required, IReadOnlyList<Event> Incoming, IReadOnlyList<Event> Received);

    /// <summary>칸 값. 오늘보다 앞선 칸은 Required·Incoming·Projected 가 null.</summary>
    public sealed record Cell(decimal? Required, decimal? Incoming, decimal Received, decimal? Projected);

    public sealed record ItemRow(string ItemNo, decimal Stock, decimal OverdueRequired, decimal OverdueIncoming,
        IReadOnlyList<Cell> Cells, decimal AfterRequired, decimal AfterIncoming, DateTime? FirstShortStart)
    {
        public bool IsShort => FirstShortStart is not null;
        public decimal TotalReceived => Cells.Sum(c => c.Received);
    }

    /// <summary>최대 칸 수 — 일 단위로 1년 남짓(행 펼치기 화면은 일 칸을 월·주로 묶어 보인다).</summary>
    public const int MaxBuckets = 400;

    // ── 행 펼치기(합계 ▸ 월 ▸ 주 ▸ 일, 11-27) ─────────────────────────────────────────────

    public enum Level { Total, Month, Week, Day }

    /// <summary>
    /// 펼침 트리의 한 행. 오늘보다 앞선 기간만 든 행은 Opening·Required·Incoming·Closing·Lowest 가 null(입고 실적만).
    /// Opening = 기간 시작 재고(오늘이 든 기간은 현재 재고 — 지난 날의 재고는 알 수 없어서),
    /// Closing = 기간 끝 예상 재고, Lowest = 기간 중 가장 낮은 예상 재고, <see cref="Shortage"/> = 그때 모자라는 양.
    /// </summary>
    public sealed record PeriodNode(Level Level, DateTime Start, DateTime End, decimal? Opening, decimal? Required,
        decimal? Incoming, decimal Received, decimal? Closing, decimal? Lowest, IReadOnlyList<PeriodNode> Children)
    {
        public decimal? Shortage => Lowest is { } m ? Math.Max(0m, -m) : null;
        public bool IsShort => Shortage > 0;
        public bool HasPlan => Closing is not null;
    }

    /// <summary>
    /// 일 칸 결과(<paramref name="row"/>, <paramref name="days"/> 는 <see cref="Grain.Day"/> 칸)를 합계 ▸ 월 ▸ 주 ▸ 일 트리로 묶는다.
    /// 주는 월요일 시작이고 월 경계에서 잘린다(한 주가 두 달에 걸치면 두 달에 나눠 든다).
    /// </summary>
    public static PeriodNode Roll(ItemRow row, IReadOnlyList<Bucket> days)
    {
        if (days.Count != row.Cells.Count) throw new ArgumentException("Cells and day buckets differ in length.");
        if (days.Count == 0) throw new ArgumentException("At least one day bucket is required.");

        var firstActive = -1;
        for (int i = 0; i < row.Cells.Count; i++) if (row.Cells[i].Projected is not null) { firstActive = i; break; }

        var dayNodes = new List<PeriodNode>(days.Count);
        for (int i = 0; i < days.Count; i++)
        {
            var c = row.Cells[i];
            decimal? open = c.Projected is { } p
                ? (i == firstActive ? p - (c.Incoming ?? 0m) + (c.Required ?? 0m) : row.Cells[i - 1].Projected)
                : null;
            dayNodes.Add(new PeriodNode(Level.Day, days[i].Start, days[i].End, open, c.Required, c.Incoming, c.Received,
                c.Projected, c.Projected, Array.Empty<PeriodNode>()));
        }

        var months = dayNodes
            .GroupBy(d => Floor(d.Start, Grain.Month))
            .Select(m => Agg(Level.Month, m
                .GroupBy(d => Floor(d.Start, Grain.Week))
                .Select(w => Agg(Level.Week, w.ToList()))
                .ToList()))
            .ToList();
        return Agg(Level.Total, months);
    }

    static PeriodNode Agg(Level level, IReadOnlyList<PeriodNode> ch)
    {
        static decimal? SumOrNull(IEnumerable<decimal?> v)
        {
            decimal s = 0; var any = false;
            foreach (var x in v) if (x is { } d) { s += d; any = true; }
            return any ? s : null;
        }
        var lows = ch.Select(c => c.Lowest).Where(x => x is not null).ToList();
        return new PeriodNode(level, ch[0].Start, ch[^1].End,
            ch.Select(c => c.Opening).FirstOrDefault(x => x is not null),
            SumOrNull(ch.Select(c => c.Required)),
            SumOrNull(ch.Select(c => c.Incoming)),
            ch.Sum(c => c.Received),
            ch.Select(c => c.Closing).LastOrDefault(x => x is not null),
            lows.Count == 0 ? null : lows.Min(),
            ch);
    }

    public static DateTime Floor(DateTime d, Grain g) => g switch
    {
        Grain.Week  => d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)),
        Grain.Month => new DateTime(d.Year, d.Month, 1),
        _           => d.Date,
    };

    static DateTime Next(DateTime start, Grain g) => g switch
    {
        Grain.Week  => start.AddDays(7),
        Grain.Month => start.AddMonths(1),
        _           => start.AddDays(1),
    };

    /// <summary><paramref name="from"/> 이 든 칸부터 <paramref name="count"/> 칸(1 ~ <see cref="MaxBuckets"/>).</summary>
    public static List<Bucket> Buckets(DateTime from, Grain g, int count)
    {
        count = Math.Clamp(count, 1, MaxBuckets);
        var list = new List<Bucket>(count);
        var s = Floor(from, g);
        for (int i = 0; i < count; i++) { var e = Next(s, g); list.Add(new Bucket(s, e)); s = e; }
        return list;
    }

    public static ItemRow Build(ItemInput item, IReadOnlyList<Bucket> buckets, DateTime today)
    {
        today = today.Date;
        DateTime Eff(DateTime? d) => d is { } x && x.Date >= today ? x.Date : today;

        var overdueReq = item.Required.Where(e => e.Date is { } d && d.Date < today).Sum(e => e.Qty);
        var overdueInc = item.Incoming.Where(e => e.Date is { } d && d.Date < today).Sum(e => e.Qty);

        var firstActive = -1;
        for (int i = 0; i < buckets.Count; i++) if (buckets[i].End > today) { firstActive = i; break; }

        var cells = new List<Cell>(buckets.Count);
        decimal afterReq, afterInc;
        DateTime? firstShort = null;

        if (firstActive < 0)
        {
            // 기간 전체가 과거 — 입고 실적만
            foreach (var b in buckets) cells.Add(new Cell(null, null, Sum(item.Received, b), null));
            afterReq = item.Required.Sum(e => e.Qty);
            afterInc = item.Incoming.Sum(e => e.Qty);
        }
        else
        {
            var startActive = buckets[firstActive].Start;
            var running = item.Stock
                - item.Required.Where(e => Eff(e.Date) < startActive).Sum(e => e.Qty)
                + item.Incoming.Where(e => Eff(e.Date) < startActive).Sum(e => e.Qty);

            for (int i = 0; i < buckets.Count; i++)
            {
                var b = buckets[i];
                var rcv = Sum(item.Received, b);
                if (i < firstActive) { cells.Add(new Cell(null, null, rcv, null)); continue; }
                var req = item.Required.Where(e => In(Eff(e.Date), b)).Sum(e => e.Qty);
                var inc = item.Incoming.Where(e => In(Eff(e.Date), b)).Sum(e => e.Qty);
                running += inc - req;
                if (running < 0 && firstShort is null) firstShort = b.Start;
                cells.Add(new Cell(req, inc, rcv, running));
            }
            var end = buckets[^1].End;
            afterReq = item.Required.Where(e => Eff(e.Date) >= end).Sum(e => e.Qty);
            afterInc = item.Incoming.Where(e => Eff(e.Date) >= end).Sum(e => e.Qty);
        }

        return new ItemRow(item.ItemNo, item.Stock, overdueReq, overdueInc, cells, afterReq, afterInc, firstShort);
    }

    static bool In(DateTime d, Bucket b) => d >= b.Start && d < b.End;

    static decimal Sum(IReadOnlyList<Event> events, Bucket b)
        => events.Where(e => e.Date is { } d && In(d.Date, b)).Sum(e => e.Qty);
}
