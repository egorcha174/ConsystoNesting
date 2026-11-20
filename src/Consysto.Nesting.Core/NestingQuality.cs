namespace Consysto.Nesting.Core;

/// <summary>Deterministic stock-use metrics. A clean edge remnant is a
/// rectangular strip that spans the full available stock height or width;
/// it is conservative and therefore can be cut off and reused. No claim is
/// made about the largest internal irregular remnant.</summary>
public sealed record NestingQualityMetrics(int Sheets,double OccupiedEnvelopeMm2,
    double LargestCleanEdgeRemnantMm2,double LongestCleanEdgeMm,
    double TotalClearStripMm2)
{
    public double Objective => Sheets*1e12 - LargestCleanEdgeRemnantMm2*100
        -TotalClearStripMm2*0.1+OccupiedEnvelopeMm2;
}

public static class NestingQuality
{
    private const double MinimumReusableWidthMm=100;

    public static NestingQualityMetrics Measure(NestingResult layout)
    {
        if(layout.Sheets.Count==0)return new NestingQualityMetrics(0,0,0,0,0);
        var options=layout.Options;
        double usableWidth=Math.Max(0,options.SheetWidthMm-2*options.MarginMm);
        double usableHeight=Math.Max(0,options.SheetHeightMm-2*options.MarginMm);
        double envelope=0,biggest=0,biggestWidth=0,total=0;
        foreach(var sheet in layout.Sheets)
        {
            if(sheet.Placements.Count==0)continue;
            double highX=sheet.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
            double highY=sheet.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxY);
            envelope+=highX*highY;
            double right=Math.Max(0,options.SheetWidthMm-options.MarginMm-highX);
            double top=Math.Max(0,options.SheetHeightMm-options.MarginMm-highY);
            double rightArea=right>=MinimumReusableWidthMm?
                right*usableHeight:0;
            double topArea=top>=MinimumReusableWidthMm?
                top*usableWidth:0;
            if(rightArea>biggest){biggest=rightArea;biggestWidth=right;}
            if(topArea>biggest){biggest=topArea;biggestWidth=top;}
            total+=Math.Max(rightArea,topArea);
        }
        return new NestingQualityMetrics(layout.Sheets.Count,envelope,biggest,biggestWidth,total);
    }

    public static double Score(NestingResult layout)=>Measure(layout).Objective;
}
