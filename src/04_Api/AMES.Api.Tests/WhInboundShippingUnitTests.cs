using System.Runtime.CompilerServices;
using Xunit;

namespace AMES.Api.Tests;

public sealed class WhInboundShippingUnitTests
{
    [Fact]
    public void Document_lookup_accepts_current_and_legacy_shipping_unit_numbers()
    {
        var api = Read("src/04_Api/AMES.Api/Endpoints/WhEndpoints.cs");
        var start = api.IndexOf("private static InboundDocumentResult ExecuteInboundDocument(", StringComparison.Ordinal);
        var end = api.IndexOf("using var conn = factory.OpenConnection();", start, StringComparison.Ordinal);
        var lookup = api[start..end];
        Assert.Contains("StartsWith(\"SHU-\", StringComparison.OrdinalIgnoreCase)", lookup);
        Assert.Contains("|| barcode.Trim().StartsWith(\"CASE-\", StringComparison.OrdinalIgnoreCase)", lookup);
        Assert.Contains("GetDeliveryCase(barcode.Trim()) is { } package", lookup);
        Assert.Contains("if (!package.ReadyToReceive)", lookup);
        Assert.Contains("IsPortalCase: true", lookup);
        Assert.Contains("ApplyCaseReceivePolicy(factory, caseBoxes)", lookup);
    }

    [Fact]
    public void Non_scan_items_are_ready_for_one_atomic_shipping_unit_receipt()
    {
        var page = Page();
        Assert.Contains("IsBoxScanned(box) || (IsCaseDocument && !box.ScanRequired)", page);
        Assert.Contains("_documentBoxes.Count > 0", page);
        Assert.Contains("DisplayScannedBoxes >= _document.TotalBoxes", page);
        Assert.Contains("All remaining unit items are ready. Tap Receive to receive this document.", page);
        Assert.Contains("Api.WhReceiveCaseAsync(_mode, _document!.DocumentBarcode, _pendingDocumentBoxes, _document.IsDeliveryNote, confirmUnscanned)", page);
        Assert.Contains("_documentBoxes.Where(b => !IsBoxReady(b))", page);

        var repository = Read("src/02_Data/AMES.Data/Repositories/ScmDeliveryCases.cs");
        var start = repository.IndexOf("public int ReceiveDeliveryCase(", StringComparison.Ordinal);
        var end = repository.IndexOf("public static void LinkReceivedCase(", start, StringComparison.Ordinal);
        var receipt = repository[start..end];
        Assert.Contains("using var tx=c.BeginTransaction()", receipt);
        Assert.Contains("ISNULL(i.ScanRequired,1)", receipt);
        Assert.Contains("if (r.GetBoolean(1) && !scanned.Contains(barcode))", receipt);
        Assert.Contains("if (!confirmUnscanned)", receipt);
        Assert.Contains("skipped++;", receipt);
        Assert.Contains("d.Status NOT IN('Shipped','Received')", receipt);
        Assert.Contains("tx.Commit();return boxes.Count;", receipt);
    }

    [Fact]
    public void Inbound_header_has_no_deliveries_shortcut_and_labels_the_shipping_unit()
    {
        var page = Page();
        var header = page[..page.IndexOf("<div class=\"pda-bd", StringComparison.Ordinal)];
        Assert.DoesNotContain("DELIVERIES", header);
        Assert.DoesNotContain("/wh/01", header);
        Assert.Contains("IsCaseDocument ? \"SHIPPING UNIT\" : \"DELIVERY NOTE\"", page);
    }

    [Fact]
    public void Delivery_note_kind_survives_the_API_to_PDA_contract()
    {
        var response=new AMES.Api.Endpoints.WhEndpoints.InboundDocumentRow("LOCAL",1,"DLN-1","DLN-1","V1","Vendor",
            null,null,null,null,null,null,null,3,1,"N",IsDeliveryNote:true);
        var options=new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var client=System.Text.Json.JsonSerializer.Deserialize<AMES.Pda.Services.PdaApi.InboundDocumentRow>(
            System.Text.Json.JsonSerializer.Serialize(response,options),options)!;
        Assert.True(client.IsDeliveryNote);
        Assert.False(client.IsPortalCase);
        Assert.Equal(3,client.TotalBoxes);
    }

    [Fact]
    public void Shipping_unit_number_survives_the_box_contract_and_legacy_payloads()
    {
        var options=new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var box=new AMES.Api.Endpoints.WhEndpoints.InboundDocumentBoxRow("PART","UIT-1","LOT",10,"EA","N",ShippingUnitNo:"SHU-1");
        var client=System.Text.Json.JsonSerializer.Deserialize<AMES.Pda.Services.PdaApi.InboundDocumentBoxRow>(
            System.Text.Json.JsonSerializer.Serialize(box,options),options)!;
        Assert.Equal("SHU-1",client.ShippingUnitNo);
        var legacy=System.Text.Json.JsonSerializer.Deserialize<AMES.Pda.Services.PdaApi.InboundDocumentBoxRow>(
            """{"partNo":"PART","boxBarcode":"UIT-1","qty":10} """,options)!;
        Assert.Null(legacy.ShippingUnitNo);
    }

