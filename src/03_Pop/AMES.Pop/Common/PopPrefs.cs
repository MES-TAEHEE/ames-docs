using System.Text.Json;

namespace AMES.Pop.Common;

/// <summary>
/// 이 터미널의 화면 선호(12-03) — 지금은 로그인 화면 모양(일반 / 뉴모피즘) 하나.
/// DB 를 쓰지 않는다(DB 가 끊겨도 같은 모양으로 떠야 한다). 오프라인 사본과 같은 폴더(OfflineStore.Dir,
/// 기본 %LocalAppData%\AMES\Pop)의 pop-prefs.json 평문 파일 — 민감 정보가 아니라 DPAPI 로 묶지 않는다.
/// 파일이 없거나 깨졌으면 기본값(일반)으로 시작하고, 저장 실패는 로그만 남긴다(화면을 막지 않는다).
/// </summary>
internal static class PopPrefs
{
    public const string LoginPlain = "plain";
    public const string LoginNeu   = "neu";

    private const string FileName = "pop-prefs.json";
    private static readonly object Gate = new();
    private static Data? _data;

    private sealed class Data
    {
        public string LoginStyle { get; set; } = LoginPlain;
    }

    /// <summary>로그인 화면 모양 — "plain"(기본, 종전 모양) 또는 "neu"(뉴모피즘).</summary>
    public static string LoginStyle
    {
        get { lock (Gate) return Normalize(Current.LoginStyle); }
        set
        {
            lock (Gate)
            {
                var v = Normalize(value);
                if (Current.LoginStyle == v) return;
                Current.LoginStyle = v;
                Save(Current);
            }
        }
    }

    public static bool IsLoginNeu => LoginStyle == LoginNeu;

    private static string Normalize(string? v) => v == LoginNeu ? LoginNeu : LoginPlain;

    private static Data Current => _data ??= Load();

    private static Data Load()
    {
        try
        {
            var path = AMES.Pop.Services.OfflineStore.PathOf(FileName);
            if (!File.Exists(path)) return new Data();
            return JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new Data();
        }
        catch (Exception ex)
        {
            LogSafe($"load failed: {ex.Message}");
            return new Data();
        }
    }

    // 임시 파일에 쓰고 바꿔치기 — 쓰는 도중 꺼져도 이전 파일이 남는다(OfflineStore 와 같은 방식)
    private static void Save(Data d)
    {
        try
        {
            Directory.CreateDirectory(AMES.Pop.Services.OfflineStore.Dir);
            var path = AMES.Pop.Services.OfflineStore.PathOf(FileName);
            var tmp  = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(d));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            LogSafe($"save failed: {ex.Message}");
        }
    }

    private static void LogSafe(string msg)
    {
        try { PopLog.Append("prefs", "PopPrefs", msg); } catch { }
    }
}
