using AMES.Contracts.Dto;

namespace AMES.Web.Services;

public static class DeliveryProgressRows
{
    public const int BatchSize=50;
    public sealed record SummaryRow(SupplierDeliveryProgressDto Note,SupplierDeliveryLineDto Line,int Sequence)
    {
        public string Key=>$"{Note.Number}:{Line.Id}";
        public string Status=>Note.Cancelled||Line.Cancelled?"Cancelled":Line.Remaining==0?"Received":Line.Received>0?"PartiallyReceived":"Shipped";
        public int UnitItems=>Line.Items.Count;
        public int ReceivedItems=>Line.Items.Count(i=>i.Received);
        public DateTime? ReceivedAt=>Status=="Received"?Line.Items.Where(i=>i.Received).Max(i=>i.ReceivedAt):null;
    }
    public sealed record UnitItemRow(SupplierDeliveryProgressDto Note,SupplierDeliveryLineDto Line,SupplierDeliveryItemDto Item)
    {
        public string Key=>$"{Line.Id}:{Item.Barcode}";
        public string Status=>Note.Cancelled||Line.Cancelled?"Cancelled":Item.Received?"Received":Line.Items.Count==0&&Line.Received>0?"PartiallyReceived":"Shipped";
        public DateTime? ReceivedDate=>Item.ReceivedAt?.Date;
        public TimeSpan? ReceivedTime=>Item.ReceivedAt?.TimeOfDay;
    }
    public static List<SummaryRow> Summaries(IEnumerable<SupplierDeliveryProgressDto> notes)=>notes
        .SelectMany(note=>note.Lines.Select((line,index)=>new SummaryRow(note,line,index+1))).ToList();
    public static List<SummaryRow> Filter(IEnumerable<SummaryRow> rows,string status,string supplier,string sortProperty="",bool descending=false)
    {
        var filtered=rows.Where(r=>(status.Length==0||r.Status==status)&&
            (supplier.Length==0||r.Note.VendorId.Equals(supplier,StringComparison.OrdinalIgnoreCase)));
        // Sort the whole result before taking a batch, so later rows cannot reorder earlier batches.
        if(sortProperty.Length>0)
        {
            Func<SummaryRow,object?> key=r=>sortProperty switch
            {
                "Note.VendorId"=>r.Note.VendorId,"Note.VendorName"=>r.Note.VendorName,"Note.Number"=>r.Note.Number,
                "Sequence"=>r.Sequence,"Note.ShipDate"=>r.Note.ShipDate,"Note.DeliveryDate"=>r.Note.DeliveryDate,
                "Line.PartNo"=>r.Line.PartNo,"Line.PartName"=>r.Line.PartName,"UnitItems"=>r.UnitItems,
                "ReceivedItems"=>r.ReceivedItems,"Line.Quantity"=>r.Line.Quantity,"Status"=>r.Status,
                "ReceivedAt"=>r.ReceivedAt,"Line.OrderNumber"=>r.Line.OrderNumber,_=>r.Key
            };
            filtered=descending?filtered.OrderByDescending(key):filtered.OrderBy(key);
        }
        return filtered.ToList();
    }
    public static List<SummaryRow> Batch(IReadOnlyList<SummaryRow> rows,int offset)=>rows.Skip(Math.Max(0,offset)).Take(BatchSize).ToList();
    public static List<UnitItemRow> UnitItems(SummaryRow selected)=>(selected.Line.Items.Count>0?selected.Line.Items:
        [new SupplierDeliveryItemDto("",null,selected.Line.Quantity,selected.Line.Received>=selected.Line.Quantity)])
        .Select(item=>new UnitItemRow(selected.Note,selected.Line,item)).ToList();
    public static string RowClass(string status)=>status switch
    {"Cancelled"=>"scm-cancelled-row","Received"=>"scm-received-row","PartiallyReceived"=>"scm-partial-row",_=>""};
}
