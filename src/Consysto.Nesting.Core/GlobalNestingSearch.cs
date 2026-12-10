using System.Collections.Concurrent;
using System.Diagnostics;

namespace Consysto.Nesting.Core;

public sealed record GlobalSearchProgress(int Evaluated,int Generation,
    int Sheets,double LargestRemnantMm2,string Stage);

public sealed record GlobalSearchOutcome(NestingResult Layout,int Evaluated,
    int Generations,int Improvements,NestingQualityMetrics Quality);

/// <summary>
/// Reproducible Hybrid GA + large-neighborhood destroy/reinsert of sequencing,
/// orientation and permitted mirroring genes:
/// 1) Fast MaxRects screens populations and preserves diverse top elites.
/// 2) Top distinct elites are promoted to real NFP/contour evaluation + LayoutSafety.
/// 3) Large jobs (&gt; 300 parts) aggregate identical instances into macro-blocks
///    so global search scales cleanly without dropping out.
/// </summary>
public static class GlobalNestingSearch
{
    private sealed class Plan
    {
        public int[] Order;
        public double[] Angle;
        public bool[] Mirrored;
        public int Policy;
        public double Score=double.PositiveInfinity;
        public ulong Hash;

        public Plan(int[] order,double[] angle,bool[] mirrored,int policy)
        {
            Order=order;Angle=angle;Mirrored=mirrored;Policy=policy;
        }
        public Plan Clone()=>new((int[])Order.Clone(),(double[])Angle.Clone(),(bool[])Mirrored.Clone(),Policy)
            {Score=Score,Hash=Hash};
    }

