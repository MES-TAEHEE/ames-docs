using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

// WO 팝업 「시간별 생산」 표 — 열 단위 자동 선택, 빈 시간 접기, 행 순서
public class WoHourlyRulesTests
{
    static readonly DateTime D = new(2026, 11, 24, 0, 0, 0);

    static WorkOrderRepository.WoHourCell C(string proc, string? line, DateTime hour, decimal good, decimal def = 0, string? shift = null, DateTime? prodDate = null)
        => new(proc, line, hour, good, good > 0 ? 1 : 0, def, prodDate, shift);

    static readonly WoHourlyRules.Step[] Steps =
    [
        new(1, "INJ", "LINE-INJ-06"),
        new(2, "IMG", "LINE-IMG-05"),
        new(3, "PNT", null),
    ];

    [Fact]
    public void 운영_WO_모양_한_시간에_몰리면_시간_한_열()
    {
        var cells = new[] { C("INJ", "LINE-INJ-06", D.AddHours(22), 20, shift: "B"), C("IMG", "LINE-IMG-05", D.AddHours(22), 20, shift: "B") };
        var g = WoHourlyRules.Build(cells, Steps);

        Assert.Equal(WoHourlyRules.Unit.Hour, g.Unit);
        var col = Assert.Single(g.Columns);
        Assert.Equal("22", col.Label);
        Assert.Equal("11-24 B", col.Group);
        Assert.Equal(["INJ", "IMG", "PNT"], g.Rows.Select(r => r.ProcessCode));
        Assert.Equal(20, g.Rows[0].Cells[col.Key].Good);
        Assert.Empty(g.Rows[2].Cells);             // 아직 실적 없는 단계도 행으로 남는다
        Assert.Equal(20, g.MaxCell);
    }

    [Fact]
    public void 빈_시간이_3시간_이상이면_접고_짧으면_빈_열로()
    {
        var cells = new[]
        {
            C("INJ", "LINE-INJ-06", D.AddHours(8), 10),
            C("INJ", "LINE-INJ-06", D.AddHours(10), 5),    // 9시 한 시간 비움 → 빈 열
            C("INJ", "LINE-INJ-06", D.AddHours(15), 7),    // 11~14시 4시간 비움 → 접은 열
        };
        var g = WoHourlyRules.Build(cells, Steps);

        Assert.Equal(["08", "09", "10", "┊", "15"], g.Columns.Select(c => c.Label));
        var gap = g.Columns[3];
        Assert.True(gap.IsGap);
        Assert.Equal(D.AddHours(11), gap.From);
        Assert.Equal(D.AddHours(15), gap.To);
        Assert.Equal(22, g.Rows[0].Good);
        Assert.Equal(D.AddHours(8), g.Rows[0].From);
        Assert.Equal(D.AddHours(16), g.Rows[0].To);
    }

    [Fact]
    public void 기간이_길면_교대_더_길면_일()
    {
        var shifts = Enumerable.Range(0, 4).SelectMany(day => new[]
        {
            C("INJ", "LINE-INJ-06", D.AddDays(day).AddHours(9), 10, shift: "A", prodDate: D.AddDays(day)),
            C("INJ", "LINE-INJ-06", D.AddDays(day).AddHours(21), 8, shift: "B", prodDate: D.AddDays(day)),
        }).ToList();
        // 야간 B조가 자정을 넘겨도 생산일 기준 같은 교대
        shifts.Add(C("INJ", "LINE-INJ-06", D.AddDays(1).AddHours(2), 3, shift: "B", prodDate: D));

        var g = WoHourlyRules.Build(shifts, Steps);
        Assert.Equal(WoHourlyRules.Unit.Shift, g.Unit);
        Assert.Equal(8, g.Columns.Count);
        Assert.Equal(["A", "B"], g.Columns.Take(2).Select(c => c.Label));
        Assert.Equal(11, g.Rows[0].Cells[g.Columns[1].Key].Good);   // 11-24 B = 8 + 자정 넘긴 3

        var long_ = Enumerable.Range(0, 15).SelectMany(day => new[]
        {
            C("INJ", "LINE-INJ-06", D.AddDays(day).AddHours(9), 1, shift: "A", prodDate: D.AddDays(day)),
            C("INJ", "LINE-INJ-06", D.AddDays(day).AddHours(21), 1, shift: "B", prodDate: D.AddDays(day)),
        }).ToList();
        Assert.Equal(WoHourlyRules.Unit.Day, WoHourlyRules.Build(long_, Steps).Unit);
    }

