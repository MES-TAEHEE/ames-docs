using System.Text.Json;

namespace AMES.Pop.Common;

/// <summary>
/// 이 터미널의 화면 설정(설정 창에서 바꾼다) — 지금은 화면 모양(일반 / 입체) 하나이며 모든 화면에 적용된다.
/// 새 설정 항목은 Data 에 속성을 더하고 같은 방식의 프로퍼티를 만든다.
/// DB 를 쓰지 않는다(DB 가 끊겨도 같은 모양으로 떠야 한다). 오프라인 사본과 같은 폴더(OfflineStore.Dir,
/// 기본 %LocalAppData%\AMES\Pop)의 pop-prefs.json 평문 파일 — 민감 정보가 아니라 DPAPI 로 묶지 않는다.
/// 파일이 없거나 깨졌으면 기본값(일반)으로 시작하고, 저장 실패는 로그만 남긴다(화면을 막지 않는다).
/// </summary>
internal static class PopPrefs
{
    public const string StylePlain = "plain";
    public const string StyleNeu   = "neu";

    private const string FileName = "pop-prefs.json";
    private static readonly object Gate = new();
    private static Data? _data;

    private sealed class Data
    {
        public string? ScreenStyle { get; set; }
        /// <summary>12-03 형식(로그인 화면만) — 읽기만 하고, 다음 저장부터 빠진다.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? LoginStyle { get; set; }
    }

    /// <summary>설정이 바뀌면 알린다 — 화면 틀이 다시 그리는 데 쓴다.</summary>
    public static event Action? Changed;

    /// <summary>화면 모양 — "plain"(기본, 종전 모양) 또는 "neu"(입체, 뉴모피즘).</summary>
    public static string ScreenStyle
    {
        get { lock (Gate) return Normalize(Current.ScreenStyle ?? Current.LoginStyle); }
        set
        {
            lock (Gate)
            {
                var v = Normalize(value);
                if (Normalize(Current.ScreenStyle ?? Current.LoginStyle) == v) return;
                Current.ScreenStyle = v;
                Current.LoginStyle  = null;
                Save(Current);
            }
            Changed?.Invoke();
        }
    }

    public static bool IsNeu => ScreenStyle == StyleNeu;

    private static string Normalize(string? v) => v == StyleNeu ? StyleNeu : StylePlain;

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
