using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class WarehouseRepository
{
    public async Task<(string Barcode, DateTime IssuedOn)> ReserveLocalLabelNumberAsync()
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
            SELECT @Day, @Next;
            """, connection, transaction);

        DateTime issuedOn;
        int number;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync())
                throw new InvalidOperationException("Local label number was not returned.");
            issuedOn = reader.GetDateTime(0);
            number = reader.GetInt32(1);
        }
        transaction.Commit();
        return (FormattableString.Invariant($"UIT-LOCAL-{issuedOn:yyyyMMdd}-{number:D4}"), issuedOn);
    }
}
