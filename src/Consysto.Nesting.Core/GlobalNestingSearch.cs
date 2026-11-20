using System.Diagnostics;

namespace Consysto.Nesting.Core;

public sealed record GlobalSearchProgress(int Evaluated,int Generation,
    int Sheets,double LargestRemnantMm2,string Stage);

public sealed record GlobalSearchOutcome(NestingResult Layout,int Evaluated,
    int Generations,int Improvements,NestingQualityMetrics Quality);

/// <summary>
/// Reproducible GA plus large-neighborhood destroy/reinsert of sequencing genes.
/// Each mutated candidate is repacked from scratch with MaxRects. No intermediate
/// geometry is exported: only improved, independently validated layouts become
/// incumbents. Rotation is limited to 0/90 degrees here; general NFP remains
/// a separate fallback solver. Mirroring is intentionally not inferred.
/// </summary>
public static class GlobalNestingSearch
{
    private sealed class Plan
    {
        public int[] Order;
        public bool[] Rotate;
        public int Policy;
        public double Score=double.PositiveInfinity;

        public Plan(int[] order,bool[] rotate,int policy)
        {
            Order=order;Rotate=rotate;Policy=policy;
        }
        public Plan Clone()=>new((int[])Order.Clone(),(bool[])Rotate.Clone(),Policy)
            {Score=Score};
    }

    public static GlobalSearchOutcome Refine(IReadOnlyList<PartDefinition> parts,
        NestingOptions options,NestingResult incumbent,
        TimeSpan budget,Action<GlobalSearchProgress>? progress=null,
        CancellationToken cancellationToken=default,int seed=251117)
    {
        if(parts.Count==0)throw new ArgumentException("Empty source list");
        if(incumbent.TotalCount!=parts.Sum(p=>p.Quantity)) throw new InvalidDataException("Unplaced instances.");
        if(!LayoutSafety.ValidateAll(incumbent,out var reason)) throw new InvalidDataException("Invalid starting layout: "+reason);
        if(budget<TimeSpan.Zero)throw new ArgumentOutOfRangeException(nameof(budget));

        var instances=parts.SelectMany(p=>Enumerable.Range(1,p.Quantity)
            .Select(i=>new FastRectanglePacker.Gene(p,i,false))).ToArray();
        if(instances.Length>300) return new GlobalSearchOutcome(
            incumbent,0,0,0,NestingQuality.Measure(incumbent));

        var timer=Stopwatch.StartNew();
        var rng=new Random(seed);
        // Duplicate/copy creates a different PartDefinition object with potentially
        // identical record contents. Always index source identities by reference,
        // never by value equality, or two copied instances would collapse.
        var identity=new Dictionary<PartDefinition,Dictionary<int,int>>(
            ReferenceEqualityComparer.Instance);
        for(int i=0;i<instances.Length;i++)
        {
            if(!identity.TryGetValue(instances[i].Part,out var ids))
                identity[instances[i].Part]=ids=new Dictionary<int,int>();
            ids.Add(instances[i].Instance,i);
        }
        var incumbentOrder=new List<int>();
        var incumbentRotate=new bool[instances.Length];
        foreach(var sheet in incumbent.Sheets)
        foreach(var placed in sheet.Placements)
        {
            int id=identity[placed.Part][placed.Instance];
            incumbentOrder.Add(id);
            incumbentRotate[id]=(Math.Round(placed.RotationDegrees/90)%2!=0);
        }

        var best=incumbent;
        var bestQuality=NestingQuality.Measure(best);
        double bestScore=bestQuality.Objective;
        Plan bestPlan=new(incumbentOrder.ToArray(),incumbentRotate,0);
        bestPlan.Score=bestScore;
        int evaluations=0,generations=0,improvements=0;
        int evaluationLimit=Math.Clamp((int)(instances.Length*Math.Max(120,budget.TotalSeconds*80)),600,60000);
        int populationSize=Math.Clamp(instances.Length,18,52);
        var pool=new List<Plan>(populationSize);
        var screenBudget=budget.TotalMilliseconds;
        if(screenBudget<25)return new GlobalSearchOutcome(best,0,0,0,bestQuality);

        double Fitness(Plan plan)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sequence=new FastRectanglePacker.Gene[instances.Length];
            for(int i=0;i<sequence.Length;i++)
            {
                var origin=instances[plan.Order[i]];
                sequence[i]=origin with{Rotate=plan.Rotate[plan.Order[i]]};
            }
            var placement=FastRectanglePacker.PackGenes(sequence,options,
                plan.Policy,maxSheets:best.Sheets.Count+1,cancellationToken);
            evaluations++;
            if(placement==null)return plan.Score=double.PositiveInfinity;
            var trial=NestingQuality.Measure(placement);
            plan.Score=trial.Objective;
            if(plan.Score+1e-6<bestScore && LayoutSafety.ValidateAll(placement,out _))
            {
                best=placement;bestQuality=trial;bestScore=plan.Score;
                improvements++;bestPlan=plan.Clone();
                progress?.Invoke(new GlobalSearchProgress(evaluations,generations,
                    best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    "Улучшена раскладка"));
            }
            return plan.Score;
        }

