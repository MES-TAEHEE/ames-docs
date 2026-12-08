using System.Data;
using AMES.Data.Connection;
using AMES.Data.Scheduling;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// Production Planning (PP) module queries — used by the Office Web.
/// Each method maps to one PP-XX screen. Lookups return rows in display
/// order; aggregates return summary DTOs.
/// </summary>
public sealed partial class PpRepository
{
    private readonly AmesConnectionFactory _f;
    public PpRepository(AmesConnectionFactory f) => _f = f;

    /// <summary>유효 BOM 1단계 전개 — APPROVED·기간 내 버전 중 부모 품번당 EffFrom 최신 하나. PP-005 MRP(RunMrp)와 APS(ApsRepository.BuildBundle)가 공유한다. 파라미터 @Today(Date).</summary>
    internal const string EffectiveBomSql = """
        WITH eff AS (
            SELECT v.VersionID, v.EffFrom
            FROM   dbo.MD_BomVersion v
            WHERE  v.Status = 'APPROVED'
              AND (v.EffFrom IS NULL OR v.EffFrom <= @Today)
              AND (v.EffTo   IS NULL OR v.EffTo   >= @Today)),
        lines AS (
            SELECT b.ParentItemNo, b.CompItemNo, ISNULL(b.QtyPer,0) AS QtyPer, ISNULL(b.ScrapPct,0) AS ScrapPct,
                   DENSE_RANK() OVER (PARTITION BY b.ParentItemNo ORDER BY e.EffFrom DESC, e.VersionID DESC) AS Rk
            FROM   dbo.MD_Bom b
            JOIN   eff e ON e.VersionID = b.VersionID
            WHERE  ISNULL(b.ActiveFlag,1) = 1 AND b.ParentItemNo IS NOT NULL AND b.CompItemNo IS NOT NULL)
        SELECT ParentItemNo, CompItemNo, QtyPer, ScrapPct FROM lines WHERE Rk = 1;
        """;

    // ── DTOs (PP-only, kept local to avoid AMES.Contracts churn) ────────
    public sealed record ForecastRow(int ForecastId, string? Batch, string? CustomerId,
        string ItemNo, string? ItemName, DateTime? ForecastMonth, decimal ForecastQty,
        string? Confidence, string? Source);

    public sealed record WeeklyCell(string? CustomerId, string ItemNo, string? ItemName, string? PartName,
        string? Unit, decimal? BaseInv, DateTime WeekStartDate, string? WeekLabel, decimal Qty, bool ItemExists,
        bool HasPo = false,    // 12-02 — 그 주 합계에 고객 PO(수주) 수량이 들어 있다(예측 현황에 PO 표시)
        bool PoDone = false);  // 12-02 — 그 주 PO 칸이 전부 생산 완료(예측 현황에 C 표시)

    public sealed record WeeklyImportRow(string ItemNo, string PartName, string Unit,
        decimal BaseInv, DateTime WeekStartDate, string WeekLabel, decimal Qty);

    public sealed record WeeklyImportBatch(string Batch, string? CustomerId, DateTime? ImportedAt,
        string? ImportedBy, int Rows, int Items, DateTime? WeekFrom, DateTime? WeekTo);

    public sealed record SoRow(int SoId, string? SoNumber, int? SoLineNo, string? CustomerId,
        string ItemNo, string? ItemName, decimal OrderQty, decimal ShippedQty,
        DateTime? OrderDate, DateTime? RequestedDeliveryDate, DateTime? PromisedDate, string? Status,
        string? WoNumber, string? WoStatus, bool ItemExists, int WoCount = 0)
    {
        /// <summary>화면이 채우는 열 필터용 표시 문구(언어별) — WO 연계 열. 저장소는 건드리지 않는다.</summary>
        public string? WoLinkLabel { get; set; }
        /// <summary>화면이 채우는 열 필터용 표시 문구 — 작업 열.</summary>
        public string? ActionLabel { get; set; }
        /// <summary>품목 마스터 차종(MD_Item.CarType) — PP-002 표시·검색용. 미등록 품번이면 null.</summary>
        public string? CarType { get; init; }
        /// <summary>화면이 <see cref="ItemSupply"/> 에서 채우는 참고 값(정렬·CSV 용) — 납기월 고객 계획. 받은 계획이 없거나 조회 실패면 null.</summary>
        public decimal? CustomerPlanQty { get; set; }
        /// <summary>납기월 작업지시 수량(취소 제외).</summary>
        public decimal? MonthWoQty { get; set; }
        /// <summary>현재 완제품 재고.</summary>
        public decimal? FgOnHand { get; set; }
    }

    public sealed record CustomerOrderImportRow(string SoNumber, int? SoLineNo, string ItemNo,
        decimal OrderQty, decimal? ShippedQty, DateTime? OrderDate, DateTime? RequestedDeliveryDate);   // ShippedQty null = 원천이 납품수량을 주지 않음(기존 값 유지, 새 행 0)

    public sealed record SupplyPlanRow(int PlanId, string? PlanCode, DateTime? PlanPeriod,
        string? Status, int LineCount, decimal TotalPlannedQty);

    // PP-003 계획 검토 라인 — WO 미생성 확정 수주 + FG 재고 + 라인 부하.
    // LineLoadPct = 그 라인의 앞으로 7일(근무일만) PP_LineSchedule WO 슬롯 분 ÷ 가동 분 — 스케줄러가 실제로 채운 시간 기준.
    public sealed record PlanLineRow(int SoId, string? SoNumber, int? SoLineNo, string? CustomerId,
        string ItemNo, string? ItemName, decimal OrderQty, decimal FgOnHand, DateTime? DueDate, bool ItemExists,
        string? LineId, int? LineLoadPct, string? RoutingType, decimal IssuedQty = 0, bool PlanHold = false, string? PlanHoldReason = null)
    {
        /// <summary>아직 WO 로 발행되지 않은 수량. 분할 발행(같은 수주에 WO 여러 개) 뒤에도 후보에 남는 기준.</summary>
        public decimal RemainQty => Math.Max(0m, OrderQty - IssuedQty);
        public decimal NetReq => Math.Max(0m, OrderQty - FgOnHand - IssuedQty);
        public bool NoRouting => ItemExists && RoutingType is null;
        // 품목마스터 미완성(BR-PP-001) 또는 라우팅 미지정 → WO 생성 불가
        public bool Blocked => !ItemExists || RoutingType is null;
        /// <summary>수주 수량만큼 WO 가 이미 발행된 건 — PP-003 「완료 건 보기」에서만 보이고 선택할 수 없다.</summary>
        public bool FullyIssued => OrderQty > 0 && IssuedQty >= OrderQty;
    }

    public sealed record MrpRunRow(int MrpRunId, DateTime? RunAt, DateTime? HorizonStart,
        DateTime? HorizonEnd, int WosConsidered, int PrsCreated, int ShortageCount,
        int DurationMs, string? Status);

    public sealed record PrRow(int PrId, string? PrNumber, string ItemNo, string? ItemName,
        string? VendorId, decimal RequiredQty, DateTime? RequiredDate, string? Status,
        string? SapPoNumber,
        int? WoId = null, string? WoNumber = null, string? ApprovedBy = null, DateTime? ApprovedAt = null,
        string? CreatedBy = null, DateTime? CreatedTs = null,
        string? SapDocNum = null, DateTime? SentAt = null, int RetryCount = 0, string? LastError = null,
        string? Uom = null);

    /// <summary>PP_PRSendLog 한 행 — Result = Sent/Failed/Approved, Message = 실패 사유·PO 번호 등 응답 요약.</summary>
    public sealed record PrSendLogRow(long SendLogId, int AttemptNo, DateTime? SentAt, string? Result, string? Message, string? By);

    public sealed record WoLite(int WoId, string? WoNumber, string ItemNo, string? ItemName,
        decimal OrderQty, decimal CompletedQty, string? RouteLines, DateTime? DueDate,
        string? Status, DateTime? ReleasedAt);

    public sealed record ScheduleRow(int ScheduleId, string? LineId, DateTime? ScheduleDate,
        int? WoId, string? WoNumber, int? StartMin, int? EndMin, decimal PlannedQty, string? Status);

    public sealed record OeeRow(int OeeSnapshotId, string? LineId, DateTime? PeriodDate, string? ShiftCode,
        int LoadingMin, int PlannedDownMin, int UnplannedDownMin, int OperatingMin,
        decimal TotalProducedQty, decimal GoodQty,
        decimal Availability, decimal Performance, decimal Quality, decimal OEE);

    public sealed record DowntimeRow(int DowntimeId, string? LineId, DateTime? StartTs, DateTime? EndTs,
        int DurationMin, string? ReasonCode, string? CauseCode, string? Comment, int? WoId, int? AndonId = null,
        int? FailureId = null, string? FailureNumber = null,   // 보전 고장의 「라인 정지」가 연 행(10-16)
        string? WoNumber = null)
    {
        public bool IsPop    => AMES.Data.Services.DowntimeEntryRules.IsPopRow(AndonId);
        public bool IsMaint  => FailureId is not null;
        public bool IsLocked => AMES.Data.Services.DowntimeEntryRules.IsLockedRow(AndonId, FailureId);
    }

    /// <summary>PP-DTL 웹 등록·수정 입력. EndTs 없음 = 진행 중.</summary>
    public sealed record DowntimeEntry(string LineId, DateTime StartTs, DateTime? EndTs,
        string ReasonCode, string? CauseCode, string? Comment);

    public enum DowntimeSaveResult { Ok, Overlap, NotEditable, NotFound }

    /// <summary>PP_LineDowntimeLog.Comment nvarchar(500)</summary>
    public const int DowntimeCommentMax = 500;

    public sealed record LineStateRow(string? LineId, DateTime? MinuteTs, string? State,
        string? PlanState, bool RunFlag, int? WoId);

    /// <summary>
    /// PP-OTD 수주 1행. PP_CustomerOrder 에는 실제 출하일이 없으므로
    ///   DaysLate      = 미출하(ShippedQty &lt; OrderQty)이면서 요청납기가 경과한 일수, 그 외 0
    ///   PromiseGapDays= 약속납기 − 요청납기 (양수면 요청보다 늦게 약속)
    /// CustomerId 는 MD_Customer 로 정규화한 마스터 ID (원본은 ID/코드가 섞여 있다).
    /// </summary>
    public sealed record OtdRow(int SoId, string? SoNumber, int? SoLineNo,
        string? CustomerId, string? CustomerCode, string? CustomerName, string? CustomerNameEn,
        string ItemNo, string? ItemName, string? ItemNameEn,
        decimal OrderQty, decimal ShippedQty,
        DateTime? OrderDate, DateTime? RequestedDeliveryDate, DateTime? PromisedDate,
        int DaysLate, int? PromiseGapDays, string Status)
    {
        public bool    IsShipped   => ShippedQty >= OrderQty;
        public bool    IsLate      => !IsShipped && DaysLate > 0;
        public bool    IsOpen      => !IsShipped && DaysLate <= 0;
        /// <summary>출하 ÷ 수주 × 100 — 상한 없음(초과 출하는 100 을 넘는다, 10-29 PPOTD-TC-015). 수주량 0 이면 null(비율 없음).</summary>
        public decimal? ProgressPct => OrderQty > 0 ? ShippedQty / OrderQty * 100m : null;
    }

    // ── PP-001 Forecast ──────────────────────────────────────────────────
    public List<ForecastRow> ListForecast(int monthsBack = 6, int monthsAhead = 6)
    {
        const string sql = """
            SELECT TOP 200 f.ForecastID, f.ForecastBatch, f.CustomerID,
                   f.ItemNo, i.ItemName, f.ForecastMonth,
                   ISNULL(f.ForecastQty,0) AS ForecastQty,
                   f.Confidence, f.Source
            FROM   dbo.PP_Forecast f
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = f.ItemNo
            WHERE  f.ForecastMonth BETWEEN DATEADD(month, -@B, GETDATE())
                                      AND DATEADD(month,  @A, GETDATE())
            ORDER BY f.ForecastMonth, f.CustomerID, f.ItemNo;
            """;
        return Query(sql, r => new ForecastRow(
            (int)r["ForecastID"], r["ForecastBatch"] as string, r["CustomerID"] as string,
            r["ItemNo"] as string ?? "", r["ItemName"] as string,
            r["ForecastMonth"] as DateTime?,
            r.GetDecimal(r.GetOrdinal("ForecastQty")),
            r["Confidence"] as string, r["Source"] as string),
            ("@B", null, monthsBack), ("@A", null, monthsAhead));
    }

    /// <summary>PP-001 주간 구매계획 조회 — 화면에서 품목×주차로 피벗. customerId null/빈값 = 전체 고객.</summary>
    public List<WeeklyCell> ListWeeklyForecast(string? customerId, DateTime from, DateTime to)
    {
        const string sql = """
            SELECT f.CustomerID, f.ItemNo, i.ItemName, f.PartName, f.Unit, f.BaseInv,
                   f.WeekStartDate, f.WeekLabel, ISNULL(f.ForecastQty,0) AS Qty,
                   CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS ItemExists
            FROM   dbo.PP_Forecast f
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = f.ItemNo
            WHERE  (@Cust IS NULL OR f.CustomerID = @Cust)
              AND  f.WeekStartDate BETWEEN @From AND @To
            ORDER BY f.CustomerID, f.ItemNo, f.WeekStartDate;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Cust", SqlDbType.VarChar, 20).Value =
            string.IsNullOrEmpty(customerId) ? DBNull.Value : customerId;
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = from.Date;
        cmd.Parameters.Add("@To",   SqlDbType.Date).Value = to.Date;
        using var rdr = cmd.ExecuteReader();
        var list = new List<WeeklyCell>();
        while (rdr.Read())
            list.Add(new WeeklyCell(
                rdr["CustomerID"] as string,
                rdr["ItemNo"] as string ?? "", rdr["ItemName"] as string,
                rdr["PartName"] as string, rdr["Unit"] as string,
                rdr["BaseInv"] as decimal?, (DateTime)rdr["WeekStartDate"],
                rdr["WeekLabel"] as string,
                rdr.GetDecimal(rdr.GetOrdinal("Qty")),
                (int)rdr["ItemExists"] == 1));
        return list;
    }

    /// <summary>PP-001 주간 구매계획 업로드 이력 — ForecastBatch(=업로드 1건) 단위 집계.
    /// customerId null/빈값 = 전체. uploadedFrom/To(업로드 일시) null = 무제한.</summary>
    public List<WeeklyImportBatch> ListWeeklyImportBatches(string? customerId,
        DateTime? uploadedFrom = null, DateTime? uploadedTo = null, int take = 100)
    {
        const string sql = """
            SELECT TOP (@Take)
                   f.ForecastBatch          AS Batch,
                   MAX(f.CustomerID)        AS CustomerID,
                   MAX(f.ImportedAt)        AS ImportedAt,
                   MAX(f.ImportedBy)        AS ImportedBy,
                   COUNT(*)                 AS Rows,
                   COUNT(DISTINCT f.ItemNo) AS Items,
                   MIN(f.WeekStartDate)     AS WeekFrom,
                   MAX(f.WeekStartDate)     AS WeekTo
            FROM   dbo.PP_Forecast f
            WHERE  f.Source = 'SRM_WEEKLY' AND f.ForecastBatch IS NOT NULL
              AND  (@Cust IS NULL OR f.CustomerID = @Cust)
              AND  (@From IS NULL OR f.ImportedAt >= @From)
              AND  (@To   IS NULL OR f.ImportedAt <  DATEADD(day, 1, @To))
            GROUP BY f.ForecastBatch
            ORDER BY MAX(f.ImportedAt) DESC;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = take;
        cmd.Parameters.Add("@Cust", SqlDbType.VarChar, 20).Value =
            string.IsNullOrEmpty(customerId) ? DBNull.Value : customerId;
        cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = (object?)uploadedFrom?.Date ?? DBNull.Value;
        cmd.Parameters.Add("@To",   SqlDbType.DateTime2).Value = (object?)uploadedTo?.Date   ?? DBNull.Value;
        using var rdr = cmd.ExecuteReader();
        var list = new List<WeeklyImportBatch>();
        while (rdr.Read())
            list.Add(new WeeklyImportBatch(
                rdr["Batch"] as string ?? "",
                rdr["CustomerID"] as string,
                rdr["ImportedAt"] as DateTime?,
                rdr["ImportedBy"] as string,
                (int)rdr["Rows"], (int)rdr["Items"],
                rdr["WeekFrom"] as DateTime?, rdr["WeekTo"] as DateTime?));
        return list;
    }

