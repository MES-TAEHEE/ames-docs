namespace AMES.Contracts.Dto;

public enum PdaQcView { Rework, Inventory, Status }
public enum PdaQcFilter { All, Registered, Reworked, Scrapped, ReworkedTwice, Overdue, Processed, Passed }
public enum PdaQcAction { CompleteRework, Scrap, Pass, SendToRework }

public sealed record PdaQcLot(int DefectId, string LotNo, string PartNo, string? PartName, string ItemType,
    string? ProcessCode, string? LineId, string? Issue, string? Reason, DateTime? DetectedAt,
    string? RegisteredBy, string? Disposition, string? DispositionBy, DateTime? DispositionAt,
    string? LocationNo, int ReworkCount, bool IsOverdue, bool AwaitingLocation, bool HasPhotos,
    string? CauseCode, string? CorrectiveAction, int? DefectQty, string? DefectLocationNo, bool ReworkRequested)
{
    public bool IsPending => string.IsNullOrEmpty(Disposition);
    public bool CanSetDefectLocation => IsPending && !ReworkRequested || Disposition == "SCRAPPED";
    public bool CanMoveAfterDisposition => Disposition == "SCRAPPED" || AwaitingLocation;
    public bool NeedsNormalLocation => Disposition is "REWORKED" or "PASSED";
}

public sealed record PdaQcPage(IReadOnlyList<PdaQcLot> Lots, int? NextBefore);
public sealed record PdaQcReworkOptions(bool CanScrap, IReadOnlyList<DefectCauseDto> Causes);
public sealed record PdaQcDecision(string LotNo, PdaQcAction? Action = null, string? CauseCode = null, string? Note = null, bool? Scrap = null);
public sealed record PdaQcLocationRequest(string LotNo, string? Disposition, string? LocationNo, bool InitialPlacement = false);
