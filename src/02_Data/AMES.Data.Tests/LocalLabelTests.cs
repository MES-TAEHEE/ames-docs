using AMES.Data.Connection;
using AMES.Data.Repositories;
using Microsoft.Data.SqlClient;
using Xunit;

namespace AMES.Data.Tests;

public sealed class LocalLabelTests
{
    [SqlServerFact]
    public async Task Batch_and_single_issuance_share_the_sequence_and_reprint_keeps_original_quantity()
    {
        var database = $"AMES_LABEL_TEST_{Guid.NewGuid():N}";
        var settings = SqlServerFactAttribute.Settings();
        await using var master = new SqlConnection(settings.ConnectionString);
        await master.OpenAsync();
        await using (var create = new SqlCommand($"CREATE DATABASE [{database}];", master))
            await create.ExecuteNonQueryAsync();

        try
        {
            settings.InitialCatalog = database;
            var factory = new AmesConnectionFactory(settings.ConnectionString);
            var repository = new WarehouseRepository(factory);
            await using var connection = factory.OpenConnection();
            await using (var setup = new SqlCommand("""
                CREATE TABLE dbo.WH_LocalLabelNumberSequence(NumberDate date PRIMARY KEY, LastNumber int NOT NULL);
                CREATE TABLE dbo.WH_LocalLabel(
                    Barcode nvarchar(50) PRIMARY KEY, ItemNo varchar(20) NOT NULL, VendorID varchar(20) NOT NULL,
                    Quantity decimal(21,6) NOT NULL, UnitCode varchar(10) NOT NULL, StockQty decimal(21,6) NOT NULL,
                    StockUnitCode varchar(10) NOT NULL, IssuedOn date NOT NULL);
                CREATE TABLE dbo.MD_Vendor(VendorID varchar(20) PRIMARY KEY, VendorName nvarchar(100));
                INSERT dbo.MD_Vendor VALUES ('V1', N'Vendor One');
                INSERT dbo.WH_LocalLabelNumberSequence VALUES (CONVERT(date, SYSDATETIME()), 9994);
                """, connection))
                await setup.ExecuteNonQueryAsync();

            var first = repository.IssueLocalLabelsAsync("RESIN-1", "V1", 1.25m, "KG", 1250m, "G", 10);
            var second = repository.IssueLocalLabelAsync("RESIN-1", "V1", 2m, "KG", 2000m, "G");
            await Task.WhenAll(first, second);

            var batch = await first;
            var single = await second;
            Assert.Equal(10, batch.Count);
            var start = Sequence(batch[0].Barcode);
            Assert.Equal(Enumerable.Range(start, 10), batch.Select(label => Sequence(label.Barcode)));
            Assert.Equal(Enumerable.Range(9995, 11), batch.Select(label => Sequence(label.Barcode)).Append(Sequence(single.Barcode)).Order());

            foreach (var label in batch)
            {
                var reprint = repository.FindLocalLabel(label.Barcode);
                Assert.NotNull(reprint);
                Assert.Equal(label.Barcode, reprint.Barcode);
                Assert.Equal(label.IssuedOn, reprint.IssuedOn);
                Assert.Equal(("RESIN-1", "Vendor One", 1.25m, "KG"), (reprint.PartNo, reprint.VendorName, reprint.Quantity, reprint.Unit));
            }
            Assert.Null(repository.FindLocalLabel("UIT-LOCAL-NOT-FOUND"));
            var matches = repository.SearchLocalLabels("LOCAL-");
            Assert.Equal(Enumerable.Range(9995, 11).Reverse(), matches.Select(label => Sequence(label.Barcode)));
            Assert.EndsWith("-9999", Assert.Single(repository.SearchLocalLabels("-9999")).Barcode);
            Assert.EndsWith("-10000", Assert.Single(repository.SearchLocalLabels("-10000")).Barcode);
            Assert.Empty(repository.SearchLocalLabels("%"));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                repository.IssueLocalLabelsAsync("RESIN-1", "V1", 1m, "KG", 1000m, "G", 11));
            await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.WH_LocalLabel;", connection);
            Assert.Equal(11, (int)(await count.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var drop = new SqlCommand($"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];", master);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static int Sequence(string barcode) => int.Parse(barcode[(barcode.LastIndexOf('-') + 1)..]);
}
