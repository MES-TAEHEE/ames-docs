using System.Runtime.CompilerServices;
using System.Text.Json;
using AMES.Api.Auth;
using AMES.Api.Endpoints;
using AMES.Pda.Services;
using Xunit;

namespace AMES.Api.Tests;

public class PdaDeploymentSettingsTests
{
    [Fact]
    public void Only_an_explicit_debug_test_build_can_replace_the_packaged_server_settings()
    {
        var project=System.Xml.Linq.XDocument.Load(Path.Combine(Path.GetDirectoryName(SettingsPath())!,"../../AMES.Pda.csproj"));
        var overrides=project.Descendants("MauiAsset").Where(e=>e.Attribute("Condition")?.Value.Contains("PdaTestSettingsFile")==true).ToList();
        Assert.Equal(2,overrides.Count);
        Assert.All(overrides,e=>Assert.Contains("'$(Configuration)' == 'Debug'",e.Attribute("Condition")!.Value));
        Assert.Contains(overrides,e=>e.Attribute("Remove")?.Value==@"Resources\Raw\pda-settings.json");
        Assert.Contains(overrides,e=>e.Attribute("Include")?.Value=="$(PdaTestSettingsFile)"&&e.Attribute("LogicalName")?.Value=="pda-settings.json");
    }

    [Fact]
    public void Packaged_settings_default_to_production_and_define_both_switch_barcodes()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        var root = json.RootElement;
        var production = root.GetProperty("apiBaseUrl").GetString();
        Assert.Equal("https://desktop-poedibs.tail526f68.ts.net/api", production);
        var servers = root.GetProperty("apiServers").EnumerateArray().ToDictionary(
            server => server.GetProperty("scanCode").GetString()!,
            server => server.GetProperty("url").GetString());
        Assert.Equal(production, servers["AMES-API-PROD"]);
        Assert.Equal("http://127.0.0.1:5211", servers["AMES-API-LOCAL"]);
    }

    [Fact]
    public void Packaged_settings_do_not_assign_a_shared_terminal_production_line_or_shift()
    {
        using var json=JsonDocument.Parse(File.ReadAllText(SettingsPath()));
        Assert.False(json.RootElement.TryGetProperty("lineId",out _));
        Assert.False(json.RootElement.TryGetProperty("shiftCode",out _));
        Assert.False(json.RootElement.TryGetProperty("terminalId",out _));
    }

    [Fact]
    public void Both_login_requests_omit_line_and_shift_and_match_the_api_contract()
    {
        var options=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var pinJson=JsonSerializer.Serialize(new PdaApi.LoginReq("EMP-01","test-only","PDA-01"),options);
        var badgeJson=JsonSerializer.Serialize(new PdaApi.BarcodeLoginReq("test-badge","PDA-01"),options);
        foreach(var text in new[]{pinJson,badgeJson})
        {
            using var json=JsonDocument.Parse(text);
            Assert.False(json.RootElement.TryGetProperty("lineId",out _));
            Assert.False(json.RootElement.TryGetProperty("shiftCode",out _));
        }
        var pin=JsonSerializer.Deserialize<AuthEndpoints.LoginDto>(pinJson,options)!;
        var badge=JsonSerializer.Deserialize<AuthEndpoints.BarcodeLoginDto>(badgeJson,options)!;
        Assert.True(LoginInput.ValidContext(pin.TerminalId,pin.LineId,pin.ShiftCode));
        Assert.True(LoginInput.ValidContext(badge.TerminalId,badge.LineId,badge.ShiftCode));
        Assert.Null(pin.LineId); Assert.Null(pin.ShiftCode);
        Assert.Null(badge.LineId); Assert.Null(badge.ShiftCode);
    }

    private static string SettingsPath([CallerFilePath] string source = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!,
            "../../05_Pda/AMES.Pda/Resources/Raw/pda-settings.json"));
}
