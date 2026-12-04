using System.Data;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

/// <summary>
/// PP-002 · WO 생성 창이 함께 보는 "품번의 해당 월 계획과 현재 재고" (12-04).
/// 고객 계획 = PP_DemandPlan(PP-001 일별 구매계획) 그 달 합, 작업지시 = 납기일이 그 달인 WO 수량 합(취소 제외),
/// 재고 = PP-003 순수요와 같은 기준(WH_Inventory 양수, 위치 무관, 반품 검사 대기 제외).
/// </summary>
public sealed partial class PpRepository
{
    public sealed class ItemSupply
    {
        readonly Dictionary<string, decimal> _stock = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<(string Item, int Month), decimal> _wo = new();
        readonly Dictionary<(string Item, int Month), Dictionary<string, decimal>> _plan = new();

        static string Key(string itemNo) => itemNo.Trim().ToUpperInvariant();
        static int Month(DateTime d) => d.Year * 100 + d.Month;

        internal void AddStock(string itemNo, decimal qty) => _stock[Key(itemNo)] = qty;
        internal void AddWo(string itemNo, int month, decimal qty) => _wo[(Key(itemNo), month)] = qty;
        internal void AddPlan(string customerId, string itemNo, int month, decimal qty)
        {
            var k = (Key(itemNo), month);
            if (!_plan.TryGetValue(k, out var byCustomer)) _plan[k] = byCustomer = new(StringComparer.OrdinalIgnoreCase);
            byCustomer[customerId.Trim()] = qty;
        }

        /// <summary>현재 완제품 재고. 재고가 없으면 0.</summary>
        public decimal FgOnHand(string? itemNo) => itemNo is null ? 0m : _stock.GetValueOrDefault(Key(itemNo));

        /// <summary>그 달 납기 작업지시 수량. 날짜를 모르면 null, 없으면 0.</summary>
        public decimal? WoQty(string? itemNo, DateTime? date)
            => itemNo is null || date is not { } d ? null : _wo.GetValueOrDefault((Key(itemNo), Month(d)));

        /// <summary>그 달 고객 구매계획. 받은 계획이 없으면 null. 고객을 안 주면 전 고객 합.</summary>
        public decimal? CustomerPlanQty(string? customerId, string? itemNo, DateTime? date)
        {
            if (itemNo is null || date is not { } d || !_plan.TryGetValue((Key(itemNo), Month(d)), out var byCustomer)) return null;
            if (string.IsNullOrWhiteSpace(customerId)) return byCustomer.Values.Sum();
            return byCustomer.TryGetValue(customerId.Trim(), out var q) ? q : null;
        }
    }

    /// <param name="dates">계획을 볼 날짜들(보통 납기일) — 그 날짜가 속한 달을 모두 읽는다. 전부 null 이면 재고만 읽는다.</param>
    public ItemSupply ReadItemSupply(IEnumerable<string?> itemNos, IEnumerable<DateTime?> dates)
    {
        using var conn = _f.OpenConnection();
        return ReadItemSupply(conn, null, itemNos, dates);
    }

    internal static ItemSupply ReadItemSupply(SqlConnection conn, SqlTransaction? tx, IEnumerable<string?> itemNos, IEnumerable<DateTime?> dates)
    {
        var result = new ItemSupply();
        var items = itemNos.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim())
                           .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (items.Count == 0) return result;

        var days = dates.Where(d => d.HasValue).Select(d => d!.Value.Date).ToList();
        DateTime? from = days.Count == 0 ? null : new DateTime(days.Min().Year, days.Min().Month, 1);
        DateTime? until = days.Count == 0 ? null : new DateTime(days.Max().Year, days.Max().Month, 1).AddMonths(1);

        const string sql = """
            SELECT CAST(value AS varchar(20)) AS ItemNo INTO #SupplyItem FROM STRING_SPLIT(@List, ',');

            SELECT s.ItemNo, SUM(f.Qty) AS Qty
            FROM   #SupplyItem s
            JOIN   dbo.WH_Inventory f ON f.PartNo COLLATE DATABASE_DEFAULT = s.ItemNo COLLATE DATABASE_DEFAULT
            WHERE  f.Qty > 0
              AND  NOT EXISTS (SELECT 1 FROM dbo.FG_CustomerReturn R WHERE R.LotNo = f.LotNo AND R.Status IN ('Open','Inspecting'))
            GROUP  BY s.ItemNo;

            SELECT s.ItemNo, YEAR(w.DueDate) * 100 + MONTH(w.DueDate) AS Ym, SUM(ISNULL(w.OrderQty, 0)) AS Qty
            FROM   #SupplyItem s
            JOIN   dbo.PP_WorkOrder w ON w.ItemNo = s.ItemNo COLLATE DATABASE_DEFAULT
            WHERE  w.Status <> 'Cancelled' AND w.DueDate >= @From AND w.DueDate < @Until
            GROUP  BY s.ItemNo, YEAR(w.DueDate) * 100 + MONTH(w.DueDate);

            SELECT p.CustomerID, s.ItemNo, YEAR(p.PlanDate) * 100 + MONTH(p.PlanDate) AS Ym, SUM(p.ScheduledQty) AS Qty
            FROM   #SupplyItem s
            JOIN   dbo.PP_DemandPlan p ON p.ItemNo = s.ItemNo COLLATE DATABASE_DEFAULT
            WHERE  p.PlanDate >= @From AND p.PlanDate < @Until
            GROUP  BY p.CustomerID, s.ItemNo, YEAR(p.PlanDate) * 100 + MONTH(p.PlanDate);

            DROP TABLE #SupplyItem;
            """;
        using var cmd = new SqlCommand(sql, conn, tx) { CommandTimeout = 60 };
        cmd.Parameters.Add("@List", SqlDbType.VarChar, -1).Value = string.Join(',', items);
        cmd.Parameters.Add("@From", SqlDbType.Date).Value = (object?)from ?? DBNull.Value;
        cmd.Parameters.Add("@Until", SqlDbType.Date).Value = (object?)until ?? DBNull.Value;
        using var r = cmd.ExecuteReader();
        while (r.Read()) result.AddStock(r.GetString(0), r.GetDecimal(1));
        r.NextResult();
        while (r.Read()) result.AddWo(r.GetString(0), r.GetInt32(1), r.GetDecimal(2));
        r.NextResult();
        while (r.Read()) result.AddPlan(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetDecimal(3));
        return result;
    }
}
