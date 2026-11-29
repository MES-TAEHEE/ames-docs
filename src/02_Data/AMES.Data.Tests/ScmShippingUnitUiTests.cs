using System.Xml.Linq;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ScmShippingUnitUiTests
{
    [Fact]
    public void Note_creation_ships_inside_the_existing_transaction_without_a_second_portal_action()
    {
        var groups=Read("src/02_Data/AMES.Data/Repositories/ScmDeliveryCases.cs");
        Assert.Contains("caseBatch:true,shipImmediately:true",groups);
        Assert.Contains("looseItems:loose,shipImmediately:true",groups);
        Assert.Contains("IssueDeliveryNote(c,tx,deliveries,userId,actor)",groups);
        var registration=Read("src/02_Data/AMES.Data/Repositories/ScmDeliveries.cs");
        Assert.Contains("DECLARE @Now datetime2=SYSDATETIME()",registration);
        Assert.Contains("CASE WHEN @Ship=1 THEN 'Shipped' ELSE 'Registered' END",registration);
        Assert.Contains("CASE WHEN @Ship=1 THEN CONVERT(date,@Now) END,CASE WHEN @Ship=1 THEN @Now END",registration);
        Assert.Contains("CASE WHEN @Ship=1 THEN @Actor END,CASE WHEN @Ship=1 THEN @User END",registration);
        var page=Read("src/06_Web/AMES.Web/Components/Shared/ScmPreview.razor");
        foreach(var removed in new[]{"StartShipping","_shipmentNote","ConfirmSupplierShipment","ScmDateShip","SCM.Preview.Col.ShipmentAction"})
            Assert.DoesNotContain(removed,page);
    }

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../../.."));
    private static string Read(string path) => File.ReadAllText(Path.Combine(Root(), path));

    [Fact]
    public void Creation_has_one_group_action_and_preserves_quantity_and_destination_checks()
    {
        var page = Read("src/06_Web/AMES.Web/Components/Pages/Portal/DeliveryCases.razor");
        Assert.Contains("Click=\"AddShippingUnit\"", page);
        foreach (var removed in new[] { "Portal.Create.AddBox", "Portal.Create.AddPart", "_editingKind", "LooseDraft", "_loose", "KindLabel" })
            Assert.DoesNotContain(removed, page);
        Assert.Contains("var completed=_draft.Where(b=>b.Selected).ToList();_draftCases=[.._draftCases,completed]", page);
        Assert.Contains("row.Part.PackingQty", page);
        Assert.Contains("row.Part.Issue.Length==0", page);
        Assert.Contains("p.Quantity<=Available(p)", page);
        Assert.Contains("first.Vendor==order.Vendor && first.Destination==order.Destination", page);
        Assert.Contains("Scm.CreateDeliveryNoteFromDraftCases(cases,date,_user,_actor)", page);
        Assert.Contains("_draftCases.SelectMany(c=>c)", page);
        Assert.Contains(">1000", page);
        Assert.Contains("data-no-busy", page);
    }

    [Fact]
    public void Unit_item_label_follows_supplier_sample_without_changing_scan_values()
    {
        var page=Read("src/06_Web/AMES.Web/Components/Shared/BoxLabelSheet.razor");
        Assert.Contains(">@b.VendorName</strong>",page);
        Assert.Contains("<small>FIFO</small><strong>@LabelDate(b.ProductionDate)</strong>",page);
        Assert.Contains("<small>Lot No</small><strong>@b.VendorLotNo</strong>",page);
        Assert.Contains("@QuantityText(b.Quantity,b.Unit)",page);
        Assert.Contains("@b.Sequence / @b.BoxCount",page);
        Assert.Contains("readonly DateTime _printedAt=DbClock.Now",page);
        Assert.True(page.IndexOf("class=\"part-barcode\"",StringComparison.Ordinal)>page.IndexOf("class=\"label-details\"",StringComparison.Ordinal));
        Assert.Contains("<Code128Barcode Value=\"@b.Number\"",page);
        Assert.Contains("<Code128Barcode Value=\"@b.Item\"",page);
        Assert.Contains("Boxes.Chunk(3)",page);
    }

    [Fact]
    public void Print_keeps_group_and_child_barcode_paths_with_shipping_unit_labels()
    {
        var label = Read("src/06_Web/AMES.Web/Components/Pages/Portal/CaseLabel.razor");
        Assert.Contains("SHIPPING UNIT (SHU)", label);
        Assert.DoesNotContain("<strong>PALLET</strong>", label);
        Assert.Contains("<Code128Barcode Value=\"@_case.Number\"", label);
        Assert.Contains("Scm.GetDeliveryCase(Number, id)", label);
        Assert.Contains("<DeliveryNoteDocument", Read("src/06_Web/AMES.Web/Components/Pages/Portal/DeliveryNote.razor"));
        Assert.Contains("SHIPPING UNITS", Read("src/06_Web/AMES.Web/Components/Shared/DeliveryNoteDocument.razor"));
        var preview = Read("src/06_Web/AMES.Web/Components/Shared/ScmPreview.razor");
        Assert.Contains("OpenCasePreview(item.Number)", preview);
        Assert.Contains("Pages.Portal.DeliveryBoxes", preview);
        Assert.Contains("SCM.Preview.Print.BoxBarcode", preview);
        var childLabel = Read("src/06_Web/AMES.Web/Components/Shared/BoxLabelSheet.razor");
        Assert.Contains("UNIT ITEM (UIT)", childLabel);
        Assert.Contains("<Code128Barcode Value=\"@b.Number\"", childLabel);
        Assert.DoesNotContain("StartsWith(\"PT-\"", childLabel);
        Assert.DoesNotContain("\"BOX\"", childLabel);
        Assert.Contains("Unit Items</th>", Read("src/06_Web/AMES.Web/Components/Shared/DeliveryNoteDocument.razor"));
    }

    [Fact]
    public void Internal_purchase_and_delivery_lists_use_three_days_while_portal_keeps_its_period()
    {
        var page = Read("src/06_Web/AMES.Web/Components/Shared/ScmPreview.razor");
        Assert.Contains("DateTime? _from = DbClock.Today.AddMonths(-1), _to = DbClock.Today.AddMonths(1);", page);
        Assert.Contains("_from = IsInternalOrder ? DbClock.Today.AddDays(-1) : DbClock.Today.AddMonths(-1);", page);
        var progress=Read("src/06_Web/AMES.Web/Components/Pages/Scm/DeliveryProgress.razor");
        Assert.Contains("_from=DbClock.Today.AddDays(-1),_to=DbClock.Today.AddDays(1)",progress);
        Assert.DoesNotContain("_from = _to = null", page);
        // Clearing either bound must still permit a user-selected wider range.
        Assert.Contains("(!_from.HasValue || o.Due >= _from) && (!_to.HasValue || o.Due <= _to)", page);
        foreach (var path in new[] { "Scm/PurchaseOrders", "Portal/Orders", "Portal/DueOrders", "Portal/Deliveries" })
            Assert.Contains("<ScmPreview", Read("src/06_Web/AMES.Web/Components/Pages/" + path + ".razor"));
        Assert.Contains("NavigateTo(\"/scm/purchase-orders\",replace:true)",Read("src/06_Web/AMES.Web/Components/Pages/Scm/OrderProgress.razor"));
    }

    [Fact]
    public void New_barcodes_use_shu_and_uit_without_replacing_saved_labels()
    {
        var groups = Read("src/02_Data/AMES.Data/Repositories/ScmDeliveryCases.cs");
        var items = Read("src/02_Data/AMES.Data/Repositories/ScmDeliveryBoxes.cs");
        Assert.Contains("CONCAT('SHU-'", groups);
        Assert.Contains("NEXT VALUE FOR dbo.SCM_CaseNumberSequence", groups);
        Assert.Contains("$\"UIT-{vendor}-{date:yyyyMMdd}", groups);
        Assert.Contains("$\"UIT-{vendor}-{numberDate.ToString", items);
        Assert.Contains("$\"UIT-{vendor}-{day:yyyyMMdd}", items);
        Assert.Contains("WITH(UPDLOCK,HOLDLOCK)", items);
        Assert.Contains("if(l.SavedQty==l.Qty && l.Count>0)continue;", items);
        Assert.DoesNotContain("CONCAT('CASE-'", groups);
        Assert.DoesNotContain("$\"BX-", groups + items);
    }

    [Theory]
    [InlineData("SharedResources.resx")]
    [InlineData("SharedResources.en.resx")]
    [InlineData("SharedResources.ko.resx")]
    [InlineData("SharedResources.es.resx")]
    public void Group_name_is_consistent_and_review_format_has_only_used_arguments(string file)
    {
        var xml = XDocument.Parse(Read("src/06_Web/AMES.Web/Resources/" + file));
        var values = xml.Root!.Elements("data").ToDictionary(x => x.Attribute("name")!.Value, x => x.Element("value")!.Value);
        var korean=file is "SharedResources.ko.resx" or "SharedResources.resx";
        Assert.Equal(korean ? "출하 묶음" : "Shipping Unit", values["SCM.Preview.Lbl.Case"]);
        Assert.Equal("Unit Item Barcode", values["SCM.Preview.Print.BoxBarcode"]);
        Assert.Equal("Unit Item Barcode Printing", values["Portal.Text.BoxBarcodePrinting"]);
        Assert.Equal("Unit Item Labels", values["Portal.Text.BoxLabels"]);
        Assert.Equal("Unit Items", values["Portal.Boxes.Title"]);
        Assert.Equal("Unit Item Barcode", values["Portal.Boxes.Col.Barcode"]);
        Assert.Equal(korean ? "단위 품목" : "Unit Item", values["Portal.Create.Box"]);
        Assert.Equal(korean ? "단위 품목" : "Unit Items", values["Portal.Create.Col.BoxesParts"]);
        Assert.Equal(korean ? "필요 단위 품목 수" : "Unit Items Needed", values["Portal.Create.Col.BoxesNeeded"]);
        Assert.Equal(korean ? "단위 품목 선택" : "Select Unit Items", values["Portal.Create.Step2.Boxes"]);
        Assert.Contains(korean ? "출하 묶음" : "Shipping Unit", values["Portal.Create.AddCase"]);
        if(korean)
            foreach(var text in values.Where(p=>p.Key.StartsWith("Portal.Create.")).Select(p=>p.Value))
                Assert.DoesNotMatch(@"Shipping Units?|Unit Items?|Select Unit Items",text);
        Assert.Contains("{0}", values["Portal.Create.ReviewFmt"]);
        Assert.Contains("{1}", values["Portal.Create.ReviewFmt"]);
        Assert.DoesNotContain("{2}", values["Portal.Create.ReviewFmt"]);
        Assert.Equal("{0}", System.Text.RegularExpressions.Regex.Match(values["Portal.ShippingUnit.ContentsCount"], @"\{\d+\}").Value);
    }
}
