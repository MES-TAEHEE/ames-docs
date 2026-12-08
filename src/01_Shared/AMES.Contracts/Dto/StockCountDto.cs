namespace AMES.Contracts.Dto;

public sealed record StockCountRow(string LotNo, string PartNo, string PartName, string? Location,
    decimal Qty, string Unit, string ItemType, DateTime? LastScannedAt, string? ScannedBy);

public sealed record StockCountRequest(string Barcode);

public sealed record StockCountAdjustment(string Barcode, decimal Quantity, string ReasonCode, string? Note,
    decimal ExpectedQty, string? ExpectedLocation);
