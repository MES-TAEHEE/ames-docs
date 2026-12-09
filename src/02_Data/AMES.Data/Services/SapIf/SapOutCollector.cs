using System.Data;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Services.SapIf;

public sealed record SapCollectResult(int Issues, int Receipts, int Rejects, int Closes, int Cancels, string? Error, int Deliveries = 0, int PoReceipts = 0, int Adjustments = 0, int Moves = 0)
{
    public int Total => Issues + Receipts + Rejects + Closes + Cancels + Deliveries + PoReceipts + Adjustments + Moves;
}

/// <summary>
/// 현장에서 이미 확정된 기록(BOM 자동 차감·생산실적·불량·WO 상태)을 읽어 SAP 송신 아웃박스에 적재한다(11-23).
/// 확정 트랜잭션에 끼어들지 않고 SAPOUT Worker 가 주기적으로 한 번 훑는다 — 생산 경로를 건드리지 않고(생산이 먼저),
/// 실적이 한 개씩 올라오는 현장(GoodQty 1)을 B1 입고 문서 한 건씩 만들지 않도록 WO × 생산일 × 교대로 묶는다.
/// 대상은 IF-T01 생성(C)이 아웃박스에 있는 WO 뿐이다 — 연결 이전에 발행된 WO 는 B1 에 오더가 없어 보내지 않는다.
/// 같은 키는 한 번만 들어가므로(아웃박스 UNIQUE) 다시 훑어도 중복되지 않는다. 마지막으로 보낸 지점은 아웃박스 키 끝의 번호(마지막 ID)로 안다.
/// 키 형식(≤30자): 투입 I{WoID}-{마지막 거래ID} · 실적 R{WoID}-{yyMMdd}{교대}-{마지막 ResultID} · 불량 D{WoID}-{마지막 DefectID}.
/// PO 입고(IF-T05, 12-03)는 SAP 에서 받은 PO(B1DocEntry)의 PDA 입고를 납품(G{DeliveryID}) 또는 직접 LOT 입고(L{PoID}) 묶음으로 — SAP_IF_GRPO_FROM 을 넣어야 켜진다.
/// 재고 조정(IF-T09, 12-04)은 사람이 한 수량 조정과 보관 재고 불량 처리를 거래 한 건씩(키 = A{거래ID}) — SAP_IF_ADJ_FROM 을 넣어야 켜진다.
/// 재고 이동(IF-T06, 12-09)은 로케이션 이동·적치(WH_InventoryTransaction MOVE)를 거래 한 건씩(키 = M{거래ID}) — SAP_IF_MOVE_FROM 을 넣어야 켜진다.
/// 출하(IF-T07, 11-25)는 WO 와 무관하게 출하 확정된 DCR 한 건을 B1 납품 한 건으로(키 = DCR 번호) — SAP_IF_DELIVERY_FROM 을 넣어야 켜진다.
/// </summary>
public sealed class SapOutCollector(AmesConnectionFactory f, SapIfLogRepository log)
{
    public const string IssueWhsKey = "SAP_IF_WO_ISSUE_WHSCODE";
    public const string RejectWhsKey = "SAP_IF_WO_REJECT_WHSCODE";
    /// <summary>방금 확정된 행은 아직 커밋 중일 수 있어 이만큼 지난 것만 묶는다(분).</summary>
    public const int SettleMinutes = 2;

    private sealed record Wo(int WoId, string Number, string ItemNo, decimal Qty, string? Status, DateTime? Due);

    public SapCollectResult Collect(CancellationToken ct = default)
    {
        int iss = 0, rec = 0, rej = 0, cls = 0, can = 0, dlv = 0, grpo = 0, adj = 0, mov = 0;
        var errors = new List<string>();
        var runId = Guid.NewGuid();
        try
        {
            using var conn = f.OpenConnection();
            var whs = ReadConfig(conn, SapOutHooks.WhsConfigKey) ?? SapOutHooks.DefaultWhsCode;
            var issueWhs = ReadConfig(conn, IssueWhsKey) ?? whs;
            var rejectWhs = ReadConfig(conn, RejectWhsKey);

            foreach (var wo in ReadEligible(conn))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    iss += CollectIssues(conn, runId, wo, issueWhs);
                    rec += CollectReceipts(conn, runId, wo, whs);
                    if (rejectWhs is not null) rej += CollectRejects(conn, runId, wo, whs, rejectWhs);
                    var (c, x) = CollectEnd(conn, runId, wo, whs);
                    cls += c; can += x;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors.Add($"{wo.Number}: {SapIfRules.ErrorMessage(ex)}");
                    log.Write(runId, "IF-T01", "OUT", wo.Number, null, null, "FAIL", "아웃박스 적재 실패: " + SapIfRules.ErrorMessage(ex));
                }
            }

