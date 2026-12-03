namespace AMES.Contracts.Dto;

public sealed record InboundArrivalDto(string Number, string VendorName, DateTime? ArrivedAt);

public sealed record SupplierDeliveryProgressDto(string Number, string VendorId, string VendorName,
    DateTime DeliveryDate, DateTime? ShipDate, List<SupplierDeliveryLineDto> Lines)
{
    public bool Cancelled => Lines.Count > 0 && Lines.All(l => l.Cancelled);
    public bool Complete => !Cancelled && Lines.Any(l => !l.Cancelled) && Lines.Where(l => !l.Cancelled).All(l => l.Remaining == 0);
    public string Status => Cancelled ? "Cancelled" : Complete ? "Received" : Lines.Any(l => !l.Cancelled && l.Received > 0) ? "PartiallyReceived"
        : Lines.Where(l => !l.Cancelled).All(l => l.Shipped) ? "OnTheWay" : "Registered";
    public DateTime? ReceivedAt => Complete ? Lines.Where(l => !l.Cancelled).SelectMany(l => l.Items).Where(i => i.Received).Max(i => i.ReceivedAt) : null;
    public DateTime? OrderDate { get; init; }
    public DateTime? DueDate { get; init; }
    public DateTime? ArrivedAt { get; init; }
    public string? ArrivedBy { get; init; }
    public DateTime? ConfirmedAt { get; init; }
    public string? ConfirmedBy { get; init; }
    public long ReceiptVersion { get; init; }
    public bool NeedsReceipt => ArrivedAt.HasValue && (!Complete || ReceivedItems != UnitItems);
    public bool CanConfirmReceipt => ArrivedAt.HasValue && !NeedsReceipt && UnitItems > 0 && !ConfirmedAt.HasValue;
    public string TrackingStatus => ConfirmedAt.HasValue ? "Confirmed"
        : CanConfirmReceipt ? "Ready"
        : Lines.Any(l => l.Received > 0) ? "Partial" : "Arrived";
    public int UnitItems => Lines.Sum(l => l.Items.Count);
    public int ReceivedItems => Lines.Sum(l => l.Items.Count(i => i.Received));
}

public sealed record SupplierDeliveryLineDto(int Id, string DeliveryNumber, string OrderNumber,
    string PartNo, string PartName, string Unit, decimal Quantity, decimal Received, bool Shipped,
    List<SupplierDeliveryItemDto> Items, bool Cancelled = false)
{
    public string VendorLotNo {get;init;}="";
    public decimal Remaining => Math.Max(0, Quantity - Received);
}

public sealed record SupplierDeliveryItemDto(string Barcode, string? ShippingUnitNo, decimal Quantity, bool Received, DateTime? ReceivedAt = null);
