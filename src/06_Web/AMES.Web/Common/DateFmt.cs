using System.Globalization;

namespace AMES.Web;

/// <summary>
/// UI 언어에 따른 날짜 표시 포맷 — 한국어 = ISO(yyyy-MM-dd), 영어 = 미국식(MM/dd/yyyy), 스페인어 = 일/월(dd/MM/yyyy).
/// 화면에 보이는 날짜는 **항상 연도를 넣는다**(10-10 사용자 결정 — 연말·연초나 지난해 기록이 섞이면 "12-28" 만으로는 어느 해인지 모른다).
/// 표시 전용 — 저장·파싱·CSV/엑셀 내보내기·감사 키·인쇄 문서처럼 값이 그대로 쓰이는 곳에는 쓰지 않는다(그곳은 ISO 고정).
/// </summary>
public static class DateFmt
{
    private static string Lang => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
    private static string Pick(string ko, string en, string es) => Lang switch { "ko" => ko, "es" => es, _ => en };

    public static string Date        => Pick("yyyy-MM-dd",          "MM/dd/yyyy",          "dd/MM/yyyy");
    public static string DateShort   => Pick("yy-MM-dd",            "MM/dd/yy",            "dd/MM/yy");
    public static string DateWeekday => Pick("yyyy-MM-dd ddd",      "MM/dd/yyyy ddd",      "dd/MM/yyyy ddd");
    public static string DateTime    => Pick("yyyy-MM-dd HH:mm",    "MM/dd/yyyy HH:mm",    "dd/MM/yyyy HH:mm");
    public static string DateTimeSec => Pick("yyyy-MM-dd HH:mm:ss", "MM/dd/yyyy HH:mm:ss", "dd/MM/yyyy HH:mm:ss");
    public static string Month       => Pick("yyyy-MM",             "MM/yyyy",             "MM/yyyy");
    public static string MonthShort  => Pick("yy-MM",               "MM/yy",               "MM/yy");

    /// <summary>Radzen FormatString 용 — FormatString="@DateFmt.Fmt(DateFmt.Date)" → "{0:yyyy-MM-dd}"</summary>
    public static string Fmt(string format) => "{0:" + format + "}";

    /// <summary>주 열 머리글 주차 표시(12-02) — "[연중 주차/몇 번째 주W]", 예 [49/1W].
    /// 연중 주차 = 1월 1일이 든 주가 1주, 월요일 시작(고객 계획표와 같게 2026-12-28 = 53, 2027-01-04 = 2). index = 0부터인 열 순번</summary>
    public static string WeekTag(DateTime weekStart, int index) =>
        $"[{CultureInfo.InvariantCulture.Calendar.GetWeekOfYear(weekStart, CalendarWeekRule.FirstDay, DayOfWeek.Monday)}/{index + 1}W]";
    public static string WeekTag(DateOnly weekStart, int index) => WeekTag(weekStart.ToDateTime(TimeOnly.MinValue), index);
}
