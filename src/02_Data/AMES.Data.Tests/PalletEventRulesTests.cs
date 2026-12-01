using AMES.Data.Repositories;
using AMES.Data.Services;
using Xunit;

namespace AMES.Data.Tests;

// WO 팝업 팔레트 이력 묶기 — 운영 WO-20261123-008(코어 20 LOT 투입 → 완제품 19+1 LOT, 적치 → 출하) 모양
public class PalletEventRulesTests
{
    static readonly DateTime D = new(2026, 11, 24, 22, 32, 42);

    static WorkOrderRepository.WoPalletRawRow R(string pallet, int sec, string kind, string lot, string? loc = null, string? note = null,
        string? stage = null, decimal? qty = 1, int? ship = null, string? dlv = null, string? cust = null)
        => new(pallet, D.AddSeconds(sec), kind, stage, loc, note, lot, "P-1", kind == "PACK" ? null : qty, "100", ship, dlv, null, cust, null);

    static List<WorkOrderRepository.WoPalletRawRow> Sample()
    {
        var rows = new List<WorkOrderRepository.WoPalletRawRow>();
        // 코어 20 LOT — 공정 팔레트 적재(INJ) + 생산 입고가 3초 간격
        for (var i = 0; i < 20; i++)
        {
            rows.Add(R("PLT-6", 0, "PACK", $"C{i:00}", stage: "INJ"));
            rows.Add(R("PLT-6", i * 3, "PROD", $"C{i:00}"));
        }
        // 완제품 19 LOT — 팔레트 7(IMG), 마지막 1 LOT 은 팔레트 6 을 다시 써서(IMG)
        for (var i = 0; i < 19; i++)
        {
            rows.Add(R("PLT-7", 54, "PACK", $"F{i:00}", stage: "IMG"));
            rows.Add(R("PLT-7", 54 + i * 3, "PROD", $"F{i:00}"));
        }
        rows.Add(R("PLT-6", 107, "PACK", "F19", stage: "IMG"));
        rows.Add(R("PLT-6", 107, "PROD", "F19"));
        // 다음 날 적치 — 같은 순간이지만 밀리초가 다르다
        var move = (int)TimeSpan.FromHours(16.5).TotalSeconds;
        for (var i = 0; i < 19; i++) rows.Add(R("PLT-7", move + (i < 12 ? 0 : 1), "MOVE", $"F{i:00}", "FA01B1F1", "Moved from (unassigned) to FA01B1F1"));
        rows.Add(R("PLT-6", move + 96, "MOVE", "F19", "FA01B1F1", "Moved from (unassigned) to FA01B1F1"));
        // 출하 — 팔레트마다 출하 확정 한 건
        var ship = move + 1336;
        for (var i = 0; i < 19; i++) rows.Add(R("PLT-7", ship, "SHIP", $"F{i:00}", "FA01B1F1", ship: 171, dlv: "DCR-1", cust: "SESV"));
        rows.Add(R("PLT-6", ship, "SHIP", "F19", "FA01B1F1", ship: 172, dlv: "DCR-1", cust: "SESV"));
        return rows;
    }

    [Fact]
    public void Lot_by_lot_scans_collapse_into_one_line_per_pallet_step()
    {
        var ev = PalletEventRules.Group(Sample());

        Assert.Equal(7, ev.Count);
        Assert.Equal(["PLT-6 PACKIN INJ 20", "PLT-7 PACKIN IMG 19", "PLT-6 PACKIN IMG 1", "PLT-7 MOVE  19", "PLT-6 MOVE  1", "PLT-6 SHIP  1", "PLT-7 SHIP  19"],
            ev.Select(e => $"{e.PalletNo} {e.Kind} {e.Stage} {e.LotCount}"));
        var core = ev[0];
        Assert.Equal(D, core.At);
        Assert.Equal(D.AddSeconds(57), core.EndAt);   // 첫 스캔 ~ 마지막 스캔
        Assert.Equal(20m, core.Qty);
        Assert.Equal(20, core.Lots!.Count);   // 적재·입고가 같은 LOT 이면 한 줄
        var move = ev[3];
        Assert.Equal("FA01B1F1", move.Location);
        Assert.Null(move.FromLocation);   // (unassigned)
        var ship = ev.Single(e => e.Kind == "SHIP" && e.PalletNo == "PLT-7");
        Assert.Equal(("DCR-1", "SESV", 19m), (ship.DeliveryNo, ship.CustomerId, ship.Qty));
    }

    [Fact]
    public void A_long_pause_or_a_different_location_starts_a_new_line()
    {
        var rows = new[]
        {
            R("PLT-1", 0, "MOVE", "A", "L2", "Moved from L1 to L2"),
            R("PLT-1", 60, "MOVE", "B", "L2", "Moved from L1 to L2"),
            R("PLT-1", 120, "MOVE", "C", "L3", "Moved from L2 to L3"),                       // 다른 위치
            R("PLT-1", 120 + 31 * 60, "MOVE", "D", "L3", "Moved from L2 to L3"),             // 30분 넘게 쉼
        };
        var ev = PalletEventRules.Group(rows);
        Assert.Equal([2, 1, 1], ev.Select(e => e.LotCount));
        Assert.Equal("L1", ev[0].FromLocation);
    }

    [Fact]
    public void Packing_without_production_receipt_stays_a_packing_line()
    {
        var ev = PalletEventRules.Group([R("PLT-1", 0, "PACK", "A", stage: "PNT"), R("PLT-1", 2, "PACK", "B", stage: "PNT")]);
        var e = Assert.Single(ev);
        Assert.Equal(("PACK", 2), (e.Kind, e.LotCount));
        Assert.Null(e.Qty);
    }
}
