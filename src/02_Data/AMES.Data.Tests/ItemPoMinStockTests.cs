using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ItemPoMinStockTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(1000000000)]
    [InlineData(0.0000001)]
    public void Invalid_purchase_minimum_is_rejected(decimal quantity)
        =>Assert.Throws<ArgumentOutOfRangeException>(()=>MasterDataRepository.ValidatePoMinStock(quantity));

    [Theory]
    [InlineData(0)]
    [InlineData(12.345678)]
    [InlineData(999999999.999)]
    public void Valid_purchase_minimum_preserves_fractional_quantity(decimal quantity)
        =>MasterDataRepository.ValidatePoMinStock(quantity);

    [Fact]
    public void Excel_keeps_the_purchase_minimum_and_rejects_negative_values()
    {
        var empty=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lookup=new ItemImport.Lookup(empty,empty,new Dictionary<string,IReadOnlySet<string>>(),empty,empty,empty);
        var result=ItemImport.Parse([
            ["ItemNo","ItemName","PoMinStock"],
            ["NEW-1","Material","12.345678"],
            ["NEW-2","Invalid","-1"]],lookup);
        Assert.Equal(12.345678m,Assert.Single(result.New).PoMinStock);
        Assert.Equal("PoMinStock",Assert.Single(result.Problems).Key);
    }
}
