using Clipper2Lib;
using System.Diagnostics;

namespace Consysto.Nesting.Core;

public sealed record IrregularNestingSettings(
    int Trials=5,int RotationStepDegrees=90,int MaxCandidatesPerPlacement=240,
    int TimeLimitSeconds=30,int MaxVerticesForNfp=160);

public sealed record IrregularNestingProgress(
    int Trial,int Trials,int Sheets,double UtilizationPercent,string Message);

public sealed record IrregularNestingOutcome(
    NestingResult Layout,double MaterialAreaMm2,double UtilizationPercent,
    int Attempts,bool ImprovedOverShelf,bool UsedShelfFallback);

/// <summary>Polygon-aware nesting: NFP/Minkowski contact candidates, deterministic multi-trial
/// ordering/rotations, Clipper2 geometric filtering and independent LayoutSafety gate.
/// Never changes the source analytic DXF and never returns a layout worse than safe shelf.</summary>
public static class IrregularNestingOptimizer
{
    private const double Scale=NestingPolygonGeometry.Scale;
    private const double PolygonGuardMm=0.16; // Covers flattening and µm quantization.
    private readonly record struct Instance(PartDefinition Part,int InstanceIndex,double Area);
    private readonly record struct Candidate(double X,double Y);
    private sealed record Placed(NestingPlacement Placement,NestingShape Shape,Paths64 Buffered);

