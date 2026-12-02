using AMES.Data.Repositories;

namespace AMES.Web.Services;

/// <summary>Portal display shares the application UOM cache; numeric editors use a fixed format.</summary>
public sealed class PortalQuantityFormat(UomFormat units,MasterDataRepository md)
{
    PortalResinUnits? _resin;
    PortalResinUnits Resin=>_resin??=new(md.ListResinItemNos());
    public decimal Factor(string item,string unit)=>Resin.Factor(item,unit);
    public string Unit(string item,string unit)=>Resin.Unit(item,unit);
    public decimal Display(string item,decimal qty,string unit)=>qty*Factor(item,unit);
    public decimal Stored(string item,decimal qty,string unit)=>qty/Factor(item,unit);
    public ScmRepository.CasePart ForDisplay(ScmRepository.CasePart part)
    {
        var f=Factor(part.Item,part.Unit);
        return part with{Unit=Unit(part.Item,part.Unit),PackingQty=part.PackingQty*f,Available=part.Available*f,
            Ordered=part.Ordered*f,Received=part.Received*f,PendingDelivery=part.PendingDelivery*f,Prepared=part.Prepared*f};
    }
    public ScmRepository.DeliveryBox ForDisplay(ScmRepository.DeliveryBox box)=>box with
        {Unit=Unit(box.Item,box.Unit),Quantity=Display(box.Item,box.Quantity,box.Unit),PackingQty=Display(box.Item,box.PackingQty,box.Unit)};
    public ScmRepository.DeliveryCase ForDisplay(ScmRepository.DeliveryCase unit)=>unit with
        {Boxes=unit.Boxes.Select(b=>b with{Unit=Unit(b.Item,b.Unit),Quantity=Display(b.Item,b.Quantity,b.Unit),PackingQty=Display(b.Item,b.PackingQty,b.Unit)}).ToList()};
    public ScmRepository.DeliveryNote ForDisplay(ScmRepository.DeliveryNote note)=>note with
        {Lines=note.Lines.Select(l=>l with{Unit=Unit(l.Item,l.Unit),Quantity=Display(l.Item,l.Quantity,l.Unit)}).ToList()};
    public DeliveryPrintBundle ForDisplay(DeliveryPrintBundle bundle)=>bundle with
        {Note=ForDisplay(bundle.Note),ShippingUnits=bundle.ShippingUnits.Select(ForDisplay).ToArray(),UnitItems=bundle.UnitItems.Select(ForDisplay).ToArray()};
    public ScmRepository.PackingQuantityRow ForDisplay(ScmRepository.PackingQuantityRow row)=>row with
        {Unit=Unit(row.ItemNo,row.Unit),PackingQty=row.PackingQty is {} qty?Display(row.ItemNo,qty,row.Unit):null};
    public string WithUnit(string item,decimal quantity,string unit)
        => $"{Text(Display(item,quantity,unit),Unit(item,unit))} {units.Sym(Unit(item,unit))}".TrimEnd();

    public ScmRepository.PortalReceiptLine ForDisplay(ScmRepository.PortalReceiptLine row)=>row with
        {Unit=Unit(row.Item,row.Unit),Quantity=Display(row.Item,row.Quantity,row.Unit),Received=Display(row.Item,row.Received,row.Unit)};

    public string Format(string? unit) => units.Digits(unit) is { } digits && digits <= 2 ? $"N{digits}" : "#,##0.00####";
    public string Text(decimal quantity, string? unit) => PortalResinUnits.IsKilogram(unit)
        ? decimal.Truncate(quantity).ToString("N0")
        : AMES.Contracts.Formatting.UomQty.Format(quantity, units.Digits(unit) is { } digits ? Math.Min(digits, 2) : null);
}
