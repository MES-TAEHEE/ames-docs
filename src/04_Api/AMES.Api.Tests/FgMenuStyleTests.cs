using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Xunit;

namespace AMES.Api.Tests;

public sealed class FgMenuStyleTests
{
    [Fact]
    public void Finished_goods_menu_uses_the_shared_single_column_navigation()
    {
        var css = Read("src/05_Pda/AMES.Pda/wwwroot/css/pda-theme.css");
        var page = Read("src/05_Pda/AMES.Pda/Components/Pages/Fg/FgHome.razor");
        Assert.Contains("wh-home-shell fg-home-shell", page);
        Assert.Matches(@"\.wh-home-shell \.wh-home-grid\s*\{\s*grid-template-columns: minmax\(0, 1fr\)", css);
        Assert.Equal(7, Regex.Matches(page, "Icon=\"chevron_right\"").Count);
    }

    [Fact]
    public void Finished_goods_menu_keeps_inventory_and_defect_access()
    {
        var page = Read("src/05_Pda/AMES.Pda/Components/Pages/Fg/FgHome.razor");
        foreach (var route in new[] { "/fg/inventory", "/fg/01", "/fg/04", "/fg/06", "/fg/05", "/fg/history", "/fg/defect" })
            Assert.Contains($"Nav.NavigateTo(\"{route}\")", page);
        Assert.Contains("@if (_canRegisterDefect)", page);
        Assert.DoesNotContain("/fg/pallet-return", page);
    }

    static string Read(string path, [CallerFilePath] string file = "")
        => File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../../..", path)));
}