    [Fact]
    public void 일_단위는_건너뛴_날을_접는다()
    {
        var cells = new[]
        {
            C("INJ", "LINE-INJ-06", D.AddHours(9), 10),
            C("INJ", "LINE-INJ-06", D.AddDays(1).AddHours(9), 10),
            C("INJ", "LINE-INJ-06", D.AddDays(5).AddHours(9), 10),
        };
        var g = WoHourlyRules.Build(cells, Steps, WoHourlyRules.Unit.Day);
        Assert.Equal(["11-24", "11-25", "┊", "11-29"], g.Columns.Select(c => c.Label));
    }

    [Fact]
    public void 라인_미정_단계는_같은_공정_실적을_받고_단계에_없는_공정은_뒤에()
    {
        var cells = new[]
        {
            C("PNT", "LINE-PNT-02", D.AddHours(9), 12, def: 2),
            C("QC", null, D.AddHours(10), 0, def: 1),
        };
        var g = WoHourlyRules.Build(cells, Steps);
        Assert.Equal(4, g.Rows.Count);
        Assert.Equal("LINE-PNT-02", g.Rows[2].LineId);
        Assert.Equal(3, g.Rows[2].StepSeq);
        Assert.Equal(2, g.Rows[2].Defect);
        Assert.Null(g.Rows[3].StepSeq);
        Assert.Equal("QC", g.Rows[3].ProcessCode);
    }

    // ── 2단계: 계획 대비 실적 ──

    [Fact]
    public void 슬롯은_정시마다_겹친_분만큼_나누고_합은_계획과_같다()
    {
        // 08:30 ~ 10:15 (105분) 에 210개 → 08시 60, 09시 120, 10시 30
        var parts = WoHourlyRules.SpreadSlot(D, 8 * 60 + 30, 10 * 60 + 15, 210);
        Assert.Equal([D.AddHours(8), D.AddHours(9), D.AddHours(10)], parts.Select(p => p.Hour));
        Assert.Equal([60m, 120m, 30m], parts.Select(p => p.Qty));

        // 나누어떨어지지 않아도 합은 계획 수량
        var odd = WoHourlyRules.SpreadSlot(D, 0, 180, 100);
        Assert.Equal(100m, odd.Sum(p => p.Qty));

        // 길이 0 슬롯(APS 형제 품번)은 그 시각의 시간에 전부
        var zero = Assert.Single(WoHourlyRules.SpreadSlot(D, 22 * 60 + 40, 22 * 60 + 40, 15));
        Assert.Equal((D.AddHours(22), 15m), zero);
        Assert.Empty(WoHourlyRules.SpreadSlot(D, 0, 60, 0));
    }

    [Fact]
    public void 계획과_실적은_같은_칸에_모이고_실적_범위는_계획을_넣지_않는다()
    {
        var cells = new[]
        {
            C("INJ", "LINE-INJ-06", D.AddHours(8), 10),
            new WorkOrderRepository.WoHourCell("INJ", "LINE-INJ-06", D.AddHours(8), 0, 0, 0, null, null, 12),
            new WorkOrderRepository.WoHourCell("INJ", "LINE-INJ-06", D.AddHours(9), 0, 0, 0, null, null, 12),   // 계획만 있는 시간도 열
        };
        var g = WoHourlyRules.Build(cells, Steps);
        Assert.Equal(["08", "09"], g.Columns.Select(c => c.Label));
        var row = g.Rows[0];
        Assert.Equal(new WoHourlyRules.Cell(10, 0, 1, 12), row.Cells[g.Columns[0].Key]);
        Assert.Equal(24, row.Plan);
        Assert.Equal(D.AddHours(9), row.To);       // 실적 범위는 08시뿐
        Assert.True(g.HasPlan);
        Assert.Equal(10, g.MaxCell);
    }

    [Fact]
    public void 미달은_끝난_구간에서_양품이_계획보다_적을_때만()
    {
        var col = new WoHourlyRules.Column("H", D.AddHours(8), D.AddHours(9), "", "08", false);
        Assert.True(WoHourlyRules.IsShort(new(10, 0, 1, 12), col, D.AddHours(10)));
        Assert.False(WoHourlyRules.IsShort(new(10, 0, 1, 12), col, D.AddHours(8.5)));   // 진행 중
        Assert.False(WoHourlyRules.IsShort(new(12, 0, 1, 11.6m), col, D.AddHours(10))); // 계획 반올림 12 이상
        Assert.False(WoHourlyRules.IsShort(new(10, 0, 1, 0), col, D.AddHours(10)));     // 계획 없음
        Assert.True(WoHourlyRules.IsShort(new(0, 0, 0, 5), col, D.AddHours(10)));         // 계획만 있고 실적 0
    }

    [Fact]
    public void 강도는_가장_많은_칸_대비()
    {
        Assert.Equal(0, WoHourlyRules.Intensity(0, 20));
        Assert.Equal(1, WoHourlyRules.Intensity(20, 20));
        Assert.InRange(WoHourlyRules.Intensity(1, 20), 0.18, 0.3);
    }
}
