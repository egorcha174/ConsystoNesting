using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Builds the seed for the strip-constrained search phase: takes the
/// free (unconstrained) single-sheet result and, when it is wider than the
/// reserved strip, splits it at the strip boundary and pulls the rightmost
/// parts back through cavities, mouths and notch interlocks. A merged layout
/// that fits becomes the incumbent for the constrained search; anything else
/// returns null and the search runs from scratch.</summary>
public static class PairSeed
{
    public static NestingResult? ForConstrained(NestingResult freeLayout,
        NestingOptions realOptions,double reserveMm,int rotationStep,
        Action<string>? report,CancellationToken cancellationToken)
    {
        double limit=realOptions.SheetWidthMm-realOptions.MarginMm-reserveMm;
        double maxX=freeLayout.Sheets[0].Placements
            .Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
        if(maxX<=limit+1e-6)return freeLayout;
        var split=new NestingResult
        {
            Options=realOptions with
            {
                SheetWidthMm=realOptions.SheetWidthMm-reserveMm
            }
        };
        var s0=new NestingSheet{Index=0};
        var s1=new NestingSheet{Index=1};
        foreach(var sheet in freeLayout.Sheets)
        foreach(var p in sheet.Placements)
        {
            var b=PlacementGeometry.PlacedCutBounds(p);
            if(b.MaxX<=limit+1e-6)
                s0.Placements.Add(p with{SheetIndex=0});
            else
                s1.Placements.Add(p with{SheetIndex=1});
        }
        split.Sheets.Add(s0);
        if(s1.Placements.Count>0)split.Sheets.Add(s1);
        if(s0.Placements.Count==0||s1.Placements.Count==0||
           !LayoutSafety.ValidateAll(split,out _))return null;
        // Pass 1: contour merge (cavities, mouths, interlocks).
        var merge=ContourPocketRefiner.TryMergeToFirstSheet(split,
            TimeSpan.FromSeconds(25),rotationStep:rotationStep,
            report:message=>report?.Invoke(
                CoreLoc.T("Уплотнение свободного расклада (контурное): ", "Compacting free layout (contour): ")+message),
            cancellationToken:cancellationToken);
        // Pass 2: whatever did not merge, try again after the compacted
        // layout changed (new gaps open up after each relocation).
        var current=merge.MergedToOne?merge.Layout:split;
        for(int pass=0;pass<2&&current.Sheets.Count>1;pass++)
        {
            var retry=ContourPocketRefiner.TryMergeToFirstSheet(current,
                TimeSpan.FromSeconds(15),rotationStep:rotationStep,
                report:message=>report?.Invoke(
                    CoreLoc.T("Повторное уплотнение: ", "Second-pass compaction: ")+message),
                cancellationToken:cancellationToken);
            if(!retry.MergedToOne)break;
            current=retry.Layout;
        }
        if(current.Sheets.Count!=1)return null;
        double mergedMax=current.Sheets[0].Placements
            .Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
        if(mergedMax>limit+1e-6||
           !LayoutSafety.ValidateAll(current,out _))return null;
        return current;
    }
}
