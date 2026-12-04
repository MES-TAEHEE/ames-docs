namespace AMES.Data.Services;

/// <summary>
/// PP-LSB 일정 칸의 완료 판정. 일정 칸에는 실적이 직접 연결되지 않으므로, 그 라인에서 그 WO 가 만든 양품 수량을
/// <b>일정이 이른 칸부터</b> 채워 나눈다. 테스트: SlotProgressRulesTests.
/// </summary>
public static class SlotProgressRules
{
    /// <summary>None = 실적 없음 · Partial = 일부 생산 · Done = 계획 수량을 채움 · Ended = 작업은 끝났는데 계획 수량에 모자람.</summary>
    public enum State { None, Partial, Done, Ended }

    public sealed record Allocation(decimal DoneQty, State State);

    /// <param name="planned">칸의 계획 수량 — 일정이 이른 순서.</param>
    /// <param name="completed">그 라인에서 그 WO 가 만든 양품 수량.</param>
    /// <param name="finished">그 라인의 작업 단계(또는 WO)가 끝났는지.</param>
    public static List<Allocation> Allocate(IReadOnlyList<decimal> planned, decimal completed, bool finished)
    {
        var left = Math.Max(0m, completed);
        var result = new List<Allocation>(planned.Count);
        foreach (var p in planned)
        {
            var done = Math.Min(left, Math.Max(0m, p));
            left -= done;
            var state = p > 0 && done >= p ? State.Done
                      : finished ? State.Ended
                      : done > 0 ? State.Partial
                      : State.None;
            result.Add(new Allocation(done, state));
        }
        return result;
    }
}
