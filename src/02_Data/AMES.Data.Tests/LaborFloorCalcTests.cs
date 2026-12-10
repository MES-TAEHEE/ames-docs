using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.LaborFloorCalc;

namespace AMES.Data.Tests;

// 12-02 MD-038 배치도 맵 — 교대 시간·WO 가동 라인·투입/부족 규칙
public class LaborFloorCalcTests
{
    static readonly TimeSpan Cutoff = TimeSpan.FromHours(7);
    static readonly DateOnly Day = new(2026, 12, 2);

    [Fact]
    public void Shift_span_follows_the_work_day_and_crosses_midnight()
    {
        Assert.Equal((new DateTime(2026, 12, 2, 7, 30, 0), new DateTime(2026, 12, 2, 16, 30, 0)), ShiftSpan(Day, "0730-1630", Cutoff));
        Assert.Equal((new DateTime(2026, 12, 2, 16, 30, 0), new DateTime(2026, 12, 3, 1, 30, 0)), ShiftSpan(Day, "1630-0130", Cutoff));
        // C 02:00 은 전기일 경계(07:00) 앞 — 다음 달력일
        Assert.Equal((new DateTime(2026, 12, 3, 2, 0, 0), new DateTime(2026, 12, 3, 7, 0, 0)), ShiftSpan(Day, "0200-0700", Cutoff));
        Assert.Null(ShiftSpan(Day, null, Cutoff));
    }

    [Fact]
    public void Phase_is_before_running_or_ended()
    {
        var a = ShiftSpan(Day, "0730-1630", Cutoff);
        Assert.Equal(Phase.Before, PhaseOf(a, new DateTime(2026, 12, 2, 7, 10, 0)));
        Assert.Equal(Phase.Running, PhaseOf(a, new DateTime(2026, 12, 2, 10, 0, 0)));
        Assert.Equal(Phase.Ended, PhaseOf(a, new DateTime(2026, 12, 2, 16, 30, 0)));
    }

    [Fact]
    public void Only_lines_with_a_work_order_slot_in_the_shift_are_active()
    {
        var a = ShiftSpan(Day, "0730-1630", Cutoff);
        var b = ShiftSpan(Day, "1630-0130", Cutoff);
        var slots = new[]
        {
            new Slot("LINE-IMG-05", Day, 450, 624),          // 07:30-10:24 → A
            new Slot("LINE-INJ-06", Day, 1000, 1300),        // 16:40-21:40 → B
            new Slot("LINE-INJ-02", Day.AddDays(1), 30, 60), // 다음 날 00:30 → B(자정 넘김)
            new Slot("LINE-PNT-01", Day, 600, 600),          // 0분 슬롯 10:00 → A
        };
        Assert.Equal(new[] { "LINE-IMG-05", "LINE-PNT-01" }, ActiveLines(slots, a).OrderBy(x => x));
        Assert.Equal(new[] { "LINE-INJ-02", "LINE-INJ-06" }, ActiveLines(slots, b).OrderBy(x => x));
    }

    [Fact]
    public void Required_is_zero_on_idle_lines_but_support_positions_keep_it()
    {
        var active = new HashSet<string> { "LINE-IMG-01" };
        var none = Array.Empty<Att>();
        var onLine = CellOf(new Position("IMG-L1-WRAP", "IMG", "LINE-IMG-01", "ST-IMG-01"), 2, none, Phase.Running, active, false);
        var idle = CellOf(new Position("IMG-L4-WRAP", "IMG", "LINE-IMG-04", "ST-IMG-04"), 2, none, Phase.Running, active, false);
        var support = CellOf(new Position("IMG-TL", "IMG", null, null), 1, none, Phase.Running, active, false);
        Assert.Equal((2, 2, false), (onLine.Required, onLine.Short, onLine.Idle));
        Assert.Equal((0, 0, true), (idle.Required, idle.Short, idle.Idle));
        Assert.Equal((1, 1), (support.Required, support.Short));
        // 확인용 「WO 무시」
        Assert.Equal(2, CellOf(new Position("IMG-L4-WRAP", "IMG", "LINE-IMG-04", "ST-IMG-04"), 2, none, Phase.Running, active, true).Short);
    }

    [Fact]
    public void Staffed_counts_open_rows_while_running_and_everyone_after_the_shift()
    {
        var p = new Position("INJ-02", "INJ", null, "ST-INJ-02");
        var rows = new[] { new Att("INJ-02", 1, true), new Att("INJ-02", 2, false), new Att("inj-02", 2, false), new Att("INJ-03", 3, true) };
        var empty = new HashSet<string>();
        Assert.Equal((1, 1, 0), Pick(CellOf(p, 2, rows, Phase.Running, empty, false)));   // 지금 1명 — 1명 부족
        Assert.Equal((2, 0, 0), Pick(CellOf(p, 2, rows, Phase.Ended, empty, false)));     // 그 교대 2명
        Assert.Equal((1, 0, 0), Pick(CellOf(p, 2, rows, Phase.Before, empty, false)));    // 시작 전은 부족으로 세지 않음
        Assert.Equal((2, 0, 1), Pick(CellOf(p, 1, rows, Phase.Ended, empty, false)));     // 초과
        static (int, int, int) Pick(Cell c) => (c.Staffed, c.Short, c.Over);
    }

    [Fact]
    public void Subtotals_do_not_let_an_over_cancel_a_short()
    {
        var t = Sum(new[] { new Cell(2, 2, 0, 2, 0, false), new Cell(1, 1, 3, 0, 2, false) });
        Assert.Equal((3, 3, 2, 2), (t.Required, t.Staffed, t.Short, t.Over));
    }

    [Fact]
    public void Period_sum_nets_over_and_short_across_days()
    {
        // 이틀: 둘째 날 부족 2, 첫째 날 초과 1 → 기간 합계는 필요 6 · 투입 5 · 부족 1 · 초과 0
        var d1 = new Cell(3, 3, 4, 0, 1, false);
        var d2 = new Cell(3, 3, 1, 2, 0, false);
        var s = SumPeriod(new[] { d1, d2 });
        Assert.Equal((6, 5, 1, 0, false), (s.Required, s.Staffed, s.Short, s.Over, s.Idle));
        // 모두 WO 없음이면 Idle, 빈 목록은 0
        Assert.True(SumPeriod(new[] { new Cell(0, 2, 0, 0, 0, true), new Cell(0, 2, 0, 0, 0, true) }).Idle);
        Assert.Equal(0, SumPeriod(Array.Empty<Cell>()).Required);
    }
}
