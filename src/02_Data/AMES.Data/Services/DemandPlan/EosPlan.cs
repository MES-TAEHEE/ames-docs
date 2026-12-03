using System.Globalization;
using System.Text.Json;
using AMES.Data.Repositories;
using AMES.Data.Services.PoSync;
using AMES.Data.Services.Srm;

namespace AMES.Data.Services.DemandPlan;

/// <summary>
/// EOS 계획 조회 API(SIS.EOS_GET_PLAN — Georgia, 12-01) 응답 한 행. 프로퍼티명은 응답 컬럼명 그대로.
/// 품번마다 주(WEEK_NO 0~) 한 행씩 오고 <c>WEEK_START_DATE</c>(월요일)·<c>PLAN_QTY</c> 가 그 주의 계획량이다.
/// </summary>
public sealed record EosPlanRow(
    string?  PLAN_DATE,
    decimal? PLAN_SEQ,
    string?  VENDOR_CODE,
    string?  PART_NO,
    string?  REQ_TYPE,
    string?  UNIT,
    decimal? BASE_QTY,
    decimal? WEEK_NO,
    string?  WEEK_START_DATE,
    decimal? PLAN_QTY);

/// <summary>
/// EOS 계획 조회 요청 본문·응답 → <see cref="SrmMipResponse"/>(소스 TYPE=EOS). SRM MM30011 과 같은 봉투로 바꿔
/// 그 뒤 매핑(<see cref="SrmMipMapper.Map"/>)·창 교체·모니터 기록은 SRM 과 똑같이 탄다.
/// 주 단위 계획이라 <b>그 주 월요일(WEEK_START_DATE) 하루에 주 계획량 전부</b>를 싣는다 — 창은 첫 주 월요일 ~ 마지막 주 일요일.
/// 같은 협력사·품번에 계획 차수(PLAN_SEQ)가 여러 개면 가장 큰 차수만 쓴다(같은 주가 두 번 더해지지 않게).
/// </summary>
public static class EosPlanMapper
{
    public const string DefaultSql       = "SIS.EOS_GET_PLAN";
    public const string DefaultDateParam = "IN_PLAN_DATE";

    /// <summary>
    /// 요청 본문 — 협력사 코드 하나(IN_VENDCD)와 기준일(yyyy-MM-dd). 기준일 파라미터 이름은 법인마다 다르다:
    /// Georgia SIS.EOS_GET_PLAN = IN_PLAN_DATE(기본), Savannah SIS.EOS_GET_WEEKLY_PLAN = IN_STD_DATE(소스 설명란 DATE_PARAM=, 12-02).
    /// </summary>
    public static string BuildBody(string sql, string vendCd, DateOnly planDate, string? dateParam = null)
    {
        var dp   = string.IsNullOrWhiteSpace(dateParam) ? DefaultDateParam : dateParam.Trim();
        var vend = new KeyValuePair<string, object?>("IN_VENDCD", EosPoMapper.StringParam("IN_VENDCD", vendCd.Trim()));
        var date = new KeyValuePair<string, object?>(dp, EosPoMapper.StringParam(dp, Day(planDate)));
        // 각 법인이 준 규격 순서 그대로 — Georgia: IN_VENDCD → IN_PLAN_DATE, Savannah: IN_STD_DATE → IN_VENDCD
        var first = dp == DefaultDateParam ? new[] { vend, date } : new[] { date, vend };
        return EosPoMapper.QueryBody(sql, new Dictionary<string, object?>(first));
    }

    public static IReadOnlyList<EosPlanRow> ParseRows(string json) => EosPoMapper.ParseRowsOf<EosPlanRow>(json);

