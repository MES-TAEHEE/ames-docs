using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Services;

/// <summary>실적 시각(샷·확정)에서 실제 가동 구간을 <b>추정</b>하는 규칙 — DB 없이 도는 순수 함수.</summary>
public static class ActualRunRules
{
    /// <summary>이 시간 넘게 실적이 없으면 정지로 본다.</summary>
    public static readonly TimeSpan DefaultGap = TimeSpan.FromMinutes(10);

    public sealed record Run(DateTime Start, DateTime End, int Count);

    public static IReadOnlyList<Run> Runs(IEnumerable<DateTime> events, TimeSpan gap)
    {
        var runs = new List<Run>();
        foreach (var t in events.OrderBy(t => t))
        {
            if (runs.Count > 0 && t - runs[^1].End <= gap) runs[^1] = runs[^1] with { End = t, Count = runs[^1].Count + 1 };
            else runs.Add(new Run(t, t, 1));
        }
        return runs;
    }

    /// <summary>[start, end) 중 가동 밴드(시계 분) 밖에서 보낸 분 — 휴게·비가동에 돌린 시간.</summary>
    public static int OutsideOperatingMin(DateTime start, DateTime end, IReadOnlyList<Interval> operating)
    {
        if (operating.Count == 0) return 0;
        int outside = 0;
        for (var t = start; t.AddMinutes(1) <= end; t = t.AddMinutes(1))
        {
            int m = t.Hour * 60 + t.Minute;
            if (!operating.Any(b => m >= b.StartMin && m < b.EndMin)) outside++;
        }
        return outside;
    }
}
