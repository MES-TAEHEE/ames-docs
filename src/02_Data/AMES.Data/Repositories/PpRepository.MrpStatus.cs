using AMES.Data.Services;
using AMES.Data.Services.SapIf;

namespace AMES.Data.Repositories;

/// <summary>
/// PP-005 MRP 현황 조회(11-27) — 실제 구매는 SCM 에서 하고 MRP 는 현황 파악용이라 여기 조회는 모두 읽기 전용이다.
/// ① 품번의 PO 라인(발주·입고·미입고) ② 최근 입고 이력 ③ 일·주·월 기간별 수급(<see cref="MrpTimeline"/>).
/// </summary>
public sealed partial class PpRepository
{
    /// <summary>품번의 PO 라인 한 줄. <see cref="Counted"/> = MRP 발주중에 들어가는 라인(Open·Partial, 미입고 남음).</summary>
    public sealed record MrpPoLine(int PoId, string? PoNumber, int? PoLineNo, string? VendorId, string? VendorName,
        DateTime? OrderDate, DateTime? DueDate, decimal OrderQty, decimal ReceivedQty, string Status, bool FromSap,
        DateTime? SupplierConfirmedAt)
    {
        public decimal OpenQty => Math.Max(0m, OrderQty - ReceivedQty);
        public bool Counted => Status is "Open" or "Partial" && OpenQty > 0;
    }

    /// <summary>
    /// 품번의 진행 중 PO — MRP 가 발주중으로 세는 라인(Open·Partial, 미입고 남음)과 SCM-001 작성중(Draft, 발주중 미포함).
    /// 출처는 행위자로 가른다 — SAP 수신(IF-T04)은 <see cref="SapIfRules.Actor"/>(스키마 파일에 아직 없는 B1 키 컬럼에 기대지 않으려고).
    /// </summary>
    public List<MrpPoLine> ListMrpPoLines(string itemNo) => Query($"""
        SELECT p.PoID, p.PoNumber, p.PoLineNo, p.VendorID, v.VendorName, p.OrderDate, p.DueDate,
               ISNULL(p.OrderQty,0) AS OrderQty, ISNULL(p.ReceivedQty,0) AS ReceivedQty,
               ISNULL(p.Status,'Draft') AS Status,
               CASE WHEN p.CreatedBy = '{SapIfRules.Actor}' THEN 1 ELSE 0 END AS FromSap,
               p.SupplierConfirmedAt
        FROM   dbo.WH_PurchaseOrder p
        LEFT JOIN dbo.MD_Vendor v ON v.VendorID = p.VendorID
        WHERE  p.ItemNo = @I
          AND  (({MrpOpenPoWhere}) OR ISNULL(p.Status,'Draft') = 'Draft')
        ORDER BY ISNULL(p.DueDate,'9999-12-31'), p.PoNumber, p.PoLineNo, p.PoID;
        """, r => new MrpPoLine((int)r["PoID"], r["PoNumber"] as string, r["PoLineNo"] as int?,
            r["VendorID"] as string, r["VendorName"] as string, r["OrderDate"] as DateTime?, r["DueDate"] as DateTime?,
            r.GetDecimal(r.GetOrdinal("OrderQty")), r.GetDecimal(r.GetOrdinal("ReceivedQty")),
            (string)r["Status"], Convert.ToInt32(r["FromSap"]) == 1, r["SupplierConfirmedAt"] as DateTime?),
        ("@I", "WH_PurchaseOrder.ItemNo", itemNo));

    /// <summary>입고 이력 한 건. 입고 취소는 수량이 음수.</summary>
    public sealed record MrpReceipt(DateTime At, decimal Qty, bool Cancel, string? PoNumber, string? LotNo,
        string? LocationNo, string? Operator);

