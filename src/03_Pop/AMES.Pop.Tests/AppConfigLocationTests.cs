using AMES.Pop.Common;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AMES.Pop.Tests;

/// <summary>
/// 터미널 고정 위치(설정 PopTerminal:Location, 11-30) — 라인+스테이션이면 둘 다 고정, 라인만이면 스테이션은 고름,
/// 둘 다 없으면 종전대로 둘 다 고름. 스테이션은 라인 안의 코드라 라인 없이 스테이션만 있으면 무시한다.
/// </summary>
public sealed class AppConfigLocationTests
{
    private static AppConfig Make(string? line, string? station)
    {
        var values = new Dictionary<string, string?> { ["ConnectionStrings:AMES"] = "Server=x;Database=y" };
        if (line is not null)    values["PopTerminal:Location:LineID"]      = line;
        if (station is not null) values["PopTerminal:Location:StationCode"] = station;
        return AppConfig.FromRoot(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
    }

    [Fact]
    public void No_location_keeps_both_selectable()
    {
        var cfg = Make(null, null);
        Assert.Null(cfg.FixedLineId);
        Assert.Null(cfg.FixedStationCode);
    }

    [Fact]
    public void Line_and_station_are_both_fixed()
    {
        var cfg = Make(" IMG-01 ", " ST-03 ");
        Assert.Equal("IMG-01", cfg.FixedLineId);
        Assert.Equal("ST-03", cfg.FixedStationCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Line_only_leaves_station_selectable(string? station)
    {
        var cfg = Make("INJ-02", station);
        Assert.Equal("INJ-02", cfg.FixedLineId);
        Assert.Null(cfg.FixedStationCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Station_without_line_is_ignored(string? line)
    {
        var cfg = Make(line, "ST-03");
        Assert.Null(cfg.FixedLineId);
        Assert.Null(cfg.FixedStationCode);
    }
}
