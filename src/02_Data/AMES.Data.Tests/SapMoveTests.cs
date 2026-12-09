using AMES.Data.Services.SapIf;
using Xunit;

namespace AMES.Data.Tests;

/// <summary>IF-T06 재고 이동 송신(12-09) — 이동 한 건이 T06 헤더·라인(EOS_IF 컬럼 길이 안)으로 만들어지는지.</summary>
public class SapMoveTests
{
    static SapOutCollector.Mv Mv(string from, string to = "MA01A1F3") =>
        new(63476, "21343A0-P8DH", 120000m, new DateTime(2026, 12, 9, 12, 42, 6), from, to, "UIT-V0001-20261207-0012", "EMP-d77b");

    [Fact]
    public void Unassigned_to_location_is_PUTAWAY_with_NONE_from()
    {
        var (h, l) = SapOutCollector.BuildMove(Mv("(unassigned)"));
        Assert.Equal("M63476", h["MES_TR_NO"]);
        Assert.Equal("PUTAWAY", h["MoveType"]);
        Assert.Equal("NONE", h["FromWhsCode"]);
        Assert.Equal("MA01A1F3", h["ToWhsCode"]);
        Assert.Equal(120000m, l["Qty"]);
        Assert.Equal("NONE", l["FromWhsCode"]);
    }

    [Fact]
    public void Location_to_location_is_RELOCATE_and_codes_fit_8_chars()
    {
        var (h, _) = SapOutCollector.BuildMove(Mv("MA01A1F1", "FA01C1F1X-TOOLONG"));
        Assert.Equal("RELOCATE", h["MoveType"]);
        Assert.Equal("MA01A1F1", h["FromWhsCode"]);
        Assert.True(((string)h["ToWhsCode"]!).Length <= 8);
    }

    [Fact]
    public void Payload_passes_T06_spec()
    {
        var (h, l) = SapOutCollector.BuildMove(Mv("(unassigned)"));
        var p = SapOutPayload.Parse(SapOutSpecs.Find("IF-T06")!, SapOutPayload.ToJson(h, [l]));
        Assert.Single(p.Lines);
    }
}
