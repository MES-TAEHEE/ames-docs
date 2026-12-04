using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;
using static AMES.Data.Repositories.PalletStockRepository;

namespace AMES.Data.Tests;

/// <summary>MD-034 팔레트 강제 비움 통합 테스트 — 모든 쓰기는 트랜잭션 안에서 하고 되돌린다.</summary>
[Collection(BackflushDbCollection.Name)]
public class PalletForceEmptyDbTests
{
    const string Pallet = "EOS-PLT-9999-9911", Lot1 = "ZFE-LOT-1", Lot2 = "ZFE-LOT-2", Item = "ZFE-ITEM";

    static AmesConnectionFactory? WriteFactory()
        => Environment.GetEnvironmentVariable("AMES_TEST_CONN") is null ? null : AmesDevDb.TryFactory();

    static void Run(Action<SqlConnection, SqlTransaction> body, bool shipped = false, bool onDelivery = false)
    {
        var f = WriteFactory();
        Skip.If(f is null, "set AMES_TEST_CONN to run — writes inside a transaction that is rolled back");
        using var conn = f!.OpenConnection();
        using var tx = conn.BeginTransaction();
        Exec(conn, tx, $"""
            INSERT dbo.MD_Pallet (PalletNo, PalletUse, ActiveFlag, ShippedFlag, CreatedBy, CreatedTS)
            VALUES ('{Pallet}', 'INTERNAL', 1, {(shipped ? 1 : 0)}, 'ZFE', SYSDATETIME());
            INSERT dbo.WH_Inventory (LotNo, UnitType, PalletNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
            VALUES ('{Pallet}', 'PALLET', '{Pallet}', 0, SYSDATETIME(), SYSDATETIME(), SYSDATETIME());
            INSERT dbo.WH_Inventory (LotNo, UnitType, ParentLotNo, PartNo, PalletNo, Qty, ReceivedAt, CreatedAt, UpdatedAt)
            VALUES ('{Lot1}', 'PART', '{Pallet}', '{Item}', '{Pallet}', 1, SYSDATETIME(), SYSDATETIME(), SYSDATETIME()),
                   ('{Lot2}', 'PART', '{Pallet}', '{Item}', '{Pallet}', 1, SYSDATETIME(), SYSDATETIME(), SYSDATETIME());
            """);
        if (onDelivery)
            Exec(conn, tx, $"""
                INSERT dbo.FG_DeliveryLoad (DeliveryID, RootLotNo, LotNo, PartNo, Qty, LoadedBy, LoadedAt, LoadState)
                VALUES (-1, '{Pallet}', '{Lot1}', '{Item}', 1, 'ZFE', SYSDATETIME(), 'Loaded');
                """);
        body(conn, tx);
        tx.Rollback();
    }

    static void Exec(SqlConnection conn, SqlTransaction tx, string sql)
    {
        using var cmd = new SqlCommand(sql, conn, tx);
        cmd.ExecuteNonQuery();
    }

    static decimal Scalar(SqlConnection conn, SqlTransaction tx, string sql)
    {
        using var cmd = new SqlCommand(sql, conn, tx);
        return Convert.ToDecimal(cmd.ExecuteScalar());
    }

    [SkippableFact]
    public void Delete_removes_stock_and_writes_negative_adjustments() => Run((conn, tx) =>
    {
        var r = ForceEmpty(conn, tx, Pallet, ForceEmptyMode.Delete, 2m, "test", "ZFE");
        Assert.Equal(ForceEmptyOutcome.Ok, r.Outcome);
        Assert.Equal(2m, r.TotalQty);
        Assert.Equal(0m, Scalar(conn, tx, $"SELECT COUNT(*) FROM dbo.WH_Inventory WHERE LotNo IN ('{Lot1}','{Lot2}','{Pallet}')"));
        Assert.Equal(-2m, Scalar(conn, tx, $"SELECT SUM(QtyChange) FROM dbo.WH_InventoryTransaction WHERE SourceType='PALLET_EMPTY' AND LotNo IN ('{Lot1}','{Lot2}')"));
    });

    [SkippableFact]
    public void Detach_keeps_stock_without_the_pallet() => Run((conn, tx) =>
    {
        var r = ForceEmpty(conn, tx, Pallet, ForceEmptyMode.Detach, 2m, "test", "ZFE");
        Assert.Equal(ForceEmptyOutcome.Ok, r.Outcome);
        Assert.Equal(2m, Scalar(conn, tx, $"SELECT SUM(Qty) FROM dbo.WH_Inventory WHERE LotNo IN ('{Lot1}','{Lot2}') AND ParentLotNo IS NULL AND PalletNo IS NULL"));
        Assert.Equal(0m, Scalar(conn, tx, $"SELECT SUM(QtyChange) FROM dbo.WH_InventoryTransaction WHERE SourceType='PALLET_EMPTY' AND LotNo IN ('{Lot1}','{Lot2}')"));
    });

    [SkippableFact]
    public void A_changed_quantity_is_refused() => Run((conn, tx) =>
        Assert.Equal(ForceEmptyOutcome.Changed, ForceEmpty(conn, tx, Pallet, ForceEmptyMode.Delete, 1m, "test", "ZFE").Outcome));

    [SkippableFact]
    public void A_shipped_pallet_is_refused() => Run((conn, tx) =>
        Assert.Equal(ForceEmptyOutcome.Shipped, ForceEmpty(conn, tx, Pallet, ForceEmptyMode.Delete, 2m, "test", "ZFE").Outcome), shipped: true);

    [SkippableFact]
    public void A_pallet_loaded_on_a_delivery_is_refused() => Run((conn, tx) =>
        Assert.Equal(ForceEmptyOutcome.OnDelivery, ForceEmpty(conn, tx, Pallet, ForceEmptyMode.Delete, 2m, "test", "ZFE").Outcome), onDelivery: true);
}
