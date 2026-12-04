namespace AMES.Data.Services;

/// <summary>
/// 투입 체크(HR_Attendance) 판정 규칙 — DB 없이 도는 순수 함수(11-30 2단계). 정본 테스트 <c>AMES.Data.Tests/AttendanceRulesTests</c>.
/// <list type="bullet">
/// <item>배지 한 번 = 토글: 열린 투입이 없으면 체크인, 같은 포지션에 열려 있으면 체크아웃, 다른 포지션이면 이동(앞 행을 닫고 새 행).</item>
/// <item>체크인 직후(<see cref="DoubleScanGuard"/> 안)에 같은 자리에서 다시 찍으면 실수일 수 있어 체크아웃 전에 확인을 묻는다.</item>
/// <item>체크아웃을 빠뜨리면 교대 끝(WORK_SHIFT Attribute2 실제 근무 끝 — 체크인 뒤가 아니면 Attribute1 교대 창 끝)에 자동으로 닫는다.</item>
/// </list>
/// </summary>
public static class AttendanceRules
{
    public static readonly TimeSpan DoubleScanGuard = TimeSpan.FromMinutes(2);

    public enum Action { CheckIn, CheckOut, ConfirmCheckOut, Move }

    /// <param name="openPositionId">그 사람의 열린 투입 포지션(없으면 null)</param>
    /// <param name="openInTs">열린 투입의 체크인 시각</param>
    public static Action Decide(string? openPositionId, DateTime? openInTs, string scannedPositionId, DateTime now)
    {
        if (openPositionId is null) return Action.CheckIn;
        if (!string.Equals(openPositionId, scannedPositionId, StringComparison.OrdinalIgnoreCase)) return Action.Move;
        return openInTs is { } t && now - t < DoubleScanGuard ? Action.ConfirmCheckOut : Action.CheckOut;
    }

    /// <summary>
    /// 그 체크인이 속한 교대의 끝 시각. <paramref name="window"/> = WORK_SHIFT Attribute1(교대 판정 창), <paramref name="actual"/> = Attribute2(실제 근무).
    /// 실제 근무 끝이 체크인 뒤이고 창 안이면 그 시각, 아니면 창 끝. 창을 읽을 수 없으면 null(자동 마감하지 않는다).
    /// </summary>
    public static DateTime? ShiftEnd(DateTime inTs, string? window, string? actual)
    {
        if (!ProdCalendar.TryParseWindow(window, out var s, out var e)) return null;
        var start = inTs.Date.AddMinutes(s);
        if (start > inTs) start = start.AddDays(-1);
        var windowEnd = start.AddMinutes(Span(s, e));
        if (ProdCalendar.TryParseWindow(actual, out _, out var e2))
        {
            var actualEnd = start.AddMinutes(Span(s, e2));
            // 판정 창을 실제 근무보다 앞당긴 경우(예 A 창 0700-1600 · 실제 0730-1630, 다음 교대 조기 출근 대비)도 실제 끝을 쓴다 — 창 끝 뒤 2시간까지
            if (actualEnd > inTs && actualEnd <= windowEnd.AddHours(2)) return actualEnd;
        }
        return windowEnd;
    }

    // 시작 → 끝 분(자정을 넘으면 다음 날, 같으면 24시간)
    static int Span(int start, int end) { var d = ((end - start) % 1440 + 1440) % 1440; return d == 0 ? 1440 : d; }

    /// <summary>
    /// 포지션 후보 — 그 스테이션에 연결된 포지션, 없으면 라인에만 연결된(스테이션 없음) 포지션, 없으면 그 공정의 위치 미지정 포지션.
    /// 하나면 배지를 찍는 즉시 그 포지션, 여럿이면 고른다.
    /// </summary>
    public static List<T> CandidatePositions<T>(IEnumerable<T> active, Func<T, string?> line, Func<T, string?> station, Func<T, string> process,
                                                string lineId, string? stationCode, string? processCode)
    {
        static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var list = active.ToList();
        var atStation = stationCode is null ? new List<T>() : list.Where(p => Eq(line(p), lineId) && Eq(station(p), stationCode)).ToList();
        if (atStation.Count > 0) return atStation;
        var atLine = list.Where(p => Eq(line(p), lineId) && string.IsNullOrEmpty(station(p))).ToList();
        if (atLine.Count > 0) return atLine;
        return processCode is null ? new() : list.Where(p => Eq(process(p), processCode) && string.IsNullOrEmpty(line(p))).ToList();
    }

    /// <summary>같은 사람의 두 구간이 겹치는지(열린 구간은 끝이 없다) — 웹 보정 저장 전 검사.</summary>
    public static bool Overlaps(DateTime aIn, DateTime? aOut, DateTime bIn, DateTime? bOut)
        => aIn < (bOut ?? DateTime.MaxValue) && bIn < (aOut ?? DateTime.MaxValue);
    // ── POP 로그인 = 자동 투입(12-02 사용자 결정 — 「투입 인원을 자동으로 계산」) ──

    /// <summary>
    /// 로그인하면 체크인할 포지션 — 현장 작업자(<paramref name="isWorker"/>)가 INJ·IMG·PNT 단말에 로그인했고 그 자리 포지션 후보가
    /// 하나뿐일 때만. 이미 그 포지션에 투입 중이면 null(새 행 없음). 다른 포지션에 열려 있으면 그 포지션을 돌려준다 — 저장소 CheckIn 이 이동으로 처리.
    /// </summary>
    public static string? LoginCheckInPosition(bool isWorker, string? processCode, IReadOnlyList<string> candidatePositionIds, string? openPositionId)
    {
        if (!isWorker || candidatePositionIds.Count != 1) return null;
        if (!new[] { "INJ", "IMG", "PNT" }.Contains(processCode ?? "", StringComparer.OrdinalIgnoreCase)) return null;
        var pos = candidatePositionIds[0];
        return string.Equals(openPositionId, pos, StringComparison.OrdinalIgnoreCase) ? null : pos;
    }

    /// <summary>
    /// 로그아웃이 그 사람의 투입을 끝내는가 — 직접 로그아웃(USER)만. 유휴 자동 로그아웃(IDLE)은 화면을 안 만졌을 뿐 일은 계속하므로 끝내지 않는다.
    /// 로그아웃 없이 다른 사람이 같은 단말에 로그인해도 앞 사람 투입은 그대로(한 스테이션 여러 명) — 교대 끝 자동 마감이 닫는다.
    /// </summary>
    public static bool LogoutEndsAttendance(bool isWorker, string reason, string? openPositionId)
        => isWorker && string.Equals(reason, "USER", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(openPositionId);
}
