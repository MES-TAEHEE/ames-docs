using AMES.Data.Scheduling;
using Xunit;
using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Tests;

public class ShiftClockTests
{
    // 공통 패턴 LP-CMN-001: 07:30~16:30, 16:30~24:00, 00:00~01:30 가동
    static readonly Interval[] Operating = { new(450, 990), new(990, 1440), new(0, 90) };

    [Fact]
    public void Non_operating_is_the_merged_complement()
        => Assert.Equal(new[] { new Interval(90, 450) }, ShiftClock.NonOperating(Operating));

    [Fact]
    public void Interval_across_midnight_is_one_piece()
    {
        var off = ShiftClock.NonOperating(new[] { new Interval(360, 720), new Interval(780, 1320) });
        Assert.Equal(new[] { new Interval(720, 780), new Interval(1320, 360) }, off);
        Assert.Equal(new Interval(1320, 360), ShiftClock.At(off, 60).Current);
        Assert.Equal(new Interval(720, 780), ShiftClock.At(off, 60).Next);
    }

    [Fact]
    public void Operating_now_reports_only_the_next_stop()
    {
        var (current, next) = ShiftClock.At(ShiftClock.NonOperating(Operating), 600);
        Assert.Null(current);
        Assert.Equal(new Interval(90, 450), next);
    }
}
