using System.Diagnostics;

namespace Consysto.Nesting.Core;

/// <summary>
/// Destroys/rebuilds groups of nested CUT-contour parts, with actual
/// cavity proposals, independent collision checks and protected incumbent.
/// </summary>
public static class ContourGroupSearch
{
    public sealed record Outcome(NestingResult Layout,int Neighborhoods,
        int CompletedRepairs,int Improvements,int AcceptedWorse,
        int CandidateChecks,double BeforeScore,double AfterScore);
    private readonly record struct Pick(NestingPlacement Placement,int Index);
    private readonly record struct Candidate(NestingPlacement Placement,double Rank);

    public static Outcome Refine(NestingResult source,TimeSpan budget,
        int rotationStep=90,int randomSeed=20261120,
        Action<string>? report=null,CancellationToken cancellationToken=default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if(!LayoutSafety.ValidateAll(source,out string reason))
            throw new InvalidDataException("Unsafe input: "+reason);
        double initial=NestingQuality.Score(source);
        if(budget<=TimeSpan.Zero||source.Sheets.Count!=1||
           source.Sheets[0].Placements.Count<3)
            return new Outcome(source,0,0,0,0,0,initial,initial);
        var watch=Stopwatch.StartNew();
        var rng=new Random(randomSeed);
        var current=Copy(source);
        var best=source;
        double currentScore=initial,bestScore=initial;
        int tries=0,repaired=0,improvements=0,worse=0,checks=0,stagnation=0;
        while(watch.Elapsed<budget)
        {
            cancellationToken.ThrowIfCancellationRequested();
            tries++;
            var original=current.Sheets[0].Placements;
            int[] chosen=ChooseGroup(original,tries,rng);
            if(chosen.Length==0)break;
            var partial=Copy(current);
            foreach(int i in chosen.OrderByDescending(x=>x))
                partial.Sheets[0].Placements.RemoveAt(i);
            var group=chosen.Select(i=>new Pick(original[i],i)).ToArray();
            IEnumerable<Pick> sequence=(tries%8) switch
            {
                0=>group.OrderByDescending(x=>Area(x.Placement)),
                1=>group.OrderBy(x=>Area(x.Placement)),
                2=>group.OrderBy(x=>PlacementGeometry.PlacedCutBounds(x.Placement).MinX),
                3=>group.OrderByDescending(x=>PlacementGeometry.PlacedCutBounds(x.Placement).MaxX),
                6=>group.OrderByDescending(x=>PlacementGeometry.PlacedCutBounds(x.Placement).MaxX),
                7=>group.OrderByDescending(x=>PlacementGeometry.PlacedCutBounds(x.Placement).MaxX),
                _=>group.OrderBy(_=>rng.Next())
            };
            bool complete=true;
            var ordered=sequence.ToArray();
            for(int k=0;k<ordered.Length;k++)
            {
                // Protect untouched members' old positions, so each repair
                // can always fall back to a valid configuration. Periodically
                // relax this reservation to explore true swaps.
                var reserved=(tries%6==0||tries%8>=6)?Array.Empty<Pick>():
                    ordered.Skip(k+1).ToArray();
                if(watch.Elapsed>=budget ||
                   !Reinsert(ordered[k],partial,reserved,rotationStep,tries,rng,
                       watch,budget,cancellationToken,ref checks))
                {
                    complete=false;break;
                }
            }
            if(!complete||partial.TotalCount!=source.TotalCount||
               !LayoutSafety.ValidateAll(partial,out _))continue;
            repaired++;
            double score=NestingQuality.Score(partial);
            if(score<bestScore-1e-5)
            {
                best=partial;bestScore=score;improvements++;stagnation=0;
                report?.Invoke($"Групповая укладка: улучшений {improvements}, "+
                    $"остаток {NestingQuality.Measure(best).LargestCleanEdgeRemnantMm2/1e6:0.###} м²");
            }
            else stagnation++;
            double fraction=Math.Clamp(watch.Elapsed.TotalSeconds/
                Math.Max(.01,budget.TotalSeconds),0,1);
            double temperature=Math.Max(1000,source.Options.SheetWidthMm*
                source.Options.SheetHeightMm*.09*Math.Pow(.02,fraction));
            double delta=score-currentScore;
            if(delta<=0||rng.NextDouble()<Math.Exp(-Math.Min(700,delta/temperature)))
            {
                if(delta>0)worse++;
                current=partial;currentScore=score;
            }
            if(stagnation>70){current=Copy(best);currentScore=bestScore;stagnation=0;}
            if(tries%25==0)
                report?.Invoke($"Групп {tries}, восстановлено {repaired}, "+
                    $"проверок {checks}, улучшений {improvements}");
            if(tries>=10000)break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if(best.TotalCount!=source.TotalCount||!LayoutSafety.ValidateAll(best,out reason))
            throw new InvalidDataException("Unsafe final group layout: "+reason);
        return new Outcome(best,tries,repaired,improvements,worse,checks,initial,bestScore);
    }

    private static int[] ChooseGroup(IReadOnlyList<NestingPlacement> parts,
        int iteration,Random rng)
    {
        int size=Math.Clamp((int)Math.Ceiling(parts.Count*
            (.055+rng.NextDouble()*.08)),2,Math.Min(parts.Count,5));
        var box=parts.Select(PlacementGeometry.PlacedCutBounds).ToArray();
        double cx(int i)=>(box[i].MinX+box[i].MaxX)/2;
        double cy(int i)=>(box[i].MinY+box[i].MaxY)/2;
        int mode=iteration%8;
        if(mode is 6 or 7)
        {
            var targeted=PocketGroup(parts,box,rng,mode);
            if(targeted.Length>=2)return targeted;
        }
        int pivot=mode switch
        {
            0=>Enumerable.Range(0,parts.Count).OrderByDescending(i=>box[i].MaxX).Skip(
                rng.Next(Math.Min(6,parts.Count))).First(),
            2=>Enumerable.Range(0,parts.Count).OrderByDescending(i=>Area(parts[i])).Skip(
                rng.Next(Math.Min(5,parts.Count))).First(),
            _=>rng.Next(parts.Count)
        };
        double x=cx(pivot),y=cy(pivot);
        IEnumerable<int> order=mode switch
        {
            0=>Enumerable.Range(0,parts.Count).OrderByDescending(i=>box[i].MaxX),
            4=>Enumerable.Range(0,parts.Count).OrderByDescending(i=>box[i].MaxY),
            5=>Enumerable.Range(0,parts.Count).OrderBy(_=>rng.Next()),
            _=>Enumerable.Range(0,parts.Count).OrderBy(i=>
                Math.Pow((cx(i)-x)/2,2)+Math.Pow(cy(i)-y,2))
        };
        var chosen=order.Take(size).ToArray();
        if(mode is 2 or 3 && size>2)
        {
            int right=Enumerable.Range(0,parts.Count).MaxBy(i=>box[i].MaxX);
            if(!chosen.Contains(right))chosen[^1]=right;
        }
        return chosen.Distinct().ToArray();
    }

    private static int[] PocketGroup(IReadOnlyList<NestingPlacement> parts,
        Bounds2D[] boxes,Random rng,int mode)
    {
        var pockets=ContourPocketRefiner.FindPockets(parts,0)
            .Where(p=>p.Width>=110 && p.Height>=110)
            .OrderByDescending(p=>p.Width*p.Height)
            .Take(14).ToArray();
        if(pockets.Length==0)return Array.Empty<int>();
        var pocket=pockets[rng.Next(Math.Min(5,pockets.Length))];
        var occupants=Enumerable.Range(0,parts.Count).Where(i=>
        {
            if(i==pocket.Owner)return false;
            var b=boxes[i];
            double x=(b.MinX+b.MaxX)/2,y=(b.MinY+b.MaxY)/2;
            return x>=pocket.MinX&&x<=pocket.MaxX &&
                   y>=pocket.MinY&&y<=pocket.MaxY;
        }).OrderBy(_=>rng.Next()).Take(6).ToList();
        var outsiders=Enumerable.Range(0,parts.Count).Where(i=>
            i!=pocket.Owner&&!occupants.Contains(i))
            .OrderByDescending(i=>boxes[i].MaxX)
            .Take(mode==6?2:1).ToArray();
        occupants.AddRange(outsiders);
        return occupants.Distinct().ToArray();
    }
    private static double Area(NestingPlacement p)
    {
        var b=PlacementGeometry.PlacedCutBounds(p);
        return b.Width*b.Height;
    }

    private static NestingResult Copy(NestingResult source)
    {
        var result=new NestingResult{Options=source.Options};
        foreach(var sheet in source.Sheets)
        {
            var copy=new NestingSheet{Index=sheet.Index};
            copy.Placements.AddRange(sheet.Placements);
            result.Sheets.Add(copy);
        }
        return result;
    }

    private static bool Reinsert(Pick item,NestingResult partial,IReadOnlyList<Pick> reserved,int rotationStep,
        int iteration,Random rng,Stopwatch watch,TimeSpan budget,
        CancellationToken cancellationToken,ref int checks)
    {
        var sheet=partial.Sheets[0];
        var old=item.Placement;
        var options=partial.Options;
        var pockets=ContourPocketRefiner.FindPockets(sheet.Placements,0);
        var angles=new List<double>{PlacementGeometry.Normalize(old.RotationDegrees)};
        for(int angle=0;angle<360;angle+=Math.Max(15,rotationStep))
            if(!angles.Any(a=>Math.Abs(a-angle)<1e-7))angles.Add(angle);
        var mirrorStates=old.Part.AllowAutoMirror?
            new[]{old.Mirrored,!old.Mirrored}:new[]{old.Mirrored};
        var proposals=new List<Candidate>();
        var seen=new HashSet<(long,long,int,bool)>();
        void Add(double x,double y,double angle,bool mirrored,double bonus)
        {
            if(!double.IsFinite(x)||!double.IsFinite(y))return;
            var bound=PlacementGeometry.RotatedCutBounds(old.Part,angle,mirrored);
            if(x<options.MarginMm-1e-7||y<options.MarginMm-1e-7||
               x+bound.Width>options.SheetWidthMm-options.MarginMm+1e-7||
               y+bound.Height>options.SheetHeightMm-options.MarginMm+1e-7)return;
            var key=((long)Math.Round(x*100),
                (long)Math.Round(y*100),(int)Math.Round(angle*10),mirrored);
            if(!seen.Add(key))return;
            double rank=x*4+y*.6+bonus;
            if(Math.Abs(x-old.OriginX)<.01&&Math.Abs(y-old.OriginY)<.01 &&
                Math.Abs(angle-old.RotationDegrees)<1e-6 && mirrored==old.Mirrored)
                rank+=(iteration%8>=6?650:-400);
            proposals.Add(new Candidate(old with{OriginX=x,OriginY=y,
                RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0},rank));
        }
        foreach(double angle in angles)
        foreach(bool reflected in mirrorStates)
        {
            if(watch.Elapsed>=budget)break;
            var bound=PlacementGeometry.RotatedCutBounds(old.Part,angle,reflected);
            Add(old.OriginX,old.OriginY,angle,reflected,0);
            Add(options.MarginMm,options.MarginMm,angle,reflected,0);
            foreach(var pocket in pockets)
            {
                if(pocket.Width<bound.Width+2*(options.GapMm+.16) ||
                   pocket.Height<bound.Height+2*(options.GapMm+.16))continue;
                foreach(var (x,y) in ContourPocketRefiner.Positions(pocket,
                    bound,options.GapMm+.16,sheet.Placements,-1))
                    Add(x,y,angle,reflected,pocket.Closed?-600:-180);
            }
            foreach(var fixedPart in sheet.Placements)
            {
                var b=PlacementGeometry.PlacedCutBounds(fixedPart);
                double g=options.GapMm+.16;
                foreach(var x in new[]{b.MaxX+g,b.MinX-bound.Width-g,b.MinX})
                foreach(var y in new[]{b.MinY,b.MaxY+g,b.MinY-bound.Height-g})
                    Add(x,y,angle,reflected,0);
            }
        }
        // Use the most promising pocket and neighbor anchors, plus randomized
        // alternatives. Unlike the original greedy routine, do not stop at the
        // first feasible coordinate and permit movements in every direction.
        var originalCandidates=proposals.Where(x=>
            Math.Abs(x.Placement.OriginX-old.OriginX)<.001 &&
            Math.Abs(x.Placement.OriginY-old.OriginY)<.001 &&
            Math.Abs(x.Placement.RotationDegrees-old.RotationDegrees)<.001 &&
            x.Placement.Mirrored==old.Mirrored);
        var candidates=originalCandidates.Concat(
            proposals.OrderBy(x=>x.Rank).Take(85))
            .Concat(proposals.OrderBy(_=>rng.Next()).Take(25))
            .DistinctBy(x=>x.Placement).ToArray();
        Candidate? selected=null;
        double bestRank=double.PositiveInfinity;
        int attempted=0,validCount=0;
        foreach(var trial in candidates)
        {
            if(watch.Elapsed>=budget||attempted>=22||validCount>=3)break;
            cancellationToken.ThrowIfCancellationRequested();
            attempted++;checks++;
            if(!ContourPocketRefiner.CanPlace(trial.Placement,
                sheet.Placements,-1,options,0))continue;
            double rank=trial.Rank;
            if(iteration%4==0)rank+=rng.NextDouble()*160;
            if(rank<bestRank)
            {
                selected=trial;
                bestRank=rank;
            }
        }
        if(selected==null)return false;
        sheet.Placements.Add(selected.Value.Placement);
        return true;
    }
}
