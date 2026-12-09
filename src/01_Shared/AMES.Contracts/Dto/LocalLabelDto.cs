namespace AMES.Contracts.Dto;

public sealed record LocalLabelPart(string PartNo, string PartName, string Unit)
{
    public string Text => $"{PartNo} - {PartName}";
}

public sealed record LocalLabelVendor(string VendorId, string VendorName)
{
    public string Text => VendorName == VendorId ? VendorId : $"{VendorId} - {VendorName}";
}

public sealed record LocalLabelOptions(IReadOnlyList<LocalLabelPart> Parts, IReadOnlyList<LocalLabelVendor> Vendors);
public sealed record LocalLabelRequest(string PartNo, string VendorId, decimal Quantity, string Unit, int LabelCount = 1)
{
    public const int MaxLabelCount = 10;
}
public sealed record LocalLabelIssued(string Barcode, DateTime IssuedOn, string PartNo, string VendorName, decimal Quantity, string Unit)
{
    public const int SearchLimit = 50;
}
