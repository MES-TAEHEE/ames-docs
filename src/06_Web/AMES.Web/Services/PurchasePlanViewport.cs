namespace AMES.Web.Services;

// Pixel offsets account for each expanded row rather than assuming one fixed row height.
public static class PurchasePlanViewport
{
    public readonly record struct Window(int Start,int End);
    public static Window Rows(IReadOnlyList<double> offsets,double top,double height,int overscan=2)
    {
        var count=Math.Max(0,offsets.Count-1);
        int Find(double value)
        {
            var lo=0;var hi=count;
            while(lo<hi){var middle=(lo+hi)/2;if(offsets[middle+1]<=value)lo=middle+1;else hi=middle;}
            return Math.Min(lo,Math.Max(0,count-1));
        }
        return count==0?new(0,0):new(Math.Max(0,Find(Math.Max(0,top))-overscan),Math.Min(count,Find(Math.Max(0,top)+Math.Max(1,height))+1+overscan));
    }
    public static Window Columns(int count,double left,double width,int columnWidth,int overscan=2)
    {
        if(count==0)return new(0,0);
        var first=Math.Clamp((int)(Math.Max(0,left)/Math.Max(1,columnWidth)),0,count-1);
        var last=Math.Clamp((int)Math.Ceiling((Math.Max(0,left)+Math.Max(1,width))/Math.Max(1,columnWidth)),first+1,count);
        return new(Math.Max(0,first-overscan),Math.Min(count,last+overscan));
    }
}