    /// <summary>
    /// 품번의 최근 입고(PDA 입고 스캔 <c>INBOUND_RECEIVE</c>, 입고 취소 <c>INBOUND_CANCEL</c>) — 최신순 <paramref name="top"/> 건.
    /// PO 번호는 LOT 입고(SourceID = PoID)와 포탈 납품 입고(SourceID = SCM_DeliveryLine) 양쪽에서 찾는다.
    /// </summary>
    public List<MrpReceipt> ListMrpReceipts(string itemNo, int top = 20) => Query($"""
        SELECT TOP ({Math.Clamp(top, 1, 200)}) t.TransactionTime, t.QtyChange, t.ReasonCode, t.LotNo, t.LocationNo,
               COALESCE(t.OperatorID, t.CreatedBy) AS Operator,
               COALESCE(pl.PoNumber, pd.PoNumber) AS PoNumber
        FROM   dbo.WH_InventoryTransaction t
        LEFT JOIN dbo.WH_PurchaseOrder pl ON t.SourceType = 'LOT' AND pl.PoID = t.SourceID
        LEFT JOIN dbo.SCM_DeliveryLine dl ON t.SourceType = 'SCM_DeliveryLine' AND dl.DeliveryLineID = t.SourceID
        LEFT JOIN dbo.WH_PurchaseOrder pd ON pd.PoID = dl.PoID
        WHERE  t.PartNo = @I AND t.ReasonCode IN ('INBOUND_RECEIVE','INBOUND_CANCEL') AND t.QtyChange <> 0
        ORDER BY t.TransactionTime DESC, t.TransactionID DESC;
        """, r => new MrpReceipt((DateTime)r["TransactionTime"], r.GetDecimal(r.GetOrdinal("QtyChange")),
            (r["ReasonCode"] as string) == "INBOUND_CANCEL", r["PoNumber"] as string, r["LotNo"] as string,
            r["LocationNo"] as string, r["Operator"] as string),
        ("@I", "WH_InventoryTransaction.PartNo", itemNo));

    /// <summary>품번 한 줄 — <see cref="Data"/> 는 일 칸 결과, <see cref="Tree"/> 는 그것을 합계 ▸ 월 ▸ 주 ▸ 일로 묶은 것.</summary>
    public sealed record MrpTimelineRow(string ItemNo, string? ItemName, string? Uom, int? LeadTimeDays,
        MrpTimeline.ItemRow Data, MrpTimeline.PeriodNode Tree, int WoCount);

    public sealed record MrpTimelineView(IReadOnlyList<MrpTimeline.Bucket> Days,
        List<MrpTimelineRow> Rows, DateTime Today, DateTime AsOf);

    /// <summary>기간(<paramref name="from"/> ~ <paramref name="to"/>, 날짜 포함)을 일 칸으로 계산해 월·주·일 트리로 묶는다 — 최대 <see cref="MrpTimeline.MaxBuckets"/>일.</summary>
    public MrpTimelineView GetMrpTimeline(DateTime from, DateTime to)
    {
        if (to.Date < from.Date) (from, to) = (to, from);
        return GetMrpTimeline(MrpTimeline.Grain.Day, from, (to.Date - from.Date).Days + 1);
    }

    /// <summary>
    /// 기간별 수급 현황 — 저장하지 않고 지금 데이터로 MRP 전개를 다시 해 만든다(실행 스냅샷과 무관, 언제 봐도 현재 기준).
    /// 소요 = 열린 WO 잔량의 leaf 소요(WO 납기일), 입고 예정 = 발주중 PO 라인 미입고(PO 납기일), 입고 실적 = 입고 − 입고 취소(거래 시각의 날짜),
    /// 예상 재고 = 현재 재고에서 출발(<see cref="MrpTimeline"/>). PR 은 날짜가 PO 가 아니라 요청일이라 입고 예정에 넣지 않는다.
    /// 대상 품번 = 소요가 있는 자재 ∪ 발주중 PO 품번 ∪ 기간 안에 입고가 있는 품번.
    /// </summary>
    MrpTimelineView GetMrpTimeline(MrpTimeline.Grain grain, DateTime from, int count)
    {
        var today = DbClock.Today;
        var buckets = MrpTimeline.Buckets(from, grain, count);
        var (demands, bom, supply, _) = LoadMrpInputs(today);
        var explode = MrpCalculator.Explode(demands, bom, supply, today);   // BOM 순환이면 MrpCycleException 그대로

        var required = explode.Materials.ToDictionary(m => m.ItemNo,
            m => m.Wos.Select(w => new MrpTimeline.Event(w.DueDate, w.Qty)).ToList(), StringComparer.OrdinalIgnoreCase);
        var woCount = explode.Materials.ToDictionary(m => m.ItemNo, m => m.Wos.Count, StringComparer.OrdinalIgnoreCase);

        var incoming = Query($"""
            SELECT p.ItemNo, p.DueDate, SUM(ISNULL(p.OrderQty,0) - ISNULL(p.ReceivedQty,0)) AS Qty
            FROM   dbo.WH_PurchaseOrder p
            WHERE  p.ItemNo IS NOT NULL AND {MrpOpenPoWhere}
            GROUP BY p.ItemNo, p.DueDate;
            """, r => (Item: (string)r["ItemNo"], Ev: new MrpTimeline.Event(r["DueDate"] as DateTime?, r.GetDecimal(r.GetOrdinal("Qty")))))
            .GroupBy(x => x.Item, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Ev).ToList(), StringComparer.OrdinalIgnoreCase);

