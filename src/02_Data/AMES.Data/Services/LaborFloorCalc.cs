namespace AMES.Data.Services;

/// <summary>
/// MD-038 배치도 맵·교대 × 공정 표(12-02) 계산 — DB 없이 도는 순수 규칙. 정본 테스트 <c>AMES.Data.Tests/LaborFloorCalcTests</c>.
/// <list type="bullet">
/// <item>배치도가 정본(12-02 사용자 결정): 설비 → POP = 스테이션, 스테이션마다 포지션 여러 개·사람 여러 명. 맵 단위 = 스테이션, 공정 공통(지원) 포지션은 스테이션 없음.</item>
/// <item>오늘 필요 = MD-036 필요 인원 × 가동 여부 — 라인에 묶인 포지션은 그 근무일·교대 시간에 WO 슬롯(PP_LineSchedule)이 걸린 라인만 필요(12-02 사용자 결정 「WO 라인」), 지원 포지션은 그대로.</item>
/// <item>투입 = 교대 진행 중이면 지금 투입 중인 사람(열린 행), 끝난 교대면 그 교대에 한 번이라도 투입된 사람 수. 시작 전 교대는 부족으로 세지 않는다.</item>
/// <item>부족 = max(0, 필요 − 투입), 초과 = max(0, 투입 − 필요). 소계는 하위 포지션의 부족·초과 합(서로 상쇄하지 않음).</item>
/// </list>
/// </summary>
public static class LaborFloorCalc
{
    public enum Phase { Before, Running, Ended }

    /// <summary>근무일(전기일)·교대의 실제 시작·끝 — 교대 시작이 전기일 경계(<paramref name="cutoff"/>) 앞이면 다음 달력일(예 C 02:00).</summary>
    public static (DateTime Start, DateTime End)? ShiftSpan(DateOnly workDate, string? window, TimeSpan cutoff)
    {
        if (!ProdCalendar.TryParseWindow(window, out var s, out var e)) return null;
        var day = workDate.ToDateTime(TimeOnly.MinValue);
        if (s < (int)cutoff.TotalMinutes) day = day.AddDays(1);
        var start = day.AddMinutes(s);
        var len = e > s ? e - s : e + 1440 - s;
        return (start, start.AddMinutes(len));
    }

    public static Phase PhaseOf((DateTime Start, DateTime End)? span, DateTime now)
        => span is not { } x ? Phase.Running : now < x.Start ? Phase.Before : now >= x.End ? Phase.Ended : Phase.Running;

    public sealed record Slot(string LineId, DateOnly Date, int StartMin, int EndMin);

    /// <summary>그 교대 시간에 WO 슬롯이 걸린 라인. 0분 슬롯(형제 품번·초과)은 시작 시각이 교대 안이면 가동으로 본다.</summary>
    public static HashSet<string> ActiveLines(IEnumerable<Slot> slots, (DateTime Start, DateTime End)? span)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (span is not { } x) return set;
        foreach (var sl in slots)
        {
            var a = sl.Date.ToDateTime(TimeOnly.MinValue).AddMinutes(sl.StartMin);
            var b = sl.Date.ToDateTime(TimeOnly.MinValue).AddMinutes(Math.Max(sl.EndMin, sl.StartMin));
            var hit = b > a ? a < x.End && b > x.Start : a >= x.Start && a < x.End;
            if (hit) set.Add(sl.LineId);
        }
        return set;
    }

    public sealed record Position(string PositionId, string ProcessCode, string? LineId, string? StationCode);
    public sealed record Att(string PositionId, int WorkerId, bool Open);

    /// <param name="Required">오늘 필요(가동 반영)</param>
    /// <param name="BaseRequired">MD-036 필요 인원(가동 무관)</param>
    /// <param name="Staffed">투입(진행 중 = 지금, 끝남 = 그 교대 인원)</param>
    /// <param name="Idle">라인에 묶였는데 WO 가 없어 필요 0 으로 본 포지션</param>
    public sealed record Cell(int Required, int BaseRequired, int Staffed, int Short, int Over, bool Idle);

    public static Cell CellOf(Position p, int baseRequired, IEnumerable<Att> rows, Phase phase, ISet<string> activeLines, bool ignoreWo)
    {
        var idle = !ignoreWo && !string.IsNullOrEmpty(p.LineId) && !activeLines.Contains(p.LineId!);
        var req = idle ? 0 : baseRequired;
        var mine = rows.Where(r => string.Equals(r.PositionId, p.PositionId, StringComparison.OrdinalIgnoreCase)).ToList();
        var staffed = phase switch
        {
            Phase.Running => mine.Where(r => r.Open).Select(r => r.WorkerId).Distinct().Count(),
            Phase.Ended   => mine.Select(r => r.WorkerId).Distinct().Count(),
            _             => mine.Where(r => r.Open).Select(r => r.WorkerId).Distinct().Count(),   // 시작 전 조기 투입
        };
        var shortN = phase == Phase.Before ? 0 : Math.Max(0, req - staffed);
        return new Cell(req, baseRequired, staffed, shortN, Math.Max(0, staffed - req), idle);
    }

    /// <summary>소계 — 필요·투입은 합, 부족·초과는 하위 포지션 값의 합(한 곳의 초과가 다른 곳 부족을 지우지 않는다).</summary>
    public static Cell Sum(IEnumerable<Cell> cells)
    {
        var l = cells.ToList();
        return new Cell(l.Sum(c => c.Required), l.Sum(c => c.BaseRequired), l.Sum(c => c.Staffed), l.Sum(c => c.Short), l.Sum(c => c.Over),
                        l.Count > 0 && l.All(c => c.Idle));
    }

    /// <summary>
    /// 기간 합계(12-09) — 같은 포지션의 (근무일 × 교대) 칸들을 인·교대 단위로 더한다. 필요·투입은 합, 부족·초과는 <b>합계끼리의 차이</b>
    /// (기간 안에서 한 날의 초과가 다른 날의 부족을 메운다 — 소계와 달리 기간은 평균 수준을 보는 용도).
    /// </summary>
    public static Cell SumPeriod(IEnumerable<Cell> cells)
    {
        var l = cells.ToList();
        var req = l.Sum(c => c.Required);
        var staffed = l.Sum(c => c.Staffed);
        return new Cell(req, l.Sum(c => c.BaseRequired), staffed, Math.Max(0, req - staffed), Math.Max(0, staffed - req),
                        l.Count > 0 && l.All(c => c.Idle));
    }
}
