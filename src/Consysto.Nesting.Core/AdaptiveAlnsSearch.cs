using System.Diagnostics;

namespace Consysto.Nesting.Core;

public enum AlnsDestroyOperator
{
    RandomRemoval,
    SpatialCluster,
    LargestFirst,
    ExposedEdge,
    RelatedBySize,
    EvacuateSheet
}

public enum AlnsRepairOperator
{
    GreedyArea,
    BottomLeft,
    RegretTwo,
    PreservePositions,
    FullRepack
}

public sealed record AlnsOperatorScore(string Name,double Weight,int Used,int Rewarded);

public sealed record AdaptiveAlnsProgress(int Iterations,int AcceptedWorse,
    int Improvements,int Sheets,double LargestCleanRemnantMm2,
    string Stage);

public sealed record AdaptiveAlnsOutcome(
    NestingResult Layout,int Iterations,int AcceptedWorse,int Improvements,
    NestingQualityMetrics Quality,
    IReadOnlyList<AlnsOperatorScore> DestroyOperators,
    IReadOnlyList<AlnsOperatorScore> RepairOperators);

/// <summary>
/// Adaptive Large Neighborhood Search on the actual sheet layout.
/// Removes subsets of placed parts, freezes the others, and reinserts
/// the removed parts with alternative rotations, coordinates and
/// per-part permitted reflection. Destroy and repair operators have
/// independently updated roulette weights. Simulated annealing permits
/// temporary non-improving, fully valid states; the best is protected.
/// The slower FullRepack repair can rearrange ALL parts when frozen
/// neighbors block substantial improvements.
/// </summary>
public static class AdaptiveAlnsSearch
{
    private readonly record struct Address(int Sheet,int Index);
    private sealed record Removal(NestingPlacement Placement,int OldSheet);
    private sealed record Option(NestingPlacement Placement,double Cost);
    private sealed record AttemptResult(NestingResult Layout,bool IsComplete);
    private sealed class Weights<T> where T:struct,Enum
    {
        public readonly T[] Values=Enum.GetValues<T>();
        public readonly double[] Weight;
        public readonly double[] Rewards;
        public readonly int[] Uses;
        public readonly int[] TotalUses;
        public readonly int[] Rewarded;
        public Weights()
        {
            Weight=Enumerable.Repeat(1d,Values.Length).ToArray();
            Rewards=new double[Values.Length];
            Uses=new int[Values.Length];
            TotalUses=new int[Values.Length];
            Rewarded=new int[Values.Length];
        }
        public (T value,int index) Choose(Random random)
        {
            double sum=Weight.Sum(),choice=random.NextDouble()*sum;
            for(int i=0;i<Weight.Length;i++)
                if((choice-=Weight[i])<=0){Uses[i]++;TotalUses[i]++;return(Values[i],i);}
            int last=Weight.Length-1;
            Uses[last]++;TotalUses[last]++;return(Values[last],last);
        }
        public void Reward(int i,double score)
        {
            Rewards[i]+=score;
            if(score>1)Rewarded[i]++;
        }
        public void Adapt(double reaction)
        {
            for(int i=0;i<Weight.Length;i++)
            {
                if(Uses[i]>0)
                {
                    double mean=Rewards[i]/Uses[i];
                    Weight[i]=Math.Clamp(Weight[i]*(1-reaction)+reaction*mean,.15,10);
                }
                Uses[i]=0;Rewards[i]=0;
            }
        }
        public AlnsOperatorScore[] Snapshot()=>
            Values.Select((v,i)=>new AlnsOperatorScore(v.ToString(),Weight[i],
                TotalUses[i],Rewarded[i])).ToArray();
    }