        var received = Query("""
            SELECT t.PartNo, CAST(t.TransactionTime AS date) AS D, SUM(t.QtyChange) AS Qty
            FROM   dbo.WH_InventoryTransaction t
            WHERE  t.ReasonCode IN ('INBOUND_RECEIVE','INBOUND_CANCEL') AND t.PartNo IS NOT NULL
              AND  t.TransactionTime >= @From AND t.TransactionTime < @End
            GROUP BY t.PartNo, CAST(t.TransactionTime AS date);
            """, r => (Item: (string)r["PartNo"], Ev: new MrpTimeline.Event((DateTime)r["D"], r.GetDecimal(r.GetOrdinal("Qty")))),
            ("@From", null, buckets[0].Start), ("@End", null, buckets[^1].End))
            .GroupBy(x => x.Item, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Ev).ToList(), StringComparer.OrdinalIgnoreCase);

        var items = required.Keys.Concat(incoming.Keys).Concat(received.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (items.Count == 0) return new MrpTimelineView(buckets, new(), today, DbClock.Now);

        // 품목 정보와 재고 — 재고 기준은 RunMrp 와 같다(위치 무관 양수 합, 반품 검사 대기 제외)
        var info = Query("""
            SELECT i.ItemNo, i.ItemName, i.DefaultUOM, i.LeadTimeDays,
                   (SELECT ISNULL(SUM(ISNULL(x.Qty,0)),0)
                    FROM dbo.WH_Inventory x
                    WHERE x.PartNo COLLATE DATABASE_DEFAULT = i.ItemNo COLLATE DATABASE_DEFAULT
                      AND x.Qty>0
                      AND NOT EXISTS(SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo=x.LotNo AND R.Status IN('Open','Inspecting'))) AS Stock
            FROM   dbo.MD_Item i
            WHERE  i.ItemNo IN (SELECT value FROM STRING_SPLIT(@Items, ','));
            """, r => (ItemNo: (string)r["ItemNo"], Name: r["ItemName"] as string, Uom: r["DefaultUOM"] as string,
                Lt: r["LeadTimeDays"] as int?, Stock: r.GetDecimal(r.GetOrdinal("Stock"))),
            ("@Items", null, string.Join(',', items)))
            .ToDictionary(x => x.ItemNo, StringComparer.OrdinalIgnoreCase);

        static IReadOnlyList<MrpTimeline.Event> Of(Dictionary<string, List<MrpTimeline.Event>> d, string k)
            => d.TryGetValue(k, out var v) ? v : Array.Empty<MrpTimeline.Event>();

        var rows = items.Select(k =>
            {
                info.TryGetValue(k, out var it);
                var data = MrpTimeline.Build(new MrpTimeline.ItemInput(k, it.Stock, Of(required, k), Of(incoming, k), Of(received, k)),
                    buckets, today);
                return new MrpTimelineRow(it.ItemNo ?? k, it.Name, it.Uom, it.Lt, data,
                    MrpTimeline.Roll(data, buckets), woCount.GetValueOrDefault(k));
            })
            .OrderByDescending(r => r.Data.IsShort)
            .ThenBy(r => r.Data.FirstShortStart ?? DateTime.MaxValue)
            .ThenBy(r => r.ItemNo, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new MrpTimelineView(buckets, rows, today, DbClock.Now);
    }
}
