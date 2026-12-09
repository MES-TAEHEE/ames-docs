using AMES.Pop.Common;
using AMES.Pop.Forms;

namespace AMES.Pop;

/// <summary>
/// A-MES POP (shop-floor terminal) entry point.
/// Boots a single full-screen WinForms shell (PopBlazorForm) that hosts the
/// Blazor UI. The Blazor router decides whether to show /login or the
/// post-login dashboards based on AppState.Session.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        Velopack.VelopackApp.Build().Run();   // 설치·업데이트 훅 — 반드시 첫 줄(설치형이 아니면 아무 일도 안 한다)
        ApplicationConfiguration.Initialize();
        PopServices.Initialize();        // SQL + repos + auth — used by Blazor pages
        PopUpdater.Start();              // 자동 업데이트(설치형 + Update:Source 설정 시) — 받아 두기만 하고 적용은 로그인 화면에서
        Application.Run(new PopBlazorForm());
    }
}
