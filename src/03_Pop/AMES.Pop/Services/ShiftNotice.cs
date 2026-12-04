using AMES.Data.Repositories;
using AMES.Data.Scheduling;
using AMES.Pop.Common;
using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Pop.Services;

/// <summary>
/// 라인 시간 패턴의 비가동 안내(표시 전용 — 생산을 막지 않는다). 온라인에서 읽은 패턴을 파일에 남겨 DB 가 끊겨도 보인다.
/// <see cref="Current"/> 는 저장된 사본만 읽고, DB 읽기는 <see cref="Refresh"/> 뿐이다(UI 스레드 밖에서 호출).
/// </summary>
internal static class ShiftNotice
{
    private const string CacheFile = "shift-pattern.bin";

    internal sealed class LinePattern
    {
        public int DayStart { get; set; }
        public List<int[]> Operating { get; set; } = new();   // [시작분, 끝분]
    }

    /// <param name="NonOperating">하루 시작(DayStart)부터 순서대로. EndMin &lt; StartMin 이면 자정을 넘는 구간.</param>
    internal sealed record Status(Interval? Current, Interval? Next, IReadOnlyList<Interval> NonOperating, int DayStart);

    private static readonly object Gate = new();
    private static Dictionary<string, LinePattern>? _cache;

    private static Dictionary<string, LinePattern> Cache
        => _cache ??= new Dictionary<string, LinePattern>(
               OfflineStore.Load<Dictionary<string, LinePattern>>(CacheFile) ?? new(), StringComparer.OrdinalIgnoreCase);

    /// <summary>지금 상태. 패턴을 한 번도 못 읽었거나 가동 구간이 없는 라인이면 null(안내 없음).</summary>
    public static Status? Current(string lineId)
    {
        LinePattern? p;
        lock (Gate) { if (!Cache.TryGetValue(lineId, out p)) return null; }
        var now = DbClock.Now;
        return Evaluate(p, now.Hour * 60 + now.Minute);
    }

    internal static Status? Evaluate(LinePattern p, int nowMin)
    {
        if (p.Operating.Count == 0) return null;
        var off = ShiftClock.NonOperating(p.Operating.Select(b => new Interval(b[0], b[1])));
        var (current, next) = ShiftClock.At(off, nowMin);
        return new Status(current, next, off.OrderBy(i => (i.StartMin - p.DayStart + 1440) % 1440).ToList(), p.DayStart);
    }

    /// <summary>DB 에서 지금 생산일의 패턴을 다시 읽는다. 끊겼거나 실패하면 사본을 그대로 둔다.</summary>
    public static void Refresh(string lineId)
    {
        if (PopDb.IsOffline) return;
        try
        {
            var repo = new LineScheduleRepository(PopServices.ConnectionFactory);
            var now  = DbClock.Now;
            var cap  = repo.GetDayCapacity(lineId, now.Date);
            // 하루 시작 전의 새벽은 전날 일정에 속한다
            if (now.Hour * 60 + now.Minute < cap.DayStart) cap = repo.GetDayCapacity(lineId, now.Date.AddDays(-1));
            var p = new LinePattern { DayStart = cap.DayStart, Operating = cap.OperatingBands.Select(b => new[] { b.StartMin, b.EndMin }).ToList() };
            lock (Gate) { Cache[lineId] = p; OfflineStore.Save(CacheFile, Cache); }
        }
        catch (Exception ex) { PopLog.Append("shift", "ShiftNotice", $"refresh {lineId} failed: {ex.Message}"); }
    }
}
