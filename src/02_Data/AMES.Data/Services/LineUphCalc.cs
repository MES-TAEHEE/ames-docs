namespace AMES.Data.Services;

/// <summary>
/// MD-039 라인 생산성(UPH) 분석(12-03) — DB 없이 도는 순수 규칙. 정본 테스트 <c>AMES.Data.Tests/LineUphCalcTests</c>.
/// <list type="bullet">
/// <item>바탕은 1시간 칸: 양품·불량(POP 실적 시각), 근무 분 = 그 라인 포지션에 한 명이라도 투입된 분(HR_Attendance 구간의 합집합),
///       사람·분 = 투입 구간 길이의 합, 정지 분 = 고장·비가동·몰드 교체 구간의 합집합 중 근무 분과 겹친 부분.
///       투입 기록이 없는데 실적이 있는 시간은 근무 60분·인원 미상으로 본다(투입 체크 도입 전 실적).</item>
/// <item>UPH(근무) = 양품 ÷ 근무 시간, UPH(가동) = 양품 ÷ (근무 − 정지) 시간 — 12-03 사용자 결정 「둘 다 표시」. 1인당 = UPH(근무) ÷ 평균 인원.</item>
/// <item>시간 칸의 근무일·교대 = 그 시간에 가장 오래 투입된 사람의 근무일·교대, 투입이 없으면 교대 창(실제 시각 우선)으로 판정.</item>
/// <item>안정화(12-03 사용자 결정 「자동 판정」): 일 단위. 인원 구성이 바뀐 날(입·퇴)을 변경점으로, 변경점부터 UPH(가동)이
///       기준(기간 일별 UPH(가동)의 80 백분위)의 <c>pct</c>% 이상인 날이 <c>days</c>일 연속 나오면 그 첫날부터 안정. 다음 변경점 전까지 못 채우면 「안정화 중」.</item>
/// <item>가장 빠른·느린 칸 = 고른 단위 칸 중 근무가 충분한 칸(시간 30분, 그 외 60분 이상)의 UPH(가동) 최대·최소.</item>
/// </list>
/// </summary>
public static class LineUphCalc
{
    public enum Grain { Hour, Shift, Day, Week, Month, Year }

    public const string KindIn = "IN", KindOut = "OUT", KindFail = "FAIL", KindDown = "DOWN", KindMold = "MOLD", KindDefect = "DEFECT";

    /// <summary>한 시간 칸 실적 — <paramref name="Hour"/> 는 정시(분·초 0).</summary>
    public sealed record ProdHour(DateTime Hour, int Good, int Defect);

    /// <summary>투입 한 행(HR_Attendance) — 열린 행은 호출측이 지금 시각으로 닫아 넘긴다.</summary>
    public sealed record Presence(int WorkerId, string WorkerName, string PositionId, string PositionName, string? StationCode,
                                  DateOnly WorkDate, string ShiftCode, DateTime In, DateTime Out, bool Open);

    /// <summary>정지 구간 — 고장(FAIL)·비가동(DOWN)·몰드 교체(MOLD).</summary>
    public sealed record Stop(string Kind, DateTime Start, DateTime End, string? Text);

    /// <summary>점 이벤트(불량 등) — 그대로 이벤트 목록에 들어간다.</summary>
    public sealed record PointEvent(string Kind, DateTime At, int? Qty, string? Text);

    /// <summary>교대 판정 — <paramref name="Window"/> 실제 시각(없으면 판정 창) "0730-1630".</summary>
    public sealed record ShiftWin(string Code, string? Window);

    public sealed record Options(double StablePct = 90, int StableDays = 3, string? ShiftFilter = null);

