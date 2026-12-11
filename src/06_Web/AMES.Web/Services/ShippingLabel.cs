using System.Text;

namespace AMES.Web.Services;

public sealed record ShippingLabel(string Barcode,string Kind,string Vendor,string PartNo,
    string PartName,string Quantity,string Reference,string Fifo="",string Destination="",string Order="",string Lot="",string Sequence="",
    string DeliveryDate="",string ParentNumber="",int UnitItemCount=0)
{
    public bool IsUnitItem => Kind is "UNIT ITEM (UIT)" or "UIT";
    public int Copies => IsUnitItem ? 2 : 1;
}

public sealed class UnitItemQrLayout
{
    public const decimal LetterLabelWidthInches=8.5m;
    public const decimal LetterLabelHeightInches=5.4m;
    public decimal WidthInches {get;}
    public decimal HeightInches {get;}
    public decimal WidthMm=>WidthInches*25.4m;
    public decimal HeightMm=>HeightInches*25.4m;
    public decimal QrCenterXMm(bool large)=>WidthMm*(large?.5m:.27m);
    public decimal QrCenterYMm(bool large)=>large ? HeightMm*.035m+QrSideMm(large)/2m : HeightMm/2m;
    public decimal QrSideMm(bool large)=>large ? Math.Min(WidthMm*.92m,HeightMm*.72m) : Math.Min(WidthMm*.47m,HeightMm*.88m);
    public decimal TextLeftMm(bool large)=>WidthMm*(large?.05m:.54m);
    public decimal TextWidthMm(bool large)=>WidthMm*(large?.90m:.42m);
    public int Dpi {get;}
    public UnitItemQrLayout(int dpi=203,decimal widthInches=5m,decimal heightInches=3m)
    {
        if(dpi is not (203 or 300))throw new ArgumentOutOfRangeException(nameof(dpi));
        if(widthInches is <2m or >12m)throw new ArgumentOutOfRangeException(nameof(widthInches),"Label width must be between 2 and 12 inches.");
        if(heightInches is <1m or >12m)throw new ArgumentOutOfRangeException(nameof(heightInches),"Label height must be between 1 and 12 inches.");
        Dpi=dpi;
        WidthInches=widthInches;
        HeightInches=heightInches;
    }

    public int Dots(decimal mm)=>(int)Math.Round(mm*Dpi/25.4m);

    public static string[] TextLines(ShippingLabel label,bool large) => large
        ? [Clean(label.Vendor),Clean(label.PartName),$"LOT {Clean(label.Barcode)}",$"QUANTITY {Clean(label.Quantity)}"]
        : [Clean(label.Vendor),Clean(label.PartNo),Clean(label.PartName),$"LOT {Clean(label.Barcode)}",
           $"QUANTITY {Clean(label.Quantity)}"];

    public decimal TextTopMm(int index,int lineCount,bool large)
        => HeightMm*(large ? .775m+.050m*index : .5m+.12m*(index-(lineCount-1)/2m)-.027m);

    public decimal TextFontMm(string text,int index,bool large)
        => Math.Min(HeightMm*(large?.044m:index==0?.060m:.054m),TextWidthMm(large)/Math.Max(1,text.Length));

    static string Clean(string? value)=>string.IsNullOrWhiteSpace(value)?"-":value.Replace('\r',' ').Replace('\n',' ').Trim();

    public static void ValidateBarcode(string value)
    {
        if(string.IsNullOrWhiteSpace(value)||value.Length>80||value.Any(c=>c<'!'||c>'~'))throw new ArgumentException("Invalid label barcode.");
    }
}

public static class ShippingLabelZpl
{
    public static string Build(ShippingLabel label,UnitItemQrLayout layout,bool large,Func<string,bool[,]> encode)
    {
        if(!label.IsUnitItem)throw new ArgumentException("ZPL printing is available for Unit Item labels only.",nameof(label));
        UnitItemQrLayout.ValidateBarcode(label.Barcode);
        var width=layout.Dots(layout.WidthMm);
        var height=layout.Dots(layout.HeightMm);
        var z=new StringBuilder($"^XA\n^CI28\n^PW{width}\n^LL{height}\n^LH0,0\n");
        AppendQr(z,layout,large,encode(label.Barcode));

        var textLeft=layout.Dots(layout.TextLeftMm(large));
        var textWidth=layout.Dots(layout.TextWidthMm(large));
        var alignment=large ? "C" : "L";
        var fields=UnitItemQrLayout.TextLines(label,large);
        for(var index=0;index<fields.Length;index++)
        {
            var value=fields[index];
            var font=Math.Max(1,layout.Dots(layout.TextFontMm(value,index,large)));
            var y=layout.Dots(layout.TextTopMm(index,fields.Length,large));
            z.Append($"^FO{textLeft},{y}^A0N,{font},{font}^FB{textWidth},1,0,{alignment}^FH^FD{Hex(value)}^FS\n");
        }
        return z.Append($"^PQ{label.Copies}\n^XZ\n").ToString();
    }

    static void AppendQr(StringBuilder z,UnitItemQrLayout layout,bool large,bool[,] matrix)
    {
        var size=matrix.GetLength(0);
        if(size<21 || size!=matrix.GetLength(1))throw new ArgumentException("Invalid QR matrix.",nameof(matrix));
        // Include four empty modules on every side and round down to whole printer dots.
        var module=layout.Dots(layout.QrSideMm(large))/(size+8);
        if(module<2)throw new ArgumentException("Label media is too small for the Unit Item QR code.");
        var left=layout.Dots(layout.QrCenterXMm(large))-size*module/2;
        var top=layout.Dots(layout.QrCenterYMm(large))-size*module/2;
        for(var y=0;y<size;y++)
        {
            for(var x=0;x<size;)
            {
                if(!matrix[y,x]){x++;continue;}
                var start=x++;
                while(x<size && matrix[y,x])x++;
                z.Append($"^FO{left+start*module},{top+y*module}^GB{(x-start)*module},{module},{module}^FS\n");
            }
        }
    }

    private static string Hex(string value)=>string.Concat(Encoding.UTF8.GetBytes(value).Select(b=>$"_{b:X2}"));
}