    /// <summary>
    /// 우리 협력사 코드 행만 주 → 날짜 칸으로. 응답이 비면 dates 를 기준일 하나로 둔다 — 매핑 0칸이라 DB 를 건드리지 않고 OK 0건.
    /// </summary>
    public static SrmMipResponse ToMip(IEnumerable<EosPlanRow> rows, string vendorCodes, DateOnly planDate)
    {
        var latest = Latest(rows, vendorCodes);

        var cells = new List<(string Part, string? Unit, DateOnly Week, decimal Qty)>();
        foreach (var r in latest)
            if (DateOnly.TryParseExact(r.WEEK_START_DATE?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var w))
                cells.Add(((r.PART_NO ?? "").Trim(), r.UNIT?.Trim(), w, r.PLAN_QTY ?? 0));

        var weeks = cells.Select(c => c.Week).Distinct().Order().ToList();
        if (weeks.Count == 0)
            return new SrmMipResponse
            {
                Success = true, PlanDate = Day(planDate), Dates = new() { ["D0"] = Day(planDate) }, Count = 0, Data = [],
            };

        var key = weeks.Select((w, i) => (w, i)).ToDictionary(x => x.w, x => "D" + x.i);
        var data = cells
            .GroupBy(c => c.Part, StringComparer.OrdinalIgnoreCase)
            .Select(g => new SrmMipRow
            {
                PARTNO = g.First().Part,
                UNIT   = g.Select(c => c.Unit).FirstOrDefault(u => !string.IsNullOrEmpty(u)),
                Extra  = g.GroupBy(c => c.Week).ToDictionary(
                    w => key[w.Key] + "_PR_QTY", w => JsonSerializer.SerializeToElement(w.Sum(c => c.Qty))),
            })
            .ToList();

        return new SrmMipResponse
        {
            Success  = true,
            PlanDate = Day(planDate),
            Dates    = key.ToDictionary(kv => kv.Value, kv => Day(kv.Key)),
            Count    = data.Count,
            Data     = data,
            WindowTo = weeks[^1].AddDays(6),   // 마지막 주 일요일까지 창 교체
        };
    }

    /// <summary>우리 협력사 코드 행 중 협력사·품번별 최신 계획 차수(PLAN_SEQ)만 — 매핑(<see cref="ToMip"/>)과 이력 저장(<see cref="SnapshotCells"/>)이 같은 행을 쓴다.</summary>
    public static List<EosPlanRow> Latest(IEnumerable<EosPlanRow> rows, string vendorCodes)
    {
        var vend = new HashSet<string>(SrmVendorCheck.Split(vendorCodes), StringComparer.OrdinalIgnoreCase);
        return rows.Where(r => r.VENDOR_CODE is not { } v || vend.Contains(v.Trim()))
            .GroupBy(r => ((r.VENDOR_CODE ?? "").Trim().ToUpperInvariant(), (r.PART_NO ?? "").Trim().ToUpperInvariant()))
            .SelectMany(g => { var max = g.Max(r => r.PLAN_SEQ ?? 0); return g.Where(r => (r.PLAN_SEQ ?? 0) == max); })
            .ToList();
    }

    /// <summary>
    /// 계획 이력(PP_DemandPlanSnapRow, 12-02) 행 — 받은 그대로(0 수량 포함, 이번 주 WEEK_NO 0 도 월요일 WEEK_START_DATE 그대로).
    /// 품번·주 시작일이 없거나 날짜를 읽을 수 없는 행은 뺀다. 같은 협력사·품번·주가 두 번 오면 마지막 값.
    /// </summary>
    public static List<PpRepository.DemandPlanSnapCell> SnapshotCells(IEnumerable<EosPlanRow> rows, string vendorCodes)
    {
        var cells = new Dictionary<(string, string, DateOnly), PpRepository.DemandPlanSnapCell>();
        foreach (var r in Latest(rows, vendorCodes))
        {
            var part = (r.PART_NO ?? "").Trim();
            if (part.Length == 0
                || !DateOnly.TryParseExact(r.WEEK_START_DATE?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var w))
                continue;
            var vend = r.VENDOR_CODE?.Trim();
            cells[((vend ?? "").ToUpperInvariant(), part.ToUpperInvariant(), w)] = new PpRepository.DemandPlanSnapCell(
                vend, part, (short)(r.WEEK_NO ?? 0), w, r.PLAN_QTY ?? 0, r.BASE_QTY, r.UNIT?.Trim(), (int)(r.PLAN_SEQ ?? 0));
        }
        return cells.Values.ToList();
    }

    static string Day(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
