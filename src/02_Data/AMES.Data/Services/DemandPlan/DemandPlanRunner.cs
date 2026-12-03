using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Services.DemandPlan;

public interface IDemandPlanSource
{
    Task<SrmMipResponse> FetchAsync(DemandPlanSource source, DateOnly planDate, CancellationToken ct);
}

/// <param name="SnapSaved">계획 이력(PP_DemandPlanSnap)에 새로 저장한 기준일·차수 수(12-02) — 같은 차수가 이미 있으면 0</param>
/// <param name="SnapRows">그 이력 행 수</param>
/// <param name="SnapSkipped">「이력 수집」에서 이미 있는 차수라 건너뛴 기준일 수</param>
public sealed record DemandPlanRunResult(string Source, bool Ok, int Fetched, int Mapped, int Skipped, int Items, int Cells, int Unmatched, int PackMismatch,
                                         DateOnly? From, DateOnly? To, string? Error, IReadOnlyList<string>? Warnings = null,
                                         int SnapSaved = 0, int SnapRows = 0, int SnapSkipped = 0);

/// <summary>
/// 소스 1개 실행: fetch → map → PP_DemandPlan 창 교체 → SYS_InterfaceMonitor 기록. PoSyncRunner 와 같은 원칙 —
/// 호출자 취소만 밖으로 내고 그 외 실패는 모니터 행에만 남긴다(무인 루프에서 한 소스 실패가 다른 소스를 막지 않게).
/// 매핑 결과 0셸(<c>Cells.Count == 0</c>)이면 DB 를 건드리지 않는다 — 응답이 아예 비었든(Rows==0), 응답의 행이
/// 있어도 전부 걸러졌든(잘못된 PARTNO·전 날짜 0/음수 수량) 창을 비우면 안 된다. Rows==0 만 보면 후자를 놓친다.
/// </summary>
public sealed class DemandPlanRunner(AmesConnectionFactory f, IDemandPlanSource source)
{
    public const string Actor = "DP-SYNC";

    private readonly PpRepository  _pp  = new(f);
    private readonly SysRepository _sys = new(f);

