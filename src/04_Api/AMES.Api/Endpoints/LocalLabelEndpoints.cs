using AMES.Api.Auth;
using AMES.Contracts.Dto;
using AMES.Data.Connection;
using AMES.Data.Repositories;
using AMES.Data.Services;
using Microsoft.Data.SqlClient;

namespace AMES.Api.Endpoints;

internal static class LocalLabelEndpoints
{
    internal static void MapLocalLabels(this RouteGroupBuilder group, AmesConnectionFactory factory)
    {
        var master = new MasterDataRepository(factory);
        var warehouse = new WarehouseRepository(factory);
        var labels = group.MapGroup("/local-labels");

        labels.MapGet("/options", (HttpContext context, ILogger<WarehouseRepository> logger) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            try
            {
                var units = new UomConversion(master.ListUoms(includeRetired: true));
                var parts = master.ListItems().Where(CanReceive)
                    .Select(part => new LocalLabelPart(part.ItemNo, part.ItemName, DisplayUnit(units, part)!)).ToList();
                var vendors = master.ListVendors().Where(vendor => vendor.ActiveFlag)
                    .Select(vendor => new LocalLabelVendor(vendor.VendorID, VendorName(vendor))).ToList();
                return Results.Ok(new LocalLabelOptions(parts, vendors));
            }
            catch (SqlException ex)
            {
                logger.LogError(ex, "Could not load local label options");
                return Results.Problem("Local label options are unavailable.", statusCode: 503);
            }
        });

        labels.MapGet("/search", (HttpContext context, string barcode, ILogger<WarehouseRepository> logger) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            barcode = barcode.Trim().ToUpperInvariant();
            if (barcode.Length is 0 or > 50)
                return Results.Problem("Enter up to 50 characters of a local label LOT.", statusCode: 400);

            try
            {
                return Results.Ok(warehouse.SearchLocalLabels(barcode));
            }
            catch (SqlException ex)
            {
                logger.LogError(ex, "Could not search local labels for reprint");
                return Results.Problem("Local label search is unavailable.", statusCode: 503);
            }
        });

        labels.MapGet("/reprint", (HttpContext context, string barcode, ILogger<WarehouseRepository> logger) =>
        {
            if (context.GetSession() is null) return Results.Unauthorized();
            barcode = barcode.Trim().ToUpperInvariant();
            if (barcode.Length > 50 || !barcode.StartsWith("UIT-LOCAL-", StringComparison.Ordinal))
                return Results.Problem("Scan or enter a local label LOT starting with UIT-LOCAL-.", statusCode: 400);

            try
            {
                var label = warehouse.FindLocalLabel(barcode);
                return label is null
                    ? Results.Problem("No local label was found for this LOT.", statusCode: 404)
                    : Results.Ok(label);
            }
            catch (SqlException ex)
            {
                logger.LogError(ex, "Could not look up a local label for reprint");
                return Results.Problem("Local label lookup is unavailable.", statusCode: 503);
            }
        });

        labels.MapPost("", (HttpContext context, LocalLabelRequest request, ILogger<WarehouseRepository> logger) =>
            Issue(context, request, logger, batch: false));
        labels.MapPost("/batch", (HttpContext context, LocalLabelRequest request, ILogger<WarehouseRepository> logger) =>
            Issue(context, request, logger, batch: true));

        async Task<IResult> Issue(HttpContext context, LocalLabelRequest request, ILogger<WarehouseRepository> logger, bool batch)
        {
            if (context.GetSession() is null) return Results.Unauthorized();

            var labelCount = batch ? request.LabelCount : 1;
            if (labelCount is < 1 or > LocalLabelRequest.MaxLabelCount)
                return Results.Problem($"Enter a label count from 1 to {LocalLabelRequest.MaxLabelCount}.", statusCode: 400);

            var partNo = request.PartNo?.Trim();
            var vendorId = request.VendorId?.Trim();
            if (partNo is not { Length: > 0 and <= 20 } || vendorId is not { Length: > 0 and <= 20 })
                return Results.Problem("Select a part and a vendor.", statusCode: 400);

            try
            {
                var part = master.ListItems(partNo).FirstOrDefault(part => CanReceive(part)
                    && part.ItemNo.Equals(partNo, StringComparison.OrdinalIgnoreCase));
                var vendor = master.ListVendors(vendorId).FirstOrDefault(vendor => vendor.ActiveFlag
                    && vendor.VendorID.Equals(vendorId, StringComparison.OrdinalIgnoreCase));
                if (part?.DefaultUOM is not { } stockUnit || vendor is null)
                    return Results.Problem("Select an active warehouse part and vendor.", statusCode: 400);

                var units = new UomConversion(master.ListUoms(includeRetired: true));
                var unit = DisplayUnit(units, part)!;
                if (!unit.Equals(request.Unit?.Trim(), StringComparison.OrdinalIgnoreCase))
                    return Results.Problem("The part unit changed. Reopen Local Label Print and select the part again.", statusCode: 409);
                if (!TryStockQuantity(request.Quantity, units.Factor(unit, stockUnit), out var stockQty))
                    return Results.Problem("Enter a positive quantity with up to three decimal places.", statusCode: 400);

                var numbers = await warehouse.IssueLocalLabelsAsync(part.ItemNo, vendor.VendorID, request.Quantity, unit, stockQty, stockUnit, labelCount);
                var issued = numbers.Select(number => new LocalLabelIssued(number.Barcode, number.IssuedOn, part.ItemNo,
                    VendorName(vendor), request.Quantity, unit)).ToArray();
                return batch ? Results.Ok(issued) : Results.Ok(issued[0]);
            }
            catch (SqlException ex)
            {
                logger.LogError(ex, "Could not issue a local label");
                return Results.Problem("Local label issuance is unavailable.", statusCode: 503);
            }
        }
    }

    private static bool CanReceive(MasterDataRepository.ItemRow part) => part.ActiveFlag
        && !string.Equals(part.ItemType?.Trim(), "ASSY", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrWhiteSpace(part.DefaultUOM);

    private static string? DisplayUnit(UomConversion units, MasterDataRepository.ItemRow part)
        => units.Operational(part.DefaultUOM, part.OperUOM);

    private static string VendorName(MasterDataRepository.VendorRow vendor)
        => string.IsNullOrWhiteSpace(vendor.VendorName) ? vendor.VendorID : vendor.VendorName;

    internal static bool TryStockQuantity(decimal quantity, decimal factor, out decimal stockQty)
    {
        const decimal upperBound = 1_000_000_000_000_000m; // decimal(21,6)
        stockQty = 0;
        if (quantity <= 0 || quantity >= upperBound || decimal.Round(quantity, 3) != quantity
            || factor <= 0 || factor >= upperBound / quantity) return false;
        stockQty = quantity * factor;
        return stockQty > 0 && stockQty < upperBound && decimal.Round(stockQty, 6) == stockQty;
    }
}
