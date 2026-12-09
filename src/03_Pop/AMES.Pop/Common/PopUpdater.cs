using AMES.Updater;

namespace AMES.Pop.Common;

/// <summary>POP 자동 업데이트 — Program 이 시작하고, 로그인 화면이 한가할 때 적용한다(작업 중에는 건드리지 않는다).</summary>
internal static class PopUpdater
{
    private static readonly Lazy<AppUpdater> _instance =
        new(() => new AppUpdater(AppConfig.Current.Update, msg => PopLog.Append("update", "Update", msg)));

    public static AppUpdater Current => _instance.Value;

    public static void Start() => Current.Start();

    /// <summary>로그인 화면이 열렸을 때 — 받아 둔 새 버전이 있으면 적용하고 재시작한다(작업자 없음).</summary>
    public static void ApplyIfPending()
    {
        try { Current.ApplyIfPending(); }
        catch (Exception ex) { PopLog.Append("update", "Update", $"apply failed: {ex.Message}"); }
    }
}