    /// <summary>Metropolis acceptance probability for non-improving solutions.
    /// The deterministic uniform argument makes the annealing rule testable.</summary>
    public static bool AnnealingAccept(double currentScore,double trialScore,
        double temperature,double uniform01)
    {
        if(double.IsNaN(currentScore)||double.IsNaN(trialScore)||
           !double.IsFinite(temperature)||temperature<=0 ||
           uniform01<0||uniform01>=1)
            throw new ArgumentOutOfRangeException(nameof(temperature));
        double delta=trialScore-currentScore;
        return delta<=0 || uniform01<Math.Exp(-Math.Min(700,
            delta/temperature));
    }
    public static AdaptiveAlnsOutcome Refine(
        IReadOnlyList<PartDefinition> parts,NestingOptions options,
        NestingResult incumbent,TimeSpan budget,
        Action<AdaptiveAlnsProgress>? progress=null,
        CancellationToken cancellationToken=default,
        int randomSeed=20261120,
        int adaptationSegment=35)
    {
        if(budget<TimeSpan.Zero)throw new ArgumentOutOfRangeException(nameof(budget));
        if(adaptationSegment is <2 or >500)throw new ArgumentOutOfRangeException(nameof(adaptationSegment));
        cancellationToken.ThrowIfCancellationRequested();
        if(incumbent.Options!=options||parts.Count==0)
            throw new ArgumentException("A valid layout with matching stock options is required.");
        if(incumbent.TotalCount!=parts.Sum(p=>p.Quantity))
            throw new InvalidDataException("ALNS requires all requested instances.");
        if(!LayoutSafety.ValidateAll(incumbent,out var invalid))
            throw new InvalidDataException("ALNS cannot start from invalid layout: "+invalid);

        var best=incumbent;
        var current=incumbent;
        var bestQuality=NestingQuality.Measure(best);
        double bestScore=bestQuality.Objective;
        double currentScore=bestScore;
        var destroyWeights=new Weights<AlnsDestroyOperator>();
        var repairWeights=new Weights<AlnsRepairOperator>();
        var clock=Stopwatch.StartNew();
        var random=new Random(randomSeed);
        int iterations=0,acceptedWorse=0,improvements=0;
        double stockArea=options.SheetWidthMm*options.SheetHeightMm;
        double temperature=Math.Max(100,stockArea*12);
        double minTemperature=Math.Max(.01,stockArea*.0001);
        var lastProgress=TimeSpan.Zero;

        while(clock.Elapsed<budget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations++;
            var (destroy,di)=destroyWeights.Choose(random);
            var (repair,ri)=repairWeights.Choose(random);
            var removed=SelectRemovals(current,destroy,random);
            // Some exact-contour neighborhoods are much more expensive than
            // a full MaxRects rebuild. Keep ALNS anytime: no single attempt
            // may monopolize the entire user-selected time budget.
            if(repair!=AlnsRepairOperator.FullRepack &&
               removed.Count>Math.Max(4,(int)Math.Ceiling(current.TotalCount*.11)))
                removed=removed.Take(Math.Max(4,
                    (int)Math.Ceiling(current.TotalCount*.11))).ToList();
            TimeSpan deadline=clock.Elapsed+TimeSpan.FromMilliseconds(220);
            if(deadline>budget)deadline=budget;
            AttemptResult? trial=repair==AlnsRepairOperator.FullRepack
                ?Repack(current,removed,random,options,clock,deadline,cancellationToken)
                :PartialRepair(current,removed,repair,random,options,clock,deadline,cancellationToken);
            double reward=.2;
            if(trial is {IsComplete:true} &&
               LayoutSafety.ValidateAll(trial.Layout,out _))
            {
                var candidate=trial.Layout;
                var quality=NestingQuality.Measure(candidate);
                double score=quality.Objective;
                double delta=score-currentScore;
                if(score+1e-5<bestScore)
                {
                    best=candidate;bestScore=score;bestQuality=quality;
                    improvements++;reward=9;
                }
                if(delta<-.00001)
                {
                    current=candidate;currentScore=score;
                    reward=Math.Max(reward,5);
                }
                else if(delta<=0 || random.NextDouble()<Math.Exp(
                    -Math.Min(700,delta/Math.Max(temperature,minTemperature))))
                {
                    if(delta>.00001)acceptedWorse++;
                    current=candidate;currentScore=score;
                    reward=Math.Max(reward,delta>0?2:.8);
                }
            }
            destroyWeights.Reward(di,reward);
            repairWeights.Reward(ri,reward);
            if(iterations%adaptationSegment==0)
            {
                destroyWeights.Adapt(.25);
                repairWeights.Adapt(.25);
            }
            // Cooling depends on the elapsed fraction, not the machine's
            // iteration rate. Reheat from the best if stagnation persists.
            double progressFraction=budget.TotalSeconds>0?
                Math.Clamp(clock.Elapsed.TotalSeconds/budget.TotalSeconds,0,1):1;
            temperature=Math.Max(minTemperature,
                stockArea*12*Math.Pow(.004,progressFraction));
            if(iterations%250==0 && iterations>0)
            {
                current=best;currentScore=bestScore;
            }
            if(clock.Elapsed-lastProgress>=TimeSpan.FromMilliseconds(900))
            {
                lastProgress=clock.Elapsed;
                progress?.Invoke(new AdaptiveAlnsProgress(iterations,acceptedWorse,
                    improvements,best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    $"ALNS · {iterations} попыток · улучшений {improvements}"));
            }
            if(iterations>=100000)break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        // Adapt even a partially finished segment to expose meaningful
        // probabilities in the test/diagnostic UI.
        destroyWeights.Adapt(.25);repairWeights.Adapt(.25);
        if(!LayoutSafety.ValidateAll(best,out var reason) ||
           best.TotalCount!=incumbent.TotalCount)
            throw new InvalidDataException("Best ALNS solution failed final validation: "+reason);
        progress?.Invoke(new AdaptiveAlnsProgress(iterations,acceptedWorse,
            improvements,best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
            "ALNS · поиск завершён"));
        return new AdaptiveAlnsOutcome(best,iterations,acceptedWorse,improvements,
            bestQuality,destroyWeights.Snapshot(),repairWeights.Snapshot());
    }

    private static List<Removal> SelectRemovals(NestingResult layout,
        AlnsDestroyOperator strategy,Random rng)
    {
        var all=layout.Sheets.SelectMany(sh=>sh.Placements
            .Select(p=>new Removal(p,sh.Index))).ToArray();
        int n=all.Length;
        int count=Math.Clamp((int)Math.Ceiling(n*(.12+rng.NextDouble()*.26)),Math.Min(n,2),Math.Min(n,32));
        if(n<=2)count=n;
        var pivot=all[rng.Next(n)];
        var anchor=PlacementGeometry.PlacedCutBounds(pivot.Placement);
        double cx=(anchor.MinX+anchor.MaxX)/2;
        double cy=(anchor.MinY+anchor.MaxY)/2;
        var chosen=strategy switch
        {
            AlnsDestroyOperator.RandomRemoval=>all.OrderBy(_=>rng.Next()).Take(count),
            AlnsDestroyOperator.SpatialCluster=>all
                .OrderBy(x=>x.OldSheet==pivot.OldSheet?0:1)
                .ThenBy(x=>Distance(x.Placement,cx,cy))
                .Take(count),
            AlnsDestroyOperator.LargestFirst=>all
                .OrderByDescending(x=>Area(x.Placement))
                .ThenBy(_=>rng.Next()).Take(count),
            AlnsDestroyOperator.ExposedEdge=>all
                .OrderByDescending(x=>Math.Max(
                    PlacementGeometry.PlacedCutBounds(x.Placement).MaxX/
                        layout.Options.SheetWidthMm,
                    PlacementGeometry.PlacedCutBounds(x.Placement).MaxY/
                        layout.Options.SheetHeightMm))
                .Take(count),
            AlnsDestroyOperator.RelatedBySize=>all.OrderBy(x=>
                Math.Abs(Area(x.Placement)-Area(pivot.Placement))/
                    Math.Max(1,Area(pivot.Placement))+
                (x.OldSheet==pivot.OldSheet?0:.5))
                .Take(count),
            AlnsDestroyOperator.EvacuateSheet=>Evacuation(layout,all,count),
            _=>throw new ArgumentOutOfRangeException(nameof(strategy))
        };
        return chosen.ToList();
    }

    private static IEnumerable<Removal> Evacuation(NestingResult layout,
        Removal[] all,int count)
    {
        if(layout.Sheets.Count>1)
        {
            var smallest=layout.Sheets.Where(s=>s.Placements.Count>0)
                .OrderBy(s=>s.Placements.Count).FirstOrDefault();
            if(smallest!=null)
                return all.Where(x=>x.OldSheet==smallest.Index)
                    .Concat(all.Where(x=>x.OldSheet!=smallest.Index)
                        .OrderByDescending(x=>Area(x.Placement)))
                    .Take(Math.Max(count,smallest.Placements.Count));
        }
        return all.OrderByDescending(x=>
            PlacementGeometry.PlacedCutBounds(x.Placement).MaxX)
            .Take(count);
    }

    private static double Area(NestingPlacement p)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        return b.Width*b.Height;
    }
    private static double Distance(NestingPlacement p,double x,double y)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        double dx=(b.MinX+b.MaxX)/2-x;
        double dy=(b.MinY+b.MaxY)/2-y;
        return dx*dx+dy*dy;
    }

    private static AttemptResult? Repack(
        NestingResult current,IReadOnlyList<Removal> removed,Random rng,
        NestingOptions options,Stopwatch clock,TimeSpan budget,CancellationToken token)
    {
        if(clock.Elapsed>=budget)return null;
        token.ThrowIfCancellationRequested();
        var removedSet=removed.Select(x=>(x.OldSheet,x.Placement)).ToHashSet();
        var kept=current.Sheets.SelectMany(s=>s.Placements
            .Where(p=>!removedSet.Contains((s.Index,p)))
            .Select(p=>new Removal(p,s.Index))).ToList();
        var displaced=removed.OrderBy(_=>rng.Next()).ToList();
        foreach(var item in displaced)
            kept.Insert(rng.Next(kept.Count+1),item);
        var genes=kept.Select(x=>new FastRectanglePacker.Gene(
            x.Placement.Part,x.Placement.Instance,
            rng.NextDouble()<.12?!ToRightAngle(x.Placement):
                ToRightAngle(x.Placement))).ToArray();
        NestingResult? result;
        try
        {
            result=FastRectanglePacker.PackGenes(genes,options,
                rng.Next(5),current.Sheets.Count,token);
        }
        catch(InvalidOperationException){return null;}
        if(result==null||result.TotalCount!=current.TotalCount)return null;
        return new AttemptResult(result,true);
    }

    private static bool ToRightAngle(NestingPlacement p)=>
        Math.Abs(Math.Round(p.RotationDegrees/90))%2==1;

    private static AttemptResult? PartialRepair(
        NestingResult current,IReadOnlyList<Removal> removed,
        AlnsRepairOperator repair,Random rng,NestingOptions options,
        Stopwatch clock,TimeSpan budget,CancellationToken token)
    {
        var removedSet=removed.Select(x=>(x.OldSheet,x.Placement)).ToHashSet();
        var layout=new NestingResult{Options=options};
        foreach(var sheet in current.Sheets)
        {
            var copy=new NestingSheet{Index=sheet.Index};
            copy.Placements.AddRange(sheet.Placements.Where(
                p=>!removedSet.Contains((sheet.Index,p))));
            layout.Sheets.Add(copy);
        }
        var remaining=repair switch
        {
            AlnsRepairOperator.GreedyArea=>removed.OrderByDescending(x=>Area(x.Placement)).ToList(),
            AlnsRepairOperator.BottomLeft=>removed.OrderBy(x=>x.Placement.OriginY)
                .ThenBy(x=>x.Placement.OriginX).ToList(),
            AlnsRepairOperator.PreservePositions=>removed.OrderBy(x=>x.OldSheet)
                .ThenBy(x=>x.Placement.OriginX).ToList(),
            _=>removed.OrderBy(_=>rng.Next()).ToList()
        };
        while(remaining.Count>0)
        {
            token.ThrowIfCancellationRequested();
            if(clock.Elapsed>=budget)return null;
            Removal next;
            Option? option;
            if(repair==AlnsRepairOperator.RegretTwo)
            {
                // Highest regret first: a hard part whose second-best location
                // is far worse gets priority over easy-to-place rectangles.
                Removal? winner=null;Option? winnerOption=null;
                double regret=double.NegativeInfinity;
                foreach(var candidate in remaining)
                {
                    var opts=FindInsertions(layout,candidate,repair,rng,options,
                        clock,budget,token,limit:2);
                    if(opts.Count==0)continue;
                    double gap=opts.Count>1?opts[1].Cost-opts[0].Cost:
                        Math.Max(100,Math.Abs(opts[0].Cost)*.1);
                    if(gap>regret)
                    {
                        regret=gap;winner=candidate;winnerOption=opts[0];
                    }
                }
                if(winner==null || winnerOption==null)return null;
                next=winner;option=winnerOption;
            }
            else
            {
                next=remaining[0];
                option=FindInsertions(layout,next,repair,rng,options,
                    clock,budget,token,limit:1).FirstOrDefault();
                if(option==null)return null;
            }
            layout.Sheets[option.Placement.SheetIndex].Placements.Add(option.Placement);
            remaining.Remove(next);
        }
        // Compact empty sheets and keep every placement's explicit sheet ID in sync.
        var nonempty=layout.Sheets.Where(sh=>sh.Placements.Count>0).ToArray();
        var normalized=new NestingResult{Options=options};
        for(int i=0;i<nonempty.Length;i++)
        {
            var newSheet=new NestingSheet{Index=i};
            newSheet.Placements.AddRange(nonempty[i].Placements.Select(p=>
                p with{SheetIndex=i}));
            normalized.Sheets.Add(newSheet);
        }
        if(normalized.TotalCount!=current.TotalCount)return null;
        return new AttemptResult(normalized,true);
    }

    private static IReadOnlyList<Option> FindInsertions(
        NestingResult layout,Removal removed,AlnsRepairOperator repair,
        Random rng,NestingOptions options,Stopwatch clock,TimeSpan deadline,
        CancellationToken token,int limit)
    {
        var source=removed.Placement;
        var possible=new List<Option>(700);
        var orientations=new List<(double angle,bool mirrored)>
        {
            (source.RotationDegrees,source.Mirrored),
            (0,false),(90,false),(180,false),(270,false)
        };
        if(source.Part.AllowAutoMirror)
            orientations.AddRange(new[]{0d,90d,180d,270d}
                .Select(x=>(x,true)));
        foreach(var (angle,mirrored) in orientations.Distinct())
        {
            if(clock.Elapsed>=deadline)break;
            token.ThrowIfCancellationRequested();
            var dimensions=PlacementGeometry.RotatedCutBounds(source.Part,angle,mirrored);
            if(dimensions.Width>options.SheetWidthMm-2*options.MarginMm ||
               dimensions.Height>options.SheetHeightMm-2*options.MarginMm)
                continue;
            foreach(var sheet in layout.Sheets)
            foreach(var xy in ProposeAnchors(layout,sheet,removed,angle,mirrored,
                rng,repair,options,limit:95))
            {
                if(clock.Elapsed>=deadline)break;
                var placement=source with{OriginX=xy.X,OriginY=xy.Y,
                    RotationDegrees=angle,Mirrored=mirrored,SheetIndex=sheet.Index};
                // Cheap scoring BEFORE expensive pairwise geometric checks
                // is essential for tight 43-piece layouts with long contours.
                double cost=InsertionScore(sheet,placement,repair,removed,options);
                int risky=BoundingProximityCount(sheet,placement,options);
                possible.Add(new Option(placement,cost+
                    risky*options.SheetWidthMm*options.SheetHeightMm*.2));
            }
        }
        if(possible.Count==0)return Array.Empty<Option>();

        // Ensure at least one exactly-preserved coordinate is attempted.
        // This makes a no-change repair fast and protects the current layout
        // even when bounding boxes of concave parts overlap.
        var original=possible.Where(p=>
            p.Placement.SheetIndex==removed.OldSheet &&
            Math.Abs(p.Placement.OriginX-source.OriginX)<.0001 &&
            Math.Abs(p.Placement.OriginY-source.OriginY)<.0001 &&
            Math.Abs(p.Placement.RotationDegrees-source.RotationDegrees)<.0001 &&
            p.Placement.Mirrored==source.Mirrored).Take(1);

        // Multiple orientations remain in the queue so a cheap but
        // suboptimal 0-degree position does not crowd out a 90-degree fit.
        var contenders=possible.GroupBy(x=>(
            x.Placement.SheetIndex,x.Placement.RotationDegrees,x.Placement.Mirrored))
            .SelectMany(g=>g.OrderBy(o=>o.Cost).Take(12))
            .OrderBy(o=>o.Cost);
        var seen=new HashSet<NestingPlacement>();
        var winners=new List<Option>();
        int tried=0;
        foreach(var choice in original.Concat(contenders))
        {
            if(!seen.Add(choice.Placement))continue;
            if(clock.Elapsed>=deadline || tried>=42)break;
            token.ThrowIfCancellationRequested();
            tried++;
            var sheet=layout.Sheets[choice.Placement.SheetIndex];
            if(!CanInsert(sheet,choice.Placement,options))continue;
            winners.Add(choice);
            if(winners.Count>=Math.Max(3,limit*3))break;
        }
        return winners.OrderBy(x=>x.Cost).Take(limit).ToArray();
    }

    private static int BoundingProximityCount(NestingSheet sheet,
        NestingPlacement candidate,NestingOptions options)
    {
        var bounds=PlacementGeometry.PlacedCutBounds(candidate);
        double gap=options.GapMm+.035;
        int risky=0;
        foreach(var placed in sheet.Placements)
        {
            var other=PlacementGeometry.PlacedCutBounds(placed);
            if(bounds.MaxX+gap<=other.MinX ||
               other.MaxX+gap<=bounds.MinX ||
               bounds.MaxY+gap<=other.MinY ||
               other.MaxY+gap<=bounds.MinY)continue;
            risky++;
        }
        return risky;
    }
    private static IReadOnlyList<(double X,double Y)> ProposeAnchors(
        NestingResult layout,NestingSheet sheet,Removal removed,
        double angle,bool mirrored,Random rng,AlnsRepairOperator repair,
        NestingOptions options,int limit)
    {
        var dims=PlacementGeometry.RotatedCutBounds(removed.Placement.Part,angle,mirrored);
        double gap=options.GapMm+.075;
        var anchors=new List<(double X,double Y)>();
        var seen=new HashSet<(long,long)>();
        void Add(double x,double y)
        {
            if(!double.IsFinite(x)||!double.IsFinite(y))return;
            if(x<options.MarginMm-.000001||y<options.MarginMm-.000001||
               x+dims.Width>options.SheetWidthMm-options.MarginMm+.000001||
               y+dims.Height>options.SheetHeightMm-options.MarginMm+.000001)
                return;
            var key=((long)Math.Round(x*1000),(long)Math.Round(y*1000));
            if(seen.Add(key))anchors.Add((x,y));
        }
        // Preserve existing legal placements when possible. This is critical
        // for large-neighborhood repair: not every move has to relocate.
        if(removed.OldSheet==sheet.Index)
            Add(removed.Placement.OriginX,removed.Placement.OriginY);
        Add(options.MarginMm,options.MarginMm);

        var edges=sheet.Placements.Select(p=>
            (Placement:p,Bounds:PlacementGeometry.PlacedCutBounds(p))).ToArray();
        foreach(var item in edges)
        {
            var b=item.Bounds;
            Add(b.MaxX+gap,options.MarginMm);
            Add(options.MarginMm,b.MaxY+gap);
            Add(b.MinX,b.MaxY+gap);
            Add(b.MaxX+gap,b.MinY);
            Add(b.MinX-dims.Width-gap,b.MinY);
            Add(b.MinX,b.MinY-dims.Height-gap);
            Add(b.MaxX+gap,b.MaxY+gap);
            Add(b.MaxX-dims.Width,b.MaxY+gap);
            Add(b.MaxX+gap,b.MaxY-dims.Height);
        }

        // Two-axis combinations expose rectangular free corridors between
        // distant parts. Include x/y values from ALL placed parts before
        // considering more local contour contacts.
        var xs=new SortedSet<double>{options.MarginMm};
        var ys=new SortedSet<double>{options.MarginMm};
        foreach(var e in edges)
        {
            xs.Add(e.Bounds.MinX);
            xs.Add(e.Bounds.MaxX+gap);
            xs.Add(e.Bounds.MinX-dims.Width-gap);
            ys.Add(e.Bounds.MinY);
            ys.Add(e.Bounds.MaxY+gap);
            ys.Add(e.Bounds.MinY-dims.Height-gap);
        }
        // Keep the grid bounded on complex sheets; the other operators
        // will explore different locations over subsequent ALNS iterations.
        var xv=SampleAxes(xs.ToArray(),Math.Min(xs.Count,14));
        var yv=SampleAxes(ys.ToArray(),Math.Min(ys.Count,14));
        foreach(var y in yv)
            foreach(var x in xv)
                Add(x,y);

        if(anchors.Count<limit)
        {
            // Actual contour-vertex contact proposals let ALNS place a part
            // inside a notch or cavity, beyond its rectangular envelope.
            // They are merely proposals; final placement uses the complete
            // independent boundary/gap checker.
            var candidate=removed.Placement with{
                OriginX=0,OriginY=0,RotationDegrees=angle,Mirrored=mirrored,
                SheetIndex=sheet.Index
            };
            var movePoints=ShapeSamples(candidate,8);
            var neighbors=edges.OrderBy(x=>Distance(x.Placement,
                removed.Placement.OriginX,removed.Placement.OriginY))
                .Take(6);
            foreach(var fixedPart in neighbors)
            {
                var fixedPoints=ShapeSamples(fixedPart.Placement,10);
                foreach(var fp in fixedPoints)
                foreach(var mp in movePoints)
                {
                    double x=fp.X-mp.X,y=fp.Y-mp.Y;
                    Add(x+gap,y);Add(x-gap,y);
                    Add(x,y+gap);Add(x,y-gap);
                    if(anchors.Count>=limit*2)break;
                }
                if(anchors.Count>=limit*2)break;
            }
        }
        if(anchors.Count>limit)
        {
            // Preserve priority anchors (old position and sheet corners);
            // draw a stratified sample from the remaining candidates.
            var keep=anchors.Take(Math.Min(8,limit/4)).ToList();
            var remainder=anchors.Skip(keep.Count).ToArray();
            foreach(var p in SampleAxes(remainder,limit-keep.Count))
                keep.Add(p);
            anchors=keep;
        }
        if(repair==AlnsRepairOperator.BottomLeft)
            anchors.Sort((a,b)=>a.Y!=b.Y?a.Y.CompareTo(b.Y):a.X.CompareTo(b.X));
        else if(repair==AlnsRepairOperator.PreservePositions)
            anchors.Sort((a,b)=>
                (Math.Abs(a.X-removed.Placement.OriginX)+Math.Abs(a.Y-removed.Placement.OriginY))
                .CompareTo(Math.Abs(b.X-removed.Placement.OriginX)+
                           Math.Abs(b.Y-removed.Placement.OriginY)));
        else if(repair==AlnsRepairOperator.RegretTwo)
            anchors=anchors.OrderBy(_=>rng.Next()).ToList();
        return anchors;
    }

    private static T[] SampleAxes<T>(IReadOnlyList<T> values,int maximum)
    {
        if(maximum<=0)return Array.Empty<T>();
        if(values.Count<=maximum)return values.ToArray();
        return Enumerable.Range(0,maximum).Select(i=>
            values[(int)((long)i*(values.Count-1)/Math.Max(1,maximum-1))]).ToArray();
    }

    private static (double X,double Y)[] ShapeSamples(NestingPlacement p,int max)
    {
        var samples=new List<(double X,double Y)>();
        foreach(var e in PlacementGeometry.OnSheet(p).Where(x=>x.Layer=="CUT"))
        {
            if(e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Line)
            {
                samples.Add((e.X,e.Y));samples.Add((e.X2,e.Y2));
            }
            else if(e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Circle ||
                    e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Arc)
            {
                double start=e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Circle?
                    0:e.StartDegrees;
                double sweep=e.Kind==Consysto.FlatPattern.Geometry.ElementKind.Circle?
                    360:e.SweepDegrees;
                for(int i=0;i<4;i++)
                {
                    double angle=(start+sweep*i/4)*Math.PI/180;
                    samples.Add((e.X+e.Radius*Math.Cos(angle),
                        e.Y+e.Radius*Math.Sin(angle)));
                }
            }
            if(samples.Count>=250)break;
        }
        return SampleAxes(samples.Distinct().ToArray(),max);
    }

    private static bool CanInsert(NestingSheet sheet,NestingPlacement candidate,
        NestingOptions options)
    {
        var b=PlacementGeometry.PlacedCutBounds(candidate);
        if(b.MinX<options.MarginMm-1e-7||b.MinY<options.MarginMm-1e-7||
           b.MaxX>options.SheetWidthMm-options.MarginMm+1e-7||
           b.MaxY>options.SheetHeightMm-options.MarginMm+1e-7)
            return false;
        var closePair=new NestingResult{Options=options};
        var pairSheet=new NestingSheet{Index=sheet.Index};
        closePair.Sheets.Add(pairSheet);
        foreach(var other in sheet.Placements)
        {
            var o=PlacementGeometry.PlacedCutBounds(other);
            double distance=options.GapMm+.04;
            if(o.MaxX+distance<=b.MinX || b.MaxX+distance<=o.MinX ||
               o.MaxY+distance<=b.MinY || b.MaxY+distance<=o.MinY)
                continue;
            pairSheet.Placements.Clear();
            pairSheet.Placements.Add(other);
            pairSheet.Placements.Add(candidate);
            if(!LayoutSafety.Validate(closePair,sheet.Index,out _))
                return false;
        }
        return true;
    }

    private static double InsertionScore(NestingSheet sheet,
        NestingPlacement candidate,AlnsRepairOperator repair,
        Removal original,NestingOptions options)
    {
        var b=PlacementGeometry.PlacedCutBounds(candidate);
        double maxX=b.MaxX,maxY=b.MaxY;
        foreach(var part in sheet.Placements)
        {
            var placed=PlacementGeometry.PlacedCutBounds(part);
            maxX=Math.Max(maxX,placed.MaxX);
            maxY=Math.Max(maxY,placed.MaxY);
        }
        double usableWidth=Math.Max(0,options.SheetWidthMm-2*options.MarginMm);
        double usableHeight=Math.Max(0,options.SheetHeightMm-2*options.MarginMm);
        double right=Math.Max(0,options.SheetWidthMm-options.MarginMm-maxX);
        double top=Math.Max(0,options.SheetHeightMm-options.MarginMm-maxY);
        double edgeStrip=Math.Max(right>=100?right*usableHeight:0,
            top>=100?top*usableWidth:0);
        double envelope=maxX*maxY;
        // Sheet count is fixed by the partially rebuilt solution.
        // A small preference for earlier sheets helps empty trailing sheets.
        double sheetPreference=sheet.Index*options.SheetWidthMm*8;
        return repair switch
        {
            AlnsRepairOperator.BottomLeft=>b.MinY*options.SheetWidthMm+b.MinX+
                sheetPreference,
            AlnsRepairOperator.PreservePositions=>
                Math.Abs(b.MinX-original.Placement.OriginX)*100+
                Math.Abs(b.MinY-original.Placement.OriginY)*100+
                (sheet.Index==original.OldSheet?0:100000)+envelope*.0001,
            AlnsRepairOperator.RegretTwo=>envelope-edgeStrip*10+sheetPreference,
            _=>envelope-edgeStrip*10+sheetPreference
        };
    }
}
