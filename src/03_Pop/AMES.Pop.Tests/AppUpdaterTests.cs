using AMES.Updater;
using Xunit;

namespace AMES.Pop.Tests;

public class AppUpdaterTests
{
    [Fact]
    public void Updater_is_off_without_source()
    {
        using var u = new AppUpdater(new AppUpdateSettings(null));
        Assert.False(u.Enabled);
        Assert.False(u.HasPending);
        Assert.False(u.ApplyIfPending());          // 설정이 없으면 아무 일도 하지 않는다 — 생산에 영향 없음
        Assert.False(u.ApplyIfDue(DateTime.Now));
    }

    [Fact]
    public void Updater_is_off_when_not_installed_even_with_source()
    {
        // 개발 실행(dotnet run / 테스트)은 설치형이 아니다 — 서버 주소가 있어도 동작하지 않는다
        using var u = new AppUpdater(new AppUpdateSettings(@"\\server\share\updates"));
        Assert.False(u.Enabled);
        Assert.Equal("dev", u.CurrentVersion);
    }

    [Fact]
    public void Installed_layout_is_detected_by_update_exe_in_parent_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "ames-upd-" + Guid.NewGuid().ToString("N"));
        var current = Path.Combine(root, "current");
        Directory.CreateDirectory(current);
        try
        {
            Assert.False(AppPaths.DetectInstalled(current + Path.DirectorySeparatorChar));
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            Assert.True(AppPaths.DetectInstalled(current + Path.DirectorySeparatorChar));
            Assert.True(AppPaths.DetectInstalled(current));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Machine_files_live_outside_the_replaced_app_folder()
    {
        var dir = AppPaths.MachineDir("Pop");
        Assert.EndsWith(Path.Combine("AMES", "Pop"), dir);
        Assert.Equal(Path.Combine(dir, "appsettings.local.json"), AppPaths.LocalSettingsFile("Pop"));
    }
}