    public static GlobalSearchOutcome Refine(IReadOnlyList<PartDefinition> parts,
        NestingOptions options,NestingResult incumbent,
        TimeSpan budget,Action<GlobalSearchProgress>? progress=null,
        CancellationToken cancellationToken=default,int seed=251117,
        int rotationStep=90,
        Func<IReadOnlyList<(PartDefinition Part,int Instance,double Angle,bool Mirrored)>,TimeSpan,NestingResult?>? contourEvaluator=null)
    {
        if(parts.Count==0)throw new ArgumentException("Empty source list");
        if(incumbent.TotalCount!=parts.Sum(p=>p.Quantity)) throw new InvalidDataException("Unplaced instances.");
        if(!LayoutSafety.ValidateAll(incumbent,out var reason)) throw new InvalidDataException("Invalid starting layout: "+reason);
        if(budget<TimeSpan.Zero)throw new ArgumentOutOfRangeException(nameof(budget));

        var instances=parts.SelectMany(p=>Enumerable.Range(1,p.Quantity)
            .Select(i=>(Part:p,Instance:i))).ToArray();
        if(instances.Length==0 || budget.TotalMilliseconds<25)
            return new GlobalSearchOutcome(incumbent,0,0,0,NestingQuality.Measure(incumbent));

        var timer=Stopwatch.StartNew();
        var rng=new Random(seed);

        // Reference-keyed lookup avoids collapsing pasted PartDefinitions with identical geometry.
        var instanceIndexByRef=new Dictionary<PartDefinition,Dictionary<int,int>>(
            ReferenceEqualityComparer.Instance);
        for(int i=0;i<instances.Length;i++)
        {
            if(!instanceIndexByRef.TryGetValue(instances[i].Part,out var ids))
                instanceIndexByRef[instances[i].Part]=ids=new Dictionary<int,int>();
            ids.Add(instances[i].Instance,i);
        }

        // Scalable macro-blocking for > 300 instances: group identical parts into <= ~120 macro genes.
        int blockSize=instances.Length>300
            ? Math.Max(2,(int)Math.Ceiling(instances.Length/110.0))
            : 1;
        var blocks=new List<int[]>();
        foreach(var part in parts)
        {
            var indices=new List<int>(part.Quantity);
            for(int q=1;q<=part.Quantity;q++)
                indices.Add(instanceIndexByRef[part][q]);
            for(int offset=0;offset<indices.Count;offset+=blockSize)
            {
                int take=Math.Min(blockSize,indices.Count-offset);
                blocks.Add(indices.GetRange(offset,take).ToArray());
            }
        }
        int geneCount=blocks.Count;

        // Per-part allowed orientations and mirroring capability.
        var allowedAnglesByPart=new Dictionary<PartDefinition,double[]>(ReferenceEqualityComparer.Instance);
        var canMirrorByPart=new Dictionary<PartDefinition,bool>(ReferenceEqualityComparer.Instance);
        foreach(var part in parts)
        {
            if(allowedAnglesByPart.ContainsKey(part))continue;
            var profile=AdaptiveAngleHelper.AnalyzePart(part);
            bool nearRect=profile.IsNearRectangular;
            double[] pAngles=AdaptiveAngleHelper.GetCoarseAngles(part,rotationStep);
            if(pAngles.Length>12)
                pAngles=pAngles.Take(12).ToArray();
            allowedAnglesByPart[part]=pAngles;
            canMirrorByPart[part]=part.AllowAutoMirror && !nearRect;
        }

        // Map incumbent layout into initial macro-gene plan.
        var blockOrderList=new List<int>(geneCount);
        var blockAdded=new bool[geneCount];
        var blockAngles=new double[geneCount];
        var blockMirrors=new bool[geneCount];
        var allowedAnglesByGene=new double[geneCount][];
        var canMirrorByGene=new bool[geneCount];
        for(int g=0;g<geneCount;g++)
        {
            var part=instances[blocks[g][0]].Part;
            allowedAnglesByGene[g]=allowedAnglesByPart[part];
            canMirrorByGene[g]=canMirrorByPart[part];
        }

        var instanceToBlock=new int[instances.Length];
        for(int g=0;g<geneCount;g++)
            foreach(int instIdx in blocks[g])
                instanceToBlock[instIdx]=g;

        foreach(var sheet in incumbent.Sheets)
        foreach(var placed in sheet.Placements)
        {
            if(!instanceIndexByRef.TryGetValue(placed.Part,out var idMap) ||
               !idMap.TryGetValue(placed.Instance,out int instIdx))
                continue;
            int g=instanceToBlock[instIdx];
            if(!blockAdded[g])
            {
                blockAdded[g]=true;
                blockOrderList.Add(g);
                blockAngles[g]=PlacementGeometry.Normalize(placed.RotationDegrees);
                blockMirrors[g]=canMirrorByGene[g] && placed.Mirrored;
                if(!allowedAnglesByGene[g].Any(a=>Math.Abs(a-blockAngles[g])<1e-5))
                    allowedAnglesByGene[g]=allowedAnglesByGene[g].Append(blockAngles[g]).ToArray();
            }
        }
        for(int g=0;g<geneCount;g++)
        {
            if(!blockAdded[g])blockOrderList.Add(g);
        }

        static ulong ComputeHash(Plan p)
        {
            ulong h=14695981039346656037UL;
            h^=(uint)p.Policy;h*=1099511628211UL;
            for(int i=0;i<p.Order.Length;i++)
            {
                int g=p.Order[i];
                h^=(uint)g;h*=1099511628211UL;
                h^=(uint)Math.Round(p.Angle[g]*10.0);h*=1099511628211UL;
                if(p.Mirrored[g])h^=0x9e3779b97f4a7c15UL;
                h*=1099511628211UL;
            }
            return h;
        }

        var best=incumbent;
        var bestQuality=NestingQuality.Measure(best);
        double bestScore=bestQuality.Objective;
        Plan bestPlan=new(blockOrderList.ToArray(),blockAngles,blockMirrors,0);
        bestPlan.Score=bestScore;
        bestPlan.Hash=ComputeHash(bestPlan);

        int evaluations=0,generations=0,improvements=0;
        int evaluationLimit=Math.Clamp((int)(geneCount*Math.Max(120,budget.TotalSeconds*80)),600,60000);
        int populationSize=Math.Clamp(geneCount,18,52);
        var pool=new List<Plan>(populationSize);
        var evaluatedCache=new ConcurrentDictionary<ulong,double>();
        var eliteLock=new object();
        var maxRectsElites=new List<Plan>(8);

        double fillSum=0;int fillCnt=0;
        foreach(var p in parts)
        {
            var sh=NestingPolygonGeometry.Build(p,0,false);
            double ba=sh.Bounds.Width*sh.Bounds.Height;
            if(ba>1.0){fillSum+=sh.MaterialAreaMm2/ba;fillCnt++;}
        }
        double avgFillRatio=fillCnt>0?fillSum/fillCnt:1.0;
        bool useHybridNfp=contourEvaluator!=null && instances.Length<=400 && budget.TotalSeconds>=1.0;
        double reserveFrac=avgFillRatio<0.78?0.50:0.32;
        TimeSpan nfpReserve=useHybridNfp
            ? TimeSpan.FromSeconds(Math.Clamp(budget.TotalSeconds*reserveFrac,0.45,5.5))
            : TimeSpan.Zero;
        TimeSpan screenBudget=budget-nfpReserve;
        if(screenBudget<TimeSpan.FromMilliseconds(40))
            screenBudget=budget;

        object bestLock=new();
        int maxAllowedSheets=best.Sheets.Count+1;
        long lastImproveMs=0;

        FastRectanglePacker.Gene[] DecodeGenes(Plan plan)
        {
            var seq=new List<FastRectanglePacker.Gene>(instances.Length);
            for(int i=0;i<plan.Order.Length;i++)
            {
                int g=plan.Order[i];
                double ang=plan.Angle[g];
                bool mir=canMirrorByGene[g] && plan.Mirrored[g];
                foreach(int instIdx in blocks[g])
                {
                    var origin=instances[instIdx];
                    seq.Add(new FastRectanglePacker.Gene(origin.Part,origin.Instance,ang,mir));
                }
            }
            return seq.ToArray();
        }

        void RecordMaxRectsElite(Plan evaluated)
        {
            if(double.IsInfinity(evaluated.Score))return;
            lock(eliteLock)
            {
                if(maxRectsElites.Any(e=>e.Hash==evaluated.Hash))return;
                if(maxRectsElites.Count<14)
                {
                    maxRectsElites.Add(evaluated.Clone());
                    return;
                }
                int worstIdx=0;
                for(int i=1;i<maxRectsElites.Count;i++)
                    if(maxRectsElites[i].Score>maxRectsElites[worstIdx].Score)worstIdx=i;
                if(evaluated.Score<maxRectsElites[worstIdx].Score)
                    maxRectsElites[worstIdx]=evaluated.Clone();
            }
        }

        double Fitness(Plan plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            plan.Hash=ComputeHash(plan);
            if(evaluatedCache.TryGetValue(plan.Hash,out double cached))
                return plan.Score=cached;

            var sequence=DecodeGenes(plan);
            var placement=FastRectanglePacker.PackGenes(sequence,options,
                plan.Policy,maxSheets:Volatile.Read(ref maxAllowedSheets),cancellationToken);
            int evalNow=Interlocked.Increment(ref evaluations);
            if(placement==null)
            {
                evaluatedCache.TryAdd(plan.Hash,double.PositiveInfinity);
                return plan.Score=double.PositiveInfinity;
            }
            var trial=NestingQuality.Measure(placement);
            double score=trial.Objective;
            plan.Score=score;
            evaluatedCache.TryAdd(plan.Hash,score);
            RecordMaxRectsElite(plan);

            bool needCheck;
            lock(bestLock)needCheck=placement.Sheets.Count<best.Sheets.Count ||
                (placement.Sheets.Count==best.Sheets.Count && score+1e-6<bestScore);
            if(needCheck && LayoutSafety.ValidateAll(placement,out _))
            {
                lock(bestLock)
                {
                    if(placement.Sheets.Count<best.Sheets.Count ||
                       (placement.Sheets.Count==best.Sheets.Count && score+1e-6<bestScore))
                    {
                        best=placement;bestQuality=trial;bestScore=score;
                        Volatile.Write(ref maxAllowedSheets,best.Sheets.Count+1);
                        Volatile.Write(ref lastImproveMs,timer.ElapsedMilliseconds);
                        improvements++;bestPlan=plan.Clone();
                        progress?.Invoke(new GlobalSearchProgress(evalNow,generations,
                            best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                            CoreLoc.T("Улучшена раскладка", "Layout improved")));
                    }
                }
            }
            return plan.Score;
        }

        void MutateOrientation(Plan p,int g)
        {
            var opts=allowedAnglesByGene[g];
            if(opts.Length>1 && rng.NextDouble()<0.75)
                p.Angle[g]=opts[rng.Next(opts.Length)];
            if(canMirrorByGene[g] && rng.NextDouble()<0.35)
                p.Mirrored[g]=!p.Mirrored[g];
        }

        void Randomize(Plan p,int degree)
        {
            if(p.Order.Length>1)
            {
                if(degree%3==0)
                {
                    int shift=rng.Next(p.Order.Length);
                    p.Order=p.Order.Skip(shift).Concat(p.Order.Take(shift)).ToArray();
                }
                else if(degree%3==1)
                {
                    for(int i=p.Order.Length-1;i>0;i--)
                    {
                        int j=rng.Next(i+1);
                        (p.Order[i],p.Order[j])=(p.Order[j],p.Order[i]);
                    }
                }
                else
                {
                    int swaps=Math.Max(1,p.Order.Length/5);
                    for(int i=0;i<swaps;i++)Swap(p.Order,rng.Next(p.Order.Length),rng.Next(p.Order.Length));
                }
            }
            for(int g=0;g<geneCount;g++)
                if(rng.NextDouble()<.33)MutateOrientation(p,g);
            p.Policy=rng.Next(5);
        }

        void DestroyAndRebuild(Plan p,bool intensive)
        {
            int n=p.Order.Length;
            if(n>=2)
            {
                int remove=Math.Min(n,Math.Max(2,(int)Math.Round(n*
                    (intensive?(.18+rng.NextDouble()*.27):(.06+rng.NextDouble()*.14)))));
                var selected=new HashSet<int>();
                while(selected.Count<remove)selected.Add(p.Order[rng.Next(n)]);
                var retained=p.Order.Where(v=>!selected.Contains(v)).ToList();
                var removed=p.Order.Where(selected.Contains).ToArray();
                for(int i=removed.Length-1;i>0;i--)
                    Swap(removed,i,rng.Next(i+1));
                foreach(var id in removed)retained.Insert(rng.Next(retained.Count+1),id);
                p.Order=retained.ToArray();
                for(int i=0;i<Math.Max(1,remove/4);i++)
                    MutateOrientation(p,p.Order[rng.Next(n)]);
            }
            else if(n==1)
            {
                MutateOrientation(p,0);
            }
            if(rng.NextDouble()<.4)p.Policy=rng.Next(5);
            p.Score=double.PositiveInfinity;
        }

        Plan Recombine(Plan a,Plan b)
        {
            int n=a.Order.Length;
            var order=Enumerable.Repeat(-1,n).ToArray();
            if(n>0)
            {
                int start=rng.Next(n),end=rng.Next(start,n);
                var used=new bool[n];
                for(int i=start;i<=end;i++)
                {
                    order[i]=a.Order[i];used[order[i]]=true;
                }
                int index=(end+1)%n;
                for(int k=0;k<n;k++)
                {
                    int gene=b.Order[(end+1+k)%n];
                    if(used[gene])continue;
                    order[index]=gene;index=(index+1)%n;
                }
            }
            var angle=new double[n];
            var mir=new bool[n];
            for(int i=0;i<n;i++)
            {
                bool pickA=rng.Next(2)==0;
                angle[i]=pickA?a.Angle[i]:b.Angle[i];
                mir[i]=pickA?a.Mirrored[i]:b.Mirrored[i];
            }
            return new Plan(order,angle,mir,rng.Next(2)==0?a.Policy:b.Policy);
        }

        static double NormalizedDistance(Plan a,Plan b)
        {
            int n=a.Order.Length;
            if(n==0)return 0;
            int diff=0;
            for(int i=0;i<n;i++)
            {
                if(a.Order[i]!=b.Order[i] ||
                   Math.Abs(a.Angle[i]-b.Angle[i])>1e-3 ||
                   a.Mirrored[i]!=b.Mirrored[i])
                    diff++;
            }
            return (double)diff/n;
        }

        Plan Tournament()
        {
            var a=pool[rng.Next(pool.Count)];
            var b=pool[rng.Next(pool.Count)];
            var c=pool[rng.Next(pool.Count)];
            return a.Score<=b.Score && a.Score<=c.Score?a:
                b.Score<=c.Score?b:c;
        }

        var first=bestPlan.Clone();
        pool.Add(first);
        var initPlans=new List<Plan>(populationSize);
        for(int i=1;i<populationSize;i++)
        {
            var p=first.Clone();Randomize(p,i);
            initPlans.Add(p);
        }
        Parallel.ForEach(initPlans,new ParallelOptions{CancellationToken=cancellationToken},p=>
        {
            if(timer.Elapsed>=screenBudget || Volatile.Read(ref evaluations)>=evaluationLimit)return;
            Fitness(p);
        });
        foreach(var p in initPlans)
        {
            if((p.Score<double.PositiveInfinity || pool.Count<populationSize) &&
               !pool.Any(e=>e.Hash==p.Hash))
                pool.Add(p);
        }

        int batchSize=Math.Clamp(Environment.ProcessorCount,2,16);
        int eliteCount=Math.Clamp(pool.Count/4,1,4);
        while(timer.Elapsed<screenBudget && evaluations<evaluationLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch=new Plan[batchSize];
            for(int b=0;b<batchSize;b++)
            {
                generations++;
                var parent1=Tournament();
                var child=(generations%7) switch
                {
                    0=>bestPlan.Clone(),
                    1=>parent1.Clone(),
                    _=>Recombine(parent1,Tournament())
                };
                DestroyAndRebuild(child,generations%9==0);
                if(generations%13==0)Randomize(child,generations);
                batch[b]=child;
            }
            Parallel.For(0,batch.Length,new ParallelOptions{CancellationToken=cancellationToken},b=>
            {
                if(timer.Elapsed>=screenBudget || Volatile.Read(ref evaluations)>=evaluationLimit)return;
                Fitness(batch[b]);
            });
            // Identify elite indices protected from replacement.
            var eliteSet=new HashSet<int>(
                Enumerable.Range(0,pool.Count)
                    .OrderBy(i=>pool[i].Score)
                    .Take(eliteCount));

            foreach(var child in batch)
            {
                if(double.IsInfinity(child.Score))continue;
                if(pool.Any(e=>e.Hash==child.Hash))continue;

                // Crowding diversity check against closest non-elite pool member.
                int closestIdx=-1;double closestDist=double.PositiveInfinity;
                int worstNonElite=-1;double worstScore=double.NegativeInfinity;
                for(int i=0;i<pool.Count;i++)
                {
                    if(eliteSet.Contains(i))continue;
                    double d=NormalizedDistance(pool[i],child);
                    if(d<closestDist){closestDist=d;closestIdx=i;}
                    if(pool[i].Score>worstScore){worstScore=pool[i].Score;worstNonElite=i;}
                }
                if(closestIdx>=0 && closestDist<0.08)
                {
                    if(child.Score<pool[closestIdx].Score)
                        pool[closestIdx]=child;
                }
                else if(worstNonElite>=0 && (child.Score<worstScore || rng.NextDouble()<.025))
                {
                    pool[worstNonElite]=child;
                }
            }
            if(generations%Math.Max(1,200/batchSize)==0)
                progress?.Invoke(new GlobalSearchProgress(evaluations,generations,
                    best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    CoreLoc.T("Перестройка групп", "Rebuilding groups")));
            if(screenBudget.TotalSeconds>=6.0 &&
               generations>=40 &&
               timer.Elapsed.TotalSeconds>=Math.Min(8.0,screenBudget.TotalSeconds*0.30) &&
               (timer.ElapsedMilliseconds-Volatile.Read(ref lastImproveMs))/1000.0>=Math.Clamp(screenBudget.TotalSeconds*0.28,3.0,14.0))
            {
                break;
            }
        }

        // Stage 2 (Hybrid GA -> Contour Promotion): evaluate top diverse elites in parallel
        // using actual contour geometry and LayoutSafety, feeding real contour scores back.
        if(useHybridNfp && contourEvaluator!=null && timer.Elapsed<budget-TimeSpan.FromMilliseconds(200))
        {
            var candidatesToPromote=new List<Plan>(12);
            lock(eliteLock)
            {
                foreach(var el in maxRectsElites.OrderBy(e=>e.Score))
                {
                    if(candidatesToPromote.All(p=>NormalizedDistance(p,el)>=0.04))
                        candidatesToPromote.Add(el);
                    if(candidatesToPromote.Count>=12)break;
                }
            }
            if(candidatesToPromote.Count==0)candidatesToPromote.Add(bestPlan);

            int dop=Math.Clamp(Environment.ProcessorCount/2,1,Math.Clamp(candidatesToPromote.Count,1,12));
            object progressGate=new();
            Parallel.For(0,candidatesToPromote.Count,new ParallelOptions{CancellationToken=cancellationToken,MaxDegreeOfParallelism=dop},i=>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rem=budget-timer.Elapsed;
                if(rem<TimeSpan.FromMilliseconds(100))return;

                var elite=candidatesToPromote[i];
                var geneSeq=DecodeGenes(elite)
                    .Select(g=>(g.Part,g.Instance,g.Angle,g.Mirrored))
                    .ToArray();

                NestingResult? nfpLayout=null;
                try { nfpLayout=contourEvaluator(geneSeq,rem); }
                catch(OperationCanceledException) when (cancellationToken.IsCancellationRequested){throw;}
                catch { }

                Interlocked.Increment(ref evaluations);
                if(nfpLayout!=null &&
                   nfpLayout.TotalCount==incumbent.TotalCount &&
                   LayoutSafety.ValidateAll(nfpLayout,out _))
                {
                    var nfpQuality=NestingQuality.Measure(nfpLayout);
                    bool improvedNow=false;
                    int curSheets=0;
                    double curRemnant=0;
                    lock(bestLock)
                    {
                        if(nfpLayout.Sheets.Count<=best.Sheets.Count)
                        {
                            bool improvedObj = nfpLayout.Sheets.Count < best.Sheets.Count ||
                                nfpQuality.Objective + 1e-6 < bestQuality.Objective ||
                                (nfpQuality.Objective <= bestQuality.Objective + 1e-3 &&
                                 NestingQuality.EffectiveScore(nfpLayout) + 1e-6 < NestingQuality.EffectiveScore(best));
                            if(improvedObj)
                            {
                                best=nfpLayout;
                                bestQuality=nfpQuality;
                                bestScore=nfpQuality.Objective;
                                improvements++;
                                improvedNow=true;
                                curSheets=best.Sheets.Count;
                                curRemnant=bestQuality.LargestCleanEdgeRemnantMm2;
                            }
                        }
                    }
                    if(improvedNow && progress!=null)
                    {
                        lock(progressGate)
                            progress.Invoke(new GlobalSearchProgress(Volatile.Read(ref evaluations),generations,
                                curSheets,curRemnant,
                                CoreLoc.T("Гибридный GA+NFP улучшил контурную раскладку", "Hybrid GA+NFP improved contour layout")));
                    }
                }
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new GlobalSearchOutcome(best,evaluations,generations,improvements,bestQuality);
    }

    private static void Swap<T>(IList<T> values,int i,int j)=>
        (values[i],values[j])=(values[j],values[i]);
}