    public sealed record Bucket(string Key, DateTime Start, DateTime End, DateOnly? WorkDate, string? Shift,
                                int Good, int Defect, int WorkedMin, int StopMin, int PersonMin, int KnownMin,
                                IReadOnlyList<string> Workers, int StableDays, int Days)
    {
        public int OperatingMin => Math.Max(0, WorkedMin - StopMin);
        public double? UphWork => WorkedMin > 0 ? Good * 60.0 / WorkedMin : null;
        public double? UphRun => OperatingMin > 0 ? Good * 60.0 / OperatingMin : null;
        public bool HeadsKnown => KnownMin > 0;
        /// <summary>평균 인원 — 투입 기록이 있는 분만으로 나눈다.</summary>
        public double? AvgHeads => KnownMin > 0 ? PersonMin / (double)KnownMin : null;
        /// <summary>1인당 UPH = UPH(근무) ÷ 평균 인원.</summary>
        public double? UphPerHead => UphWork is { } u && AvgHeads is { } h && h > 0 ? u / h : null;
        public double? DefectRate => Good + Defect > 0 ? Defect * 100.0 / (Good + Defect) : null;
    }

    public sealed record Event(DateTime At, string Kind, int? Minutes, int? Qty, string Text);

    public sealed record Change(DateOnly Date, int HeadsBefore, int HeadsAfter, IReadOnlyList<string> In, IReadOnlyList<string> Out,
                                DateOnly? StableFrom, int? WorkDaysToStable, double? UphBefore, double? UphRamp, double? UphAfter);

    public sealed record RosterRow(string PositionId, string PositionName, string? StationCode, string WorkerName, DateTime In, DateTime? Out);

    public sealed record Summary(Bucket Total, Bucket? Stable, Bucket? Fastest, Bucket? Slowest, double? Reference,
                                 int MoldCount, int? MoldFirstMin, int? MoldLastMin, double? MoldAvgMin);

    public sealed record Result(IReadOnlyList<Bucket> Buckets, IReadOnlyList<Bucket> Days, Summary Summary,
                                IReadOnlyList<Change> Changes, IReadOnlyList<Event> Events, ISet<DateOnly> StableDays);

    // ── 시간 칸 ─────────────────────────────────────────────────────────────
    sealed class Cell
    {
        public DateTime Hour;
        public int Good, Defect;
        public readonly bool[] Present = new bool[60], Stopped = new bool[60];
        public int PersonMin;
        public readonly HashSet<int> Workers = new();
        public readonly Dictionary<(DateOnly, string), int> ShiftVotes = new();
        public DateOnly WorkDate;
        public string? Shift;
        public int WorkedMin, StopMin;
        public bool HeadsKnown;
    }

    public static DateTime HourOf(DateTime t) => new(t.Year, t.Month, t.Day, t.Hour, 0, 0, t.Kind);

    /// <summary>시각 → (근무일, 교대). 교대 창에 안 걸리면 전기일 경계 기준 근무일·교대 없음.</summary>
    public static (DateOnly WorkDate, string? Shift) ShiftOf(DateTime t, IReadOnlyList<ShiftWin> wins, TimeSpan cutoff)
    {
        var d = DateOnly.FromDateTime(t);
        foreach (var wd in new[] { d.AddDays(-1), d })
            foreach (var w in wins)
                if (LaborFloorCalc.ShiftSpan(wd, w.Window, cutoff) is { } sp && t >= sp.Start && t < sp.End)
                    return (wd, w.Code);
        return (t.TimeOfDay < cutoff ? d.AddDays(-1) : d, null);
    }

    static Cell CellAt(Dictionary<DateTime, Cell> cells, DateTime hour)
    {
        if (!cells.TryGetValue(hour, out var c)) cells[hour] = c = new Cell { Hour = hour };
        return c;
    }

    /// <summary>구간을 시간 칸별 분 단위로 쪼개 <paramref name="mark"/>(칸, 시작 분, 끝 분) 호출.</summary>
    static void Walk(DateTime a, DateTime b, DateTime from, DateTime to, Action<DateTime, int, int> mark)
    {
        if (a < from) a = from;
        if (b > to) b = to;
        if (b <= a) return;
        for (var h = HourOf(a); h < b; h = h.AddHours(1))
        {
            var s = a > h ? (int)(a - h).TotalMinutes : 0;
            var e = b < h.AddHours(1) ? (int)Math.Ceiling((b - h).TotalMinutes) : 60;
            if (e > s) mark(h, s, Math.Min(60, e));
        }
    }

