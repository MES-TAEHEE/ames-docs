using AMES.Data.Services;
using Xunit;
using static AMES.Data.Services.MrpTimeline;

namespace AMES.Data.Tests;

/// <summary>
/// PP-005 MRP 기간별 현황(11-27): 칸 나누기(일·주 월요일·월 1일), 예상 재고는 오늘에서 출발,
/// 지연분은 오늘 칸, 지난 칸은 입고 실적만, 오늘 뒤에서 시작하면 앞부분을 기초에, 마지막 칸 뒤는 「이후」.
/// </summary>
public class MrpTimelineTests
{
    static readonly DateTime Today = new(2026, 11, 27);   // 금요일

    static Event E(DateTime? d, decimal q) => new(d, q);
    static DateTime T(int addDays) => Today.AddDays(addDays);

    static ItemRow Run(IReadOnlyList<Bucket> b, decimal stock, Event[]? req = null, Event[]? inc = null, Event[]? rcv = null)
        => Build(new ItemInput("RM-1", stock, req ?? [], inc ?? [], rcv ?? []), b, Today);

    [Fact]
    public void Week_buckets_start_on_monday_and_month_on_first()
    {
        var w = Buckets(Today, Grain.Week, 2);
        Assert.Equal(new DateTime(2026, 11, 23), w[0].Start);   // 월요일
        Assert.Equal(new DateTime(2026, 11, 30), w[0].End);
        Assert.Equal(new DateTime(2026, 12, 7), w[1].End);

        var m = Buckets(Today, Grain.Month, 2);
        Assert.Equal(new DateTime(2026, 11, 1), m[0].Start);
        Assert.Equal(new DateTime(2027, 1, 1), m[1].End);

        Assert.Equal(MaxBuckets, Buckets(Today, Grain.Day, 999).Count);
        Assert.Single(Buckets(Today, Grain.Day, 0));
    }

    [Fact]
    public void Projected_stock_rolls_forward_from_today()
    {
        var b = Buckets(Today, Grain.Day, 3);
        var r = Run(b, 100, req: [E(T(0), 30), E(T(2), 100)], inc: [E(T(1), 20)]);
        Assert.Equal([70m, 90m, -10m], r.Cells.Select(c => c.Projected!.Value));
        Assert.Equal(T(2), r.FirstShortStart);
        Assert.True(r.IsShort);
    }

    [Fact]
    public void Overdue_and_undated_events_fall_into_today_bucket()
    {
        var b = Buckets(T(-2), Grain.Day, 4);    // 이틀 전 ~ 내일
        var r = Run(b, 50, req: [E(T(-5), 10), E(null, 5)], inc: [E(T(-1), 7)]);
        Assert.Equal(10m, r.OverdueRequired);    // 날짜 없음은 지연이 아니다
        Assert.Equal(7m, r.OverdueIncoming);
        Assert.Null(r.Cells[0].Required);        // 지난 칸은 비운다
        Assert.Null(r.Cells[1].Projected);
        Assert.Equal(15m, r.Cells[2].Required);  // 오늘 칸 = 지연 10 + 날짜 없음 5
        Assert.Equal(7m, r.Cells[2].Incoming);
        Assert.Equal(42m, r.Cells[2].Projected);
        Assert.Equal(42m, r.Cells[3].Projected);
    }

    [Fact]
    public void Received_counts_only_inside_each_bucket_including_past()
    {
        var b = Buckets(T(-6), Grain.Week, 2);   // 지난주(11-16~) · 이번 주(11-23~)
        var r = Run(b, 0, rcv: [E(T(-10), 5), E(T(-1), 8), E(T(0), -2), E(T(-30), 99)]);
        Assert.Equal(5m, r.Cells[0].Received);
        Assert.Equal(6m, r.Cells[1].Received);   // 입고 8 − 취소 2
        Assert.Equal(11m, r.TotalReceived);
    }

