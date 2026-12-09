namespace AMES.Updater;

/// <summary>
/// 설치형(Velopack) 실행 여부와 PC별 데이터 폴더.
/// 설치형은 업데이트 때 <c>%LocalAppData%\{앱}\current</c> 폴더(= 실행 파일 옆)가 통째로 바뀌므로,
/// 로그·라벨·PC별 설정은 그 밖의 <c>%LocalAppData%\AMES\{앱}</c> 에 둔다. 개발 실행(dotnet run)은 예전처럼 실행 폴더를 쓴다.
/// </summary>
public static class AppPaths
{
    /// <summary>Velopack 이 설치한 앱인지 — 실행 폴더의 부모에 Update.exe 가 있다.</summary>
    public static bool IsInstalled { get; } = DetectInstalled(AppContext.BaseDirectory);

    public static bool DetectInstalled(string baseDirectory)
    {
        try
        {
            var parent = Directory.GetParent(baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return parent is not null && File.Exists(Path.Combine(parent.FullName, "Update.exe"));
        }
        catch { return false; }
    }

    /// <summary>PC별 데이터 폴더(설정 덮어쓰기·오프라인 사본 등). 항상 업데이트와 무관한 위치.</summary>
    public static string MachineDir(string app)
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AMES", app);

    /// <summary>로그·출력 파일 기본 폴더 — 설치형이면 MachineDir, 개발 실행이면 실행 폴더.</summary>
    public static string DataDir(string app) => IsInstalled ? MachineDir(app) : AppContext.BaseDirectory;

    /// <summary>PC별 설정 덮어쓰기 파일 — appsettings.json 위에 겹쳐 읽는다(없으면 무시). 업데이트로 지워지지 않는다.</summary>
    public static string LocalSettingsFile(string app) => Path.Combine(MachineDir(app), "appsettings.local.json");
}
