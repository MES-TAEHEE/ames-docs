using AMES.Api.Endpoints;
using Xunit;

namespace AMES.Api.Tests;

public sealed class LocalLabelQuantityTests
{
    [Theory]
    [InlineData("120", "1000", "120000")]
    [InlineData("0.125", "1", "0.125")]
    public void Converts_printed_quantity_to_stock_units(string quantity, string factor, string stockQuantity)
    {
        Assert.True(LocalLabelEndpoints.TryStockQuantity(decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(factor, System.Globalization.CultureInfo.InvariantCulture), out var stock));
        Assert.Equal(decimal.Parse(stockQuantity, System.Globalization.CultureInfo.InvariantCulture), stock);
    }

    [Theory]
    [InlineData("0", "1")]
    [InlineData("1.0001", "1")]
    [InlineData("0.001", "0.0001")]
    [InlineData("1000000000000", "1000")]
    public void Rejects_quantities_that_cannot_be_stored(string quantity, string factor)
        => Assert.False(LocalLabelEndpoints.TryStockQuantity(
            decimal.Parse(quantity, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(factor, System.Globalization.CultureInfo.InvariantCulture), out _));
}