        void Randomize(Plan p,int degree)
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
                int count=Math.Max(1,p.Order.Length/5);
                for(int i=0;i<count;i++)Swap(p.Order,rng.Next(p.Order.Length),rng.Next(p.Order.Length));
            }
            for(int i=0;i<p.Rotate.Length;i++)
                if(rng.NextDouble()<.33)p.Rotate[i]=!p.Rotate[i];
            p.Policy=rng.Next(5);
        }

        void DestroyAndRebuild(Plan p,bool intensive)
        {
            int n=p.Order.Length;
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
            {
                int id=p.Order[rng.Next(n)];
                p.Rotate[id]=!p.Rotate[id];
            }
            if(rng.NextDouble()<.4)p.Policy=rng.Next(5);
            p.Score=double.PositiveInfinity;
        }

        Plan Recombine(Plan a,Plan b)
        {
            int n=a.Order.Length;
            var order=Enumerable.Repeat(-1,n).ToArray();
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
            var rotate=new bool[n];
            for(int i=0;i<n;i++)rotate[i]=rng.Next(2)==0?a.Rotate[i]:b.Rotate[i];
            return new Plan(order,rotate,rng.Next(2)==0?a.Policy:b.Policy);
        }

        Plan Tournament()
        {
            var a=pool[rng.Next(pool.Count)];
            var b=pool[rng.Next(pool.Count)];
            var c=pool[rng.Next(pool.Count)];
            return a.Score<=b.Score && a.Score<=c.Score?a:
                b.Score<=c.Score?b:c;
        }

        var first=new Plan(bestPlan.Order.ToArray(),(bool[])bestPlan.Rotate.Clone(),0);
        pool.Add(first);
        for(int i=1;i<populationSize;i++)
        {
            var p=first.Clone();Randomize(p,i);
            if(timer.Elapsed>=budget || evaluations>=evaluationLimit)break;
            Fitness(p);pool.Add(p);
        }
        while(timer.Elapsed<budget && evaluations<evaluationLimit)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            Fitness(child);
            // Keep a diverse population including slightly worse candidates
            // to escape local optima, but always protect the best valid layout.
            int worst=0;
            for(int i=1;i<pool.Count;i++)
                if(pool[i].Score>pool[worst].Score)worst=i;
            if(child.Score<pool[worst].Score || rng.NextDouble()<.025)
                pool[worst]=child;
            if(evaluations%200==0)
                progress?.Invoke(new GlobalSearchProgress(evaluations,generations,
                    best.Sheets.Count,bestQuality.LargestCleanEdgeRemnantMm2,
                    "Перестройка групп"));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new GlobalSearchOutcome(best,evaluations,generations,improvements,bestQuality);
    }

    private static void Swap<T>(IList<T> values,int i,int j)=>
        (values[i],values[j])=(values[j],values[i]);
}
