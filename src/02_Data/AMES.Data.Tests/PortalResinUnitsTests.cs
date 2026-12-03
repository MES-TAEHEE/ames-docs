using AMES.Web.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class PortalResinUnitsTests
{
    readonly PortalResinUnits _units = new(["RESIN-1"]);

    [Fact]
    public void ResinPackingQuantityRoundTripsWithoutRounding()
    {
        var factor = _units.Factor("resin-1", " g ");
        Assert.Equal("KG", _units.Unit("RESIN-1", " g "));
        var displayQuantity = PackingUnitQuantity.FromCount(2, 100.5m * factor, 500m * factor);
        Assert.Equal(0.201m, displayQuantity);
        Assert.True(PortalResinUnits.IsValidDeliveryQuantity(displayQuantity, "KG", factor));
        Assert.Equal(201m, displayQuantity / factor);
        Assert.False(PortalResinUnits.IsValidDeliveryQuantity(0.0000001m, "KG", factor));
    }

    [Theory]
    [InlineData("RESIN-1", "KG")]
    [InlineData("RESIN-1", "FT")]
    [InlineData("OTHER-1", "G")]
    public void StoredKgAndUnrelatedUnitsAreNotConverted(string item, string unit)
    {
        Assert.Equal(unit, _units.Unit(item, unit));
        Assert.Equal(1m, _units.Factor(item, unit));
    }
}
