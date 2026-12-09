using System.Text;

namespace AMES.InjAgent.Core;

/// <summary>
/// 화면 로그를 날짜별 파일(<c>logs\injagent_yyyyMMdd.log</c>)에도 남긴다 — 현장에서 돌아온 뒤 분석용(12-04).
/// 파일을 못 써도 수집은 멈추지 않는다. 30일이 지난 파일은 지운다.
/// </summary>
public sealed class FileLog
{
    private const int KeepDays = 30;
    private readonly string _dir;
    private readonly object _sync = new();
    private DateTime _day = DateTime.MinValue;

    public FileLog(string dir) => _dir = dir;

    public static FileLog Default { get; } = new(Path.Combine(AMES.Updater.AppPaths.DataDir("InjAgent"), "logs"));   // 설치형은 업데이트로 지워지지 않는 PC별 폴더

    public void Write(string message, DateTime now)
    {
        lock (_sync)
        {
            try
            {
                if (now.Date != _day)
                {
                    Directory.CreateDirectory(_dir);
                    DeleteOld(now.Date);
                    _day = now.Date;
                }
                File.AppendAllText(Path.Combine(_dir, $"injagent_{now:yyyyMMdd}.log"),
                    $"{now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private void DeleteOld(DateTime today)
    {
        foreach (var f in Directory.GetFiles(_dir, "injagent_*.log"))
            if (File.GetLastWriteTime(f) < today.AddDays(-KeepDays))
                File.Delete(f);
    }
}
