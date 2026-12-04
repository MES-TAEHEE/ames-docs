using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Scheduling;

/// <summary>라인 시간 패턴의 가동 밴드를 시계(00:00~24:00) 기준 비가동 구간으로 바꾼다 — POP 비가동 안내용. 휴무일은 보지 않는다.</summary>
public static class ShiftClock
{
    const int Day = 1440;

    /// <summary>비가동 구간. 맞닿은 구간은 합치고, 자정을 걸치면 EndMin &lt; StartMin 인 한 구간(예: 22:00~06:00).</summary>
    public static IReadOnlyList<Interval> NonOperating(IEnumerable<Interval> operating)
    {
        var on = new bool[Day];
        foreach (var b in operating)
            for (int m = Math.Max(0, b.StartMin); m < Math.Min(Day, b.EndMin); m++) on[m] = true;

        var runs = new List<Interval>();
        for (int m = 0; m < Day; m++)
        {
            if (on[m]) continue;
            int s = m;
            while (m < Day && !on[m]) m++;
            runs.Add(new Interval(s, m));
        }
        if (runs.Count > 1 && runs[0].StartMin == 0 && runs[^1].EndMin == Day)
        {
            runs[^1] = new Interval(runs[^1].StartMin, runs[0].EndMin);
            runs.RemoveAt(0);
        }
        return runs;
    }

    /// <summary>nowMin 이 들어 있는 비가동 구간(가동 중이면 null)과, 그 다음에 시작하는 비가동 구간(없으면 null).</summary>
    public static (Interval? Current, Interval? Next) At(IReadOnlyList<Interval> nonOperating, int nowMin)
    {
        static bool Has(Interval i, int m) => i.StartMin < i.EndMin ? m >= i.StartMin && m < i.EndMin
                                                                     : m >= i.StartMin || m < i.EndMin;
        Interval? current = null, next = null;
        int best = int.MaxValue;
        foreach (var i in nonOperating)
        {
            if (Has(i, nowMin)) { current = i; continue; }
            int wait = (i.StartMin - nowMin + Day) % Day;
            if (wait < best) { best = wait; next = i; }
        }
        return (current, next);
    }
}
