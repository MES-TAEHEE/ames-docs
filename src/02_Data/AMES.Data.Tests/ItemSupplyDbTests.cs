using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

/// <summary>품번 월 계획·재고 조회 통합 테스트 — 모든 쓰기는 트랜잭션 안에서 하고 되돌린다.</summary>
[Collection(BackflushDbCollection.Name)]
public class ItemSupplyDbTests
{
    const string Item = "ZIS-ITEM";

    [SkippableFact]
    public void Sums_stock_work_orders_and_customer_plan_by_month()
    {
        var f = Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null ? null : AmesDevDb.TryFactory();
        Skip.If(f is null, "set AMES_TEST_CONN to run — writes inside a transaction that is rolled back");
        using var conn = f!.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var cmd = new SqlCommand($"""
            INSERT dbo.WH_Inventory (LotNo, UnitType, PartNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
            VALUES ('ZIS-LOT-1', 'PART', '{Item}', 7, SYSDATETIME(), SYSDATETIME(), SYSDATETIME());
            INSERT dbo.PP_WorkOrder (WoNumber, ItemNo, OrderQty, DueDate, Status, CreatedBy)
            VALUES ('ZIS-WO-1', '{Item}', 10, '2030-01-05', 'Draft', 'ZIS'),
                   ('ZIS-WO-2', '{Item}', 20, '2030-01-31', 'Released', 'ZIS'),
                   ('ZIS-WO-3', '{Item}', 99, '2030-01-10', 'Cancelled', 'ZIS'),
                   ('ZIS-WO-4', '{Item}', 40, '2030-02-01', 'Draft', 'ZIS');
            INSERT dbo.PP_DemandPlan (CustomerID, ItemNo, PlanDate, ScheduledQty, PoQty, Batch, Source, CreatedBy)
            VALUES ('ZIS-C1', '{Item}', '2030-01-02', 100, 0, 'ZIS', 'UPLOAD', 'ZIS'),
                   ('ZIS-C1', '{Item}', '2030-01-20', 50, 0, 'ZIS', 'UPLOAD', 'ZIS'),
                   ('ZIS-C2', '{Item}', '2030-01-20', 5, 0, 'ZIS', 'UPLOAD', 'ZIS');
            """, conn, tx))
            cmd.ExecuteNonQuery();

        var jan = new DateTime(2030, 1, 15);
        var s = PpRepository.ReadItemSupply(conn, tx, [Item, "ZIS-NONE"], [jan, null]);

        Assert.Equal(7m, s.FgOnHand(Item));
        Assert.Equal(30m, s.WoQty(Item, jan));
        Assert.Equal(150m, s.CustomerPlanQty("ZIS-C1", Item, jan));
        Assert.Equal(155m, s.CustomerPlanQty(null, Item, jan));
        Assert.Null(s.CustomerPlanQty("ZIS-C9", Item, jan));
        Assert.Equal(0m, s.FgOnHand("ZIS-NONE"));
        Assert.Equal(0m, s.WoQty("ZIS-NONE", jan));
        Assert.Null(s.WoQty(Item, null));
        tx.Rollback();
    }
}