    public async Task<DemandPlanRunResult> RunAsync(DemandPlanSource s, CancellationToken ct)
    {
        if (s.HistoryFrom is not null) return await CollectHistoryAsync(s, ct);

        var databaseNow = DbClock.ReadNow(f);
        var planDate = databaseNow.Date;
        try
        {
            var response = await source.FetchAsync(s, DateOnly.FromDateTime(planDate), ct);
            var mapped   = SrmMipMapper.Map(response);
            var snap     = TrySnapshot(s, DateOnly.FromDateTime(planDate), response, mapped.Warnings);

            if (mapped.Cells.Count == 0)
            {
                _sys.UpsertInterfaceMonitor(s.InterfaceCode, s.Name, s.Url, s.IntervalMin, ok: true,
                    recordCount: 0, error: null, actor: Actor);
                return new DemandPlanRunResult(s.Key, true, response.Data?.Count ?? 0, mapped.Rows, mapped.Skipped, 0, 0, 0, 0, null, null, null, mapped.Warnings,
                    snap?.Saved == true ? 1 : 0, snap?.Rows ?? 0);
            }

            var batch  = "DS" + databaseNow.ToString("yyyyMMddHHmmssfff");
            var import = _pp.ReplaceDemandPlan(s.CustomerId, batch, PpRepository.DemandPlanSourceSrm, s.Key, null,
                mapped.From, mapped.To, mapped.Cells, Actor);

            // 매퍼 경고(dates 파싱·PARTNO 제외·음수 등)는 OK 인 실행이므로 모니터 error 에는 넣지 않는다 —
            // Worker.LogResult 가 Warning 레벨 로그로만 남긴다.
            _sys.UpsertInterfaceMonitor(s.InterfaceCode, s.Name, s.Url, s.IntervalMin, ok: true,
                recordCount: mapped.Cells.Count, error: null, actor: Actor);
            return new DemandPlanRunResult(s.Key, true, response.Data?.Count ?? 0, mapped.Rows, mapped.Skipped,
                import.ItemCount, mapped.Cells.Count, import.UnmatchedItems, import.PackMismatch, import.From, import.To, null, mapped.Warnings,
                snap?.Saved == true ? 1 : 0, snap?.Rows ?? 0);
        }
        // HttpClient 타임아웃은 TaskCanceledException(OperationCanceledException 파생)이라
        // 호출자 취소(ct)와 구분해야 한다 — ct 가 취소되지 않았으면 타임아웃/기타 실패로 보고 ERROR 기록.
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var msg = ex.GetType().Name + ": " + ex.Message;
            TryRecord(s.InterfaceCode, s.Name, s.Url, s.IntervalMin, msg);
            return new DemandPlanRunResult(s.Key, false, 0, 0, 0, 0, 0, 0, 0, null, null, msg);
        }
    }

    /// <summary>
    /// 계획 이력 저장(12-02) — EOS 주 계획 응답이 있을 때만. 이력 저장이 실패해도 수집(PP_DemandPlan)은 막지 않고 경고로만 남긴다.
    /// </summary>
    private PpRepository.DemandPlanSnapSave? TrySnapshot(DemandPlanSource s, DateOnly planDate, SrmMipResponse response, List<string> warnings)
    {
        if (response.EosRows is not { Count: > 0 } rows) return null;
        try
        {
            return _pp.SaveDemandPlanSnapshot(s.Key, s.CustomerId, planDate, response.RawJson, EosPlanMapper.SnapshotCells(rows, s.VendCd), Actor);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException)
        {
            warnings.Add("계획 이력 저장 실패: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 수동 「이력 수집」(12-02) — HistoryFrom ~ HistoryTo 의 기준일마다 계획을 받아 이력에만 저장한다. PP_DemandPlan·모니터는 건드리지 않는다.
    /// 고객 서버가 지난 기준일 계획을 그날 마지막 차수로 돌려주므로 지난 이력을 채울 수 있다. EOS 소스만.
    /// </summary>
    private async Task<DemandPlanRunResult> CollectHistoryAsync(DemandPlanSource s, CancellationToken ct)
    {
        var from = s.HistoryFrom!.Value;
        var to   = s.HistoryTo ?? from;
        if (!s.IsEos)
            return new DemandPlanRunResult(s.Key, false, 0, 0, 0, 0, 0, 0, 0, from, to, "계획 이력 수집은 EOS 소스만 지원합니다.");
        int saved = 0, rows = 0, skipped = 0, fetched = 0;
        try
        {
            for (var d = from; d <= to; d = d.AddDays(1))
            {
                var response = await source.FetchAsync(s, d, ct);
                fetched += response.EosRows?.Count ?? 0;
                if (response.EosRows is not { Count: > 0 } eos) continue;
                var r = _pp.SaveDemandPlanSnapshot(s.Key, s.CustomerId, d, response.RawJson, EosPlanMapper.SnapshotCells(eos, s.VendCd), Actor);
                if (r.Saved) { saved++; rows += r.Rows; } else skipped++;
            }
            return new DemandPlanRunResult(s.Key, true, fetched, 0, 0, 0, 0, 0, 0, from, to, null, null, saved, rows, skipped);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new DemandPlanRunResult(s.Key, false, fetched, 0, 0, 0, 0, 0, 0, from, to, ex.GetType().Name + ": " + ex.Message, null, saved, rows, skipped);
        }
    }

    /// <summary>설정이 깨진 소스도 모니터에 ERROR 로 보이게 한다 — 그래야 등록 실수를 화면에서 알아챈다.</summary>
    public DemandPlanRunResult RecordConfigError(WorkerConfigError e)
    {
        TryRecord(DemandPlanConfig.InterfaceCodeFor(e.Key), e.Name, "", 0, "설정 오류: " + e.Message);
        return new DemandPlanRunResult(e.Key, false, 0, 0, 0, 0, 0, 0, 0, null, null, "설정 오류: " + e.Message);
    }

    // 모니터 기록 자체가 실패(DB 다운)하면 삼킨다 — 호출자는 이미 실패 결과를 들고 있다.
    private void TryRecord(string code, string name, string url, int gap, string error)
    {
        try { _sys.UpsertInterfaceMonitor(code, name, url, gap, ok: false, recordCount: null, error: error, actor: Actor); }
        catch { /* 의도적 무시 */ }
    }
}