            dlv = CollectDeliveries(conn, runId, whs, errors, ct);
            grpo = CollectPoReceipts(conn, runId, whs, errors, ct);
            adj = CollectAdjustments(conn, runId, whs, errors, ct);
            mov = CollectMoves(conn, runId, errors, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errors.Add(SapIfRules.ErrorMessage(ex));
        }
        return new SapCollectResult(iss, rec, rej, cls, can, errors.Count == 0 ? null : SapIfRules.Truncate(string.Join(" | ", errors), 1000), dlv, grpo, adj, mov);
    }

    // ── IF-T07 출하: 출하 확정(트럭 출발)된 DCR 한 건 = B1 납품(ODLN) 한 건 ─────────────────────────────
    /// <summary>T07 수집 시작일(yyyy-MM-dd). 없으면 출하는 수집하지 않는다 — 연결 이전의 과거 출하가 B1 로 한꺼번에 나가지 않게 명시적으로 켠다.</summary>
    public const string DeliveryFromKey = "SAP_IF_DELIVERY_FROM";
    /// <summary>출하 창고 코드(IF-T07 WhsCode). 없으면 IF-T01 창고(SAP_IF_WO_WHSCODE, 기본 W1MN) — 생산 실적이 들어간 창고.</summary>
    public const string DeliveryWhsKey = "SAP_IF_DELIVERY_WHSCODE";
    /// <summary>AMES 고객 → B1 거래처 코드. 키 = 이 접두어 + AMES CustomerID. 없으면 SAP 에서 받은 고객(SAPFlag=1)은 CustomerID 그대로.</summary>
    public const string CardCodeKeyPrefix = "SAP_IF_CARDCODE_";

    private sealed record Dlv(int Id, string No, string CustomerId, DateTime ShippedAt, string? Trailer, string? CardCode);

    private int CollectDeliveries(SqlConnection conn, Guid runId, string woWhs, List<string> errors, CancellationToken ct)
    {
        var fromText = ReadConfig(conn, DeliveryFromKey);
        if (fromText is null) return 0;
        if (!DateTime.TryParseExact(fromText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var from))
        {
            errors.Add($"{DeliveryFromKey} 형식 오류(yyyy-MM-dd): {fromText}");
            return 0;
        }
        var whs = ReadConfig(conn, DeliveryWhsKey) ?? woWhs;

        var list = new List<Dlv>();
        using (var cmd = new SqlCommand($"""
            SELECT TOP (200) d.DeliveryID, d.DeliveryNo, d.CustomerID, d.ShippedAt, d.TrailerNo,
                   COALESCE((SELECT TOP 1 NULLIF(LTRIM(RTRIM(c.ConfigValue)), '') FROM dbo.SYS_Config c
                             WHERE c.ConfigKey = @Pre + d.CustomerID AND ISNULL(c.IsActive, 1) = 1 ORDER BY c.ConfigID),
                            (SELECT TOP 1 m.CustomerID FROM dbo.MD_Customer m WHERE m.CustomerID = d.CustomerID AND m.SAPFlag = 1)) AS CardCode
            FROM   dbo.FG_Delivery d
            WHERE  d.Status = 'Shipped' AND d.ShippedAt >= @From
              AND  d.ShippedAt < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
              AND  NOT EXISTS (SELECT 1 FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T07' AND o.MesKey = d.DeliveryNo)
            ORDER  BY d.ShippedAt, d.DeliveryID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@Pre", SqlDbType.VarChar, 60).Value = CardCodeKeyPrefix;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new Dlv((int)r["DeliveryID"], (string)r["DeliveryNo"], (string)r["CustomerID"], (DateTime)r["ShippedAt"],
                                 r["TrailerNo"] as string, r["CardCode"] as string));
        }

        int n = 0;
        foreach (var d in list)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (d.CardCode is null)
                {
                    // B1 거래처를 모르면 보내지 않는다(B1 이 거부) — 설정을 넣으면 다음 주기에 나간다. 같은 안내는 한 번만 남긴다.
                    if (!LogExists(conn, "IF-T07", d.No, "SKIP"))
                        log.Write(runId, "IF-T07", "OUT", d.No, null, "C", "SKIP",
                            $"출하 보류 — 고객 {d.CustomerId} 의 B1 거래처 코드가 없다(SYS_Config {CardCodeKeyPrefix}{d.CustomerId} 또는 SAP 고객)");
                    continue;
                }
                n += EnqueueDelivery(conn, runId, d, whs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{d.No}: {SapIfRules.ErrorMessage(ex)}");
                log.Write(runId, "IF-T07", "OUT", d.No, null, "C", "FAIL", "아웃박스 적재 실패: " + SapIfRules.ErrorMessage(ex));
            }
        }
        return n;
    }

    private int EnqueueDelivery(SqlConnection conn, Guid runId, Dlv d, string whs)
    {
        // 실제로 실린(출하 처리된) 단위만 — 품번별 수량 합계와 팔레트(출하 단위) 수
        var lines = new List<IDictionary<string, object?>>();
        using (var cmd = new SqlCommand("""
            SELECT l.PartNo, SUM(l.Qty) AS Qty, COUNT(DISTINCT l.RootLotNo) AS Units
            FROM   dbo.FG_DeliveryLoad l
            WHERE  l.DeliveryID = @Id AND l.ShipmentID IS NOT NULL AND l.Qty > 0
            GROUP  BY l.PartNo
            ORDER  BY l.PartNo;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = d.Id;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                lines.Add(new Dictionary<string, object?>
                {
                    ["ItemNo"] = (string)r["PartNo"], ["Qty"] = Convert.ToDecimal(r["Qty"]), ["WhsCode"] = whs,
                    ["PalletCount"] = Convert.ToInt32(r["Units"]),
                });
        }
        if (lines.Count == 0) return 0;

        // 비고: 출하 오더·수주 번호(B1 납품 문서에서 MES 출하를 찾아가게)
        var refs = new List<string>();
        using (var cmd = new SqlCommand("""
            SELECT DISTINCT o.OrderNo, so.SoNumber
            FROM   dbo.FG_ShippingOrder o
            LEFT JOIN dbo.FG_ShippingOrderLine ol ON ol.OrderID = o.OrderID
            LEFT JOIN dbo.PP_CustomerOrder so ON so.SoID = ol.SoID
            WHERE  o.DeliveryID = @Id;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@Id", SqlDbType.Int).Value = d.Id;
            using var r = cmd.ExecuteReader();
            var ords = new SortedSet<string>(StringComparer.Ordinal); var sos = new SortedSet<string>(StringComparer.Ordinal);
            while (r.Read())
            {
                if (r["OrderNo"] is string o) ords.Add(o);
                if (r["SoNumber"] is string s && s.Length > 0) sos.Add(s);
            }
            if (ords.Count > 0) refs.Add("ORD " + string.Join(",", ords));
            if (sos.Count > 0) refs.Add("SO " + string.Join(",", sos));
        }

        var hdr = new Dictionary<string, object?>
        {
            ["MES_SHIP_NO"] = d.No, ["CustomerID"] = d.CardCode, ["PostDate"] = d.ShippedAt.Date,
            ["Remarks"] = SapIfRules.Truncate($"MES {d.No}" + (refs.Count > 0 ? " · " + string.Join(" · ", refs) : ""), 254),
        };
        if (!string.IsNullOrWhiteSpace(d.Trailer)) hdr["Carrier"] = SapIfRules.Truncate(d.Trailer.Trim(), 50);
        Enqueue(conn, runId, "IF-T07", d.No, "C", SapOutPayload.ToJson(hdr, lines),
            $"{d.No} 출하 {d.CardCode} {lines.Count}종 {lines.Sum(l => (decimal)l["Qty"]!):0.###}");
        return 1;
    }

    // ── IF-T05 PO 입고: SAP 에서 받은 PO 의 PDA 입고 = B1 입고(GRPO, PO 기반) ───────────────────────────────
    /// <summary>T05 수집 시작일(yyyy-MM-dd). 없으면 PO 입고는 수집하지 않는다.</summary>
    public const string PoReceiptFromKey = "SAP_IF_GRPO_FROM";
    /// <summary>입고 창고 코드(IF-T05 라인 WhsCode). 없으면 IF-T01 창고(SAP_IF_WO_WHSCODE, 기본 W1MN).</summary>
    public const string PoReceiptWhsKey = "SAP_IF_GRPO_WHSCODE";
    /// <summary>마지막 입고·취소 뒤 이만큼(분) 조용하면 보낸다 — 박스를 이어 스캔하는 동안 문서가 쪼개지지 않게, 그리고 잘못 찍은 것을 취소할 시간.</summary>
    public const string PoReceiptWaitKey = "SAP_IF_GRPO_WAIT_MIN";
    public const int PoReceiptWaitDefault = 10;
    /// <summary>아웃박스 성공 행은 90일 뒤 정리(usp_Cleanup_SAP_If)된다 — 첫 입고가 이보다 오래된 묶음은 이미 보낸 수량을 알 수 없어 다시 계산하지 않는다.</summary>
    private const int PoReceiptMaxAgeDays = 80;

    private sealed record Rcv(long TxId, string Group, decimal Qty, DateTime At, bool Cancelled, int IdleSec,
        int DocEntry, int LineNum, string ItemNo, string VendorId, string PoNumber, string? NoteNo);

    /// <summary>수동 전송 결과 — Code: OK(대기열에 넣음) · NONE(새로 보낼 입고 없음) · OFF(SAP_IF_GRPO_FROM 없음) · ERROR(Detail 에 사유).</summary>
    public sealed record ManualQueueResult(string Code, int Queued, string? Detail = null);

    /// <summary>SCM-002 「SAP 처리」 — 한 납품서의 입고분을 10분 대기 없이 지금 아웃박스에 넣는다(12-07).
    /// 수집 규칙(SAP PO 만, 시작일·80일, 이미 보낸 수량 제외)은 자동 수집과 같고, 같은 키는 한 번만 들어가므로 여러 번 눌러도 중복되지 않는다.</summary>
    public ManualQueueResult QueueNoteReceipt(string noteNumber)
    {
        try
        {
            using var conn = f.OpenConnection();
            if (ReadConfig(conn, PoReceiptFromKey) is null) return new("OFF", 0);
            var whs = ReadConfig(conn, SapOutHooks.WhsConfigKey) ?? SapOutHooks.DefaultWhsCode;
            var errors = new List<string>();
            var n = CollectPoReceipts(conn, Guid.NewGuid(), whs, errors, CancellationToken.None, noteNumber);
            if (errors.Count > 0) return new("ERROR", n, SapIfRules.Truncate(string.Join(" | ", errors), 500));
            return new(n > 0 ? "OK" : "NONE", n);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("ERROR", 0, SapIfRules.Truncate(SapIfRules.ErrorMessage(ex), 500));
        }
    }

    private int CollectPoReceipts(SqlConnection conn, Guid runId, string woWhs, List<string> errors, CancellationToken ct, string? onlyNote = null)
    {
        var fromText = ReadConfig(conn, PoReceiptFromKey);
        if (fromText is null) return 0;
        if (!DateTime.TryParseExact(fromText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var from))
        {
            errors.Add($"{PoReceiptFromKey} 형식 오류(yyyy-MM-dd): {fromText}");
            return 0;
        }
        var oldest = DbClock.Today.AddDays(-PoReceiptMaxAgeDays);
        var whs = ReadConfig(conn, PoReceiptWhsKey) ?? woWhs;
        int waitMin = int.TryParse(ReadConfig(conn, PoReceiptWaitKey), out var w) ? Math.Max(w, SettleMinutes) : PoReceiptWaitDefault;

        // 입고 거래마다 '다음 입고/취소 거래'가 취소면 취소된 입고다(같은 바코드의 취소 후 재입고는 새 행이 유효).
        var rows = new List<Rcv>();
        using (var cmd = new SqlCommand("""
            SELECT t.TransactionID, t.QtyChange, t.TransactionTime AS At,
                   CASE WHEN t.SourceType = 'LOT' THEN CONCAT('L', p.PoID) ELSE CONCAT('G', dl.DeliveryID) END AS Grp,
                   CASE WHEN nx.ReasonCode = 'INBOUND_CANCEL' THEN 1 ELSE 0 END AS Cancelled,
                   DATEDIFF(SECOND, ISNULL(nx.TransactionTime, t.TransactionTime), SYSDATETIME()) AS IdleSec,
                   p.B1DocEntry, p.B1LineNum, p.ItemNo, p.VendorID, p.PoNumber,
                   (SELECT TOP 1 n.NoteNumber FROM dbo.SCM_DeliveryNoteDelivery nd
                    JOIN dbo.SCM_DeliveryNote n ON n.NoteID = nd.NoteID
                    WHERE nd.DeliveryID = dl.DeliveryID ORDER BY n.NoteID DESC) AS NoteNumber
            FROM   dbo.WH_InventoryTransaction t
            LEFT JOIN dbo.SCM_DeliveryLine dl ON t.SourceType = 'SCM_DeliveryLine' AND dl.DeliveryLineID = t.SourceID
            JOIN   dbo.WH_PurchaseOrder p ON p.PoID = CASE WHEN t.SourceType = 'LOT' THEN t.SourceID ELSE dl.PoID END
            OUTER APPLY (SELECT TOP 1 x.ReasonCode, x.TransactionTime FROM dbo.WH_InventoryTransaction x
                         WHERE x.LotNo = t.LotNo AND x.SourceType = t.SourceType AND x.SourceID = t.SourceID
                           AND x.ReasonCode IN ('INBOUND_RECEIVE', 'INBOUND_CANCEL') AND x.TransactionID > t.TransactionID
                         ORDER BY x.TransactionID) nx
            WHERE  t.ReasonCode = 'INBOUND_RECEIVE' AND t.SourceType IN ('SCM_DeliveryLine', 'LOT')
              AND  t.TransactionTime >= @From
              AND  p.B1DocEntry IS NOT NULL AND p.B1LineNum IS NOT NULL
              AND  (@Note IS NULL OR dl.DeliveryID IN (SELECT x.DeliveryID FROM dbo.SCM_DeliveryNoteDelivery x
                                                        JOIN dbo.SCM_DeliveryNote xn ON xn.NoteID = x.NoteID
                                                        WHERE xn.NoteNumber = @Note))
            ORDER  BY t.TransactionID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            cmd.Parameters.Add("@Note", SqlDbType.VarChar, 40).Value = (object?)onlyNote ?? DBNull.Value;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new Rcv(Convert.ToInt64(r["TransactionID"]), (string)r["Grp"], Convert.ToDecimal(r["QtyChange"]), (DateTime)r["At"],
                    Convert.ToInt32(r["Cancelled"]) == 1, Convert.ToInt32(r["IdleSec"]),
                    Convert.ToInt32(r["B1DocEntry"]), Convert.ToInt32(r["B1LineNum"]), (string)r["ItemNo"],
                    r["VendorID"] as string ?? "", r["PoNumber"] as string ?? "", r["NoteNumber"] as string));
        }

        int n = 0;
        foreach (var g in rows.GroupBy(x => x.Group))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 수동(onlyNote)은 대기 시간 없이 — 사람이 지금 보내라고 한 것
                if ((onlyNote is null && g.Min(x => x.IdleSec) < waitMin * 60) || g.Min(x => x.At) < oldest) continue;
                n += EnqueuePoReceipt(conn, runId, g.Key, g.ToList(), whs);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{g.Key}: {SapIfRules.ErrorMessage(ex)}");
                log.Write(runId, "IF-T05", "OUT", g.Key, null, "C", "FAIL", "아웃박스 적재 실패: " + SapIfRules.ErrorMessage(ex));
            }
        }
        return n;
    }

    /// <summary>묶음의 (유효 입고 수량 − 이미 아웃박스에 넣은 수량)만 B1 PO 라인별로 보낸다.</summary>
    private int EnqueuePoReceipt(SqlConnection conn, Guid runId, string group, List<Rcv> rows, string whs)
    {
        var sent = SentPoReceiptQty(conn, group);
        var lines = new List<IDictionary<string, object?>>();
        var over = new List<string>();
        foreach (var l in rows.GroupBy(x => (x.DocEntry, x.LineNum)).OrderBy(x => x.Key))
        {
            var delta = l.Where(x => !x.Cancelled).Sum(x => x.Qty) - sent.GetValueOrDefault(l.Key);
            if (delta > 0)
                lines.Add(new Dictionary<string, object?>
                {
                    ["B1_DOCENTRY"] = l.Key.DocEntry, ["LINENUM"] = l.Key.LineNum,
                    ["ItemNo"] = l.First().ItemNo, ["Qty"] = delta, ["WhsCode"] = whs,
                });
            else if (delta < 0)
                over.Add($"PO {l.First().PoNumber} 라인 {l.Key.LineNum} {l.First().ItemNo} {-delta:0.######}");
        }

        // 보낸 뒤 취소된 수량은 IF 로 되돌릴 수 없다(키당 1행, 취소 액션 없음) — 한 번만 알린다.
        if (over.Count > 0 && !LogExists(conn, "IF-T05", group, "SKIP"))
            log.Write(runId, "IF-T05", "OUT", group, null, "C", "SKIP",
                "입고 취소가 이미 SAP 로 보낸 수량보다 많다 — B1 에서 직접 처리 필요: " + string.Join(", ", over));

        if (lines.Count == 0) return 0;
        var live = rows.Where(x => !x.Cancelled).ToList();
        var vendor = live[0].VendorId;
        var note = live.Select(x => x.NoteNo).FirstOrDefault(x => !string.IsNullOrEmpty(x));
        var key = $"{group}-{live.Max(x => x.TxId)}";
        var hdr = new Dictionary<string, object?>
        {
            ["MES_GR_NO"] = key, ["VendorID"] = vendor, ["PostDate"] = live.Max(x => x.At).Date,
            ["Remarks"] = SapIfRules.Truncate($"MES {note ?? key} · PO {string.Join(",", live.Select(x => x.PoNumber).Distinct())}", 254),
        };
        if (note is not null) hdr["VendorRefNo"] = note;
        Enqueue(conn, runId, "IF-T05", key, "C", SapOutPayload.ToJson(hdr, lines),
            $"{note ?? key} 입고 {vendor} {lines.Count}라인 {lines.Sum(l => (decimal)l["Qty"]!):0.###}");
        return 1;
    }

    private static Dictionary<(int, int), decimal> SentPoReceiptQty(SqlConnection conn, string group)
    {
        var payloads = new List<string>();
        using (var cmd = new SqlCommand("SELECT PayloadJson FROM dbo.SAP_IfOutbox WHERE IfID = 'IF-T05' AND MesKey LIKE @Pat;", conn))
        {
            cmd.Parameters.Add("@Pat", SqlDbType.VarChar, 40).Value = group + "-%";
            using var r = cmd.ExecuteReader();
            while (r.Read()) payloads.Add(r.GetString(0));
        }
        var sum = new Dictionary<(int, int), decimal>();
        foreach (var json in payloads)
            foreach (var l in SapOutPayload.Parse(SapOutSpecs.Find("IF-T05")!, json).Lines)
            {
                var k = (Convert.ToInt32(l["B1_DOCENTRY"]), Convert.ToInt32(l["LINENUM"]));
                sum[k] = sum.GetValueOrDefault(k) + Convert.ToDecimal(l["Qty"]);
            }
        return sum;
    }

    // ── IF-T09 재고 조정: 사람이 한 수량 조정(실사 차이·파손 등) = B1 입출고 조정 한 건 ─────────────────────
    /// <summary>T09 수집 시작일(yyyy-MM-dd). 없으면 재고 조정은 수집하지 않는다.</summary>
    public const string AdjustFromKey = "SAP_IF_ADJ_FROM";
    /// <summary>원자재·반제품 조정 창고 코드. 없으면 IF-T01 창고(SAP_IF_WO_WHSCODE, 기본 W1MN).</summary>
    public const string AdjustWhsKey = "SAP_IF_ADJ_WHSCODE";
    /// <summary>완제품(ItemType ASSY) 조정 창고 코드. 없으면 위 조정 창고.</summary>
    public const string AdjustFgWhsKey = "SAP_IF_ADJ_FG_WHSCODE";
    /// <summary>아웃박스 성공 행 정리(90일) 뒤의 거래는 다시 훑지 않는다.</summary>
    private const int AdjustMaxAgeDays = 80;

    private sealed record Adj(long TxId, string ItemNo, decimal Qty, DateTime At, string Reason, string? Actor,
        string? Location, string? Lot, string? Note, bool Finished);

    /// <summary>
    /// 보내는 것(12-04 SAP 회신·사용자 결정): PDA 수량 조정(COUNT_DIFF·FOUND·LOST·OTHER·DAMAGED)과
    /// 보관 재고 불량 처리(INV_DEFECT → ReasonCode DAMAGED). 승인자 = 조정한 로그인 사용자 사번.
    /// 보내지 않는 것: 입고 취소(T05 에서 처리)·생산 불량 등록(FG_DEFECT_REG — 생산실적 쪽)·반품 검사·BOM 차감 보정·시험 정리.
    /// SAP 품목(SAPFlag=1)만 — B1 에 없는 품목은 거부된다.
    /// </summary>
    private int CollectAdjustments(SqlConnection conn, Guid runId, string woWhs, List<string> errors, CancellationToken ct)
    {
        var fromText = ReadConfig(conn, AdjustFromKey);
        if (fromText is null) return 0;
        if (!DateTime.TryParseExact(fromText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var from))
        {
            errors.Add($"{AdjustFromKey} 형식 오류(yyyy-MM-dd): {fromText}");
            return 0;
        }
        var oldest = DbClock.Today.AddDays(-AdjustMaxAgeDays);
        if (from < oldest) from = oldest;
        var whs = ReadConfig(conn, AdjustWhsKey) ?? woWhs;
        var fgWhs = ReadConfig(conn, AdjustFgWhsKey) ?? whs;

        var rows = new List<Adj>();
        using (var cmd = new SqlCommand($"""
            SELECT TOP (500) t.TransactionID, t.PartNo, t.QtyChange, t.TransactionTime,
                   CASE WHEN t.SourceType = 'INV_DEFECT' THEN 'DAMAGED' ELSE t.ReasonCode END AS Reason,
                   COALESCE(NULLIF(t.CreatedBy, ''), t.OperatorID) AS Actor, t.LocationNo, t.LotNo, t.Note, i.ItemType
            FROM   dbo.WH_InventoryTransaction t
            JOIN   dbo.MD_Item i ON i.ItemNo = t.PartNo AND i.SAPFlag = 1
            WHERE  t.TransactionType = 'ADJ' AND t.QtyChange <> 0
              AND  ((t.SourceType IN ('LOT', 'FG_ADJUST', 'WH_ADJUST') AND t.ReasonCode IN ('COUNT_DIFF', 'FOUND', 'LOST', 'OTHER', 'DAMAGED'))
                    OR (t.SourceType = 'INV_DEFECT' AND t.ReasonCode = 'DEFECT'))
              AND  t.TransactionTime >= @From
              AND  t.TransactionTime < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
              AND  NOT EXISTS (SELECT 1 FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T09' AND o.MesKey = CONCAT('A', t.TransactionID))
            ORDER  BY t.TransactionID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new Adj(Convert.ToInt64(r["TransactionID"]), (string)r["PartNo"], Convert.ToDecimal(r["QtyChange"]),
                    (DateTime)r["TransactionTime"], (string)r["Reason"], r["Actor"] as string, r["LocationNo"] as string,
                    r["LotNo"] as string, r["Note"] as string, (r["ItemType"] as string) == "ASSY"));
        }

        int n = 0;
        foreach (var a in rows)
        {
            ct.ThrowIfCancellationRequested();
            var key = $"A{a.TxId}";
            try
            {
                if (string.IsNullOrWhiteSpace(a.Actor))
                {
                    // ApprovedBy 는 필수 — 사번이 없는 거래는 보내지 않고 한 번만 알린다.
                    if (!LogExists(conn, "IF-T09", key, "SKIP"))
                        log.Write(runId, "IF-T09", "OUT", key, null, "C", "SKIP", $"재고 조정 보류 — 승인자(조정한 사람) 기록이 없다: {a.ItemNo} {a.Qty:0.######}");
                    continue;
                }
                var hdr = new Dictionary<string, object?>
                {
                    ["MES_ADJ_NO"] = key, ["ItemNo"] = a.ItemNo, ["WhsCode"] = a.Finished ? fgWhs : whs,
                    ["AdjQty"] = a.Qty, ["ReasonCode"] = a.Reason, ["PostDate"] = a.At.Date,
                    ["ApprovedBy"] = SapIfRules.Truncate(a.Actor.Trim(), 20),
                    ["Remarks"] = SapIfRules.Truncate($"MES LOT {a.Lot}" + (string.IsNullOrWhiteSpace(a.Note) ? "" : " · " + a.Note.Trim()), 254),
                };
                if (!string.IsNullOrWhiteSpace(a.Location)) hdr["MES_LOCATION"] = SapIfRules.Truncate(a.Location.Trim(), 20);
                Enqueue(conn, runId, "IF-T09", key, "C", SapOutPayload.ToJson(hdr), $"{a.ItemNo} {a.Reason} {a.Qty:+0.######;-0.######}");
                n++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{key}: {SapIfRules.ErrorMessage(ex)}");
                log.Write(runId, "IF-T09", "OUT", key, null, "C", "FAIL", "아웃박스 적재 실패: " + SapIfRules.ErrorMessage(ex));
            }
        }
        return n;
    }

    private static bool LogExists(SqlConnection conn, string ifId, string key, string result)
    {
        using var cmd = new SqlCommand("SELECT CASE WHEN EXISTS (SELECT 1 FROM dbo.SAP_IfLog WHERE IfID = @If AND KeyValue = @Key AND Result = @Res) THEN 1 ELSE 0 END;", conn);
        ColumnParams.Add(cmd, "@If", "SAP_IfLog.IfID", ifId);
        ColumnParams.Add(cmd, "@Key", "SAP_IfLog.KeyValue", key);
        ColumnParams.Add(cmd, "@Res", "SAP_IfLog.Result", result);
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }

    // ── 대상 WO: 생성(C)이 아웃박스에 있고 아직 종료(L)·취소(X)가 나가지 않은 것 ─────────────────
    private static List<Wo> ReadEligible(SqlConnection conn)
    {
        using var cmd = new SqlCommand("""
            SELECT TOP (500) w.WoID, w.WoNumber, w.ItemNo, w.OrderQty, w.Status, COALESCE(w.DueDate, w.ProdDeadline) AS Due
            FROM   dbo.PP_WorkOrder w
            WHERE  EXISTS (SELECT 1 FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T01' AND o.Action = 'C' AND o.MesKey = w.WoNumber)
              AND  NOT EXISTS (SELECT 1 FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T01' AND o.Action IN ('L', 'X') AND o.MesKey = w.WoNumber)
            ORDER  BY w.WoID;
            """, conn) { CommandTimeout = 30 };
        var list = new List<Wo>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new Wo((int)r["WoID"], (string)r["WoNumber"], (string)r["ItemNo"], Convert.ToDecimal(r["OrderQty"]),
                            r["Status"] as string, r["Due"] as DateTime?));
        return list;
    }

    private static string? ReadConfig(SqlConnection conn, string key)
    {
        using var cmd = new SqlCommand("""
            SELECT TOP 1 NULLIF(LTRIM(RTRIM(ConfigValue)), '') FROM dbo.SYS_Config
            WHERE ConfigKey = @Key AND ISNULL(IsActive, 1) = 1 ORDER BY ConfigID;
            """, conn);
        cmd.Parameters.Add("@Key", SqlDbType.VarChar, 60).Value = key;
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>이 키 접두어로 이미 적재한 마지막 번호(키 끝 숫자). 없으면 0.</summary>
    private static long Watermark(SqlConnection conn, string ifId, string prefix)
    {
        using var cmd = new SqlCommand("""
            SELECT ISNULL(MAX(TRY_CONVERT(bigint, RIGHT(MesKey, CHARINDEX('-', REVERSE(MesKey)) - 1))), 0)
            FROM   dbo.SAP_IfOutbox WHERE IfID = @If AND MesKey LIKE @Pat AND Action = 'C';
            """, conn);
        cmd.Parameters.Add("@If", SqlDbType.VarChar, 10).Value = ifId;
        cmd.Parameters.Add("@Pat", SqlDbType.VarChar, 40).Value = prefix + "-%";
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static string? FinalProcess(SqlConnection conn, int woId)
    {
        using var cmd = new SqlCommand("SELECT TOP 1 ProcessCode FROM dbo.PP_WorkOrderRouting WHERE WoID = @Wo ORDER BY StepSeq DESC;", conn);
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = woId;
        return cmd.ExecuteScalar() as string;
    }

    private void Enqueue(SqlConnection conn, Guid runId, string ifId, string key, string action, string json, string what)
    {
        if (SapIfOutboxRepository.Enqueue(conn, null, ifId, key, action, json) is not null)
            log.Write(runId, ifId, "OUT", key, null, action, "OK", "아웃박스 적재 — " + what);
    }

    // ── IF-T02 자재 투입: 그 WO 의 LOT 에서 BOM 자동 차감(BACKFLUSH)된 구성품 + 스캔해서 쓴 사출 코어(IMG_CORE)를 묶어서 ─────
    // 코어는 따로 센다(키 C…, 기준점도 따로): IMG 에서 코어를 스캔하면 ConsumeCore 가 IMG_CORE 거래로 코어 재고를 빼고 BOM 자동 차감은 그 코어를 건너뛰어
    // (이중 차감 방지) BACKFLUSH 에는 코어가 없다 — 그대로면 B1 완제품 생산오더의 코어 구성품이 투입 안 돼 B1 코어 재고가 실제보다 많이 남는다(11-24).
    // 기준점이 따로라 IMG_CORE 가 이미 쌓여 있던 WO 도 처음 수집 때 전부 한 번에 나간다.
    private int CollectIssues(SqlConnection conn, Guid runId, Wo wo, string whs)
        => CollectIssueKind(conn, runId, wo, whs, "I", "BACKFLUSH", "투입 구성품")
         + CollectIssueKind(conn, runId, wo, whs, "C", CoreUseSourceType, "스캔 코어 투입");

    /// <summary>코어가 그 WO 완제품 BOM 의 직접 구성품이다(별칭 t = 재고 거래, l = LOT). F2321 처럼 코어가 직접 자식이면 B1 생산오더에 코어 구성품이 있다.
    /// M0211·M0221 처럼 직접 자식이 서브조립(M2311·M2321)이면 코어는 그 아래라 서브조립이 BACKFLUSH 로 이미 투입돼 코어를 또 보내면 이중이다.</summary>
    private const string DirectComponentOfWoItem = """
        EXISTS (SELECT 1 FROM dbo.PP_WorkOrder wi JOIN dbo.MD_Bom b ON b.ParentItemNo = wi.ItemNo
                WHERE wi.WoID = l.WoID AND b.CompItemNo = t.PartNo AND ISNULL(b.ActiveFlag, 1) = 1)
        """;

    /// <summary>IMG 가 스캔한 사출 코어를 쓸 때 남기는 재고 거래 종류(PalletStockRepository.CoreUseSourceType 과 같다).</summary>
    internal const string CoreUseSourceType = "IMG_CORE";

    private int CollectIssueKind(SqlConnection conn, Guid runId, Wo wo, string whs, string keyPrefix, string sourceType, string what)
    {
        long wm = Watermark(conn, "IF-T02", $"{keyPrefix}{wo.WoId}");
        var parts = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        long max = wm; DateTime postDate = DateTime.MinValue;
        using (var cmd = new SqlCommand($"""
            SELECT t.TransactionID, t.PartNo, -t.QtyChange AS Qty, t.TransactionTime
            FROM   dbo.WH_InventoryTransaction t
            JOIN   dbo.tbl_Lot l ON l.LotID = t.SourceID
            WHERE  t.SourceType = @Src AND t.QtyChange < 0 AND l.WoID = @Wo
              AND  t.TransactionID > @Wm AND t.TransactionTime < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
              AND  (@Src <> 'IMG_CORE' OR {DirectComponentOfWoItem})
            ORDER  BY t.TransactionID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@Src", SqlDbType.VarChar, 30).Value = sourceType;
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = wo.WoId;
            cmd.Parameters.Add("@Wm", SqlDbType.BigInt).Value = wm;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var part = (string)r["PartNo"];
                parts[part] = parts.GetValueOrDefault(part) + Convert.ToDecimal(r["Qty"]);
                max = Math.Max(max, Convert.ToInt64(r["TransactionID"]));
                var at = (DateTime)r["TransactionTime"]; if (at > postDate) postDate = at;
            }
        }
        if (max == wm || parts.Count == 0) return 0;

        var lines = parts.Where(p => p.Value > 0).OrderBy(p => p.Key)
            .Select(p => (IDictionary<string, object?>)new Dictionary<string, object?>
            { ["CompItemNo"] = p.Key, ["Qty"] = p.Value, ["WhsCode"] = whs, ["ExtraFlag"] = 0 }).ToList();
        if (lines.Count == 0) return 0;
        var key = $"{keyPrefix}{wo.WoId}-{max}";
        var hdr = new Dictionary<string, object?> { ["MES_ISSUE_NO"] = key, ["MES_WO_NO"] = wo.Number, ["PostDate"] = postDate.Date };
        Enqueue(conn, runId, "IF-T02", key, "C", SapOutPayload.ToJson(hdr, lines), $"{wo.Number} {what} {lines.Count}종");
        return 1;
    }

    // ── IF-T03 생산실적(양품): 마지막 공정의 실적을 WO × 생산일 × 교대로 묶어서 ─────────────────────
    private int CollectReceipts(SqlConnection conn, Guid runId, Wo wo, string whs)
    {
        var proc = FinalProcess(conn, wo.WoId);
        if (proc is null) return 0;
        long wm = Watermark(conn, "IF-T03", $"R{wo.WoId}");
        var groups = new SortedDictionary<(DateTime Day, string Shift), (decimal Qty, long Max, string? Line)>();
        using (var cmd = new SqlCommand($"""
            SELECT r.ResultID, r.GoodQty, r.ProdDate, ISNULL(r.ShiftCode, '') AS Shift, r.LineID
            FROM   dbo.PR_ProductionResult r
            WHERE  r.WoID = @Wo AND r.ProcessCode = @Proc AND r.GoodQty > 0 AND r.ResultID > @Wm
              AND  r.CreatedTS < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
            ORDER  BY r.ResultID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = wo.WoId;
            cmd.Parameters.Add("@Proc", SqlDbType.VarChar, 10).Value = proc;
            cmd.Parameters.Add("@Wm", SqlDbType.BigInt).Value = wm;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var k = (((r["ProdDate"] as DateTime?) ?? DbClock.Today).Date, (string)r["Shift"]);
                var cur = groups.GetValueOrDefault(k);
                groups[k] = (cur.Qty + Convert.ToDecimal(r["GoodQty"]), Math.Max(cur.Max, Convert.ToInt64(r["ResultID"])), r["LineID"] as string ?? cur.Line);
            }
        }
        int n = 0;
        foreach (var (g, v) in groups)
        {
            var key = $"R{wo.WoId}-{g.Day:yyMMdd}{g.Shift}-{v.Max}";
            if (key.Length > 30) key = $"R{wo.WoId}-{g.Day:yyMMdd}-{v.Max}";
            var hdr = new Dictionary<string, object?>
            {
                ["MES_RESULT_NO"] = key, ["MES_WO_NO"] = wo.Number, ["ItemNo"] = wo.ItemNo,
                ["CompleteQty"] = v.Qty, ["RejectQty"] = 0m, ["WhsCode"] = whs,
                ["PostDate"] = g.Day, ["WorkDate"] = g.Day,
            };
            if (g.Shift.Length > 0) hdr["Shift"] = g.Shift;
            if (!string.IsNullOrEmpty(v.Line)) hdr["LineID"] = v.Line;
            Enqueue(conn, runId, "IF-T03", key, "C", SapOutPayload.ToJson(hdr), $"{wo.Number} {g.Day:yyyy-MM-dd} {g.Shift} 양품 {v.Qty:0.###}");
            n++;
        }
        return n;
    }

    // ── IF-T03 불량: 마지막 공정에서 등록된 불량 — 불량 창고 코드가 설정돼 있을 때만 ────────────────────
    private int CollectRejects(SqlConnection conn, Guid runId, Wo wo, string whs, string rejectWhs)
    {
        var proc = FinalProcess(conn, wo.WoId);
        if (proc is null) return 0;
        long wm = Watermark(conn, "IF-T03", $"D{wo.WoId}");
        decimal qty = 0; long max = wm; string? code = null; DateTime day = DateTime.MinValue;
        using (var cmd = new SqlCommand($"""
            SELECT d.DefectID, d.Qty, d.DefectCode, d.DetectedAt
            FROM   dbo.PR_DefectDetail d
            WHERE  d.WoID = @Wo AND d.ProcessCode = @Proc AND d.Qty > 0 AND d.DefectID > @Wm
              AND  d.CreatedTS < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
            ORDER  BY d.DefectID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = wo.WoId;
            cmd.Parameters.Add("@Proc", SqlDbType.VarChar, 10).Value = proc;
            cmd.Parameters.Add("@Wm", SqlDbType.BigInt).Value = wm;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                qty += Convert.ToDecimal(r["Qty"]);
                max = Math.Max(max, Convert.ToInt64(r["DefectID"]));
                code ??= r["DefectCode"] as string;
                if (r["DetectedAt"] is DateTime at && at > day) day = at;
            }
        }
        if (qty <= 0 || max == wm) return 0;
        var key = $"D{wo.WoId}-{max}";
        var hdr = new Dictionary<string, object?>
        {
            ["MES_RESULT_NO"] = key, ["MES_WO_NO"] = wo.Number, ["ItemNo"] = wo.ItemNo,
            ["CompleteQty"] = 0m, ["RejectQty"] = qty, ["WhsCode"] = whs, ["RejectWhsCode"] = rejectWhs,
            ["PostDate"] = day == DateTime.MinValue ? DbClock.Today : day.Date,
        };
        if (!string.IsNullOrEmpty(code)) hdr["DefectCode"] = code;
        Enqueue(conn, runId, "IF-T03", key, "C", SapOutPayload.ToJson(hdr), $"{wo.Number} 불량 {qty:0.###}");
        return 1;
    }

    // ── IF-T06 재고 이동: 로케이션 이동·적치 = B1 재고 이동 한 건(12-09 사용자 결정 — 창고 이동·로케이션 이동 모두, 코드는 MES 것 그대로) ──
    /// <summary>T06 수집 시작일(yyyy-MM-dd). 없으면 재고 이동은 수집하지 않는다.</summary>
    public const string MoveFromKey = "SAP_IF_MOVE_FROM";
    /// <summary>이동 전 위치가 없는(미배정) 이동의 FromWhsCode — SAP 컬럼이 NOT NULL 이라 고정 코드를 쓴다.</summary>
    public const string UnassignedCode = "NONE";
    private const int MoveMaxAgeDays = 80;

    internal sealed record Mv(long TxId, string ItemNo, decimal Qty, DateTime At, string From, string To, string? Lot, string? Actor);

    /// <summary>이동 한 건 → T06 헤더·라인. FromWhsCode·ToWhsCode = MES 로케이션 코드(미배정이면 NONE), MoveType = 미배정→배정 PUTAWAY · 위치끼리 RELOCATE.</summary>
    internal static (Dictionary<string, object?> Hdr, Dictionary<string, object?> Line) BuildMove(Mv m)
    {
        var from = string.IsNullOrWhiteSpace(m.From) || m.From.Trim().Equals("(unassigned)", StringComparison.OrdinalIgnoreCase)
            ? UnassignedCode : SapIfRules.Truncate(m.From.Trim(), 8);
        var to = SapIfRules.Truncate(m.To.Trim(), 8);
        var type = from == UnassignedCode ? "PUTAWAY" : "RELOCATE";
        var hdr = new Dictionary<string, object?>
        {
            ["MES_TR_NO"] = $"M{m.TxId}", ["PostDate"] = m.At.Date, ["MoveType"] = type,
            ["FromWhsCode"] = from, ["ToWhsCode"] = to,
            ["Remarks"] = SapIfRules.Truncate($"MES LOT {m.Lot}" + (string.IsNullOrWhiteSpace(m.Actor) ? "" : $" · {m.Actor.Trim()}"), 254),
        };
        var line = new Dictionary<string, object?>
        {
            ["ItemNo"] = m.ItemNo, ["Qty"] = m.Qty, ["FromWhsCode"] = from, ["ToWhsCode"] = to,
        };
        return (hdr, line);
    }

    /// <summary>
    /// 보내는 것: 재고 거래 MOVE 중 메모가 「Moved from {이전} to {이후}」인 것 — PDA 적치·완제품 적치·수동 위치 변경. 거래 한 건 = 이동 한 건(키 M{거래ID}).
    /// 수량 = 이동 뒤 LOT 수량(QtyAfter). SAP 품목(SAPFlag=1)·이동 뒤 위치가 있는 건만.
    /// </summary>
    private int CollectMoves(SqlConnection conn, Guid runId, List<string> errors, CancellationToken ct)
    {
        var fromText = ReadConfig(conn, MoveFromKey);
        if (fromText is null) return 0;
        if (!DateTime.TryParseExact(fromText, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var from))
        {
            errors.Add($"{MoveFromKey} 형식 오류(yyyy-MM-dd): {fromText}");
            return 0;
        }
        var oldest = DbClock.Today.AddDays(-MoveMaxAgeDays);
        if (from < oldest) from = oldest;

        var rows = new List<Mv>();
        using (var cmd = new SqlCommand($"""
            SELECT TOP (500) t.TransactionID, t.PartNo, t.QtyAfter, t.TransactionTime, t.LocationNo, t.LotNo,
                   COALESCE(NULLIF(t.CreatedBy, ''), t.OperatorID) AS Actor,
                   LTRIM(RTRIM(SUBSTRING(t.Note, 12, CHARINDEX(N' to ', t.Note, 12) - 12))) AS FromLoc
            FROM   dbo.WH_InventoryTransaction t
            JOIN   dbo.MD_Item i ON i.ItemNo = t.PartNo AND i.SAPFlag = 1
            WHERE  t.TransactionType = 'MOVE' AND t.Note LIKE N'Moved from % to %' AND CHARINDEX(N' to ', t.Note, 12) > 12
              AND  NULLIF(LTRIM(RTRIM(t.LocationNo)), '') IS NOT NULL AND ISNULL(t.QtyAfter, 0) > 0
              AND  t.TransactionTime >= @From
              AND  t.TransactionTime < DATEADD(MINUTE, -{SettleMinutes}, SYSDATETIME())
              AND  NOT EXISTS (SELECT 1 FROM dbo.SAP_IfOutbox o WHERE o.IfID = 'IF-T06' AND o.MesKey = CONCAT('M', t.TransactionID))
            ORDER  BY t.TransactionID;
            """, conn) { CommandTimeout = 30 })
        {
            cmd.Parameters.Add("@From", SqlDbType.DateTime2).Value = from;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add(new Mv(Convert.ToInt64(r["TransactionID"]), (string)r["PartNo"], Convert.ToDecimal(r["QtyAfter"]),
                    (DateTime)r["TransactionTime"], r["FromLoc"] as string ?? "", (string)r["LocationNo"],
                    r["LotNo"] as string, r["Actor"] as string));
        }

        int n = 0;
        foreach (var m in rows)
        {
            ct.ThrowIfCancellationRequested();
            var key = $"M{m.TxId}";
            try
            {
                var (hdr, line) = BuildMove(m);
                Enqueue(conn, runId, "IF-T06", key, "C", SapOutPayload.ToJson(hdr, [line]), $"{m.ItemNo} {hdr["FromWhsCode"]}→{hdr["ToWhsCode"]} {m.Qty:0.######}");
                n++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errors.Add($"{key}: {SapIfRules.ErrorMessage(ex)}");
                log.Write(runId, "IF-T06", "OUT", key, null, "C", "FAIL", "아웃박스 적재 실패: " + SapIfRules.ErrorMessage(ex));
            }
        }
        return n;
    }

    // ── IF-T01 종료(L)·취소(X) ───────────────────────────────────────────────────────────────────────
    private (int Closed, int Cancelled) CollectEnd(SqlConnection conn, Guid runId, Wo wo, string whs)
    {
        if (wo.Status is not ("Completed" or "Closed" or "Cancelled")) return (0, 0);
        // 방금 확정된 실적·투입이 아직 아웃박스에 안 들어갔다면 다음 주기에 종료한다(종료가 실적보다 먼저 나가면 B1 이 거부한다)
        if (HasUncollected(conn, wo)) return (0, 0);

        var hdr = new Dictionary<string, object?>
        {
            ["MES_WO_NO"] = wo.Number, ["ItemNo"] = wo.ItemNo, ["PlannedQty"] = wo.Qty, ["WhsCode"] = whs,
            ["DueDate"] = wo.Due ?? DbClock.Today,
        };
        if (wo.Status == "Cancelled")
        {
            // 취소(X)는 B1 에서 실적이 없을 때만 된다 — 투입·실적이 한 건이라도 나갔으면 사람이 B1 에서 처리해야 한다
            using var chk = new SqlCommand("""
                SELECT COUNT(*) FROM dbo.SAP_IfOutbox
                WHERE IfID IN ('IF-T02','IF-T03') AND JSON_VALUE(PayloadJson, '$.hdr.MES_WO_NO') = @Wo;
                """, conn);
            chk.Parameters.Add("@Wo", SqlDbType.VarChar, 30).Value = wo.Number;
            if (Convert.ToInt32(chk.ExecuteScalar()) > 0)
            {
                log.Write(runId, "IF-T01", "OUT", wo.Number, null, "X", "SKIP", "취소(X) 보류 — 이미 투입·실적이 SAP 로 나갔다. B1 에서 직접 처리 필요");
                return (0, 0);
            }
            Enqueue(conn, runId, "IF-T01", wo.Number, "X", SapOutPayload.ToJson(hdr), $"{wo.Number} 취소");
            return (0, 1);
        }
        hdr["CloseDate"] = DbClock.Today;
        Enqueue(conn, runId, "IF-T01", wo.Number, "L", SapOutPayload.ToJson(hdr), $"{wo.Number} 종료");
        return (1, 0);
    }

    private static bool HasUncollected(SqlConnection conn, Wo wo)
    {
        using var cmd = new SqlCommand($"""
            SELECT CASE WHEN EXISTS (
                SELECT 1 FROM dbo.WH_InventoryTransaction t JOIN dbo.tbl_Lot l ON l.LotID = t.SourceID
                WHERE t.SourceType = 'BACKFLUSH' AND t.QtyChange < 0 AND l.WoID = @Wo AND t.TransactionID > @Wi)
              OR EXISTS (
                SELECT 1 FROM dbo.WH_InventoryTransaction t JOIN dbo.tbl_Lot l ON l.LotID = t.SourceID
                WHERE t.SourceType = 'IMG_CORE' AND t.QtyChange < 0 AND l.WoID = @Wo AND t.TransactionID > @Wc AND {DirectComponentOfWoItem})
              OR EXISTS (
                SELECT 1 FROM dbo.PR_ProductionResult r
                WHERE r.WoID = @Wo AND r.GoodQty > 0 AND r.ResultID > @Wr
                  AND r.ProcessCode = (SELECT TOP 1 ProcessCode FROM dbo.PP_WorkOrderRouting WHERE WoID = @Wo ORDER BY StepSeq DESC))
            THEN 1 ELSE 0 END;
            """, conn) { CommandTimeout = 30 };
        cmd.Parameters.Add("@Wo", SqlDbType.Int).Value = wo.WoId;
        cmd.Parameters.Add("@Wi", SqlDbType.BigInt).Value = Watermark(conn, "IF-T02", $"I{wo.WoId}");
        cmd.Parameters.Add("@Wc", SqlDbType.BigInt).Value = Watermark(conn, "IF-T02", $"C{wo.WoId}");
        cmd.Parameters.Add("@Wr", SqlDbType.BigInt).Value = Watermark(conn, "IF-T03", $"R{wo.WoId}");
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    }
}
