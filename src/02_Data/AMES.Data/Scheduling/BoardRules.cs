using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Scheduling;

/// <summary>
/// PP-LSB 라인 일정 보드의 시간 규칙(순수 함수). 슬롯은 PP_LineSchedule 의 (ScheduleDate, StartMin, EndMin) —
/// StartMin·EndMin 은 0..1440 이고 자정을 넘지 않는다. 한 ScheduleDate(생산일)는 하루 시작(첫 교대 시작)부터 24시간이라,
/// 하루 시작보다 이른 시각(새벽)은 그 생산일의 끝부분(달력상 다음 날)이다.
/// </summary>
public static class BoardRules
{
    const int Day = 1440;

    /// <summary>하루 시작 기준 상대 분(0..1439).</summary>
    public static int Axis(int min, int dayStart) => ((min - dayStart) % Day + Day) % Day;

    /// <summary>startMin 에서 시작해 그 생산일 끝(다음 하루 시작)까지 넣을 수 있는 분.</summary>
    public static int MaxDuration(int startMin, int dayStart) => Day - Axis(startMin, dayStart);

    /// <summary>
    /// 연속 가동 구간을 저장할 수 있는 조각으로 나눈다 — 자정을 넘으면 [시작, 24:00] + [00:00, 나머지] 두 조각.
    /// 생산일 끝(하루 시작)을 넘거나 시각·길이가 잘못되면 null.
    /// </summary>
    public static IReadOnlyList<Interval>? SplitAtMidnight(int startMin, int durationMin, int dayStart)
    {
        if (startMin < 0 || startMin >= Day || durationMin <= 0 || durationMin > MaxDuration(startMin, dayStart)) return null;
        int end = startMin + durationMin;
        return end <= Day ? [new(startMin, end)] : [new(startMin, Day), new(0, end - Day)];
    }

    /// <summary>수량을 조각 길이에 비례해 나눈다. 정수 수량은 정수로, 나머지는 마지막 조각에 — 합은 항상 원래 수량.</summary>
    public static IReadOnlyList<decimal> SplitQty(decimal qty, IReadOnlyList<Interval> pieces)
    {
        var result = new decimal[pieces.Count];
        int total = pieces.Sum(p => p.EndMin - p.StartMin);
        bool whole = qty == Math.Floor(qty);
        decimal used = 0;
        for (int i = 0; i < pieces.Count - 1; i++)
        {
            decimal part = total > 0 ? qty * (pieces[i].EndMin - pieces[i].StartMin) / total : 0;
            result[i] = whole ? Math.Floor(part) : Math.Round(part, 3, MidpointRounding.ToZero);
            used += result[i];
        }
        if (pieces.Count > 0) result[^1] = qty - used;
        return result;
    }

    /// <summary>[startMin, endMin] 이 구간 하나 안에 통째로 들어가는가.</summary>
    public static bool WithinOne(IEnumerable<Interval> bands, int startMin, int endMin) =>
        bands.Any(b => b.StartMin <= startMin && b.EndMin >= endMin);

    /// <summary>[startMin, endMin] 중 구간들(서로 겹치지 않음)에 걸친 분.</summary>
    public static int MinutesInside(IEnumerable<Interval> bands, int startMin, int endMin) =>
        bands.Sum(b => Math.Max(0, Math.Min(b.EndMin, endMin) - Math.Max(b.StartMin, startMin)));

    /// <summary>
    /// 지금 진행 중인 생산일 — 서버 시각이 전날의 하루 시작(prevDayStartMin) 전이면 전날, 아니면 오늘.
    /// prevDayStartMin = 0(패턴 없음 포함)이면 달력 날짜 그대로.
    /// </summary>
    public static DateTime ProductionDate(DateTime now, int prevDayStartMin) =>
        now.TimeOfDay.TotalMinutes < prevDayStartMin ? now.Date.AddDays(-1) : now.Date;

    /// <summary>
    /// 진행 중인 생산일의 밴드 클릭 제안 시작시각 — startMin(밴드 시작 또는 앞 작업 끝)이 지났으면 지금(5분 올림)으로.
    /// 지금이 밴드 밖이면 startMin 그대로. 자정 뒤 시각도 생산일 축으로 비교한다.
    /// </summary>
    public static int SuggestStart(Interval band, int startMin, int nowMin, int dayStart)
    {
        int rounded = (nowMin + 4) / 5 * 5;
        int bandLo = Axis(band.StartMin, dayStart);
        int nowOffset = Axis(nowMin, dayStart) + (rounded - nowMin) - bandLo;
        return nowOffset > startMin - band.StartMin && nowOffset < band.EndMin - band.StartMin
            ? band.StartMin + nowOffset
            : startMin;
    }
}
