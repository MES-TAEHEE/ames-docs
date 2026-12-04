namespace AMES.Data.Services;

/// <summary>
/// 인력 운영계획(MD-037) 계산 — DB 없이 도는 순수 규칙(11-30). 정본 테스트 <c>AMES.Data.Tests/StaffingPlanCalcTests</c>.
/// <list type="bullet">
/// <item>필요 인원: 포지션 × 교대마다 <c>EffectiveFrom</c> 이 기준일 이하인 행 중 가장 늦은 행의 값(없으면 0). 0 행은 그 교대 운영 종료.</item>
/// <item>계획 인원: 기준일까지 투입 예정인 계획의 누적 — 신규(HIRE) +1, 전환(TRANSFER) 들어오는 교대 +1·나가는 교대(FromShiftCode) −1. 취소(CANCELLED)는 세지 않는다.</item>
/// <item>월 칸은 그 달 말일 기준. 교대 열은 기간 안에 필요 인원이나 계획이 있는 교대만(1~3교대 유동).</item>
/// </list>
/// </summary>
public static class StaffingPlanCalc
{
    public const string Hire = "HIRE", Transfer = "TRANSFER";
    public const string Planned = "PLANNED", Filled = "FILLED", Cancelled = "CANCELLED";

    public sealed record Requirement(string PositionId, string ShiftCode, DateOnly EffectiveFrom, int Headcount);
    public sealed record Plan(string PlanType, string PositionId, string ShiftCode, string? FromShiftCode, DateOnly PlannedDate, string Status);

    /// <param name="Required">필요 인원(그 날 유효한 값)</param>
    /// <param name="Planned">계획 인원 누적(그 날까지)</param>
    /// <param name="NewHires">기간 안 신규 채용 수</param>
    /// <param name="TransfersIn">기간 안 이 교대로 들어오는 전환 수</param>
    /// <param name="TransfersOut">기간 안 이 교대에서 나가는 전환 수</param>
    public sealed record Cell(int Required, int Planned, int NewHires, int TransfersIn, int TransfersOut)
    {
        /// <summary>계획 − 필요. 음수 = 부족, 양수 = 초과.</summary>
        public int Gap => Planned - Required;
    }

    static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static bool Counts(Plan p) => !Eq(p.Status, Cancelled);

    public static int RequiredOn(IEnumerable<Requirement> reqs, string positionId, string shiftCode, DateOnly asOf)
        => reqs.Where(r => Eq(r.PositionId, positionId) && Eq(r.ShiftCode, shiftCode) && r.EffectiveFrom <= asOf)
               .OrderByDescending(r => r.EffectiveFrom)
               .Select(r => r.Headcount)
               .FirstOrDefault();

    /// <summary>기준일까지의 계획 인원 누적(취소 제외).</summary>
    public static int PlannedOn(IEnumerable<Plan> plans, string positionId, string shiftCode, DateOnly asOf)
    {
        var n = 0;
        foreach (var p in plans)
        {
            if (!Counts(p) || !Eq(p.PositionId, positionId) || p.PlannedDate > asOf) continue;
            if (Eq(p.ShiftCode, shiftCode)) n++;
            if (Eq(p.PlanType, Transfer) && Eq(p.FromShiftCode, shiftCode)) n--;
        }
        return n;
    }

    /// <summary>한 달 칸 — 필요·계획은 말일 기준, 신규·전환은 그 달 안의 건수.</summary>
    public static Cell MonthCell(IReadOnlyCollection<Requirement> reqs, IReadOnlyCollection<Plan> plans,
                                 string positionId, string shiftCode, DateOnly month)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        var last  = first.AddMonths(1).AddDays(-1);
        bool InMonth(Plan p) => Counts(p) && Eq(p.PositionId, positionId) && p.PlannedDate >= first && p.PlannedDate <= last;
        return new Cell(
            RequiredOn(reqs, positionId, shiftCode, last),
            PlannedOn(plans, positionId, shiftCode, last),
            plans.Count(p => InMonth(p) && Eq(p.PlanType, Hire) && Eq(p.ShiftCode, shiftCode)),
            plans.Count(p => InMonth(p) && Eq(p.PlanType, Transfer) && Eq(p.ShiftCode, shiftCode)),
            plans.Count(p => InMonth(p) && Eq(p.PlanType, Transfer) && Eq(p.FromShiftCode, shiftCode)));
    }

    /// <summary>시작 달부터 <paramref name="count"/> 달(각 달 1일).</summary>
    public static List<DateOnly> Months(DateOnly start, int count)
    {
        var first = new DateOnly(start.Year, start.Month, 1);
        return Enumerable.Range(0, Math.Max(0, count)).Select(first.AddMonths).ToList();
    }

    /// <summary>
    /// 기간에 보여 줄 교대 — 기간 안에 필요 인원이 0 보다 큰 적이 있거나(기간 시작 때 유효한 행 포함) 기간 말일까지의 계획에 나오는 교대.
    /// 순서는 <paramref name="shiftOrder"/>(공통코드 WORK_SHIFT 정렬)를 따른다.
    /// </summary>
    public static List<string> ShiftsInUse(IEnumerable<Requirement> reqs, IEnumerable<Plan> plans, DateOnly from, DateOnly to,
                                           IReadOnlyList<string> shiftOrder)
    {
        var reqList = reqs.ToList();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in reqList.GroupBy(r => (Pos: r.PositionId.ToUpperInvariant(), Shift: r.ShiftCode.ToUpperInvariant())))
        {
            var first = g.First();
            // 기간 시작 때 유효한 값, 또는 기간 안에 새로 시작한 값 중 하나라도 0 보다 크면 그 교대는 기간 안에 운영된다
            var activeAtStart = RequiredOn(g, first.PositionId, first.ShiftCode, from) > 0;
            if (activeAtStart || g.Any(r => r.EffectiveFrom > from && r.EffectiveFrom <= to && r.Headcount > 0))
                used.Add(first.ShiftCode);
        }
        foreach (var p in plans.Where(p => Counts(p) && p.PlannedDate <= to))
        {
            used.Add(p.ShiftCode);
            if (!string.IsNullOrEmpty(p.FromShiftCode)) used.Add(p.FromShiftCode);
        }
        var ordered = shiftOrder.Where(used.Contains).ToList();
        ordered.AddRange(used.Where(s => !shiftOrder.Contains(s, StringComparer.OrdinalIgnoreCase)).OrderBy(s => s));
        return ordered;
    }

    /// <summary>계획 저장 전 검사 — 오류 키(resx) 또는 null.</summary>
    public static string? Validate(string planType, string shiftCode, string? fromShiftCode, string status, bool hasWorker)
    {
        if (!Eq(planType, Hire) && !Eq(planType, Transfer)) return "MD.Staff.Err.Type";
        if (Eq(planType, Transfer))
        {
            if (string.IsNullOrWhiteSpace(fromShiftCode)) return "MD.Staff.Err.FromShift";
            if (Eq(fromShiftCode, shiftCode))             return "MD.Staff.Err.SameShift";
        }
        if (!Eq(status, Planned) && !Eq(status, Filled) && !Eq(status, Cancelled)) return "MD.Staff.Err.Status";
        if (Eq(status, Filled) && !hasWorker) return "MD.Staff.Err.FilledNeedsWorker";
        return null;
    }
}
