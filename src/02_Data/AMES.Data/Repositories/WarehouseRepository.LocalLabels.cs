using AMES.Contracts.Dto;
using Microsoft.Data.SqlClient;

namespace AMES.Data.Repositories;

public sealed partial class WarehouseRepository
{
    public async Task<(string Barcode, DateTime IssuedOn)> IssueLocalLabelAsync(
        string itemNo, string vendorId, decimal quantity, string unit, decimal stockQty, string stockUnit)
        => (await IssueLocalLabelsAsync(itemNo, vendorId, quantity, unit, stockQty, stockUnit, 1))[0];

    private const string LocalLabelSelect = """
        SELECT L.Barcode, L.IssuedOn, L.ItemNo, COALESCE(NULLIF(TRIM(V.VendorName), ''), L.VendorID), L.Quantity, L.UnitCode
        FROM dbo.WH_LocalLabel L
        LEFT JOIN dbo.MD_Vendor V ON V.VendorID = L.VendorID
        """;

    private static LocalLabelIssued ReadLocalLabel(SqlDataReader row) => new(row.GetString(0), row.GetDateTime(1),
        row.GetString(2), row.GetString(3), row.GetDecimal(4), row.GetString(5));

    public LocalLabelIssued? FindLocalLabel(string barcode) => Query($"{LocalLabelSelect} WHERE L.Barcode = @Barcode;",
        ReadLocalLabel, ("@Barcode", "WH_LocalLabel.Barcode", barcode)).SingleOrDefault();

    public IReadOnlyList<LocalLabelIssued> SearchLocalLabels(string barcodeFragment) => Query($"""
        {LocalLabelSelect}
        WHERE CHARINDEX(@Barcode, L.Barcode) > 0
        ORDER BY L.IssuedOn DESC, LEN(L.Barcode) DESC, L.Barcode DESC
        OFFSET 0 ROWS FETCH NEXT {LocalLabelIssued.SearchLimit} ROWS ONLY;
        """, ReadLocalLabel, ("@Barcode", "WH_LocalLabel.Barcode", barcodeFragment));

    public async Task<IReadOnlyList<(string Barcode, DateTime IssuedOn)>> IssueLocalLabelsAsync(
        string itemNo, string vendorId, decimal quantity, string unit, decimal stockQty, string stockUnit, int labelCount)
    {
        if (labelCount is < 1 or > LocalLabelRequest.MaxLabelCount)
            throw new ArgumentOutOfRangeException(nameof(labelCount));

        using var connection = _factory.OpenConnection();
        using var transaction = connection.BeginTransaction();
        using var command = new SqlCommand("""
            DECLARE @Day date = CONVERT(date, SYSDATETIME());
            DECLARE @Last int;
            SELECT @Last = LastNumber
            FROM dbo.WH_LocalLabelNumberSequence WITH (UPDLOCK, HOLDLOCK)
            WHERE NumberDate = @Day;
            IF @Last IS NULL
            BEGIN
                SET @Last = 0;
                INSERT dbo.WH_LocalLabelNumberSequence(NumberDate, LastNumber) VALUES(@Day, @LabelCount);
            END
            ELSE
                UPDATE dbo.WH_LocalLabelNumberSequence SET LastNumber = @Last + @LabelCount WHERE NumberDate = @Day;

            DECLARE @Issued table(Barcode nvarchar(50) NOT NULL, IssuedOn date NOT NULL);
            ;WITH Numbers AS (
                SELECT @Last + 1 AS Number
                UNION ALL
                SELECT Number + 1 FROM Numbers WHERE Number < @Last + @LabelCount
            )
            INSERT dbo.WH_LocalLabel(Barcode, ItemNo, VendorID, Quantity, UnitCode, StockQty, StockUnitCode, IssuedOn)
            OUTPUT INSERTED.Barcode, INSERTED.IssuedOn INTO @Issued(Barcode, IssuedOn)
            SELECT CONCAT('UIT-LOCAL-', CONVERT(char(8), @Day, 112), '-',
                CASE WHEN Number < 1000 THEN RIGHT('0000' + CONVERT(varchar(10), Number), 4)
                     ELSE CONVERT(varchar(10), Number) END),
                @ItemNo, @VendorId, @Quantity, @Unit, @StockQty, @StockUnit, @Day
            FROM Numbers;
            SELECT Barcode, IssuedOn FROM @Issued ORDER BY LEN(Barcode), Barcode;
            """, connection, transaction);
        command.Parameters.Add("@LabelCount", System.Data.SqlDbType.Int).Value = labelCount;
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

        var issued = new List<(string Barcode, DateTime IssuedOn)>(labelCount);
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                issued.Add((reader.GetString(0), reader.GetDateTime(1)));
        }
        if (issued.Count != labelCount)
            throw new InvalidOperationException("The issued label count is incorrect.");
        transaction.Commit();
        return issued;
    }
}