    /// <summary>PP-001 업로드 검증 — MD_Item에 존재하는 품번만 반환.</summary>
    public HashSet<string> ListExistingItemNos(IEnumerable<string> itemNos)
    {
        const string sql = """
            SELECT i.ItemNo
            FROM   dbo.MD_Item i
            JOIN   STRING_SPLIT(@List, ',') s ON s.value = i.ItemNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@List", SqlDbType.NVarChar, -1).Value = string.Join(',', itemNos.Distinct());
        using var rdr = cmd.ExecuteReader();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (rdr.Read()) set.Add((string)rdr["ItemNo"]);
        return set;
    }

    /// <summary>
    /// PP-001 주간 구매계획 업서트 — 고객+품목+주차 기준 UPDATE, 없으면 INSERT.
    /// 수량이 바뀐 UPDATE는 PP_ForecastHistory에 이전/신규 수량 기록.
    /// </summary>
    public (int Inserted, int Updated, int QtyChanged) UpsertWeeklyForecast(
        string customerId, string batch, IReadOnlyList<WeeklyImportRow> rows, string actor)
    {
        const string updSql = """
            UPDATE dbo.PP_Forecast
            SET    ForecastBatch = @Batch, ForecastQty = @Qty,
                   BaseInv = @BaseInv, PartName = @PartName, Unit = @Unit, WeekLabel = @WeekLabel,
                   ForecastMonth = DATEFROMPARTS(YEAR(@Week), MONTH(@Week), 1),
                   Source = 'SRM_WEEKLY', ImportedAt = SYSDATETIME(), ImportedBy = @Actor,
                   ModifiedTS = SYSDATETIME(), ModifiedBy = @Actor
            OUTPUT inserted.ForecastID, deleted.ForecastQty, deleted.ForecastBatch
            WHERE  CustomerID = @Cust AND ItemNo = @Item AND WeekStartDate = @Week;
            """;
        const string insSql = """
            INSERT INTO dbo.PP_Forecast
                   (ForecastBatch, CustomerID, ItemNo, ForecastMonth, ForecastQty,
                    WeekStartDate, WeekLabel, BaseInv, PartName, Unit,
                    Source, ImportedAt, ImportedBy, CreatedBy)
            VALUES (@Batch, @Cust, @Item, DATEFROMPARTS(YEAR(@Week), MONTH(@Week), 1), @Qty,
                    @Week, @WeekLabel, @BaseInv, @PartName, @Unit,
                    'SRM_WEEKLY', SYSDATETIME(), @Actor, @Actor);
            """;
        const string histSql = """
            INSERT INTO dbo.PP_ForecastHistory
                   (ForecastID, PrevBatch, PrevQty, NewQty, ChangedAt, ChangedBy, CreatedBy)
            VALUES (@Fid, @PrevBatch, @PrevQty, @NewQty, SYSDATETIME(), @Actor, @Actor);
            """;

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using var upd  = new SqlCommand(updSql,  conn, tx);
            using var ins  = new SqlCommand(insSql,  conn, tx);
            using var hist = new SqlCommand(histSql, conn, tx);
            foreach (var c in new[] { upd, ins })
            {
                c.Parameters.Add("@Batch",     SqlDbType.VarChar,    20);
                c.Parameters.Add("@Cust",      SqlDbType.VarChar,    20);
                c.Parameters.Add("@Item",      SqlDbType.VarChar,    20);
                c.Parameters.Add("@Week",      SqlDbType.Date);
                c.Parameters.Add("@Qty",       SqlDbType.Decimal).Precision = 14;
                c.Parameters["@Qty"].Scale = 3;
                c.Parameters.Add("@WeekLabel", SqlDbType.VarChar,    10);
                c.Parameters.Add("@BaseInv",   SqlDbType.Decimal).Precision = 14;
                c.Parameters["@BaseInv"].Scale = 3;
                c.Parameters.Add("@PartName",  SqlDbType.NVarChar,  100);
                c.Parameters.Add("@Unit",      SqlDbType.VarChar,    10);
                c.Parameters.Add("@Actor",     SqlDbType.VarChar,    20);
                c.Parameters["@Batch"].Value = batch;
                c.Parameters["@Cust"].Value  = customerId;
                c.Parameters["@Actor"].Value = actor;
            }
            hist.Parameters.Add("@Fid",       SqlDbType.Int);
            hist.Parameters.Add("@PrevBatch", SqlDbType.VarChar, 20);
            hist.Parameters.Add("@PrevQty",   SqlDbType.Decimal).Precision = 14;
            hist.Parameters["@PrevQty"].Scale = 3;
            hist.Parameters.Add("@NewQty",    SqlDbType.Decimal).Precision = 14;
            hist.Parameters["@NewQty"].Scale = 3;
            hist.Parameters.Add("@Actor",     SqlDbType.VarChar,   20).Value = actor;

            int inserted = 0, updated = 0, qtyChanged = 0;
            foreach (var r in rows)
            {
                foreach (var c in new[] { upd, ins })
                {
                    c.Parameters["@Item"].Value      = r.ItemNo;
                    c.Parameters["@Week"].Value      = r.WeekStartDate;
                    c.Parameters["@Qty"].Value       = r.Qty;
                    c.Parameters["@WeekLabel"].Value = r.WeekLabel;
                    c.Parameters["@BaseInv"].Value   = r.BaseInv;
                    c.Parameters["@PartName"].Value  = r.PartName;
                    c.Parameters["@Unit"].Value      = r.Unit;
                }

                int?     fid      = null;
                decimal? prevQty  = null;
                string?  prevBatch = null;
                using (var rdr = upd.ExecuteReader())
                    if (rdr.Read())
                    {
                        fid       = (int)rdr["ForecastID"];
                        prevQty   = rdr["ForecastQty"] as decimal?;
                        prevBatch = rdr["ForecastBatch"] as string;
                    }

                if (fid is null)
                {
                    ins.ExecuteNonQuery();
                    inserted++;
                }
                else
                {
                    updated++;
                    if (prevQty != r.Qty)
                    {
                        hist.Parameters["@Fid"].Value       = fid.Value;
                        hist.Parameters["@PrevBatch"].Value = (object?)prevBatch ?? DBNull.Value;
                        hist.Parameters["@PrevQty"].Value   = (object?)prevQty   ?? DBNull.Value;
                        hist.Parameters["@NewQty"].Value    = r.Qty;
                        hist.ExecuteNonQuery();
                        qtyChanged++;
                    }
                }
            }
            tx.Commit();
            return (inserted, updated, qtyChanged);
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    // ── PP-002 Supply Plan Import (customer orders synced from SAP) ─────
    public List<SoRow> ListSupplyPlanImports(int daysBack = 30)
    {
        const string sql = """
            SELECT TOP 100 s.SoID, s.SoNumber, s.SoLineNo, s.CustomerID,
                   s.ItemNo, i.ItemName, i.CarType,
                   ISNULL(s.OrderQty,0)   AS OrderQty,
                   ISNULL(s.ShippedQty,0) AS ShippedQty,
                   s.OrderDate, s.RequestedDeliveryDate, s.PromisedDate, s.Status,
                   wo.WoNumber, wo.WoStatus, ISNULL(wo.WoCount,0) AS WoCount,
                   CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS ItemExists
            FROM   dbo.PP_CustomerOrder s
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = s.ItemNo
            OUTER APPLY (SELECT TOP 1 w.WoNumber, w.Status AS WoStatus,
                                (SELECT COUNT(*) FROM dbo.PP_WorkOrder x WHERE x.SoID = s.SoID AND x.Status <> 'Cancelled') AS WoCount
                         FROM dbo.PP_WorkOrder w WHERE w.SoID = s.SoID
                         ORDER BY w.CreatedTS DESC) wo
            WHERE  s.SapSyncedAt > DATEADD(day, -@D, SYSDATETIME())
               OR  s.OrderDate   > DATEADD(day, -@D, GETDATE())
            ORDER BY s.OrderDate DESC, s.SoNumber;
            """;
        return Query(sql, MapSo, ("@D", null, daysBack));
    }

    // ── PP-002 filtered read — customer/order-date range (SAP import grid) ──
    public List<SoRow> ListCustomerOrders(string customerId, DateTime? from, DateTime? to, int take = 500)
    {
        var sql = $$"""
            SELECT TOP ({{take}}) s.SoID, s.SoNumber, s.SoLineNo, s.CustomerID,
                   s.ItemNo, i.ItemName, i.CarType,
                   ISNULL(s.OrderQty,0)   AS OrderQty,
                   ISNULL(s.ShippedQty,0) AS ShippedQty,
                   s.OrderDate, s.RequestedDeliveryDate, s.PromisedDate, s.Status,
                   wo.WoNumber, wo.WoStatus, ISNULL(wo.WoCount,0) AS WoCount,
                   CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS ItemExists
            FROM   dbo.PP_CustomerOrder s
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = s.ItemNo
            OUTER APPLY (SELECT TOP 1 w.WoNumber, w.Status AS WoStatus,
                                (SELECT COUNT(*) FROM dbo.PP_WorkOrder x WHERE x.SoID = s.SoID AND x.Status <> 'Cancelled') AS WoCount
                         FROM dbo.PP_WorkOrder w WHERE w.SoID = s.SoID
                         ORDER BY w.CreatedTS DESC) wo
            WHERE  (@Cust = '' OR s.CustomerID = @Cust)
               AND (@From IS NULL OR s.OrderDate >= @From)
               AND (@To   IS NULL OR s.OrderDate <= @To)
            ORDER BY s.OrderDate DESC, s.SoNumber, s.SoLineNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Cust", SqlDbType.VarChar, 20).Value = customerId ?? "";
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = (object?)from ?? DBNull.Value;
        cmd.Parameters.Add("@To",   SqlDbType.Date).Value = (object?)to   ?? DBNull.Value;
        using var rdr = cmd.ExecuteReader();
        var list = new List<SoRow>();
        while (rdr.Read()) list.Add(MapSo(rdr));
        return list;
    }