    [Fact]
    public void Future_range_puts_the_gap_into_opening_and_tail_into_after()
    {
        var b = Buckets(T(5), Grain.Day, 2);     // 12-02 ~ 12-03
        var r = Run(b, 100, req: [E(T(1), 40), E(T(5), 10), E(T(20), 70)], inc: [E(T(3), 5), E(T(30), 9)]);
        Assert.Equal(55m, r.Cells[0].Projected); // 100 − 40 + 5 − 10
        Assert.Equal(55m, r.Cells[1].Projected);
        Assert.Equal(70m, r.AfterRequired);
        Assert.Equal(9m, r.AfterIncoming);
        Assert.False(r.IsShort);                 // 부족 시작은 보이는 칸 안에서만
    }

    [Fact]
    public void Roll_groups_days_into_month_and_monday_weeks_clipped_at_month_end()
    {
        var days = Buckets(new DateTime(2026, 11, 26), Grain.Day, 8);   // 11-26(목) ~ 12-03(목)
        var r = Run(days, 100, req: [E(T(1), 30), E(T(4), 100)], inc: [E(T(5), 50)], rcv: [E(T(-1), 7)]);
        var tree = Roll(r, days);

        Assert.Equal(Level.Total, tree.Level);
        Assert.Equal(2, tree.Children.Count);                           // 11월 · 12월
        var nov = tree.Children[0];
        Assert.Equal(new DateTime(2026, 11, 1), new DateTime(nov.Start.Year, nov.Start.Month, 1));
        Assert.Equal(2, nov.Children.Count);                            // 11-23 주(26~29 잘림) · 11-30 주(30 하루)
        Assert.Equal(new DateTime(2026, 11, 26), nov.Children[0].Start);
        Assert.Equal(new DateTime(2026, 11, 30), nov.Children[1].Start);
        Assert.Equal(new DateTime(2026, 12, 1), nov.Children[1].End);
        Assert.Single(tree.Children[1].Children);                       // 12월 1~3일은 11-30 주의 잘린 나머지 한 묶음
        Assert.Equal(new DateTime(2026, 12, 1), tree.Children[1].Children[0].Start);

        // 재고 = 기간 시작 재고(오늘이 든 기간은 현재 재고), 필요 = 기간 소요, 부족 = 기간 중 최저 예상 재고의 모자람
        Assert.Equal(100m, tree.Opening);
        Assert.Equal(130m, tree.Required);
        Assert.Equal(50m, tree.Incoming);
        Assert.Equal(7m, tree.Received);
        Assert.Equal(20m, tree.Closing);                                 // 100 − 30 − 100 + 50
        Assert.Equal(30m, tree.Shortage);                                // 12-01 에 −30 까지 내려감
        Assert.Equal(new DateTime(2026, 11, 26), nov.Children[0].Children[0].Start);
        Assert.Null(nov.Children[0].Children[0].Opening);               // 어제 — 입고 실적만
        Assert.Equal(7m, nov.Children[0].Children[0].Received);
        Assert.Equal(0m, nov.Shortage);                                  // 11월에는 모자라지 않음
        Assert.Equal(70m, nov.Closing);
        var dec = tree.Children[1];
        Assert.Equal(70m, dec.Opening);
        Assert.Equal(30m, dec.Shortage);
        Assert.True(dec.IsShort);
    }

    [Fact]
    public void Fully_past_range_shows_receipts_only()
    {
        var b = Buckets(T(-10), Grain.Day, 3);
        var r = Run(b, 10, req: [E(T(1), 4)], rcv: [E(T(-9), 3)]);
        Assert.All(r.Cells, c => { Assert.Null(c.Required); Assert.Null(c.Projected); });
        Assert.Equal(3m, r.Cells[1].Received);
        Assert.Equal(4m, r.AfterRequired);
        Assert.Null(r.FirstShortStart);
    }
}
