using System.Diagnostics;

namespace Consysto.Nesting.Core;

public enum AlnsDestroyOperator
{
    RandomRemoval,
    SpatialCluster,
    LargestFirst,
    ExposedEdge,
    RelatedBySize,
    EvacuateSheet,
    MultiSheetGlobal,
    EjectionChain
}

public enum AlnsRepairOperator
{
    GreedyArea,
    BottomLeft,
    RegretTwo,
    PreservePositions,
    FullRepack,
    ContourPocketRepair
}

public sealed record AlnsOperatorScore(string Name,double Weight,int Used,int Rewarded);

public sealed record AdaptiveAlnsProgress(int Iterations,int AcceptedWorse,
    int Improvements,int Sheets,double LargestCleanRemnantMm2,
    string Stage,NestingResult? Layout=null);

public sealed record AdaptiveAlnsOutcome(
    NestingResult Layout,int Iterations,int AcceptedWorse,int Improvements,
    NestingQualityMetrics Quality,
    IReadOnlyList<AlnsOperatorScore> DestroyOperators,
    IReadOnlyList<AlnsOperatorScore> RepairOperators);

/// <summary>
/// Adaptive Large Neighborhood Search on the actual sheet layout:
/// - Adaptive neighborhood sizing (grows under stagnation, contracts on improvement).
/// - Multi-sheet global destroy/repair (jointly rebuilds trailing + earlier sheets
///   trying to eliminate the trailing sheet first).
/// - Ejection-chain displacement moves (depth up to 3) to break local geometric locks.
/// - Contour-pocket anchors and adaptive coarse rotation steps.
/// </summary>
public static class AdaptiveAlnsSearch
{
    private readonly record struct Removal(NestingPlacement Placement,int OldSheet);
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
        int adaptationSegment=35,
        int rotationStep=90)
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

        var globalClock=Stopwatch.StartNew();
        int workerCount=(budget>=TimeSpan.FromMilliseconds(350)&&Environment.ProcessorCount>=4&&incumbent.TotalCount>=4)
            ?Math.Clamp(Environment.ProcessorCount/2,2,10)
            :1;

        var outcomes=new (NestingResult Best,NestingQualityMetrics Quality,int Iterations,int AcceptedWorse,int Improvements,IReadOnlyList<AlnsOperatorScore> DestroyWeights,IReadOnlyList<AlnsOperatorScore> RepairWeights)[workerCount];
        Parallel.For(0,workerCount,new ParallelOptions{CancellationToken=cancellationToken,MaxDegreeOfParallelism=workerCount},workerIdx=>
        {
            int seed=workerIdx==0?randomSeed:unchecked(randomSeed+workerIdx*7919);
            outcomes[workerIdx]=RunSingleWorker(
                incumbent,options,budget,globalClock,
                workerIdx==0?progress:null,
                cancellationToken,seed,adaptationSegment,rotationStep);
        });

        cancellationToken.ThrowIfCancellationRequested();
        var chosen=outcomes[0];
        int totalIterations=0,totalAcceptedWorse=0,totalImprovements=0;
        for(int i=0;i<workerCount;i++)
        {
            var o=outcomes[i];
            totalIterations+=o.Iterations;
            totalAcceptedWorse+=o.AcceptedWorse;
            totalImprovements+=o.Improvements;
            if(i>0 &&
               (o.Best.Sheets.Count<chosen.Best.Sheets.Count ||
                (o.Best.Sheets.Count==chosen.Best.Sheets.Count && o.Quality.Objective+1e-6<chosen.Quality.Objective)))
            {
                chosen=o;
            }
        }
        if(!LayoutSafety.ValidateAll(chosen.Best,out var reason) ||
           chosen.Best.TotalCount!=incumbent.TotalCount)
            throw new InvalidDataException("Best ALNS solution failed final validation: "+reason);
        static IReadOnlyList<AlnsOperatorScore> MergeOperatorScores(
            IReadOnlyList<AlnsOperatorScore> chosenList,
            IEnumerable<IReadOnlyList<AlnsOperatorScore>> allLists)
        {
            var merged=new List<AlnsOperatorScore>(chosenList.Count);
            for(int idx=0;idx<chosenList.Count;idx++)
            {
                var c=chosenList[idx];
                int used=0,rewarded=0;
                foreach(var l in allLists)
                {
                    used+=l[idx].Used;
                    rewarded+=l[idx].Rewarded;
                }
                merged.Add(new AlnsOperatorScore(c.Name,c.Weight,used,rewarded));
            }
            return merged;
        }
        var mergedDestroy=workerCount==1?chosen.DestroyWeights:MergeOperatorScores(chosen.DestroyWeights,outcomes.Select(o=>o.DestroyWeights));
        var mergedRepair=workerCount==1?chosen.RepairWeights:MergeOperatorScores(chosen.RepairWeights,outcomes.Select(o=>o.RepairWeights));
        progress?.Invoke(new AdaptiveAlnsProgress(totalIterations,totalAcceptedWorse,
            totalImprovements,chosen.Best.Sheets.Count,chosen.Quality.LargestCleanEdgeRemnantMm2,
            CoreLoc.T("ALNS · поиск завершён", "ALNS · search finished")));
        return new AdaptiveAlnsOutcome(chosen.Best,totalIterations,totalAcceptedWorse,totalImprovements,
            chosen.Quality,mergedDestroy,mergedRepair);
    }

    private static (NestingResult Best,NestingQualityMetrics Quality,int Iterations,int AcceptedWorse,int Improvements,IReadOnlyList<AlnsOperatorScore> DestroyWeights,IReadOnlyList<AlnsOperatorScore> RepairWeights) RunSingleWorker(
        NestingResult incumbent,NestingOptions options,TimeSpan budget,Stopwatch clock,
        Action<AdaptiveAlnsProgress>? progress,CancellationToken cancellationToken,
        int randomSeed,int adaptationSegment,int rotationStep)
    {
        var best=incumbent;
        var current=incumbent;
        var bestQuality=NestingQuality.Measure(best);
        double bestScore=bestQuality.Objective;
        double currentScore=bestScore;
        var destroyWeights=new Weights<AlnsDestroyOperator>();
        var repairWeights=new Weights<AlnsRepairOperator>();
        var random=new Random(randomSeed);
        int iterations=0,acceptedWorse=0,improvements=0;
        double stockArea=options.SheetWidthMm*options.SheetHeightMm;
        double temperature=Math.Max(100,stockArea*12);
        double minTemperature=Math.Max(.01,stockArea*.0001);
        var lastProgress=clock.Elapsed;
        var lastImprovement=clock.Elapsed;

        // Adaptive neighborhood sizing state
        double neighborhoodFraction=0.10;
        int itersSinceImprove=0;
        int consecutiveFailures=0;

        while(clock.Elapsed<budget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            iterations++;
            var (destroy,di)=destroyWeights.Choose(random);
            var (repair,ri)=repairWeights.Choose(random);

            bool isTargetedMultiSheet=destroy is AlnsDestroyOperator.EvacuateSheet or AlnsDestroyOperator.MultiSheetGlobal;
            int attemptSliceMs=destroy==AlnsDestroyOperator.EjectionChain || isTargetedMultiSheet ? 380 : 220;
            TimeSpan deadline=clock.Elapsed+TimeSpan.FromMilliseconds(attemptSliceMs);
            if(deadline>budget)deadline=budget;

            AttemptResult? trial;
            if(destroy==AlnsDestroyOperator.EjectionChain)
            {
                trial=TryEjectionChain(current,random,options,rotationStep,clock,deadline,cancellationToken);
            }
            else
            {
                var removed=SelectRemovals(current,destroy,random,neighborhoodFraction);
                if(repair!=AlnsRepairOperator.FullRepack &&
                   repair!=AlnsRepairOperator.ContourPocketRepair &&
                   !isTargetedMultiSheet &&
                   removed.Count>Math.Max(4,(int)Math.Ceiling(current.TotalCount*.14)))
                {
                    removed=removed.Take(Math.Max(4,(int)Math.Ceiling(current.TotalCount*.14))).ToList();
                }

                if(repair==AlnsRepairOperator.FullRepack)
                {
                    trial=Repack(current,removed,random,options,rotationStep,clock,deadline,cancellationToken);
                }
                else if(destroy==AlnsDestroyOperator.MultiSheetGlobal && current.Sheets.Count>=2)
                {
                    // First try collapsing onto Sheets.Count - 1 sheets (sheet elimination goal).
                    var effectiveRepair=AlnsRepairOperator.ContourPocketRepair;
                    trial=PartialRepair(current,removed,effectiveRepair,random,options,rotationStep,
                        clock,deadline,cancellationToken,dropLastEmptyFirst:true);
                    if(trial is not {IsComplete:true} && clock.Elapsed<deadline)
                    {
                        trial=PartialRepair(current,removed,repair,random,options,rotationStep,
                            clock,deadline,cancellationToken,dropLastEmptyFirst:false);
                    }
                }
                else
                {
                    trial=PartialRepair(current,removed,repair,random,options,rotationStep,
                        clock,deadline,cancellationToken,dropLastEmptyFirst:false);
                }
            }

            double reward=.2;
            bool attemptComplete=false;
            if(trial is {IsComplete:true} &&
               LayoutSafety.ValidateAll(trial.Layout,out _))
            {
                attemptComplete=true;
                consecutiveFailures=0;
                var candidate=trial.Layout;
                var quality=NestingQuality.Measure(candidate);
                double score=quality.Objective;
                double delta=score-currentScore;
                if(candidate.Sheets.Count<=best.Sheets.Count && score+1e-5<bestScore)
                {
                    best=candidate;bestScore=score;bestQuality=quality;
                    improvements++;reward=9;
                    lastImprovement=clock.Elapsed;
                    itersSinceImprove=0;
                    neighborhoodFraction=Math.Max(0.08,neighborhoodFraction*0.75);
                }
                else
                {
                    itersSinceImprove++;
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
            else
            {
                itersSinceImprove++;
                consecutiveFailures++;
                if(consecutiveFailures>=10)
                {
                    neighborhoodFraction=Math.Max(0.08,neighborhoodFraction*0.85);
                    consecutiveFailures=0;
                }
            }

            if(!attemptComplete && itersSinceImprove>0 && itersSinceImprove%25==0)
                neighborhoodFraction=Math.Min(0.36,neighborhoodFraction+0.04);
            else if(attemptComplete && itersSinceImprove>0 && itersSinceImprove%25==0)
                neighborhoodFraction=Math.Min(0.36,neighborhoodFraction+0.04);

            destroyWeights.Reward(di,reward);
            repairWeights.Reward(ri,reward);
            if(iterations%adaptationSegment==0)
            {
                destroyWeights.Adapt(.25);
                repairWeights.Adapt(.25);
            }
            double progressFraction=budget.TotalSeconds>0?
                Math.Clamp(clock.Elapsed.TotalSeconds/budget.TotalSeconds,0,1):1;
            temperature=Math.Max(minTemperature,
                stockArea*12*Math.Pow(.004,progressFraction));
            if(iterations%250==0 && iterations>0)
            {
                current=best;currentScore=bestScore;
            }
            if(progress!=null && clock.Elapsed-lastProgress>=TimeSpan.FromMilliseconds(900))
            {
                lastProgress=clock.Elapsed;
                progress.Invoke(new AdaptiveAlnsProgress(iterations,acceptedWorse,
                    improvements,best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    CoreLoc.T($"ALNS · {iterations} попыток · улучшений {improvements}", $"ALNS · {iterations} trials · improvements {improvements}"),
                    best));
            }
            if(budget.TotalSeconds>=6.0 &&
               iterations>=200 &&
               clock.Elapsed.TotalSeconds>=Math.Min(10.0,budget.TotalSeconds*0.30) &&
               (clock.Elapsed-lastImprovement).TotalSeconds>=Math.Clamp(budget.TotalSeconds*0.28,3.5,16.0))
            {
                progress?.Invoke(new AdaptiveAlnsProgress(iterations,acceptedWorse,
                    improvements,best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    CoreLoc.T("ALNS: раскладка стабилизировалась, перехожу к причёсыванию", "ALNS: layout stabilized, switching to remnant polishing"),
                    best));
                break;
            }
            if(iterations>=100000)break;
        }
        destroyWeights.Adapt(.25);repairWeights.Adapt(.25);
        return (best,bestQuality,iterations,acceptedWorse,improvements,
            destroyWeights.Snapshot(),repairWeights.Snapshot());
    }

    private static List<Removal> SelectRemovals(NestingResult layout,
        AlnsDestroyOperator strategy,Random rng,double neighborhoodFraction)
    {
        var all=layout.Sheets.SelectMany(sh=>sh.Placements
            .Select(p=>new Removal(p,sh.Index))).ToArray();
        int n=all.Length;
        double jitter=neighborhoodFraction*(0.85+rng.NextDouble()*0.35);
        int count=Math.Clamp((int)Math.Ceiling(n*jitter),Math.Min(n,2),Math.Min(n,32));
        if(n<=2)count=n;
        var pivot=all[rng.Next(n)];
        var anchor=PlacementGeometry.PlacedCutBounds(pivot.Placement);
        double cx=(anchor.MinX+anchor.MaxX)/2;
        double cy=(anchor.MinY+anchor.MaxY)/2;
        var effectiveStrategy=strategy==AlnsDestroyOperator.MultiSheetGlobal && layout.Sheets.Count<2
            ? AlnsDestroyOperator.ExposedEdge
            : strategy;
        var chosen=effectiveStrategy switch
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
            AlnsDestroyOperator.MultiSheetGlobal=>SelectMultiSheetGlobal(layout,rng),
            _=>all.OrderBy(_=>rng.Next()).Take(count)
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
                    .Take(Math.Min(28,Math.Max(count,smallest.Placements.Count)));
        }
        return all.OrderByDescending(x=>
            PlacementGeometry.PlacedCutBounds(x.Placement).MaxX)
            .Take(count);
    }

    private static IEnumerable<Removal> SelectMultiSheetGlobal(NestingResult layout,Random rng)
    {
        if(layout.Sheets.Count<2)return Array.Empty<Removal>();
        var list=new List<Removal>();
        var donor=layout.Sheets.LastOrDefault(s=>s.Placements.Count>0)
            ?? layout.Sheets.Where(s=>s.Placements.Count>0).OrderBy(s=>s.Placements.Count).First();

        var donorPicks=donor.Placements.Count<=14
            ? donor.Placements
            : donor.Placements.OrderByDescending(p=>PlacementGeometry.PlacedCutBounds(p).MaxX).Take(10);
        foreach(var p in donorPicks)
            list.Add(new Removal(p,donor.Index));

        var otherSheets=layout.Sheets
            .Where(s=>s.Index!=donor.Index && s.Placements.Count>=2)
            .OrderBy(_=>rng.Next())
            .Take(2);
        foreach(var sh in otherSheets)
        {
            int take=Math.Min(4,Math.Max(2,sh.Placements.Count/6));
            var exposed=sh.Placements
                .OrderByDescending(p=>PlacementGeometry.PlacedCutBounds(p).MaxX)
                .Take(take);
            foreach(var p in exposed)
                list.Add(new Removal(p,sh.Index));
        }
        return list;
    }

    private static AttemptResult? TryEjectionChain(
        NestingResult current,
        Random rng,
        NestingOptions options,
        int rotationStep,
        Stopwatch clock,
        TimeSpan deadline,
        CancellationToken token)
    {
        if(current.TotalCount<3 || clock.Elapsed>=deadline)return null;

        // Build mutable copy of sheets
        var work=new NestingResult{Options=options};
        foreach(var s in current.Sheets)
        {
            var ns=new NestingSheet{Index=s.Index};
            ns.Placements.AddRange(s.Placements);
            work.Sheets.Add(ns);
        }

        // Pick a seed placement A to move leftward or onto an earlier sheet.
        int seedSheetIdx;
        if(work.Sheets.Count>1 && rng.Next(2)==0)
        {
            seedSheetIdx=work.Sheets.Count-1;
        }
        else
        {
            seedSheetIdx=rng.Next(work.Sheets.Count);
        }
        var seedSheet=work.Sheets[seedSheetIdx];
        if(seedSheet.Placements.Count==0)return null;

        var exposedPool=seedSheet.Placements
            .Select((p,i)=>(Placement:p,Index:i,MaxX:PlacementGeometry.PlacedCutBounds(p).MaxX))
            .OrderByDescending(x=>x.MaxX)
            .Take(Math.Min(6,seedSheet.Placements.Count))
            .ToArray();
        var chosen=exposedPool[rng.Next(exposedPool.Length)];
        var seedA=chosen.Placement;
        seedSheet.Placements.RemoveAt(chosen.Index);

        var visited=new Dictionary<PartDefinition,HashSet<int>>(ReferenceEqualityComparer.Instance);
        void MarkVisited(NestingPlacement p)
        {
            if(!visited.TryGetValue(p.Part,out var set))
                visited[p.Part]=set=new HashSet<int>();
            set.Add(p.Instance);
        }
        bool IsVisited(NestingPlacement p)=>
            visited.TryGetValue(p.Part,out var set) && set.Contains(p.Instance);

        MarkVisited(seedA);

        var ejectedQueue=new Queue<(NestingPlacement Placement,int OldSheet,int Depth)>();
        // Step 1: place seedA in an earlier sheet or leftward position, allowing 0..2 blockers to be ejected.
        if(!TryPlaceWithEjection(work,seedA,seedSheetIdx,depth:0,maxBlockers:2,
            options,rotationStep,rng,clock,deadline,token,IsVisited,out var ejected1))
            return null;

        foreach(var b in ejected1)
        {
            MarkVisited(b.Placement);
            ejectedQueue.Enqueue((b.Placement,b.OldSheet,1));
        }

        int totalMoved=1;
        while(ejectedQueue.Count>0)
        {
            token.ThrowIfCancellationRequested();
            if(clock.Elapsed>=deadline || totalMoved>5)return null;

            var (cur,oldSh,depth)=ejectedQueue.Dequeue();
            var removal=new Removal(cur,oldSh);
            var cleanOpts=FindInsertions(work,removal,AlnsRepairOperator.ContourPocketRepair,
                rng,options,rotationStep,clock,deadline,token,limit:1);
            if(cleanOpts.Count>0)
            {
                work.Sheets[cleanOpts[0].Placement.SheetIndex].Placements.Add(cleanOpts[0].Placement);
                totalMoved++;
                continue;
            }
            if(depth>=3)return null;

            if(!TryPlaceWithEjection(work,cur,oldSh,depth,maxBlockers:1,
                options,rotationStep,rng,clock,deadline,token,IsVisited,out var nextEjected))
                return null;

            totalMoved++;
            foreach(var b in nextEjected)
            {
                MarkVisited(b.Placement);
                ejectedQueue.Enqueue((b.Placement,b.OldSheet,depth+1));
            }
        }

        var normalized=NormalizeNonEmptySheets(work,options);
        if(normalized.TotalCount!=current.TotalCount)return null;
        return new AttemptResult(normalized,true);
    }

    private static bool TryPlaceWithEjection(
        NestingResult work,
        NestingPlacement moving,
        int oldSheetIdx,
        int depth,
        int maxBlockers,
        NestingOptions options,
        int rotationStep,
        Random rng,
        Stopwatch clock,
        TimeSpan deadline,
        CancellationToken token,
        Func<NestingPlacement,bool> isVisited,
        out List<(NestingPlacement Placement,int OldSheet)> ejected)
    {
        ejected=new List<(NestingPlacement,int)>();
        var movingBounds=PlacementGeometry.PlacedCutBounds(moving);
        var angles=AdaptiveAngleHelper.GetCoarseAngles(moving.Part,rotationStep);
        var mirrors=moving.Part.AllowAutoMirror && !AdaptiveAngleHelper.AnalyzePart(moving.Part).IsNearRectangular
            ? new[]{moving.Mirrored,!moving.Mirrored}
            : new[]{moving.Mirrored};

        int maxTargetSheet=depth==0 && work.Sheets.Count>1 && oldSheetIdx==work.Sheets.Count-1
            ? work.Sheets.Count-2
            : Math.Min(oldSheetIdx,work.Sheets.Count-1);
        double maxAnchorX=depth==0 && maxTargetSheet==oldSheetIdx
            ? movingBounds.MaxX-12.0
            : options.SheetWidthMm-options.MarginMm;

        for(int si=0;si<=maxTargetSheet;si++)
        {
            if(clock.Elapsed>=deadline)return false;
            var sh=work.Sheets[si];
            var pockets=ContourPocketRefiner.FindPockets(sh.Placements,si,options);
            var placedBounds=sh.Placements.Select(PlacementGeometry.PlacedCutBounds).ToArray();

            foreach(double ang in angles)
            foreach(bool mir in mirrors)
            {
                if(clock.Elapsed>=deadline)return false;
                token.ThrowIfCancellationRequested();
                var dims=PlacementGeometry.RotatedCutBounds(moving.Part,ang,mir);
                if(dims.Width>options.SheetWidthMm-2*options.MarginMm+1e-7 ||
                   dims.Height>options.SheetHeightMm-2*options.MarginMm+1e-7)
                    continue;

                var candidateCoords=new List<(double X,double Y)>();
                double g=options.GapMm+.16;
                foreach(var pk in pockets)
                {
                    if(pk.Width>=dims.Width+2*g && pk.Height>=dims.Height+2*g)
                        foreach(var pos in ContourPocketRefiner.Positions(pk,dims,g,sh.Placements,-1).Take(6))
                            candidateCoords.Add(pos);
                }
                foreach(int bi in Enumerable.Range(0,placedBounds.Length).OrderBy(_=>rng.Next()).Take(10))
                {
                    var ob=placedBounds[bi];
                    candidateCoords.Add((ob.MinX,ob.MinY));
                    candidateCoords.Add((ob.MaxX+g,ob.MinY));
                    candidateCoords.Add((ob.MinX,ob.MaxY+g));
                }
                candidateCoords.Add((options.MarginMm,options.MarginMm));

                int checks=0;
                foreach(var (tx,ty) in candidateCoords)
                {
                    if(clock.Elapsed>=deadline || checks>=24)break;
                    if(tx<options.MarginMm-1e-6 || ty<options.MarginMm-1e-6 ||
                       tx+dims.Width>Math.Min(options.SheetWidthMm-options.MarginMm,maxAnchorX)+1e-6 ||
                       ty+dims.Height>options.SheetHeightMm-options.MarginMm+1e-6)
                        continue;
                    checks++;

                    var cand=moving with{OriginX=tx,OriginY=ty,RotationDegrees=ang,Mirrored=mir,SheetIndex=si};
                    var cb=PlacementGeometry.PlacedCutBounds(cand);
                    var blockers=new List<int>();
                    bool blockedByVisited=false;
                    double gap=options.GapMm+.04;

                    var pairTest=new NestingResult{Options=options};
                    var pairSheet=new NestingSheet{Index=0};
                    pairTest.Sheets.Add(pairSheet);
                    for(int j=0;j<sh.Placements.Count;j++)
                    {
                        var ob=placedBounds[j];
                        if(ob.MaxX+gap<=cb.MinX || cb.MaxX+gap<=ob.MinX ||
                           ob.MaxY+gap<=cb.MinY || cb.MaxY+gap<=ob.MinY)
                            continue;
                        pairSheet.Placements.Clear();
                        pairSheet.Placements.Add(sh.Placements[j] with{SheetIndex=0});
                        pairSheet.Placements.Add(cand with{SheetIndex=0});
                        if(!LayoutSafety.Validate(pairTest,0,out _))
                        {
                            if(isVisited(sh.Placements[j])){blockedByVisited=true;break;}
                            blockers.Add(j);
                            if(blockers.Count>maxBlockers)break;
                        }
                    }
                    if(blockedByVisited || blockers.Count>maxBlockers)continue;

                    foreach(int bi in blockers.OrderByDescending(x=>x))
                    {
                        ejected.Add((sh.Placements[bi],si));
                        sh.Placements.RemoveAt(bi);
                    }
                    sh.Placements.Add(cand);
                    return true;
                }
            }
        }
        return false;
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
        NestingOptions options,int rotationStep,Stopwatch clock,TimeSpan budget,CancellationToken token)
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
        var genes=kept.Select(x=>
        {
            double ang=PlacementGeometry.Normalize(x.Placement.RotationDegrees);
            if(rng.NextDouble()<.15)
            {
                var choices=AdaptiveAngleHelper.GetCoarseAngles(x.Placement.Part,rotationStep);
                ang=choices[rng.Next(choices.Length)];
            }
            bool mir=x.Placement.Mirrored;
            if(x.Placement.Part.AllowAutoMirror && rng.NextDouble()<.15)
                mir=!mir;
            return new FastRectanglePacker.Gene(x.Placement.Part,x.Placement.Instance,ang,mir);
        }).ToArray();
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

    private static AttemptResult? PartialRepair(
        NestingResult current,IReadOnlyList<Removal> removed,
        AlnsRepairOperator repair,Random rng,NestingOptions options,int rotationStep,
        Stopwatch clock,TimeSpan budget,CancellationToken token,bool dropLastEmptyFirst=false)
    {
        var removedSet=removed.Select(x=>(x.OldSheet,x.Placement)).ToHashSet();
        var layout=new NestingResult{Options=options};
        int maxSheetsToCopy=dropLastEmptyFirst && current.Sheets.Count>=2
            ? current.Sheets.Count-1
            : current.Sheets.Count;
        for(int si=0;si<maxSheetsToCopy;si++)
        {
            var sheet=current.Sheets[si];
            var copy=new NestingSheet{Index=sheet.Index};
            copy.Placements.AddRange(sheet.Placements.Where(
                p=>!removedSet.Contains((sheet.Index,p))));
            layout.Sheets.Add(copy);
        }
        if(dropLastEmptyFirst && layout.Sheets.Count==0)return null;

        var remaining=repair switch
        {
            AlnsRepairOperator.GreedyArea=>removed.OrderByDescending(x=>Area(x.Placement)).ToList(),
            AlnsRepairOperator.BottomLeft=>removed.OrderBy(x=>x.Placement.OriginY)
                .ThenBy(x=>x.Placement.OriginX).ToList(),
            AlnsRepairOperator.PreservePositions=>removed.OrderBy(x=>x.OldSheet)
                .ThenBy(x=>x.Placement.OriginX).ToList(),
            AlnsRepairOperator.ContourPocketRepair=>removed.OrderByDescending(x=>Area(x.Placement)).ToList(),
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
                Removal? winner=null;Option? winnerOption=null;
                double regret=double.NegativeInfinity;
                foreach(var candidate in remaining)
                {
                    var opts=FindInsertions(layout,candidate,repair,rng,options,
                        rotationStep,clock,budget,token,limit:2);
                    if(opts.Count==0)continue;
                    double gap=opts.Count>1?opts[1].Cost-opts[0].Cost:
                        Math.Max(100,Math.Abs(opts[0].Cost)*.1);
                    if(gap>regret)
                    {
                        regret=gap;winner=candidate;winnerOption=opts[0];
                    }
                }
                if(winner==null || winnerOption==null)return null;
                next=winner.Value;option=winnerOption;
            }
            else
            {
                next=remaining[0];
                option=FindInsertions(layout,next,repair,rng,options,
                    rotationStep,clock,budget,token,limit:1).FirstOrDefault();
                if(option==null)return null;
            }
            layout.Sheets[option.Placement.SheetIndex].Placements.Add(option.Placement);
            remaining.Remove(next);
        }
        var normalized=NormalizeNonEmptySheets(layout,options);
        if(normalized.TotalCount!=current.TotalCount)return null;
        return new AttemptResult(normalized,true);
    }

    private static NestingResult NormalizeNonEmptySheets(NestingResult layout,NestingOptions options)
    {
        var nonempty=layout.Sheets.Where(sh=>sh.Placements.Count>0).ToArray();
        var normalized=new NestingResult{Options=options};
        for(int i=0;i<nonempty.Length;i++)
        {
            var newSheet=new NestingSheet{Index=i};
            newSheet.Placements.AddRange(nonempty[i].Placements.Select(p=>
                p with{SheetIndex=i}));
            normalized.Sheets.Add(newSheet);
        }
        return normalized;
    }

    private static IReadOnlyList<Option> FindInsertions(
        NestingResult layout,Removal removed,AlnsRepairOperator repair,
        Random rng,NestingOptions options,int rotationStep,Stopwatch clock,TimeSpan deadline,
        CancellationToken token,int limit)
    {
        var source=removed.Placement;
        var possible=new List<Option>(700);
        var orientations=new List<(double angle,bool mirrored)>
        {
            (PlacementGeometry.Normalize(source.RotationDegrees),source.Mirrored)
        };
        var coarseAngles=AdaptiveAngleHelper.GetCoarseAngles(source.Part,rotationStep);
        bool canMirror=source.Part.AllowAutoMirror && !AdaptiveAngleHelper.AnalyzePart(source.Part).IsNearRectangular;
        foreach(double ang in coarseAngles)
        {
            orientations.Add((ang,false));
            if(canMirror)orientations.Add((ang,true));
        }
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
                double cost=InsertionScore(sheet,placement,repair,removed,options);
                int risky=BoundingProximityCount(sheet,placement,options);
                possible.Add(new Option(placement,cost+
                    risky*options.SheetWidthMm*options.SheetHeightMm*.2));
            }
        }
        if(possible.Count==0)return Array.Empty<Option>();

        var original=possible.Where(p=>
            p.Placement.SheetIndex==removed.OldSheet &&
            Math.Abs(p.Placement.OriginX-source.OriginX)<.0001 &&
            Math.Abs(p.Placement.OriginY-source.OriginY)<.0001 &&
            Math.Abs(p.Placement.RotationDegrees-source.RotationDegrees)<.0001 &&
            p.Placement.Mirrored==source.Mirrored).Take(1);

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

        if(removed.OldSheet==sheet.Index)
            Add(removed.Placement.OriginX,removed.Placement.OriginY);
        Add(options.MarginMm,options.MarginMm);

        if(repair==AlnsRepairOperator.ContourPocketRepair && sheet.Placements.Count>0)
        {
            var pockets=ContourPocketRefiner.FindPockets(sheet.Placements,sheet.Index,options);
            foreach(var pk in pockets)
            {
                if(pk.Width<dims.Width+2*gap || pk.Height<dims.Height+2*gap)continue;
                foreach(var pos in ContourPocketRefiner.Positions(pk,dims,gap,sheet.Placements,-1).Take(8))
                    Add(pos.X,pos.Y);
            }
        }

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
        var xv=SampleAxes(xs.ToArray(),Math.Min(xs.Count,14));
        var yv=SampleAxes(ys.ToArray(),Math.Min(ys.Count,14));
        foreach(var y in yv)
            foreach(var x in xv)
                Add(x,y);

        if(anchors.Count<limit)
        {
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
            var keep=anchors.Take(Math.Min(12,limit/3)).ToList();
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
