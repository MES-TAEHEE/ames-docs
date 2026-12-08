using AMES.InjAgent.Core;
using AMES.InjAgent.Plc;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AMES.InjAgent.Tests;

/// <summary>설비별 Modbus 맵 설정과 워드·바이트 순서 (12-04).</summary>
public class ModbusMapTests
{
    static IConfigurationSection Section(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("M:" + v.Key, v.Value)))
            .Build().GetSection("M");

    [Fact]
    public void Missing_settings_keep_the_original_agent_map()
        => Assert.Equal(ModbusMap.Default, AgentConfig.ParseMap(Section()));

    [Fact]
    public void Settings_override_the_map()
    {
        var map = AgentConfig.ParseMap(Section(("UnitId", "3"), ("InputRegister", "true"), ("ShotAddress", "100"),
            ("MoldAddress", "200"), ("MoldWords", "8"), ("LongWords", "2"), ("WordHighFirst", "true"), ("ByteHighFirst", "True")));

        Assert.Equal(new ModbusMap
        {
            UnitId = 3, InputRegister = true, ShotAddress = 100, MoldAddress = 200,
            MoldWords = 8, LongWords = 2, WordHighFirst = true, ByteHighFirst = true,
        }, map);
    }

    [Theory]
    [InlineData("ShotAddress", "D5000")]
    [InlineData("LongWords", "3")]
    [InlineData("UnitId", "300")]
    [InlineData("MoldWords", "0")]
    [InlineData("WordHighFirst", "yes")]
    public void Wrong_setting_fails_at_start_instead_of_reading_another_address(string key, string value)
        => Assert.Throws<InvalidOperationException>(() => AgentConfig.ParseMap(Section((key, value))));

    [Fact]
    public void High_word_first_and_two_word_long()
    {
        Assert.Equal(123456789L, PlcCodec.ToInt64(new ushort[] { 0x075B, 0xCD15 }, highFirst: true));
        Assert.Equal(123456789L, PlcCodec.ToInt64(new ushort[] { 0xCD15, 0x075B }));
        Assert.Equal(105L,       PlcCodec.ToInt64(new ushort[] { 0, 0, 0, 105 }, highFirst: true));
        Assert.Equal(-1L,        PlcCodec.ToInt64(new ushort[] { 0xFFFF, 0xFFFF }));
        Assert.Equal(230f,       PlcCodec.ToFloat(new ushort[] { 0x4366, 0x0000 }, highFirst: true));
    }

    [Fact]
    public void High_byte_first_ascii()
        => Assert.Equal("LQ2D", PlcCodec.ToAscii(new ushort[] { 0x4C51, 0x3244 }, highFirst: true));
}

public class ModbusMapProfileTests
{
    static IConfigurationSection Section(params (string Key, string Value)[] values)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>("M:" + v.Key, v.Value)))
            .Build().GetSection("M");

    [Fact]
    public void Hicom_profile_matches_the_vendor_map()
    {
        var map = AgentConfig.ParseMap(Section(("MapProfile", "HicomGamma")));

        Assert.Equal((byte)1, map.UnitId);
        Assert.False(map.InputRegister);                    // FC04 미지원
        Assert.Equal((ushort)2, map.LongWords);             // DINT 2워드
        Assert.Equal((ushort)5100, map.MoldLengthAddress);
        Assert.Equal((ushort)5102, map.MoldAddress);
        Assert.Equal(60, map.RequestIntervalMs);
        Assert.False(map.WordHighFirst);
        Assert.False(map.ByteHighFirst);
    }

    [Fact]
    public void Explicit_settings_override_the_profile()
    {
        var map = AgentConfig.ParseMap(Section(("MapProfile", "hicom"), ("ShotAddress", "5318"), ("RequestIntervalMs", "100")));
        Assert.Equal((ushort)5318, map.ShotAddress);
        Assert.Equal(100, map.RequestIntervalMs);
        Assert.Equal((ushort)5102, map.MoldAddress);        // 나머지는 프로필 그대로
    }

    [Theory]
    [InlineData("MapProfile", "Fanuc")]
    [InlineData("RequestIntervalMs", "-1")]
    [InlineData("MoldLengthAddress", "abc")]
    public void Wrong_profile_settings_fail_at_start(string key, string value)
        => Assert.Throws<InvalidOperationException>(() => AgentConfig.ParseMap(Section((key, value))));
}
