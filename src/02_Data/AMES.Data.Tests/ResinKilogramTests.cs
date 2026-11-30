using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ResinKilogramTests
{
    [Theory]
    [InlineData(977.49,0)]
    [InlineData(977.49,0.45)]
    [InlineData(0.001,0)]
    public void Changing_grams_to_kilograms_preserves_material_consumption(decimal grams,decimal scrap)
    {
        var g=Assert.Single(BackflushRules.Requirements([new("RESIN","MATERIAL",grams,scrap,"G",true)]));
        var kg=Assert.Single(BackflushRules.Requirements([new("RESIN","MATERIAL",grams/1000m,scrap,"KG",true)]));
        Assert.Equal(g.Qty,kg.Qty*1000m);
    }

    [Fact]
    public void FIFO_consumption_preserves_sub_gram_kg_balances()
    {
        var result=BackflushRules.Allocate(0.97749m,[new("TEST-LOT",1.000001m)],0);
        Assert.Equal(0.97749m,Assert.Single(result.Takes).Qty);
        Assert.Equal(0.022511m,1.000001m-result.Takes[0].Qty);
        Assert.Equal(0,result.Shortage);
    }
}
