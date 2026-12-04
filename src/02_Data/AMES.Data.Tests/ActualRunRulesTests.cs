using AMES.Data.Services;
using Xunit;
using static AMES.Data.Scheduling.SlotPacker;

namespace AMES.Data.Tests;

public class ActualRunRulesTests
{
    static readonly DateTime D = new(2026, 12, 4, 3, 0, 0);

    [Fact]
    public void Gaps_longer_than_threshold_split_runs()
    {
        var runs = ActualRunRules.Runs(new[] { D.AddMinutes(30), D, D.AddMinutes(5), D.AddMinutes(15) }, TimeSpan.FromMinutes(10));
        Assert.Equal(new[] { new ActualRunRules.Run(D, D.AddMinutes(15), 3), new ActualRunRules.Run(D.AddMinutes(30), D.AddMinutes(30), 1) }, runs);
    }

    [Fact]
    public void Counts_minutes_run_outside_operating_bands()
        => Assert.Equal(30, ActualRunRules.OutsideOperatingMin(D.Date.AddHours(1), D.Date.AddHours(2), new[] { new Interval(0, 90) }));
}
