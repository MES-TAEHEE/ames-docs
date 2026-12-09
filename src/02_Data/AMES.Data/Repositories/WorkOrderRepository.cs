using System.Data;
using AMES.Contracts.Dto;
using AMES.Data.Connection;
using Microsoft.Data.SqlClient;
using AMES.Data.Services;

namespace AMES.Data.Repositories;

/// <summary>
/// CRUD over PP_WorkOrder + PR_WoAcceptance.
/// Powers INJ-03 (Confirm), INJ-04 (progress + qty bump), INJ-02 (active WO tile).
/// </summary>
public sealed class WorkOrderRepository
{
    private readonly AmesConnectionFactory _factory;
    public WorkOrderRepository(AmesConnectionFactory f) => _factory = f;

    // ── 공정 단계 타입 ───────────────────────────────────────────────
    public sealed record LineOption(string LineId, string? LineName)
    {
        public string Display => string.IsNullOrEmpty(LineName) ? LineId : $"{LineId} · {LineName}";
    }

    /// <summary>
    /// Release 다이얼로그용 템플릿 단계. BopLineId = 단계 품번 BOP 스테이션의 라인(공정 일치 첫 행, 활성 라인만).
    /// LineRequired = 그 공정에 활성 라인이 하나라도 있으면 true. Candidates = 그 공정의 활성 라인.
    /// ItemNo = 그 단계가 생산하는 품번 — 코어 공정(INJ)은 CoreItemResolver 가 찾은 코어, 그 외 WO 품번.
    /// NoCore = 코어 공정인데 코어를 못 정함(Missing/Ambiguous) — PP-003 이 그 수주를 거부한다.
    /// NoPrefixLines = LOT 을 발행하는 공정인데 LOT PREFIX 가 없는 활성 라인(10-23) — 후보·BOP 라인에서 빼고, 지정하면 릴리스가 거부한다.
    /// </summary>
    public sealed record RoutingStepPreview(
        int StepSeq, string ProcessCode, string? BopLineId, bool LineRequired,
        IReadOnlyList<LineOption> Candidates, int? StdCycleSec = null,
        string ItemNo = "", bool NoCore = false, IReadOnlyList<string>? NoPrefixLines = null)
    {
        public bool LacksPrefix(string? lineId)
            => lineId is not null && NoPrefixLines is not null && NoPrefixLines.Contains(lineId, StringComparer.OrdinalIgnoreCase);

        /// <summary>그 공정의 활성 라인이 전부 LOT PREFIX 없음이라 지정할 라인이 없다 — PP-003 이 그 수주를 NoLotPrefix 로 뺀다(10-29).</summary>
        public bool OnlyNoPrefixLines => LineRequired && Candidates.Count == 0 && NoPrefixLines is { Count: > 0 };

        /// <summary>이 단계를 lineId 로 생산할 수 없는 이유가 LOT PREFIX 다 — 접두어 없는 라인 지정, 또는 지정할 라인이 접두어 없는 라인뿐.</summary>
        public bool BlockedByPrefix(string? lineId)
            => LacksPrefix(lineId) || (string.IsNullOrEmpty(lineId) && OnlyNoPrefixLines);
    }

    /// <summary>LOT 을 발행하는 공정 단계에 LOT PREFIX 없는 라인을 지정했다(10-23, LotPrefixRules).</summary>
    public sealed class LotPrefixMissingException(int stepSeq, string processCode, string lineId)
        : InvalidOperationException($"Step {stepSeq} {processCode}: line '{lineId}' has no LOT PREFIX — set it in MD-001.")
    {
        public string LineId { get; } = lineId;
    }

    public sealed record StepLineChoice(int StepSeq, string? LineId);

    /// <param name="ItemNo">단계 생산 품번. 컬럼이 NULL 이면 WO 품번.</param>
    public sealed record StepRow(
        int RoutingLineId, int StepSeq, string ProcessCode, string? LineId, string Status, decimal CompletedQty, string ItemNo);

    /// <summary>Draft/Planned WO 의 라우팅 템플릿 미리보기. 그 외 상태·RoutingType NULL 이면 빈 목록.</summary>
    public List<RoutingStepPreview> PreviewRouting(int woId)
    {
        using var conn = _factory.OpenConnection();
        return ReadPreview(conn, null, woId);
    }

    /// <summary>WO 생성 전(PP-003)에 품목·라우팅으로 보는 템플릿 미리보기. StdCycleSec = 그 공정 BOP 사이클(초).</summary>
    public List<RoutingStepPreview> PreviewRouting(string itemNo, string routingType)
    {
        using var conn = _factory.OpenConnection();
        return ReadPreview(conn, null, itemNo, routingType);
    }

    internal static List<RoutingStepPreview> ReadPreview(SqlConnection conn, SqlTransaction? tx, int woId)
    {
        string? itemNo = null, routingType = null;
        using (var cmd = new SqlCommand(
            "SELECT ItemNo, RoutingType FROM dbo.PP_WorkOrder WHERE WoID = @WoID AND Status IN ('Draft','Planned');", conn, tx))
        {
            cmd.Parameters.Add("@WoID", SqlDbType.Int).Value = woId;
            using var rdr = cmd.ExecuteReader();
            if (rdr.Read()) { itemNo = rdr["ItemNo"] as string; routingType = rdr["RoutingType"] as string; }
        }
        if (itemNo is null || routingType is null) return new();
        return ReadPreview(conn, tx, itemNo, routingType);
    }

