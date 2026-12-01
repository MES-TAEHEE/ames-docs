using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

/// <summary>운영용 UOM 환산(11-30) — 같은 기준 단위로 이어지는 단위끼리만 바뀐다(운영 DB MD_Uom 과 같은 구성).</summary>
public class UomConversionTests
{
    static MasterDataRepository.UomRow U(string code, string cat, bool isBase, string? baseUom, decimal? factor)
        => new(code, code, cat, isBase, baseUom, factor, null, null, true, null, null, null, null, false);

    static readonly UomConversion Conv = new([
        U("G", "WEIGHT", true, "G", 1), U("KG", "WEIGHT", false, "G", 1000), U("LB", "WEIGHT", true, null, 1),
        U("M", "LENGTH", true, null, 1), U("FT", "LENGTH", false, null, 0.3048m),
        U("EA", "QTY", true, "EA", 1), U("SHT", "QTY", true, "SHT", 1), U("SH", "QTY", false, null, 1),
    ]);

    [Fact]
    public void Gram_and_kilogram_convert_both_ways()
    {
        Assert.True(Conv.CanConvert("G", "KG"));
        Assert.True(Conv.CanConvert("kg", "g"));
        Assert.Equal(1500m, Conv.Convert(1.5m, "KG", "G"));
        Assert.Equal(0.25m, Conv.Convert(250m, "G", "KG"));
        Assert.Equal(0.00325m, Conv.ConvertPrice(3.25m, "KG", "G"));
        Assert.Equal(3.25m, Conv.ConvertPrice(0.00325m, "G", "KG"));
    }

    [Theory]
    [InlineData("G", "LB")]    // 같은 무게 분류여도 기준 단위가 다르면 바꾸지 않는다
    [InlineData("G", "EA")]
    [InlineData("EA", "SHT")]  // 수량 분류는 기준이 여럿 — 서로 바꾸지 않는다
    [InlineData("SH", "EA")]   // 기준을 정할 수 없는 단위
    [InlineData("KG", "XX")]   // 마스터에 없는 단위
    public void Incompatible_units_do_not_convert(string from, string to)
    {
        Assert.False(Conv.CanConvert(from, to));
        Assert.Throws<InvalidOperationException>(() => Conv.Factor(from, to));
    }

    [Fact]
    public void Single_base_in_category_is_used_when_base_uom_is_blank()
    {
        Assert.True(Conv.CanConvert("FT", "M"));
        Assert.Equal(3.048m, Conv.Convert(10m, "FT", "M"));
    }

    [Fact]
    public void Same_code_is_always_compatible_and_operational_falls_back_to_default()
    {
        Assert.True(Conv.CanConvert("XX", "xx"));
        Assert.Equal("KG", Conv.Operational("G", "KG"));
        Assert.Equal("G", Conv.Operational("G", null));
        Assert.Equal("G", Conv.Operational("G", "EA"));   // 호환되지 않는 운영 단위는 무시
        Assert.Equal(["G", "KG"], Conv.CompatibleWith("G", ["EA", "G", "KG", "LB"]));
    }

    // 품목 저장 — 운영용 UOM 은 기본 UOM 과 호환될 때만 저장되고, 수정에서 null 이면 그대로, "" 면 지운다(AMES_DEV, MD_Uom G·KG 기준)
    [Fact]
    public void Item_operational_unit_must_convert_from_the_default_unit()
    {
        var f = AmesDevDb.TryFactory();
        if (f is null) return;
        var md = new MasterDataRepository(f);
        const string no = "TST-OPERUOM-1";
        AmesDevDb.Exec(f, "DELETE dbo.MD_Item WHERE ItemNo=@N", ("@N", no));
        try
        {
            md.InsertItem(no, "Oper UOM test", "MATERIAL", "RESIN", false, null, "G", null, null, null, null, null, null, null, null,
                null, null, false, true, "TEST", operUom: "KG");
            Assert.Equal("KG", md.ListItems(no).Single(i => i.ItemNo == no).OperUOM);
            Assert.Equal("KG", md.ListItemOperUoms()[no]);
            Assert.Throws<ArgumentException>(() => md.UpdateItem(no, "Oper UOM test", "MATERIAL", "RESIN", false, null, "G", null, null, null, null,
                null, null, null, null, null, null, false, true, "TEST", operUom: "EA"));
            md.UpdateItem(no, "Oper UOM test 2", "MATERIAL", "RESIN", false, null, "G", null, null, null, null, null, null, null, null,
                null, null, false, true, "TEST");
            Assert.Equal("KG", md.ListItems(no).Single(i => i.ItemNo == no).OperUOM);
            md.UpdateItem(no, "Oper UOM test 2", "MATERIAL", "RESIN", false, null, "G", null, null, null, null, null, null, null, null,
                null, null, false, true, "TEST", operUom: "");
            Assert.Null(md.ListItems(no).Single(i => i.ItemNo == no).OperUOM);
        }
        finally { AmesDevDb.Exec(f, "DELETE dbo.MD_Item WHERE ItemNo=@N", ("@N", no)); }
    }
}