    // ── 분석 ────────────────────────────────────────────────────────────────
    public static Result Analyze(DateTime from, DateTime to, Grain grain,
                                 IEnumerable<ProdHour> prod, IEnumerable<Presence> presences, IEnumerable<Stop> stops,
                                 IEnumerable<PointEvent> points, IReadOnlyList<ShiftWin> wins, TimeSpan cutoff, Options? opt = null)
    {
        opt ??= new Options();
        var pres = presences.Where(p => p.Out > p.In).ToList();
        var stopList = stops.Where(s => s.End > s.Start).ToList();
        var cells = new Dictionary<DateTime, Cell>();

        foreach (var p in prod)
        {
            if (p.Hour < from || p.Hour >= to) continue;
            var c = CellAt(cells, HourOf(p.Hour));
            c.Good += p.Good; c.Defect += p.Defect;
        }
        foreach (var p in pres)
            Walk(p.In, p.Out, from, to, (h, s, e) =>
            {
                var c = CellAt(cells, h);
                for (var m = s; m < e; m++) c.Present[m] = true;
                c.PersonMin += e - s;
                c.Workers.Add(p.WorkerId);
                var k = (p.WorkDate, p.ShiftCode);
                c.ShiftVotes[k] = c.ShiftVotes.GetValueOrDefault(k) + (e - s);
            });
        foreach (var s0 in stopList)
            Walk(s0.Start, s0.End, from, to, (h, s, e) =>
            {
                if (!cells.TryGetValue(h, out var c)) return;   // 아무도 없고 실적도 없는 시간의 정지는 셀 필요 없음
                for (var m = s; m < e; m++) c.Stopped[m] = true;
            });

        foreach (var c in cells.Values)
        {
            var worked = 0; var stopped = 0;
            for (var m = 0; m < 60; m++) { if (c.Present[m]) { worked++; if (c.Stopped[m]) stopped++; } }
            c.HeadsKnown = worked > 0;
            if (worked == 0 && c.Good + c.Defect > 0)
            {   // 투입 기록 없는 실적 — 한 시간 근무로, 정지는 그 시간 전체 기준
                worked = 60; stopped = c.Stopped.Count(x => x);
            }
            c.WorkedMin = worked; c.StopMin = stopped;
            if (c.ShiftVotes.Count > 0)
            {
                var top = c.ShiftVotes.OrderByDescending(kv => kv.Value).First().Key;
                (c.WorkDate, c.Shift) = (top.Item1, top.Item2);
            }
            else
            {
                var (wd, sh) = ShiftOf(c.Hour.AddMinutes(30), wins, cutoff);
                if (sh is null) (wd, sh) = ShiftOf(c.Hour, wins, cutoff);
                (c.WorkDate, c.Shift) = (wd, sh);
            }
        }

        var all = cells.Values.Where(c => c.WorkedMin > 0 || c.Good + c.Defect > 0)
                              .Where(c => opt.ShiftFilter is null || string.Equals(c.Shift, opt.ShiftFilter, StringComparison.OrdinalIgnoreCase))
                              .OrderBy(c => c.Hour).ToList();
        var names = pres.GroupBy(p => p.WorkerId).ToDictionary(g => g.Key, g => g.First().WorkerName);

        // 일 단위 + 안정화
        var days = Group(all, Grain.Day, names, new HashSet<DateOnly>());
        var workDays = days.Where(d => d.WorkedMin >= 60).ToList();
        var reference = Percentile(workDays.Select(d => d.UphRun).OfType<double>().ToList(), 0.8);
        var crewByDay = all.GroupBy(c => c.WorkDate).ToDictionary(g => g.Key, g => g.SelectMany(c => c.Workers).ToHashSet());
        var changes = new List<Change>();
        var stable = new HashSet<DateOnly>();
        var order = workDays.Select(d => d.WorkDate!.Value).ToList();
        var segStarts = new List<int>();
        for (var i = 0; i < order.Count; i++)
            if (i == 0 || !crewByDay.GetValueOrDefault(order[i], new()).SetEquals(crewByDay.GetValueOrDefault(order[i - 1], new()))) segStarts.Add(i);
        double? prevStableUph = null;
        for (var si = 0; si < segStarts.Count; si++)
        {
            var a = segStarts[si]; var b = si + 1 < segStarts.Count ? segStarts[si + 1] : order.Count;
            int? stableIdx = null;
            if (reference is { } refv)
                for (var j = a; j + opt.StableDays <= b && stableIdx is null; j++)
                {
                    var ok = true;
                    for (var k = j; k < j + opt.StableDays && ok; k++)
                        ok = workDays[k].UphRun is { } u && u >= refv * opt.StablePct / 100.0;
                    if (ok) stableIdx = j;
                }
            if (stableIdx is { } st) for (var k = st; k < b; k++) stable.Add(order[k]);
            var ramp = workDays.Skip(a).Take((stableIdx ?? b) - a).ToList();
            var after = stableIdx is { } st2 ? workDays.Skip(st2).Take(b - st2).ToList() : new List<Bucket>();
            var cur = crewByDay.GetValueOrDefault(order[a], new());
            var prev = a > 0 ? crewByDay.GetValueOrDefault(order[a - 1], new()) : new HashSet<int>();
            if (a > 0)
                changes.Add(new Change(order[a], prev.Count, cur.Count,
                    cur.Except(prev).Select(w => names.GetValueOrDefault(w, "#" + w)).OrderBy(x => x).ToList(),
                    prev.Except(cur).Select(w => names.GetValueOrDefault(w, "#" + w)).OrderBy(x => x).ToList(),
                    stableIdx is { } s3 ? order[s3] : null, stableIdx is { } s4 ? s4 - a : null,
                    prevStableUph, RunUph(ramp), RunUph(after)));
            if (after.Count > 0) prevStableUph = RunUph(after);
        }

        // 고른 단위
        var buckets = Group(all, grain, names, stable);
        days = Group(all, Grain.Day, names, stable);

        var total = Merge("TOTAL", all, names);
        var stableCells = all.Where(c => stable.Contains(c.WorkDate)).ToList();
        var minWork = grain == Grain.Hour ? 30 : 60;
        var ranked = buckets.Where(b => b.WorkedMin >= minWork && b.UphRun is not null).ToList();
        var molds = stopList.Where(s => s.Kind == KindMold).OrderBy(s => s.Start).Select(s => (int)Math.Round((s.End - s.Start).TotalMinutes)).ToList();
        var summary = new Summary(total, stableCells.Count > 0 ? Merge("STABLE", stableCells, names) : null,
            ranked.MaxBy(b => b.UphRun), ranked.MinBy(b => b.UphRun), reference,
            molds.Count, molds.Count > 0 ? molds[0] : null, molds.Count > 0 ? molds[^1] : null, molds.Count > 0 ? molds.Average() : null);

        // 이벤트
        var events = new List<Event>();
        if (order.Count > 0)
        {
            var first = order[0]; var last = order[^1];
            foreach (var g in pres.GroupBy(p => p.WorkerId))
            {
                var nm = g.First().WorkerName;
                var pos = g.OrderByDescending(p => p.Out - p.In).First().PositionName;
                var fd = g.Min(p => p.WorkDate); var ld = g.Max(p => p.WorkDate);
                if (fd > first) events.Add(new Event(g.Min(p => p.In), KindIn, null, null, $"{nm} · {pos}"));
                if (ld < last) events.Add(new Event(g.Max(p => p.Out), KindOut, null, null, $"{nm} · {pos}"));
            }
        }
        foreach (var s in stopList)
            events.Add(new Event(s.Start, s.Kind, (int)Math.Round((s.End - s.Start).TotalMinutes), null, s.Text ?? ""));
        foreach (var p in points) events.Add(new Event(p.At, p.Kind, null, p.Qty, p.Text ?? ""));
        events = events.Where(e => e.At >= from && e.At < to).OrderBy(e => e.At).ThenBy(e => e.Kind).ToList();

        return new Result(buckets, days, summary, changes, events, stable);
    }

