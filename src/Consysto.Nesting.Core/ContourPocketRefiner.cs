using System.Diagnostics;
using Clipper2Lib;

namespace Consysto.Nesting.Core;

/// <summary>
/// Post-packing contour-aware improvement. Unlike MaxRects, this routine
/// deliberately places parts WITHIN holes of other parts and into open
/// concave cutouts. Candidate positions are proposed from actual CUT
/// contours; only independently checked geometry is ever committed.
///
/// This stage complements the adaptive ALNS/global sequence optimizer.
/// It never changes the quantity of parts, and the source DXFs stay intact.
/// </summary>
public static class ContourPocketRefiner
{
    public sealed record Result(NestingResult Layout,int Moves,int InsideHoles,
        int Evaluations,double BeforeScore,double AfterScore);

    internal readonly record struct Pocket(int Owner,int Sheet,
        double MinX,double MinY,double MaxX,double MaxY,bool Closed)
    {
        public double Width=>MaxX-MinX;
        public double Height=>MaxY-MinY;
    }

    public static Result Refine(NestingResult original,
        TimeSpan budget,int rotationStep=90,
        Action<string>? report=null,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(!LayoutSafety.ValidateAll(original,out var error))
            throw new InvalidDataException("Contour packing requires safe input: "+error);
        if(budget<=TimeSpan.Zero)return new Result(original,0,0,0,
            NestingQuality.Score(original),NestingQuality.Score(original));
        var watch=Stopwatch.StartNew();
        var layout=Copy(original);
        var before=NestingQuality.Score(layout);
        var currentScore=before;
        var best=layout;
        var bestScore=before;
        int moves=0,innerMoves=0,evaluations=0;

        for(int sheetIndex=0;sheetIndex<layout.Sheets.Count;sheetIndex++)
        {
            var placements=layout.Sheets[sheetIndex].Placements;
            if(placements.Count<2)continue;
            // Exact CUT-derived polygon pockets, including large openings.
            var pockets=FindPockets(placements,sheetIndex);
            report?.Invoke($"Контурные карманы: {pockets.Count}; вложений: {innerMoves}");
            if(pockets.Count==0)continue;
            for(int pass=0;pass<3;pass++)
            {
                bool changed=false;
                var indexes=Enumerable.Range(0,placements.Count)
                    .OrderByDescending(i=>PlacementGeometry.PlacedCutBounds(placements[i]).MaxX)
                    .ThenByDescending(i=>PlacementGeometry.PlacedCutBounds(placements[i]).MaxY)
                    .ToArray();
                foreach(var index in indexes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(watch.Elapsed>=budget)break;
                    var origin=placements[index];
                    var originBounds=PlacementGeometry.PlacedCutBounds(origin);
                    var itemBest=origin;
                    var itemScore=double.PositiveInfinity;
                    bool found=false;bool selectedClosed=false;
                    foreach(var pocket in pockets.OrderBy(p=>p.MinX))
                    {
                        if(watch.Elapsed>=budget)break;
                        if(pocket.Owner==index||pocket.Sheet!=sheetIndex)continue;
                        // Tight spaces inside material cutouts need margin
                        // only to the real border, NOT the outer bbox.
                        foreach(var degrees in Rotations(origin.RotationDegrees,rotationStep))
                        foreach(bool mirrored in origin.Part.AllowAutoMirror?new[]{origin.Mirrored,!origin.Mirrored}:new[]{origin.Mirrored})
                        {
                            if(watch.Elapsed>=budget)break;
                            var dims=PlacementGeometry.RotatedCutBounds(origin.Part,degrees,mirrored);
                            double gap=layout.Options.GapMm+.16;
                            if(pocket.Width<dims.Width+2*gap ||
                               pocket.Height<dims.Height+2*gap)continue;

                            foreach(var (x,y) in Positions(pocket,dims,gap,
                                placements,index))
                            {
                                if(watch.Elapsed>=budget)break;
                                cancellationToken.ThrowIfCancellationRequested();
                                if(x>=originBounds.MinX-2)continue; // progressive left compaction
                                var candidate=origin with{OriginX=x,OriginY=y,RotationDegrees=degrees,Mirrored=mirrored};
                                evaluations++;
                                if(!CanPlace(candidate,placements,index,layout.Options,sheetIndex))
                                    continue;
                                double cost=x*8+y*.12+((Math.Abs(degrees-origin.RotationDegrees)>1e-7)?5:0);
                                if(cost<itemScore)
                                {
                                    itemBest=candidate;itemScore=cost;found=true;selectedClosed=pocket.Closed;
                                    // The first feasible leftmost position is enough:
                                    // moving multiple parts matters more than squeezing one.
                                    break;
                                }
                            }
                            if(found)break;
                        }
                        if(found)break;
                    }
                    if(!found)continue;
                    placements[index]=itemBest;
                    if(!LayoutSafety.Validate(layout,sheetIndex,out _))
                    {
                        placements[index]=origin;
                        continue;
                    }
                    moves++;if(selectedClosed)innerMoves++;changed=true;
                    currentScore=NestingQuality.Score(layout);
                    if(currentScore+1e-6<bestScore)
                    {
                        best=Copy(layout);bestScore=currentScore;
                    }
                    report?.Invoke($"Вложено в отверстия: {innerMoves}, перемещено в карманы: {moves}. "+
                        $"Контурное уплотнение {bestScore:0}.");
                }
                if(!changed||watch.Elapsed>=budget)break;
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if(!LayoutSafety.ValidateAll(best,out var reason)||
           best.TotalCount!=original.TotalCount)
            throw new InvalidDataException("Contour compaction invalid: "+reason);
        return new Result(best,moves,innerMoves,evaluations,before,bestScore);
    }

    private static NestingResult Copy(NestingResult original)
    {
        var layout=new NestingResult{Options=original.Options};
        foreach(var sheet in original.Sheets)
        {
            var s=new NestingSheet{Index=sheet.Index};
            s.Placements.AddRange(sheet.Placements);
            layout.Sheets.Add(s);
        }
        return layout;
    }

    internal static List<Pocket> FindPockets(
        IReadOnlyList<NestingPlacement> placements,int sheetIndex)
    {
        var pockets=new List<Pocket>();
        for(int i=0;i<placements.Count;i++)
        {
            var p=placements[i];
            NestingShape shape;
            try {shape=NestingPolygonGeometry.Build(p.Part,p.RotationDegrees,p.Mirrored);}
            catch(InvalidDataException){continue;}
            foreach(var path in shape.Paths)
            {
                if(path.Count<4)continue;
                double a=Clipper.Area(path);
                if(a>=0)continue; // negative oriented Clipper ring = genuine inner hole
                double minX=path.Min(v=>v.X)/NestingPolygonGeometry.Scale+p.OriginX;
                double minY=path.Min(v=>v.Y)/NestingPolygonGeometry.Scale+p.OriginY;
                double maxX=path.Max(v=>v.X)/NestingPolygonGeometry.Scale+p.OriginX;
                double maxY=path.Max(v=>v.Y)/NestingPolygonGeometry.Scale+p.OriginY;
                if(maxX-minX>=25&&maxY-minY>=25)
                    pockets.Add(new Pocket(i,sheetIndex,minX,minY,maxX,maxY,true));
            }
            // Open concave material geometry has one outer ring; its
            // bounding box also contains empty corners. Use actual
            // geometry checks to find them, never treat bbox as material.
            if(shape.Paths.Count==1 && shape.MaterialAreaMm2<
                shape.Bounds.Width*shape.Bounds.Height*.75)
            {
                var b=PlacementGeometry.PlacedCutBounds(p);
                pockets.Add(new Pocket(i,sheetIndex,
                    b.MinX,b.MinY,b.MaxX,b.MaxY,false));
            }
        }
        return pockets.OrderBy(p=>p.MinX).ThenByDescending(p=>p.Width*p.Height)
            .ToList();
    }

    private static IEnumerable<double> Rotations(double current,int step)
    {
        yield return PlacementGeometry.Normalize(current);
        for(int angle=0;angle<360;angle+=Math.Max(15,step))
            if(Math.Abs(PlacementGeometry.Normalize(current)-angle)>1e-7)
                yield return angle;
    }

    internal static IEnumerable<(double X,double Y)> Positions(
        Pocket pocket,Bounds2D moving,double gap,
        IReadOnlyList<NestingPlacement> parts,int movingIndex)
    {
        double minX=pocket.MinX+gap,maxX=pocket.MaxX-moving.Width-gap;
        double minY=pocket.MinY+gap,maxY=pocket.MaxY-moving.Height-gap;
        if(maxX<minX||maxY<minY)yield break;
        var xs=new SortedSet<double>{minX,maxX,(minX+maxX)/2};
        var ys=new SortedSet<double>{minY,maxY,(minY+maxY)/2};
        for(int i=1;i<8;i++)
        {
            xs.Add(minX+(maxX-minX)*i/8);
            ys.Add(minY+(maxY-minY)*i/8);
        }
        // A candidate may need to sit immediately after another part
        // already placed inside a large aperture.
        foreach(var (p,i) in parts.Select((p,i)=>(p,i)))
        {
            if(i==movingIndex)continue;
            var b=PlacementGeometry.PlacedCutBounds(p);
            if(b.MaxX<pocket.MinX||b.MinX>pocket.MaxX||
               b.MaxY<pocket.MinY||b.MinY>pocket.MaxY)continue;
            double[] xt={b.MinX,b.MaxX+gap,b.MinX-moving.Width-gap};
            double[] yt={b.MinY,b.MaxY+gap,b.MinY-moving.Height-gap};
            foreach(var x in xt)
                if(x>=minX&&x<=maxX)xs.Add(x);
            foreach(var y in yt)
                if(y>=minY&&y<=maxY)ys.Add(y);
        }
        // Sample deliberately, otherwise a dense cluster of tiny holes
        // would create a combinatorial explosion of XY proposals.
        var xSorted=xs.Take(23).ToArray();
        var ySorted=ys.Take(23).ToArray();
        foreach(var x in xSorted)
        foreach(var y in ySorted)
            yield return (x,y);
    }

    internal static bool CanPlace(NestingPlacement candidate,
        IReadOnlyList<NestingPlacement> parts,int movingIndex,
        NestingOptions options,int sheetIndex)
    {
        var a=PlacementGeometry.PlacedCutBounds(candidate);
        if(a.MinX<options.MarginMm-1e-8||a.MinY<options.MarginMm-1e-8||
           a.MaxX>options.SheetWidthMm-options.MarginMm+1e-8||
           a.MaxY>options.SheetHeightMm-options.MarginMm+1e-8)return false;
        var test=new NestingResult{Options=options};
        var pair=new NestingSheet{Index=sheetIndex};
        test.Sheets.Add(pair);
        pair.Placements.Add(candidate);
        foreach(var (fixedPart,i) in parts.Select((p,i)=>(p,i)))
        {
            if(i==movingIndex)continue;
            var b=PlacementGeometry.PlacedCutBounds(fixedPart);
            double g=options.GapMm;
            if(a.MaxX+g<=b.MinX||b.MaxX+g<=a.MinX||
               a.MaxY+g<=b.MinY||b.MaxY+g<=a.MinY)continue;
            pair.Placements.Add(fixedPart);
            if(!LayoutSafety.Validate(test,sheetIndex,out _))return false;
            pair.Placements.RemoveAt(1);
        }
        return true;
    }
}