    // FG shipment preview reads only orders due for the selected ship-date window.
    public List<SoRow> ListShipmentPlanOrders(DateTime shipFrom, DateTime shipTo)
    {
        const string sql = """
            SELECT s.SoID, s.SoNumber, s.SoLineNo, s.CustomerID,
                   s.ItemNo, i.ItemName, i.CarType,
                   ISNULL(s.OrderQty,0) AS OrderQty,
                   ISNULL(s.ShippedQty,0) AS ShippedQty,
                   s.OrderDate, s.RequestedDeliveryDate, s.PromisedDate, s.Status,
                   wo.WoNumber, wo.WoStatus, ISNULL(wo.WoCount,0) AS WoCount,
                   CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS ItemExists
            FROM dbo.PP_CustomerOrder s
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = s.ItemNo
            OUTER APPLY (SELECT TOP 1 w.WoNumber, w.Status AS WoStatus,
                                (SELECT COUNT(*) FROM dbo.PP_WorkOrder x WHERE x.SoID = s.SoID AND x.Status <> 'Cancelled') AS WoCount
                         FROM dbo.PP_WorkOrder w WHERE w.SoID = s.SoID
                         ORDER BY w.CreatedTS DESC) wo
            WHERE s.RequestedDeliveryDate >= @RequestedFrom
              AND s.RequestedDeliveryDate < @RequestedUntil
              AND ISNULL(s.OrderQty,0) > ISNULL(s.ShippedQty,0)
              AND (s.Status IS NULL OR UPPER(LTRIM(RTRIM(s.Status))) <> 'SHIPPED')
            ORDER BY s.RequestedDeliveryDate, s.SoNumber, s.SoLineNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@RequestedFrom", SqlDbType.Date).Value = shipFrom.Date.AddDays(1);
        cmd.Parameters.Add("@RequestedUntil", SqlDbType.Date).Value = shipTo.Date.AddDays(2);
        using var rdr = cmd.ExecuteReader();
        var list = new List<SoRow>();
        while (rdr.Read()) list.Add(MapSo(rdr));
        return list;
    }

    /// <summary>
    /// 수동 업로드 전 검사 — 올릴 수주 번호에 이미 연결된 WO(취소 제외). 같은 수주 번호를 다시 올리면 수량·납기만 바뀌고
    /// 기존 WO 는 그대로라 어긋나므로 화면이 새 번호로 올리도록 알린다. 결과는 <see cref="AMES.Data.Services.Upload.UploadWoConflictRules.ByOrder"/> 로 판정한다.
    /// </summary>
    public List<AMES.Data.Services.Upload.OrderWoConflict> ListOrderWoConflicts(string customerId, IEnumerable<string> soNumbers)
    {
        var sos = soNumbers.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var list = new List<AMES.Data.Services.Upload.OrderWoConflict>();
        if (sos.Count == 0) return list;
        const string sql = """
            SELECT s.SoNumber, s.SoLineNo, w.WoNumber, w.Status
            FROM   dbo.PP_CustomerOrder s
            JOIN   dbo.PP_WorkOrder w ON w.SoID = s.SoID AND w.Status <> 'Cancelled'
            WHERE  s.CustomerID = @Cust AND s.SoNumber IN (SELECT value FROM STRING_SPLIT(@Sos, '|'));
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Cust", "PP_CustomerOrder.CustomerID", customerId ?? "");
        ColumnParams.AddFilter(cmd, "@Sos", null, string.Join("|", sos));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetString(0), r.IsDBNull(1) ? null : r.GetInt32(1), r.GetString(2), r.GetString(3)));
        return list;
    }

    /// <summary>
    /// PP-002 SAP 구매오더(고객주문) 업서트 — (SoNumber, SoLineNo, CustomerID) 기준
    /// UPDATE, 없으면 INSERT. 신규 행은 Status='Open'으로 삽입, 기존 행의 Status는
    /// 보존(Confirmed 상태가 재임포트로 덮이지 않음). 매 실행 시 SapSyncedAt 갱신.
    /// </summary>
    public (int Inserted, int Updated) UpsertCustomerOrders(
        string customerId, IReadOnlyList<CustomerOrderImportRow> rows, string actor)
    {
        const string updSql = """
            UPDATE S
            SET    PlanHold = CASE WHEN ISNULL(S.OrderQty,-1) <> @OrderQty OR ISNULL(S.RequestedDeliveryDate,'19000101') <> ISNULL(@ReqDate,'19000101') THEN 0 ELSE S.PlanHold END,   -- 수량·납기가 바뀌어 다시 들어오면 검토 대기를 푼다
                   PlanHoldReason = CASE WHEN ISNULL(S.OrderQty,-1) <> @OrderQty OR ISNULL(S.RequestedDeliveryDate,'19000101') <> ISNULL(@ReqDate,'19000101') THEN NULL ELSE S.PlanHoldReason END,
                   PlanHoldBy = CASE WHEN ISNULL(S.OrderQty,-1) <> @OrderQty OR ISNULL(S.RequestedDeliveryDate,'19000101') <> ISNULL(@ReqDate,'19000101') THEN NULL ELSE S.PlanHoldBy END,
                   PlanHoldAt = CASE WHEN ISNULL(S.OrderQty,-1) <> @OrderQty OR ISNULL(S.RequestedDeliveryDate,'19000101') <> ISNULL(@ReqDate,'19000101') THEN NULL ELSE S.PlanHoldAt END,
                   ItemNo = @Item, OrderQty = @OrderQty,
                   ShippedQty = CASE WHEN @ShippedQty IS NULL THEN S.ShippedQty
                       WHEN @ShippedQty < COALESCE(S.ShippedQty,0)
                       AND EXISTS (SELECT 1 FROM dbo.FG_ShippingOrderLine L
                                   JOIN dbo.FG_ShippingOrder O ON O.OrderID=L.OrderID
                                   JOIN dbo.FG_Delivery D ON D.DeliveryID=O.DeliveryID
                                   WHERE L.SoID=S.SoID AND D.Status='Shipped')
                       THEN S.ShippedQty ELSE @ShippedQty END,
                   OrderDate = @OrderDate, RequestedDeliveryDate = @ReqDate,
                   SapSyncedAt = SYSDATETIME(),
                   ModifiedTS = SYSDATETIME(), ModifiedBy = @Actor
            OUTPUT inserted.SoID
            FROM dbo.PP_CustomerOrder S
            WHERE  SoNumber = @So AND ISNULL(SoLineNo,-1) = ISNULL(@Line,-1) AND CustomerID = @Cust;
            """;
        const string insSql = """
            INSERT INTO dbo.PP_CustomerOrder
                   (SoNumber, SoLineNo, CustomerID, ItemNo, OrderQty, ShippedQty,
                    OrderDate, RequestedDeliveryDate, Status, SapSyncedAt, CreatedBy)
            VALUES (@So, @Line, @Cust, @Item, @OrderQty, COALESCE(@ShippedQty, 0),
                    @OrderDate, @ReqDate,
                    -- 품목 마스터에 없는 품번(미등록)은 자동 확정에서 제외 — Open 으로 남겨 WO·BOM 전개가 일어나지 않게 한다
                    CASE WHEN @Status = 'Confirmed' AND NOT EXISTS (SELECT 1 FROM dbo.MD_Item WHERE ItemNo = @Item) THEN 'Open' ELSE @Status END,
                    SYSDATETIME(), @Actor);
            """;

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            // Use the same lock order as shipment confirmation before touching SO rows.
            // Imported totals may lag local shipments; lowering them needs explicit reconciliation.
            FinishedGoodsRepository.Gate(conn, tx);
            // PP-002 자동 확정 — 같은 트랜잭션에서 읽어 신규 행만 Confirmed 로 넣는다(기존 행 갱신은 상태 유지).
            // 세 유입 경로(엑셀 업로드·API 가져오기·PO Sync 워커)가 모두 이 메서드를 타므로 호출자는 플래그를 몰라도 된다.
            var autoConfirm = ReadSoAutoConfirm(conn, tx);

            using var upd = new SqlCommand(updSql, conn, tx);
            using var ins = new SqlCommand(insSql, conn, tx);
            ins.Parameters.Add("@Status", SqlDbType.VarChar, 20).Value = autoConfirm ? "Confirmed" : "Open";
            foreach (var c in new[] { upd, ins })
            {
                c.Parameters.Add("@So",   SqlDbType.VarChar, 20);
                c.Parameters.Add("@Line", SqlDbType.Int);
                c.Parameters.Add("@Cust", SqlDbType.VarChar, 20);
                c.Parameters.Add("@Item", SqlDbType.VarChar, 20);
                c.Parameters.Add("@OrderQty",   SqlDbType.Decimal).Precision = 14;
                c.Parameters["@OrderQty"].Scale = 3;
                c.Parameters.Add("@ShippedQty", SqlDbType.Decimal).Precision = 14;
                c.Parameters["@ShippedQty"].Scale = 3;
                c.Parameters.Add("@OrderDate", SqlDbType.Date);
                c.Parameters.Add("@ReqDate",   SqlDbType.Date);
                c.Parameters.Add("@Actor",  SqlDbType.VarChar,   20);
                c.Parameters["@Cust"].Value  = customerId;
                c.Parameters["@Actor"].Value = actor;
            }

            int inserted = 0, updated = 0;
            foreach (var r in rows)
            {
                foreach (var c in new[] { upd, ins })
                {
                    c.Parameters["@So"].Value         = r.SoNumber;
                    c.Parameters["@Line"].Value       = (object?)r.SoLineNo ?? DBNull.Value;
                    c.Parameters["@Item"].Value       = r.ItemNo;
                    c.Parameters["@OrderQty"].Value   = r.OrderQty;
                    c.Parameters["@ShippedQty"].Value = (object?)r.ShippedQty ?? DBNull.Value;
                    c.Parameters["@OrderDate"].Value  = (object?)r.OrderDate ?? DBNull.Value;
                    c.Parameters["@ReqDate"].Value    = (object?)r.RequestedDeliveryDate ?? DBNull.Value;
                }

                var hit = upd.ExecuteScalar();
                if (hit is null || hit is DBNull)
                {
                    ins.ExecuteNonQuery();
                    inserted++;
                }
                else updated++;
            }
            tx.Commit();
            return (inserted, updated);
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    // ── PP-003 Plan Confirm — list supply plans with line count rollup ──
    public List<SupplyPlanRow> ListSupplyPlans(int topN = 30)
    {
        var sql = $$"""
            SELECT TOP ({{topN}}) p.PlanID, p.PlanCode, p.PlanPeriod, p.Status,
                   (SELECT COUNT(*)            FROM dbo.PP_SupplyPlanDetail d WHERE d.PlanID = p.PlanID) AS LineCount,
                   ISNULL((SELECT SUM(d.PlannedQty) FROM dbo.PP_SupplyPlanDetail d WHERE d.PlanID = p.PlanID), 0) AS TotalPlannedQty
            FROM   dbo.PP_SupplyPlan p
            ORDER BY p.PlanPeriod DESC, p.PlanID DESC;
            """;
        return Query(sql, r => new SupplyPlanRow(
            (int)r["PlanID"], r["PlanCode"] as string, r["PlanPeriod"] as DateTime?,
            r["Status"] as string, (int)r["LineCount"],
            r.GetDecimal(r.GetOrdinal("TotalPlannedQty"))));
    }

    /// <summary>
    /// PP-003 검토 대기 — 확정 수주를 보류(hold=true)하거나 풀어(false) 계획 확정 목록에서 숨기거나 되살린다.
    /// 수주 상태는 그대로이고 확정(Confirmed) 수주만 바뀐다. 바뀐 줄 수를 돌려준다.
    /// </summary>
    public int SetPlanHold(IReadOnlyList<int> soIds, bool hold, string? reason, string actor)
    {
        if (soIds.Count == 0) return 0;
        const string sql = """
            UPDATE dbo.PP_CustomerOrder
            SET    PlanHold = @Hold,
                   PlanHoldReason = CASE WHEN @Hold = 1 THEN @Reason ELSE NULL END,
                   PlanHoldBy = CASE WHEN @Hold = 1 THEN @Actor ELSE NULL END,
                   PlanHoldAt = CASE WHEN @Hold = 1 THEN SYSDATETIME() ELSE NULL END,
                   ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  Status = 'Confirmed' AND PlanHold <> @Hold
              AND  SoID IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@Ids, ','));
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Hold", SqlDbType.Bit).Value = hold;
        ColumnParams.Add(cmd, "@Reason", "PP_CustomerOrder.PlanHoldReason", string.IsNullOrWhiteSpace(reason) ? null : reason.Trim());
        ColumnParams.Add(cmd, "@Actor", "PP_CustomerOrder.PlanHoldBy", actor);
        ColumnParams.AddFilter(cmd, "@Ids", null, string.Join(",", soIds.Distinct()));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>PP-003 「검토 대기 보기」 버튼의 건수 — 같은 고객·납기 조건의 보류 수주 수.</summary>
    public int CountPlanHeld(string customerId, DateTime? dueFrom, DateTime? dueTo)
    {
        const string sql = """
            SELECT COUNT(*) FROM dbo.PP_CustomerOrder s
            WHERE  s.Status = 'Confirmed' AND s.PlanHold = 1
              AND (@Cust = '' OR s.CustomerID = @Cust)
              AND (@From IS NULL OR s.RequestedDeliveryDate >= @From)
              AND (@To   IS NULL OR s.RequestedDeliveryDate <= @To);
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Cust", SqlDbType.VarChar, 20).Value = customerId ?? "";
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = (object?)dueFrom ?? DBNull.Value;
        cmd.Parameters.Add("@To", SqlDbType.Date).Value = (object?)dueTo ?? DBNull.Value;
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>완제품 재고 한 묶음 — 같은 팔레트·위치·수주·작업지시로 만들어진 재고의 합. 수주·작업지시를 모르는 재고(수동 입고 등)는 SoId·WoNumber 가 null.</summary>
    public sealed record FgStockOriginRow(string? PalletNo, string? LocationNo, decimal Qty, int LotCount,
        int? SoId, string? SoNumber, int? SoLineNo, string? WoNumber, string? WoStatus);

    /// <summary>
    /// PP-003 순수요의 완제품 재고 내역 — 재고 행(WH_Inventory, 위치 무관·양수·반품 검사 대기 제외: 순수요와 같은 기준)을
    /// LOT(tbl_Lot)→작업지시→수주로 이어 어떤 수주·작업지시로 만든 재고인지 보인다.
    /// </summary>
    public List<FgStockOriginRow> ListFgStockOrigins(string itemNo)
    {
        const string sql = """
            SELECT i.PalletNo, i.LocationNo, SUM(i.Qty) AS Qty, COUNT(*) AS LotCount,
                   o.SoID, o.SoNumber, o.SoLineNo, w.WoNumber, w.Status AS WoStatus
            FROM   dbo.WH_Inventory i
            LEFT JOIN dbo.tbl_Lot l ON l.LotCode = i.LotNo
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            LEFT JOIN dbo.PP_CustomerOrder o ON o.SoID = w.SoID
            WHERE  i.PartNo COLLATE DATABASE_DEFAULT = @Item COLLATE DATABASE_DEFAULT AND i.Qty > 0
              AND  NOT EXISTS (SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo = i.LotNo AND R.Status IN ('Open','Inspecting'))
            GROUP  BY i.PalletNo, i.LocationNo, o.SoID, o.SoNumber, o.SoLineNo, w.WoNumber, w.Status
            ORDER  BY MIN(i.ReceivedAt) DESC, i.PalletNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Item", "WH_Inventory.PartNo", itemNo ?? "");
        using var r = cmd.ExecuteReader();
        var list = new List<FgStockOriginRow>();
        while (r.Read())
            list.Add(new(r["PalletNo"] as string, r["LocationNo"] as string, r.GetDecimal(2), r.GetInt32(3),
                r["SoID"] as int?, r["SoNumber"] as string, r["SoLineNo"] as int?, r["WoNumber"] as string, r["WoStatus"] as string));
        return list;
    }

    /// <summary>품번별 완제품 재고 요약 — 수량 합과 팔렛 수(ListFgStockOrigins 와 같은 기준: 양수·위치 무관·반품 검사 대기 제외). FG-02 출하 오더 생성 팝업용.</summary>
    public Dictionary<string, (decimal Qty, int Pallets)> ListFgStockSummary()
    {
        const string sql = """
            SELECT i.PartNo, SUM(i.Qty) AS Qty, COUNT(DISTINCT i.PalletNo) AS Pallets
            FROM   dbo.WH_Inventory i
            WHERE  i.Qty > 0 AND i.PartNo IS NOT NULL
              AND  NOT EXISTS (SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo = i.LotNo AND R.Status IN ('Open','Inspecting'))
            GROUP  BY i.PartNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 60 };
        using var r = cmd.ExecuteReader();
        var d = new Dictionary<string, (decimal, int)>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) d[(string)r["PartNo"]] = (r.GetDecimal(1), r.GetInt32(2));
        return d;
    }

    // ── PP-003 계획 확정 — WO 미생성 확정 수주 후보 (납기·고객 필터) ───────
    // includeIssued = 수주 수량만큼 WO 가 다 발행된 확정 수주도 함께 (조회용, 선택 불가)
    public List<PlanLineRow> ListPlanCandidates(string customerId, DateTime? dueFrom, DateTime? dueTo, int take = 500, bool includeIssued = false, bool includeHeld = false)
    {
        var sql = $$"""
            SELECT TOP ({{take}}) s.SoID, s.SoNumber, s.SoLineNo, s.CustomerID,
                   s.ItemNo, i.ItemName,
                   ISNULL(s.OrderQty,0) AS OrderQty,
                   ISNULL(fg.OnHand,0)  AS FgOnHand,
                   s.RequestedDeliveryDate AS DueDate,
                   CASE WHEN i.ItemNo IS NULL THEN 0 ELSE 1 END AS ItemExists,
                   i.RoutingType,
                   ln.LineID AS LineId,
                   ISNULL(iss.Qty,0) AS IssuedQty, s.PlanHold, s.PlanHoldReason
            FROM   dbo.PP_CustomerOrder s
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = s.ItemNo
            OUTER APPLY (SELECT SUM(ISNULL(w.OrderQty,0)) AS Qty FROM dbo.PP_WorkOrder w
                         WHERE w.SoID = s.SoID AND w.Status <> 'Cancelled') iss
            -- 완제품 재고 = 통합재고 양수 수량, 위치 무관(PP-APS ReadFgStock 과 같은 기준 — 10-27, POP 이 실었지만 아직 입고 안 한 팔레트 포함)
            OUTER APPLY (SELECT SUM(f.Qty) AS OnHand FROM dbo.WH_Inventory f
                         WHERE f.PartNo COLLATE DATABASE_DEFAULT = s.ItemNo COLLATE DATABASE_DEFAULT
                           AND f.Qty>0
                           AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=f.LotNo AND R.Status IN('Open','Inspecting'))) fg
            OUTER APPLY (SELECT TOP 1 r.LineID FROM dbo.PP_WorkOrderRouting r
                         JOIN dbo.PP_WorkOrder w2 ON w2.WoID = r.WoID
                         WHERE w2.ItemNo = s.ItemNo AND r.LineID IS NOT NULL
                         ORDER BY w2.CreatedTS DESC, r.StepSeq) ln
            WHERE  s.Status = 'Confirmed'
               AND (   (s.PlanHold = 1 AND @Held = 1)                                                       -- 검토 대기 보기를 켜면 보류한 수주도 함께
                    OR (s.PlanHold = 0 AND (@All = 1 OR ISNULL(s.OrderQty,0) - ISNULL(iss.Qty,0) > 0)))   -- 기본: 보류 아닌 잔량 있는 수주(분할 발행 가능), @All 이면 발행 완료 수주도
               AND (@Cust = '' OR s.CustomerID = @Cust)
               AND (@From IS NULL OR s.RequestedDeliveryDate >= @From)
               AND (@To   IS NULL OR s.RequestedDeliveryDate <= @To)
            ORDER BY s.RequestedDeliveryDate, s.SoNumber, s.SoLineNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Cust", SqlDbType.VarChar, 20).Value = customerId ?? "";
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = (object?)dueFrom ?? DBNull.Value;
        cmd.Parameters.Add("@To",   SqlDbType.Date).Value = (object?)dueTo   ?? DBNull.Value;
        cmd.Parameters.Add("@All",  SqlDbType.Bit).Value  = includeIssued;
        cmd.Parameters.Add("@Held", SqlDbType.Bit).Value  = includeHeld;
        using var rdr = cmd.ExecuteReader();
        var list = new List<PlanLineRow>();
        while (rdr.Read())
            list.Add(new PlanLineRow(
                (int)rdr["SoID"], rdr["SoNumber"] as string, rdr["SoLineNo"] as int?, rdr["CustomerID"] as string,
                rdr["ItemNo"] as string ?? "", rdr["ItemName"] as string,
                rdr.GetDecimal(rdr.GetOrdinal("OrderQty")),
                rdr.GetDecimal(rdr.GetOrdinal("FgOnHand")),
                rdr["DueDate"] as DateTime?, (int)rdr["ItemExists"] == 1,
                rdr["LineId"] as string, null,
                rdr["RoutingType"] as string,
                rdr.GetDecimal(rdr.GetOrdinal("IssuedQty")),
            Convert.ToBoolean(rdr["PlanHold"]), rdr["PlanHoldReason"] as string));
        rdr.Close();

        var load = ReadWeekLoad(conn, list.Select(r => r.LineId).OfType<string>().Distinct());
        return list.Select(r => r.LineId is string l && load.TryGetValue(l, out var pct) ? r with { LineLoadPct = pct } : r).ToList();
    }

    public const int LoadWindowDays = 7;

    /// <summary>
    /// 라인별 주간 부하 — 오늘부터 7일 중 근무일의 WO 슬롯 분 ÷ 가동 분(PM 제외). 능력 해석은 보드·스케줄러와 같은
    /// ReadDayCapacity 를 쓴다. 예전 "열린 WO 수량 ÷ DailyCap×7" 은 사이클을 무시해 사이클이 긴 품번의 부하가 보이지 않았다.
    /// 가동 분이 0 이면 null.
    /// </summary>
    static Dictionary<string, int?> ReadWeekLoad(SqlConnection conn, IEnumerable<string> lineIds)
    {
        var lines = lineIds.ToList();
        var map   = new Dictionary<string, int?>();
        if (lines.Count == 0) return map;

        var today = ReadNow(conn, null).Date;
        var cal   = new WorkdayCalendar(ReadCalendar(conn, null, today, today.AddDays(LoadWindowDays)));
        foreach (var line in lines)
        {
            int operating = 0, wo = 0;
            for (var d = today; d < today.AddDays(LoadWindowDays); d = d.AddDays(1))
            {
                if (!cal.IsWorkday(d)) continue;
                var cap = LineScheduleRepository.ReadDayCapacity(conn, null, line, d);
                operating += cap.OperatingMin;
                wo        += cap.WoLoadMin;
            }
            map[line] = operating > 0 ? (int)(wo * 100L / operating) : null;
        }
        return map;
    }

    /// <summary>
    /// PP-003 선택 확정 수주 → Draft 작업지시 일괄 생성. 확정·품목마스터 존재·라우팅 지정 건만 삽입.
    /// 수량 = (useNetReq ? 수주 − FG재고 : 수주) − 기발행 WO 수량(취소 제외). 0 이하 건 skip — 같은 수주에 WO 를 나눠 낼 수 있다.
    /// WoNumber = WO-yyyyMMdd-NNN. 생성된 WoNumber 목록 반환.
    /// </summary>
    public List<string> CreateWorkOrdersForOrders(IReadOnlyList<int> soIds, string actor, bool useNetReq = false)
    {
        var created = new List<string>();
        if (soIds.Count == 0) return created;

        var prefix = $"WO-{DbClock.Today:yyyyMMdd}-";
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            var seq = NextWoSeq(conn, tx, prefix);
            using var ins = BuildInsertWoForOrder(conn, tx, actor, useNetReq);
            foreach (var soId in soIds)
            {
                var wo = $"{prefix}{(seq + 1):D3}";
                if (ExecInsertWoForOrder(ins, wo, soId, null) is not null) { created.Add(wo); seq++; }
            }
            tx.Commit();
            return created;
        }
        catch { tx.Rollback(); throw; }
    }

    // ── PP-003 계획 확정 + 마감일 기준 자동 배치 ─────────────────────────
    /// <summary>라인 필수 단계 하나의 라인 선택. 날짜·분은 패커가 정한다.</summary>
    public sealed record StepChoice(int StepSeq, string LineId);
    /// <param name="Qty">직접 입력 수량. null 이면 useNetReq 기준(순수요/수주량)에서 기발행분을 뺀 잔량. 수주량 초과 허용.</param>
    /// <param name="StartAt">품목별 시작 지정 — 이 시각 이후에 배치한다(null = 자동). 지정한 수주는 자동 수주 뒤에 배치한다.</param>
    public sealed record OrderPlan(int SoId, IReadOnlyList<StepChoice> Steps, decimal? Qty = null, DateTime? StartAt = null);

    /// <summary>
    /// 수주의 배치 시작 바닥(일자, 분). 지정이 없으면 일괄 시작(batchDay, batchMin), 있으면 지정 시각 —
    /// 일괄 시작일보다 앞서도 되지만 지난 시각은 지금으로 당긴다. PP-003 다이얼로그 미리보기도 같은 규칙을 쓴다.
    /// </summary>
    public static (DateTime Day, int Min) StartFloor(DateTime? startAt, DateTime now, DateTime batchDay, int batchMin)
    {
        if (startAt is not { } at) return (batchDay.Date, batchMin);
        if (at < now) at = now;
        return (at.Date, at.Hour * 60 + at.Minute);
    }

    public sealed record OrderOutcome(string WoNumber, int SoId, DateTime? Deadline, DateTime? DueDate,
                                      IReadOnlyList<DeadlinePacker.Placement> Placements,
                                      IReadOnlyList<DeadlinePacker.StepShortfall> Shortfalls,
                                      IReadOnlyList<DeadlinePacker.MoldChange> MoldChanges)
    {
        public DateTime? FirstDate => Placements.Count == 0 ? null : Placements.Min(p => p.Date);
        public DateTime? LastDate  => Placements.Count == 0 ? null : Placements.Max(p => p.Date);
        public decimal   LateQty   => Placements.Where(p => p.Late).Sum(p => p.Qty);
        public decimal   ShortQty  => Shortfalls.Sum(s => s.Qty);
    }

    /// <summary>계획에서 제외된 수주. Reason = RejectNoMold(코어 품번에 금형 매핑 없음) / RejectNoCore(BOM 에서 코어를 못 정함) / RejectNoLotPrefix(LOT 공정 단계 라인에 LOT PREFIX 없음).</summary>
    public sealed record RejectedOrder(int SoId, string? SoNumber, string? ItemNo, string Reason);
    public const string RejectNoMold = "NoMold";
    public const string RejectNoCore = "NoCore";
    /// <summary>LOT 을 발행하는 공정 단계의 라인에 LOT PREFIX 가 없다(10-23, LotPrefixRules) — 릴리스하면 POP 이 LOT 을 만들 수 없다.</summary>
    public const string RejectNoLotPrefix = "NoLotPrefix";

    public sealed record ScheduledCreateResult(List<OrderOutcome> Orders, List<RejectedOrder> Rejected)
    {
        public int Created       => Orders.Count;
        public int Late          => Orders.Count(o => o.LateQty  > 0);
        public int Short         => Orders.Count(o => o.ShortQty > 0);
        public int RejectedCount => Rejected.Count;
    }

    public const string BufferWorkdaysKey = "PP_PROD_BUFFER_WORKDAYS";
    public const int    BufferWorkdaysDefault = 3;

    /// <summary>
    /// PP-003 일괄 생성(스케줄 포함). 수주를 납기 오름차순으로 돌며 WO 생성(ProdDeadline = 납기 − 버퍼 근무일) →
    /// Release(단계 행, 계획의 라인) → DeadlinePacker 가 정한 슬롯을 PP_LineSchedule(DRAFT) 에 추가.
    /// 전체가 한 트랜잭션이라 라인 검증 실패는 배치 전체 롤백. 자리가 모자란 수량은 Shortfall 로 보고하고 WO 는 Released 로 남긴다.
    /// startDate 가 오늘보다 뒤면 그 날부터 배치(테스트·미래 계획용), 아니면 서버 현재 시각 이후부터.
    /// INJ 단계는 MoldResolver 로 금형을 정하고 직전 금형과 다르면 EntryType='MC' 행을 슬롯 앞에 넣으며,
    /// 활성 MD_MoldItem 이 없는 품번의 수주는 WO 를 만들지 않고 Rejected(NoMold) 로 돌려준다.
    /// </summary>
    public ScheduledCreateResult CreateScheduledWorkOrders(IReadOnlyList<OrderPlan> plans, string actor,
                                                           bool useNetReq = false, DateTime? startDate = null)
    {
        var orders   = new List<OrderOutcome>();
        var rejected = new List<RejectedOrder>();
        if (plans.Count == 0) return new(orders, rejected);

        var prefix = $"WO-{DbClock.Today:yyyyMMdd}-";
        using var conn = _f.OpenConnection();
        // PP-003 다이얼로그 미리보기도 같은 메서드로 읽으므로 둘의 값이 반드시 일치해야 한다.
        int bufferDays = new SysRepository(_f).GetConfigInt(BufferWorkdaysKey, BufferWorkdaysDefault);
        using var tx = conn.BeginTransaction();
        try
        {
            LockWoCreation(conn, tx);
            var now   = ReadNow(conn, tx);
            var today = now.Date;
            int nowMin = now.Hour * 60 + now.Minute;
            if (startDate is { } sd && sd.Date > today) { today = sd.Date; nowMin = 0; }

            var so       = ReadOrderKeys(conn, tx, plans.Select(p => p.SoId));
            var lastDue  = so.Values.Select(v => v.Due).Where(d => d is not null).DefaultIfEmpty(today).Max() ?? today;
            var lastStart = plans.Select(p => p.StartAt?.Date).Max() is { } ls && ls > today ? ls : today;
            var calEnd   = lastDue > lastStart.AddDays(61) ? lastDue.AddDays(1) : lastStart.AddDays(61);
            var cal      = new WorkdayCalendar(ReadCalendar(conn, tx, now.Date.AddDays(-1), calEnd));
            var dailyCap = ReadDailyCap(conn, tx);
            var days = new DeadlinePacker.DayStateCache(
                (line, date) => LineScheduleRepository.ReadDayCapacity(conn, tx, line, date),
                (line, date) => LineScheduleRepository.LineLastMoldBefore(conn, tx, line, date));

            // 순방향 탐욕 채움은 순서에 민감하다 — 급한 납기부터(EDD). 그리드 정렬과 무관하게 서버가 정한다.
            // 시작을 지정한 수주는 자동 수주 뒤에 지정 시각순으로 — 배치 순서 = 시간 순서라야 금형 교체 판정이 맞는다.
            var ordered = plans
                .OrderBy(p => p.StartAt ?? DateTime.MinValue)
                .ThenBy(p => so.TryGetValue(p.SoId, out var k) && k.Due is DateTime d ? d : DateTime.MaxValue)
                .ThenBy(p => so.TryGetValue(p.SoId, out var k) ? k.SoNumber : null)
                .ThenBy(p => so.TryGetValue(p.SoId, out var k) ? k.SoLineNo : null)
                .ToList();

            var seq = NextWoSeq(conn, tx, prefix);
            using var ins = BuildInsertWoForOrder(conn, tx, actor, useNetReq);
            var siblingSlots = new List<SiblingSlot>();   // 이 일괄 생성에서 앞 수주가 시간을 받은 사출 슬롯 — 같은 금형·색상 형제 품번이 얹는다
            foreach (var plan in ordered)
            {
                if (so.GetValueOrDefault(plan.SoId) is not { } key) continue;
                DateTime? deadline = key.Due is DateTime due ? cal.SubtractWorkdays(due, bufferDays) : null;

                // 템플릿은 WO 생성 전에 품목·라우팅으로 읽는다 — 금형 거부는 WO 를 만들기 전에 판정해야 한다
                var template = key.ItemNo is null || key.RoutingType is null
                    ? new List<WorkOrderRepository.RoutingStepPreview>()
                    : WorkOrderRepository.ReadPreview(conn, tx, key.ItemNo, key.RoutingType);
                if (template.Any(t => t.NoCore))
                {
                    rejected.Add(new RejectedOrder(plan.SoId, key.SoNumber, key.ItemNo, RejectNoCore));
                    continue;
                }
                if (template.Any(t => t.BlockedByPrefix(plan.Steps.FirstOrDefault(s => s.StepSeq == t.StepSeq)?.LineId)))
                {
                    rejected.Add(new RejectedOrder(plan.SoId, key.SoNumber, key.ItemNo, RejectNoLotPrefix));
                    continue;
                }
                var molds = ResolveMolds(conn, tx, template, plan.Steps, days, today);
                if (molds.Values.Any(m => m is null))
                {
                    rejected.Add(new RejectedOrder(plan.SoId, key.SoNumber, key.ItemNo, RejectNoMold));
                    continue;
                }

                var wo = $"{prefix}{(seq + 1):D3}";
                if (ExecInsertWoForOrder(ins, wo, plan.SoId, deadline, plan.Qty) is not (int woId, decimal qty)) continue;
                seq++;

                var choices  = template.Select(t => new WorkOrderRepository.StepLineChoice(
                        t.StepSeq, plan.Steps.FirstOrDefault(s => s.StepSeq == t.StepSeq)?.LineId))
                    .ToList();
                if (WorkOrderRepository.ReleaseCore(conn, tx, woId, choices, actor) == 0)
                    throw new InvalidOperationException($"{wo}: release failed.");

                var demands = plan.Steps.OrderBy(s => s.StepSeq).Select(s =>
                    {
                        var mold = molds.GetValueOrDefault(s.StepSeq);
                        return new DeadlinePacker.StepDemand(
                            s.StepSeq, s.LineId, qty,
                            template.FirstOrDefault(t => t.StepSeq == s.StepSeq)?.StdCycleSec,
                            dailyCap.GetValueOrDefault(s.LineId),
                            mold?.MoldId, mold?.ChangeMin ?? 0);
                    })
                    .ToList();

                // 같은 금형·색상으로 한 샷에 함께 찍히는 형제 품번(LH/RH)이 앞 수주에서 이미 시간을 받았으면 그 슬롯에 0분 슬롯으로 얹는다 —
                // 전에는 수주마다 사출 시간을 따로 잡아 2캐비티 금형이 실제의 두 배 시간을 썼다(10-27, APS 형제 규칙과 같음). 전량이 덮일 때만 얹는다
                var (floorDay, floorMin) = StartFloor(plan.StartAt, now, today, nowMin);
                var riders = new List<DeadlinePacker.Placement>();
                var first  = demands.FirstOrDefault();
                var firstT = first is null ? null : template.FirstOrDefault(t => t.StepSeq == first.StepSeq);
                var firstM = first is null ? null : molds.GetValueOrDefault(first.StepSeq);
                if (first is not null && firstT is not null && firstM is not null && MoldResolver.NeedsMold(firstT.ProcessCode)
                    && TryRideSiblings(siblingSlots, first.LineId, firstM.MoldId, firstM.Color, firstT.ItemNo, qty, floorDay, first.StepSeq, plan.StartAt is null ? null : floorMin) is { } ride)
                {
                    foreach (var r in ride)
                        LineScheduleRepository.AppendWoSlot(conn, tx, r.LineId, r.Date, days.Get(r.LineId, r.Date).PatternId,
                                                            woId, r.StartMin, r.StartMin, r.Qty, null, actor, r.ItemNo);
                    riders.AddRange(ride);
                    demands = demands.Skip(1).ToList();
                }
                var startDay = riders.Count > 0 && riders[0].Date > floorDay ? riders[0].Date : floorDay;
                var startMin = riders.Count == 0 ? floorMin : startDay > floorDay ? riders[0].StartMin : Math.Max(floorMin, riders[0].StartMin);

                var packed = demands.Count == 0
                    ? new DeadlinePacker.Result(Array.Empty<DeadlinePacker.Placement>(), Array.Empty<DeadlinePacker.StepShortfall>(), Array.Empty<DeadlinePacker.MoldChange>())
                    : DeadlinePacker.Pack(demands, startDay, startMin, deadline, key.Due, cal, days);
                foreach (var m in packed.MoldChanges)
                    LineScheduleRepository.AppendMoldChangeSlot(conn, tx, m.LineId, m.Date, days.Get(m.LineId, m.Date).PatternId,
                                                                woId, m.FromMoldId, m.ToMoldId, m.StartMin, m.EndMin, actor);
                foreach (var p in packed.Placements)
                    LineScheduleRepository.AppendWoSlot(conn, tx, p.LineId, p.Date, days.Get(p.LineId, p.Date).PatternId,
                                                        woId, p.StartMin, p.EndMin, p.Qty, p.MoldId, actor);
                if (riders.Count == 0 && first is not null && firstT is not null && firstM is not null && MoldResolver.NeedsMold(firstT.ProcessCode))
                    siblingSlots.AddRange(packed.Placements
                        .Where(p => p.StepSeq == first.StepSeq && p.EndMin > p.StartMin)
                        .Select(p => new SiblingSlot(p.LineId, p.Date, p.StartMin, p.Qty, firstM.MoldId, firstM.Color, firstT.ItemNo)));

                orders.Add(new OrderOutcome(wo, plan.SoId, deadline, key.Due, riders.Concat(packed.Placements).ToList(), packed.Shortfalls, packed.MoldChanges));
            }
            tx.Commit();
            return new(orders, rejected);
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>PP-003 일괄 생성 안에서 시간을 받은 사출 슬롯 — Used = 형제 품번별로 이미 얹은 수량.</summary>
    sealed record SiblingSlot(string LineId, DateTime Date, int StartMin, decimal Qty, string MoldId, string? Color, string ItemNo)
    {
        public Dictionary<string, decimal> Used { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 같은 라인·금형·색상의 다른 품번 슬롯(오늘 이후)이 남은 몫으로 qty 를 전부 덮으면 날짜·시각 순으로 나눠 얹을 0분 슬롯 목록, 아니면 null.
    /// 한 샷에 형제 품번이 같이 나오므로 덮는 양 = 그 슬롯 수량(2캐비티 LH/RH 는 캐비티가 같다).
    /// </summary>
    static List<DeadlinePacker.Placement>? TryRideSiblings(List<SiblingSlot> slots, string lineId, string moldId, string? color,
                                                           string itemNo, decimal qty, DateTime today, int stepSeq, int? notBeforeMin = null)
    {
        var cands = slots.Where(x => string.Equals(x.LineId, lineId, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(x.MoldId, moldId, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(x.Color ?? "", color ?? "", StringComparison.OrdinalIgnoreCase)
                                  && !string.Equals(x.ItemNo, itemNo, StringComparison.OrdinalIgnoreCase)
                                  && (x.Date > today.Date || (x.Date == today.Date && (notBeforeMin is not int nb || x.StartMin >= nb))))
                         .OrderBy(x => x.Date).ThenBy(x => x.StartMin).ToList();
        if (qty <= 0 || cands.Sum(x => x.Qty - x.Used.GetValueOrDefault(itemNo)) < qty) return null;
        var list = new List<DeadlinePacker.Placement>();
        decimal rest = qty;
        foreach (var c in cands)
        {
            if (rest <= 0) break;
            var take = Math.Min(rest, c.Qty - c.Used.GetValueOrDefault(itemNo));
            if (take <= 0) continue;
            c.Used[itemNo] = c.Used.GetValueOrDefault(itemNo) + take;
            list.Add(new DeadlinePacker.Placement(stepSeq, c.LineId, c.Date, c.StartMin, c.StartMin, take, false, null, 0, itemNo));
            rest -= take;
        }
        return list;
    }

    internal static DateTime ReadNow(SqlConnection conn, SqlTransaction? tx)
    {
        using var cmd = new SqlCommand("SELECT SYSDATETIME();", conn, tx);
        return (DateTime)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// 코어 공정 단계마다 금형을 정한다(키 = StepSeq). 후보는 그 단계의 생산 품번(코어)으로 읽는다.
    /// 후보가 없으면 값이 null — 호출부가 그 수주를 거부한다. 직전 금형은 그 라인의 "오늘 꼬리"(이미 배치된 앞 수주 포함) 기준.
    /// 미리보기(PlanConfirmBatchDialog)도 같은 규칙.
    /// </summary>
    static Dictionary<int, MoldResolver.MoldCandidate?> ResolveMolds(SqlConnection conn, SqlTransaction tx,
        List<WorkOrderRepository.RoutingStepPreview> template, IReadOnlyList<StepChoice> steps,
        DeadlinePacker.IDayState days, DateTime today)
    {
        var map = new Dictionary<int, MoldResolver.MoldCandidate?>();
        foreach (var s in steps)
        {
            var t = template.FirstOrDefault(x => x.StepSeq == s.StepSeq);
            if (t is null || !MoldResolver.NeedsMold(t.ProcessCode)) continue;
            var cands = MasterDataRepository.ReadMoldCandidates(conn, tx, t.ItemNo, s.LineId);
            map[s.StepSeq] = MoldResolver.Choose(cands, days.LastMoldId(s.LineId, today));
        }
        return map;
    }

    sealed record OrderKey(DateTime? Due, string? SoNumber, int? SoLineNo, string? ItemNo, string? RoutingType);

    static Dictionary<int, OrderKey> ReadOrderKeys(SqlConnection conn, SqlTransaction tx, IEnumerable<int> soIds)
    {
        var ids = soIds.Distinct().ToList();
        var map = new Dictionary<int, OrderKey>();
        if (ids.Count == 0) return map;
        // ids 는 정수 ID 만 이어 붙이므로 인젝션 여지가 없다.
        var sql = $"""
            SELECT s.SoID, s.RequestedDeliveryDate, s.SoNumber, s.SoLineNo, s.ItemNo, i.RoutingType
            FROM   dbo.PP_CustomerOrder s LEFT JOIN dbo.MD_Item i ON i.ItemNo = s.ItemNo
            WHERE  s.SoID IN ({string.Join(",", ids)});
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
            map[(int)rdr["SoID"]] = new OrderKey(rdr["RequestedDeliveryDate"] as DateTime?, rdr["SoNumber"] as string,
                                                 rdr["SoLineNo"] as int?, rdr["ItemNo"] as string, rdr["RoutingType"] as string);
        return map;
    }

    internal static List<(DateTime Date, string? DayType)> ReadCalendar(SqlConnection conn, SqlTransaction? tx, DateTime from, DateTime to)
    {
        using var cmd = new SqlCommand("""
            SELECT CalendarDate, DayType FROM dbo.SYS_FactoryCalendar
            WHERE  CalendarDate BETWEEN @From AND @To AND CalendarDate IS NOT NULL;
            """, conn, tx);
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = from.Date;
        cmd.Parameters.Add("@To",   SqlDbType.Date).Value = to.Date;
        using var rdr = cmd.ExecuteReader();
        var list = new List<(DateTime, string?)>();
        while (rdr.Read()) list.Add(((DateTime)rdr["CalendarDate"], rdr["DayType"] as string));
        return list;
    }

    internal static Dictionary<string, int?> ReadDailyCap(SqlConnection conn, SqlTransaction tx)
    {
        using var cmd = new SqlCommand("SELECT LineID, DailyCap FROM dbo.MD_Line;", conn, tx);
        using var rdr = cmd.ExecuteReader();
        var map = new Dictionary<string, int?>();
        while (rdr.Read()) map[(string)rdr["LineID"]] = rdr["DailyCap"] is int dc ? dc : null;
        return map;
    }

    const string InsertWoForOrderSql = """
        INSERT INTO dbo.PP_WorkOrder
               (WoNumber, SoID, ItemNo, OrderQty, OpenQty, DueDate, ProdDeadline, RoutingType, Status, SourceType, SourceRef, CreatedBy, CreatedTS)
        OUTPUT INSERTED.WoID, INSERTED.OrderQty
        SELECT @Wo, s.SoID, s.ItemNo, q.Qty, q.Qty, s.RequestedDeliveryDate, @Deadline, i.RoutingType,
               'Draft', 'PLAN003', @Ref, @Actor, SYSDATETIME()
        FROM   dbo.PP_CustomerOrder s
        JOIN   dbo.MD_Item i ON i.ItemNo = s.ItemNo
        OUTER APPLY (SELECT SUM(f.Qty) AS OnHand FROM dbo.WH_Inventory f
                     WHERE f.PartNo COLLATE DATABASE_DEFAULT = s.ItemNo COLLATE DATABASE_DEFAULT
                       AND f.Qty>0
                       AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=f.LotNo AND R.Status IN('Open','Inspecting'))) fg
        OUTER APPLY (SELECT SUM(ISNULL(w.OrderQty,0)) AS Qty FROM dbo.PP_WorkOrder w
                     WHERE w.SoID = s.SoID AND w.Status <> 'Cancelled') iss
        -- 수량: 직접 입력(@Qty) 우선. 아니면 기준(순수요/수주량)에서 기발행분을 뺀 잔량 — 같은 수주에 WO 를 나눠 낼 수 있다
        CROSS APPLY (SELECT COALESCE(@Qty,
                            CASE WHEN @UseNet = 1
                                 THEN ISNULL(s.OrderQty,0) - ISNULL(fg.OnHand,0) - ISNULL(iss.Qty,0)
                                 ELSE ISNULL(s.OrderQty,0) - ISNULL(iss.Qty,0) END) AS Qty) q
        WHERE  s.SoID = @SoID AND s.Status = 'Confirmed' AND q.Qty > 0
           AND i.RoutingType IS NOT NULL;
        """;

    static SqlCommand BuildInsertWoForOrder(SqlConnection conn, SqlTransaction tx, string actor, bool useNetReq)
    {
        var ins = new SqlCommand(InsertWoForOrderSql, conn, tx);
        ins.Parameters.Add("@Wo",       SqlDbType.VarChar, 20);
        ins.Parameters.Add("@SoID",     SqlDbType.Int);
        ins.Parameters.Add("@Deadline", SqlDbType.Date);
        ins.Parameters.Add("@Actor",    SqlDbType.VarChar,   20).Value = actor;
        ins.Parameters.Add("@UseNet",   SqlDbType.Bit).Value = useNetReq;
        // 한 번의 일괄 생성으로 만든 WO 는 같은 묶음 번호를 갖는다(계획 → WO 연결)
        ins.Parameters.Add("@Ref",      SqlDbType.VarChar,   30).Value = "PC-" + DbClock.Now.ToString("yyyyMMdd-HHmmss");
        var qtyP = ins.Parameters.Add("@Qty", SqlDbType.Decimal); qtyP.Precision = 18; qtyP.Scale = 3; qtyP.Value = DBNull.Value;
        return ins;
    }

    /// <summary>1행 삽입되면 (WoID, 수량). 조건 미충족(미확정·라우팅 없음·수량 0 이하)이면 null. qty 는 직접 입력 오버라이드.</summary>
    static (int WoId, decimal Qty)? ExecInsertWoForOrder(SqlCommand ins, string wo, int soId, DateTime? deadline, decimal? qty = null)
    {
        ins.Parameters["@Wo"].Value       = wo;
        ins.Parameters["@SoID"].Value     = soId;
        ins.Parameters["@Deadline"].Value = deadline is { } d ? d.Date : DBNull.Value;
        ins.Parameters["@Qty"].Value      = qty is { } q ? q : DBNull.Value;
        using var rdr = ins.ExecuteReader();
        if (!rdr.Read()) return null;
        return ((int)rdr["WoID"], rdr.GetDecimal(rdr.GetOrdinal("OrderQty")));
    }

    /// <summary>
    /// WO 생성(PP-003 일괄 생성·PP-APS WO 생성) 직렬화 — 트랜잭션 시작 직후 잡는다(10-27). 두 경로는 수주 잔량(기발행 WO)과
    /// 기존 슬롯 수량을 잠금 없이 읽은 뒤에야 채번 잠금을 잡아, 동시에 돌면 같은 수주를 초과 배정했다. 미리보기(dryRun)도 같은 잠금을 기다린다.
    /// 앞 실행이 30초 안에 끝나지 않으면 예외.
    /// </summary>
    internal static void LockWoCreation(SqlConnection conn, SqlTransaction tx)
    {
        using var cmd = new SqlCommand("""
            DECLARE @rc int;
            EXEC @rc = sp_getapplock @Resource = 'AMES-PP-WO-CREATE', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 30000;
            IF @rc < 0 THROW 52110, 'Another work order creation is running. Try again shortly.', 1;
            """, conn, tx);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 접두사 내 마지막 채번 번호. UPDLOCK/HOLDLOCK으로 트랜잭션 종료까지 범위를 잠가
    /// 동시 생성 시 중복 채번을 방지한다 (WoNumber 유니크 인덱스가 최종 방어선).
    /// </summary>
    internal static int NextWoSeq(SqlConnection conn, SqlTransaction tx, string prefix)
    {
        // (방어선) 수주 잔량·기존 슬롯을 읽기 전에 LockWoCreation 을 잡는 것이 주된 직렬화다

        using var cmd = new SqlCommand("""
            SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(WoNumber, LEN(@P) + 1, 10) AS INT)), 0)
            FROM   dbo.PP_WorkOrder WITH (UPDLOCK, HOLDLOCK)
            WHERE  WoNumber LIKE @P + '%';
            """, conn, tx);
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = prefix;
        return (int)cmd.ExecuteScalar();
    }

    // ── PP-004 Work Order: covered by WorkOrderRepository ───────────────

    // ── PP-005 MRP — last N runs ────────────────────────────────────────
    public List<MrpRunRow> ListMrpRuns(int topN = 20)
    {
        var sql = $$"""
            SELECT TOP ({{topN}}) MrpRunID, RunAt, HorizonStart, HorizonEnd,
                   ISNULL(WosConsidered,0) AS WosConsidered,
                   ISNULL(PrsCreated,0)    AS PrsCreated,
                   ISNULL(ShortageCount,0) AS ShortageCount,
                   ISNULL(DurationMs,0)    AS DurationMs,
                   Status
            FROM   dbo.PP_MRPLog
            ORDER BY RunAt DESC, MrpRunID DESC;
            """;
        return Query(sql, r => new MrpRunRow(
            (int)r["MrpRunID"], r["RunAt"] as DateTime?,
            r["HorizonStart"] as DateTime?, r["HorizonEnd"] as DateTime?,
            (int)r["WosConsidered"], (int)r["PrsCreated"], (int)r["ShortageCount"],
            (int)r["DurationMs"], r["Status"] as string));
    }

    // ── PP-005 MRP — run / latest snapshot / shortage PR ────────────────
    public sealed record MrpWoRef(int WoId, string? WoNumber, decimal Qty, DateTime? DueDate);

    /// <summary>실행 스냅샷 한 행. PR 이 연결된 행은 부족이 발주중으로 옮겨져 <see cref="IsShort"/> 가 아니다.</summary>
    public sealed record MrpMaterialRow(int MrpRunId, string ItemNo, string? ItemName, string? Uom,
        decimal Required, decimal Stock, decimal OnOrder, decimal Shortage, int? LeadTimeDays, DateTime? OrderDue,
        int? PrId, string? PrNumber, IReadOnlyList<MrpWoRef> Wos,
        MrpOnOrderBreak? OnOrderBreak = null)
    {
        public bool IsShort => Shortage > 0 && PrId is null;
    }

    public sealed record MrpSnapshot(MrpRunRow Run, List<MrpMaterialRow> Materials);
    public sealed record MrpPrCreated(string ItemNo, int PrId, string PrNumber);

    /// <summary>PR 생성 요청. Qty 가 null 이면 결과 행의 부족량을 그대로 쓴다.</summary>
    public sealed record MrpPrRequest(string ItemNo, decimal? Qty = null);

    /// <summary>PR 을 만들려는 MRP 실행이 최신 완료 실행이 아니다 — 화면을 다시 불러와야 한다.</summary>
    public sealed class MrpRunStaleException(int runId)
        : InvalidOperationException($"MRP run {runId} is not the latest completed run.");

    /// <summary>열린 WO 상태 — Completed/Closed/Stocked/Cancelled 는 자재 수요가 없다.</summary>
    const string MrpOpenWoWhere = $"ISNULL(w.Status,'Draft') NOT IN ({WoStatusRules.FinishedSqlList}) AND w.ItemNo IS NOT NULL";

    /// <summary>
    /// MRP 실행: 열린 WO 잔량 → 유효 APPROVED BOM 분해 → 재고·발주중 대조 → PP_MRPLog + PP_MRPResult(Wo) 스냅샷.
    /// 계산 규칙은 <see cref="MrpCalculator"/>. BOM 순환이면 Failed 로그만 남기고 <see cref="MrpCalculator.MrpCycleException"/>.
    /// </summary>
    public int RunMrp(string runBy)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var today = DbClock.Today;
        var (demands, bom, supply, onOrderBreak) = LoadMrpInputs(today);

        MrpCalculator.Result result;
        try { result = MrpCalculator.Explode(demands, bom, supply, today); }
        catch (MrpCalculator.MrpCycleException)
        {
            InsertMrpLog(null, null, runBy, today, today, 0, 0, (int)sw.ElapsedMilliseconds, "Failed");
            throw;
        }
        return SaveMrpRun(runBy, today, sw, demands, result, onOrderBreak);
    }

    /// <summary>발주중의 내역 — 발주중 = (PoOrder − PoReceived) + PrOpen. PO 는 Open·Partial 이고 미입고가 남은 라인만.</summary>
    public sealed record MrpOnOrderBreak(decimal PoOrder, decimal PoReceived, decimal PrOpen)
    {
        public decimal PoOpen => PoOrder - PoReceived;
    }

    /// <summary>MRP 입력 — 열린 WO 잔량·유효 BOM·재고/발주중. 실행(<see cref="RunMrp"/>)과 기간별 현황(<see cref="GetMrpTimeline"/>)이 공유한다.</summary>
    (List<MrpCalculator.Demand> Demands, List<MrpCalculator.BomLine> Bom,
     Dictionary<string, MrpCalculator.Supply> Supply, Dictionary<string, MrpOnOrderBreak> OnOrderBreak) LoadMrpInputs(DateTime today)
    {
        var demands = Query($"""
            SELECT w.WoID, w.ItemNo, ISNULL(w.OrderQty,0) - ISNULL(w.CompletedQty,0) AS Qty, w.DueDate
            FROM   dbo.PP_WorkOrder w
            WHERE  {MrpOpenWoWhere};
            """, r => new MrpCalculator.Demand((int)r["WoID"], (string)r["ItemNo"],
                r.GetDecimal(r.GetOrdinal("Qty")), r["DueDate"] as DateTime?));

        // 부모 품번마다 유효(APPROVED·기간 내) 버전 중 EffFrom 최신 하나만 쓴다 — 버전이 겹치면 이중 계상되기 때문 (SQL 은 EffectiveBomSql, APS 와 공유)
        var bom = Query(EffectiveBomSql, r => new MrpCalculator.BomLine((string)r["ParentItemNo"], (string)r["CompItemNo"],
                r.GetDecimal(r.GetOrdinal("QtyPer")), r.GetDecimal(r.GetOrdinal("ScrapPct"))),
            ("@Today", null, today));

        // 재고 = 통합재고 양수 수량, 위치 무관(PP-APS·PP-003 과 같은 기준 — 10-27: 입고만 하고 적치 전·라인으로 불출된 자재도 재고).
        // 백플러시 음수 자리표시(BF-)는 양수 조건에 걸려 빠진다
        // 발주중 = 열린 PO(Open·Partial, 미입고 남음)의 발주 − 입고 + PO 미전환 PR. 내역(발주·입고·PR)은 결과 스냅샷에 따로 남긴다(11-27).
        var rows = Query($"""
            SELECT i.ItemNo, i.LeadTimeDays,
                   (SELECT ISNULL(SUM(ISNULL(x.Qty,0)),0)
                    FROM dbo.WH_Inventory x
                    WHERE x.PartNo COLLATE DATABASE_DEFAULT = i.ItemNo COLLATE DATABASE_DEFAULT
                      AND x.Qty>0
                      AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=x.LotNo AND R.Status IN('Open','Inspecting'))) AS Stock,
                   ISNULL(po.OrderQty,0) AS PoOrder, ISNULL(po.ReceivedQty,0) AS PoReceived,
                   (SELECT ISNULL(SUM(ISNULL(q.RequiredQty,0)),0)
                    FROM dbo.PP_PurchaseRequest q
                    WHERE q.ItemNo = i.ItemNo AND q.SapPoNumber IS NULL
                      AND q.Status IN ('Draft','Sent','Approved')) AS PrOpen
            FROM   dbo.MD_Item i
            OUTER APPLY (SELECT SUM(ISNULL(p.OrderQty,0)) AS OrderQty, SUM(ISNULL(p.ReceivedQty,0)) AS ReceivedQty
                         FROM dbo.WH_PurchaseOrder p
                         WHERE p.ItemNo = i.ItemNo AND {MrpOpenPoWhere}) po
            WHERE  EXISTS (SELECT 1 FROM dbo.MD_Bom b WHERE b.CompItemNo = i.ItemNo);
            """, r => (ItemNo: (string)r["ItemNo"], LeadTime: r["LeadTimeDays"] as int?,
                Stock: r.GetDecimal(r.GetOrdinal("Stock")),
                Break: new MrpOnOrderBreak(r.GetDecimal(r.GetOrdinal("PoOrder")), r.GetDecimal(r.GetOrdinal("PoReceived")),
                                           r.GetDecimal(r.GetOrdinal("PrOpen")))));

        var supply = rows.ToDictionary(x => x.ItemNo,
            x => new MrpCalculator.Supply(x.ItemNo, x.Stock, x.Break.PoOpen + x.Break.PrOpen, x.LeadTime), StringComparer.OrdinalIgnoreCase);
        var breaks = rows.ToDictionary(x => x.ItemNo, x => x.Break, StringComparer.OrdinalIgnoreCase);
        return (demands, bom, supply, breaks);
    }

    /// <summary>MRP 가 발주중으로 세는 PO 라인(별칭 p) — Open·Partial 이고 미입고가 남은 것. SCM-001 작성중(Draft)은 안 센다.</summary>
    const string MrpOpenPoWhere = "p.Status IN ('Open','Partial') AND ISNULL(p.OrderQty,0) > ISNULL(p.ReceivedQty,0)";

    int SaveMrpRun(string runBy, DateTime today, System.Diagnostics.Stopwatch sw, List<MrpCalculator.Demand> demands,
        MrpCalculator.Result result, Dictionary<string, MrpOnOrderBreak> breaks)
    {
        var horizonEnd = demands.Where(d => d.Qty > 0).Select(d => d.DueDate).Max() ?? today;
        var shortCount = result.Materials.Count(m => m.IsShort);

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var runId = InsertMrpLog(conn, tx, runBy, today, horizonEnd, result.WosConsidered, shortCount,
                                 (int)sw.ElapsedMilliseconds, "Completed");

        using var ins = new SqlCommand("""
            INSERT INTO dbo.PP_MRPResult
                (MrpRunID, ItemNo, RequiredQty, StockQty, OnOrderQty, ShortageQty, LeadTimeDays, OrderDue,
                 PoOrderQty, PoReceivedQty, PoOpenQty, PrOpenQty, CreatedBy)
            VALUES (@R, @I, @Req, @Stock, @OnOrder, @Short, @Lt, @Due, @PoOrd, @PoRcv, @PoOpen, @PrOpen, @By);
            """, conn, tx);
        foreach (var n in new[] { "@PoOrd", "@PoRcv", "@PoOpen", "@PrOpen" })
        {
            ins.Parameters.Add(n, SqlDbType.Decimal).Precision = 14; ins.Parameters[n].Scale = 3;
        }
        ins.Parameters.Add("@R",       SqlDbType.Int).Value = runId;
        ins.Parameters.Add("@I",       SqlDbType.VarChar, 20);
        ins.Parameters.Add("@Req",     SqlDbType.Decimal).Precision = 14; ins.Parameters["@Req"].Scale = 3;
        ins.Parameters.Add("@Stock",   SqlDbType.Decimal).Precision = 14; ins.Parameters["@Stock"].Scale = 3;
        ins.Parameters.Add("@OnOrder", SqlDbType.Decimal).Precision = 14; ins.Parameters["@OnOrder"].Scale = 3;
        ins.Parameters.Add("@Short",   SqlDbType.Decimal).Precision = 14; ins.Parameters["@Short"].Scale = 3;
        ins.Parameters.Add("@Lt",      SqlDbType.Int);
        ins.Parameters.Add("@Due",     SqlDbType.Date);
        ins.Parameters.Add("@By",      SqlDbType.VarChar, 20).Value = Trunc(runBy, 50);

        using var insWo = new SqlCommand("""
            INSERT INTO dbo.PP_MRPResultWo (MrpRunID, ItemNo, WoID, RequiredQty) VALUES (@R, @I, @W, @Q);
            """, conn, tx);
        insWo.Parameters.Add("@R", SqlDbType.Int).Value = runId;
        insWo.Parameters.Add("@I", SqlDbType.VarChar, 20);
        insWo.Parameters.Add("@W", SqlDbType.Int);
        insWo.Parameters.Add("@Q", SqlDbType.Decimal).Precision = 14; insWo.Parameters["@Q"].Scale = 3;

        foreach (var m in result.Materials)
        {
            ins.Parameters["@I"].Value       = m.ItemNo;
            ins.Parameters["@Req"].Value     = m.Required;
            ins.Parameters["@Stock"].Value   = m.Stock;
            ins.Parameters["@OnOrder"].Value = m.OnOrder;
            ins.Parameters["@Short"].Value   = m.Shortage;
            ins.Parameters["@Lt"].Value      = (object?)m.LeadTimeDays ?? DBNull.Value;
            ins.Parameters["@Due"].Value     = (object?)m.OrderDue ?? DBNull.Value;
            var b = breaks.GetValueOrDefault(m.ItemNo) ?? new MrpOnOrderBreak(0, 0, 0);
            ins.Parameters["@PoOrd"].Value   = b.PoOrder;
            ins.Parameters["@PoRcv"].Value   = b.PoReceived;
            ins.Parameters["@PoOpen"].Value  = b.PoOpen;
            ins.Parameters["@PrOpen"].Value  = b.PrOpen;
            ins.ExecuteNonQuery();
            foreach (var w in m.Wos)
            {
                insWo.Parameters["@I"].Value = m.ItemNo;
                insWo.Parameters["@W"].Value = w.WoId;
                insWo.Parameters["@Q"].Value = w.Qty;
                insWo.ExecuteNonQuery();
            }
        }
        tx.Commit();
        return runId;
    }

    int InsertMrpLog(SqlConnection? conn, SqlTransaction? tx, string runBy, DateTime start, DateTime end,
        int wos, int shortages, int durationMs, string status)
    {
        const string sql = """
            INSERT INTO dbo.PP_MRPLog
                (RunAt, RunBy, HorizonStart, HorizonEnd, WosConsidered, PrsCreated, ShortageCount, DurationMs, Status, CreatedBy)
            OUTPUT INSERTED.MrpRunID
            VALUES (SYSDATETIME(), @RunBy, @S, @E, @Wos, 0, @Short, @Ms, @St, @By);
            """;
        using var own = conn is null ? _f.OpenConnection() : null;
        using var cmd = new SqlCommand(sql, conn ?? own, tx);
        cmd.Parameters.Add("@RunBy", SqlDbType.VarChar,   20).Value = runBy;
        cmd.Parameters.Add("@S",     SqlDbType.Date).Value = start;
        cmd.Parameters.Add("@E",     SqlDbType.Date).Value = end;
        cmd.Parameters.Add("@Wos",   SqlDbType.Int).Value = wos;
        cmd.Parameters.Add("@Short", SqlDbType.Int).Value = shortages;
        cmd.Parameters.Add("@Ms",    SqlDbType.Int).Value = durationMs;
        cmd.Parameters.Add("@St",    SqlDbType.VarChar, 20).Value = status;
        cmd.Parameters.Add("@By",    SqlDbType.VarChar, 20).Value = Trunc(runBy, 50);
        return (int)cmd.ExecuteScalar();
    }

    static string Trunc(string s, int max) => s.Length <= max ? s : s[..max];

    /// <summary>최근 Completed 실행의 스냅샷. 실행 이력이 없으면 null.</summary>
    public MrpSnapshot? GetLatestMrp()
    {
        var run = Query("""
            SELECT TOP (1) MrpRunID, RunAt, HorizonStart, HorizonEnd,
                   ISNULL(WosConsidered,0) AS WosConsidered, ISNULL(PrsCreated,0) AS PrsCreated,
                   ISNULL(ShortageCount,0) AS ShortageCount, ISNULL(DurationMs,0) AS DurationMs, Status
            FROM   dbo.PP_MRPLog
            WHERE  Status = 'Completed'
            ORDER BY MrpRunID DESC;
            """, r => new MrpRunRow((int)r["MrpRunID"], r["RunAt"] as DateTime?,
                r["HorizonStart"] as DateTime?, r["HorizonEnd"] as DateTime?,
                (int)r["WosConsidered"], (int)r["PrsCreated"], (int)r["ShortageCount"],
                (int)r["DurationMs"], r["Status"] as string)).FirstOrDefault();
        if (run is null) return null;

        var wos = Query("""
            SELECT rw.ItemNo, rw.WoID, w.WoNumber, rw.RequiredQty, w.DueDate
            FROM   dbo.PP_MRPResultWo rw
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = rw.WoID
            WHERE  rw.MrpRunID = @R
            ORDER BY ISNULL(w.DueDate,'9999-12-31'), rw.WoID;
            """, r => (ItemNo: (string)r["ItemNo"], Wo: new MrpWoRef((int)r["WoID"], r["WoNumber"] as string,
                r.GetDecimal(r.GetOrdinal("RequiredQty")), r["DueDate"] as DateTime?)),
            ("@R", "PP_MRPResultWo.MrpRunID", run.MrpRunId))
            .GroupBy(x => x.ItemNo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<MrpWoRef>)g.Select(x => x.Wo).ToList(), StringComparer.OrdinalIgnoreCase);

        var materials = Query("""
            SELECT r.ItemNo, i.ItemName, i.DefaultUOM, r.RequiredQty, r.StockQty, r.OnOrderQty, r.ShortageQty,
                   r.LeadTimeDays, r.OrderDue, r.PrID, p.PrNumber,
                   r.PoOrderQty, r.PoReceivedQty, r.PrOpenQty
            FROM   dbo.PP_MRPResult r
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = r.ItemNo
            LEFT JOIN dbo.PP_PurchaseRequest p ON p.PrID = r.PrID
            WHERE  r.MrpRunID = @R
            ORDER BY CASE WHEN r.ShortageQty > 0 AND r.PrID IS NULL THEN 0 ELSE 1 END, r.ItemNo;
            """, r =>
            {
                var itemNo = (string)r["ItemNo"];
                return new MrpMaterialRow(run.MrpRunId, itemNo, r["ItemName"] as string, r["DefaultUOM"] as string,
                    r.GetDecimal(r.GetOrdinal("RequiredQty")), r.GetDecimal(r.GetOrdinal("StockQty")),
                    r.GetDecimal(r.GetOrdinal("OnOrderQty")), r.GetDecimal(r.GetOrdinal("ShortageQty")),
                    r["LeadTimeDays"] as int?, r["OrderDue"] as DateTime?,
                    r["PrID"] as int?, r["PrNumber"] as string,
                    wos.TryGetValue(itemNo, out var w) ? w : Array.Empty<MrpWoRef>(),
                    // 11-27 전 실행은 내역 컬럼이 NULL — 화면은 「—」
                    r["PoOrderQty"] is decimal po && r["PoReceivedQty"] is decimal pr && r["PrOpenQty"] is decimal pq
                        ? new MrpOnOrderBreak(po, pr, pq) : null);
            }, ("@R", "PP_MRPResult.MrpRunID", run.MrpRunId));

        return new MrpSnapshot(run, materials);
    }

    /// <summary>부족량 그대로 PR 을 만든다. <see cref="CreateShortagePrs(int, IReadOnlyCollection{MrpPrRequest}, string)"/> 참조.</summary>
    public List<MrpPrCreated> CreateShortagePrs(int runId, IReadOnlyCollection<string> itemNos, string by)
        => CreateShortagePrs(runId, itemNos.Select(i => new MrpPrRequest(i)).ToList(), by);

    /// <summary>
    /// 요청 행마다 PP_PurchaseRequest(Draft, 수량 = 요청 수량(기본 부족량), 필요일 = 발주 기한 → 최단 WO 납기 → 오늘, WoID = 최단 납기 WO) 를 만들고
    /// 결과 행에 연결한다(요청 수량만큼 부족 → 발주중 이관, 부족량보다 적으면 잔여 부족이 남는다). 이미 PR 이 있거나
    /// 부족이 아닌 품번은 건너뛴다. 수량이 0 이하면 전체 거부. 한 트랜잭션.
    /// 최신 완료 실행이 아니면 <see cref="MrpRunStaleException"/> — 화면을 연 사이 MRP 를 다시 돌렸으면 옛 결과로 PR 을 만들지 않는다(10-27:
    /// 옛 실행으로 만든 PR 은 새 실행의 발주중에 없어 같은 부족분 PR 이 또 생겼다). 실행 뒤에 만들어진 열린 PR 이 있는 품번도 건너뛴다.
    /// </summary>
    public List<MrpPrCreated> CreateShortagePrs(int runId, IReadOnlyCollection<MrpPrRequest> requests, string by)
    {
        var created = new List<MrpPrCreated>();
        if (requests.Count == 0) return created;
        foreach (var r in requests)
            if (r.Qty is <= 0) throw new ArgumentOutOfRangeException(nameof(requests), $"{r.ItemNo}: PR quantity must be positive.");

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        DateTime runAt;
        using (var chk = new SqlCommand("""
            SELECT l.RunAt,
                   (SELECT MAX(x.MrpRunID) FROM dbo.PP_MRPLog x WITH (UPDLOCK, HOLDLOCK) WHERE x.Status = 'Completed') AS Latest
            FROM   dbo.PP_MRPLog l
            WHERE  l.MrpRunID = @R;
            """, conn, tx))
        {
            chk.Parameters.Add("@R", SqlDbType.Int).Value = runId;
            using var rdr = chk.ExecuteReader();
            if (!rdr.Read() || rdr["Latest"] is not int latest || latest != runId)
            { rdr.Close(); tx.Rollback(); throw new MrpRunStaleException(runId); }
            runAt = (DateTime)rdr["RunAt"];
        }
        // WO-yyyyMMdd-NNN 과 같은 일별 채번 — 연 단위 3자리는 부족 자재마다 PR 이 나와 금방 소진된다
        var prefix = $"PR-{DbClock.Today:yyyyMMdd}-";
        var seq = NextPrSeq(conn, tx, prefix);

        foreach (var req in requests.DistinctBy(r => r.ItemNo, StringComparer.OrdinalIgnoreCase))
        {
            var itemNo = req.ItemNo;
            using var sel = new SqlCommand("""
                SELECT r.ShortageQty, r.OrderDue,
                       (SELECT TOP (1) rw.WoID FROM dbo.PP_MRPResultWo rw
                        LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = rw.WoID
                        WHERE rw.MrpRunID = r.MrpRunID AND rw.ItemNo = r.ItemNo
                        ORDER BY ISNULL(w.DueDate,'9999-12-31'), rw.WoID) AS WoID,
                       (SELECT MIN(w.DueDate) FROM dbo.PP_MRPResultWo rw
                        JOIN dbo.PP_WorkOrder w ON w.WoID = rw.WoID
                        WHERE rw.MrpRunID = r.MrpRunID AND rw.ItemNo = r.ItemNo) AS WoDue
                FROM   dbo.PP_MRPResult r WITH (UPDLOCK, HOLDLOCK)
                WHERE  r.MrpRunID = @R AND r.ItemNo = @I AND r.PrID IS NULL AND r.ShortageQty > 0
                  AND  NOT EXISTS (SELECT 1 FROM dbo.PP_PurchaseRequest p
                                   WHERE p.ItemNo = r.ItemNo AND p.SapPoNumber IS NULL AND p.Status IN ('Draft','Sent','Approved')
                                     AND p.CreatedTS > @RunAt);
                """, conn, tx);
            sel.Parameters.Add("@R", SqlDbType.Int).Value = runId;
            sel.Parameters.Add("@I", SqlDbType.VarChar, 20).Value = itemNo;
            sel.Parameters.Add("@RunAt", SqlDbType.DateTime2).Value = runAt;
            decimal shortage; DateTime? orderDue, woDue; int? woId;
            using (var rdr = sel.ExecuteReader())
            {
                if (!rdr.Read()) continue;
                shortage = rdr.GetDecimal(rdr.GetOrdinal("ShortageQty"));
                orderDue = rdr["OrderDue"] as DateTime?;
                woId     = rdr["WoID"] as int?;
                woDue    = rdr["WoDue"] as DateTime?;
            }

            var qty = req.Qty ?? shortage;
            var prNumber = prefix + (++seq).ToString("D4");
            using var ins = new SqlCommand("""
                INSERT INTO dbo.PP_PurchaseRequest (PrNumber, ItemNo, VendorID, RequiredQty, RequiredDate, WoID, Status, CreatedBy)
                OUTPUT INSERTED.PrID
                VALUES (@Pr, @I, NULL, @Qty, @Due, @Wo, 'Draft', @By);
                """, conn, tx);
            ins.Parameters.Add("@Pr",  SqlDbType.VarChar, 20).Value = prNumber;
            ins.Parameters.Add("@I",   SqlDbType.VarChar, 20).Value = itemNo;
            var q = ins.Parameters.Add("@Qty", SqlDbType.Decimal); q.Precision = 14; q.Scale = 3; q.Value = qty;
            ins.Parameters.Add("@Due", SqlDbType.Date).Value = (orderDue ?? woDue ?? DbClock.Today).Date;
            ins.Parameters.Add("@Wo",  SqlDbType.Int).Value = (object?)woId ?? DBNull.Value;
            ins.Parameters.Add("@By",  SqlDbType.VarChar, 20).Value = Trunc(by, 20);
            var prId = (int)ins.ExecuteScalar();

            using var upd = new SqlCommand("""
                UPDATE dbo.PP_MRPResult
                SET    PrID = @P, OnOrderQty = OnOrderQty + @Qty, ShortageQty = ShortageQty - @Qty,
                       ModifiedBy = @By, ModifiedTS = SYSDATETIME()
                WHERE  MrpRunID = @R AND ItemNo = @I;
                UPDATE dbo.PP_MRPLog SET PrsCreated = ISNULL(PrsCreated,0) + 1, ModifiedBy = @By, ModifiedTS = SYSDATETIME()
                WHERE  MrpRunID = @R;
                """, conn, tx);
            upd.Parameters.Add("@P",  SqlDbType.Int).Value = prId;
            var uq = upd.Parameters.Add("@Qty", SqlDbType.Decimal); uq.Precision = 14; uq.Scale = 3; uq.Value = qty;
            upd.Parameters.Add("@R",  SqlDbType.Int).Value = runId;
            upd.Parameters.Add("@I",  SqlDbType.VarChar, 20).Value = itemNo;
            upd.Parameters.Add("@By", SqlDbType.VarChar,   20).Value = by;
            upd.ExecuteNonQuery();

            created.Add(new MrpPrCreated(itemNo, prId, prNumber));
        }
        tx.Commit();
        return created;
    }

    /// <summary>
    /// 자재의 진행 중 구매요청 — PO 미전환(SapPoNumber 없음) Draft/Sent/Approved. RunMrp 가 발주중으로 세는 PR 과 같은 범위.
    /// </summary>
    public List<PrRow> ListOpenPrsForItem(string itemNo)
    {
        var sql = $"""
            SELECT {PrSelect}
            FROM   dbo.PP_PurchaseRequest p
            LEFT JOIN dbo.MD_Item      i ON i.ItemNo = p.ItemNo
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID   = p.WoID
            WHERE  p.ItemNo = @I AND p.SapPoNumber IS NULL AND p.Status IN ('Draft','Sent','Approved')
            ORDER BY ISNULL(p.RequiredDate, '9999-01-01'), p.PrID;
            """;
        return Query(sql, MapPr, ("@I", "PP_PurchaseRequest.ItemNo", itemNo));
    }

    static PrRow MapPr(IDataReader r) => new(
        (int)r["PrID"], r["PrNumber"] as string,
        r["ItemNo"] as string ?? "", r["ItemName"] as string,
        r["VendorID"] as string, r.GetDecimal(r.GetOrdinal("RequiredQty")),
        r["RequiredDate"] as DateTime?, PrStatusRules.Normalize(r["Status"] as string),
        r["SapPoNumber"] as string,
        r["WoID"] as int?, r["WoNumber"] as string, r["ApprovedBy"] as string, r["ApprovedAt"] as DateTime?,
        r["CreatedBy"] as string, r["CreatedTS"] as DateTime?,
        r["SapDocNum"] as string, r["SentAt"] as DateTime?, Convert.ToInt32(r["RetryCount"]), r["LastError"] as string,
        r["DefaultUOM"] as string);

    // ── PP-006 상태 전이 — 규칙은 PrStatusRules, 전이마다 PP_PRSendLog 1행, 한 트랜잭션 ─────────
    /// <summary>
    /// 선택한 PR 중 전송 가능한(Draft/Failed) 행을 Sent 로 올린다. docNum 은 단건 전송 때 입력한 SAP DocNum(없으면 유지).
    /// 전송 불가 상태는 건너뛰고, 실제로 전이된 PrID 만 돌려준다.
    /// </summary>
    public List<int> SendPrs(IReadOnlyCollection<int> prIds, string? docNum, string by)
    {
        var sent = new List<int>();
        if (prIds.Count == 0) return sent;
        docNum = string.IsNullOrWhiteSpace(docNum) ? null : docNum.Trim();

        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        foreach (var prId in prIds.Distinct())
        {
            var status = LockPrStatus(conn, tx, prId);
            if (status is null || !PrStatusRules.CanSend(status)) continue;

            using var upd = new SqlCommand("""
                UPDATE dbo.PP_PurchaseRequest
                SET    Status = 'Sent', SentAt = SYSDATETIME(), SapDocNum = COALESCE(@Doc, SapDocNum), LastError = NULL,
                       ModifiedBy = @By, ModifiedTS = SYSDATETIME()
                WHERE  PrID = @P;
                """, conn, tx);
            upd.Parameters.Add("@P",   SqlDbType.Int).Value = prId;
            upd.Parameters.Add("@Doc", SqlDbType.VarChar, 20).Value = (object?)docNum ?? DBNull.Value;
            upd.Parameters.Add("@By",  SqlDbType.VarChar,   20).Value = by;
            upd.ExecuteNonQuery();
            InsertPrLog(conn, tx, prId, "Sent", docNum, by);
            sent.Add(prId);
        }
        tx.Commit();
        return sent;
    }

    /// <summary>전송 실패 기록: Failed 로 두고 RetryCount +1, 사유 저장. Approved 는 거부.</summary>
    public void FailPr(int prId, string reason, string by)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new ArgumentException("Failure reason is required.", nameof(reason));
        reason = reason.Trim();
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var status = LockPrStatus(conn, tx, prId) ?? throw new InvalidOperationException($"PR {prId} not found.");
        PrStatusRules.Next(status, PrStatusRules.PrAction.Fail);

        using var upd = new SqlCommand("""
            UPDATE dbo.PP_PurchaseRequest
            SET    Status = 'Failed', RetryCount = ISNULL(RetryCount,0) + 1, LastError = @Err,
                   ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE  PrID = @P;
            """, conn, tx);
        upd.Parameters.Add("@P",   SqlDbType.Int).Value = prId;
        upd.Parameters.Add("@Err", SqlDbType.NVarChar, 200).Value = reason.Length > 200 ? reason[..200] : reason;
        upd.Parameters.Add("@By",  SqlDbType.VarChar,   20).Value = by;
        upd.ExecuteNonQuery();
        InsertPrLog(conn, tx, prId, "Failed", reason, by);
        tx.Commit();
    }

    /// <summary>SAP PO 생성 확인: Sent → Approved, PO 번호·승인자·승인시각 기록. PO 번호 필수.</summary>
    public void ApprovePr(int prId, string poNumber, string by)
    {
        if (string.IsNullOrWhiteSpace(poNumber)) throw new ArgumentException("PO number is required.", nameof(poNumber));
        poNumber = poNumber.Trim();
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var status = LockPrStatus(conn, tx, prId) ?? throw new InvalidOperationException($"PR {prId} not found.");
        PrStatusRules.Next(status, PrStatusRules.PrAction.Approve);

        using var upd = new SqlCommand("""
            UPDATE dbo.PP_PurchaseRequest
            SET    Status = 'Approved', SapPoNumber = @Po, ApprovedBy = @By, ApprovedAt = SYSDATETIME(),
                   ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE  PrID = @P;
            """, conn, tx);
        upd.Parameters.Add("@P",  SqlDbType.Int).Value = prId;
        upd.Parameters.Add("@Po", SqlDbType.VarChar, 20).Value = poNumber;
        upd.Parameters.Add("@By", SqlDbType.VarChar,   20).Value = by;
        upd.ExecuteNonQuery();
        InsertPrLog(conn, tx, prId, "Approved", poNumber, by);
        tx.Commit();
    }

    /// <summary>거래처 지정/해제 — 전송 전(Draft/Failed)에만.</summary>
    public void UpdatePrVendor(int prId, string? vendorId, string by)
    {
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        var status = LockPrStatus(conn, tx, prId) ?? throw new InvalidOperationException($"PR {prId} not found.");
        if (!PrStatusRules.CanSend(status)) throw new InvalidOperationException($"PR status '{status}' does not allow vendor change.");

        using var upd = new SqlCommand("""
            UPDATE dbo.PP_PurchaseRequest SET VendorID = @V, ModifiedBy = @By, ModifiedTS = SYSDATETIME() WHERE PrID = @P;
            """, conn, tx);
        upd.Parameters.Add("@P",  SqlDbType.Int).Value = prId;
        upd.Parameters.Add("@V",  SqlDbType.VarChar, 20).Value = string.IsNullOrWhiteSpace(vendorId) ? DBNull.Value : vendorId.Trim();
        upd.Parameters.Add("@By", SqlDbType.VarChar,   20).Value = by;
        upd.ExecuteNonQuery();
        tx.Commit();
    }

    public List<PrSendLogRow> ListPrSendLog(int prId)
        => Query("""
            SELECT SendLogID, ISNULL(AttemptNo,0) AS AttemptNo, SentAt, Result, ResponsePayload, CreatedBy
            FROM   dbo.PP_PRSendLog
            WHERE  PrID = @P
            ORDER BY SendLogID;
            """, r => new PrSendLogRow((long)r["SendLogID"], Convert.ToInt32(r["AttemptNo"]), r["SentAt"] as DateTime?,
                r["Result"] as string, r["ResponsePayload"] as string, r["CreatedBy"] as string),
            ("@P", "PP_PRSendLog.PrID", prId));

    /// <summary>행 잠금 후 현재 상태(정규화). 없으면 null.</summary>
    static string? LockPrStatus(SqlConnection conn, SqlTransaction tx, int prId)
    {
        using var cmd = new SqlCommand("SELECT Status FROM dbo.PP_PurchaseRequest WITH (UPDLOCK, ROWLOCK) WHERE PrID = @P;", conn, tx);
        cmd.Parameters.Add("@P", SqlDbType.Int).Value = prId;
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? PrStatusRules.Normalize(rdr["Status"] as string) : null;
    }

    /// <summary>PP_PRSendLog 1행. AttemptNo 는 그 PR 의 이력 수 + 1. Endpoint 는 화면 확정임을 남긴다(연동 후 실제 URL).</summary>
    static void InsertPrLog(SqlConnection conn, SqlTransaction tx, int prId, string result, string? message, string by)
    {
        using var cmd = new SqlCommand("""
            INSERT INTO dbo.PP_PRSendLog (PrID, AttemptNo, SentAt, Endpoint, ResponsePayload, Result, CreatedBy)
            SELECT @P, ISNULL(MAX(AttemptNo),0) + 1, SYSDATETIME(), 'MANUAL', @Msg, @R, @By
            FROM   dbo.PP_PRSendLog WHERE PrID = @P;
            """, conn, tx);
        cmd.Parameters.Add("@P",   SqlDbType.Int).Value = prId;
        cmd.Parameters.Add("@Msg", SqlDbType.NVarChar, -1).Value = (object?)message ?? DBNull.Value;
        cmd.Parameters.Add("@R",   SqlDbType.VarChar, 20).Value = result;
        cmd.Parameters.Add("@By",  SqlDbType.VarChar, 20).Value = Trunc(by, 20);
        cmd.ExecuteNonQuery();
    }

    /// <summary>접두사(PR-yyyyMMdd-) 내 마지막 채번. NextWoSeq 와 같은 범위 잠금.</summary>
    static int NextPrSeq(SqlConnection conn, SqlTransaction tx, string prefix)
    {
        using var cmd = new SqlCommand("""
            SELECT ISNULL(MAX(TRY_CAST(SUBSTRING(PrNumber, LEN(@P) + 1, 10) AS INT)), 0)
            FROM   dbo.PP_PurchaseRequest WITH (UPDLOCK, HOLDLOCK)
            WHERE  PrNumber LIKE @P + '%';
            """, conn, tx);
        cmd.Parameters.Add("@P", SqlDbType.VarChar, 20).Value = prefix;
        return (int)cmd.ExecuteScalar();
    }

    // ── PP-006 Purchase Request ─────────────────────────────────────────
    /// <summary>구매요청 전체(topN 0) 또는 최근 N 건. 필요일 오름차순.</summary>
    public List<PrRow> ListPurchaseRequests(int topN = 0)
    {
        var top = topN > 0 ? $"TOP ({topN})" : "";
        var sql = $"""
            SELECT {top} {PrSelect}
            FROM   dbo.PP_PurchaseRequest p
            LEFT JOIN dbo.MD_Item      i ON i.ItemNo = p.ItemNo
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID   = p.WoID
            ORDER BY ISNULL(p.RequiredDate, '9999-01-01'), p.PrID DESC;
            """;
        return Query(sql, MapPr);
    }

    const string PrSelect = """
        p.PrID, p.PrNumber, p.ItemNo, i.ItemName, i.DefaultUOM,
               p.VendorID, ISNULL(p.RequiredQty,0) AS RequiredQty,
               p.RequiredDate, p.Status, p.SapPoNumber,
               p.WoID, w.WoNumber, p.ApprovedBy, p.ApprovedAt, p.CreatedBy, p.CreatedTS,
               p.SapDocNum, p.SentAt, ISNULL(p.RetryCount,0) AS RetryCount, p.LastError
        """;

    // ── Releasable WOs (Home KPI · API) — draft/planned first ───────────
    public List<WoLite> ListReleasable(int topN = 50)
    {
        var sql = $$"""
            SELECT TOP ({{topN}}) w.WoID, w.WoNumber, w.ItemNo, i.ItemName,
                   ISNULL(w.OrderQty,0)     AS OrderQty,
                   ISNULL(w.CompletedQty,0) AS CompletedQty,
                   (SELECT STRING_AGG(CAST(COALESCE(r.LineID, r.ProcessCode + N'(—)') AS nvarchar(40)), N' → ')
                               WITHIN GROUP (ORDER BY r.StepSeq)
                    FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = w.WoID) AS RouteLines,
                   w.DueDate, ISNULL(w.Status,'Draft') AS Status, w.ReleasedAt
            FROM   dbo.PP_WorkOrder w
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = w.ItemNo
            ORDER BY CASE WHEN ISNULL(w.Status,'Draft') IN ('Draft','Planned') THEN 0 ELSE 1 END,
                     ISNULL(w.DueDate,'9999-01-01'), w.WoID;
            """;
        return Query(sql, MapWoLite);
    }

    /// <summary>SO 상태를 Confirmed로 변경 (PP-002). Open 건만 대상. 변경 행수 반환.</summary>
    public int ConfirmCustomerOrder(int soId, string actor)
    {
        const string sql = """
            UPDATE dbo.PP_CustomerOrder
            SET    Status     = 'Confirmed',
                   ModifiedTS = SYSDATETIME(),
                   ModifiedBy = @Actor
            WHERE  SoID = @SoID AND Status = 'Open'
              AND  EXISTS (SELECT 1 FROM dbo.MD_Item i WHERE i.ItemNo = dbo.PP_CustomerOrder.ItemNo);   -- 미등록 품번은 확정 불가
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@SoID",  SqlDbType.Int).Value = soId;
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar,   20).Value = actor;
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 확정 취소(PP-002) — Confirmed 를 Open 으로 되돌린다. 잘못 확정한 건을 원상 복구하는 길.
    /// 활성 WO(취소 제외)가 이미 있으면 되돌리지 않는다(WO·생산이 이미 걸려 있음 → WO 를 먼저 취소해야 한다). 변경 행수 반환.
    /// </summary>
    public int RevertCustomerOrder(int soId, string actor)
    {
        const string sql = """
            UPDATE dbo.PP_CustomerOrder
            SET    Status     = 'Open',
                   ModifiedTS = SYSDATETIME(),
                   ModifiedBy = @Actor
            WHERE  SoID = @SoID AND Status = 'Confirmed'
              AND  NOT EXISTS (SELECT 1 FROM dbo.PP_WorkOrder w WHERE w.SoID = dbo.PP_CustomerOrder.SoID AND w.Status <> 'Cancelled');
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@SoID",  SqlDbType.Int).Value = soId;
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar, 20).Value = actor;
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 취소 복구(PP-002) — Cancelled 수주를 Open 으로 되돌린다(재확정은 사용자가 따로). 잘못 취소된 건·재업로드해도 상태가 유지되는 건을 살리는 길.
    /// 품목 마스터에 없는 품번은 되돌리지 않는다. 변경 행수 반환.
    /// </summary>
    public int RestoreCustomerOrder(int soId, string actor)
    {
        const string sql = """
            UPDATE dbo.PP_CustomerOrder
            SET    Status     = 'Open',
                   ModifiedTS = SYSDATETIME(),
                   ModifiedBy = @Actor
            WHERE  SoID = @SoID AND Status = 'Cancelled'
              AND  EXISTS (SELECT 1 FROM dbo.MD_Item i WHERE i.ItemNo = dbo.PP_CustomerOrder.ItemNo);
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@SoID",  SqlDbType.Int).Value = soId;
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar, 20).Value = actor;
        return cmd.ExecuteNonQuery();
    }

    // ── PP-002 수주 자동 확정 (SYS_Config PP_SO_AUTO_CONFIRM, 규칙 정본 SoAutoConfirm) ──

    /// <summary>자동 확정이 켜져 있는가. 행이 없거나 비활성이면 false(마이그레이션 전 DB 는 종전 동작).</summary>
    public bool GetSoAutoConfirm()
    {
        using var conn = _f.OpenConnection();
        return ReadSoAutoConfirm(conn, null);
    }

    public int CountOpenCustomerOrders()
    {
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand("SELECT COUNT(*) FROM dbo.PP_CustomerOrder WHERE Status = 'Open' AND EXISTS (SELECT 1 FROM dbo.MD_Item i WHERE i.ItemNo = dbo.PP_CustomerOrder.ItemNo);", conn);
        return (int)cmd.ExecuteScalar()!;
    }

    /// <summary>
    /// 켜기 = 플래그 ON + 현재 Open 수주 전부 Confirmed 를 한 트랜잭션으로(반쪽 상태 없음 — 10-13 사용자 결정 "켤 때 일괄 확정").
    /// 확정한 건수를 돌려준다. 행이 없으면 SYS_Config 행을 만든다(마이그레이션 없이도 동작).
    /// </summary>
    public int EnableSoAutoConfirm(string actor)
    {
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            SetSoAutoConfirm(conn, tx, true, actor);
            using var cmd = new SqlCommand("""
                UPDATE dbo.PP_CustomerOrder
                SET    Status = 'Confirmed', ModifiedTS = SYSDATETIME(), ModifiedBy = @Actor
                WHERE  Status = 'Open'
                  AND  EXISTS (SELECT 1 FROM dbo.MD_Item i WHERE i.ItemNo = dbo.PP_CustomerOrder.ItemNo);
                """, conn, tx);
            cmd.Parameters.Add("@Actor", SqlDbType.VarChar, 20).Value = actor;
            var n = cmd.ExecuteNonQuery();
            tx.Commit();
            return n;
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>끄기 = 플래그만 OFF. 이미 확정된 수주는 그대로이고 그 뒤 들어오는 수주만 Open 으로 돌아간다.</summary>
    public void DisableSoAutoConfirm(string actor)
    {
        using var conn = _f.OpenConnection();
        SetSoAutoConfirm(conn, null, false, actor);
    }

    private static bool ReadSoAutoConfirm(SqlConnection conn, SqlTransaction? tx)
    {
        using var cmd = new SqlCommand(
            "SELECT TOP 1 ConfigValue, ISNULL(IsActive, 1) AS IsActive FROM dbo.SYS_Config WHERE ConfigKey = @K ORDER BY ConfigID;", conn, tx);
        cmd.Parameters.Add("@K", SqlDbType.VarChar, 60).Value = SoAutoConfirm.ConfigKey;
        using var r = cmd.ExecuteReader();
        return r.Read() && SoAutoConfirm.IsOn(r["ConfigValue"] as string, (bool)r["IsActive"]);
    }

    // UPDATE 가 0행이면 INSERT — SYS-009 에서도 보이는 bool 설정 행. 켤 때는 IsActive 도 1 로 되살린다(비활성 행은 꺼짐으로 읽으므로).
    private static void SetSoAutoConfirm(SqlConnection conn, SqlTransaction? tx, bool on, string actor)
    {
        using var cmd = new SqlCommand("""
            UPDATE dbo.SYS_Config
            SET    ConfigValue = @V, IsActive = 1, ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
            WHERE  ConfigKey = @K;
            IF @@ROWCOUNT = 0
                INSERT INTO dbo.SYS_Config
                    (ConfigKey, ConfigType, Category, ConfigValue, CodeName, Unit, UsedByModulesJSON, SortOrder, IsActive, CreatedBy)
                VALUES (@K, 'bool', 'PP', @V, N'Auto-confirm imported customer orders (PP-002)', NULL, NULL, 20, 1, @Actor);
            """, conn, tx);
        cmd.Parameters.Add("@K",     SqlDbType.VarChar,  60).Value = SoAutoConfirm.ConfigKey;
        cmd.Parameters.Add("@V",     SqlDbType.NVarChar, 500).Value = SoAutoConfirm.ToStored(on);
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar,  20).Value = actor;
        cmd.ExecuteNonQuery();
    }

    // ── PP-LSB Line Schedule ────────────────────────────────────────────
    public List<ScheduleRow> ListSchedule(int daysAhead = 7)
    {
        const string sql = """
            SELECT TOP 200 s.ScheduleID, s.LineID, s.ScheduleDate,
                   s.WoID, w.WoNumber, s.StartMin, s.EndMin,
                   ISNULL(s.PlannedQty,0) AS PlannedQty, s.Status
            FROM   dbo.PP_LineSchedule s
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = s.WoID
            WHERE  s.ScheduleDate BETWEEN CAST(GETDATE() AS DATE)
                                      AND DATEADD(day, @A, CAST(GETDATE() AS DATE))
            ORDER BY s.ScheduleDate, s.LineID, s.StartMin;
            """;
        return Query(sql, r => new ScheduleRow(
            (int)r["ScheduleID"], r["LineID"] as string, r["ScheduleDate"] as DateTime?,
            r["WoID"] as int?, r["WoNumber"] as string,
            r["StartMin"] as short?, r["EndMin"] as short?,   // PP_LineSchedule.StartMin/EndMin = smallint (as int? 이면 항상 null)
            r.GetDecimal(r.GetOrdinal("PlannedQty")), r["Status"] as string),
            ("@A", null, daysAhead));
    }

    // ── PP-OEE Line OEE ─────────────────────────────────────────────────
    public List<OeeRow> ListOee(int daysBack = 14)
    {
        const string sql = """
            SELECT TOP 100 OeeSnapshotID, LineID, PeriodDate, ShiftCode,
                   ISNULL(LoadingMin,0)        AS LoadingMin,
                   ISNULL(PlannedDownMin,0)    AS PlannedDownMin,
                   ISNULL(UnplannedDownMin,0)  AS UnplannedDownMin,
                   ISNULL(OperatingMin,0)      AS OperatingMin,
                   ISNULL(TotalProducedQty,0)  AS TotalProducedQty,
                   ISNULL(GoodQty,0)           AS GoodQty,
                   ISNULL(Availability,0)      AS Availability,
                   ISNULL(Performance,0)       AS Performance,
                   ISNULL(Quality,0)           AS Quality,
                   ISNULL(OEE,0)               AS OEE
            FROM   dbo.PP_LineOEE
            WHERE  PeriodDate > DATEADD(day, -@D, GETDATE())
            ORDER BY PeriodDate DESC, LineID, ShiftCode;
            """;
        return Query(sql, r => new OeeRow(
            (int)r["OeeSnapshotID"], r["LineID"] as string,
            r["PeriodDate"] as DateTime?, r["ShiftCode"] as string,
            (int)r["LoadingMin"], (int)r["PlannedDownMin"], (int)r["UnplannedDownMin"],
            (int)r["OperatingMin"],
            r.GetDecimal(r.GetOrdinal("TotalProducedQty")),
            r.GetDecimal(r.GetOrdinal("GoodQty")),
            r.GetDecimal(r.GetOrdinal("Availability")),
            r.GetDecimal(r.GetOrdinal("Performance")),
            r.GetDecimal(r.GetOrdinal("Quality")),
            r.GetDecimal(r.GetOrdinal("OEE"))),
            ("@D", null, daysBack));
    }

    // ── PP-DTL Downtime Log ─────────────────────────────────────────────
    public List<DowntimeRow> ListDowntime(int daysBack = 7)
    {
        const string sql = """
            SELECT TOP 100 DowntimeID, LineID, StartTS, EndTS,
                   ISNULL(DurationMin,0) AS DurationMin,
                   ReasonCode, CauseCode, Comment, WoID
            FROM   dbo.PP_LineDowntimeLog
            WHERE  StartTS > DATEADD(day, -@D, SYSDATETIME())
            ORDER BY StartTS DESC;
            """;
        return Query(sql, r => new DowntimeRow(
            (int)r["DowntimeID"], r["LineID"] as string,
            r["StartTS"] as DateTime?, r["EndTS"] as DateTime?,
            (int)r["DurationMin"], r["ReasonCode"] as string,
            r["CauseCode"] as string, r["Comment"] as string,
            r["WoID"] as int?),
            ("@D", null, daysBack));
    }

    // 재작업(작업장 공정 RWK) 라인은 생산 라인이 아니라 PP-DTL·PP-ODM 비가동 조회에서 뺀다(라인 상태 분류 작업과 같은 기준)
    static string NotReworkLine(string lineCol) => $"""
        NOT EXISTS (SELECT 1 FROM dbo.MD_Line rl JOIN dbo.MD_WorkCenter rw ON rw.WCID = rl.WCID
                    WHERE rl.LineID = {lineCol} AND rw.ProcessCode = 'RWK')
        """;

    /// <summary>PP-DTL 필터 조회 — 라인·기간·상태·사유코드 조합(재작업 라인 제외).</summary>
    public List<DowntimeRow> ListDowntimeFiltered(
        string?  lineId       = null,
        DateTime? from        = null,
        DateTime? to          = null,
        string?  status       = null,   // "open" | "closed" | null=all
        string?  reasonCode   = null,
        int      limit        = 500)
    {
        var sql = $"""
            SELECT TOP (@Limit) d.DowntimeID, d.LineID, d.StartTS, d.EndTS,
                   ISNULL(d.DurationMin,0) AS DurationMin,
                   d.ReasonCode, d.CauseCode, d.Comment, d.WoID, d.AndonID, d.FailureID, f.FailureNumber, wo.WoNumber
            FROM   dbo.PP_LineDowntimeLog d
            LEFT JOIN dbo.MNT_FailureRegister f ON f.FailureID = d.FailureID
            LEFT JOIN dbo.PP_WorkOrder wo ON wo.WoID = d.WoID
            WHERE  {NotReworkLine("d.LineID")}
            {(lineId     != null ? "AND d.LineID     = @LineId "      : "")}
            {(from       != null ? "AND d.StartTS   >= @From "        : "")}
            {(to         != null ? "AND d.StartTS   <  @To "          : "")}
            {(status == "open"   ? "AND d.EndTS     IS NULL "         : "")}
            {(status == "closed" ? "AND d.EndTS     IS NOT NULL "     : "")}
            {(reasonCode != null ? "AND d.ReasonCode = @ReasonCode "  : "")}
            ORDER BY d.StartTS DESC;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Limit", SqlDbType.Int).Value = limit;
        if (lineId     != null) cmd.Parameters.Add("@LineId",     SqlDbType.VarChar, 20).Value = lineId;
        if (from       != null) cmd.Parameters.Add("@From",       SqlDbType.DateTime2).Value   = from.Value;
        if (to         != null) cmd.Parameters.Add("@To",         SqlDbType.DateTime2).Value   = to.Value.Date.AddDays(1);
        if (reasonCode != null) cmd.Parameters.Add("@ReasonCode", SqlDbType.VarChar, 20).Value = reasonCode;
        using var rdr = cmd.ExecuteReader();
        var list = new List<DowntimeRow>();
        while (rdr.Read())
            list.Add(new DowntimeRow(
                (int)rdr["DowntimeID"], rdr["LineID"] as string,
                rdr["StartTS"] as DateTime?, rdr["EndTS"] as DateTime?,
                (int)rdr["DurationMin"], rdr["ReasonCode"] as string,
                rdr["CauseCode"] as string, rdr["Comment"] as string,
                rdr["WoID"] as int?, rdr["AndonID"] as int?,
                rdr["FailureID"] as int?, rdr["FailureNumber"] as string,
                rdr["WoNumber"] as string));
        return list;
    }

    /// <summary>PP-ODM 비계획 비가동 확정 시 PP_LineDowntimeLog에 이벤트 기록.</summary>
    // CreatedBy 는 NOT NULL·기본값 없음 — 빠뜨리면 INSERT 자체가 실패한다.
    public void AddDowntimeEvent(string lineId, DateTime startTs, DateTime endTs,
        string? reasonCode, string? causeCode, string? comment, int? woId = null, string? createdBy = null)
    {
        const string sql = """
            INSERT INTO dbo.PP_LineDowntimeLog
                   (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, WoID, LoggedBy, CreatedBy, CreatedTS)
            VALUES (@LineId, @Start, @End,
                    DATEDIFF(minute, @Start, @End),
                    @Reason, @Cause, @Comment, @WoId, @By, @By, SYSDATETIME());
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@LineId",  SqlDbType.VarChar,   20).Value  = lineId;
        cmd.Parameters.Add("@Start",   SqlDbType.DateTime2).Value      = startTs;
        cmd.Parameters.Add("@End",     SqlDbType.DateTime2).Value      = endTs;
        cmd.Parameters.Add("@Reason",  SqlDbType.VarChar,   20).Value  = (object?)reasonCode ?? DBNull.Value;
        cmd.Parameters.Add("@Cause",   SqlDbType.VarChar,   30).Value  = (object?)causeCode  ?? DBNull.Value;
        cmd.Parameters.Add("@Comment", SqlDbType.NVarChar, 500).Value  = (object?)comment    ?? DBNull.Value;
        cmd.Parameters.Add("@WoId",    SqlDbType.Int).Value            = (object?)woId       ?? DBNull.Value;
        cmd.Parameters.Add("@By",      SqlDbType.VarChar,   20).Value  = string.IsNullOrWhiteSpace(createdBy) ? "web" : createdBy;
        cmd.ExecuteNonQuery();
    }

    /// <summary>PP-DTL 웹 등록. 같은 라인의 기존 비가동(진행 중 포함)과 겹치면 넣지 않는다 — OEE 가 비가동을 두 번 센다.</summary>
    public (DowntimeSaveResult Result, int Id) InsertDowntime(DowntimeEntry e, string actor)
    {
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        if (HasDowntimeOverlap(conn, tx, e.LineId, e.StartTs, e.EndTs, exceptId: null)) { tx.Rollback(); return (DowntimeSaveResult.Overlap, 0); }

        const string sql = """
            INSERT INTO dbo.PP_LineDowntimeLog
                   (LineID, StartTS, EndTS, DurationMin, ReasonCode, CauseCode, Comment, LoggedBy, CreatedBy, CreatedTS)
            OUTPUT INSERTED.DowntimeID
            VALUES (@LineId, @Start, @End,
                    CASE WHEN @End IS NULL THEN NULL ELSE DATEDIFF(minute, @Start, @End) END,
                    @Reason, @Cause, @Comment, @By, @By, SYSDATETIME());
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        AddDowntimeEntryParams(cmd, e, actor);
        var id = (int)cmd.ExecuteScalar()!;
        tx.Commit();
        return (DowntimeSaveResult.Ok, id);
    }

    /// <summary>PP-DTL 웹 등록분 수정(라인은 고정). POP(안돈) 행은 <see cref="UpdateDowntimeCauseComment"/> 로 원인·비고만 고친다.</summary>
    public DowntimeSaveResult UpdateDowntimeEntry(int downtimeId, DowntimeEntry e, string actor)
    {
        using var conn = _f.OpenConnection();
        using var tx   = conn.BeginTransaction();
        int? andonId, failureId;
        using (var chk = new SqlCommand("SELECT AndonID, FailureID FROM dbo.PP_LineDowntimeLog WITH (UPDLOCK, HOLDLOCK) WHERE DowntimeID = @Id;", conn, tx))
        {
            chk.Parameters.Add("@Id", SqlDbType.Int).Value = downtimeId;
            using var r = chk.ExecuteReader();
            if (!r.Read()) { r.Close(); tx.Rollback(); return DowntimeSaveResult.NotFound; }
            andonId = r["AndonID"] as int?; failureId = r["FailureID"] as int?;
        }
        if (AMES.Data.Services.DowntimeEntryRules.IsLockedRow(andonId, failureId)) { tx.Rollback(); return DowntimeSaveResult.NotEditable; }
        if (HasDowntimeOverlap(conn, tx, e.LineId, e.StartTs, e.EndTs, exceptId: downtimeId)) { tx.Rollback(); return DowntimeSaveResult.Overlap; }

        const string sql = """
            UPDATE dbo.PP_LineDowntimeLog
            SET StartTS     = @Start,
                EndTS       = @End,
                DurationMin = CASE WHEN @End IS NULL THEN NULL ELSE DATEDIFF(minute, @Start, @End) END,
                ReasonCode  = @Reason,
                CauseCode   = @Cause,
                Comment     = @Comment,
                ModifiedBy  = @By,
                ModifiedTS  = SYSDATETIME()
            WHERE DowntimeID = @Id AND AndonID IS NULL AND FailureID IS NULL;
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        AddDowntimeEntryParams(cmd, e, actor);
        cmd.Parameters.Add("@Id", SqlDbType.Int).Value = downtimeId;
        cmd.ExecuteNonQuery();
        tx.Commit();
        return DowntimeSaveResult.Ok;
    }

    /// <summary>PP-DTL 원인·비고만 수정 — POP(안돈) 행에 웹이 고칠 수 있는 칸. 시각·사유는 안돈 기록과 묶여 있어 건드리지 않는다.</summary>
    public DowntimeSaveResult UpdateDowntimeCauseComment(int downtimeId, string? causeCode, string? comment, string actor)
    {
        const string sql = """
            UPDATE dbo.PP_LineDowntimeLog
            SET CauseCode = @Cause, Comment = @Comment, ModifiedBy = @By, ModifiedTS = SYSDATETIME()
            WHERE DowntimeID = @Id;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Id",      SqlDbType.Int).Value            = downtimeId;
        cmd.Parameters.Add("@Cause",   SqlDbType.VarChar,   30).Value  = (object?)causeCode ?? DBNull.Value;
        cmd.Parameters.Add("@Comment", SqlDbType.NVarChar, DowntimeCommentMax).Value = (object?)comment ?? DBNull.Value;
        cmd.Parameters.Add("@By",      SqlDbType.VarChar,   20).Value  = string.IsNullOrWhiteSpace(actor) ? "web" : actor;
        return cmd.ExecuteNonQuery() > 0 ? DowntimeSaveResult.Ok : DowntimeSaveResult.NotFound;
    }

    static bool HasDowntimeOverlap(SqlConnection conn, SqlTransaction tx, string lineId, DateTime start, DateTime? end, int? exceptId)
    {
        const string sql = """
            SELECT TOP 1 1 FROM dbo.PP_LineDowntimeLog WITH (UPDLOCK, HOLDLOCK)
            WHERE  LineID = @LineId
              AND  (@Except IS NULL OR DowntimeID <> @Except)
              AND  StartTS < ISNULL(@End, '9999-12-31')
              AND  ISNULL(EndTS, '9999-12-31') > @Start;
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@LineId", SqlDbType.VarChar, 20).Value = lineId;
        cmd.Parameters.Add("@Start",  SqlDbType.DateTime2).Value   = start;
        cmd.Parameters.Add("@End",    SqlDbType.DateTime2).Value   = (object?)end ?? DBNull.Value;
        cmd.Parameters.Add("@Except", SqlDbType.Int).Value         = (object?)exceptId ?? DBNull.Value;
        return cmd.ExecuteScalar() is not null;
    }

    static void AddDowntimeEntryParams(SqlCommand cmd, DowntimeEntry e, string actor)
    {
        cmd.Parameters.Add("@LineId",  SqlDbType.VarChar,   20).Value  = e.LineId;
        cmd.Parameters.Add("@Start",   SqlDbType.DateTime2).Value      = e.StartTs;
        cmd.Parameters.Add("@End",     SqlDbType.DateTime2).Value      = (object?)e.EndTs     ?? DBNull.Value;
        cmd.Parameters.Add("@Reason",  SqlDbType.VarChar,   20).Value  = e.ReasonCode;
        cmd.Parameters.Add("@Cause",   SqlDbType.VarChar,   30).Value  = (object?)e.CauseCode ?? DBNull.Value;
        cmd.Parameters.Add("@Comment", SqlDbType.NVarChar, DowntimeCommentMax).Value = (object?)e.Comment   ?? DBNull.Value;
        cmd.Parameters.Add("@By",      SqlDbType.VarChar,   20).Value  = string.IsNullOrWhiteSpace(actor) ? "web" : actor;
    }

    /// <summary>비가동 사유(PP_LineDowntimeLog.ReasonCode) 공통코드 그룹 — 웹 등록·수정 콤보(10-29, migrate_pp_downtime_reason_code.sql).</summary>
    public const string DowntimeReasonGroup = "DOWNTIME_REASON";

    /// <summary>PP-DTL 사유 필터 보조 — 이력에 쓰인 사유(공통코드에서 빠진 옛 값도 조회되게).</summary>
    public List<string> ListDowntimeReasons()
    {
        const string sql = """
            SELECT DISTINCT ReasonCode FROM dbo.PP_LineDowntimeLog
            WHERE ReasonCode IS NOT NULL ORDER BY ReasonCode;
            """;
        return Query(sql, r => (string)r["ReasonCode"]);
    }

    /// <summary>가장 최근 비가동 시작 시각 — 기본 조회 기간을 데이터가 있는 구간으로 맞추는 용도.</summary>
    public DateTime? LatestDowntimeStart()
    {
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand($"SELECT MAX(d.StartTS) FROM dbo.PP_LineDowntimeLog d WHERE {NotReworkLine("d.LineID")};", conn);
        return cmd.ExecuteScalar() is DateTime d ? d : null;
    }

    /// <summary>PP-DTL/ODM 라인 목록 (PP_LineDowntimeLog 기준, 재작업 라인 제외).</summary>
    public List<string> ListDowntimeLines()
    {
        var sql = $"""
            SELECT DISTINCT d.LineID FROM dbo.PP_LineDowntimeLog d
            WHERE d.LineID IS NOT NULL AND {NotReworkLine("d.LineID")} ORDER BY d.LineID;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        using var rdr  = cmd.ExecuteReader();
        var list = new List<string>();
        while (rdr.Read()) list.Add((string)rdr["LineID"]);
        return list;
    }

    // ── PP-ODM Downtime Monitor (last 4 hours of state log per line) ────
    public List<LineStateRow> ListLineStates(int hoursBack = 4)
    {
        const string sql = """
            SELECT TOP 500 LineID, MinuteTS, State, PlanState,
                   ISNULL(RunFlag, 0) AS RunFlag, WoID
            FROM   dbo.PP_LineStateLog
            WHERE  MinuteTS > DATEADD(hour, -@H, SYSDATETIME())
            ORDER BY MinuteTS DESC, LineID;
            """;
        return Query(sql, r => new LineStateRow(
            r["LineID"] as string, r["MinuteTS"] as DateTime?,
            r["State"] as string, r["PlanState"] as string,
            Convert.ToBoolean(r["RunFlag"]), r["WoID"] as int?),
            ("@H", null, hoursBack));
    }

    public sealed record LineStateTotalRow(string? LineId, string? State, string? PlanState, int Minutes);

    /// <summary>[from, to] 구간의 분단위 상태 — 모니터 타임라인용. 기준시각을 넘겨 과거 시점 재생도 가능.</summary>
    public List<LineStateRow> ListLineStatesWindow(DateTime from, DateTime to)
    {
        const string sql = """
            SELECT LineID, MinuteTS, State, PlanState, ISNULL(RunFlag, 0) AS RunFlag, WoID
            FROM   dbo.PP_LineStateLog
            WHERE  LineID IS NOT NULL AND MinuteTS >= @F AND MinuteTS <= @T
            ORDER BY LineID, MinuteTS;
            """;
        return Query(sql, MapLineState, ("@F", "PP_LineStateLog.MinuteTS", from), ("@T", "PP_LineStateLog.MinuteTS", to));
    }

    /// <summary>기준시각 이전 라인별 최종 로그 1건 — 로그가 오래돼도 마지막 상태·시각을 보여주기 위함.</summary>
    public List<LineStateRow> ListLatestLineStates(DateTime asOf)
    {
        const string sql = """
            SELECT LineID, MinuteTS, State, PlanState, ISNULL(RunFlag, 0) AS RunFlag, WoID
            FROM  (SELECT LineID, MinuteTS, State, PlanState, RunFlag, WoID,
                          ROW_NUMBER() OVER (PARTITION BY LineID ORDER BY MinuteTS DESC) AS rn
                   FROM   dbo.PP_LineStateLog
                   WHERE  LineID IS NOT NULL AND MinuteTS <= @T) x
            WHERE  rn = 1
            ORDER BY LineID;
            """;
        return Query(sql, MapLineState, ("@T", "PP_LineStateLog.MinuteTS", asOf));
    }

    /// <summary>[from, to] 구간 라인×상태×계획상태 분 합계 — 당일 누적(가동/비가동/유휴/계획정지)용.</summary>
    public List<LineStateTotalRow> ListLineStateTotals(DateTime from, DateTime to)
    {
        const string sql = """
            SELECT LineID, State, PlanState, COUNT(*) AS Minutes
            FROM   dbo.PP_LineStateLog
            WHERE  LineID IS NOT NULL AND MinuteTS >= @F AND MinuteTS <= @T
            GROUP  BY LineID, State, PlanState;
            """;
        return Query(sql, r => new LineStateTotalRow(
            r["LineID"] as string, r["State"] as string, r["PlanState"] as string, Convert.ToInt32(r["Minutes"])),
            ("@F", "PP_LineStateLog.MinuteTS", from), ("@T", "PP_LineStateLog.MinuteTS", to));
    }

    static LineStateRow MapLineState(IDataReader r) => new(
        r["LineID"] as string, r["MinuteTS"] as DateTime?,
        r["State"] as string, r["PlanState"] as string,
        Convert.ToBoolean(r["RunFlag"]), r["WoID"] as int?);

    // ── PP-OTD On-Time Delivery ─────────────────────────────────────────
    // 공통 SELECT — 고객은 마스터 ID/코드 양쪽으로 조인해 정규화, 지연은 '미출하 + 요청납기 경과' 로만 산정
    const string OtdSelect = """
        SELECT o.SoID, o.SoNumber, o.SoLineNo,
               ISNULL(c.CustomerID, o.CustomerID) AS CustomerID, c.CustomerCode, c.CustomerName, c.CustomerNameEn,
               o.ItemNo, i.ItemName, i.ItemNameEN,
               ISNULL(o.OrderQty,0)   AS OrderQty,
               ISNULL(o.ShippedQty,0) AS ShippedQty,
               o.OrderDate, o.RequestedDeliveryDate, o.PromisedDate,
               CASE WHEN ISNULL(o.ShippedQty,0) < ISNULL(o.OrderQty,0) AND o.RequestedDeliveryDate < @Today
                    THEN DATEDIFF(day, o.RequestedDeliveryDate, @Today) ELSE 0 END AS DaysLate,
               DATEDIFF(day, o.RequestedDeliveryDate, o.PromisedDate) AS PromiseGapDays,
               ISNULL(o.Status,'?') AS Status
        FROM   dbo.PP_CustomerOrder o
        LEFT JOIN dbo.MD_Customer c ON c.CustomerID = o.CustomerID OR c.CustomerCode = o.CustomerID
        LEFT JOIN dbo.MD_Item     i ON i.ItemNo = o.ItemNo
        """;

    static OtdRow MapOtd(IDataReader r) => new(
        (int)r["SoID"], r["SoNumber"] as string, r["SoLineNo"] as int?,
        r["CustomerID"] as string, r["CustomerCode"] as string, r["CustomerName"] as string, r["CustomerNameEn"] as string,
        r["ItemNo"] as string ?? "", r["ItemName"] as string, r["ItemNameEN"] as string,
        Convert.ToDecimal(r["OrderQty"]), Convert.ToDecimal(r["ShippedQty"]),
        r["OrderDate"] as DateTime?, r["RequestedDeliveryDate"] as DateTime?, r["PromisedDate"] as DateTime?,
        Convert.ToInt32(r["DaysLate"]),
        r["PromiseGapDays"] is DBNull ? null : Convert.ToInt32(r["PromiseGapDays"]),
        r["Status"] as string ?? "?");

    /// <summary>홈 대시보드·API 용: 요청납기가 최근 N일 이후인 수주.</summary>
    public List<OtdRow> ListOtd(int daysBack = 30)
    {
        const string sql = OtdSelect + """

            WHERE  o.RequestedDeliveryDate > DATEADD(day, -@D, @Today)
            ORDER BY o.RequestedDeliveryDate;
            """;
        return Query(sql, MapOtd, ("@D", null, daysBack), ("@Today", "PP_CustomerOrder.RequestedDeliveryDate", DbClock.Today));
    }

    /// <summary>수주 라인에 연결된 작업지시(Kind WO)·출하 오더(Kind SHIP) 한 건 — 납기 보고서에서 수주 ↔ WO ↔ 출하를 함께 보는 용도.</summary>
    public sealed record OrderLinkRow(int SoId, string Kind, string Number, string? Status, DateTime? Date);

    /// <summary>수주 라인에 연결된 작업지시 한 건 — 수주 번호 링크(SoLink)가 작업 현황을 보여 주는 용도.</summary>
    public sealed record SoWorkOrderRow(int WoId, string WoNumber, string? Status, string? ItemNo, decimal OrderQty, decimal CompletedQty, int? SoLineNo);

    /// <summary>수주 라인(SoID)이 있으면 그 라인, 없으면 수주 번호(+라인)에 연결된 WO(취소 제외) — 작업 현황 팝업용.</summary>
    public List<SoWorkOrderRow> ListWorkOrdersBySo(int? soId, string soNumber, int? soLineNo)
    {
        var sql = """
            SELECT w.WoID, w.WoNumber, w.Status, COALESCE(w.ItemNo, o.ItemNo) AS ItemNo, ISNULL(w.OrderQty,0) AS OrderQty, ISNULL(w.CompletedQty,0) AS CompletedQty, o.SoLineNo
            FROM   dbo.PP_WorkOrder w
            JOIN   dbo.PP_CustomerOrder o ON o.SoID = w.SoID
            WHERE  ISNULL(w.Status,'') <> 'Cancelled'
              AND  ( (@SoId IS NOT NULL AND o.SoID = @SoId)
                  OR (@SoId IS NULL AND o.SoNumber = @So AND (@Line IS NULL OR o.SoLineNo = @Line)) )
            ORDER  BY o.SoLineNo, w.WoID;
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@SoId", SqlDbType.Int).Value = (object?)soId ?? DBNull.Value;
        cmd.Parameters.Add("@Line", SqlDbType.Int).Value = (object?)soLineNo ?? DBNull.Value;
        ColumnParams.AddFilter(cmd, "@So", "PP_CustomerOrder.SoNumber", soNumber ?? "");
        using var r = cmd.ExecuteReader();
        var list = new List<SoWorkOrderRow>();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetDecimal(4), r.GetDecimal(5), r.IsDBNull(6) ? null : r.GetInt32(6)));
        return list;
    }

    /// <summary>
    /// 한 문서(작업지시 번호 또는 출하 오더 번호)와 같은 수주 라인을 공유하는 작업지시·출하 오더 전부 — 팝업 상단에
    /// 「WO · 출하 오더」 이름을 같이 보이는 용도. 둘 다 비면 빈 목록.
    /// </summary>
    public List<OrderLinkRow> ListRelatedDocs(string? woNumber, string? orderNo)
    {
        const string sql = """
            SELECT DISTINCT x.SoID FROM (
                SELECT w.SoID FROM dbo.PP_WorkOrder w WHERE @Wo IS NOT NULL AND w.WoNumber = @Wo AND w.SoID IS NOT NULL
                UNION
                SELECT l.SoID FROM dbo.FG_ShippingOrderLine l JOIN dbo.FG_ShippingOrder o ON o.OrderID = l.OrderID
                WHERE @Ord IS NOT NULL AND o.OrderNo = @Ord) x;
            """;
        var ids = new List<int>();
        using (var conn = _f.OpenConnection())
        using (var cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.Add("@Wo", SqlDbType.VarChar, 30).Value = (object?)woNumber ?? DBNull.Value;
            cmd.Parameters.Add("@Ord", SqlDbType.VarChar, 30).Value = (object?)orderNo ?? DBNull.Value;
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt32(0));
        }
        return ListOrderLinks(ids).GroupBy(x => (x.Kind, x.Number)).Select(g => g.First()).OrderBy(x => x.Kind).ThenBy(x => x.Number).ToList();
    }

    /// <summary>수주 라인(SoID)별 연결된 WO(취소 제외, PP_WorkOrder.SoID)와 출하 오더(FG_ShippingOrderLine.SoID).</summary>
    public List<OrderLinkRow> ListOrderLinks(IEnumerable<int> soIds)
    {
        var ids = soIds.Distinct().ToList();
        var list = new List<OrderLinkRow>();
        if (ids.Count == 0) return list;
        const string sql = """
            SELECT w.SoID, 'WO' AS Kind, w.WoNumber AS Number, w.Status, w.DueDate AS Dt
            FROM   dbo.PP_WorkOrder w
            WHERE  w.SoID IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@Ids, ',')) AND ISNULL(w.Status,'') <> 'Cancelled'
            UNION ALL
            SELECT l.SoID, 'SHIP', o.OrderNo, o.Status, o.ShipDate
            FROM   dbo.FG_ShippingOrderLine l
            JOIN   dbo.FG_ShippingOrder o ON o.OrderID = l.OrderID
            WHERE  l.SoID IN (SELECT CAST(value AS int) FROM STRING_SPLIT(@Ids, ','))
            ORDER  BY 1, 2, 3;
            """;
        using var conn = _f.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Ids", null, string.Join(",", ids));
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.IsDBNull(4) ? null : r.GetDateTime(4)));
        return list;
    }

    /// <summary>PP-OTD 필터 조회 — 기간·고객(정규화 ID)·상태 조합.</summary>
    public List<OtdRow> ListOtdFiltered(
        DateTime? from       = null,
        DateTime? to         = null,
        string?  customerId  = null,
        string?  status      = null,   // "shipped" | "late" | "open" | null=all
        int      limit       = 500)
    {
        var sql = OtdSelect.Replace("SELECT o.SoID", "SELECT TOP (@Limit) o.SoID") + $"""

            WHERE  1=1
            {(from       != null ? "AND o.RequestedDeliveryDate >= @From "                         : "")}
            {(to         != null ? "AND o.RequestedDeliveryDate <  @To "                           : "")}
            {(customerId != null ? "AND ISNULL(c.CustomerID, o.CustomerID) = @Customer "           : "")}
            {(status == "shipped" ? "AND ISNULL(o.ShippedQty,0) >= ISNULL(o.OrderQty,0) "          : "")}
            {(status == "late"    ? "AND ISNULL(o.ShippedQty,0) <  ISNULL(o.OrderQty,0) AND o.RequestedDeliveryDate < @Today " : "")}
            {(status == "open"    ? "AND ISNULL(o.ShippedQty,0) <  ISNULL(o.OrderQty,0) AND (o.RequestedDeliveryDate IS NULL OR o.RequestedDeliveryDate >= @Today) " : "")}
            ORDER BY o.RequestedDeliveryDate DESC, o.SoNumber, o.SoLineNo;
            """;
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Limit", SqlDbType.Int).Value  = limit;
        cmd.Parameters.Add("@Today", SqlDbType.Date).Value = DbClock.Today;
        if (from       != null) cmd.Parameters.Add("@From",     SqlDbType.Date).Value        = from.Value.Date;
        if (to         != null) cmd.Parameters.Add("@To",       SqlDbType.Date).Value        = to.Value.Date.AddDays(1);
        if (customerId != null) cmd.Parameters.Add("@Customer", SqlDbType.VarChar, 20).Value = customerId;
        using var rdr = cmd.ExecuteReader();
        var list = new List<OtdRow>();
        while (rdr.Read()) list.Add(MapOtd(rdr));
        return list;
    }

    /// <summary>요청납기의 최소/최대 — 기본 조회 기간을 데이터가 있는 구간으로 맞추는 용도.</summary>
    public (DateTime? Min, DateTime? Max) OtdDateExtent()
    {
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand("SELECT MIN(RequestedDeliveryDate), MAX(RequestedDeliveryDate) FROM dbo.PP_CustomerOrder;", conn);
        using var rdr  = cmd.ExecuteReader();
        if (!rdr.Read()) return (null, null);
        return (rdr[0] as DateTime?, rdr[1] as DateTime?);
    }

    // ── helpers ──────────────────────────────────────────────────────────
    private List<T> Query<T>(string sql, Func<IDataReader, T> map, params (string Name, string? Column, object? Value)[] pars)
    {
        using var conn = _f.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        foreach (var (n, c, v) in pars) ColumnParams.AddFilter(cmd, n, c, v);
        using var rdr  = cmd.ExecuteReader();
        var list = new List<T>();
        while (rdr.Read()) list.Add(map(rdr));
        return list;
    }
    private static SoRow MapSo(IDataReader r) => new(
        (int)r["SoID"], r["SoNumber"] as string, r["SoLineNo"] as int?, r["CustomerID"] as string,
        r["ItemNo"] as string ?? "", r["ItemName"] as string,
        r.GetDecimal(r.GetOrdinal("OrderQty")),
        r.GetDecimal(r.GetOrdinal("ShippedQty")),
        r["OrderDate"] as DateTime?, r["RequestedDeliveryDate"] as DateTime?,
        r["PromisedDate"] as DateTime?, r["Status"] as string,
        r["WoNumber"] as string, r["WoStatus"] as string,
        (int)r["ItemExists"] == 1, Convert.ToInt32(r["WoCount"]))
    { CarType = r["CarType"] as string };
    private static WoLite MapWoLite(IDataReader r) => new(
        (int)r["WoID"], r["WoNumber"] as string,
        r["ItemNo"] as string ?? "", r["ItemName"] as string,
        r.GetDecimal(r.GetOrdinal("OrderQty")),
        r.GetDecimal(r.GetOrdinal("CompletedQty")),
        r["RouteLines"] as string, r["DueDate"] as DateTime?,
        r["Status"] as string, r["ReleasedAt"] as DateTime?);
}