    /// <summary>지금(<paramref name="at"/>) 라인에 투입 중인 사람 — 포지션·스테이션별.</summary>
    public static List<RosterRow> RosterAt(IEnumerable<Presence> presences, DateTime at)
        => presences.Where(p => p.In <= at && (p.Open || p.Out > at))
                    .OrderBy(p => p.StationCode).ThenBy(p => p.PositionName).ThenBy(p => p.WorkerName)
                    .Select(p => new RosterRow(p.PositionId, p.PositionName, p.StationCode, p.WorkerName, p.In, p.Open ? null : p.Out)).ToList();

    public static double? Percentile(IReadOnlyList<double> v, double q)
    {
        if (v.Count == 0) return null;
        var s = v.OrderBy(x => x).ToList();
        var pos = (s.Count - 1) * q; var lo = (int)Math.Floor(pos); var hi = (int)Math.Ceiling(pos);
        return s[lo] + (s[hi] - s[lo]) * (pos - lo);
    }

    static double? RunUph(IReadOnlyList<Bucket> days)
    {
        var good = days.Sum(d => d.Good); var op = days.Sum(d => d.OperatingMin);
        return op > 0 ? good * 60.0 / op : null;
    }

    static (string Key, DateTime Start, DateTime End, DateOnly? Wd, string? Shift) KeyOf(Cell c, Grain g) => g switch
    {
        Grain.Hour  => (c.Hour.ToString("yyyy-MM-dd HH:00"), c.Hour, c.Hour.AddHours(1), c.WorkDate, c.Shift),
        Grain.Shift => ($"{c.WorkDate:yyyy-MM-dd} {c.Shift ?? "-"}", c.WorkDate.ToDateTime(TimeOnly.MinValue), c.WorkDate.ToDateTime(TimeOnly.MinValue).AddDays(1), c.WorkDate, c.Shift),
        Grain.Day   => (c.WorkDate.ToString("yyyy-MM-dd"), c.WorkDate.ToDateTime(TimeOnly.MinValue), c.WorkDate.ToDateTime(TimeOnly.MinValue).AddDays(1), c.WorkDate, null),
        Grain.Week  => WeekKey(c.WorkDate),
        Grain.Month => (c.WorkDate.ToString("yyyy-MM"), new DateTime(c.WorkDate.Year, c.WorkDate.Month, 1), new DateTime(c.WorkDate.Year, c.WorkDate.Month, 1).AddMonths(1), null, null),
        _           => (c.WorkDate.Year.ToString(), new DateTime(c.WorkDate.Year, 1, 1), new DateTime(c.WorkDate.Year + 1, 1, 1), null, null),
    };

