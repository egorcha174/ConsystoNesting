namespace Consysto.Nesting.Core;

/// <summary>Deterministic stock-use metrics. A clean edge remnant is a
/// rectangular strip that spans the full available stock height or width;
/// it is conservative and therefore can be cut off and reused. No claim is
/// made about the largest internal irregular remnant.</summary>
public sealed record NestingQualityMetrics(int Sheets,double OccupiedEnvelopeMm2,
    double LargestCleanEdgeRemnantMm2,double LongestCleanEdgeMm,
    double TotalClearStripMm2,double FrontLoadPenalty=0)
{
    public double Objective => Sheets*1e12 - LargestCleanEdgeRemnantMm2*100
        -TotalClearStripMm2*0.1+OccupiedEnvelopeMm2+FrontLoadPenalty;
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
        int nonEmptySheets=layout.Sheets.Count(s=>s.Placements.Count>0);
        if(nonEmptySheets==0)return new NestingQualityMetrics(0,0,0,0,0);
        var lastNonEmpty=layout.Sheets.Last(s=>s.Placements.Count>0);
        double envelope=0,biggest=0,biggestWidth=0,total=0,frontLoadPenalty=0;
        for(int si=0;si<layout.Sheets.Count;si++)
        {
            var sheet=layout.Sheets[si];
            if(sheet.Placements.Count==0)continue;
            if(nonEmptySheets>1 && si>0)
            {
                double sheetBoxSum=0;
                for(int pi=0;pi<sheet.Placements.Count;pi++)
                {
                    var b=sheet.Placements[pi].Part.Bounds;
                    sheetBoxSum+=b.Width*b.Height;
                }
                // Strong front-loading preference: breaks ties decisively in favor of packing
                // earlier sheets (Sheet 1, 2...) to exhaustion instead of spilling parts onto
                // later sheets when sheet count and trailing remnant are comparable.
                frontLoadPenalty+=si*2.5*sheetBoxSum;
            }
            double highX=sheet.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
            double highY=sheet.Placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxY);
            bool isTrailingOrSingle = nonEmptySheets <= 1 || ReferenceEquals(sheet, lastNonEmpty);
            envelope += isTrailingOrSingle ? highX * highY : 0.04 * highX * highY;
            // On multi-sheet jobs, clean reusable edge remnants are only meaningful
            // on the trailing sheet; rewarding edge remnants on earlier sheets would
            // incentivize leaving Sheet 1 nearly empty (e.g. small parts only) while
            // pushing large parts onto Sheet 2.
            if(!isTrailingOrSingle)continue;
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
        return new NestingQualityMetrics(nonEmptySheets,envelope,biggest,biggestWidth,total,frontLoadPenalty);
    }

    public static double Score(NestingResult layout)=>Measure(layout).Objective;

    /// <summary>
    /// Full quality objective: strictly prioritizes fewer sheets (1e12 per sheet),
    /// then balances clean edge strips with unspoiled interior and corner offcuts
    /// on single-sheet layouts or on the trailing sheet of multi-sheet layouts.
    /// </summary>
    public static double EffectiveScore(NestingResult layout)
    {
        double s = Score(layout);
        if (layout.Sheets.Count == 0 || layout.TotalCount < 4) return s;
        var lastNonEmpty = layout.Sheets.LastOrDefault(sh => sh.Placements.Count > 0);
        if (lastNonEmpty == null || lastNonEmpty.Placements.Count < 2) return s;
        s -= RemnantOrientationRefiner.EvaluateRemnantUtility(lastNonEmpty, layout.Options) * 240.0;
        return s;
    }
}
