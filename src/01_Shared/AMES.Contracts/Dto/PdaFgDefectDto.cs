namespace AMES.Contracts.Dto;

public sealed record PdaFgDefectLot(string LotNo, string PartNo, string? PartName,
    decimal Qty, string? Unit, string? LocationNo, string? PalletNo,
    int LotId, string ProcessCode, string ConfirmStatus, int? DefectId = null,
    string? Reason = null, string? ItemType = null, string? LineId = null,
    DateTime? ProducedAt = null, string? ShiftCode = null);

public sealed record PdaFgDefectRequest(Guid RequestId, string LotNo, string PartNo,
    decimal ExpectedQty, string? ExpectedLocation, string? ExpectedPallet,
    string Reason, byte[] Photo, string PhotoType, IReadOnlyList<PdaFgDefectPhoto>? AdditionalPhotos = null);

public sealed record PdaFgDefectPhoto(byte[] Bytes, string ContentType)
{
    public const int MaxCount = 5;
    public const int MaxBytes = 3 * 1024 * 1024;
}

public sealed record PdaFgDefectAccess(bool CanRegister, int MaxPhotos = 1);

public sealed record PdaFgDefectResult(int DefectId, string LotNo, string Status);
