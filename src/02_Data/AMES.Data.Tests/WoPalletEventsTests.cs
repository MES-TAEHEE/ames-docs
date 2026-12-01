using AMES.Data.Repositories;
using Xunit;
using static AMES.Data.Tests.AmesDevDb;

namespace AMES.Data.Tests;

// WO 팝업 팔레트 이력(생산 적재 → 창고 이동 → 출하) — 12-01 사용자 요청
public class WoPalletEventsTests
{
    [Theory]
    [InlineData("Moved from FA01A1F1 to FA02A1F1", "FA01A1F1")]
    [InlineData("Moved from (unassigned) to FA02A1F1", null)]
    [InlineData("PDA put-away FA01 -> FA02", "FA01")]
    [InlineData("Finished goods put-away", null)]
    [InlineData(null, null)]
    public void Previous_location_is_read_from_the_move_note(string? note, string? expected)
        => Assert.Equal(expected, WorkOrderRepository.MoveFrom(note));

    [SkippableFact]
    public void Pallet_events_and_pallets_load_for_work_orders_with_warehouse_activity()
    {
        Skip.If(Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null, "set AMES_TEST_CONN to run");
        var f = TryFactory(); Skip.If(f is null, "no dev db");
        // 창고 거래나 출하가 있는 LOT 의 작업지시(없으면 LOT 이 있는 아무 작업지시 — SQL 이 도는지만 본다)
        var woId = Scalar(f!, @"SELECT TOP 1 l.WoID FROM dbo.tbl_Lot l
            WHERE l.WoID IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.WH_InventoryTransaction t WHERE t.LotNo = l.LotCode COLLATE DATABASE_DEFAULT)
            ORDER BY l.LotID DESC") as int?
            ?? Scalar(f!, "SELECT TOP 1 l.WoID FROM dbo.tbl_Lot l WHERE l.WoID IS NOT NULL ORDER BY l.LotID DESC") as int?;
        Skip.If(woId is null, "no work order with lots");
        var repo = new WorkOrderRepository(f!);

        var events = repo.ListWoPalletEvents(woId!.Value);
        Assert.Equal(events.OrderBy(e => e.At).Select(e => e.At), events.Select(e => e.At));   // 시간순
        Assert.All(events, e => Assert.True(e.LotCount > 0));

        var pallets = repo.ListWoPallets(woId.Value);
        // 출하된 팔레트는 SHIP 이력에도 있다
        foreach (var p in pallets.Where(p => p.Shipped))
            Assert.Contains(events, e => e.Kind == "SHIP" && e.PalletNo == p.PalletNo);
    }
}
