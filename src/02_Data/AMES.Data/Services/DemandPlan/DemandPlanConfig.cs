using Microsoft.Data.SqlClient;
using AMES.Data.Services;

namespace AMES.Data.Services.DemandPlan;

/// <summary>공통코드 4그룹 SW_DPSYNC(전역) · SW_DPSYNC_SOURCE · SW_DPSYNC_URL · SW_DPSYNC_AUTH → <see cref="DemandPlanSource"/> 목록.
/// 해석 규칙은 PoSync 와 공용(<see cref="WorkerSourceConfig"/>) — WINDOW 는 다루지 않는다.</summary>
public sealed record DemandPlanSource(
    string Key,
    string Name,
    string CustomerId,
    string Url,
    string? AuthScheme,
    string? AuthValue,
    string CorCd,
    string BizCd,
    string VendCd,
    string PurcOrg,
    int IntervalMin,
    int? TimeoutSec = null,
    string Type = AMES.Data.Services.PoSync.PoSyncConfig.TypeSrm,   // SRM = MM30011(GET) · EOS = EOS 계획 조회(POST, 12-01 Georgia)
    string? Sql = null,                                              // EOS 전용 — 조회 이름(기본 SIS.EOS_GET_PLAN)
    string? DateParam = null,                                        // EOS 전용 — 기준일 파라미터 이름(기본 IN_PLAN_DATE, Savannah 는 IN_STD_DATE — 12-02)
    DateOnly? HistoryFrom = null,                                    // 수동 「이력 수집」(12-02) — 이 기간의 기준일마다 계획 이력만 받는다(PP_DemandPlan 은 그대로)
    DateOnly? HistoryTo = null)
{
    public bool IsEos => string.Equals(Type, AMES.Data.Services.PoSync.PoSyncConfig.TypeEos, StringComparison.OrdinalIgnoreCase);

    public string InterfaceCode => DemandPlanConfig.InterfaceCodeFor(Key);
}

public sealed record DemandPlanConfigResult(
    IReadOnlyList<DemandPlanSource> Sources,
    IReadOnlyList<WorkerConfigError> Errors,
    int GlobalIntervalMin,
    int? TickSec = null,
    int? StartupDelaySec = null,
    int? TimeoutSec = null,
    IReadOnlyList<TimeOnly>? RunTimes = null);

public static class DemandPlanConfig
{
    /// <summary>모니터 행 접두어. Worker 의 Code 와 소스 행 InterfaceCode 가 모두 이 값을 쓴다.</summary>
    public const string MonitorCode = "DPSYNC";
    public const int DefaultIntervalMin = 60;
    /// <summary>수동 「이력 수집」 한 번에 받을 기준일 수 상한(12-02) — 하루 한 번씩 고객 API 를 부른다.</summary>
    public const int MaxHistoryDays = 62;

    public const string GroupGlobal = "SW_" + MonitorCode;
    public const string GroupSource = GroupGlobal + "_SOURCE";
    public const string GroupUrl    = GroupGlobal + "_URL";
    public const string GroupAuth   = GroupGlobal + "_AUTH";

    static readonly string[] SrmRequired = ["CORCD", "BIZCD", "VENDCD", "PURC_ORG"];
    static readonly string[] EosRequired = ["VENDCD"];

    static string TypeOf(IReadOnlyDictionary<string, string> p)
        => p.GetValueOrDefault("TYPE") is { Length: > 0 } t ? t.Trim().ToUpperInvariant() : PoSync.PoSyncConfig.TypeSrm;

    public static string InterfaceCodeFor(string key) => WorkerSourceConfig.InterfaceCodeFor(MonitorCode, key);

    /// <summary>캐시하지 않는다 — MD-26 에서 고친 값이 다음 틱부터 바로 반영돼야 한다.</summary>
    public static DemandPlanConfigResult Load(SqlConnection conn)
    {
        var rows = WorkerSourceConfig.Load(conn, MonitorCode);
        return Resolve(rows);
    }

    public static DemandPlanConfigResult Resolve(IReadOnlyList<WorkerCodeRow> rows)
    {
        // TYPE=EOS(12-01 Georgia 계획 조회)는 VENDCD 만 필수 — PoSync 와 같은 규칙
        var w = WorkerSourceConfig.Resolve(rows, MonitorCode, DefaultIntervalMin, p => TypeOf(p) switch
        {
            PoSync.PoSyncConfig.TypeSrm => SrmRequired,
            PoSync.PoSyncConfig.TypeEos => EosRequired,
            _                           => ["TYPE(SRM|EOS)"],
        });

        // 고객당 소스는 1개 — 2개 이상이면 WINDOW 가 서로 덮어써 조회 구간이 흔들리므로 전부 설정 오류로 뺀다.
        var errors = new List<WorkerConfigError>(w.Errors);
        var dupGroups = w.Sources
            .GroupBy(s => s.CustomerId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .ToList();
        var dupKeys = dupGroups.SelectMany(g => g).Select(s => s.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var g in dupGroups)
        {
            var keys = g.Select(s => s.Key).ToList();
            var keysJoined = string.Join(", ", keys);
            foreach (var s in g)
                errors.Add(new WorkerConfigError(s.Key, s.Name,
                    $"고객 {g.Key} 에 DPSYNC 소스가 2개 이상입니다 ({keysJoined}) — 고객당 1개만 허용"));
        }

        var sources = w.Sources.Where(s => !dupKeys.Contains(s.Key)).Select(s =>
        {
            var type = TypeOf(s.Params);
            var sql  = s.Params.GetValueOrDefault("SQL") is { Length: > 0 } q ? q : EosPlanMapper.DefaultSql;
            var dp   = s.Params.GetValueOrDefault("DATE_PARAM") is { Length: > 0 } d ? d.Trim() : EosPlanMapper.DefaultDateParam;
            return new DemandPlanSource(
                s.Key, s.Name, s.CustomerId, s.Url, s.AuthScheme, s.AuthValue,
                s.Params.GetValueOrDefault("CORCD") ?? "", s.Params.GetValueOrDefault("BIZCD") ?? "", s.Params["VENDCD"], s.Params.GetValueOrDefault("PURC_ORG") ?? "",
                s.IntervalMin, s.TimeoutSec, type, type == PoSync.PoSyncConfig.TypeEos ? sql : null,
                type == PoSync.PoSyncConfig.TypeEos ? dp : null);
        }).ToList();
        // 12-04 — SW_DPSYNC.TIMES(예 03:10,05:10,…,23:10): EOS 계획이 03:01~23:01 2시간마다 바뀌어 그 직후 정시에 받는다.
        // 없으면 INTERVAL 주기. 못 읽는 조각은 설정 오류로 알리고 나머지 시각으로 돈다.
        var (times, bad) = WorkerSourceConfig.ParseTimes(w.Globals.GetValueOrDefault("TIMES"));
        if (bad.Count > 0)
            errors.Add(new WorkerConfigError("TIMES", "실행 시각",
                $"{GroupGlobal}.TIMES 를 읽지 못한 값: {string.Join(", ", bad)} — HH:mm 을 쉼표로 구분"));
        return new DemandPlanConfigResult(sources, errors, w.GlobalIntervalMin, w.TickSec, w.StartupDelaySec, w.TimeoutSec,
            times.Count > 0 ? times : null);
    }
}