    internal static List<RoutingStepPreview> ReadPreview(SqlConnection conn, SqlTransaction? tx, string itemNo, string routingType)
    {
        // 코어는 여기서 한 번만 해석한다 — PP-003 미리보기·WO 발행(ReleaseCore)·PP-APS WO 생성이 같은 값을 본다.
        // 사출품 판정은 PP-APS 와 같은 InjFlag 기준(10-14)
        var core = CoreItemResolver.ReadByInjFlag(conn, tx, itemNo);
        var coreItem = core.StepItemNo(itemNo);

        var sql = $"""
            SELECT rs.StepSeq, rs.ProcessCode,
                   CASE WHEN rs.ProcessCode = @CoreProc THEN @Core ELSE @ItemNo END AS StepItemNo,
                   (SELECT TOP 1 st.LineID
                    FROM   dbo.MD_Bop b
                    JOIN   dbo.MD_Station    st ON st.StationCode = b.StationCode
                    JOIN   dbo.MD_Line       sl ON sl.LineID      = st.LineID
                    JOIN   dbo.MD_WorkCenter sw ON sw.WCID        = sl.WCID
                    WHERE  b.ItemNo = CASE WHEN rs.ProcessCode = @CoreProc THEN @Core ELSE @ItemNo END
                      AND  b.RoutingType = @RT AND ISNULL(b.ActiveFlag,1) = 1
                      AND  sw.ProcessCode = rs.ProcessCode
                      AND  ISNULL(sl.Status,'ACTIVE') <> 'INACTIVE'
                      AND  (sw.ProcessCode NOT IN ({LotPrefixRules.LotProcessSqlList}) OR NULLIF(RTRIM(sl.LotPrefix), '') IS NOT NULL)
                    ORDER  BY b.StepSeq) AS BopLineID,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.MD_Line l
                                          JOIN dbo.MD_WorkCenter wc ON wc.WCID = l.WCID
                                          WHERE wc.ProcessCode = rs.ProcessCode
                                            AND ISNULL(l.Status,'ACTIVE') <> 'INACTIVE')
                             THEN 1 ELSE 0 END AS bit) AS LineRequired,
                   (SELECT TOP 1 CAST(b.StdCycleTime AS int)
                    FROM   dbo.MD_Bop b
                    JOIN   dbo.MD_Station    st ON st.StationCode = b.StationCode
                    JOIN   dbo.MD_Line       sl ON sl.LineID      = st.LineID
                    JOIN   dbo.MD_WorkCenter sw ON sw.WCID        = sl.WCID
                    WHERE  b.ItemNo = CASE WHEN rs.ProcessCode = @CoreProc THEN @Core ELSE @ItemNo END
                      AND  b.RoutingType = @RT
                      AND  sw.ProcessCode = rs.ProcessCode
                    ORDER  BY b.StepSeq) AS StdCycleSec
            FROM   dbo.MD_RoutingStep rs
            WHERE  rs.RoutingType = @RT AND ISNULL(rs.ActiveFlag,1) = 1
            ORDER  BY rs.StepSeq;

            SELECT wc.ProcessCode, l.LineID, l.LineName, l.LineNameEn,
                   CAST(CASE WHEN wc.ProcessCode IN ({LotPrefixRules.LotProcessSqlList}) AND NULLIF(RTRIM(l.LotPrefix), '') IS NULL
                             THEN 1 ELSE 0 END AS bit) AS NoPrefix
            FROM   dbo.MD_Line l
            JOIN   dbo.MD_WorkCenter wc ON wc.WCID = l.WCID
            WHERE  ISNULL(l.Status,'ACTIVE') <> 'INACTIVE'
              AND  wc.ProcessCode IN (SELECT ProcessCode FROM dbo.MD_RoutingStep
                                      WHERE RoutingType = @RT AND ISNULL(ActiveFlag,1) = 1)
            ORDER  BY wc.ProcessCode, l.LineID;
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@ItemNo",   SqlDbType.VarChar, 20).Value = itemNo;
        cmd.Parameters.Add("@Core",     SqlDbType.VarChar, 20).Value = coreItem;
        cmd.Parameters.Add("@CoreProc", SqlDbType.VarChar, 10).Value = CoreItemResolver.CoreProcess;
        cmd.Parameters.Add("@RT",       SqlDbType.Char, 1).Value     = routingType;
        using var rdr = cmd.ExecuteReader();

        var raw = new List<(int Seq, string Proc, string Item, string? Bop, bool Req, int? Cyc)>();
        while (rdr.Read())
            raw.Add((Convert.ToInt32(rdr["StepSeq"]), (string)rdr["ProcessCode"], (string)rdr["StepItemNo"],
                     rdr["BopLineID"] as string, (bool)rdr["LineRequired"], rdr["StdCycleSec"] as int?));

        var cands = new Dictionary<string, List<LineOption>>();
        var noPrefix = new Dictionary<string, List<string>>();
        if (rdr.NextResult())
            while (rdr.Read())
            {
                var proc = (string)rdr["ProcessCode"];
                if ((bool)rdr["NoPrefix"])
                {
                    if (!noPrefix.TryGetValue(proc, out var np)) noPrefix[proc] = np = new();
                    np.Add((string)rdr["LineID"]);
                    continue;
                }
                if (!cands.TryGetValue(proc, out var list)) cands[proc] = list = new();
                list.Add(new LineOption((string)rdr["LineID"], MasterDataRepository.LocalName(rdr["LineName"] as string, rdr["LineNameEn"] as string)));
            }

        return raw.Select(r => new RoutingStepPreview(
                r.Seq, r.Proc, r.Bop, r.Req,
                cands.TryGetValue(r.Proc, out var c) ? c : Array.Empty<LineOption>(), r.Cyc,
                r.Item, CoreItemResolver.IsCoreProcess(r.Proc) && core.NoCore,
                noPrefix.TryGetValue(r.Proc, out var np) ? np : null))
            .ToList();
    }

    /// <summary>
    /// All WOs across all lines for the PP-004 management grid.
    /// Returns Draft + Planned + Released + In Progress always; Closed/Cancelled only within the last <paramref name="recentClosedDays"/> days.
    /// </summary>
    public List<WorkOrderDto> ListAll(int recentClosedDays = 30)
    {
        const string sql = """
            SELECT w.WoID, w.WoNumber, w.ItemNo, i.ItemName,
                   w.OrderQty, w.OpenQty, w.CompletedQty, w.LineID,
                   w.MoldID, w.RecipeID, w.DueDate, w.ProdDeadline, w.Status, w.TerminalLock,
                   ISNULL(w.Priority,5) AS Priority,
                   w.RoutingType,
                   CAST(
                       CASE WHEN EXISTS(SELECT 1 FROM dbo.MD_BOM bm WHERE bm.ParentItemNo = w.ItemNo)
                             AND EXISTS(SELECT 1 FROM dbo.MD_BOP bp WHERE bp.ItemNo        = w.ItemNo)
                            THEN 1 ELSE 0 END
                   AS BIT) AS Phase0Complete,
                   NULL AS SapRef,
                   so.SoNumber AS SoNumber,
                   w.SourceType, w.SourceRef,
                   (SELECT STRING_AGG(CAST(COALESCE(r.LineID, r.ProcessCode + N'(—)') AS nvarchar(40)), N' → ')
                               WITHIN GROUP (ORDER BY r.StepSeq)
                    FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = w.WoID) AS RouteLines
            FROM   dbo.PP_WorkOrder w
            JOIN   dbo.MD_Item      i  ON i.ItemNo = w.ItemNo
            LEFT JOIN dbo.PP_CustomerOrder so ON so.SoID = w.SoID
            WHERE  w.Status IN ('Draft','Planned','Released','In Progress')
               OR (w.Status = 'Closed'
                   AND w.ActualEnd >= DATEADD(day, -@Days, CAST(GETDATE() AS date)))
               OR (w.Status = 'Cancelled'
                   AND w.ModifiedTS >= DATEADD(day, -@Days, CAST(GETDATE() AS date)))
            ORDER  BY CASE w.Status
                           WHEN 'In Progress' THEN 0
                           WHEN 'Released'    THEN 1
                           WHEN 'Draft'       THEN 2
                           ELSE 3 END,
                      ISNULL(w.Priority,5),
                      ISNULL(w.DueDate,'9999-12-31'),
                      w.WoID;
            """;

        return Query(sql, cmd => cmd.Parameters.Add("@Days", SqlDbType.Int).Value = recentClosedDays);
    }

    /// <summary>
    /// 이 라인에 배정된 공정 단계가 열려 있는 WO (단계 Status Released/In Progress).
    /// 반환 DTO 의 LineId·Status·CompletedQty 는 단계 값이다 (WorkOrderDto 주석 참고).
    /// </summary>
    public List<WorkOrderDto> ListForLine(string lineId)
    {
        const string sql = $"""
            SELECT w.WoID, w.WoNumber, w.ItemNo, i.ItemName,
                   w.OrderQty, w.OpenQty, r.CompletedQty, r.LineID,
                   {WoMoldSql}, w.RecipeID, w.DueDate, r.Status, r.TerminalLock,
                   ISNULL(w.Priority,5) AS Priority, w.RoutingType,
                   r.RoutingLineID, r.StepSeq, r.ProcessCode,
                   COALESCE(r.ItemNo, w.ItemNo) AS StepItemNo
            FROM   dbo.PP_WorkOrderRouting r
            JOIN   dbo.PP_WorkOrder w ON w.WoID   = r.WoID
            JOIN   dbo.MD_Item      i ON i.ItemNo = w.ItemNo
            WHERE  r.LineID = @LineID
              AND  {OpenStepWhere}
            ORDER  BY {OpenStepOrder}, r.StepSeq;
            """;

        return Query(sql, cmd => cmd.Parameters.Add("@LineID", SqlDbType.VarChar, 20).Value = lineId);
    }

    /// <summary>Single WO by id (used by INJ-04 after Accept).</summary>
    public WorkOrderDto? GetById(int woId)
    {
        const string sql = "dbo.SP_POP_WO_GetById";

        return Query(sql, cmd => cmd.Parameters.Add("@WoID", SqlDbType.Int).Value = woId)
               .FirstOrDefault();
    }

    /// <summary>WO 가 만들어진 수주(주문) 내용 — 생산·납품 때 주문을 정확히 파악하도록 WO 팝업에 보인다. 수주 없는 WO(재고 보충)는 null.</summary>
    public sealed record WoOrderInfo(int SoId, string? SoNumber, int? SoLineNo, string? CustomerId, string? CustomerName,
        string? ItemNo, string? ItemName, decimal OrderQty, decimal ShippedQty, DateTime? OrderDate, DateTime? RequestedDeliveryDate,
        DateTime? PromisedDate, string? Status, decimal WoQtyTotal, int WoCount, decimal ThisWoQty);

    public WoOrderInfo? GetWoOrderInfo(string woNumber)
    {
        const string sql = """
            SELECT o.SoID, o.SoNumber, o.SoLineNo, o.CustomerID, c.CustomerName, o.ItemNo, i.ItemName,
                   ISNULL(o.OrderQty,0) AS OrderQty, ISNULL(o.ShippedQty,0) AS ShippedQty,
                   o.OrderDate, o.RequestedDeliveryDate, o.PromisedDate, o.Status,
                   ISNULL(t.Qty,0) AS WoQtyTotal, ISNULL(t.Cnt,0) AS WoCount, ISNULL(w.OrderQty,0) AS ThisWoQty
            FROM   dbo.PP_WorkOrder w
            JOIN   dbo.PP_CustomerOrder o ON o.SoID = w.SoID
            LEFT JOIN dbo.MD_Customer c ON c.CustomerID = o.CustomerID
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = o.ItemNo
            OUTER APPLY (SELECT SUM(x.OrderQty) AS Qty, COUNT(*) AS Cnt FROM dbo.PP_WorkOrder x
                         WHERE x.SoID = o.SoID AND ISNULL(x.Status,'') <> 'Cancelled') t
            WHERE  w.WoNumber = @Wo;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Wo", "PP_WorkOrder.WoNumber", woNumber ?? "");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return new((int)r["SoID"], r["SoNumber"] as string, r["SoLineNo"] as int?, r["CustomerID"] as string, r["CustomerName"] as string,
            r["ItemNo"] as string, r["ItemName"] as string, Convert.ToDecimal(r["OrderQty"]), Convert.ToDecimal(r["ShippedQty"]),
            r["OrderDate"] as DateTime?, r["RequestedDeliveryDate"] as DateTime?, r["PromisedDate"] as DateTime?, r["Status"] as string,
            Convert.ToDecimal(r["WoQtyTotal"]), Convert.ToInt32(r["WoCount"]), Convert.ToDecimal(r["ThisWoQty"]));
    }

    /// <summary>WO 번호로 한 건 — 상태와 관계없이(목록 조회는 끝난 WO 를 일정 기간만 준다). 팝업·연결 화면용.</summary>
    public WorkOrderDto? GetByNumber(string woNumber)
    {
        const string sql = """
            SELECT w.WoID, w.WoNumber, w.ItemNo, i.ItemName,
                   w.OrderQty, w.OpenQty, w.CompletedQty, w.LineID,
                   w.MoldID, w.RecipeID, w.DueDate, w.ProdDeadline, w.Status, w.TerminalLock,
                   ISNULL(w.Priority,5) AS Priority,
                   w.RoutingType,
                   CAST(CASE WHEN EXISTS(SELECT 1 FROM dbo.MD_BOM bm WHERE bm.ParentItemNo = w.ItemNo)
                              AND EXISTS(SELECT 1 FROM dbo.MD_BOP bp WHERE bp.ItemNo        = w.ItemNo)
                             THEN 1 ELSE 0 END AS BIT) AS Phase0Complete,
                   NULL AS SapRef,
                   so.SoNumber AS SoNumber,
                   w.SourceType, w.SourceRef,
                   (SELECT STRING_AGG(CAST(COALESCE(r.LineID, r.ProcessCode + N'(—)') AS nvarchar(40)), N' → ')
                               WITHIN GROUP (ORDER BY r.StepSeq)
                    FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = w.WoID) AS RouteLines
            FROM   dbo.PP_WorkOrder w
            JOIN   dbo.MD_Item      i  ON i.ItemNo = w.ItemNo
            LEFT JOIN dbo.PP_CustomerOrder so ON so.SoID = w.SoID
            WHERE  w.WoNumber = @N;
            """;
        return Query(sql, cmd => cmd.Parameters.Add("@N", SqlDbType.VarChar, 20).Value = woNumber).FirstOrDefault();
    }

    /// <summary>그 라인에서 지금 로그인해 있는 POP 단말(열린 세션).</summary>
    public sealed record OperatorSession(string Operator, string? Terminal, DateTime StartedAt);

    /// <summary>
    /// 공정 단계(라인)별 작업자 — Sessions = 그 라인의 열린 POP 세션(로그아웃·만료 전), LastOperator = 이 작업지시 실적을 마지막으로 올린 사번.
    /// 현재 작업자의 정본은 열린 세션이고, 세션이 없으면 마지막 실적자가 「최근」으로 보인다.
    /// </summary>
    public sealed record StepOperators(string LineId, IReadOnlyList<OperatorSession> Sessions, string? LastOperator, DateTime? LastAt,
        IReadOnlyList<ResultOperator>? Workers = null);

    /// <summary>이 작업지시의 그 라인 실적을 올린 사람 — 양품 수량(역분개 제외)과 첫·마지막 실적 시각. 끝난 공정의 「당시 담당자」 기준.</summary>
    public sealed record ResultOperator(string Operator, decimal GoodQty, DateTime FirstAt, DateTime LastAt, DateTime? LoggedOutAt = null);

    public List<StepOperators> ListStepOperators(int woId)
    {
        const string sql = """
            SELECT DISTINCT r.LineID FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = @Wo AND r.LineID IS NOT NULL;

            SELECT s.LineID, s.OperatorID, s.TerminalID, s.StartedAt
            FROM   dbo.PR_PopSession s
            WHERE  s.LoggedOutAt IS NULL AND s.ExpiresAt > SYSDATETIME() AND s.LineID IN
                   (SELECT r.LineID FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = @Wo)
            ORDER  BY s.StartedAt DESC;

            SELECT x.LineID, x.OperatorID, x.EntryAt FROM (
                SELECT p.LineID, p.OperatorID, p.EntryAt,
                       ROW_NUMBER() OVER (PARTITION BY p.LineID ORDER BY p.EntryAt DESC, p.ResultID DESC) AS rn
                FROM   dbo.PR_ProductionResult p WHERE p.WoID = @Wo AND p.OperatorID IS NOT NULL) x
            WHERE x.rn = 1;

            ;WITH g AS (
                SELECT p.LineID, p.OperatorID, SUM(CASE WHEN p.GoodQty > 0 THEN p.GoodQty ELSE 0 END) AS GoodQty, MIN(p.EntryAt) AS FirstAt, MAX(p.EntryAt) AS LastAt
                FROM   dbo.PR_ProductionResult p WHERE p.WoID = @Wo AND p.OperatorID IS NOT NULL
                GROUP  BY p.LineID, p.OperatorID)
            SELECT g.LineID, g.OperatorID, g.GoodQty, g.FirstAt, g.LastAt,
                   -- 그 사람이 마지막 실적 뒤 처음 로그아웃한 시각(세션이 로그아웃 없이 만료됐으면 NULL)
                   (SELECT MIN(s.LoggedOutAt) FROM dbo.PR_PopSession s
                    WHERE s.OperatorID = g.OperatorID AND s.LineID = g.LineID AND s.LoggedOutAt IS NOT NULL AND s.LoggedOutAt >= g.LastAt) AS LoggedOutAt
            FROM   g ORDER BY g.FirstAt;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read()) lines.Add((string)r["LineID"]);
        var sessions = new Dictionary<string, List<OperatorSession>>(StringComparer.OrdinalIgnoreCase);
        r.NextResult();
        while (r.Read())
        {
            var line = (string)r["LineID"];
            if (!sessions.TryGetValue(line, out var l)) sessions[line] = l = new();
            l.Add(new OperatorSession((string)r["OperatorID"], r["TerminalID"] as string, (DateTime)r["StartedAt"]));
        }
        var last = new Dictionary<string, (string Op, DateTime At)>(StringComparer.OrdinalIgnoreCase);
        r.NextResult();
        while (r.Read()) last[(string)r["LineID"]] = ((string)r["OperatorID"], (DateTime)r["EntryAt"]);
        var workers = new Dictionary<string, List<ResultOperator>>(StringComparer.OrdinalIgnoreCase);
        r.NextResult();
        while (r.Read())
        {
            var line = r["LineID"] as string ?? "";
            if (!workers.TryGetValue(line, out var wl)) workers[line] = wl = new();
            wl.Add(new ResultOperator((string)r["OperatorID"], Convert.ToDecimal(r["GoodQty"]), (DateTime)r["FirstAt"], (DateTime)r["LastAt"], r["LoggedOutAt"] as DateTime?));
        }
        return lines.Select(line => new StepOperators(line,
            sessions.TryGetValue(line, out var ss) ? ss : [],
            last.TryGetValue(line, out var lt) ? lt.Op : null,
            last.TryGetValue(line, out var lt2) ? lt2.At : null,
            workers.TryGetValue(line, out var ws) ? ws : [])).ToList();
    }

    /// <summary>작업지시에 연결된 LOT 한 건 — 흐름 보기의 LOT 칩.</summary>
    public sealed record WoLotRow(string LotCode, string? ProcessCode, string? Status, string? ItemNo, DateTime? At);

    /// <summary>
    /// 작업지시의 LOT — LOT 이 WO 에 묶였거나(tbl_Lot.WoID) 그 WO 의 실적을 올린 LOT. 확정 전(RAW) LOT 은 WO 에 아직 묶이지 않아 나오지 않는다.
    /// 공정·생성 순.
    /// </summary>
    public List<WoLotRow> ListWoLots(int woId, int take = 300)
    {
        const string sql = """
            SELECT TOP (@Take) l.LotCode, l.ProcessCode, l.Status, l.ItemNo, COALESCE(l.ProducedAt, l.CreatedTS) AS At
            FROM   dbo.tbl_Lot l
            WHERE  l.WoID = @Wo OR l.LotID IN (SELECT r.LotID FROM dbo.PR_ProductionResult r WHERE r.WoID = @Wo AND r.LotID IS NOT NULL)
            ORDER  BY l.ProcessCode, COALESCE(l.ProducedAt, l.CreatedTS), l.LotID;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = take;
        using var r = cmd.ExecuteReader();
        var list = new List<WoLotRow>();
        while (r.Read())
            list.Add(new((string)r["LotCode"], r["ProcessCode"] as string, r["Status"] as string, r["ItemNo"] as string, r["At"] as DateTime?));
        return list;
    }

    /// <summary>작업지시 LOT 이 실린 팔레트 한 건(단계별) — Stage = INJ·IMG·PNT(POP 매핑, PR_LotPallet) · WH(창고 현재 재고) · SHIP(출하된 팔레트).
    /// 같은 팔레트가 여러 단계에 나올 수 있고 단계마다 다를 수도 있다. Shipped=SHIP 행, LocationNo=WH 행의 FG 위치(미지정이면 null).</summary>
    public sealed record WoPalletRow(string PalletNo, decimal Qty, int LotCount, string? LocationNo, bool Shipped, DateTime? ShippedAt, string Stage = "WH");

    /// <summary>LOT↔팔레트 단계 순서 — 화면 정렬용.</summary>
    public static int PalletStageOrder(string? stage) => stage switch { "INJ" => 1, "IMG" => 2, "PNT" => 3, "WH" => 4, "SHIP" => 5, _ => 9 };

    static bool HasLotPalletTable(SqlConnection conn)
    {
        using var c = new SqlCommand("SELECT OBJECT_ID(N'dbo.PR_LotPallet', N'U');", conn);
        return c.ExecuteScalar() is not (null or DBNull);
    }

    /// <summary>
    /// WoLot(작업지시 LOT) 뒤에 붙는 CTE 두 개.
    ///  · LotPal = LOT 의 창고 팔레트 — WH_Inventory.PalletNo, 없으면 부모 행(ParentLotNo)이 팔레트(UnitType PALLET)면 그 번호. 출하 뒤(Qty 0) 행도 남는다.
    ///  · WoShip = LOT 의 출하 — 팔레트 출하는 FG_Shipment.LotNo 가 팔레트 번호라 LOT 으로 바로 못 찾는다. 출하 확정이 LOT 마다 남기는
    ///    출고 거래(WH_InventoryTransaction SourceType FG_OUTBOUND, SourceID = ShipmentID)로 잇고, 예전 LOT 단위 출하(FG_Shipment.LotNo = LOT)도 함께 본다.
    /// </summary>
    const string WoPalletCte = """
        LotPal AS (
            SELECT i.LotNo COLLATE DATABASE_DEFAULT AS LotNo,
                   COALESCE(NULLIF(LTRIM(RTRIM(i.PalletNo)), ''), p.LotNo) COLLATE DATABASE_DEFAULT AS PalletNo,
                   i.Qty, NULLIF(LTRIM(RTRIM(i.LocationNo)), '') COLLATE DATABASE_DEFAULT AS LocationNo
            FROM   dbo.WH_Inventory i JOIN WoLot w ON w.LotCode = i.LotNo
            LEFT   JOIN dbo.WH_Inventory p ON p.LotNo = i.ParentLotNo AND p.UnitType = 'PALLET'
            WHERE  COALESCE(NULLIF(LTRIM(RTRIM(i.PalletNo)), ''), p.LotNo) IS NOT NULL
        ),
        WoShip AS (
            SELECT t.LotNo COLLATE DATABASE_DEFAULT AS LotNo, s.ShipmentID, s.ShippedAt,
                   COALESCE(NULLIF(LTRIM(RTRIM(s.PalletNo)), ''), CASE WHEN s.UnitType = 'PALLET' THEN s.LotNo END) COLLATE DATABASE_DEFAULT AS PalletNo
            FROM   dbo.WH_InventoryTransaction t JOIN WoLot w ON w.LotCode = t.LotNo
            JOIN   dbo.FG_Shipment s ON s.ShipmentID = t.SourceID
            WHERE  t.SourceType = 'FG_OUTBOUND'
            UNION
            SELECT s.LotNo COLLATE DATABASE_DEFAULT, s.ShipmentID, s.ShippedAt, NULLIF(LTRIM(RTRIM(s.PalletNo)), '') COLLATE DATABASE_DEFAULT
            FROM   dbo.FG_Shipment s JOIN WoLot w ON w.LotCode = s.LotNo
        )
        """;

    /// <summary>
    /// 작업지시 팔레트 이력 한 줄(묶음) — Kind: PACK(공정 팔레트 적재) · PROD(생산 입고) · PACKIN(적재·입고) · IN(창고 입고/적치) · MOVE(위치 이동) ·
    /// OUT(창고 출고) · ADJ(조정) · RETURN(고객 반품) · SHIP(출하 확정). PalletNo 가 빈 문자열이면 팔레트 없이 움직인 LOT. FromLocation 은 이동의 이전 위치.
    /// SHIP 줄은 출하 묶음(FG_Delivery)의 번호·트레일러·상태와 고객을 함께 싣는다. EndAt = 묶음의 마지막 시각(한 순간이면 null),
    /// Lots = 묶인 LOT(줄을 누르면 상세 팝업), ActorCount = 담당자 수(Actor 는 첫 담당자). 묶기 규칙은 PalletEventRules.
    /// </summary>
    public sealed record WoPalletEvent(string PalletNo, DateTime At, string Kind, string? Stage, string? Location, string? FromLocation,
        int LotCount, decimal? Qty, string? Actor, string? Note,
        string? DeliveryNo = null, string? TrailerNo = null, string? CustomerId = null, string? DeliveryStatus = null,
        DateTime? EndAt = null, IReadOnlyList<WoPalletLotRow>? Lots = null, int ActorCount = 0);

    /// <summary>팔레트 이력 묶음 안의 LOT 한 건(상세 팝업 한 줄).</summary>
    public sealed record WoPalletLotRow(string LotNo, string? PartNo, DateTime At, decimal? Qty, string? Location, string? FromLocation, string? Actor, string? Note);

    /// <summary>팔레트 이력 원본 — LOT 하나의 거래 한 건. Kind = PACK · PROD · IN · MOVE · OUT · ADJ · RETURN · SHIP.</summary>
    public sealed record WoPalletRawRow(string PalletNo, DateTime At, string Kind, string? Stage, string? Location, string? Note,
        string LotNo, string? PartNo, decimal? Qty, string? Actor,
        int? ShipmentId = null, string? DeliveryNo = null, string? TrailerNo = null, string? CustomerId = null, string? DeliveryStatus = null);

    /// <summary>
    /// 작업지시 LOT 이 실린 팔레트의 생산 → 창고 → 출하 이력(묶음, 시간순). LOT 단위 거래를 읽어 PalletEventRules.Group 으로 묶는다.
    ///  · 출하 출고 거래(FG_OUTBOUND)는 SHIP 줄로만 보인다(같은 출하가 두 번 보이지 않게).
    ///  · 공정 투입 출고(창고 출고가 아닌 OUT — 예: IMG 공정의 사출 코어 투입 IMG_CORE)는 뺀다 — 생산 흐름은 공정 단계 노드가 보인다.
    ///  · 창고 재고에서 팔레트를 못 찾는 LOT(투입돼 재고에서 빠진 코어 등)은 거래 시각 무렵의 공정 팔레트 매핑(PR_LotPallet)으로 찾는다.
    /// </summary>
    public List<WoPalletEvent> ListWoPalletEvents(int woId) => AMES.Data.Services.PalletEventRules.Group(ListWoPalletRawRows(woId));

    public List<WoPalletRawRow> ListWoPalletRawRows(int woId)
    {
        using var conn = _factory.OpenConnection();
        var hasMap = HasLotPalletTable(conn);
        var mapApply = hasMap ? """
                OUTER  APPLY (SELECT TOP (1) m.PalletNo COLLATE DATABASE_DEFAULT AS PalletNo FROM dbo.PR_LotPallet m
                              WHERE m.LotCode = t.LotNo COLLATE DATABASE_DEFAULT AND m.CreatedTS <= DATEADD(second, 5, t.TransactionTime)
                              ORDER BY m.CreatedTS DESC, m.MapID DESC) pp
            """ : """
                OUTER  APPLY (SELECT CAST(NULL AS varchar(50)) AS PalletNo) pp
            """;
        var packSql = hasMap ? """
                UNION ALL
                SELECT m.PalletNo COLLATE DATABASE_DEFAULT, m.CreatedTS, 'PACK', m.Stage COLLATE DATABASE_DEFAULT,
                       CAST(NULL AS varchar(20)), CAST(NULL AS nvarchar(500)), m.LotCode COLLATE DATABASE_DEFAULT,
                       (SELECT TOP (1) l.ItemNo FROM dbo.tbl_Lot l WHERE l.LotCode = m.LotCode) COLLATE DATABASE_DEFAULT,
                       CAST(NULL AS decimal(18,3)), m.CreatedBy COLLATE DATABASE_DEFAULT,
                       CAST(NULL AS int), CAST(NULL AS varchar(30)), CAST(NULL AS nvarchar(50)), CAST(NULL AS varchar(20)), CAST(NULL AS varchar(20))
                FROM   dbo.PR_LotPallet m JOIN WoLot w ON w.LotCode = m.LotCode COLLATE DATABASE_DEFAULT
            """ : "";
        var sql = """
            ;WITH WoLot AS (
                SELECT l.LotCode COLLATE DATABASE_DEFAULT AS LotCode
                FROM   dbo.tbl_Lot l
                WHERE  l.WoID = @Wo OR l.LotID IN (SELECT r.LotID FROM dbo.PR_ProductionResult r WHERE r.WoID = @Wo AND r.LotID IS NOT NULL)
            ),
            """ + WoPalletCte + """
            SELECT TOP (5000) * FROM (
                SELECT COALESCE(lp.PalletNo, pp.PalletNo, '') AS PalletNo, t.TransactionTime AS At,
                       CASE WHEN t.SourceType = 'FG_RETURN' THEN 'RETURN'
                            WHEN t.SourceType = 'PROD_CONFIRM' THEN 'PROD'
                            ELSE t.TransactionType END COLLATE DATABASE_DEFAULT AS Kind,
                       CAST(NULL AS varchar(10)) AS Stage, NULLIF(LTRIM(RTRIM(t.LocationNo)), '') COLLATE DATABASE_DEFAULT AS Location,
                       t.Note COLLATE DATABASE_DEFAULT AS Note, t.LotNo COLLATE DATABASE_DEFAULT AS LotNo, t.PartNo COLLATE DATABASE_DEFAULT AS PartNo,
                       CAST(CASE WHEN t.TransactionType = 'MOVE' THEN COALESCE(t.QtyAfter, ABS(t.QtyChange)) ELSE ABS(t.QtyChange) END AS decimal(18,3)) AS Qty,
                       t.OperatorID COLLATE DATABASE_DEFAULT AS Actor,
                       CAST(NULL AS int) AS ShipmentID, CAST(NULL AS varchar(30)) AS DeliveryNo, CAST(NULL AS nvarchar(50)) AS TrailerNo,
                       CAST(NULL AS varchar(20)) AS CustomerID, CAST(NULL AS varchar(20)) AS DeliveryStatus
                FROM   dbo.WH_InventoryTransaction t JOIN WoLot w ON w.LotCode = t.LotNo
                LEFT   JOIN LotPal lp ON lp.LotNo = t.LotNo COLLATE DATABASE_DEFAULT
            """ + mapApply + """
                WHERE  ISNULL(t.SourceType, '') <> 'FG_OUTBOUND'
                  AND  NOT (t.TransactionType = 'OUT' AND ISNULL(t.SourceType, '') NOT LIKE 'FG%')
                UNION ALL
                SELECT ISNULL(sh.PalletNo, ''), sh.ShippedAt, 'SHIP', NULL, src.LocationNo, NULL, sh.LotNo, src.PartNo,
                       CAST(src.Qty AS decimal(18,3)), s.ShippedBy COLLATE DATABASE_DEFAULT,
                       sh.ShipmentID, d.DeliveryNo COLLATE DATABASE_DEFAULT, d.TrailerNo COLLATE DATABASE_DEFAULT,
                       COALESCE(d.CustomerID, s.CustomerID) COLLATE DATABASE_DEFAULT, d.Status COLLATE DATABASE_DEFAULT
                FROM   WoShip sh
                JOIN   dbo.FG_Shipment s ON s.ShipmentID = sh.ShipmentID
                OUTER  APPLY (SELECT TOP (1) NULLIF(LTRIM(RTRIM(t.LocationNo)), '') COLLATE DATABASE_DEFAULT AS LocationNo, ABS(t.QtyChange) AS Qty,
                                     t.PartNo COLLATE DATABASE_DEFAULT AS PartNo
                              FROM dbo.WH_InventoryTransaction t
                              WHERE t.SourceType = 'FG_OUTBOUND' AND t.SourceID = sh.ShipmentID AND t.LotNo = sh.LotNo COLLATE DATABASE_DEFAULT
                              ORDER BY t.TransactionID) src
                OUTER  APPLY (SELECT TOP (1) dl.DeliveryID FROM dbo.FG_DeliveryLoad dl WHERE dl.ShipmentID = sh.ShipmentID ORDER BY dl.LoadID) x
                LEFT   JOIN dbo.FG_Delivery d ON d.DeliveryID = x.DeliveryID
            """ + packSql + """

            ) e
            ORDER  BY e.At;
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var list = new List<WoPalletRawRow>();
        while (r.Read())
        {
            if (r["At"] is not DateTime at || r["LotNo"] is not string lot) continue;
            list.Add(new WoPalletRawRow((string)r["PalletNo"], at, (string)r["Kind"], r["Stage"] as string, r["Location"] as string, r["Note"] as string,
                lot, r["PartNo"] as string, r["Qty"] as decimal?, r["Actor"] as string,
                r["ShipmentID"] as int?, r["DeliveryNo"] as string, r["TrailerNo"] as string, r["CustomerID"] as string, r["DeliveryStatus"] as string));
        }
        return list;
    }

    /// <summary>위치 이동 거래 메모에서 이전 위치 — 「Moved from A to B」(웹·PDA 이동), 「PDA put-away A -> B」. (unassigned)·미지정은 null.</summary>
    public static string? MoveFrom(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        string? from = null;
        const string m1 = "Moved from ";
        var i = note.IndexOf(m1, StringComparison.OrdinalIgnoreCase);
        if (i >= 0)
        {
            var rest = note[(i + m1.Length)..];
            var j = rest.IndexOf(" to ", StringComparison.OrdinalIgnoreCase);
            if (j > 0) from = rest[..j];
        }
        else
        {
            const string m2 = "put-away ";
            i = note.IndexOf(m2, StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                var rest = note[(i + m2.Length)..];
                var j = rest.IndexOf(" -> ", StringComparison.Ordinal);
                if (j > 0) from = rest[..j];
            }
        }
        from = from?.Trim();
        return string.IsNullOrEmpty(from) || from.StartsWith('(') ? null : from;
    }

    /// <summary>작업지시 LOT 이 담긴 팔레트 — 공정(INJ·IMG·PNT) 매핑 이력, 창고 현재 재고, 출하(FG_Shipment). 단계 순서 → 팔레트 번호순.</summary>
    public List<WoPalletRow> ListWoPallets(int woId)
    {
        using var conn = _factory.OpenConnection();
        var stageSql = HasLotPalletTable(conn) ? """
            SELECT m.Stage, m.PalletNo, COUNT(DISTINCT m.LotCode), COUNT(DISTINCT m.LotCode),
                   CAST(NULL AS varchar(50)), CAST(0 AS bit), CAST(NULL AS datetime2)
            FROM   dbo.PR_LotPallet m JOIN WoLot w ON w.LotCode = m.LotCode COLLATE DATABASE_DEFAULT
            GROUP  BY m.Stage, m.PalletNo
            UNION ALL
            """ : "";
        var sql = """
            ;WITH WoLot AS (
                SELECT l.LotCode COLLATE DATABASE_DEFAULT AS LotCode
                FROM   dbo.tbl_Lot l
                WHERE  l.WoID = @Wo OR l.LotID IN (SELECT r.LotID FROM dbo.PR_ProductionResult r WHERE r.WoID = @Wo AND r.LotID IS NOT NULL)
            ),
            """ + WoPalletCte + """
            SELECT * FROM (
            """ + stageSql + """

            SELECT 'WH', lp.PalletNo, SUM(lp.Qty), COUNT(*), MAX(lp.LocationNo),
                   CAST(0 AS bit), CAST(NULL AS datetime2)
            FROM   LotPal lp
            WHERE  lp.Qty > 0
            GROUP  BY lp.PalletNo
            UNION ALL
            SELECT 'SHIP', sh.PalletNo, 0, COUNT(DISTINCT sh.LotNo), NULL, CAST(1 AS bit), MAX(sh.ShippedAt)
            FROM   WoShip sh
            WHERE  sh.PalletNo IS NOT NULL
            GROUP  BY sh.PalletNo
            ) t (Stage, PalletNo, Qty, LotCount, LocationNo, Shipped, ShippedAt);
            """;
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var list = new List<WoPalletRow>();
        while (r.Read())
            list.Add(new((string)r["PalletNo"], Convert.ToDecimal(r["Qty"]), Convert.ToInt32(r["LotCount"]), r["LocationNo"] as string,
                Convert.ToBoolean(r["Shipped"]), r["ShippedAt"] as DateTime?, (string)r["Stage"]));
        return list.OrderBy(x => PalletStageOrder(x.Stage)).ThenBy(x => x.PalletNo, StringComparer.Ordinal).ToList();
    }

    /// <summary>LOT 전체 목록 한 줄 — 작업지시의 생산품 전체 화면(Pp/WoLots). OperatorText 는 화면이 이름으로 채운다.</summary>
    public sealed record WoLotListRow(string LotCode, string? ProcessCode, string? LineId, string? Station, string? ItemNo, string? Status,
        string? OperatorId, decimal GoodQty, DateTime? At, string? ParentLotCode)
    {
        public string OperatorText { get; init; } = "";
        /// <summary>LOT 조회(PP-LOT)에서만 채운다 — 이 LOT 이 묶인 작업지시.</summary>
        public string? WoNumber { get; init; }
        /// <summary>LOT 조회(PP-LOT)에서만 채운다 — 이 LOT 이 담긴 팔레트 번호(현재 재고 + 출하된 팔레트, 여러 개면 「, 」 로 이음). 없으면 null.</summary>
        public string? PalletNos { get; init; }
    }

    /// <summary>
    /// 작업지시의 LOT 전체(수백~수천 건) — LOT 마다 첫 실적의 작업자·스테이션과 양품 합계를 붙인다. 공정·시간순.
    /// 확정 전(RAW) LOT 은 작업지시에 묶이지 않아 나오지 않는다.
    /// </summary>
    public List<WoLotListRow> ListWoLotsFull(int woId, int take = 50000)
    {
        const string sql = """
            SELECT TOP (@Take) l.LotCode, l.ProcessCode, l.LineID, l.ItemNo, l.Status, COALESCE(l.ProducedAt, l.CreatedTS) AS At,
                   p.LotCode AS ParentLotCode, f.OperatorID, f.Station, ISNULL(f.GoodQty, 0) AS GoodQty
            FROM   dbo.tbl_Lot l
            LEFT JOIN dbo.tbl_Lot p ON p.LotID = l.ParentLotID
            OUTER APPLY (SELECT TOP 1 r.OperatorID, COALESCE(r.StationCode, ps.TerminalID) AS Station,
                                (SELECT SUM(r2.GoodQty) FROM dbo.PR_ProductionResult r2 WHERE r2.LotID = l.LotID) AS GoodQty
                         FROM   dbo.PR_ProductionResult r
                         LEFT JOIN dbo.PR_PopSession ps ON ps.SessionID = r.SessionID
                         WHERE  r.LotID = l.LotID ORDER BY r.EntryAt, r.ResultID) f
            WHERE  l.WoID = @Wo OR l.LotID IN (SELECT r3.LotID FROM dbo.PR_ProductionResult r3 WHERE r3.WoID = @Wo AND r3.LotID IS NOT NULL)
            ORDER  BY l.ProcessCode, COALESCE(l.ProducedAt, l.CreatedTS), l.LotID;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = take;
        using var r = cmd.ExecuteReader();
        var list = new List<WoLotListRow>();
        while (r.Read())
            list.Add(new((string)r["LotCode"], r["ProcessCode"] as string, r["LineID"] as string, r["Station"] as string, r["ItemNo"] as string, r["Status"] as string,
                r["OperatorID"] as string, Convert.ToDecimal(r["GoodQty"]), r["At"] as DateTime?, r["ParentLotCode"] as string));
        return list;
    }

    /// <summary>LOT 조회 조건 입력 중 자동 완성 후보 — kind: lot(LOT 번호) · wo(작업지시 번호) · item(LOT 품번). 입력한 글자가 들어 있는 값을 최신순으로 최대 take 건(대소문자 무관).</summary>
    public List<string> SuggestLotFilter(string kind, string? text, int take = 15)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return new();
        var sql = kind switch
        {
            "lot"  => "SELECT TOP (@Take) l.LotCode FROM dbo.tbl_Lot l WHERE CHARINDEX(@T, l.LotCode) > 0 GROUP BY l.LotCode ORDER BY MAX(l.LotID) DESC;",
            "wo"   => "SELECT TOP (@Take) w.WoNumber FROM dbo.PP_WorkOrder w WHERE CHARINDEX(@T, w.WoNumber) > 0 ORDER BY w.WoID DESC;",
            "item" => "SELECT TOP (@Take) l.ItemNo FROM dbo.tbl_Lot l WHERE l.ItemNo IS NOT NULL AND CHARINDEX(@T, l.ItemNo) > 0 GROUP BY l.ItemNo ORDER BY MAX(l.LotID) DESC;",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = Math.Clamp(take, 1, 50);
        ColumnParams.AddFilter(cmd, "@T", null, t);
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add((string)r[0]);
        return list;
    }

    /// <summary>PP-LOT 검색 조건의 공정·상태 선택지 — 실제 LOT 에 있는 값만.</summary>
    public (List<string> Processes, List<string> Statuses) ListLotFilterOptions()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand("SELECT DISTINCT ProcessCode, Status FROM dbo.tbl_Lot;", conn);
        using var r = cmd.ExecuteReader();
        var p = new SortedSet<string>(); var st = new SortedSet<string>();
        while (r.Read()) { if (r["ProcessCode"] is string a && a != "") p.Add(a); if (r["Status"] is string b && b != "") st.Add(b); }
        return (p.ToList(), st.ToList());
    }

    /// <summary>
    /// PP-LOT LOT 조회 — LOT 번호·작업지시 번호·품번(모두 부분 일치, 대소문자·와일드카드 문자 무관)·공정·상태·생산 기간으로 찾는다. 최신순.
    /// 작업지시에 묶이지 않은 확정 전(RAW) LOT 도 찾는다. 페이지(skip·take)만 읽고 작업자·팔레트 같은 무거운 정보도 그 페이지 건에만 붙인다 — Total 은 조건에 맞는 전체 건수.
    /// </summary>
    public (List<WoLotListRow> Rows, int Total) SearchLotsPage(string? lot, string? wo, string? item, string? process, string? status, DateTime? from, DateTime? to, int skip, int take)
    {
        using var conn = _factory.OpenConnection();
        var stageUnion = HasLotPalletTable(conn)
            ? "SELECT m.PalletNo, m.Stage, CASE m.Stage WHEN 'INJ' THEN 1 WHEN 'IMG' THEN 2 WHEN 'PNT' THEN 3 ELSE 9 END FROM dbo.PR_LotPallet m WHERE m.LotCode = l.LotCode COLLATE DATABASE_DEFAULT UNION"
            : "";
        const string filter = """
            WHERE  (@Lot  = N'' OR CHARINDEX(@Lot,  l.LotCode) > 0)
              AND  (@Wo   = N'' OR CHARINDEX(@Wo,   ISNULL(w.WoNumber, N'')) > 0)
              AND  (@Item = N'' OR CHARINDEX(@Item, ISNULL(l.ItemNo, N'')) > 0)
              AND  (@Proc = N'' OR l.ProcessCode = @Proc)
              AND  (@Stat = N'' OR l.Status = @Stat)
              AND  (@From IS NULL OR COALESCE(l.ProducedAt, l.CreatedTS) >= @From)
              AND  (@To   IS NULL OR COALESCE(l.ProducedAt, l.CreatedTS) <  DATEADD(day, 1, @To))
            """;
        var sql = """
            SELECT COUNT(*) FROM dbo.tbl_Lot l LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            """ + "\n" + filter + "\n" + """

            ;
            SELECT l.LotCode, l.ProcessCode, l.LineID, l.ItemNo, l.Status, COALESCE(l.ProducedAt, l.CreatedTS) AS At,
                   p.LotCode AS ParentLotCode, w.WoNumber, f.OperatorID, f.Station, ISNULL(f.GoodQty, 0) AS GoodQty, pl.Pallets
            FROM  (SELECT l.LotID, COALESCE(l.ProducedAt, l.CreatedTS) AS SortAt
                   FROM   dbo.tbl_Lot l LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            """ + "\n" + filter + "\n" + """

                   ORDER  BY COALESCE(l.ProducedAt, l.CreatedTS) DESC, l.LotID DESC
                   OFFSET @Skip ROWS FETCH NEXT @Take ROWS ONLY) k
            JOIN   dbo.tbl_Lot l ON l.LotID = k.LotID
            LEFT JOIN dbo.tbl_Lot p ON p.LotID = l.ParentLotID
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            OUTER APPLY (SELECT TOP 1 r.OperatorID, COALESCE(r.StationCode, ps.TerminalID) AS Station,
                                (SELECT SUM(r2.GoodQty) FROM dbo.PR_ProductionResult r2 WHERE r2.LotID = l.LotID) AS GoodQty
                         FROM   dbo.PR_ProductionResult r
                         LEFT JOIN dbo.PR_PopSession ps ON ps.SessionID = r.SessionID
                         WHERE  r.LotID = l.LotID ORDER BY r.EntryAt, r.ResultID) f
            OUTER APPLY (SELECT STRING_AGG(g.T, ', ') WITHIN GROUP (ORDER BY g.Ord, g.PalletNo) AS Pallets
                         FROM (SELECT x.PalletNo, MIN(x.Ord) AS Ord, x.PalletNo + ' (' + STRING_AGG(x.Stage, '/') WITHIN GROUP (ORDER BY x.Ord) + ')' AS T
                               FROM (
            """ + stageUnion + """

                                     SELECT i.PalletNo, 'WH', 4 FROM dbo.WH_Inventory i WHERE i.LotNo = l.LotCode COLLATE DATABASE_DEFAULT AND i.PalletNo IS NOT NULL AND i.Qty > 0
                                     UNION
                                     SELECT s.PalletNo, 'SHIP', 5 FROM dbo.FG_Shipment s WHERE s.LotNo = l.LotCode COLLATE DATABASE_DEFAULT AND s.PalletNo IS NOT NULL
                                    ) x (PalletNo, Stage, Ord)
                               GROUP BY x.PalletNo) g) pl
            ORDER  BY k.SortAt DESC, l.LotID DESC;
            """;
        using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 120 };
        cmd.Parameters.Add("@Skip", SqlDbType.Int).Value = Math.Max(0, skip);
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = Math.Max(1, take);
        ColumnParams.AddFilter(cmd, "@Lot", null, (lot ?? "").Trim());
        ColumnParams.AddFilter(cmd, "@Wo", null, (wo ?? "").Trim());
        ColumnParams.AddFilter(cmd, "@Item", null, (item ?? "").Trim());
        ColumnParams.AddFilter(cmd, "@Proc", "tbl_Lot.ProcessCode", (process ?? "").Trim());
        ColumnParams.AddFilter(cmd, "@Stat", "tbl_Lot.Status", (status ?? "").Trim());
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = (object?)from?.Date ?? DBNull.Value;
        cmd.Parameters.Add("@To", SqlDbType.Date).Value = (object?)to?.Date ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        var total = r.Read() ? Convert.ToInt32(r.GetValue(0)) : 0;
        r.NextResult();
        var list = new List<WoLotListRow>();
        while (r.Read())
            list.Add(new((string)r["LotCode"], r["ProcessCode"] as string, r["LineID"] as string, r["Station"] as string, r["ItemNo"] as string, r["Status"] as string,
                r["OperatorID"] as string, Convert.ToDecimal(r["GoodQty"]), r["At"] as DateTime?, r["ParentLotCode"] as string) { WoNumber = r["WoNumber"] as string, PalletNos = r["Pallets"] as string });
        return (list, total);
    }

    /// <summary>PP-LOT 조건에 맞는 LOT 을 앞에서 take 건(엑셀·테스트용). 화면 목록은 <see cref="SearchLotsPage"/>.</summary>
    public List<WoLotListRow> SearchLots(string? lot, string? wo, string? item, string? process, string? status, DateTime? from, DateTime? to, int take = 5001)
        => SearchLotsPage(lot, wo, item, process, status, from, to, 0, take).Rows;

    // ── LOT 작업지시 이동 ─────────────────────────────────────────────────────
    // POP 은 확정 때 라인·품번이 같은 열린 단계 중 빠른 WO 에 LOT 을 자동으로 붙인다. 엉뚱한 WO 에 붙은 LOT 을 다른 WO 로 옮기거나(같은 라인·품번·공정의 열린 단계),
    // WO 에서 풀어(재고) 둔다. 팔레트·창고 재고는 건드리지 않는다.

    /// <summary>LOT 이동 후보 WO 한 건 — 같은 공정·라인·품번의 열린 단계가 있는 작업지시.</summary>
    public sealed record LotMoveTarget(int WoId, string WoNumber, string? Status, decimal OrderQty, decimal StepCompletedQty, DateTime? DueDate);

    /// <summary>이 공정·라인·품번의 LOT 을 받을 수 있는 작업지시 — 종결(완료·입고·마감·취소)이 아니고 단계가 Released·In Progress 인 것. POP 자동 연결 순서(진행 중 → 우선순위 → 납기).</summary>
    public List<LotMoveTarget> ListLotMoveTargets(string processCode, string lineId, string itemNo, int? excludeWoId = null)
    {
        const string sql = """
            SELECT w.WoID, w.WoNumber, w.Status, ISNULL(w.OrderQty, 0) AS OrderQty, r.CompletedQty, w.DueDate
            FROM   dbo.PP_WorkOrderRouting r JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID
            WHERE  r.ProcessCode = @Proc AND r.LineID = @Line AND COALESCE(r.ItemNo, w.ItemNo) = @Item
              AND  r.Status IN ('Released', 'In Progress')
              AND  ISNULL(w.Status, 'Draft') NOT IN ('Completed', 'Stocked', 'Closed', 'Cancelled')
              AND  (@Excl IS NULL OR w.WoID <> @Excl)
            ORDER  BY CASE WHEN r.Status = 'In Progress' THEN 0 ELSE 1 END, ISNULL(w.Priority, 5), ISNULL(w.DueDate, '9999-12-31'), w.WoID;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Excl", SqlDbType.Int).Value = (object?)excludeWoId ?? DBNull.Value;
        ColumnParams.AddFilter(cmd, "@Proc", "PP_WorkOrderRouting.ProcessCode", processCode);
        ColumnParams.AddFilter(cmd, "@Line", "PP_WorkOrderRouting.LineID", lineId);
        ColumnParams.AddFilter(cmd, "@Item", "PP_WorkOrder.ItemNo", itemNo);
        using var r = cmd.ExecuteReader();
        var list = new List<LotMoveTarget>();
        while (r.Read())
            list.Add(new(Convert.ToInt32(r["WoID"]), (string)r["WoNumber"], r["Status"] as string, Convert.ToDecimal(r["OrderQty"]), Convert.ToDecimal(r["CompletedQty"]), r["DueDate"] as DateTime?));
        return list;
    }

    /// <summary>이동 원천 묶음 — 같은 작업지시(WoId NULL = 재고)·공정·라인·품번의 확정(CONFIRMED) LOT. 수량을 입력해 순번대로 옮기는 단위.</summary>
    public sealed record LotMoveGroup(int? WoId, string? WoNumber, string ProcessCode, string LineId, string ItemNo, int LotCount);

    /// <summary>고른 LOT 들이 속한 작업지시(재고 포함)의 묶음 — 그 WO 의 확정 LOT 전체를 공정·라인·품번별로 센다.</summary>
    public List<LotMoveGroup> ListLotMoveGroups(IEnumerable<string> lotCodes)
    {
        const string sql = """
            ;WITH Src AS (SELECT DISTINCT l.WoID FROM dbo.tbl_Lot l WHERE l.LotCode IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@Codes, ',')))
            SELECT l.WoID, w.WoNumber, l.ProcessCode, l.LineID, l.ItemNo, COUNT(*) AS N
            FROM   dbo.tbl_Lot l LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            WHERE  l.Status = 'CONFIRMED' AND l.ProcessCode IS NOT NULL AND l.LineID IS NOT NULL AND l.ItemNo IS NOT NULL
              AND  EXISTS (SELECT 1 FROM Src s WHERE s.WoID = l.WoID OR (s.WoID IS NULL AND l.WoID IS NULL))
            GROUP  BY l.WoID, w.WoNumber, l.ProcessCode, l.LineID, l.ItemNo
            ORDER  BY w.WoNumber, l.ProcessCode, l.ItemNo;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Codes", SqlDbType.NVarChar, -1).Value = string.Join(",", lotCodes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()));
        using var r = cmd.ExecuteReader();
        var list = new List<LotMoveGroup>();
        while (r.Read())
            list.Add(new(r["WoID"] as int?, r["WoNumber"] as string, (string)r["ProcessCode"], (string)r["LineID"], (string)r["ItemNo"], Convert.ToInt32(r["N"])));
        return list;
    }

    /// <summary>묶음의 확정 LOT 을 LOT 번호 순번(짧은 번호 → 번호순)으로 fromLot 부터 take 건 — 수량을 입력해 앞에서부터 옮길 때 대상. fromLot 이 없으면 처음부터.</summary>
    public List<string> ListLotMoveSequence(int? woId, string processCode, string lineId, string itemNo, string? fromLot, int take)
    {
        const string sql = """
            SELECT TOP (@Take) l.LotCode
            FROM   dbo.tbl_Lot l
            WHERE  l.Status = 'CONFIRMED' AND l.ProcessCode = @Proc AND l.LineID = @Line AND l.ItemNo = @Item
              AND  ((@Wo IS NULL AND l.WoID IS NULL) OR l.WoID = @Wo)
              AND  (@From = N'' OR LEN(l.LotCode) > LEN(@From) OR (LEN(l.LotCode) = LEN(@From) AND l.LotCode >= @From))
            ORDER  BY LEN(l.LotCode), l.LotCode;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Take", SqlDbType.Int).Value = Math.Max(1, take);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = (object?)woId ?? DBNull.Value;
        ColumnParams.AddFilter(cmd, "@Proc", "tbl_Lot.ProcessCode", processCode);
        ColumnParams.AddFilter(cmd, "@Line", "tbl_Lot.LineID", lineId);
        ColumnParams.AddFilter(cmd, "@Item", "tbl_Lot.ItemNo", itemNo);
        ColumnParams.AddFilter(cmd, "@From", "tbl_Lot.LotCode", (fromLot ?? "").Trim());
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add((string)r["LotCode"]);
        return list;
    }

    /// <summary>이동 미리보기의 한쪽(원래 WO 또는 받는 WO) — 해당 단계 실적이 Before → After 로 바뀐다. Finished = 이미 끝난 WO(원래 쪽은 수량만 줄고 상태는 유지).
    /// WillClose = 받는 쪽 실적이 주문 수량에 닿아 단계·WO 가 닫힘, WillReopen = 원래 쪽 실적이 주문 수량 밑으로 내려가 닫혀 있던 단계가 다시 열림.</summary>
    public sealed record LotMoveSide(int WoId, string WoNumber, string? WoStatus, decimal OrderQty, decimal Before, decimal After, bool Finished, bool WillClose, bool WillReopen);
    /// <summary>이동 미리보기 — GoodQty = 옮기는 LOT 의 양품 합계. 쓰기 없음(<see cref="MoveLots"/> 와 같은 규칙으로 값만 계산).</summary>
    public sealed record LotMovePreview(int LotCount, decimal GoodQty, LotMoveSide? Source, LotMoveSide? Target);

    /// <summary>옮기면 반영될 값 — 원래 WO 단계 실적에서 양품을 빼고 받는 WO 단계 실적에 더한 결과. 단계를 못 찾으면 그쪽은 null.</summary>
    public LotMovePreview PreviewLotMove(IReadOnlyCollection<string> lotCodes, int? fromWoId, int? toWoId, string processCode, string lineId, string itemNo)
    {
        using var conn = _factory.OpenConnection();
        decimal good; int count;
        using (var cmd = new SqlCommand("""
            SELECT COUNT(DISTINCT l.LotID), ISNULL(SUM(r.GoodQty), 0)
            FROM   dbo.tbl_Lot l LEFT JOIN dbo.PR_ProductionResult r ON r.LotID = l.LotID
            WHERE  l.LotCode IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@Codes, ','));
            """, conn))
        {
            cmd.Parameters.Add("@Codes", SqlDbType.NVarChar, -1).Value = string.Join(",", lotCodes);
            using var r = cmd.ExecuteReader(); r.Read();
            count = Convert.ToInt32(r.GetValue(0)); good = Convert.ToDecimal(r.GetValue(1));
        }
        LotMoveSide? Side(int? woId, bool isTarget)
        {
            if (woId is not int id) return null;
            using var cmd = new SqlCommand("""
                SELECT TOP 1 w.WoNumber, w.Status, ISNULL(w.OrderQty, 0) AS OrderQty, r.CompletedQty
                FROM   dbo.PP_WorkOrderRouting r JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID
                WHERE  r.WoID = @Wo AND r.ProcessCode = @Proc AND r.LineID = @Line AND COALESCE(r.ItemNo, w.ItemNo) = @Item
                ORDER  BY r.StepSeq;
                """, conn);
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = id;
            ColumnParams.AddFilter(cmd, "@Proc", "PP_WorkOrderRouting.ProcessCode", processCode);
            ColumnParams.AddFilter(cmd, "@Line", "PP_WorkOrderRouting.LineID", lineId);
            ColumnParams.AddFilter(cmd, "@Item", "PP_WorkOrder.ItemNo", itemNo);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            var status = r["Status"] as string; var order = Convert.ToDecimal(r["OrderQty"]); var before = Convert.ToDecimal(r["CompletedQty"]);
            var finished = WoStatusRules.IsFinished(status);
            var after = isTarget ? before + good : Math.Max(0m, before - good);
            return new LotMoveSide(id, (string)r["WoNumber"], status, order, before, after, finished,
                WillClose: isTarget && after >= order && order > 0, WillReopen: !isTarget && !finished && before >= order && after < order && order > 0);
        }
        return new LotMovePreview(count, good, Side(fromWoId, false), Side(toWoId, true));
    }

    /// <summary>이동 거부 사유 — Code: NotFound(없는 LOT) · NotConfirmed(확정(CONFIRMED) 아님) · SameWo(이미 그 WO) · NoSource(WO 없음, 해제할 것 없음) · NoTargetStep(받을 단계 없음·종결 WO) · ItemMismatch(받는 WO 에 이 LOT 품번이 없음).</summary>
    public sealed record LotMoveError(string LotCode, string Code);
    public sealed record LotMoveResult(int Moved, IReadOnlyList<LotMoveError> Errors) { public bool Ok => Errors.Count == 0; }

    /// <summary>
    /// LOT 을 다른 작업지시로 옮긴다(toWoId = null 이면 WO 에서 풀어 재고로 둔다). 모두 한 트랜잭션 — 하나라도 거부되면 아무것도 바꾸지 않고 사유를 돌려준다.
    /// 옮기는 일: tbl_Lot·PR_ProductionResult·PR_DefectDetail 의 WoID 를 바꾸고, 원래 WO 단계 CompletedQty 에서 양품만큼 빼고(<see cref="BumpStepCompleted"/> — 끝났던 단계·WO 는 다시 열린다)
    /// 새 WO 단계에 더한다(OrderQty 에 닿으면 단계·WO 가 닫힌다). 받는 쪽은 LOT 과 같은 공정·라인·품번의 열린 단계여야 한다. 확정(CONFIRMED) LOT 만 옮긴다.
    /// </summary>
    public LotMoveResult MoveLots(IReadOnlyCollection<string> lotCodes, int? toWoId, string actor)
    {
        var errors = new List<LotMoveError>();
        var codes = lotCodes.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codes.Count == 0) return new(0, errors);
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        try
        {
            var moved = 0;
            foreach (var code in codes)
            {
                int lotId; string? item, line, proc, status; int? curWo;
                using (var cmd = new SqlCommand("SELECT LotID, ItemNo, LineID, ProcessCode, Status, WoID FROM dbo.tbl_Lot WITH (UPDLOCK, ROWLOCK) WHERE LotCode = @L;", conn, tx))
                {
                    ColumnParams.AddFilter(cmd, "@L", "tbl_Lot.LotCode", code);
                    using var r = cmd.ExecuteReader();
                    if (!r.Read()) { errors.Add(new(code, "NotFound")); continue; }
                    lotId = Convert.ToInt32(r["LotID"]); item = r["ItemNo"] as string; line = r["LineID"] as string; proc = r["ProcessCode"] as string;
                    status = r["Status"] as string; curWo = r["WoID"] as int?;
                }
                if (!string.Equals(status, "CONFIRMED", StringComparison.OrdinalIgnoreCase)) { errors.Add(new(code, "NotConfirmed")); continue; }
                if (curWo == toWoId) { errors.Add(new(code, toWoId is null ? "NoSource" : "SameWo")); continue; }

                decimal good;
                using (var cmd = new SqlCommand("SELECT ISNULL(SUM(GoodQty), 0) FROM dbo.PR_ProductionResult WHERE LotID = @L;", conn, tx))
                {
                    cmd.Parameters.Add("@L", SqlDbType.Int).Value = lotId;
                    good = Convert.ToDecimal(cmd.ExecuteScalar());
                }

                int? targetStep = null;
                if (toWoId is int to)
                {
                    targetStep = FindLotStep(conn, tx, to, proc, line, item, openOnly: true);
                    if (targetStep is null)
                    {
                        // 받는 WO 에 이 품번 자체가 없으면 품목 불일치, 품번은 있는데 공정·라인·상태가 안 맞으면 NoTargetStep
                        errors.Add(new(code, WoHasItem(conn, tx, to, item) ? "NoTargetStep" : "ItemMismatch")); continue;
                    }
                }
                if (errors.Count > 0) continue;   // 이미 거부가 있으면 아무것도 쓰지 않는다 — 검사만 이어서 사유를 모은다

                if (curWo is int from && FindLotStep(conn, tx, from, proc, line, item, openOnly: false) is int srcStep && good != 0m)
                {
                    // 이미 끝난(완료·입고·마감·취소) WO 에서 빼는 경우엔 수량만 줄이고 상태는 되돌리지 않는다 — 끝난 WO 가 다시 열리면 안 된다
                    if (IsWoFinished(conn, tx, from)) SubtractFinishedStep(conn, tx, srcStep, good, actor);
                    else BumpStepCompleted(conn, tx, srcStep, -good, actor);
                }
                if (targetStep is int ts && good != 0m)
                    BumpStepCompleted(conn, tx, ts, good, actor);

                foreach (var table in new[] { "tbl_Lot", "PR_ProductionResult", "PR_DefectDetail" })
                {
                    using var cmd = new SqlCommand($"UPDATE dbo.{table} SET WoID = @W WHERE LotID = @L;", conn, tx);
                    cmd.Parameters.Add("@W", SqlDbType.Int).Value = (object?)toWoId ?? DBNull.Value;
                    cmd.Parameters.Add("@L", SqlDbType.Int).Value = lotId;
                    cmd.ExecuteNonQuery();
                }
                moved++;
            }
            if (errors.Count > 0) { tx.Rollback(); return new(0, errors); }
            tx.Commit();
            return new(moved, errors);
        }
        catch { tx.Rollback(); throw; }
    }

    static bool WoHasItem(SqlConnection conn, SqlTransaction tx, int woId, string? item)
    {
        using var cmd = new SqlCommand("""
            SELECT TOP 1 1 FROM dbo.PP_WorkOrder w LEFT JOIN dbo.PP_WorkOrderRouting r ON r.WoID = w.WoID
            WHERE w.WoID = @Wo AND (w.ItemNo = @Item OR r.ItemNo = @Item);
            """, conn, tx);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        ColumnParams.AddFilter(cmd, "@Item", "PP_WorkOrder.ItemNo", item ?? "");
        return cmd.ExecuteScalar() is not null;
    }

    static bool IsWoFinished(SqlConnection conn, SqlTransaction tx, int woId)
    {
        using var cmd = new SqlCommand("SELECT Status FROM dbo.PP_WorkOrder WHERE WoID = @Wo;", conn, tx);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        return WoStatusRules.IsFinished(cmd.ExecuteScalar() as string);
    }

    /// <summary>끝난 WO 의 단계 CompletedQty 만 줄인다(상태·ActualEnd 는 그대로). 라인이 있는 마지막 단계면 헤더 CompletedQty 도 같이 줄인다 — BumpStepCompleted 와 같은 동기 규칙.</summary>
    static void SubtractFinishedStep(SqlConnection conn, SqlTransaction tx, int routingLineId, decimal qty, string actor)
    {
        using var cmd = new SqlCommand("""
            DECLARE @Wo int, @Seq int;
            SELECT @Wo = WoID, @Seq = StepSeq FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @RL;
            UPDATE dbo.PP_WorkOrderRouting SET CompletedQty = CASE WHEN CompletedQty - @Q < 0 THEN 0 ELSE CompletedQty - @Q END, ModifiedBy = @By, ModifiedTS = SYSDATETIME() WHERE RoutingLineID = @RL;
            IF @Seq = (SELECT MAX(StepSeq) FROM dbo.PP_WorkOrderRouting WHERE WoID = @Wo AND LineID IS NOT NULL)
                UPDATE dbo.PP_WorkOrder SET CompletedQty = (SELECT CompletedQty FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @RL), ModifiedBy = @By, ModifiedTS = SYSDATETIME() WHERE WoID = @Wo;
            """, conn, tx);
        cmd.Parameters.Add("@RL", SqlDbType.Int).Value = routingLineId;
        cmd.Parameters.Add("@Q", SqlDbType.Decimal).Value = qty;
        cmd.Parameters.Add("@By", SqlDbType.VarChar, 20).Value = actor.Length > 20 ? actor[..20] : actor;
        cmd.ExecuteNonQuery();
    }

    /// <summary>작업지시에서 LOT 의 공정·라인·품번에 맞는 단계(StepSeq 가 작은 쪽). openOnly 면 Released·In Progress 이고 WO 가 종결이 아닌 것만.</summary>
    static int? FindLotStep(SqlConnection conn, SqlTransaction tx, int woId, string? proc, string? line, string? item, bool openOnly)
    {
        var sql = """
            SELECT TOP 1 r.RoutingLineID
            FROM   dbo.PP_WorkOrderRouting r WITH (UPDLOCK, ROWLOCK) JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID
            WHERE  r.WoID = @Wo AND r.ProcessCode = @Proc AND r.LineID = @Line AND COALESCE(r.ItemNo, w.ItemNo) = @Item
            """ + (openOnly ? """

              AND  r.Status IN ('Released', 'In Progress') AND ISNULL(w.Status, 'Draft') NOT IN ('Completed', 'Stocked', 'Closed', 'Cancelled')
            """ : "") + """

            ORDER  BY r.StepSeq;
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        ColumnParams.AddFilter(cmd, "@Proc", "PP_WorkOrderRouting.ProcessCode", proc ?? "");
        ColumnParams.AddFilter(cmd, "@Line", "PP_WorkOrderRouting.LineID", line ?? "");
        ColumnParams.AddFilter(cmd, "@Item", "PP_WorkOrder.ItemNo", item ?? "");
        return cmd.ExecuteScalar() is int id ? id : null;
    }

    public sealed record LotResultRow(DateTime? At, string? ProcessCode, string? LineId, decimal GoodQty, string? OperatorId, string? MoldId, string? WoNumber, string? Station = null);
    /// <summary>작업지시의 공정별 작업 이력 한 줄 — 같은 공정·라인·스테이션·작업자의 실적 묶음. HasThisLot = 조회한 LOT 이 이 줄에 포함됨.</summary>
    public sealed record LotProcessRow(string? ProcessCode, string? LineId, string? Station, string? OperatorId, decimal GoodQty, DateTime FirstAt, DateTime LastAt, bool HasThisLot);
    public sealed record LotDefectRow(DateTime? At, string? DefectCode, decimal Qty, string? Disposition, string? CauseCode);
    public sealed record LotStockRow(string? PalletNo, string? LocationNo, decimal Qty, string? PartNo);
    public sealed record LotDetail(int LotId, string LotCode, string? ItemNo, string? ItemName, string? ProcessCode, string? LineId, string? Status,
        DateTime? ProducedAt, string? WoNumber, string? ParentLotCode, IReadOnlyList<string> ChildLotCodes,
        IReadOnlyList<LotResultRow> Results, IReadOnlyList<LotDefectRow> Defects, IReadOnlyList<LotStockRow> Stock,
        IReadOnlyList<LotProcessRow>? ProcessHistory = null);

    /// <summary>LOT 번호 한 건의 내용 — 기본 정보·부모/자식 LOT·실적·불량·현재 재고(팔레트·위치). 없는 번호는 null.</summary>
    public LotDetail? GetLotDetail(string lotCode)
    {
        const string sql = """
            SELECT l.LotID, l.LotCode, l.ItemNo, i.ItemName, l.ProcessCode, l.LineID, l.Status, COALESCE(l.ProducedAt, l.CreatedTS) AS At,
                   w.WoNumber, p.LotCode AS ParentLotCode
            FROM   dbo.tbl_Lot l
            LEFT JOIN dbo.MD_Item i ON i.ItemNo = l.ItemNo
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = l.WoID
            LEFT JOIN dbo.tbl_Lot p ON p.LotID = l.ParentLotID
            WHERE  l.LotCode = @Lot;

            SELECT c.LotCode FROM dbo.tbl_Lot c JOIN dbo.tbl_Lot l ON l.LotID = c.ParentLotID WHERE l.LotCode = @Lot ORDER BY c.LotID;

            SELECT r.EntryAt, r.ProcessCode, r.LineID, r.GoodQty, r.OperatorID, r.MoldID, w.WoNumber, COALESCE(r.StationCode, ps.TerminalID) AS Station
            FROM   dbo.PR_ProductionResult r
            JOIN   dbo.tbl_Lot l ON l.LotID = r.LotID
            LEFT JOIN dbo.PR_PopSession ps ON ps.SessionID = r.SessionID
            LEFT JOIN dbo.PP_WorkOrder w ON w.WoID = r.WoID
            WHERE  l.LotCode = @Lot ORDER BY r.EntryAt, r.ResultID;

            SELECT d.DetectedAt, d.DefectCode, d.Qty, d.Disposition, d.CauseCode
            FROM   dbo.PR_DefectDetail d JOIN dbo.tbl_Lot l ON l.LotID = d.LotID
            WHERE  l.LotCode = @Lot ORDER BY d.DetectedAt, d.DefectID;

            SELECT x.PalletNo, x.LocationNo, x.Qty, x.PartNo FROM dbo.WH_Inventory x WHERE x.LotNo = @Lot AND x.Qty > 0;

            -- 이 LOT 이 속한 작업지시의 공정별 작업 이력(어느 공정·라인·스테이션·작업자) — 시간순
            SELECT r.ProcessCode, r.LineID, COALESCE(r.StationCode, ps.TerminalID) AS Station, r.OperatorID,
                   SUM(CASE WHEN r.GoodQty > 0 THEN r.GoodQty ELSE 0 END) AS GoodQty, MIN(r.EntryAt) AS FirstAt, MAX(r.EntryAt) AS LastAt,
                   MAX(CASE WHEN r.LotID = me.LotID THEN 1 ELSE 0 END) AS HasThisLot
            FROM   dbo.tbl_Lot me
            JOIN   dbo.PR_ProductionResult r ON r.WoID = me.WoID
            LEFT JOIN dbo.PR_PopSession ps ON ps.SessionID = r.SessionID
            WHERE  me.LotCode = @Lot AND r.OperatorID IS NOT NULL
            GROUP  BY r.ProcessCode, r.LineID, COALESCE(r.StationCode, ps.TerminalID), r.OperatorID
            ORDER  BY MIN(r.EntryAt);
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Lot", "tbl_Lot.LotCode", lotCode ?? "");
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        var id = (int)r["LotID"];
        var code = (string)r["LotCode"];
        var item = r["ItemNo"] as string; var name = r["ItemName"] as string; var proc = r["ProcessCode"] as string;
        var line = r["LineID"] as string; var status = r["Status"] as string; var at = r["At"] as DateTime?;
        var wo = r["WoNumber"] as string; var parent = r["ParentLotCode"] as string;
        var children = new List<string>(); var results = new List<LotResultRow>(); var defects = new List<LotDefectRow>(); var stock = new List<LotStockRow>();
        r.NextResult();
        while (r.Read()) children.Add((string)r["LotCode"]);
        r.NextResult();
        while (r.Read())
            results.Add(new(r["EntryAt"] as DateTime?, r["ProcessCode"] as string, r["LineID"] as string, Convert.ToDecimal(r["GoodQty"]), r["OperatorID"] as string, r["MoldID"] as string, r["WoNumber"] as string, r["Station"] as string));
        r.NextResult();
        while (r.Read())
            defects.Add(new(r["DetectedAt"] as DateTime?, r["DefectCode"] as string, Convert.ToDecimal(r["Qty"]), r["Disposition"] as string, r["CauseCode"] as string));
        r.NextResult();
        while (r.Read())
            stock.Add(new(r["PalletNo"] as string, r["LocationNo"] as string, Convert.ToDecimal(r["Qty"]), r["PartNo"] as string));
        var history = new List<LotProcessRow>();
        r.NextResult();
        while (r.Read())
            history.Add(new(r["ProcessCode"] as string, r["LineID"] as string, r["Station"] as string, r["OperatorID"] as string,
                Convert.ToDecimal(r["GoodQty"]), (DateTime)r["FirstAt"], (DateTime)r["LastAt"], Convert.ToInt32(r["HasThisLot"]) == 1));
        return new LotDetail(id, code, item, name, proc, line, status, at, wo, parent, children, results, defects, stock, history);
    }

    /// <summary>작업지시 하나의 계획 → 실행 연결(수주 · 생성 경로 · 슬롯 · 실적). 화면 상세와 재무 자료의 기준.</summary>
    public sealed record WoTraceRow(
        string WoNumber, string? SourceType, string? SourceRef,
        string? SoNumber, int? SoLineNo, string? CustomerId, decimal? SoQty, DateTime? SoDue,
        int SlotCount, DateTime? SlotFrom, DateTime? SlotTo, decimal SlotQty,
        decimal GoodQty, int DefectCount, int LotCount,
        string? ApsStatus, DateTime? ApsAt);

    /// <summary>
    /// 공정 단계 하나의 계획·실행 — 슬롯(그 단계 라인)·실적(그 공정)을 단계별로 나눈 값. WoTraceRow 의 합계는 INJ 와 IMG 를 모두 더해
    /// 같은 제품이 공정마다 한 번씩 세어지므로(주문 10 인데 양품 20), 흐름 보기는 이 단계별 값을 보인다.
    /// </summary>
    public sealed record WoStepTrace(int StepSeq, string ProcessCode, string? LineId, int SlotCount, decimal SlotQty, decimal GoodQty, int DefectCount, int LotCount);

    public List<WoStepTrace> ListStepTrace(int woId)
    {
        const string sql = """
            SELECT r.StepSeq, r.ProcessCode, r.LineID,
                   (SELECT COUNT(*) FROM dbo.PP_LineSchedule s WHERE s.WoID = r.WoID AND s.LineID = r.LineID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotCount,
                   (SELECT ISNULL(SUM(s.PlannedQty), 0) FROM dbo.PP_LineSchedule s WHERE s.WoID = r.WoID AND s.LineID = r.LineID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotQty,
                   (SELECT ISNULL(SUM(p.GoodQty), 0) FROM dbo.PR_ProductionResult p WHERE p.WoID = r.WoID AND p.ProcessCode = r.ProcessCode) AS GoodQty,
                   (SELECT COUNT(*) FROM dbo.PR_DefectDetail d WHERE d.WoID = r.WoID AND d.ProcessCode = r.ProcessCode) AS DefectCount,
                   (SELECT COUNT(DISTINCT p.LotID) FROM dbo.PR_ProductionResult p WHERE p.WoID = r.WoID AND p.ProcessCode = r.ProcessCode AND p.LotID IS NOT NULL) AS LotCount
            FROM   dbo.PP_WorkOrderRouting r
            WHERE  r.WoID = @Wo
            ORDER  BY r.StepSeq;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var list = new List<WoStepTrace>();
        while (r.Read())
            list.Add(new(Convert.ToInt32(r["StepSeq"]), (string)r["ProcessCode"], r["LineID"] as string, Convert.ToInt32(r["SlotCount"]),
                Convert.ToDecimal(r["SlotQty"]), Convert.ToDecimal(r["GoodQty"]), Convert.ToInt32(r["DefectCount"]), Convert.ToInt32(r["LotCount"])));
        return list;
    }

    /// <summary>작업지시 공정별 워크스테이션 실적 — 실적(PR_ProductionResult.StationCode) 기준. StationCode NULL(스테이션 미기록: 이전 실적·PDA·웹 입력)은 한 줄로 묶는다.</summary>
    public sealed record WoStationRow(string ProcessCode, string? StationCode, string? StationName, decimal GoodQty, int LotCount, DateTime? LastAt);

    public List<WoStationRow> ListStepStations(int woId)
    {
        const string sql = """
            SELECT p.ProcessCode, p.StationCode, MAX(st.StationName) AS StationName,
                   ISNULL(SUM(p.GoodQty), 0) AS GoodQty, COUNT(DISTINCT p.LotID) AS LotCount, MAX(p.EntryAt) AS LastAt
            FROM   dbo.PR_ProductionResult p
            LEFT JOIN dbo.MD_Station st ON st.StationCode = p.StationCode
            WHERE  p.WoID = @Wo
            GROUP  BY p.ProcessCode, p.StationCode
            ORDER  BY p.ProcessCode, p.StationCode;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var list = new List<WoStationRow>();
        while (r.Read())
            list.Add(new((string)r["ProcessCode"], r["StationCode"] as string, r["StationName"] as string, Convert.ToDecimal(r["GoodQty"]), Convert.ToInt32(r["LotCount"]), r["LastAt"] as DateTime?));
        return list;
    }

    /// <summary>
    /// WO 팝업 「시간별 생산」 한 칸 — 공정·라인·정시(時) 단위 양품 합계(PR_ProductionResult.EntryAt)와 불량 수량(PR_DefectDetail, 발견 시각).
    /// 교대·일 단위 묶음은 <see cref="AMES.Data.Services.WoHourlyRules"/> 가 이 값으로 만든다. ProdDate·ShiftCode 는 그 시간 실적의 생산일·교대.
    /// </summary>
    public sealed record WoHourCell(string ProcessCode, string? LineId, DateTime Hour, decimal GoodQty, int ResultCount, decimal DefectQty, DateTime? ProdDate, string? ShiftCode, decimal PlanQty = 0);

    /// <param name="includePlan">2단계 — 라인 슬롯 계획(<see cref="ListWoHourPlan"/>)을 PlanQty 칸으로 함께 돌려준다.</param>
    public List<WoHourCell> ListWoHourly(int woId, bool includePlan = true)
    {
        const string sql = """
            WITH g AS (
                SELECT ISNULL(p.ProcessCode, '') AS ProcessCode, ISNULL(p.LineID, '') AS LineID,
                       DATEADD(hour, DATEDIFF(hour, 0, p.EntryAt), 0) AS Hr,
                       SUM(ISNULL(p.GoodQty, 0)) AS GoodQty, COUNT(*) AS Cnt, MAX(p.ProdDate) AS ProdDate, MAX(p.ShiftCode) AS ShiftCode
                FROM   dbo.PR_ProductionResult p
                WHERE  p.WoID = @Wo AND p.EntryAt IS NOT NULL
                GROUP  BY ISNULL(p.ProcessCode, ''), ISNULL(p.LineID, ''), DATEADD(hour, DATEDIFF(hour, 0, p.EntryAt), 0)),
            d AS (
                SELECT ISNULL(d.ProcessCode, '') AS ProcessCode, ISNULL(COALESCE(r.LineID, l.LineID), '') AS LineID,
                       DATEADD(hour, DATEDIFF(hour, 0, COALESCE(d.DetectedAt, d.CreatedTS)), 0) AS Hr,
                       SUM(ISNULL(d.Qty, 1)) AS DefQty
                FROM   dbo.PR_DefectDetail d
                LEFT JOIN dbo.PR_ProductionResult r ON r.ResultID = d.ResultID
                LEFT JOIN dbo.tbl_Lot l ON l.LotID = d.LotID
                WHERE  d.WoID = @Wo AND COALESCE(d.DetectedAt, d.CreatedTS) IS NOT NULL
                GROUP  BY ISNULL(d.ProcessCode, ''), ISNULL(COALESCE(r.LineID, l.LineID), ''), DATEADD(hour, DATEDIFF(hour, 0, COALESCE(d.DetectedAt, d.CreatedTS)), 0))
            SELECT COALESCE(g.ProcessCode, d.ProcessCode) AS ProcessCode, COALESCE(g.LineID, d.LineID) AS LineID, COALESCE(g.Hr, d.Hr) AS Hr,
                   ISNULL(g.GoodQty, 0) AS GoodQty, ISNULL(g.Cnt, 0) AS Cnt, ISNULL(d.DefQty, 0) AS DefQty, g.ProdDate, g.ShiftCode
            FROM   g FULL OUTER JOIN d ON d.ProcessCode = g.ProcessCode AND d.LineID = g.LineID AND d.Hr = g.Hr
            ORDER  BY Hr, ProcessCode, LineID;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        var list = new List<WoHourCell>();
        while (r.Read())
        {
            var line = (string)r["LineID"];
            list.Add(new((string)r["ProcessCode"], line.Length == 0 ? null : line, (DateTime)r["Hr"], Convert.ToDecimal(r["GoodQty"]), Convert.ToInt32(r["Cnt"]),
                Convert.ToDecimal(r["DefQty"]), r["ProdDate"] as DateTime?, r["ShiftCode"] as string));
        }
        r.Close();   // 같은 연결로 계획을 읽는다
        if (includePlan) list.AddRange(ListWoHourPlan(conn, woId));
        return list;
    }

    /// <summary>
    /// 「시간별 생산」 2단계 계획 — 이 WO 의 라인 슬롯(PP_LineSchedule, EntryType WO·취소 제외)을 정시마다 나눈 계획 수량(PlanQty 만 있는 칸).
    /// 공정은 그 라인의 라우팅 단계 공정, 생산일·교대는 실적과 같은 규칙(SYS_Config 전기일 · 공통코드 WORK_SHIFT, <see cref="ProdCalendar"/>).
    /// </summary>
    List<WoHourCell> ListWoHourPlan(SqlConnection conn, int woId)
    {
        const string sql = """
            SELECT s.LineID, s.ScheduleDate, ISNULL(s.StartMin, 0) AS StartMin, ISNULL(s.EndMin, 0) AS EndMin, s.PlannedQty,
                   (SELECT TOP 1 r.ProcessCode FROM dbo.PP_WorkOrderRouting r WHERE r.WoID = s.WoID AND r.LineID = s.LineID ORDER BY r.StepSeq) AS ProcessCode
            FROM   dbo.PP_LineSchedule s
            WHERE  s.WoID = @Wo AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED'
              AND  s.ScheduleDate IS NOT NULL AND ISNULL(s.PlannedQty, 0) > 0;
            """;
        var slots = new List<(string? Line, DateTime Date, int Start, int End, decimal Qty, string? Proc)>();
        using (var cmd = new SqlCommand(sql, conn))
        {
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                slots.Add((r["LineID"] as string, (DateTime)r["ScheduleDate"], Convert.ToInt32(r["StartMin"]), Convert.ToInt32(r["EndMin"]),
                    Convert.ToDecimal(r["PlannedQty"]), r["ProcessCode"] as string));
        }
        if (slots.Count == 0) return new();

        var shifts = new List<(string Code, string? Window)>();
        using (var cmd = new SqlCommand(ProdCalendar.ShiftsSql, conn))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) shifts.Add((r["CodeValue"] as string ?? "", r["Attribute1"] as string));
        var cutoff = TimeSpan.Zero;
        using (var cmd = new SqlCommand("SELECT TOP 1 ConfigValue FROM dbo.SYS_Config WHERE ConfigKey = @K ORDER BY ConfigID;", conn))
        {
            ColumnParams.AddFilter(cmd, "@K", "SYS_Config.ConfigKey", ProdCalendar.CutoffConfigKey);
            if (ProdCalendar.TryParseCutoff(cmd.ExecuteScalar() as string, out var c)) cutoff = c;
        }

        return slots
            .SelectMany(s => WoHourlyRules.SpreadSlot(s.Date, s.Start, s.End, s.Qty).Select(h => (s.Proc, s.Line, h.Hour, h.Qty)))
            .GroupBy(x => (Proc: x.Proc ?? "", Line: x.Line ?? "", x.Hour))
            .Select(g => new WoHourCell(g.Key.Proc, g.Key.Line.Length == 0 ? null : g.Key.Line, g.Key.Hour, 0, 0, 0,
                ProdCalendar.ProdDateOf(g.Key.Hour, cutoff), ProdCalendar.ShiftOf(g.Key.Hour, shifts), g.Sum(x => x.Qty)))
            .ToList();
    }

    /// <summary>「시간별 생산」 칸 상세 — 실적 한 건(LOT·수량·작업자·금형·사이클·그 실적에 등록된 불량).</summary>
    public sealed record WoResultRow(int ResultId, DateTime? EntryAt, string? LotCode, decimal GoodQty, string? Operator, string? MoldId, int? CycleSec,
        DateTime? ProdDate, string? ShiftCode, string? StationCode, decimal DefectQty);

    /// <summary>「시간별 생산」 칸 상세 — 불량 등록 한 건.</summary>
    public sealed record WoDefectRow(DateTime? At, string? LotCode, string? DefectCode, decimal Qty, string? Note, string? Disposition);

    public sealed record WoHourDetail(List<WoResultRow> Results, List<WoDefectRow> Defects);

    /// <summary>공정·라인의 [from, to) 실적과 불량. lineId 가 null 이면 라인이 비어 있는 실적.</summary>
    public WoHourDetail GetWoHourDetail(int woId, string processCode, string? lineId, DateTime from, DateTime to)
    {
        const string sql = """
            SELECT p.ResultID, p.EntryAt, l.LotCode, ISNULL(p.GoodQty, 0) AS GoodQty, p.OperatorID, p.MoldID, p.CycleSec, p.ProdDate, p.ShiftCode, p.StationCode,
                   (SELECT ISNULL(SUM(ISNULL(d.Qty, 1)), 0) FROM dbo.PR_DefectDetail d WHERE d.ResultID = p.ResultID) AS DefQty
            FROM   dbo.PR_ProductionResult p
            LEFT JOIN dbo.tbl_Lot l ON l.LotID = p.LotID
            WHERE  p.WoID = @Wo AND ISNULL(p.ProcessCode, '') = @Proc AND ISNULL(p.LineID, '') = @Line
              AND  p.EntryAt >= @From AND p.EntryAt < @To
            ORDER  BY p.EntryAt, p.ResultID;

            SELECT COALESCE(d.DetectedAt, d.CreatedTS) AS At, l.LotCode, d.DefectCode, ISNULL(d.Qty, 1) AS Qty, d.ReasonNote, d.Disposition
            FROM   dbo.PR_DefectDetail d
            LEFT JOIN dbo.PR_ProductionResult r ON r.ResultID = d.ResultID
            LEFT JOIN dbo.tbl_Lot l ON l.LotID = d.LotID
            WHERE  d.WoID = @Wo AND ISNULL(d.ProcessCode, '') = @Proc AND ISNULL(COALESCE(r.LineID, l.LineID), '') = @Line
              AND  COALESCE(d.DetectedAt, d.CreatedTS) >= @From AND COALESCE(d.DetectedAt, d.CreatedTS) < @To
            ORDER  BY At, d.DefectID;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        ColumnParams.AddFilter(cmd, "@Proc", "PR_ProductionResult.ProcessCode", processCode ?? "");
        ColumnParams.AddFilter(cmd, "@Line", "PR_ProductionResult.LineID", lineId ?? "");
        cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
        cmd.Parameters.Add("@To", SqlDbType.DateTime2).Value = to;
        using var r = cmd.ExecuteReader();
        var results = new List<WoResultRow>();
        while (r.Read())
            results.Add(new(Convert.ToInt32(r["ResultID"]), r["EntryAt"] as DateTime?, r["LotCode"] as string, Convert.ToDecimal(r["GoodQty"]), r["OperatorID"] as string,
                r["MoldID"] as string, r["CycleSec"] as int?, r["ProdDate"] as DateTime?, r["ShiftCode"] as string, r["StationCode"] as string, Convert.ToDecimal(r["DefQty"])));
        var defects = new List<WoDefectRow>();
        if (r.NextResult())
            while (r.Read())
                defects.Add(new(r["At"] as DateTime?, r["LotCode"] as string, r["DefectCode"] as string, Convert.ToDecimal(r["Qty"]), r["ReasonNote"] as string, r["Disposition"] as string));
        return new(results, defects);
    }

    public WoTraceRow? GetTrace(int woId)
    {
        const string sql = """
            SELECT w.WoNumber, w.SourceType, w.SourceRef,
                   so.SoNumber, so.SoLineNo, so.CustomerID, so.OrderQty AS SoQty, so.RequestedDeliveryDate AS SoDue,
                   (SELECT COUNT(*)                FROM dbo.PP_LineSchedule s WHERE s.WoID = w.WoID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotCount,
                   (SELECT MIN(s.ScheduleDate)     FROM dbo.PP_LineSchedule s WHERE s.WoID = w.WoID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotFrom,
                   (SELECT MAX(s.ScheduleDate)     FROM dbo.PP_LineSchedule s WHERE s.WoID = w.WoID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotTo,
                   (SELECT ISNULL(SUM(s.PlannedQty), 0) FROM dbo.PP_LineSchedule s WHERE s.WoID = w.WoID AND s.EntryType = 'WO' AND ISNULL(s.Status, '') <> 'CANCELLED') AS SlotQty,
                   (SELECT ISNULL(SUM(r.GoodQty), 0) FROM dbo.PR_ProductionResult r WHERE r.WoID = w.WoID) AS GoodQty,
                   (SELECT COUNT(*)                FROM dbo.PR_DefectDetail d WHERE d.WoID = w.WoID) AS DefectCount,
                   (SELECT COUNT(DISTINCT r.LotID) FROM dbo.PR_ProductionResult r WHERE r.WoID = w.WoID AND r.LotID IS NOT NULL) AS LotCount,
                   ar.Status AS ApsStatus, ar.CreatedTS AS ApsAt
            FROM   dbo.PP_WorkOrder w
            LEFT JOIN dbo.PP_CustomerOrder so ON so.SoID = w.SoID
            LEFT JOIN dbo.PP_ApsRun ar ON w.SourceType = 'APS' AND ar.RunID = TRY_CONVERT(int, w.SourceRef)
            WHERE  w.WoID = @Wo;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        string? S(string c) => r[c] as string;
        DateTime? D(string c) => r[c] as DateTime?;
        return new WoTraceRow(
            S("WoNumber") ?? "", S("SourceType"), S("SourceRef"),
            S("SoNumber"), r["SoLineNo"] is int ln ? ln : null, S("CustomerID"), r["SoQty"] as decimal?, D("SoDue"),
            Convert.ToInt32(r["SlotCount"]), D("SlotFrom"), D("SlotTo"), Convert.ToDecimal(r["SlotQty"]),
            Convert.ToDecimal(r["GoodQty"]), Convert.ToInt32(r["DefectCount"]), Convert.ToInt32(r["LotCount"]),
            S("ApsStatus"), D("ApsAt"));
    }

    /// <summary>이 터미널이 진행 중인 단계의 WO. LineId·Status·CompletedQty 는 단계 값.</summary>
    public WorkOrderDto? GetActiveForTerminal(string lineId, string terminalId)
    {
        // Ranked by the most recent WO Confirm (PR_WoAcceptance.AcceptedAt), not
        // r.ActualStart — ActualStart is set once (first accept) and never bumped
        // on re-accept, so it can't tell which WO the operator switched to last.
        const string sql = """
            SELECT TOP 1 w.WoID, w.WoNumber, w.ItemNo, i.ItemName,
                   w.OrderQty, w.OpenQty, r.CompletedQty, r.LineID,
                   w.MoldID, w.RecipeID, w.DueDate, r.Status, r.TerminalLock,
                   ISNULL(w.Priority,5) AS Priority, w.RoutingType,
                   r.RoutingLineID, r.StepSeq, r.ProcessCode
            FROM   dbo.PP_WorkOrderRouting r
            JOIN   dbo.PP_WorkOrder w ON w.WoID   = r.WoID
            JOIN   dbo.MD_Item      i ON i.ItemNo = w.ItemNo
            OUTER APPLY (
                SELECT MAX(a.AcceptedAt) AS LastAcceptedAt
                FROM   dbo.PR_WoAcceptance a
                WHERE  a.WoID = w.WoID AND a.TerminalID = @TerminalID
            ) la
            WHERE  r.LineID = @LineID
              AND  r.Status = 'In Progress'
              AND  ISNULL(w.Status,'Draft') <> 'Cancelled'
              AND (r.TerminalLock = @TerminalID OR r.TerminalLock IS NULL)
            ORDER  BY la.LastAcceptedAt DESC, r.ActualStart DESC, r.StepSeq;
            """;

        return Query(sql, cmd =>
        {
            cmd.Parameters.Add("@LineID",     SqlDbType.VarChar, 20).Value = lineId;
            cmd.Parameters.Add("@TerminalID", SqlDbType.VarChar, 20).Value = terminalId;
        }).FirstOrDefault();
    }

    /// <summary>
    /// 품번 기준 "열린 WO 단계" 선택 규칙. ConfirmByLotCode(실적 귀속)와 INJ-MAIN 품번 선택(화면 표시)이
    /// 같은 문자열을 써야 한다 — 어긋나면 작업자가 보는 활성 WO 와 실제 실적이 올라가는 WO 가 달라진다.
    /// 파라미터 @Line, @Item. 별칭 r = PP_WorkOrderRouting, w = PP_WorkOrder.
    /// </summary>
    /// <summary>"열린 단계" 조건. 별칭 r = PP_WorkOrderRouting, w = PP_WorkOrder. ListForLine·FindOpenForItem·ConfirmByLotCode 공용.</summary>
    /// 헤더가 끝난 WO(완료·입고·마감·취소 — <see cref="WoStatusRules"/>)는 단계가 열려 있어도 받지 않는다(10-27 — 한 코어를
    /// 여러 완제품 WO 가 쓰면 감싸기가 먼저 끝낸 WO 의 사출 단계로 실적이 몰렸다). SP 사본도 같은 문자열이다.
    /// <summary>WO 금형 — PP_WorkOrder.MoldID 는 계획 경로가 채우지 않아(금형은 슬롯에만) 비어 있으면 그 라인 WO 슬롯의 금형(오늘에 가까운 날) →
    /// 라인 설비에 장착된 금형 순으로 채운다. 둘 다 그 단계 품번을 찍는 활성 금형일 때만(10-27). 별칭 w·r. SP 사본: migrate_pop_stored_procedures.sql 의 FindOpenForItem·ListForItemOnLine.</summary>
    internal const string WoMoldSql = """
                   COALESCE(w.MoldID,
                   (SELECT TOP 1 ls.MoldID FROM dbo.PP_LineSchedule ls
                    WHERE ls.WoID = w.WoID AND ls.LineID = r.LineID AND ls.MoldID IS NOT NULL
                      AND EXISTS (SELECT 1 FROM dbo.MD_MoldItem mi WHERE mi.MoldID = ls.MoldID AND mi.ItemNo = COALESCE(r.ItemNo, w.ItemNo) AND ISNULL(mi.ActiveFlag,1) = 1)
                    ORDER BY ABS(DATEDIFF(day, CAST(SYSDATETIME() AS date), ls.ScheduleDate)), ls.ScheduleDate),
                   (SELECT TOP 1 es.MountedMoldID FROM dbo.MNT_EquipmentStatus es
                    WHERE es.LineID = r.LineID AND es.MountedMoldID IS NOT NULL
                      AND EXISTS (SELECT 1 FROM dbo.MD_MoldItem mi WHERE mi.MoldID = es.MountedMoldID AND mi.ItemNo = COALESCE(r.ItemNo, w.ItemNo) AND ISNULL(mi.ActiveFlag,1) = 1)
                    ORDER BY ISNULL(es.ModifiedTS, es.CreatedTS) DESC, es.EquipStatusID DESC)) AS MoldID
        """;

    internal const string OpenStepWhere = $"""
        r.Status IN ('Released','In Progress')
              AND  ISNULL(w.Status,'Draft') NOT IN ({WoStatusRules.FinishedSqlList})
        """;

    /// <summary>열린 단계 우선순위: In Progress → Priority → DueDate → WoID. 끝에 세부 정렬을 덧붙일 수 있다.</summary>
    internal const string OpenStepOrder = """
        CASE WHEN r.Status = 'In Progress' THEN 0 ELSE 1 END,
                  ISNULL(w.Priority,5),
                  ISNULL(w.DueDate,'9999-12-31'),
                  w.WoID
        """;

    /// <summary>라인 + 단계 생산 품번(COALESCE(r.ItemNo, w.ItemNo)) 으로 열린 단계를 찾는다 — INJ 스캔은 코어, IMG 스캔은 완제품.</summary>
    internal const string OpenStepForItemFilter = $"""
        WHERE  r.LineID = @Line AND COALESCE(r.ItemNo, w.ItemNo) = @Item
          AND  {OpenStepWhere}
        ORDER  BY {OpenStepOrder}
        """;

    /// <summary>
    /// IMG Core 스캔용 — 이 라인에 열린 단계가 있고, 같은 WO 의 코어 공정(@CoreProc) 단계 품번이 @Core 인 WO.
    /// 색상 변형 완제품들이 한 코어를 공유하므로 @Fg(작업자가 고른 완제품 품번)가 있으면 그 품번의 WO 만 본다 — NULL 이면 순서 규칙.
    /// 매개변수 @Line·@Core·@CoreProc·@Fg.
    /// </summary>
    internal const string OpenStepByCoreFilter = $"""
        WHERE  r.LineID = @Line
          AND  (@Fg IS NULL OR w.ItemNo = @Fg)
          AND  EXISTS (SELECT 1 FROM dbo.PP_WorkOrderRouting c
                       WHERE  c.WoID = w.WoID AND c.ProcessCode = @CoreProc
                         AND  COALESCE(c.ItemNo, w.ItemNo) = @Core)
          AND  {OpenStepWhere}
        ORDER  BY {OpenStepOrder}
        """;

    /// <summary>이 라인에서 품번의 열린 WO 단계 하나. 없으면 null. INJ-MAIN 이 품번 선택 시 활성 WO 로 쓴다.</summary>
    public WorkOrderDto? FindOpenForItem(string lineId, string itemNo)
    {
        const string sql = "dbo.SP_POP_WO_FindOpenForItem";

        return Query(sql, cmd =>
        {
            cmd.Parameters.Add("@Line", SqlDbType.VarChar, 20).Value = lineId;
            cmd.Parameters.Add("@Item", SqlDbType.VarChar, 20).Value = itemNo;
        }).FirstOrDefault();
    }

    /// <summary>
    /// 이 라인 단계가 있는 품번의 WO 전부 — INJ/IMG-MAIN 품번 더블클릭 목록. 취소 WO 제외, 마감 단계는 최근 <paramref name="recentClosedDays"/>일만.
    /// 열린 단계는 FindOpenForItem 과 같은 순서라 첫 열린 행이 활성 WO 다. LineId·Status·CompletedQty 는 단계 값.
    /// </summary>
    public List<WorkOrderDto> ListForItemOnLine(string lineId, string itemNo, int recentClosedDays = 30)
    {
        const string sql = "dbo.SP_POP_WO_ListForItemOnLine";

        return Query(sql, cmd =>
        {
            cmd.Parameters.Add("@Line", SqlDbType.VarChar, 20).Value = lineId;
            cmd.Parameters.Add("@Item", SqlDbType.VarChar, 20).Value = itemNo;
            cmd.Parameters.Add("@Days", SqlDbType.Int).Value         = recentClosedDays;
        });
    }

    /// <summary>그날 이 라인에 배정된 WO 한 줄 — POP 좌측 패널의 「WO 선택」 드롭박스용. ItemNo 는 이 라인 단계의 품번(품번 목록 키와 같은 규칙).</summary>
    public sealed record ScheduledWo(int WoId, string WoNumber, string ItemNo, string? ItemName, decimal PlannedQty, string? Status);

    /// <summary>
    /// <paramref name="date"/>(전기일) 라인 일정(PP_LineSchedule, 입력 WO 행)에 올라 있는 WO — 취소 WO 제외.
    /// 품번은 SP_POP_*_GetDailyItemSummary 의 계획 수량과 같은 규칙(일정 품번 → 라인 단계 품번 → WO 품번)이라 선택하면 좌측 품번 행과 맞는다.
    /// 같은 WO 가 하루에 여러 줄이면 수량을 합친다. WO 번호 순.
    /// </summary>
    public List<ScheduledWo> ListScheduledForDate(string lineId, DateTime date)
    {
        const string sql = """
            SELECT w.WoID, w.WoNumber,
                   COALESCE(s.ItemNo, st.ItemNo, w.ItemNo) AS ItemNo,
                   MAX(i.ItemName)                          AS ItemName,
                   SUM(ISNULL(s.PlannedQty,0))              AS PlannedQty,
                   MAX(w.Status)                            AS Status
            FROM   dbo.PP_LineSchedule s
            JOIN   dbo.PP_WorkOrder    w ON w.WoID = s.WoID
            OUTER  APPLY (SELECT TOP 1 r.ItemNo FROM dbo.PP_WorkOrderRouting r
                          WHERE  r.WoID = s.WoID AND r.LineID = s.LineID ORDER BY r.StepSeq) st
            LEFT   JOIN dbo.MD_Item i ON i.ItemNo = COALESCE(s.ItemNo, st.ItemNo, w.ItemNo)
            WHERE  s.LineID = @Line AND s.ScheduleDate = @Date AND s.EntryType = 'WO'
              AND  ISNULL(w.Status,'Draft') <> 'Cancelled'
            GROUP  BY w.WoID, w.WoNumber, COALESCE(s.ItemNo, st.ItemNo, w.ItemNo)
            ORDER  BY w.WoNumber;
            """;
        var list = new List<ScheduledWo>();
        using var conn = _factory.OpenConnection();
        using var cmd = new SqlCommand(sql, conn);
        ColumnParams.AddFilter(cmd, "@Line", "PP_LineSchedule.LineID", lineId ?? "");
        ColumnParams.AddFilter(cmd, "@Date", "PP_LineSchedule.ScheduleDate", date.Date);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new((int)r["WoID"], (string)r["WoNumber"], (string)r["ItemNo"], r["ItemName"] as string,
                         Convert.ToDecimal(r["PlannedQty"]), r["Status"] as string));
        return list;
    }

    /// <summary>
    /// 공정 단계를 이 터미널에 접수. 단계·헤더 In Progress, 단계·헤더 TerminalLock (조회는 단계 값 기준). 체크리스트는 PR_WoAcceptance(WoID) 에 기록.
    /// Returns the new AcceptID. 단계가 없으면 SqlException(50001).
    /// </summary>
    public int AcceptWo(int routingLineId, string terminalId, string operatorId,
                        string employeeNo, string checkResultsJson)
    {
        const string sql = """
            DECLARE @WoID int = (SELECT WoID FROM dbo.PP_WorkOrderRouting WHERE RoutingLineID = @RL);
            IF @WoID IS NULL THROW 50001, 'Routing step not found.', 1;

            DECLARE @Out TABLE (AcceptID int);
            INSERT INTO dbo.PR_WoAcceptance
                (WoID, TerminalID, OperatorID, AcceptedAt, CheckResults, CheckPassed, CreatedBy, CreatedTS)
            OUTPUT INSERTED.AcceptID INTO @Out
            VALUES (@WoID, @TerminalID, @OperatorID, SYSDATETIME(), @Checks, 1, @CreatedBy, SYSDATETIME());

            UPDATE dbo.PP_WorkOrderRouting
            SET    Status       = 'In Progress',
                   ActualStart  = ISNULL(ActualStart, SYSDATETIME()),
                   TerminalLock = @TerminalID,
                   ModifiedBy   = @OperatorID, ModifiedTS = SYSDATETIME()
            WHERE  RoutingLineID = @RL;

            UPDATE dbo.PP_WorkOrder
            SET    Status       = 'In Progress',
                   TerminalLock = @TerminalID,
                   ActualStart  = ISNULL(ActualStart, SYSDATETIME()),
                   ModifiedBy   = @OperatorID, ModifiedTS = SYSDATETIME()
            WHERE  WoID = @WoID AND ISNULL(Status,'Draft') <> 'Cancelled';

            SELECT AcceptID FROM @Out;
            """;
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@RL",         SqlDbType.Int           ).Value = routingLineId;
            cmd.Parameters.Add("@TerminalID", SqlDbType.VarChar, 20   ).Value = terminalId;
            cmd.Parameters.Add("@OperatorID", SqlDbType.NVarChar,  20 ).Value = operatorId;
            cmd.Parameters.Add("@Checks",     SqlDbType.NVarChar,   -1).Value = checkResultsJson;
            cmd.Parameters.Add("@CreatedBy",  SqlDbType.VarChar,    20).Value = employeeNo;
            var acceptId = (int)cmd.ExecuteScalar()!;
            tx.Commit();
            return acceptId;
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>
    /// 실적 반영 단일 진입점. 호출측 트랜잭션에 참여한다.
    /// 단계 CompletedQty += qty. 헤더 OrderQty 도달 시 단계 Closed·ActualEnd.
    /// 이 단계가 "라인이 있는 마지막 단계"(LineID NOT NULL 중 최대 StepSeq)면 헤더 CompletedQty 를 동기화하고,
    /// 도달 시 헤더 Closed·ActualEnd. 반환: 단계의 새 CompletedQty. 단계가 없으면 SqlException(50001).
    /// 첫 실적에서 단계·헤더를 Released → In Progress 로 올리고 ActualStart 를 찍는다(INJ 는 AcceptWo 를 부르지 않는다).
    /// qty 가 음수(불량 역분개)면 OrderQty 밑으로 내려간 Closed 단계를 In Progress 로 되돌리고 ActualEnd 를 지운다; 헤더는 마지막 라인 단계일 때만 같이 되돌린다.
    /// </summary>
    internal static decimal BumpStepCompleted(SqlConnection conn, SqlTransaction tx, int routingLineId, decimal qty, string actor)
    {
        const string sql = "dbo.SP_POP_WO_BumpStepCompleted";
        using var cmd = new SqlCommand(sql, conn, tx) { CommandType = System.Data.CommandType.StoredProcedure };
        cmd.Parameters.Add("@RL",    SqlDbType.Int).Value           = routingLineId;
        cmd.Parameters.Add("@Qty",   SqlDbType.Decimal).Precision   = 14;
        cmd.Parameters["@Qty"].Scale = 3;
        cmd.Parameters["@Qty"].Value = qty;
        cmd.Parameters.Add("@Actor", SqlDbType.VarChar,   20).Value = actor;
        return (decimal)cmd.ExecuteScalar()!;
    }

    /// <summary>(WoID, LineID) 로 단계 행을 찾는다. 같은 라인에 단계가 둘이면 StepSeq 가 작은 쪽. 없으면 null.</summary>
    internal static int? FindStepId(SqlConnection conn, SqlTransaction tx, int woId, string lineId)
    {
        using var cmd = new SqlCommand("dbo.SP_POP_WO_FindStepId", conn, tx) { CommandType = System.Data.CommandType.StoredProcedure };
        cmd.Parameters.Add("@WoID",   SqlDbType.Int).Value         = woId;
        cmd.Parameters.Add("@LineID", SqlDbType.VarChar, 20).Value = lineId;
        return cmd.ExecuteScalar() is int id ? id : null;
    }

    public enum DueDateResult { Updated, NotFound, Finished }

    /// <summary>
    /// PP-CAL 납기 변경. 생산 마감일도 PP-003 과 같은 규칙(납기 − PP_PROD_BUFFER_WORKDAYS 근무일, SYS_FactoryCalendar)으로
    /// 다시 계산하고 수정자·시각을 남긴다. 끝난 WO(<see cref="WoStatusRules.Finished"/> — 완료·입고·마감·취소)는 바꾸지 않는다(10-14).
    /// 상태는 같은 트랜잭션에서 행을 잡고 확인하므로 화면을 연 사이 끝난 WO 도 거부된다.
    /// </summary>
    public DueDateResult UpdateDueDate(int woId, DateTime newDate, string actor)
    {
        int bufferDays = new SysRepository(_factory).GetConfigInt(PpRepository.BufferWorkdaysKey, PpRepository.BufferWorkdaysDefault);
        using var conn = _factory.OpenConnection();
        // 버퍼 근무일을 거슬러 갈 만큼 넉넉히(연휴 포함) 달력을 읽는다 — 달력 행이 없는 날은 토·일만 휴일
        var cal = new Scheduling.WorkdayCalendar(PpRepository.ReadCalendar(conn, null, newDate.Date.AddDays(-(bufferDays * 3 + 21)), newDate.Date));
        var deadline = cal.SubtractWorkdays(newDate.Date, bufferDays);

        using var tx = conn.BeginTransaction();
        string? status;
        using (var sel = new SqlCommand("SELECT ISNULL(Status, 'Draft') FROM dbo.PP_WorkOrder WITH (UPDLOCK, ROWLOCK) WHERE WoID = @WoID;", conn, tx))
        {
            sel.Parameters.Add("@WoID", SqlDbType.Int).Value = woId;
            status = sel.ExecuteScalar() as string;
        }
        if (status is null) { tx.Rollback(); return DueDateResult.NotFound; }
        if (WoStatusRules.IsFinished(status)) { tx.Rollback(); return DueDateResult.Finished; }

        const string sql = """
            UPDATE dbo.PP_WorkOrder
               SET DueDate      = @DueDate,
                   ProdDeadline = @Deadline,
                   ModifiedBy   = @By,
                   ModifiedTS   = SYSDATETIME()
             WHERE WoID = @WoID;
            """;
        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.Add("@WoID",     SqlDbType.Int).Value         = woId;
        cmd.Parameters.Add("@DueDate",  SqlDbType.Date).Value        = newDate.Date;
        cmd.Parameters.Add("@Deadline", SqlDbType.Date).Value        = deadline;
        cmd.Parameters.Add("@By",       SqlDbType.VarChar, 20).Value = actor;
        cmd.ExecuteNonQuery();
        tx.Commit();
        return DueDateResult.Updated;
    }

    // ── PP-004 lifecycle actions ─────────────────────────────────────

    /// <summary>
    /// WO 를 Released 로 전환하고 공정 단계 행(PP_WorkOrderRouting)을 생성. Draft/Planned 만.
    /// steps 는 다이얼로그가 확정한 단계별 라인. 템플릿과 다시 대조해 검증하고, 실패하면 아무것도 바꾸지 않는다.
    /// 헤더 LineID 는 쓰지 않는다. 반환: 1(발행) / 0(대상 아님).
    /// </summary>
    public int ReleaseWo(int woId, IReadOnlyList<StepLineChoice> steps, string actor)
    {
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            if (ReleaseCore(conn, tx, woId, steps, actor) == 0) { tx.Rollback(); return 0; }
            tx.Commit();
            return 1;
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>
    /// ReleaseWo 본체 — 호출자의 트랜잭션 안에서 실행하며 커밋/롤백은 호출자가 한다 (PP-003 일괄 생성이 공유).
    /// 반환 0 = 대상 아님(변경 없음). 검증 실패는 예외.
    /// </summary>
    internal static int ReleaseCore(SqlConnection conn, SqlTransaction tx, int woId, IReadOnlyList<StepLineChoice> steps, string actor)
    {
        WarehouseRepository.LockLinePicking(conn, tx);
        string? status; string? routingType; string? woItem;
        // 헤더→단계 순서로 잠그는 유일한 경로. Draft/Planned 만 대상이라 단계 행·터미널이 없어 단계→헤더 경로와 교차하지 않는다.
        using (var cmd = new SqlCommand(
            "SELECT Status, RoutingType, ItemNo FROM dbo.PP_WorkOrder WITH (UPDLOCK, ROWLOCK) WHERE WoID = @WoID;", conn, tx))
        {
            cmd.Parameters.Add("@WoID", SqlDbType.Int).Value = woId;
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return 0;
            status      = rdr["Status"]      as string;
            routingType = rdr["RoutingType"] as string;
            woItem      = rdr["ItemNo"]      as string;
        }
        if (status is not ("Draft" or "Planned")) return 0;
        if (routingType is null)
            throw new InvalidOperationException("WO has no RoutingType; routing template cannot be resolved.");

        var template = ReadPreview(conn, tx, woId);
        // PP-003 은 미리 거부하지만 PP-004 수동 발행도 같은 문을 지나야 한다 — 코어 없는 WO 는 INJ 스테이션 BOP·금형이 없어 영원히 Released 로 남는다
        if (template.Any(t => t.NoCore))
            throw new InvalidOperationException("WO item has no identifiable core (no injection item with InjFlag in the BOM, or several without a single CORE-named one); cannot release.");
        ValidateStepChoices(template, steps);

        using (var cmd = new SqlCommand("""
            UPDATE dbo.PP_WorkOrder
               SET Status     = 'Released',
                   ReleasedAt = SYSDATETIME(),
                   ReleasedBy = @Actor,
                   ModifiedTS = SYSDATETIME(),
                   ModifiedBy = @Actor
             WHERE WoID = @WoID AND Status IN ('Draft','Planned');
            DELETE FROM dbo.PP_WorkOrderRouting WHERE WoID = @WoID;
            """, conn, tx))
        {
            cmd.Parameters.Add("@WoID",  SqlDbType.Int).Value           = woId;
            cmd.Parameters.Add("@Actor", SqlDbType.VarChar,   20).Value = actor;
            cmd.ExecuteNonQuery();
        }

        // 단계 품번이 WO 품번과 같으면 NULL — 마이그레이션 이전 WO 와 같은 의미(NULL = WO 품번)를 유지한다.
        const string insSql = """
            INSERT INTO dbo.PP_WorkOrderRouting
                   (WoID, StepSeq, ProcessCode, LineID, ItemNo, StdCycleSec, StdYieldPct, Status, CompletedQty, CreatedBy, CreatedTS)
            SELECT @WoID, @Seq, @Proc, @LineID, @StepItem,
                   (SELECT TOP 1 CAST(b.StdCycleTime AS int)
                    FROM   dbo.MD_Bop b
                    JOIN   dbo.MD_Station    st ON st.StationCode = b.StationCode
                    JOIN   dbo.MD_Line       sl ON sl.LineID      = st.LineID
                    JOIN   dbo.MD_WorkCenter sw ON sw.WCID        = sl.WCID
                    WHERE  b.ItemNo = COALESCE(@StepItem, w.ItemNo) AND b.RoutingType = w.RoutingType
                      AND  sw.ProcessCode = @Proc
                    ORDER  BY b.StepSeq),
                   NULL, 'Released', 0, @Actor, SYSDATETIME()
            FROM   dbo.PP_WorkOrder w
            WHERE  w.WoID = @WoID;
            """;
        var choice = steps.ToDictionary(s => s.StepSeq, s => s.LineId);
        foreach (var t in template)
        {
            using var ins = new SqlCommand(insSql, conn, tx);
            ins.Parameters.Add("@WoID",     SqlDbType.Int).Value           = woId;
            ins.Parameters.Add("@Seq",      SqlDbType.TinyInt).Value       = t.StepSeq;
            ins.Parameters.Add("@Proc",     SqlDbType.VarChar, 10).Value   = t.ProcessCode;
            ins.Parameters.Add("@LineID",   SqlDbType.VarChar, 20).Value   =
                t.LineRequired ? (object)choice[t.StepSeq]! : DBNull.Value;
            ins.Parameters.Add("@StepItem", SqlDbType.VarChar, 20).Value   =
                string.Equals(t.ItemNo, woItem, StringComparison.OrdinalIgnoreCase) ? DBNull.Value : t.ItemNo;
            ins.Parameters.Add("@Actor",    SqlDbType.VarChar,   20).Value = actor;
            ins.ExecuteNonQuery();
        }
        WarehouseRepository.GenerateWorkOrderPicking(conn, tx);
        // SAP 송신 대기열에 생산오더(IF-T01 C) 한 건 — 실패해도 발행은 계속(세이브포인트). 실제 송신은 SAPOUT Worker.
        AMES.Data.Services.SapIf.SapOutHooks.WoReleased(conn, tx, woId);
        return 1;
    }
    /// <summary>템플릿 단계 집합과 steps 가 1:1 이고, 라인 필수 단계는 그 공정의 활성 라인이 지정됐는지.</summary>
    private static void ValidateStepChoices(IReadOnlyList<RoutingStepPreview> template, IReadOnlyList<StepLineChoice> steps)
    {
        var bySeq = new Dictionary<int, string?>();
        foreach (var s in steps)
            if (!bySeq.TryAdd(s.StepSeq, s.LineId))
                throw new InvalidOperationException($"Step {s.StepSeq}: duplicated.");
        if (template.Count == 0 || bySeq.Count != template.Count || template.Any(t => !bySeq.ContainsKey(t.StepSeq)))
            throw new InvalidOperationException("Routing steps do not match the template.");

        foreach (var t in template)
        {
            if (!t.LineRequired) continue;
            var lineId = bySeq[t.StepSeq];
            if (string.IsNullOrWhiteSpace(lineId))
                throw new InvalidOperationException($"Step {t.StepSeq} {t.ProcessCode}: line required.");
            if (t.LacksPrefix(lineId))
                throw new LotPrefixMissingException(t.StepSeq, t.ProcessCode, lineId);
            if (!t.Candidates.Any(c => c.LineId == lineId))
                throw new InvalidOperationException($"Step {t.StepSeq} {t.ProcessCode}: '{lineId}' is not an active {t.ProcessCode} line.");
        }
    }

    /// <summary>WO 의 공정 단계 행 (PP-04 상세 펼침용). StepSeq 순.</summary>
    public List<StepRow> ListSteps(int woId)
    {
        const string sql = """
            SELECT r.RoutingLineID, r.StepSeq, r.ProcessCode, r.LineID, r.Status, r.CompletedQty,
                   COALESCE(r.ItemNo, w.ItemNo) AS ItemNo
            FROM   dbo.PP_WorkOrderRouting r
            JOIN   dbo.PP_WorkOrder        w ON w.WoID = r.WoID
            WHERE  r.WoID = @WoID
            ORDER  BY r.StepSeq;
            """;
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        cmd.Parameters.Add("@WoID", SqlDbType.Int).Value = woId;
        using var rdr = cmd.ExecuteReader();
        var list = new List<StepRow>();
        while (rdr.Read())
            list.Add(new StepRow(
                (int)rdr["RoutingLineID"],
                Convert.ToInt32(rdr["StepSeq"]),
                (string)rdr["ProcessCode"],
                rdr["LineID"] as string,
                rdr["Status"] as string ?? "Released",
                rdr["CompletedQty"] as decimal? ?? 0m,
                rdr["ItemNo"] as string ?? string.Empty));
        return list;
    }

    /// <summary>
    /// WO 를 Cancelled 로 전환 (Draft/Planned/Released 이고 어느 단계도 실적이 없을 때만). 변경 행수 반환.
    /// 헤더·단계 행을 UPDLOCK 으로 잡고 확인한다 — POP 확정(BumpStepCompleted 가 같은 행을 잡는다)과 겹치면
    /// 한쪽이 기다렸다가 다시 판정하므로, 실적이 붙은 WO 가 취소되지 않는다.
    /// 오늘(DB 날짜)부터의 PP_LineSchedule 슬롯도 같이 지운다 — 남겨두면 그 (라인, 일자) 자리를
    /// 계속 차지해 새 WO 배치가 밀리고, POP 당일 판의 PLAN 에도 계속 더해진다. 지난 날짜 슬롯은 일정 준수 보고서용으로 남긴다.
    /// APS 가 만든 WO 면 그 계획 행의 WoID 를 비우고 Released 실행을 Saved 로 되돌린다(같은 실행에서 다시 「WO 생성」).
    /// </summary>
    public int CancelWo(int woId, string actor)
    {
        const string sql = """
            DECLARE @st varchar(20) = (SELECT Status FROM dbo.PP_WorkOrder WITH (UPDLOCK, ROWLOCK) WHERE WoID = @WoID);
            DECLARE @started int = (SELECT COUNT(*) FROM dbo.PP_WorkOrderRouting WITH (UPDLOCK, ROWLOCK)
                                    WHERE WoID = @WoID AND (ISNULL(CompletedQty,0) <> 0 OR Status IN ('In Progress','Closed')));
            DECLARE @n int = 0;
            IF @st IN ('Draft','Planned','Released') AND @started = 0
            BEGIN
                UPDATE dbo.PP_WorkOrder
                   SET Status     = 'Cancelled',
                       ModifiedTS = SYSDATETIME(),
                       ModifiedBy = @Actor
                 WHERE WoID = @WoID;
                SET @n = @@ROWCOUNT;
                DELETE FROM dbo.PP_LineSchedule WHERE WoID = @WoID AND ScheduleDate >= CAST(SYSDATETIME() AS date);
                DELETE FROM dbo.PP_LineSchedule WHERE EntryType = 'MC' AND RefType = 'WO' AND RefID = @WoID
                                                  AND ScheduleDate >= CAST(SYSDATETIME() AS date);
                -- APS 가 만든 WO 면 계획 행 연결을 풀어 같은 실행에서 다시 만들 수 있게 한다. 같은 계획 행의
                -- 다른 조각(WO)이 남긴 슬롯은 WO 생성이 기존 슬롯으로 빼므로 이중 발행은 없다.
                DECLARE @runs TABLE (RunID int);
                UPDATE pl SET WoID = NULL
                OUTPUT inserted.RunID INTO @runs (RunID)
                FROM dbo.PP_ApsPlanLine pl
                WHERE pl.WoID = @WoID
                   OR (pl.WoID IS NOT NULL AND EXISTS (SELECT 1 FROM dbo.PP_ApsRunWo x WHERE x.PlanLineID = pl.PlanLineID AND x.WoID = @WoID));
                UPDATE r SET Status = 'Saved', ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
                FROM dbo.PP_ApsRun r
                WHERE r.Status = 'Released' AND r.RunID IN (SELECT DISTINCT RunID FROM @runs);
            END

            SELECT @n;
            """;
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@WoID",  SqlDbType.Int).Value          = woId;
            cmd.Parameters.Add("@Actor", SqlDbType.VarChar,   20).Value = actor;
            WarehouseRepository.LockLinePicking(conn, tx);
            var n = Convert.ToInt32(cmd.ExecuteScalar());
            WarehouseRepository.CloseFinishedWorkOrderPicking(conn, tx);
            tx.Commit();
            return n;
        }
        catch { tx.Rollback(); throw; }
    }

    public enum ForceCloseResult { Closed, NotFound, NotAllowed }

    /// <summary>
    /// 진행 중(Released·In Progress) WO 강제 마감 — 남은 수량을 더 만들지 않기로 할 때(10-27).
    /// 헤더·끝나지 않은 단계를 Closed 로 바꾸고(ActualEnd = 지금, 완료 수량은 그대로), 내일(DB 날짜)부터의 슬롯을 지운다.
    /// 오늘 슬롯은 이미 일부 만들었을 수 있어 남긴다. 헤더·단계 행을 잡고 하므로 POP 확정과 겹쳐도 한쪽씩 처리된다.
    /// 마감된 WO 는 POP 열린 WO 조건(헤더 Closed 제외)에 걸려 더 실적을 받지 않는다. 불량 역분개는 종전대로 단계를 다시 연다.
    /// </summary>
    public ForceCloseResult ForceCloseWo(int woId, string actor)
    {
        const string sql = """
            DECLARE @st varchar(20) = (SELECT Status FROM dbo.PP_WorkOrder WITH (UPDLOCK, ROWLOCK) WHERE WoID = @WoID);
            IF @st IS NULL BEGIN SELECT 0; RETURN; END
            IF @st NOT IN ('Released','In Progress') BEGIN SELECT 1; RETURN; END

            UPDATE dbo.PP_WorkOrderRouting WITH (UPDLOCK, ROWLOCK)
               SET Status = 'Closed', ActualEnd = ISNULL(ActualEnd, SYSDATETIME()),
                   ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
             WHERE WoID = @WoID AND ISNULL(Status,'') <> 'Closed';

            UPDATE dbo.PP_WorkOrder
               SET Status = 'Closed', ActualEnd = ISNULL(ActualEnd, SYSDATETIME()),
                   ModifiedBy = @Actor, ModifiedTS = SYSDATETIME()
             WHERE WoID = @WoID;

            DELETE FROM dbo.PP_LineSchedule WHERE WoID = @WoID AND ScheduleDate > CAST(SYSDATETIME() AS date);
            DELETE FROM dbo.PP_LineSchedule WHERE EntryType = 'MC' AND RefType = 'WO' AND RefID = @WoID
                                              AND ScheduleDate > CAST(SYSDATETIME() AS date);
            SELECT 2;
            """;
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            using var cmd = new SqlCommand(sql, conn, tx);
            cmd.Parameters.Add("@WoID",  SqlDbType.Int).Value          = woId;
            cmd.Parameters.Add("@Actor", SqlDbType.VarChar,   20).Value = actor;
            WarehouseRepository.LockLinePicking(conn, tx);
            var r = Convert.ToInt32(cmd.ExecuteScalar());
            WarehouseRepository.CloseFinishedWorkOrderPicking(conn, tx);
            tx.Commit();
            return r switch { 2 => ForceCloseResult.Closed, 1 => ForceCloseResult.NotAllowed, _ => ForceCloseResult.NotFound };
        }
        catch { tx.Rollback(); throw; }
    }

    /// <summary>
    /// ìˆ˜ë™ Draft WO ìƒì„± (SO ë¯¸ì—°ê³„). WoNumber = WO-yyyyMMdd-NNN.
    /// í’ˆëª©ë§ˆìŠ¤í„°ì— ì¡´ìž¬í•˜ëŠ” í’ˆë²ˆë§Œ ìƒì„±. ìƒì„±ëœ WoNumber ë°˜í™˜(ì‹¤íŒ¨ ì‹œ ë¹ˆ ë¬¸ìžì—´).
    /// </summary>
    public string CreateManualWo(string itemNo, decimal qty, DateTime? due, string actor)
    {
        var prefix = $"WO-{DbClock.Today:yyyyMMdd}-";
        const string insSql = """
            INSERT INTO dbo.PP_WorkOrder
                   (WoNumber, ItemNo, OrderQty, OpenQty, DueDate, RoutingType, Status, SourceType, CreatedBy, CreatedTS)
            SELECT @Wo, i.ItemNo, @Qty, @Qty, @Due, i.RoutingType, 'Draft', 'MANUAL', @Actor, SYSDATETIME()
            FROM   dbo.MD_Item i
            WHERE  i.ItemNo = @ItemNo
              AND  i.RoutingType IS NOT NULL;
            """;
        using var conn = _factory.OpenConnection();
        using var tx   = conn.BeginTransaction();
        try
        {
            var seq = PpRepository.NextWoSeq(conn, tx, prefix);

            var wo = $"{prefix}{(seq + 1):D3}";
            using var ins = new SqlCommand(insSql, conn, tx);
            ins.Parameters.Add("@Wo",     SqlDbType.VarChar, 20).Value = wo;
            ins.Parameters.Add("@ItemNo", SqlDbType.VarChar, 20).Value = itemNo;
            ins.Parameters.Add("@Qty",    SqlDbType.Decimal).Precision = 14;
            ins.Parameters["@Qty"].Scale = 3;
            ins.Parameters["@Qty"].Value  = qty;
            ins.Parameters.Add("@Due",    SqlDbType.Date).Value        = (object?)due?.Date ?? DBNull.Value;
            ins.Parameters.Add("@Actor",  SqlDbType.VarChar,   20).Value = actor;

            var affected = ins.ExecuteNonQuery();
            tx.Commit();
            return affected == 1 ? wo : string.Empty;
        }
        catch
        {
            tx.Rollback();
            throw;
        }
    }

    // â”€â”€ helpers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private static bool HasColumn(SqlDataReader rdr, string name)
    {
        for (int i = 0; i < rdr.FieldCount; i++)
            if (rdr.GetName(i) == name) return true;
        return false;
    }

    private List<WorkOrderDto> Query(string sql, Action<SqlCommand> bind)
    {
        using var conn = _factory.OpenConnection();
        using var cmd  = new SqlCommand(sql, conn);
        if (sql.StartsWith("dbo.SP_POP_", StringComparison.Ordinal)) cmd.CommandType = CommandType.StoredProcedure;
        bind(cmd);
        using var rdr  = cmd.ExecuteReader();
        var list = new List<WorkOrderDto>();
        while (rdr.Read())
        {
            list.Add(new WorkOrderDto
            {
                WoId          = (int)rdr["WoID"],
                WoNumber      = rdr["WoNumber"] as string ?? string.Empty,
                ItemNo        = (string)rdr["ItemNo"],
                ItemName      = (string)rdr["ItemName"],
                OrderQty      = rdr["OrderQty"]     as decimal? ?? 0,
                OpenQty       = rdr["OpenQty"]      as decimal? ?? 0,
                CompletedQty  = rdr["CompletedQty"] as decimal? ?? 0,
                LineId        = rdr["LineID"]       as string ?? string.Empty,
                MoldId        = rdr["MoldID"]       as string,
                RecipeId      = rdr["RecipeID"]     as string,
                DueDate       = rdr["DueDate"]      as DateTime?,
                ProdDeadline  = HasColumn(rdr, "ProdDeadline") ? rdr["ProdDeadline"] as DateTime? : null,
                Status        = rdr["Status"]       as string ?? "Unknown",
                TerminalLock  = rdr["TerminalLock"] as string,
                Priority      = Convert.ToInt32(rdr["Priority"]),
                RoutingType   = HasColumn(rdr, "RoutingType")   ? rdr["RoutingType"]   as string  : null,
                Phase0Complete = HasColumn(rdr, "Phase0Complete") && rdr["Phase0Complete"] is true,
                SapRef        = HasColumn(rdr, "SapRef")        ? rdr["SapRef"]        as string  : null,
                SoNumber      = HasColumn(rdr, "SoNumber")      ? rdr["SoNumber"]      as string  : null,
                SourceType    = HasColumn(rdr, "SourceType")    ? rdr["SourceType"]    as string  : null,
                SourceRef     = HasColumn(rdr, "SourceRef")     ? rdr["SourceRef"]     as string  : null,
                RoutingLineId = HasColumn(rdr, "RoutingLineID") ? rdr["RoutingLineID"] as int?    : null,
                StepSeq       = HasColumn(rdr, "StepSeq") && rdr["StepSeq"] is not DBNull ? (int?)Convert.ToInt32(rdr["StepSeq"]) : null,
                ProcessCode   = HasColumn(rdr, "ProcessCode")   ? rdr["ProcessCode"]   as string  : null,
                RouteLines    = HasColumn(rdr, "RouteLines")    ? rdr["RouteLines"]    as string  : null,
                StepItemNo    = HasColumn(rdr, "StepItemNo")    ? rdr["StepItemNo"]    as string  : null,
            });
        }
        return list;
    }
}