    public static IrregularNestingOutcome Optimize(
        IEnumerable<PartDefinition> parts,NestingOptions options,
        IrregularNestingSettings? settings=null,
        Action<IrregularNestingProgress>? report=null,
        CancellationToken cancellationToken=default,NestingResult? seedLayout=null)
    {
        settings??=new();
        if(settings.Trials is <1 or >30 || settings.RotationStepDegrees is <1 or >180 ||
           360%settings.RotationStepDegrees!=0 || settings.MaxCandidatesPerPlacement is <20 or >3000 ||
           settings.TimeLimitSeconds is <2 or >600 || settings.MaxVerticesForNfp is <8 or >1000)
            throw new ArgumentOutOfRangeException(nameof(settings),"Недопустимые параметры оптимизатора.");
        var sources=parts.ToArray();
        long count=sources.Sum(p=>(long)p.Quantity);
        if(count is <1 or >1000)throw new ArgumentException(
            "В текущей версии геометрического оптимизатора поддерживается от 1 до 1000 заготовок.");
        if(sources.Select(p=>(p.Material.Trim().ToUpperInvariant(),Math.Round(p.ThicknessMm,4))).Distinct().Count()>1)
            throw new InvalidOperationException("Нельзя смешивать материалы и толщины.");
        foreach(var p in sources)
            if(p.Quantity<1)throw new ArgumentException("Недопустимое количество деталей.");

        var stopwatch=Stopwatch.StartNew();
        var angles=Enumerable.Range(0,360/settings.RotationStepDegrees)
            .Select(i=>(double)(i*settings.RotationStepDegrees)).ToArray();
        var shapes=new Dictionary<(PartDefinition part,double angle,bool mirrored),NestingShape>();
        foreach(var part in sources)
        foreach(var angle in angles)
        foreach(bool reflected in part.AllowAutoMirror?new[]{false,true}:new[]{false})
        {
            cancellationToken.ThrowIfCancellationRequested();
            var shape=NestingPolygonGeometry.Build(part,angle,reflected);
            shapes[(part,angle,reflected)]=shape;
        }
        var instances=sources.SelectMany(p=>Enumerable.Range(1,p.Quantity)
            .Select(i=>new Instance(p,i,shapes[(p,0,false)].MaterialAreaMm2))).ToArray();
        double totalArea=instances.Sum(i=>i.Area);
        NestingResult? fallback=null;
        try
        {
            var shelf=ShelfNesting.Place(sources,options);
            if(LayoutSafety.ValidateAll(shelf,out _))fallback=shelf;
        }
        catch(InvalidOperationException){ /* Rotated parts may still fit the sheet. */ }

        var shelfBaseline=fallback;
        // A fast multi-start MaxRects seed explores global orders and rotations
        // before NFP. It may solve feasible one-sheet jobs that the greedy NFP
        // prematurely split over several sheets.
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var maxRects=FastRectanglePacker.Pack(sources,options,120);
            if(LayoutSafety.ValidateAll(maxRects,out _) &&
               (fallback==null||Score(maxRects)+1e-6<Score(fallback)))
                fallback=maxRects;
        }
        catch(InvalidOperationException){ /* Leave NFP to handle concave packing. */ }
        // An existing user-edited valid layout is a valuable incumbent:
        // optimization must not discard a manually discovered compact packing.
        if(seedLayout!=null && seedLayout.Options==options &&
           seedLayout.TotalCount==count && LayoutSafety.ValidateAll(seedLayout,out _) &&
           (fallback==null||Score(seedLayout)<Score(fallback)))
            fallback=seedLayout;
        NestingResult? best=fallback;
        double bestScore=best==null?double.PositiveInfinity:Score(best);
        int attempt=0;
        // Exact-contour improvement must run before the one-sheet early
        // return. Otherwise MaxRects dominates and internal cutouts stay empty.
        if(best?.Sheets.Count==1 && count>=2 &&
           settings.TimeLimitSeconds>=10)
        {
            double available=settings.TimeLimitSeconds-stopwatch.Elapsed.TotalSeconds;
            double pocketSeconds=Math.Min(12,Math.Max(1.5,available*.21));
            if(available>pocketSeconds+.5)
            {
                var pockets=ContourPocketRefiner.Refine(best,
                    TimeSpan.FromSeconds(pocketSeconds),
                    rotationStep:90,
                    message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,1,totalArea/(options.SheetWidthMm*options.SheetHeightMm)*100,
                        "Контурные вложения: "+message)),
                    cancellationToken);
                if(Score(pockets.Layout)+1e-6<bestScore)
                {
                    best=pockets.Layout;
                    bestScore=Score(best);
                    report?.Invoke(new IrregularNestingProgress(
                        pockets.Evaluations,0,1,totalArea/
                        (options.SheetWidthMm*options.SheetHeightMm)*100,
                        $"Вложений в отверстия: {pockets.InsideHoles}, "+
                        $"перемещений: {pockets.Moves}; "+
                        $"полезный остаток {NestingQuality.Measure(best).LargestCleanEdgeRemnantMm2/1e6:0.###} м²"));
                }
            }
        }
        if(best!=null && count>=6 && settings.TimeLimitSeconds>=10)
        {
            // Use a bounded fraction for GA, and keep an independent budget
            // for genuinely adaptive, partially frozen-layout ALNS.
            double gaSeconds=Math.Min(16,Math.Max(2,
                (settings.TimeLimitSeconds-stopwatch.Elapsed.TotalSeconds)*.28));
            if(gaSeconds>1 && stopwatch.Elapsed.TotalSeconds+gaSeconds<
               settings.TimeLimitSeconds)
            {
                var global=GlobalNestingSearch.Refine(sources,options,best,
                    TimeSpan.FromSeconds(gaSeconds),
                    p=>report?.Invoke(new IrregularNestingProgress(p.Evaluated,0,
                        p.Sheets,totalArea/(Math.Max(1,p.Sheets)*
                            options.SheetWidthMm*options.SheetHeightMm)*100,
                        $"GA: {p.Evaluated} перестановок, "+
                        $"остаток {p.LargestRemnantMm2/1e6:0.###} м²")),
                    cancellationToken);
                attempt+=global.Evaluated;
                if(Score(global.Layout)+1e-6<bestScore)
                {
                    best=global.Layout;
                    bestScore=Score(global.Layout);
                }
            }
            double remaining=Math.Max(0,settings.TimeLimitSeconds-
                stopwatch.Elapsed.TotalSeconds);
            // Reserve time for grouped contour repairs after GA and ALNS.
            double pocketReserve=Math.Min(9,Math.Max(1.6,remaining*.22));
            double groupReserve=best?.Sheets.Count==1?
                Math.Min(12,Math.Max(2,remaining*.22)):0;
            double alnsSeconds=Math.Min(30,
                Math.Max(0,remaining-pocketReserve-groupReserve)*
                (best?.Sheets.Count==1?.95:.72));
            if(alnsSeconds>.2 && best!=null)
            {
                var alns=AdaptiveAlnsSearch.Refine(sources,options,best,
                    TimeSpan.FromSeconds(alnsSeconds),
                    p=>report?.Invoke(new IrregularNestingProgress(p.Iterations,0,
                        p.Sheets,totalArea/(Math.Max(1,p.Sheets)*
                            options.SheetWidthMm*options.SheetHeightMm)*100,
                        $"ALNS: {p.Iterations} перестроек, улучшений {p.Improvements}, "+
                        $"остаток {p.LargestCleanRemnantMm2/1e6:0.###} м²")),
                    cancellationToken);
                attempt+=alns.Iterations;
                if(Score(alns.Layout)+1e-6<bestScore)
                {
                    best=alns.Layout;
                    bestScore=Score(alns.Layout);
                }
            }
        }
        // Recheck holes after GA/ALNS: sequence changes can unlock more
        // contour-compatible placements even if a pocket pass already ran.
        if(best?.Sheets.Count==1 && count>=2 &&
           settings.TimeLimitSeconds>=10)
        {
            double remaining=settings.TimeLimitSeconds-stopwatch.Elapsed.TotalSeconds;
            if(remaining>1.5)
            {
                var pockets=ContourPocketRefiner.Refine(best,
                    TimeSpan.FromSeconds(Math.Min(9,Math.Max(1.2,remaining*.42))),
                    rotationStep:90,
                    message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,1,totalArea/
                        (options.SheetWidthMm*options.SheetHeightMm)*100,
                        "Повторное контурное переуплотнение: "+message)),
                    cancellationToken);
                attempt+=pockets.Evaluations;
                if(Score(pockets.Layout)+1e-6<bestScore)
                {
                    best=pockets.Layout;
                    bestScore=Score(best);
                }
            }
        }
        // Destroy/rebuild actual groups including pieces already nested in
        // other CUT contours. This can exchange occupants of the same opening
        // instead of stopping after the first individually feasible placement.
        if(best?.Sheets.Count==1 && count>=3 &&
           settings.TimeLimitSeconds>=10)
        {
            double remaining=settings.TimeLimitSeconds-stopwatch.Elapsed.TotalSeconds;
            if(remaining>.3)
            {
                var group=ContourGroupSearch.Refine(best,
                    TimeSpan.FromSeconds(Math.Min(12,remaining*.96)),
                    rotationStep:settings.RotationStepDegrees,
                    report:message=>report?.Invoke(new IrregularNestingProgress(
                        0,0,1,totalArea/(options.SheetWidthMm*options.SheetHeightMm)*100,
                        "Групповая контурная перестройка: "+message)),
                    cancellationToken:cancellationToken);
                attempt+=group.CandidateChecks;
                if(Score(group.Layout)+1e-6<bestScore)
                {
                    best=group.Layout;
                    bestScore=Score(best);
                }
            }
        }
        if(best?.Sheets.Count==1)
        {
            report?.Invoke(new IrregularNestingProgress(attempt,0,1,
                Math.Round(totalArea/(options.SheetWidthMm*options.SheetHeightMm)*100,2),
                "Проверенная однолистовая раскладка готова"));
            return new IrregularNestingOutcome(best,totalArea,
                totalArea/(options.SheetWidthMm*options.SheetHeightMm)*100,
                attempt,shelfBaseline==null||Score(best)+1e-6<Score(shelfBaseline),
                shelfBaseline!=null&&ReferenceEquals(best,shelfBaseline));
        }
        for(int trial=0;trial<settings.Trials;trial++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(stopwatch.Elapsed.TotalSeconds>=settings.TimeLimitSeconds&&attempt>0)break;
            attempt++;
            var ordered=Order(instances,trial).ToArray();
            var trialLayout=TryLayout(ordered,shapes,angles,options,settings,
                stopwatch,cancellationToken);
            if(Environment.GetEnvironmentVariable("CONSYSTO_NEST_DIAG")=="1")
                Console.Error.WriteLine($"[nest] trial={trial} result={(trialLayout==null?"NULL":trialLayout.Sheets.Count+" sheets score "+Score(trialLayout).ToString("0.0"))} best={bestScore:0.0}");
            if(trialLayout!=null&&LayoutSafety.ValidateAll(trialLayout,out _) &&
               Score(trialLayout)+1e-6<bestScore)
            {
                best=trialLayout;bestScore=Score(trialLayout);
            }
            if(best!=null)
                report?.Invoke(new IrregularNestingProgress(attempt,settings.Trials,
                    best.Sheets.Count,Math.Round(totalArea/(best.Sheets.Count*
                    options.SheetWidthMm*options.SheetHeightMm)*100,2),
                    $"Попытка {attempt}: {best.Sheets.Count} листов"));
        }
        if(best==null)throw new InvalidOperationException(
            "Не найдена безопасная раскладка. Возможны слишком большие детали или ограничения углов.");
        if(!LayoutSafety.ValidateAll(best,out var invalid))
            throw new InvalidDataException("Результат оптимизатора отклонён независимой проверкой: "+invalid);
        bool improved=shelfBaseline==null||Score(best)+1e-6<Score(shelfBaseline);
        return new IrregularNestingOutcome(best,totalArea,
            totalArea/(best.Sheets.Count*options.SheetWidthMm*options.SheetHeightMm)*100,
            attempt,improved,shelfBaseline!=null&&ReferenceEquals(best,shelfBaseline));
    }

    private static IEnumerable<Instance> Order(Instance[] instances,int trial)
    {
        var rng=new Random(12773+trial*191);
        return (trial%5) switch
        {
            0=>instances.OrderByDescending(p=>p.Area).ThenBy(p=>p.InstanceIndex),
            1=>instances.OrderByDescending(p=>p.Part.Bounds.Width*p.Part.Bounds.Height),
            2=>instances.OrderByDescending(p=>Math.Max(p.Part.Bounds.Width,p.Part.Bounds.Height)),
            3=>instances.OrderByDescending(p=>p.Area*(0.8+0.4*rng.NextDouble())),
            _=>instances.OrderByDescending(p=>p.Area*Math.Pow(0.65+0.7*rng.NextDouble(),2))
        };
    }

    private static double Score(NestingResult result)=>NestingQuality.Score(result);

    private static NestingResult? TryLayout(
        Instance[] sequence,Dictionary<(PartDefinition part,double angle,bool mirrored),NestingShape> shapes,
        double[] angles,NestingOptions options,IrregularNestingSettings settings,
        Stopwatch stopwatch,CancellationToken token)
    {
        var result=new NestingResult{Options=options};
        var placed=new List<List<Placed>>();
        var nfpCache=new Dictionary<(NestingShape,NestingShape,long),NestPoint[]>();
        foreach(var item in sequence)
        {
            token.ThrowIfCancellationRequested();
            if(stopwatch.Elapsed.TotalSeconds>=settings.TimeLimitSeconds && result.TotalCount>0)
                return null;
            bool inserted=false;
            for(int sheetIndex=0;sheetIndex<=result.Sheets.Count;sheetIndex++)
            {
                if(sheetIndex==result.Sheets.Count)
                {
                    result.Sheets.Add(new NestingSheet{Index=sheetIndex});
                    placed.Add(new List<Placed>());
                }
                var existing=placed[sheetIndex];
                var candidates=new List<(NestingPlacement placement,NestingShape shape,double score)>();
                foreach(double angle in angles)
                foreach(bool reflected in item.Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                {
                    var shape=shapes[(item.Part,angle,reflected)];
                    if(shape.Bounds.Width>options.SheetWidthMm-2*options.MarginMm+1e-7||
                       shape.Bounds.Height>options.SheetHeightMm-2*options.MarginMm+1e-7)
                        continue;
                    foreach(var position in Candidates(shape,existing,options,settings,
                        nfpCache,token))
                    {
                        double x=position.X,y=position.Y;
                        if(x<options.MarginMm-1e-7||y<options.MarginMm-1e-7||
                           x+shape.Bounds.Width>options.SheetWidthMm-options.MarginMm+1e-7||
                           y+shape.Bounds.Height>options.SheetHeightMm-options.MarginMm+1e-7)
                            continue;
                        var candidate=new NestingPlacement(item.Part,item.InstanceIndex,x,y,sheetIndex,angle,reflected);
                        double maxX=Math.Max(x+shape.Bounds.Width,
                            existing.Count==0?options.MarginMm:existing.Max(p=>
                                p.Placement.OriginX+p.Shape.Bounds.Width));
                        double maxY=Math.Max(y+shape.Bounds.Height,
                            existing.Count==0?options.MarginMm:existing.Max(p=>
                                p.Placement.OriginY+p.Shape.Bounds.Height));
                        double score=maxX*maxY+maxY*0.0001+x*0.000001;
                        candidates.Add((candidate,shape,score));
                    }
                }
                // Evaluate compact placements first; Clipper2 checks prevent wasting
                // expensive independent LayoutSafety verifications on obvious collisions.
                foreach(var c in candidates.OrderBy(x=>x.score)
                    .ThenBy(x=>x.placement.RotationDegrees)
                    .Take(settings.MaxCandidatesPerPlacement*angles.Length*8*(item.Part.AllowAutoMirror?2:1)))
                {
                    token.ThrowIfCancellationRequested();
                    if(!FitsByPolygons(c.placement,c.shape,existing,options))continue;
                    result.Sheets[sheetIndex].Placements.Add(c.placement);
                    if(LayoutSafety.Validate(result,sheetIndex,out _))
                    {
                        placed[sheetIndex].Add(Prepare(c.placement,c.shape,options.GapMm));
                        inserted=true;
                        break;
                    }
                    result.Sheets[sheetIndex].Placements.RemoveAt(
                        result.Sheets[sheetIndex].Placements.Count-1);
                }
                if(inserted)break;
                if(existing.Count==0)
                {
                    result.Sheets.RemoveAt(sheetIndex);placed.RemoveAt(sheetIndex);
                    return null;
                }
            }
            if(!inserted)return null;
        }
        return result;
    }

    private static Placed Prepare(NestingPlacement p,NestingShape shape,double gap)
    {
        var grown=Clipper.InflatePaths(shape.Paths,(gap+PolygonGuardMm)*Scale,
            JoinType.Round,EndType.Polygon);
        return new Placed(p,shape,Translate(grown,p.OriginX,p.OriginY));
    }

    private static bool FitsByPolygons(NestingPlacement newPlacement,NestingShape shape,
        IReadOnlyList<Placed> placed,NestingOptions options)
    {
        var bb=PlacementGeometry.PlacedCutBounds(newPlacement);
        if(bb.MinX<options.MarginMm-1e-6||bb.MinY<options.MarginMm-1e-6||
           bb.MaxX>options.SheetWidthMm-options.MarginMm+1e-6||
           bb.MaxY>options.SheetHeightMm-options.MarginMm+1e-6)return false;
        Paths64? translated=null;
        foreach(var existing in placed)
        {
            var b=PlacementGeometry.PlacedCutBounds(existing.Placement);
            double threshold=options.GapMm+PolygonGuardMm;
            if(bb.MaxX+threshold < b.MinX||b.MaxX+threshold<bb.MinX||
               bb.MaxY+threshold < b.MinY||b.MaxY+threshold<bb.MinY)continue;
            translated??=Translate(shape.Paths,newPlacement.OriginX,newPlacement.OriginY);
            if(Clipper.Intersect(translated,existing.Buffered,FillRule.NonZero).Count>0)
                return false;
        }
        return true;
    }
    private static Paths64 Translate(Paths64 paths,double dx,double dy)
    {
        long x=checked((long)Math.Round(dx*Scale)),y=checked((long)Math.Round(dy*Scale));
        var result=new Paths64();
        foreach(var path in paths)
        {
            var target=new Path64();
            foreach(var p in path)target.Add(new Point64(p.X+x,p.Y+y));
            result.Add(target);
        }
        return result;
    }
    private static IEnumerable<Candidate> Candidates(NestingShape moving,
        IReadOnlyList<Placed> existing,NestingOptions options,
        IrregularNestingSettings settings,
        Dictionary<(NestingShape,NestingShape,long),NestPoint[]> nfpCache,
        CancellationToken token)
    {
        var unique=new HashSet<(long x,long y)>();
        var candidates=new List<Candidate>();
        int cap=Math.Max(settings.MaxCandidatesPerPlacement*12,1600);
        void Add(double x,double y)
        {
            if(!double.IsFinite(x)||!double.IsFinite(y))return;
            if(x<options.MarginMm-0.01||y<options.MarginMm-0.01||
               x+moving.Bounds.Width>options.SheetWidthMm-options.MarginMm+0.01||
               y+moving.Bounds.Height>options.SheetHeightMm-options.MarginMm+0.01)return;
            long px=(long)Math.Round(x*100),py=(long)Math.Round(y*100);
            if(unique.Add((px,py))&&candidates.Count<cap)
                candidates.Add(new Candidate(px/100d,py/100d));
        }
        Add(options.MarginMm,options.MarginMm);
        if(existing.Count==0)return candidates;
        double separation=options.GapMm+PolygonGuardMm+0.04;

        // First reserve space for skyline contacts with ALL placed parts.
        // This guarantees exploration of far-away free regions and prevents
        // the first complex contour from consuming the candidate budget.
        var xGrid=new HashSet<double>{options.MarginMm};
        var yGrid=new HashSet<double>{options.MarginMm};
        foreach(var placed in existing)
        {
            var b=PlacementGeometry.PlacedCutBounds(placed.Placement);
            xGrid.Add(b.MinX);xGrid.Add(b.MaxX+separation);
            xGrid.Add(b.MinX-moving.Bounds.Width-separation);
            yGrid.Add(b.MinY);yGrid.Add(b.MaxY+separation);
            yGrid.Add(b.MinY-moving.Bounds.Height-separation);
        }
        foreach(double y in yGrid.OrderBy(x=>x))
            foreach(double x in xGrid.OrderBy(x=>x))Add(x,y);

        int anchorQuota=Math.Max(35,(cap-candidates.Count)/existing.Count);
        foreach(var placed in existing)
        {
            token.ThrowIfCancellationRequested();
            int startCount=candidates.Count;
            var p=placed.Placement;
            var fixedShape=placed.Shape;
            var key=(fixedShape,moving,(long)Math.Round(separation*Scale));
            if(!nfpCache.TryGetValue(key,out var nfpVertices))
            {
                nfpVertices=BuildNfpCandidates(fixedShape,moving,separation,
                    settings.MaxVerticesForNfp);
                nfpCache[key]=nfpVertices;
            }
            foreach(var v in Sample(nfpVertices,Math.Max(16,anchorQuota/2)))
                Add(p.OriginX+v.X,p.OriginY+v.Y);
            if(candidates.Count>=cap)break;

            var stationaryVertices=Sample(fixedShape.Vertices,Math.Min(28,settings.MaxVerticesForNfp));
            var movingVertices=Sample(moving.Vertices,Math.Min(28,settings.MaxVerticesForNfp));
            foreach(var a in stationaryVertices)
            {
                foreach(var v in movingVertices)
                {
                    double x=p.OriginX+a.X-v.X,y=p.OriginY+a.Y-v.Y;
                    Add(x+separation,y);Add(x-separation,y);
                    Add(x,y+separation);Add(x,y-separation);
                    Add(x+separation,y+separation);Add(x-separation,y-separation);
                    if(candidates.Count-startCount>=anchorQuota||candidates.Count>=cap)break;
                }
                if(candidates.Count-startCount>=anchorQuota||candidates.Count>=cap)break;
            }
            if(candidates.Count>=cap)break;
        }
        return candidates;
    }
    private static NestPoint[] BuildNfpCandidates(NestingShape fixedShape,
        NestingShape moving,double separation,int maxVertices)
    {
        if(fixedShape.Vertices.Length>maxVertices||
           moving.Vertices.Length>maxVertices)return Array.Empty<NestPoint>();
        var points=new List<NestPoint>();
        // Clipper2's MinkowskiSum operates on integer-polygons. Use each
        // normalized contour, including interior rings as candidate generators.
        foreach(var outer in fixedShape.Paths.Take(8))
        foreach(var inner in moving.Paths.Take(8))
        {
            if(outer.Count<3||inner.Count<3)continue;
            var reflected=new Path64();
            foreach(var p in inner)reflected.Add(new Point64(-p.X,-p.Y));
            var forbidden=Clipper.MinkowskiSum(reflected,outer,true);
            if(forbidden.Count==0)continue;
            var expanded=Clipper.InflatePaths(forbidden,separation*Scale,
                JoinType.Round,EndType.Polygon);
            foreach(var path in expanded)
            {
                // Sample along NFP edges, not only vertices. Curved profiles and
                // jagged polygons need additional local search anchors.
                foreach(var v in Sample(path.ToArray(),maxVertices))
                    points.Add(new NestPoint(v.X/Scale,v.Y/Scale));
            }
        }
        return points.Count>1500?Sample(points.ToArray(),1500):points.ToArray();
    }

    private static T[] Sample<T>(IReadOnlyList<T> list,int limit)
    {
        if(list.Count<=limit)return list.ToArray();
        var result=new T[limit];
        for(int i=0;i<limit;i++)result[i]=list[(int)((long)i*list.Count/limit)];
        return result;
    }
}





