using System.Collections.Concurrent;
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
        bool isSingleSheetProject=layout.Sheets.Count==1;
        int totalMoves=0,totalInnerMoves=0,totalEvaluations=0;

        if(layout.Sheets.Count>=2 && budget>=TimeSpan.FromMilliseconds(200) && Environment.ProcessorCount>=2)
        {
            var sheetResults=new (List<NestingPlacement>? Placements,int Moves,int InnerMoves,int Evaluations)[layout.Sheets.Count];
            object reportGate=new();
            Action<string>? safeReport=report==null?null:msg=>{ lock(reportGate)report(msg); };
            int dop=Math.Clamp(Environment.ProcessorCount,1,Math.Max(1,layout.Sheets.Count));
            Parallel.For(0,layout.Sheets.Count,new ParallelOptions{CancellationToken=cancellationToken,MaxDegreeOfParallelism=dop},si=>
            {
                var origSheet=layout.Sheets[si];
                if(origSheet.Placements.Count<2)return;
                var isolated=new NestingResult{Options=layout.Options};
                var cloneSheet=new NestingSheet{Index=0};
                foreach(var pl in origSheet.Placements)
                    cloneSheet.Placements.Add(pl with{SheetIndex=0});
                isolated.Sheets.Add(cloneSheet);
                var remaining=budget-watch.Elapsed;
                if(remaining<=TimeSpan.Zero)return;
                sheetResults[si]=RefineSingleSheet(isolated,0,isSingleSheetProject,remaining,rotationStep,safeReport,cancellationToken);
            });
            for(int si=0;si<layout.Sheets.Count;si++)
            {
                var r=sheetResults[si];
                totalMoves+=r.Moves;
                totalInnerMoves+=r.InnerMoves;
                totalEvaluations+=r.Evaluations;
                if(r.Placements!=null && r.Moves>0)
                {
                    layout.Sheets[si].Placements.Clear();
                    foreach(var pl in r.Placements)
                        layout.Sheets[si].Placements.Add(pl with{SheetIndex=si});
                }
            }
        }
        else
        {
            for(int sheetIndex=0;sheetIndex<layout.Sheets.Count;sheetIndex++)
            {
                var remainingTotal=budget-watch.Elapsed;
                if(remainingTotal<=TimeSpan.Zero)break;
                var sheetBudget=TimeSpan.FromTicks(remainingTotal.Ticks/(layout.Sheets.Count-sheetIndex));
                var r=RefineSingleSheet(layout,sheetIndex,isSingleSheetProject,sheetBudget,rotationStep,report,cancellationToken);
                totalMoves+=r.Moves;
                totalInnerMoves+=r.InnerMoves;
                totalEvaluations+=r.Evaluations;
                if(r.Placements!=null && r.Moves>0 && !ReferenceEquals(layout.Sheets[sheetIndex].Placements,r.Placements))
                {
                    layout.Sheets[sheetIndex].Placements.Clear();
                    layout.Sheets[sheetIndex].Placements.AddRange(r.Placements);
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var bestFinal=LayoutSafety.ValidateAll(layout,out _)?layout:original;
        if(!LayoutSafety.ValidateAll(bestFinal,out var reason)||
           bestFinal.TotalCount!=original.TotalCount)
            throw new InvalidDataException("Contour compaction invalid: "+reason);
        return new Result(bestFinal,totalMoves,totalInnerMoves,totalEvaluations,before,NestingQuality.Score(bestFinal));
    }

    private static (List<NestingPlacement>? Placements,int Moves,int InnerMoves,int Evaluations) RefineSingleSheet(
        NestingResult layout,int sheetIndex,bool isSingleSheetProject,TimeSpan sheetBudget,
        int rotationStep,Action<string>? report,CancellationToken cancellationToken)
    {
        var placements=layout.Sheets[sheetIndex].Placements;
        if(placements.Count<2)return (null,0,0,0);
        var watch=Stopwatch.StartNew();
        var sheetWatch=watch;
        var budget=sheetBudget;
        var best=layout;
        double bestScore=NestingQuality.Score(layout);
        double currentScore=bestScore;
        int moves=0,innerMoves=0,evaluations=0;
        {
            // Exact CUT-derived polygon pockets, including large openings & inter-part voids.
            var pockets=FindPockets(placements,sheetIndex,layout.Options);
            report?.Invoke(CoreLoc.T($"Контурные карманы: {pockets.Count}; вложений: {innerMoves}", $"Contour pockets: {pockets.Count}; hole placements: {innerMoves}"));
            if(pockets.Count==0)return (null,0,0,0);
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
                    if(watch.Elapsed>=budget||sheetWatch.Elapsed>=sheetBudget)break;
                    var origin=placements[index];
                    var originBounds=PlacementGeometry.PlacedCutBounds(origin);
                    var itemBest=origin;
                    var itemScore=double.PositiveInfinity;
                    bool found=false;bool selectedClosed=false;
                    var pocketsToTry = isSingleSheetProject
                        ? pockets.OrderBy(p => p.Width * p.Height).ThenBy(p => p.MinX)
                        : pockets.OrderBy(p => p.MinX);
                    double sheetMaxX=placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxX);
                    double sheetMaxY=placements.Max(p=>PlacementGeometry.PlacedCutBounds(p).MaxY);
                    bool onOuterFrontier=originBounds.MaxX>=sheetMaxX-40 || originBounds.MaxY>=sheetMaxY-40;
                    foreach(var pocket in pocketsToTry)
                    {
                        if(watch.Elapsed>=budget||sheetWatch.Elapsed>=sheetBudget)break;
                        if(pocket.Owner==index||pocket.Sheet!=sheetIndex)continue;
                        // Protect large clean internal cutouts from being spoiled by medium/small
                        // stray parts when we are already on a single sheet, unless the
                        // move meaningfully shrinks the sheet's outer frontier (right or top).
                        double pocketBoxArea=pocket.Width*pocket.Height;
                        double partBoxArea=originBounds.Width*originBounds.Height;
                        if(pocket.Closed && isSingleSheetProject && pocketBoxArea>=60_000 &&
                           partBoxArea<pocketBoxArea*0.42 && !onOuterFrontier)
                            continue;
                        // Tight spaces inside material cutouts need margin
                        // only to the real border, NOT the outer bbox.
                        var pocketOwner = pocket.Owner>=0&&pocket.Owner<placements.Count?placements[pocket.Owner]:null;
                        var candAngles = Rotations(origin.Part,origin.RotationDegrees,rotationStep).ToList();
                        if(rotationStep<90 && pocketOwner!=null)
                        {
                            foreach(double relA in AdaptiveAngleHelper.GetRelativeEdgeAlignmentAngles(origin.Part,pocketOwner,rotationStep))
                                if(!candAngles.Any(a=>Math.Abs(a-relA)<0.5))candAngles.Add(relA);
                        }
                        foreach(var degrees in candAngles){
                            bool isOrtho=Math.Abs(degrees%90)<1e-6;
                            double aspect=Math.Max(originBounds.Width,originBounds.Height)/
                                          Math.Max(1.0,Math.Min(originBounds.Width,originBounds.Height));
                            if(!isOrtho && rotationStep>=15 && placements.Count>5 && aspect<2.2 && originBounds.MaxX<sheetMaxX*0.55)
                                continue;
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
                                bool improvesLeft=x<originBounds.MinX-2;
                                bool improvesTopIntoPocket=pocket.Closed &&
                                    originBounds.MaxY>=sheetMaxY-40 &&
                                    originBounds.MaxY>pocket.MaxY+2 &&
                                    originBounds.MinX<pocket.MaxX &&
                                    originBounds.MaxX>pocket.MinX-80 &&
                                    x+dims.Width<=sheetMaxX+0.5 &&
                                    y+dims.Height<originBounds.MaxY-2;
                                if(!improvesLeft && !improvesTopIntoPocket)continue;
                                var candidate=origin with{OriginX=x,OriginY=y,RotationDegrees=degrees,Mirrored=mirrored};
                                evaluations++;
                                if(!CanPlace(candidate,placements,index,layout.Options,sheetIndex))
                                    continue;
                                double cost=improvesLeft
                                    ? x*8+y*.12+((Math.Abs(degrees-origin.RotationDegrees)>1e-7)?5:0)
                                    : (y+dims.Height)*6+x*.25+((Math.Abs(degrees-origin.RotationDegrees)>1e-7)?5:0);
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
                        }
                        if(found)break;
                    }
                    if(found && rotationStep<90 && AdaptiveAngleHelper.IsPromisingForFineAngleSearch(origin.Part) &&
                       watch.Elapsed<budget && sheetWatch.Elapsed<sheetBudget)
                    {
                        double gapFine=layout.Options.GapMm+.16;
                        foreach(double fineDeg in AdaptiveAngleHelper.GetFineRefinementAngles(origin.Part,itemBest.RotationDegrees,rotationStep))
                        {
                            if(watch.Elapsed>=budget || sheetWatch.Elapsed>=sheetBudget)break;
                            var fineDims=PlacementGeometry.RotatedCutBounds(origin.Part,fineDeg,itemBest.Mirrored);
                            var fineCand=itemBest with{RotationDegrees=fineDeg};
                            // Try same anchor and small pull-left nudge
                            foreach(double dx in new[]{0.0,-Math.Min(6.0,Math.Max(0,itemBest.OriginX-layout.Options.MarginMm)),-(itemBest.OriginX-Math.Max(layout.Options.MarginMm,itemBest.OriginX-12.0))})
                            {
                                var trial=dx==0.0?fineCand:fineCand with{OriginX=itemBest.OriginX+dx};
                                if(trial.OriginX<layout.Options.MarginMm-1e-6 ||
                                   trial.OriginX+fineDims.Width>layout.Options.SheetWidthMm-layout.Options.MarginMm+1e-6 ||
                                   trial.OriginY+fineDims.Height>layout.Options.SheetHeightMm-layout.Options.MarginMm+1e-6)
                                    continue;
                                evaluations++;
                                if(!CanPlace(trial,placements,index,layout.Options,sheetIndex))continue;
                                double fCost=trial.OriginX*8+trial.OriginY*.12;
                                if(fCost+1.5<itemScore)
                                {
                                    itemBest=trial;itemScore=fCost;
                                }
                                break;
                            }
                        }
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
                    report?.Invoke(CoreLoc.T(
                        $"Вложено в отверстия: {innerMoves}, перемещено в карманы: {moves}. Контурное уплотнение {bestScore:0}.",
                        $"Nested in holes: {innerMoves}, moved to pockets: {moves}. Contour compaction {bestScore:0}."));
                }
                if(!changed||watch.Elapsed>=budget||sheetWatch.Elapsed>=sheetBudget)break;
            }
        }
        return (new List<NestingPlacement>(best.Sheets[sheetIndex].Placements),moves,innerMoves,evaluations);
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
        IReadOnlyList<NestingPlacement> placements,int sheetIndex,NestingOptions? options=null)
    {
        var pockets=new List<Pocket>();
        for(int i=0;i<placements.Count;i++)
        {
            var p=placements[i];
            NestingShape shape;
            try {shape=NestingPolygonGeometry.Build(p.Part,p.RotationDegrees,p.Mirrored);}
            catch(InvalidDataException){continue;}
            var proxyPaths=NestingPolygonGeometry.BuildNfpProxy(p.Part,p.RotationDegrees,p.Mirrored,maxVerts:96,outwardGuardMm:0.15,minHoleAreaMm2:150.0);
            foreach(var path in proxyPaths)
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
            // Open concave material geometry: its bounding box contains empty
            // recesses/notches even when the part also has mounting holes
            // (Paths.Count > 1). Use Clipper difference (bbox minus material)
            // and keep exterior-touching cavities so closed holes aren't duplicated.
            if(shape.MaterialAreaMm2 < shape.Bounds.Width * shape.Bounds.Height * .80)
            {
                double scale=NestingPolygonGeometry.Scale;
                var worldPaths=new Paths64();
                foreach(var path in proxyPaths)
                {
                    var world=new Path64();
                    for(int k=0;k<path.Count;k++)
                        world.Add(new Point64(
                            path[k].X+(long)Math.Round(p.OriginX*scale),
                            path[k].Y+(long)Math.Round(p.OriginY*scale)));
                    worldPaths.Add(world);
                }
                var b=PlacementGeometry.PlacedCutBounds(p);
                var box=new Path64
                {
                    new Point64((long)Math.Round(b.MinX*scale),
                        (long)Math.Round(b.MinY*scale)),
                    new Point64((long)Math.Round(b.MaxX*scale),
                        (long)Math.Round(b.MinY*scale)),
                    new Point64((long)Math.Round(b.MaxX*scale),
                        (long)Math.Round(b.MaxY*scale)),
                    new Point64((long)Math.Round(b.MinX*scale),
                        (long)Math.Round(b.MaxY*scale))
                };
                var empty=Clipper.Difference(new Paths64{box},worldPaths,
                    FillRule.EvenOdd);
                foreach(var poly in empty)
                {
                    if(poly.Count<3)continue;
                    double area=Math.Abs(Clipper.Area(poly));
                    if(area<45*45*scale*scale)continue;
                    double pMinX=poly.Min(v=>v.X)/scale, pMinY=poly.Min(v=>v.Y)/scale;
                    double pMaxX=poly.Max(v=>v.X)/scale, pMaxY=poly.Max(v=>v.Y)/scale;
                    if(pMaxX-pMinX<35 || pMaxY-pMinY<35)continue;
                    bool touchesBox = pMinX<=b.MinX+2.5 || pMaxX>=b.MaxX-2.5 ||
                                      pMinY<=b.MinY+2.5 || pMaxY>=b.MaxY-2.5;
                    if(!touchesBox)continue; // inner holes already added above
                    pockets.Add(new Pocket(i,sheetIndex,pMinX,pMinY,pMaxX,pMaxY,false));
                }
            }
        }
        if(options!=null && placements.Count>=2)
        {
            double scale=NestingPolygonGeometry.Scale;
            var allWorld=new Paths64();
            foreach(var p in placements)
            {
                NestingShape sh;
                try{sh=NestingPolygonGeometry.Build(p.Part,p.RotationDegrees,p.Mirrored);}
                catch{continue;}
                long ox=(long)Math.Round(p.OriginX*scale),oy=(long)Math.Round(p.OriginY*scale);
                foreach(var path in sh.Paths)
                {
                    var wp=new Path64(path.Count);
                    for(int k=0;k<path.Count;k++)
                        wp.Add(new Point64(path[k].X+ox,path[k].Y+oy));
                    allWorld.Add(wp);
                }
            }
            if(allWorld.Count>0)
            {
                double m=options.MarginMm;
                var sheetBox=new Path64
                {
                    new Point64((long)Math.Round(m*scale),(long)Math.Round(m*scale)),
                    new Point64((long)Math.Round((options.SheetWidthMm-m)*scale),(long)Math.Round(m*scale)),
                    new Point64((long)Math.Round((options.SheetWidthMm-m)*scale),(long)Math.Round((options.SheetHeightMm-m)*scale)),
                    new Point64((long)Math.Round(m*scale),(long)Math.Round((options.SheetHeightMm-m)*scale))
                };
                var voids=Clipper.Difference(new Paths64{sheetBox},allWorld,FillRule.EvenOdd);
                foreach(var v in voids)
                {
                    if(v.Count<3)continue;
                    double area=Math.Abs(Clipper.Area(v))/(scale*scale);
                    if(area<50*50)continue;
                    double vMinX=v.Min(pt=>pt.X)/scale, vMinY=v.Min(pt=>pt.Y)/scale;
                    double vMaxX=v.Max(pt=>pt.X)/scale, vMaxY=v.Max(pt=>pt.Y)/scale;
                    if(vMaxX-vMinX<40 || vMaxY-vMinY<40)continue;
                    // Skip the main outer remainder spanning to right+top margin if it covers >35% of sheet
                    if(area>(options.SheetWidthMm*options.SheetHeightMm)*0.35)continue;
                    pockets.Add(new Pocket(-1,sheetIndex,vMinX,vMinY,vMaxX,vMaxY,false));
                }
            }
        }
        return pockets.OrderBy(p=>p.MinX).ThenByDescending(p=>p.Width*p.Height)
            .ToList();
    }

    private static IEnumerable<double> Rotations(PartDefinition part,double current,int step)
    {
        double norm=PlacementGeometry.Normalize(current);
        yield return norm;
        foreach(double a in AdaptiveAngleHelper.GetCoarseAngles(part,step))
            if(Math.Abs(norm-a)>0.35 && Math.Abs(360.0-Math.Abs(norm-a))>0.35)
                yield return a;
    }

    internal static IEnumerable<(double X,double Y)> Positions(
        Pocket pocket,Bounds2D moving,double gap,
        IReadOnlyList<NestingPlacement> parts,int movingIndex)
    {
        double minX=pocket.MinX+gap,maxX=pocket.MaxX-moving.Width-gap;
        double minY=pocket.MinY+gap,maxY=pocket.MaxY-moving.Height-gap;
        if(maxX<minX||maxY<minY)yield break;
        // Core positions of the cavity itself are guaranteed; neighbour
        // anchors only fill the remaining slots. Otherwise anchors of parts
        // standing left of the pocket push the cavity's own positions out of
        // the truncated list and interior placements become unreachable.
        var xsCore=new List<double>{minX,maxX,(minX+maxX)/2};
        var ysCore=new List<double>{minY,maxY,(minY+maxY)/2};
        for(int i=1;i<8;i++)
        {
            xsCore.Add(minX+(maxX-minX)*i/8);
            ysCore.Add(minY+(maxY-minY)*i/8);
        }
        var xsNb=new SortedSet<double>();
        var ysNb=new SortedSet<double>();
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
                if(x>=minX&&x<=maxX)xsNb.Add(x);
            foreach(var y in yt)
                if(y>=minY&&y<=maxY)ysNb.Add(y);
        }
        foreach(var v in xsNb)if(xsCore.Count<23)xsCore.Add(v);
        foreach(var v in ysNb)if(ysCore.Count<23)ysCore.Add(v);
        xsCore.Sort();ysCore.Sort();
        var xSorted=xsCore.Take(23).ToArray();
        var ySorted=ysCore.Take(23).ToArray();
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

    /// <summary>
    /// Cross-sheet interlock: when the search needed two sheets, try to pull
    /// every second-sheet part into the first sheet's real-contour pockets,
    /// notches and mouths. Bounding boxes may overlap the host — only exact
    /// CUT geometry (CanPlace/LayoutSafety) decides. The source is returned
    /// unchanged unless ALL donor parts find a verified home.
    /// </summary>
    public sealed record MergeOutcome(NestingResult Layout,int Merged,int Evaluations,bool MergedToOne);

    public static MergeOutcome TryMergeToFirstSheet(NestingResult source,
        TimeSpan budget,int rotationStep=90,Action<string>? report=null,
        CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(source.Sheets.Count!=2||budget<=TimeSpan.Zero)
            return new MergeOutcome(source,0,0,false);
        var watch=Stopwatch.StartNew();
        var working=Copy(source);
        var target=working.Sheets[0];
        var options=working.Options;
        var donors=working.Sheets[1].Placements.ToArray();
        working.Sheets[1].Placements.Clear();
        int evaluations=0,merged=0;
        var plan=BuildHostPlan(donors,options,watch,budget,cancellationToken);
        // Hosts (parts whose cavities take other donors) go first, largest first.
        var pending=new List<NestingPlacement>(donors
            .OrderByDescending(d=>plan.ContainsKey(d.Id)?1:0)
            .ThenByDescending(d=>{var b=PlacementGeometry.PlacedCutBounds(d);
                return b.Width*b.Height;}));
        var bans=new Dictionary<Guid,HashSet<(long,long,int)>>();
        for(int pass=0;pass<4&&pending.Count>0;pass++)
        {
            bool progressed=false;
            foreach(var donor in pending.ToArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(watch.Elapsed>=budget)break;
                var occupants=plan.TryGetValue(donor.Id,out var list)
                    ?list.Where(o=>pending.Any(p=>p.Id==o.Id)).ToList()
                    :new List<NestingPlacement>();
                var bansHere=bans.TryGetValue(donor.Id,out var b)?b:
                    bans[donor.Id]=new HashSet<(long,long,int)>();
                var placedNow=new List<NestingPlacement>();
                var home=PlaceWithLookahead(donor,occupants,target.Placements,
                    options,rotationStep,bansHere,watch,budget,
                    ref evaluations,cancellationToken);
                if(home==null&&occupants.Count>0)
                {
                    // A host with unplaced occupants must not take a position
                    // where its occupants cannot follow — that buries the
                    // cavity. Defer the host to a later pass instead.
                    continue;
                }
                if(home!=null)
                {
                    target.Placements.Add(home.Value.Host);
                    placedNow.Add(home.Value.Host);
                    foreach(var occSpot in home.Value.OccupantSpots)
                    {
                        target.Placements.Add(occSpot);
                        placedNow.Add(occSpot);
                    }
                }
                else
                {
                    // Fallback: single eviction, then group cascade (old path).
                    var spot=FindInterlockSpot(donor,target.Placements,options,
                        rotationStep,watch,budget,ref evaluations,cancellationToken);
                    NestingPlacement? evicted=null,evictedSpot=null;
                    if(spot==null)
                    {
                        foreach(var victim in target.Placements
                            .OrderBy(v=>{var bb=PlacementGeometry.PlacedCutBounds(v);
                                return bb.Width*bb.Height;})
                            .Take(14))
                        {
                            if(watch.Elapsed>=budget)break;
                            cancellationToken.ThrowIfCancellationRequested();
                            var without=new List<NestingPlacement>(target.Placements);
                            without.Remove(victim);
                            var donorSpot=FindInterlockSpot(donor,without,options,
                                rotationStep,watch,budget,ref evaluations,cancellationToken);
                            if(donorSpot==null)continue;
                            var withDonor=new List<NestingPlacement>(without){donorSpot};
                            var victimSpot=FindInterlockSpot(victim,withDonor,options,
                                rotationStep,watch,budget,ref evaluations,cancellationToken);
                            if(victimSpot==null)continue;
                            spot=donorSpot;evicted=victim;evictedSpot=victimSpot;
                            break;
                        }
                    }
                    if(spot==null)
                    {
                        var group=CascadeGroupPlace(donor,target.Placements,options,
                            rotationStep,watch,budget,ref evaluations,cancellationToken,
                            message=>report?.Invoke(message));
                        if(group!=null)
                        {
                            spot=group.Value.Donor;
                            var groupEvicted=group.Value.Evicted;
                            var groupSpots=group.Value.EvictedSpots;
                            if(groupEvicted.Count>0)
                                foreach(var victim in groupEvicted)
                                    target.Placements.Remove(victim);
                            target.Placements.Add(spot);
                            foreach(var gs in groupSpots)target.Placements.Add(gs);
                            placedNow.Add(spot);
                            placedNow.AddRange(groupSpots);
                        }
                    }
                    if(spot==null&&occupants.Count==0)
                    {
                        // Last resort: exhaustive scan near the big hosts.
                        var deep=DeepScan(donor,target.Placements,options,rotationStep,
                            watch,TimeSpan.FromSeconds(Math.Min(8,
                                Math.Max(0,(budget-watch.Elapsed).TotalSeconds))),
                            ref evaluations,cancellationToken);
                        if(deep!=null)
                        {
                            spot=deep;
                            report?.Invoke(CoreLoc.T($"Глубокое сканирование: «{donor.Part.Name}» размещён", $"Deep scan: \"{donor.Part.Name}\" placed"));
                        }
                    }
                    if(spot==null)continue;
                    if(evicted!=null)target.Placements.Remove(evicted);
                    target.Placements.Add(spot);
                    if(evictedSpot!=null)target.Placements.Add(evictedSpot);
                    placedNow.Add(spot);
                    if(evictedSpot!=null)placedNow.Add(evictedSpot);
                }
                var doneIds=placedNow.Select(p=>p.Id).ToHashSet();
                pending.RemoveAll(p=>doneIds.Contains(p.Id));
                merged+=placedNow.Count;
                progressed=true;
                report?.Invoke(CoreLoc.T(
                    $"Слияние листов: {merged}/{donors.Length} — «{donor.Part.Name}»" + (occupants.Count>0?$" (+{placedNow.Count-1} жилец)":""),
                    $"Sheet merge: {merged}/{donors.Length} — \"{donor.Part.Name}\"" + (occupants.Count>0?$" (+{placedNow.Count-1} nested)":"")));
            }
            if(!progressed)break;
        }
        if(pending.Count>0)
        {
            report?.Invoke(CoreLoc.T($"Слияние листов: не разместились {pending.Count}: ", $"Sheet merge: {pending.Count} unplaced: ")+
                string.Join(", ",pending.Select(p=>p.Part.Name).Take(3)));
            return new MergeOutcome(source,merged,evaluations,false);
        }
        if(!LayoutSafety.ValidateAll(working,out var reason)||
           working.TotalCount!=source.TotalCount)
            return new MergeOutcome(source,merged,evaluations,false);
        if(working.Sheets.Count>1&&working.Sheets[1].Placements.Count==0)
            working.Sheets.RemoveAt(1);
        return new MergeOutcome(working,merged,evaluations,true);
    }

    /// <summary>Host placement with occupant lookahead: a cavity host is
    /// accepted only at a position where every paired occupant also gets a
    /// verified spot. Occupant failure bans the host position.</summary>
    private static (NestingPlacement Host,List<NestingPlacement> OccupantSpots)?
        PlaceWithLookahead(NestingPlacement host,List<NestingPlacement> occupants,
        IReadOnlyList<NestingPlacement> placed,NestingOptions options,int rotationStep,
        HashSet<(long,long,int)> bans,Stopwatch watch,TimeSpan budget,
        ref int evaluations,CancellationToken ct)
    {
        foreach(var (x,y,angle,mirrored) in GenerateProposals(host,placed,options,
            rotationStep,watch,budget,ct))
        {
            if(watch.Elapsed>=budget)break;
            ct.ThrowIfCancellationRequested();
            var key=((long)Math.Round(x*10),(long)Math.Round(y*10),
                (int)Math.Round(angle));
            if(bans.Contains(key))continue;
            var hostCand=host with{OriginX=x,OriginY=y,RotationDegrees=angle,
                Mirrored=mirrored,SheetIndex=0};
            evaluations++;
            if(!CanPlace(hostCand,placed,-1,options,0))continue;
            if(occupants.Count==0)
                return (hostCand,new List<NestingPlacement>());
            var trial=new List<NestingPlacement>(placed){hostCand};
            var occSpots=new List<NestingPlacement>();
            bool ok=true;
            foreach(var occ in occupants)
            {
                var occSpot=FindInterlockSpot(occ,trial,options,rotationStep,
                    watch,budget,ref evaluations,ct);
                if(occSpot==null){ok=false;break;}
                trial.Add(occSpot);
                occSpots.Add(occSpot);
            }
            if(!ok){bans.Add(key);continue;}
            return (hostCand,occSpots);
        }
        return null;
    }

    /// <summary>Geometric compatibility of host-occupant pairs among the
    /// donors: occupant O gets a verified anchor inside/into host H's cavity
    /// on a virtual sheet. Only parts with a real cavity can host.</summary>
    private static Dictionary<Guid,List<NestingPlacement>> BuildHostPlan(
        IReadOnlyList<NestingPlacement> donors,NestingOptions options,
        Stopwatch watch,TimeSpan budget,CancellationToken ct)
    {
        var plan=new Dictionary<Guid,List<NestingPlacement>>();
        double sheetW=options.SheetWidthMm;
        foreach(var host in donors)
        {
            if(watch.Elapsed>=budget)break;
            // Quick cavity pre-filter: a host needs meaningful emptiness.
            NestingShape shape;
            try{shape=NestingPolygonGeometry.Build(host.Part,0,false);}
            catch(InvalidDataException){continue;}
            if(shape.MaterialAreaMm2>shape.Bounds.Width*shape.Bounds.Height*0.9)
                continue;
            var occupants=new List<NestingPlacement>();
            foreach(var occ in donors)
            {
                if(ReferenceEquals(occ,host))continue;
                ct.ThrowIfCancellationRequested();
                if(watch.Elapsed>=budget)break;
                foreach(double hostAngle in new[]{0.0,90.0})
                {
                    var hostHere=host with{OriginX=options.MarginMm,
                        OriginY=options.MarginMm,
                        RotationDegrees=hostAngle,SheetIndex=0};
                    var virtualPlaced=new List<NestingPlacement>{hostHere};
                    var ok=false;
                    foreach(var (x,y,angle,mirrored) in GenerateProposals(occ,
                        virtualPlaced,options,90,watch,budget,ct))
                    {
                        var candidate=occ with{OriginX=x,OriginY=y,
                            RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0};
                        if(CanPlace(candidate,virtualPlaced,-1,options,0)){ok=true;break;}
                    }
                    if(ok){occupants.Add(occ);break;}
                }
            }
            if(occupants.Count>0)plan[host.Id]=occupants;
        }
        return plan;
    }

    /// <summary>Best verified home for one donor among already-placed parts:
    /// closed cavities (inside / hang-through the mouth) and notch interlocks
    /// against every placed neighbour, all 90-degree orientations.</summary>
    private static NestingPlacement? FindInterlockSpot(NestingPlacement donor,
        IReadOnlyList<NestingPlacement> placed,NestingOptions options,int rotationStep,
        Stopwatch watch,TimeSpan budget,ref int evaluations,CancellationToken ct)
    {
        // Cheapest (leftmost) positions first; the exact validator decides.
        NestingPlacement? best=null;
        double bestCost=double.PositiveInfinity;
        int validCount=0,attempted=0;
        foreach(var (x,y,angle,mirrored) in GenerateProposals(
            donor,placed,options,rotationStep,watch,budget,ct))
        {
            if(watch.Elapsed>=budget||validCount>=2||attempted>=400)break;
            ct.ThrowIfCancellationRequested();
            var candidate=donor with{OriginX=x,OriginY=y,
                RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0};
            evaluations++;attempted++;
            if(!CanPlace(candidate,placed,-1,options,0))continue;
            double cost=x*8+y*.12;
            if(cost<bestCost){bestCost=cost;best=candidate;}
            validCount++;
        }
        return best;
    }

    /// <summary>All deduplicated candidate anchors for one donor against the
    /// current placements, ordered cheapest (leftmost) first.</summary>
    private static List<(double X,double Y,double Angle,bool Mirrored)> GenerateProposals(
        NestingPlacement donor,IReadOnlyList<NestingPlacement> placed,NestingOptions options,
        int rotationStep,Stopwatch watch,TimeSpan budget,CancellationToken ct)
    {
        var coarse = AdaptiveAngleHelper.GetCoarseAngles(donor.Part,rotationStep).ToList();
        if(rotationStep<90 && placed.Count>0 && AdaptiveAngleHelper.IsPromisingForFineAngleSearch(donor.Part))
        {
            foreach(var host in placed.Take(4))
            foreach(double ra in AdaptiveAngleHelper.GetRelativeEdgeAlignmentAngles(donor.Part,host,rotationStep))
                if(!coarse.Any(a=>Math.Abs(a-ra)<0.5))coarse.Add(ra);
        }
        var angles=coarse.ToArray();
        var mirrors=donor.Part.AllowAutoMirror?new[]{false,true}:new[]{false};
        var pockets=FindPockets(placed,0);
        var seen=new HashSet<(long,long,int,bool)>();
        var proposals=new List<(double X,double Y,double Angle,bool Mirrored)>();
        double gap=options.GapMm+.16;
        void Add(double x,double y,double angle,bool mirrored)
        {
            var bound=PlacementGeometry.RotatedCutBounds(donor.Part,angle,mirrored);
            if(x<options.MarginMm-1e-7||y<options.MarginMm-1e-7||
               x+bound.Width>options.SheetWidthMm-options.MarginMm+1e-7||
               y+bound.Height>options.SheetHeightMm-options.MarginMm+1e-7)return;
            if(!seen.Add(((long)Math.Round(x*10),(long)Math.Round(y*10),
                (int)Math.Round(angle),mirrored)))return;
            proposals.Add((x,y,angle,mirrored));
        }
        // Partial insertions of a part into a cavity from all four sides: the
        // inserted share of the cavity depth varies 45/75/100 %, so a too-long
        // door hangs through an open mouth or a too-wide strip reaches into a
        // recess while its tail stays outside.
        void AddInsertions(double minX,double minY,double maxX,double maxY,
            double w,double h,double angle,bool mirrored)
        {
            double cw=maxX-minX,ch=maxY-minY;
            bool lateral=w<=cw-2*gap&&w>0;
            bool vertical=h<=ch-2*gap&&h>0;
            foreach(var f in new[]{0.45,0.75,1.0})
            {
                if(vertical||f*ch>=h)
                {
                    double y=maxY-f*ch;
                    if(y>=minY+h*0.05)
                    {
                        if(lateral){Add(minX+gap,y,angle,mirrored);
                            Add(maxX-w-gap,y,angle,mirrored);}
                        else Add(minX,y,angle,mirrored);
                    }
                    double y2=minY+f*ch-h;
                    if(y2<=maxY-h*0.05)
                    {
                        if(lateral){Add(minX+gap,y2,angle,mirrored);
                            Add(maxX-w-gap,y2,angle,mirrored);}
                        else Add(minX,y2,angle,mirrored);
                    }
                }
                if(f*cw>=w&&(vertical||w>h))
                {
                    double x=maxX-f*cw;
                    if(x>=minX+w*0.05)
                    {
                        if(vertical){Add(x,minY+gap,angle,mirrored);
                            Add(x,maxY-h-gap,angle,mirrored);}
                        else Add(x,minY,angle,mirrored);
                    }
                    double x2=minX+f*cw-w;
                    if(x2<=maxX-w*0.05)
                    {
                        if(vertical){Add(x2,minY+gap,angle,mirrored);
                            Add(x2,maxY-h-gap,angle,mirrored);}
                        else Add(x2,minY,angle,mirrored);
                    }
                }
            }
        }
        foreach(var angle in angles)
        foreach(var mirrored in mirrors)
        {
            if(watch.Elapsed>=budget)break;
            var dims=PlacementGeometry.RotatedCutBounds(donor.Part,angle,mirrored);
            // 1. Real-contour pockets: frame openings and open channels.
            foreach(var pocket in pockets)
            {
                if(watch.Elapsed>=budget)break;
                double inX1=pocket.MinX+gap,inX2=pocket.MaxX-dims.Width-gap;
                double inY1=pocket.MinY+gap,inY2=pocket.MaxY-dims.Height-gap;
                bool fitsInside=inX2>=inX1&&inY2>=inY1;
                if(pocket.Closed)
                {
                    if(fitsInside)
                    {
                        // Proven grid+neighbour-anchor generator adapts to
                        // parts already nested in the same cavity.
                        foreach(var (x,y) in Positions(pocket,dims,gap,placed,-1))
                        {
                            if(watch.Elapsed>=budget)break;
                            Add(x,y,angle,mirrored);
                        }
                    }
                    else
                    {
                        // Hang-through the mouth (direction unknown — try all
                        // four sides with partial insertion depths).
                        AddInsertions(pocket.MinX,pocket.MinY,pocket.MaxX,pocket.MaxY,
                            dims.Width,dims.Height,angle,mirrored);
                    }
                }
                else
                {
                    // Open channel/notch: systematic insertions from all four
                    // sides — the part may stick out through the open side;
                    // exact CUT contours decide whether material clashes.
                    AddInsertions(pocket.MinX,pocket.MinY,pocket.MaxX,pocket.MaxY,
                        dims.Width,dims.Height,angle,mirrored);
                }
            }
            // 2. Sheet corners: cheap anchors independent of placed parts.
            Add(options.MarginMm,options.MarginMm,angle,mirrored);
            Add(options.SheetWidthMm-options.MarginMm-dims.Width,options.MarginMm,angle,mirrored);
            Add(options.MarginMm,options.SheetHeightMm-options.MarginMm-dims.Height,angle,mirrored);
            Add(options.SheetWidthMm-options.MarginMm-dims.Width,
                options.SheetHeightMm-options.MarginMm-dims.Height,angle,mirrored);
            // 3. Notch interlocks against every placed neighbour: flush at
            //    each side plus 40 % comb slide-ins. CanPlace checks the real
            //    CUT contours, so bbox overlap is allowed where material is not.
            foreach(var f in placed)
            {
                if(watch.Elapsed>=budget)break;
                var b=PlacementGeometry.PlacedCutBounds(f);
                Add(b.MaxX+gap,b.MinY,angle,mirrored);
                Add(b.MaxX+gap,b.MaxY-dims.Height,angle,mirrored);
                Add(b.MinX-dims.Width-gap,b.MinY,angle,mirrored);
                Add(b.MinX-dims.Width-gap,b.MaxY-dims.Height,angle,mirrored);
                Add(b.MinX,b.MaxY+gap,angle,mirrored);
                Add(b.MaxX-dims.Width,b.MaxY+gap,angle,mirrored);
                Add(b.MinX,b.MinY-dims.Height-gap,angle,mirrored);
                Add(b.MaxX-dims.Width,b.MinY-dims.Height-gap,angle,mirrored);
                double slideW=0.4*(dims.Width+gap),slideH=0.4*(dims.Height+gap);
                Add(b.MaxX+gap-slideW,b.MinY,angle,mirrored);
                Add(b.MinX-dims.Width-gap+slideW,b.MinY,angle,mirrored);
                Add(b.MinX,b.MaxY+gap-slideH,angle,mirrored);
                Add(b.MinX,b.MinY-dims.Height-gap+slideH,angle,mirrored);
            }
        }
        return proposals.OrderBy(p=>p.X*8+p.Y*.12).ToList();
    }

    /// <summary>Exhaustive local search for a stuck donor: a dense grid over
    /// the bounding boxes of the largest placed parts (plus adjacency bands),
    /// all 90-degree orientations. Answers definitively whether ANY verified
    /// interlock position exists near the big hosts.</summary>
    private static NestingPlacement? DeepScan(NestingPlacement donor,
        IReadOnlyList<NestingPlacement> placed,NestingOptions options,int rotationStep,
        Stopwatch watch,TimeSpan budget,ref int evaluations,CancellationToken ct,
        double stepMm=20)
    {
        var hosts=placed.OrderByDescending(p=>
        {
            var b=PlacementGeometry.PlacedCutBounds(p);
            return b.Width*b.Height;
        }).Take(6);
        var angles=AdaptiveAngleHelper.GetCoarseAngles(donor.Part,rotationStep);
        var mirrors=donor.Part.AllowAutoMirror?new[]{false,true}:new[]{false};
        NestingPlacement? best=null;
        double bestCost=double.PositiveInfinity;
        double gap=options.GapMm+.16;
        foreach(var host in hosts)
        {
            var hb=PlacementGeometry.PlacedCutBounds(host);
            foreach(var angle in angles)
            foreach(var mirrored in mirrors)
            {
                if(watch.Elapsed>=budget)return best;
                ct.ThrowIfCancellationRequested();
                var dims=PlacementGeometry.RotatedCutBounds(donor.Part,angle,mirrored);
                double x1=Math.Max(options.MarginMm,hb.MinX-dims.Width-gap);
                double x2=Math.Min(options.SheetWidthMm-options.MarginMm-dims.Width,
                    hb.MaxX+gap);
                double y1=Math.Max(options.MarginMm,hb.MinY-dims.Height-gap);
                double y2=Math.Min(options.SheetHeightMm-options.MarginMm-dims.Height,
                    hb.MaxY+gap);
                if(x2<x1||y2<y1)continue;
                for(double y=y1;y<=y2+1e-7;y+=stepMm)
                for(double x=x1;x<=x2+1e-7;x+=stepMm)
                {
                    if(watch.Elapsed>=budget)return best;
                    ct.ThrowIfCancellationRequested();
                    var candidate=donor with{OriginX=x,OriginY=y,
                        RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0};
                    evaluations++;
                    if(!CanPlace(candidate,placed,-1,options,0))continue;
                    double cost=x*8+y*.12;
                    if(cost<bestCost){bestCost=cost;best=candidate;}
                }
            }
        }
        return best;
    }

    /// <summary>Group cascade: when no direct home exists, walk the cheapest
    /// anchors and count the blockers (placed parts whose dilated bbox clashes
    /// with the donor there). A position blocked by 1-3 parts becomes a plan:
    /// evict the blockers, home the donor, then re-home every evicted part by
    /// the same candidate generator. Anything fails — full rollback.</summary>
    private static (NestingPlacement Donor,List<NestingPlacement> Evicted,
        List<NestingPlacement> EvictedSpots)? CascadeGroupPlace(NestingPlacement donor,
        IReadOnlyList<NestingPlacement> placed,NestingOptions options,int rotationStep,
        Stopwatch watch,TimeSpan budget,ref int evaluations,CancellationToken ct,
        Action<string>? report)
    {
        double dilate=options.GapMm+.16;
        int groupTries=0;
        foreach(var (x,y,angle,mirrored) in GenerateProposals(
            donor,placed,options,rotationStep,watch,budget,ct))
        {
            if(watch.Elapsed>=budget||groupTries>=24)break;
            ct.ThrowIfCancellationRequested();
            var bound=PlacementGeometry.RotatedCutBounds(donor.Part,angle,mirrored);
            double dx1=x,dy1=y,dx2=x+bound.Width,dy2=y+bound.Height;
            var blockers=new List<NestingPlacement>();
            foreach(var f in placed)
            {
                var b=PlacementGeometry.PlacedCutBounds(f);
                if(dx2+dilate<=b.MinX||b.MaxX+dilate<=dx1||
                   dy2+dilate<=b.MinY||b.MaxY+dilate<=dy1)continue;
                blockers.Add(f);
                if(blockers.Count>5)break;
            }
            if(blockers.Count==0||blockers.Count>5)continue;
            groupTries++;
            var without=placed.Where(p=>!blockers.Contains(p)).ToList();
            var donorCandidate=donor with{OriginX=x,OriginY=y,
                RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0};
            evaluations++;
            if(!CanPlace(donorCandidate,without,-1,options,0))continue;
            // Re-home the evicted parts, largest first, against the new layout.
            var homes=new List<NestingPlacement>();
            var current=new List<NestingPlacement>(without){donorCandidate};
            bool ok=true;
            foreach(var victim in blockers.OrderByDescending(v=>
            {
                var b=PlacementGeometry.PlacedCutBounds(v);
                return b.Width*b.Height;
            }))
            {
                if(watch.Elapsed>=budget){ok=false;break;}
                var home=FindInterlockSpot(victim,current,options,rotationStep,
                    watch,budget,ref evaluations,ct);
                if(home==null){ok=false;break;}
                current.Add(home);homes.Add(home);
            }
            if(!ok)continue;
            report?.Invoke(CoreLoc.T($"Каскад: вытеснено {blockers.Count}, «{donor.Part.Name}» установлен", $"Cascade: relocated {blockers.Count}, \"{donor.Part.Name}\" placed"));
            return (donorCandidate,blockers,homes);
        }
        return null;
    }

    /// <summary>
    /// Cross-sheet pocket &amp; gap migration for 2+ sheets. Moves parts from later
    /// sheets into verified cavities (holes and open notches) and free gaps of
    /// earlier sheets, compacting the remaining donor sheets afterwards.
    /// </summary>
    public static MergeOutcome MigrateAcrossSheets(NestingResult source,
        TimeSpan budget,int rotationStep=90,Action<string>? report=null,
        CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(source.Sheets.Count<2||budget<=TimeSpan.Zero)
            return new MergeOutcome(source,0,0,false);
        var watch=Stopwatch.StartNew();
        var working=Copy(source);
        var options=working.Options;
        double gap=options.GapMm+.16;
        long gapKey=(long)Math.Round(gap*NestingPolygonGeometry.Scale);
        var nfpCache=new ConcurrentDictionary<(NestingShape,NestingShape,long),NestPoint[]>();
        int evaluations=0,moved=0;

        for(int donorIdx=working.Sheets.Count-1;donorIdx>=1;donorIdx--)
        {
            if(watch.Elapsed>=budget)break;
            var donorSheet=working.Sheets[donorIdx];
            if(donorSheet.Placements.Count==0)continue;

            // Prioritize larger parts first so they claim large cavities before
            // small strips fragment them, breaking ties by rightmost MaxX to
            // free up the right edge of the donor sheet.
            var donors=donorSheet.Placements
                .OrderByDescending(p=>{var b=PlacementGeometry.PlacedCutBounds(p);return b.Width*b.Height;})
                .ThenByDescending(p=>PlacementGeometry.PlacedCutBounds(p).MaxX)
                .ToList();

            for(int targetIdx=0;targetIdx<donorIdx;targetIdx++)
            {
                if(watch.Elapsed>=budget||donors.Count==0)break;
                var targetSheet=working.Sheets[targetIdx];
                var pockets=FindPockets(targetSheet.Placements,targetIdx,options);
                if(pockets.Count==0)continue;

                // Precompute solid-part AABBs (>= 94% fill) on targetSheet for fast rejection,
                // and track non-rectangular parts (< 94% fill) for NFP zipper interlocking.
                var solidBounds=new List<(int Index,Bounds2D Box)>(targetSheet.Placements.Count);
                var nonSolidTargets=new List<(int Index,NestingPlacement Placement,Bounds2D Box,NestingShape Shape)>(targetSheet.Placements.Count);
                for(int idx=0;idx<targetSheet.Placements.Count;idx++)
                {
                    var tp=targetSheet.Placements[idx];
                    var tb=PlacementGeometry.PlacedCutBounds(tp);
                    if(tp.Part.Bounds.Width*tp.Part.Bounds.Height>0)
                    {
                        try
                        {
                            var sh=NestingPolygonGeometry.Build(tp.Part,tp.RotationDegrees,tp.Mirrored);
                            double boxArea=sh.Bounds.Width*sh.Bounds.Height;
                            if(boxArea>0 && sh.MaterialAreaMm2>=boxArea*0.94)
                                solidBounds.Add((idx,tb));
                            else
                                nonSolidTargets.Add((idx,tp,tb,sh));
                        }
                        catch { solidBounds.Add((idx,tb)); }
                    }
                }

                foreach(var donor in donors.ToArray())
                {
                    if(watch.Elapsed>=budget)break;
                    cancellationToken.ThrowIfCancellationRequested();

                    bool placed=false;
                    foreach(var pocket in pockets)
                    {
                        if(watch.Elapsed>=budget||placed)break;
                        foreach(var degrees in Rotations(donor.Part,donor.RotationDegrees,rotationStep))
                        {
                            if(placed)break;
                            foreach(bool mirrored in donor.Part.AllowAutoMirror
                                ?new[]{donor.Mirrored,!donor.Mirrored}
                                :new[]{donor.Mirrored})
                            {
                                var dims=PlacementGeometry.RotatedCutBounds(donor.Part,degrees,mirrored);
                                if(pocket.Width<dims.Width+2*gap||
                                   pocket.Height<dims.Height+2*gap)continue;

                                NestingShape? movingShape=null;
                                try { movingShape=NestingPolygonGeometry.Build(donor.Part,degrees,mirrored); }
                                catch { }

                                double pMinX=pocket.MinX+gap,pMaxX=pocket.MaxX-dims.Width-gap;
                                double pMinY=pocket.MinY+gap,pMaxY=pocket.MaxY-dims.Height-gap;
                                var candidateCoords=new List<(double X,double Y)>(128);
                                var seenCoords=new HashSet<(long,long)>();
                                void AddCoord(double cx,double cy)
                                {
                                    if(cx<pMinX-0.05||cx>pMaxX+0.05||cy<pMinY-0.05||cy>pMaxY+0.05)return;
                                    double sx=Math.Clamp(cx,pMinX,pMaxX);
                                    double sy=Math.Clamp(cy,pMinY,pMaxY);
                                    long qx=(long)Math.Round(sx*10),qy=(long)Math.Round(sy*10);
                                    if(seenCoords.Add((qx,qy)))
                                        candidateCoords.Add((qx/10.0,qy/10.0));
                                }

                                // 1. Pairwise NFP zipper contacts against concave/notched parts inside the pocket.
                                if(movingShape!=null && nonSolidTargets.Count>0)
                                {
                                    var zipperPts=new List<(double X,double Y,bool OverlapsBox)>();
                                    foreach(var nt in nonSolidTargets)
                                    {
                                        if(watch.Elapsed>=budget)break;
                                        if(nt.Index==pocket.Owner)continue;
                                        if(nt.Box.MaxX<pocket.MinX-gap||nt.Box.MinX>pocket.MaxX+gap||
                                           nt.Box.MaxY<pocket.MinY-gap||nt.Box.MinY>pocket.MaxY+gap)continue;
                                        var key=(nt.Shape,movingShape,gapKey);
                                        var nfp=nfpCache.GetOrAdd(key,
                                            static k=>IrregularNestingOptimizer.BuildNfpCandidates(
                                                k.Item1,k.Item2,k.Item3/NestingPolygonGeometry.Scale,84));
                                        int addedFromNt=0;
                                        foreach(var v in nfp)
                                        {
                                            double nx=nt.Placement.OriginX+v.X;
                                            double ny=nt.Placement.OriginY+v.Y;
                                            if(nx<pMinX-0.05||nx>pMaxX+0.05||ny<pMinY-0.05||ny>pMaxY+0.05)continue;
                                            bool boxOverlap=nx<nt.Box.MaxX+options.GapMm&&nx+dims.Width+options.GapMm>nt.Box.MinX&&
                                                ny<nt.Box.MaxY+options.GapMm&&ny+dims.Height+options.GapMm>nt.Box.MinY;
                                            zipperPts.Add((nx,ny,boxOverlap));
                                            if(++addedFromNt>=48)break;
                                        }
                                    }
                                    foreach(var zp in zipperPts.Where(z=>z.OverlapsBox).Take(48))
                                        AddCoord(zp.X,zp.Y);
                                    foreach(var zp in zipperPts.Where(z=>!z.OverlapsBox).Take(24))
                                        AddCoord(zp.X,zp.Y);
                                }

                                // 2. Even stride-sampled grid across the full pocket width (no left-edge bias).
                                var gridPts=Positions(pocket,dims,gap,targetSheet.Placements,-1).ToList();
                                const int maxGridSample=75;
                                if(gridPts.Count<=maxGridSample)
                                {
                                    foreach(var (gx,gy) in gridPts) AddCoord(gx,gy);
                                }
                                else
                                {
                                    for(int i=0;i<maxGridSample;i++)
                                    {
                                        int idx=(int)((long)i*gridPts.Count/maxGridSample);
                                        AddCoord(gridPts[idx].X,gridPts[idx].Y);
                                    }
                                }

                                int posChecks=0;
                                foreach(var (x,y) in candidateCoords)
                                {
                                    if(watch.Elapsed>=budget||posChecks>=120)break;
                                    cancellationToken.ThrowIfCancellationRequested();

                                    bool hitSolid=false;
                                    for(int s=0;s<solidBounds.Count;s++)
                                    {
                                        var sb=solidBounds[s];
                                        if(sb.Index==pocket.Owner)continue;
                                        if(x<sb.Box.MaxX+options.GapMm-0.05 && x+dims.Width+options.GapMm-0.05>sb.Box.MinX &&
                                           y<sb.Box.MaxY+options.GapMm-0.05 && y+dims.Height+options.GapMm-0.05>sb.Box.MinY)
                                        {
                                            hitSolid=true;
                                            break;
                                        }
                                    }
                                    if(hitSolid)continue;

                                    posChecks++;
                                    var candidate=donor with
                                    {
                                        OriginX=x,OriginY=y,
                                        RotationDegrees=degrees,Mirrored=mirrored,
                                        SheetIndex=targetIdx
                                    };
                                    evaluations++;
                                    if(!CanPlace(candidate,targetSheet.Placements,-1,options,targetIdx))
                                        continue;
                                    int newIdx=targetSheet.Placements.Count;
                                    targetSheet.Placements.Add(candidate);
                                    var candBox=PlacementGeometry.PlacedCutBounds(candidate);
                                    if(movingShape!=null && movingShape.Bounds.Width*movingShape.Bounds.Height>0 &&
                                       movingShape.MaterialAreaMm2<movingShape.Bounds.Width*movingShape.Bounds.Height*0.94)
                                    {
                                        nonSolidTargets.Add((newIdx,candidate,candBox,movingShape));
                                    }
                                    else
                                    {
                                        solidBounds.Add((newIdx,candBox));
                                    }
                                    donorSheet.Placements.Remove(donor);
                                    donors.Remove(donor);
                                    moved++;
                                    placed=true;
                                    break;
                                }
                                if(placed)break;
                            }
                        }
                    }
                }
                if(moved>0)
                    report?.Invoke(CoreLoc.T($"Перенесено в карманы ранних листов: {moved}", $"Migrated into earlier sheet pockets: {moved}"));
            }

            // Phase 2: move remaining donors into open/free areas of earlier sheets
            // (e.g., an empty upper half of Sheet 0 or freed space after pocket compaction).
            for(int targetIdx=0;targetIdx<donorIdx;targetIdx++)
            {
                if(watch.Elapsed>=budget||donors.Count==0)break;
                var targetSheet=working.Sheets[targetIdx];
                var targetBoxes=targetSheet.Placements
                    .Select(PlacementGeometry.PlacedCutBounds)
                    .ToList();
                var xs=new SortedSet<double>{options.MarginMm};
                var ys=new SortedSet<double>{options.MarginMm};
                foreach(var tb in targetBoxes)
                {
                    xs.Add(tb.MaxX+gap);
                    xs.Add(tb.MinX);
                    ys.Add(tb.MaxY+gap);
                    ys.Add(tb.MinY);
                }

                foreach(var donor in donors.ToArray())
                {
                    if(watch.Elapsed>=budget)break;
                    cancellationToken.ThrowIfCancellationRequested();
                    bool placed=false;
                    foreach(var degrees in Rotations(donor.Part,donor.RotationDegrees,rotationStep))
                    {
                        if(placed)break;
                        foreach(bool mirrored in donor.Part.AllowAutoMirror
                            ?new[]{donor.Mirrored,!donor.Mirrored}
                            :new[]{donor.Mirrored})
                        {
                            var dims=PlacementGeometry.RotatedCutBounds(donor.Part,degrees,mirrored);
                            double maxAllowedX=options.SheetWidthMm-options.MarginMm-dims.Width;
                            double maxAllowedY=options.SheetHeightMm-options.MarginMm-dims.Height;
                            if(maxAllowedX<options.MarginMm||maxAllowedY<options.MarginMm)continue;

                            int checks=0;
                            foreach(double y in ys.ToArray())
                            {
                                if(y>maxAllowedY+1e-6||placed||checks>=60)break;
                                foreach(double x in xs.ToArray())
                                {
                                    if(x>maxAllowedX+1e-6||checks>=60)break;
                                    bool hit=false;
                                    for(int k=0;k<targetBoxes.Count;k++)
                                    {
                                        var tb=targetBoxes[k];
                                        if(x<tb.MaxX+options.GapMm-0.05 && x+dims.Width+options.GapMm-0.05>tb.MinX &&
                                           y<tb.MaxY+options.GapMm-0.05 && y+dims.Height+options.GapMm-0.05>tb.MinY)
                                        { hit=true; break; }
                                    }
                                    if(hit)continue;
                                    checks++;
                                    var candidate=donor with
                                    {
                                        OriginX=x,OriginY=y,
                                        RotationDegrees=degrees,Mirrored=mirrored,
                                        SheetIndex=targetIdx
                                    };
                                    evaluations++;
                                    if(!CanPlace(candidate,targetSheet.Placements,-1,options,targetIdx))
                                        continue;
                                    targetSheet.Placements.Add(candidate);
                                    var nb=PlacementGeometry.PlacedCutBounds(candidate);
                                    targetBoxes.Add(nb);
                                    xs.Add(nb.MaxX+gap);
                                    ys.Add(nb.MaxY+gap);
                                    donorSheet.Placements.Remove(donor);
                                    donors.Remove(donor);
                                    moved++;
                                    placed=true;
                                    break;
                                }
                            }
                            if(placed)break;
                        }
                    }
                }
            }
        }

        var compactedSheets=new List<NestingSheet>();
        for(int i=0;i<working.Sheets.Count;i++)
        {
            if(working.Sheets[i].Placements.Count==0)continue;
            int newIdx=compactedSheets.Count;
            var s=new NestingSheet{Index=newIdx};
            foreach(var p in working.Sheets[i].Placements)
                s.Placements.Add(p with{SheetIndex=newIdx});
            compactedSheets.Add(s);
        }
        working.Sheets.Clear();
        working.Sheets.AddRange(compactedSheets);

        if(moved==0||!LayoutSafety.ValidateAll(working,out _)||
           working.TotalCount!=source.TotalCount)
            return new MergeOutcome(source,0,evaluations,false);

        return new MergeOutcome(working,moved,evaluations,working.Sheets.Count==1);
    }
}