    [Fact]
    public void Delivery_sections_keep_the_same_part_in_different_shipping_units_separate()
    {
        AMES.Pda.Services.PdaApi.InboundDocumentLineRow[] lines=[new("PART","Part name",3,1,60,10,50,"EA","N")];
        AMES.Pda.Services.PdaApi.InboundDocumentBoxRow[] boxes=
        [new("PART","UIT-1",null,10,"EA","Y",ShippingUnitNo:"SHU-1"),
         new("PART","UIT-2",null,20,"EA","N",ShippingUnitNo:"SHU-1"),
         new("PART","UIT-3",null,30,"EA","N",ShippingUnitNo:"SHU-2")];
        var sections=AMES.Pda.Services.InboundDocumentSections.Build(true,lines,boxes);
        Assert.Equal(2,sections.Count);
        var first=Assert.Single(sections,unit=>unit.ShippingUnitNo=="SHU-1");
        Assert.Equal(2,first.Boxes.Count);
        Assert.Equal(30,Assert.Single(first.Lines).DeliveredQty);
        Assert.Equal(10,Assert.Single(first.Lines).ReceivedQty);
        Assert.Equal(20,Assert.Single(first.Lines).RemainingQty);
        var second=Assert.Single(sections,unit=>unit.ShippingUnitNo=="SHU-2");
        Assert.Equal(30,Assert.Single(second.Lines).RemainingQty);
        var singleUnit=Assert.Single(AMES.Pda.Services.InboundDocumentSections.Build(false,lines,boxes));
        Assert.Same(lines,singleUnit.Lines);
        Assert.Same(boxes,singleUnit.Boxes);
    }

    [Theory]
    [InlineData("SHU-1", false, false)]
    [InlineData("SHU-1", false, true)]
    [InlineData("DLN-1", true, false)]
    [InlineData("DLN-1", true, true)]
    public async Task Receipt_sends_explicit_unscanned_confirmation_only_when_requested(string barcode,bool isNote,bool confirmed)
    {
        using var handler=new ReceiptHandler();
        using var http=new HttpClient(handler){BaseAddress=new Uri("http://localhost")};
        var auth=new AMES.Pda.Services.AuthState();
        var api=new AMES.Pda.Services.WarehouseApi(http,auth,new AMES.Pda.Services.SparePartsApi(http,auth),new AMES.Pda.Services.FinishedGoodsApi(http,auth));
        var result=confirmed
            ? await api.WhReceiveCaseAsync("LOCAL",barcode,["UIT-1"],isNote,confirmUnscanned:true)
            : await api.WhReceiveCaseAsync("LOCAL",barcode,["UIT-1"],isNote);
        Assert.True(result.Success);
        var request=handler.Request!;
        Assert.Equal(barcode,request.Barcode);
        Assert.Equal(isNote,request.IsDeliveryNote);
        Assert.Equal(confirmed,request.ConfirmUnscanned);
        Assert.Equal("UIT-1",Assert.Single(request.ScannedBoxes!));
    }

    [Fact]
    public void Legacy_receipt_payload_does_not_bypass_the_scan_check()
    {
        var request=System.Text.Json.JsonSerializer.Deserialize<AMES.Api.Endpoints.WhEndpoints.InboundCaseReceiveReq>(
            """{"mode":"LOCAL","barcode":"SHU-1"}""",
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.False(request.ConfirmUnscanned);
    }

    sealed class ReceiptHandler:HttpMessageHandler
    {
        public AMES.Api.Endpoints.WhEndpoints.InboundCaseReceiveReq? Request {get;private set;}
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Assert.Equal("/api/wh/inbound/receive-document",request.RequestUri!.AbsolutePath);
            Request=System.Text.Json.JsonSerializer.Deserialize<AMES.Api.Endpoints.WhEndpoints.InboundCaseReceiveReq>(
                await request.Content!.ReadAsStringAsync(cancellationToken),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return new(System.Net.HttpStatusCode.OK){Content=System.Net.Http.Json.JsonContent.Create(new {Success=true,Message="Received"})};
        }
    }

    static string Page() => Read("src/05_Pda/AMES.Pda/Components/Pages/Wh/Wh02PdaInbound.razor");
    static string Read(string path, [CallerFilePath] string source = "")
        => File.ReadAllText(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../..", path)));
}
