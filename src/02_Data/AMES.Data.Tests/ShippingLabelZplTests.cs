using System.Text;
using System.Text.RegularExpressions;
using AMES.Web.Services;
using Xunit;

namespace AMES.Data.Tests;

public sealed class ShippingLabelZplTests
{
    static readonly ShippingLabel Example=new("UIT-V0001-20261211-0001","UIT","Daeha America","12490-04101",
        "T/SCREW-FLANGE HEAD","10 EA","",Fifo:"12/11/2026",Lot:"20261211");

    [Theory]
    [InlineData(203,5,3,false)]
    [InlineData(300,5,3,false)]
    [InlineData(203,4,2,false)]
    [InlineData(203,8.5,11,true)]
    [InlineData(203,8.5,5.4,true)]
    [InlineData(203,5,3,true)]
    public void Zebra_QR_and_text_fit_the_selected_label_layout(int dpi,decimal width,decimal height,bool large)
    {
        var layout=new UnitItemQrLayout(dpi,width,height);
        var inputs=new List<string>();
        var main=Matrix(25);
        var zpl=ShippingLabelZpl.Build(Example,layout,large,value=>
        {
            inputs.Add(value);
            return main;
        });

        Assert.Equal(Example.Barcode,Assert.Single(inputs));
        Assert.Contains($"^PW{(int)Math.Round(width*dpi)}\n^LL{(int)Math.Round(height*dpi)}",zpl);
        Assert.Contains("^PQ2\n^XZ",zpl);
        var runs=Regex.Matches(zpl,@"\^FO(\d+),(\d+)\^GB(\d+),(\d+),(\d+)\^FS")
            .Select(m=>m.Groups.Cast<Group>().Skip(1).Select(g=>int.Parse(g.Value)).ToArray()).ToArray();
        AssertMatrix(main,runs,layout,large);
        var textFields=Regex.Matches(zpl,@"\^FO(\d+),(\d+)\^A0N,(\d+),\d+\^FB(\d+),1,0,([CL])");
        Assert.Equal(large?4:5,textFields.Count);
        foreach(Match field in textFields)
        {
            var x=int.Parse(field.Groups[1].Value);
            var y=int.Parse(field.Groups[2].Value);
            var font=int.Parse(field.Groups[3].Value);
            var textWidth=int.Parse(field.Groups[4].Value);
            Assert.Equal(large?"C":"L",field.Groups[5].Value);
            Assert.InRange(x+textWidth,0,layout.Dots(layout.WidthMm));
            Assert.InRange(y+font,0,layout.Dots(layout.HeightMm));
            if(large)
            {
                Assert.InRange(Math.Abs(x+textWidth/2-layout.Dots(layout.WidthMm/2)),0,1);
                Assert.True(y>layout.Dots(layout.QrCenterYMm(large)+layout.QrSideMm(large)/2));
            }
            else
                Assert.True(x>layout.Dots(layout.QrCenterXMm(large)+layout.QrSideMm(large)/2));
        }
        if(large)Assert.Equal(layout.WidthMm/2,layout.QrCenterXMm(large));
        Assert.Contains($"^FD{TextHex("LOT "+Example.Barcode)}^FS",zpl);
        Assert.DoesNotContain($"^FD{TextHex("LOT "+Example.Lot)}^FS",zpl);
        Assert.DoesNotContain(TextHex(Example.Fifo),zpl);
        if(!large && width==5 && height==3)Assert.True(layout.QrSideMm(large)>=48m);
    }

    [Fact]
    public void Large_print_shows_only_vendor_part_name_lot_and_quantity()
    {
        var label=Example with{Barcode="UIT-V1007-20261208-0001",Vendor="Daeha ^XZ",Lot="20261208"};
        var zpl=ShippingLabelZpl.Build(label,new(203,UnitItemQrLayout.LetterLabelWidthInches,UnitItemQrLayout.LetterLabelHeightInches),true,_=>Matrix(21));
        Assert.Equal(new[]{"Daeha ^XZ","T/SCREW-FLANGE HEAD","LOT UIT-V1007-20261208-0001","QUANTITY 10 EA"},
            UnitItemQrLayout.TextLines(label,true));
        Assert.Equal(4,Regex.Matches(zpl,@"\^A0N,").Count);
        Assert.Contains($"^FD{TextHex("LOT "+label.Barcode)}^FS",zpl);
        Assert.DoesNotContain($"^FD{TextHex("LOT "+label.Lot)}^FS",zpl);
        Assert.DoesNotContain(TextHex(label.Fifo),zpl);
        Assert.Contains(TextHex(label.Vendor),zpl);
        Assert.DoesNotContain(label.Vendor,zpl);
    }

    [Theory]
    [InlineData("")]
    [InlineData("invalid\nbarcode")]
    [InlineData("with space")]
    public void Invalid_scan_values_are_rejected_before_printing(string barcode)
        => Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(Example with{Barcode=barcode},new(),false,_=>Matrix(21)));

    [Theory]
    [InlineData("DELIVERY NOTE",1)]
    [InlineData("SHIPPING UNIT (SHU)",1)]
    [InlineData("UNIT ITEM (UIT)",2)]
    public void Only_unit_item_labels_can_be_sent_to_Zebra(string kind,int copies)
    {
        var label=Example with{Kind=kind};
        Assert.Equal(copies,label.Copies);
        if(label.IsUnitItem)Assert.Contains($"^PQ{copies}",ShippingLabelZpl.Build(label,new(),false,_=>Matrix(21)));
        else Assert.Throws<ArgumentException>(()=>ShippingLabelZpl.Build(label,new(),false,_=>Matrix(21)));
    }

    [Theory]
    [InlineData(1,3)]
    [InlineData(13,3)]
    [InlineData(5,0)]
    [InlineData(5,13)]
    public void Invalid_label_sizes_are_rejected(decimal width,decimal height)
        => Assert.Throws<ArgumentOutOfRangeException>(()=>new UnitItemQrLayout(203,width,height));

    static bool[,] Matrix(int size)
    {
        var matrix=new bool[size,size];
        for(var y=0;y<size;y++)
            for(var x=0;x<size;x++)
                matrix[y,x]=(x+y)%3==0;
        return matrix;
    }

    static void AssertMatrix(bool[,] expected,IEnumerable<int[]> runs,UnitItemQrLayout layout,bool large)
    {
        var size=expected.GetLength(0);
        var scale=layout.Dots(layout.QrSideMm(large))/(size+8);
        var left=layout.Dots(layout.QrCenterXMm(large))-size*scale/2;
        var top=layout.Dots(layout.QrCenterYMm(large))-size*scale/2;
        var actual=new bool[size,size];
        foreach(var run in runs)
        {
            Assert.Equal(scale,run[3]);
            Assert.Equal(scale,run[4]);
            Assert.Equal(0,(run[0]-left)%scale);
            Assert.Equal(0,(run[1]-top)%scale);
            for(var x=0;x<run[2]/scale;x++)
                actual[(run[1]-top)/scale,(run[0]-left)/scale+x]=true;
        }
        Assert.Equal(expected.Cast<bool>(),actual.Cast<bool>());
    }

    static string TextHex(string value)=>string.Concat(Encoding.UTF8.GetBytes(value).Select(b=>$"_{b:X2}"));
}
