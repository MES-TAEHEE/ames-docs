using AMES.Data.Scheduling;
using Xunit;
using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Tests;

public class BoardRulesTests
{
    const int Seven = 7 * 60;

    [Fact]
    public void Split_inside_the_calendar_day_is_one_piece() =>
        Assert.Equal([new Interval(600, 720)], BoardRules.SplitAtMidnight(600, 120, Seven));

    [Fact]
    public void Split_over_midnight_gives_two_pieces_on_the_same_production_day() =>
        Assert.Equal([new Interval(1380, 1440), new Interval(0, 120)], BoardRules.SplitAtMidnight(1380, 180, Seven));

    [Fact]
    public void Split_stops_at_the_day_start()
    {
        Assert.Equal([new Interval(360, 420)], BoardRules.SplitAtMidnight(360, 60, Seven));
        Assert.Null(BoardRules.SplitAtMidnight(360, 61, Seven));
        Assert.Null(BoardRules.SplitAtMidnight(1380, 481, Seven));
        Assert.Equal(480, BoardRules.MaxDuration(1380, Seven));
    }

    [Fact]
    public void Split_quantity_keeps_the_total()
    {
        var pieces = new Interval[] { new(1380, 1440), new(0, 120) };
        Assert.Equal([33m, 67m], BoardRules.SplitQty(100m, pieces));
        Assert.Equal([0.5m, 1.0m], BoardRules.SplitQty(1.5m, pieces));
        Assert.Equal([100m], BoardRules.SplitQty(100m, [new Interval(0, 60)]));
    }

    [Fact]
    public void Production_date_is_yesterday_before_the_day_start()
    {
        var d = new DateTime(2026, 12, 4);
        Assert.Equal(d.AddDays(-1), BoardRules.ProductionDate(d.AddHours(6).AddMinutes(59), Seven));
        Assert.Equal(d, BoardRules.ProductionDate(d.AddHours(7), Seven));
        Assert.Equal(d, BoardRules.ProductionDate(d.AddMinutes(1), 0));
    }

    [Fact]
    public void Suggested_start_moves_to_now_only_while_now_is_inside_the_band()
    {
        var night = new Interval(0, 360);
        Assert.Equal(135, BoardRules.SuggestStart(night, 0, 131, Seven));
        Assert.Equal(0, BoardRules.SuggestStart(night, 0, 23 * 60, Seven));   // 전날 저녁 — 새벽 밴드는 아직 앞
        Assert.Equal(180, BoardRules.SuggestStart(night, 180, 131, Seven));   // 앞 작업 끝이 지금보다 뒤
    }

    [Fact]
    public void Minutes_inside_counts_only_the_overlap()
    {
        var bands = new Interval[] { new(420, 720), new(780, 900) };
        Assert.Equal(60, BoardRules.MinutesInside(bands, 690, 810));
        Assert.False(BoardRules.WithinOne(bands, 690, 810));
        Assert.True(BoardRules.WithinOne(bands, 780, 900));
    }
}