    static (string, DateTime, DateTime, DateOnly?, string?) WeekKey(DateOnly d)
    {
        var mon = d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
        var s = mon.ToDateTime(TimeOnly.MinValue);
        return ($"{mon:yyyy-MM-dd}~{mon.AddDays(6):MM-dd}", s, s.AddDays(7), mon, null);
    }

    static List<Bucket> Group(List<Cell> cells, Grain g, Dictionary<int, string> names, ISet<DateOnly> stable)
        => cells.GroupBy(c => KeyOf(c, g).Key).Select(gr =>
        {
            var k = KeyOf(gr.First(), g);
            var list = gr.ToList();
            return Merge(k.Key, list, names) with { Start = k.Start, End = k.End, WorkDate = k.Wd, Shift = k.Shift,
                                                    StableDays = list.Select(c => c.WorkDate).Distinct().Count(stable.Contains) };
        }).OrderBy(b => b.Start).ThenBy(b => b.Shift).ToList();

    static Bucket Merge(string key, List<Cell> cs, Dictionary<int, string> names)
    {
        var workers = cs.SelectMany(c => c.Workers).Distinct().Select(w => names.GetValueOrDefault(w, "#" + w)).OrderBy(x => x).ToList();
        return new Bucket(key, cs.Count > 0 ? cs.Min(c => c.Hour) : default, cs.Count > 0 ? cs.Max(c => c.Hour).AddHours(1) : default, null, null,
            cs.Sum(c => c.Good), cs.Sum(c => c.Defect), cs.Sum(c => c.WorkedMin), cs.Sum(c => c.StopMin), cs.Sum(c => c.PersonMin),
            cs.Where(c => c.HeadsKnown).Sum(c => c.WorkedMin), workers, 0, cs.Select(c => c.WorkDate).Distinct().Count());
    }
}
