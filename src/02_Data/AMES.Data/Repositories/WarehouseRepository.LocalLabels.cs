using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class WarehouseRepository
{
    public async Task<(string Barcode, DateTime IssuedOn)> IssueLocalLabelAsync(
        string itemNo, string vendorId, decimal quantity, string unit, decimal stockQty, string stockUnit)
    {
        using var connection = _factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = new SqlCommand("""
            DECLARE @Day date = CONVERT(date, SYSDATETIME());
            DECLARE @Next int;
            SELECT @Next = LastNumber + 1
            FROM dbo.WH_LocalLabelNumberSequence WITH (UPDLOCK, HOLDLOCK)
            WHERE NumberDate = @Day;
            IF @Next IS NULL
            BEGIN
                SET @Next = 1;
                INSERT dbo.WH_LocalLabelNumberSequence(NumberDate, LastNumber) VALUES(@Day, @Next);
            END
            ELSE
                UPDATE dbo.WH_LocalLabelNumberSequence SET LastNumber = @Next WHERE NumberDate = @Day;
            DECLARE @Barcode nvarchar(50) = CONCAT('UIT-LOCAL-', CONVERT(char(8), @Day, 112), '-',
                CASE WHEN @Next < 1000 THEN RIGHT('0000' + CONVERT(varchar(10), @Next), 4)
                     ELSE CONVERT(varchar(10), @Next) END);
            INSERT dbo.WH_LocalLabel(Barcode, ItemNo, VendorID, Quantity, UnitCode, StockQty, StockUnitCode, IssuedOn)
            VALUES(@Barcode, @ItemNo, @VendorId, @Quantity, @Unit, @StockQty, @StockUnit, @Day);
            SELECT @Barcode, @Day;
            """, connection, transaction);
        command.Parameters.Add("@ItemNo", System.Data.SqlDbType.VarChar, 20).Value = itemNo;
        command.Parameters.Add("@VendorId", System.Data.SqlDbType.VarChar, 20).Value = vendorId;
        command.Parameters.Add("@Unit", System.Data.SqlDbType.VarChar, 10).Value = unit;
        command.Parameters.Add("@StockUnit", System.Data.SqlDbType.VarChar, 10).Value = stockUnit;
        foreach (var (name, value) in new[] { ("@Quantity", quantity), ("@StockQty", stockQty) })
        {
            var parameter = command.Parameters.Add(name, System.Data.SqlDbType.Decimal);
            parameter.Precision = 21;
            parameter.Scale = 6;
            parameter.Value = value;
        }

        DateTime issuedOn;
        string barcode;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("Local label number was not returned.");
            barcode = reader.GetString(0);
            issuedOn = reader.GetDateTime(1);
        }
        transaction.Commit();
        return (barcode, issuedOn);
    }
}
