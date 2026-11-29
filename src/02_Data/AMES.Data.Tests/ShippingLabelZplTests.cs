using AMES.Data.Repositories;
using AMES.Web.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ShippingLabelZplTests
{
    [Theory]
    [InlineData(203,1015,609)]
    [InlineData(300,1500,900)]
    public void Zebra_box_labels_default_to_five_by_three_inches_and_two_copies(int dpi, int width, int height)
    {
        var zpl = ShippingLabelZpl.Build(new("UIT-1","UNIT ITEM (UIT)","Vendor ^XZ","PART-1","RESIN","0.1 kg","LOT 123"),dpi);
        Assert.Contains($"^PW{width}\n^LL{height}",zpl);
        Assert.Contains("^PQ2\n^XZ",zpl);
        Assert.Equal(1,zpl.Split("^XA").Length-1);
        Assert.Equal(1,zpl.Split("^XZ").Length-1);
        Assert.Contains("_55_49_54_2D_31",zpl);
        Assert.Contains("_50_41_52_54_2D_31",zpl);
        Assert.DoesNotContain("Vendor ^XZ",zpl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid\nbarcode")]
    [InlineData("with space")]
    public void Invalid_scan_values_are_rejected_before_printing(string barcode)
        => Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(new(barcode,"UIT","Vendor","","","","")));

    [Theory]
    [InlineData("UNIT ITEM (UIT)","UIT-LP-DAEHA-20261021-0010","21358G2-PIDHA",203,1)]
    [InlineData("UNIT ITEM (UIT)","UIT-LP-DAEHA-20261021-0010","21358G2-PIDHA",300,1)]
    public void Unit_item_uses_one_QR_with_only_its_original_scan_value(string kind,string barcode,string part,int dpi,int barcodeCount)
    {
        var layout=new CompactQrLabelLayout(dpi);
        var zpl=ShippingLabelZpl.Build(new(barcode,kind,"Vendor",part,"Resin","100 G","LOT 1"),dpi);
        Assert.DoesNotContain("^BC",zpl);
        Assert.Equal(barcodeCount,zpl.Split("^BQN").Length-1);
        var encoded=string.Concat(System.Text.Encoding.UTF8.GetBytes(barcode).Select(b=>$"_{b:X2}"));
        Assert.Contains($"^FH^FDLM,B{barcode.Length:D4}{encoded}^FS",zpl);
        Assert.InRange(layout.QrSideMm(barcode),1m,layout.QrLimitMm);
        Assert.True(layout.QrLeftMm(barcode)>0);
        Assert.True(layout.QrLeftMm(barcode)+layout.QrSideMm(barcode)<layout.TextLeftMm);
        Assert.Contains($"^FO{layout.QrX(barcode)},{layout.QrY(barcode)}^BQN",zpl);
    }

    [Theory]
    [InlineData("DELIVERY NOTE",1)]
    [InlineData("SHIPPING UNIT (SHU)",1)]
    [InlineData("SHU",1)]
    [InlineData("UNIT ITEM (UIT)",2)]
    [InlineData("UIT",2)]
    public void Copy_count_changes_only_for_unit_item_labels(string kind,int copies)
    {
        var label=new ShippingLabel("LABEL-1",kind,"Vendor","PART-1","Resin","100 G","");
        Assert.Equal(copies,label.Copies);
        if(label.IsUnitItem)Assert.Contains($"^PQ{copies}\n^XZ",ShippingLabelZpl.Build(label));
        else Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(label));
    }

    [Fact]
    public void Text_that_would_overflow_is_rejected_instead_of_clipped()
    {
        var label=new ShippingLabel("UIT-1","UIT","Vendor","PART-1","Resin","100 G","",Lot:new string('W',80));
        Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(label,203));
        Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(label,300));
        var layout=new CompactQrLabelLayout();
        Assert.InRange(layout.QrSideMm(new string('A',80)),1m,layout.QrLimitMm);
    }

    [Theory]
    [InlineData(203,4,2)]
    [InlineData(300,5,3)]
    [InlineData(203,6.5,4.25)]
    public void Custom_dimensions_resize_the_ZPL_QR_and_text_without_overlap(int dpi,decimal width,decimal height)
    {
        var label=new ShippingLabel("UIT-LP-DAEHA-20261021-0010","UIT","V-1","PART-1","Resin","100 G","",Lot:"LOT-1",Fifo:"11/25/2026");
        var layout=new CompactQrLabelLayout(dpi,width,height);
        var zpl=ShippingLabelZpl.Build(label,dpi,width,height);
        Assert.Contains($"^PW{(int)Math.Round(width*dpi)}\n^LL{(int)Math.Round(height*dpi)}",zpl);
        Assert.Contains($"^FO{layout.QrX(label.Barcode)},{layout.QrY(label.Barcode)}^BQN,2,{layout.QrMagnification(label.Barcode)}",zpl);
        Assert.True(layout.QrLeftMm(label.Barcode)>0);
        Assert.True(layout.QrTopMm(label.Barcode)>0);
        Assert.True(layout.QrLeftMm(label.Barcode)+layout.QrSideMm(label.Barcode)<layout.TextLeftMm);
        Assert.True(layout.TextLeftMm+layout.TextWidthMm<layout.WidthMm);
        Assert.True(layout.NumberTopMm+layout.FontMm(label.Barcode,2.8m)<layout.KindTopMm);
        Assert.True(layout.KindTopMm+layout.CaptionFontMm<layout.FieldsTopMm);
        var fields=CompactQrLabelLayout.Fields(label);
        for(var i=0;i<fields.Count;i++)
        {
            var y=layout.FieldsTopMm+i*layout.FieldRowMm;
            Assert.Contains($"^FO{layout.Dots(layout.TextLeftMm)},{layout.Dots(y+layout.ValueOffsetMm)}",zpl);
            Assert.True(layout.CaptionFontMm<layout.ValueOffsetMm);
            Assert.True(layout.ValueOffsetMm+layout.FontMm(fields[i].Value)<layout.FieldRowMm);
            Assert.True(y+layout.ValueOffsetMm+layout.FontMm(fields[i].Value)<layout.HeightMm);
        }
    }

    [Theory]
    [InlineData(1,3)]
    [InlineData(13,3)]
    [InlineData(5,0)]
    [InlineData(5,13)]
    public void Invalid_label_sizes_cannot_be_sent_to_a_printer(decimal width,decimal height)
        => Assert.Throws<ArgumentOutOfRangeException>(()=>ShippingLabelZpl.Build(new("UIT-1","UIT","","P-1","","1 EA",""),203,width,height));

    [Fact]
    public void Taller_labels_keep_compact_field_spacing_and_center_the_text_block()
    {
        var twoInches=new CompactQrLabelLayout(203,5m,2m);
        var threeInches=new CompactQrLabelLayout(203,5m,3m);
        Assert.Equal(twoInches.FieldRowMm,threeInches.FieldRowMm);
        Assert.Equal(twoInches.ValueOffsetMm,threeInches.ValueOffsetMm);
        Assert.Equal(twoInches.CaptionFontMm,threeInches.CaptionFontMm);
        Assert.Equal(7.62m,threeInches.FieldRowMm);
        Assert.Equal(12.7m,threeInches.NumberTopMm-twoInches.NumberTopMm);
        Assert.Equal(12.7m,threeInches.FieldsTopMm-twoInches.FieldsTopMm);
    }

}
