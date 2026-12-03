using AMES.Contracts.Dto;
using AMES.Web.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class DeliveryProgressRowsTests
{
    static SupplierDeliveryLineDto Line(int id,decimal received)=>new(id,"DN","PO","PART","Part","EA",10,received,true,
        [new($"UIT-{id}-1","SHU",5,received>=5,new DateTime(2026,12,2,10,20,31)),new($"UIT-{id}-2","SHU",5,received>=10,received>=10?new DateTime(2026,12,2,10,22,53):null)]){VendorLotNo="LOT-SUP"};
    static SupplierDeliveryProgressDto Note(params SupplierDeliveryLineDto[] lines)=>new("DLN","V1","Supplier",new(2026,12,2),new(2026,12,1),[..lines]);

    [Fact]
    public void Fifty_row_batches_filter_and_sort_the_entire_result_without_gaps()
    {
        var notes=Enumerable.Range(1,123).Select(id=>Note(Line(id,id%2==0?5:0)) with
            {Number=$"DLN-{id:000}",VendorId=id%3==0?"V2":"V1"});
        var all=DeliveryProgressRows.Summaries(notes);
        var sorted=DeliveryProgressRows.Filter(all,"","","Note.Number",true);
        var first=DeliveryProgressRows.Batch(sorted,0);
        var second=DeliveryProgressRows.Batch(sorted,first.Count);
        var last=DeliveryProgressRows.Batch(sorted,first.Count+second.Count);
        Assert.Equal(50,first.Count);Assert.Equal(50,second.Count);Assert.Equal(23,last.Count);
        Assert.Equal("DLN-123",first[0].Note.Number);Assert.Equal("DLN-073",second[0].Note.Number);
        Assert.Equal(sorted.Select(r=>r.Key),first.Concat(second).Concat(last).Select(r=>r.Key));
        Assert.Empty(DeliveryProgressRows.Batch(sorted,123));
        var filtered=DeliveryProgressRows.Filter(all,"PartiallyReceived","v2","Note.Number");
        Assert.Equal(20,filtered.Count);
        Assert.All(filtered,r=>{Assert.Equal("V2",r.Note.VendorId);Assert.Equal("PartiallyReceived",r.Status);});
        Assert.Empty(DeliveryProgressRows.Filter(all,"","missing"));
        Assert.Equal(123,DeliveryProgressRows.Filter(all,"","").Count);
    }
    [Fact]
    public void Summaries_keep_each_delivery_line_separate_and_use_its_own_progress()
    {
        var rows=DeliveryProgressRows.Summaries([Note(Line(10,5),Line(11,0),Line(12,10))]);
        Assert.Equal(new[]{1,2,3},rows.Select(r=>r.Sequence));
        Assert.Equal(new[]{"PartiallyReceived","Shipped","Received"},rows.Select(r=>r.Status));
        Assert.Equal(3,rows.Select(r=>r.Key).Distinct().Count());
        Assert.Equal(2,rows[0].UnitItems);Assert.Equal(1,rows[0].ReceivedItems);
        Assert.Equal("scm-partial-row",DeliveryProgressRows.RowClass(rows[0].Status));
        Assert.Null(rows[0].ReceivedAt);Assert.Equal(new DateTime(2026,12,2,10,22,53),rows[2].ReceivedAt);
    }
    [Fact]
    public void Selected_line_details_preserve_barcode_lot_time_and_individual_receipt_states()
    {
        var summary=DeliveryProgressRows.Summaries([Note(Line(10,5),Line(11,0))])[0];
        var items=DeliveryProgressRows.UnitItems(summary);
        Assert.Equal(2,items.Count);Assert.All(items,r=>Assert.Equal(10,r.Line.Id));
        Assert.Equal(new[]{"Received","Shipped"},items.Select(r=>r.Status));
        Assert.Equal("UIT-10-1",items[0].Item.Barcode);Assert.Equal("LOT-SUP",items[0].Line.VendorLotNo);
        Assert.Equal(new DateTime(2026,12,2),items[0].ReceivedDate);Assert.Equal(new TimeSpan(10,20,31),items[0].ReceivedTime);
        Assert.Equal("scm-received-row",DeliveryProgressRows.RowClass(items[0].Status));
    }
    [Fact]
    public void Cancellation_overrides_received_counts_and_missing_labels_are_not_invented()
    {
        var cancelled=DeliveryProgressRows.Summaries([Note(Line(10,10) with{Cancelled=true})])[0];
        Assert.Equal("Cancelled",cancelled.Status);Assert.Null(cancelled.ReceivedAt);
        Assert.All(DeliveryProgressRows.UnitItems(cancelled),r=>Assert.Equal("Cancelled",r.Status));
        Assert.Equal("scm-cancelled-row",DeliveryProgressRows.RowClass(cancelled.Status));
        var legacy=DeliveryProgressRows.Summaries([Note(Line(11,5) with{Items=[]})])[0];
        Assert.Equal(0,legacy.UnitItems);var item=Assert.Single(DeliveryProgressRows.UnitItems(legacy));
        Assert.Equal("",item.Item.Barcode);Assert.Equal(10,item.Item.Quantity);Assert.Equal("PartiallyReceived",item.Status);
        Assert.Empty(DeliveryProgressRows.Summaries([]));
    }
}
