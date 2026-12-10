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
        if(budget<=TimeSpan.Zero||source.Sheets.Count==0) return new Outcome(source,0,0,0,0,0,initial,initial); if(source.Sheets.Count>1) return RefineMultipleSheets(source,budget,rotationStep,randomSeed,report,cancellationToken,initial); if(source.Sheets[0].Placements.Count<3) return new Outcome(source,0,0,0,0,0,initial,initial);
        var watch=Stopwatch.StartNew();
        var rng=new Random(randomSeed);
        var current=Copy(source);
        var best=source;
        double currentScore=initial,bestScore=initial;
        int tries=0,repaired=0,improvements=0,worse=0,checks=0,stagnation=0;
        var lastImprovement=TimeSpan.Zero;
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
                lastImprovement=watch.Elapsed;
                double remSqM=NestingQuality.Measure(best).LargestCleanEdgeRemnantMm2/1e6;
                report?.Invoke(CoreLoc.T(
                    $"Групповая укладка: улучшений {improvements}, остаток {remSqM:0.###} м²",
                    $"Group packing: improvements {improvements}, remnant {remSqM:0.###} m²"));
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
                report?.Invoke(CoreLoc.T(
                    $"Групп {tries}, восстановлено {repaired}, проверок {checks}, улучшений {improvements}",
                    $"Groups {tries}, repaired {repaired}, checks {checks}, improvements {improvements}"));
            if(budget.TotalSeconds>=10.0 && checks>=120 &&
               (watch.Elapsed-lastImprovement).TotalSeconds>=Math.Clamp(budget.TotalSeconds*0.35,5.0,14.0))
                break;
            if(tries>=10000)break;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if(best.TotalCount!=source.TotalCount||!LayoutSafety.ValidateAll(best,out reason))
            throw new InvalidDataException("Unsafe final group layout: "+reason);
        return new Outcome(best,tries,repaired,improvements,worse,checks,initial,bestScore);
    }

    private static Outcome RefineMultipleSheets(NestingResult source,TimeSpan budget,
        int rotationStep,int randomSeed,Action<string>? report,
        CancellationToken cancellationToken,double initial)
    {
        var watch=Stopwatch.StartNew(); var working=Copy(source);
        int neighborhoods=0,repaired=0,improvements=0,worse=0,checks=0;
        for(int i=0;i<working.Sheets.Count&&watch.Elapsed<budget;i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(working.Sheets[i].Placements.Count<3)continue;
            var one=new NestingResult{Options=working.Options}; var sh=new NestingSheet{Index=0};
            sh.Placements.AddRange(working.Sheets[i].Placements.Select(p=>p with{SheetIndex=0})); one.Sheets.Add(sh);
            var local=Refine(one,TimeSpan.FromSeconds(Math.Max(.05,(budget-watch.Elapsed).TotalSeconds/Math.Max(1,working.Sheets.Count-i))),rotationStep,randomSeed+i,report,cancellationToken);
            neighborhoods+=local.Neighborhoods;repaired+=local.CompletedRepairs;improvements+=local.Improvements;worse+=local.AcceptedWorse;checks+=local.CandidateChecks;
            working.Sheets[i].Placements.Clear(); working.Sheets[i].Placements.AddRange(local.Layout.Sheets[0].Placements.Select(p=>p with{SheetIndex=working.Sheets[i].Index}));
        }
        bool changed=true;
        while(changed&&working.Sheets.Count>1&&watch.Elapsed<budget)
        {
            changed=false;
            for(int d=working.Sheets.Count-1;d>=0&&!changed;d--)
            for(int t=0;t<working.Sheets.Count&&!changed;t++)
            {
                if(t==d||watch.Elapsed>=budget)continue; cancellationToken.ThrowIfCancellationRequested();
                var pair=new NestingResult{Options=working.Options}; var target=new NestingSheet{Index=0};
                target.Placements.AddRange(working.Sheets[t].Placements.Select(p=>p with{SheetIndex=0}));
                var donor=new NestingSheet{Index=1}; donor.Placements.AddRange(working.Sheets[d].Placements.Select(p=>p with{SheetIndex=1})); pair.Sheets.Add(target);pair.Sheets.Add(donor);
                var merged=ContourPocketRefiner.TryMergeToFirstSheet(pair,TimeSpan.FromSeconds(Math.Max(.05,(budget-watch.Elapsed).TotalSeconds/Math.Max(1,working.Sheets.Count))),rotationStep,report,cancellationToken); checks+=merged.Evaluations;
                if(!merged.MergedToOne)continue;
                working.Sheets[t].Placements.Clear();working.Sheets[t].Placements.AddRange(merged.Layout.Sheets[0].Placements.Select(p=>p with{SheetIndex=working.Sheets[t].Index}));working.Sheets.RemoveAt(d);
                for(int si=0;si<working.Sheets.Count;si++){for(int pi=0;pi<working.Sheets[si].Placements.Count;pi++)working.Sheets[si].Placements[pi]=working.Sheets[si].Placements[pi] with{SheetIndex=si};}
                improvements++;changed=true;
            }
        }
        if(!LayoutSafety.ValidateAll(working,out var reason)||working.TotalCount!=source.TotalCount)throw new InvalidDataException("Unsafe multi-sheet contour search result: "+reason);
        double after=NestingQuality.Score(working);if(after>initial+1e-6)return new Outcome(source,neighborhoods,repaired,0,worse,checks,initial,initial);
        return new Outcome(working,neighborhoods,repaired,improvements,worse,checks,initial,after);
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
        foreach(double a in AdaptiveAngleHelper.GetCoarseAngles(old.Part,rotationStep))
            if(!angles.Any(x=>Math.Abs(x-a)<0.45 && Math.Abs(360.0-Math.Abs(x-a))<0.45))angles.Add(a);
        if(rotationStep<90 && sheet.Placements.Count>0 && AdaptiveAngleHelper.IsPromisingForFineAngleSearch(old.Part))
        {
            foreach(var nb in sheet.Placements.Take(3))
            foreach(double ra in AdaptiveAngleHelper.GetRelativeEdgeAlignmentAngles(old.Part,nb,rotationStep))
                if(!angles.Any(x=>Math.Abs(x-ra)<0.45))angles.Add(ra);
        }
        var mirrorStates=old.Part.AllowAutoMirror?
            new[]{old.Mirrored,!old.Mirrored}:new[]{old.Mirrored};
        var proposals=new List<Candidate>();
        var seen=new HashSet<(long,long,int,bool)>();
        var reservedBounds=reserved.Count>0
            ? reserved.Select(r=>(r.Placement,Bounds:PlacementGeometry.PlacedCutBounds(r.Placement))).ToArray()
            : Array.Empty<(NestingPlacement Placement,Bounds2D Bounds)>();
        bool CollidesReserved(NestingPlacement cand)
        {
            if(reservedBounds.Length==0)return false;
            var cb=PlacementGeometry.PlacedCutBounds(cand);
            double g=options.GapMm+.04;
            foreach(var (_,rb) in reservedBounds)
            {
                if(cb.MaxX+g<=rb.MinX||rb.MaxX+g<=cb.MinX||
                   cb.MaxY+g<=rb.MinY||rb.MaxY+g<=cb.MinY)continue;
                return true;
            }
            return false;
        }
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
            var cand=old with{OriginX=x,OriginY=y,
                RotationDegrees=angle,Mirrored=mirrored,SheetIndex=0};
            bool isOrig = Math.Abs(x-old.OriginX)<.01&&Math.Abs(y-old.OriginY)<.01 &&
                Math.Abs(angle-old.RotationDegrees)<1e-6 && mirrored==old.Mirrored;
            double rank=x*4+y*.6+bonus+(Math.Abs(angle%90)>1e-6?45:0);
            if(isOrig && iteration%8>=6) rank += 650;
            if(!isOrig && CollidesReserved(cand)) rank += 60;
            proposals.Add(new Candidate(cand,rank));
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
            var xAnchors=new SortedSet<double>{options.MarginMm};
            var yAnchors=new SortedSet<double>{options.MarginMm};
            foreach(var fixedPart in sheet.Placements)
            {
                var b=PlacementGeometry.PlacedCutBounds(fixedPart);
                double g=options.GapMm+.16;
                foreach(var x in new[]{b.MaxX+g,b.MinX-bound.Width-g,b.MinX})
                { xAnchors.Add(x); foreach(var y in new[]{b.MinY,b.MaxY+g,b.MinY-bound.Height-g}) { yAnchors.Add(y); Add(x,y,angle,reflected,0); } }
            }
            // Combine X and Y edges from different parts. These cross-anchors
            // expose shared L/C-shaped voids that no single host bounding box
            // can describe; exact CUT collision checks remain authoritative.
            foreach(var x in xAnchors.Take(32))
            foreach(var y in yAnchors.Take(32))
                Add(x,y,angle,reflected,5000);
        }
        var originalCandidates=proposals.Where(x=>
            Math.Abs(x.Placement.OriginX-old.OriginX)<.001 &&
            Math.Abs(x.Placement.OriginY-old.OriginY)<.001 &&
            Math.Abs(x.Placement.RotationDegrees-old.RotationDegrees)<.001 &&
            x.Placement.Mirrored==old.Mirrored).Take(1).ToArray();
        var altProposals=proposals.Where(x=>
            !(Math.Abs(x.Placement.OriginX-old.OriginX)<.001 &&
              Math.Abs(x.Placement.OriginY-old.OriginY)<.001 &&
              Math.Abs(x.Placement.RotationDegrees-old.RotationDegrees)<.001 &&
              x.Placement.Mirrored==old.Mirrored)).ToArray();
        var candidates=altProposals.OrderBy(x=>x.Rank).Take(85)
            .Concat(altProposals.OrderBy(_=>rng.Next()).Take(25))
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
            validCount++;
            double rank=trial.Rank;
            if(iteration%4==0)rank+=rng.NextDouble()*160;
            if(rank<bestRank)
            {
                selected=trial;
                bestRank=rank;
            }
        }
        if(originalCandidates.Length>0 &&
           (selected==null || (iteration%8<6 && originalCandidates[0].Rank<bestRank-10)))
        {
            var origTrial=originalCandidates[0];
            checks++;
            if(ContourPocketRefiner.CanPlace(origTrial.Placement,sheet.Placements,-1,options,0))
            {
                if(selected==null || origTrial.Rank<bestRank)
                {
                    selected=origTrial;
                    bestRank=origTrial.Rank;
                }
            }
        }
        if(selected!=null && rotationStep<90 && AdaptiveAngleHelper.IsPromisingForFineAngleSearch(old.Part) &&
           watch.Elapsed<budget)
        {
            var win=selected.Value;
            foreach(double fineDeg in AdaptiveAngleHelper.GetFineRefinementAngles(old.Part,win.Placement.RotationDegrees,rotationStep))
            {
                if(watch.Elapsed>=budget)break;
                var fBounds=PlacementGeometry.RotatedCutBounds(old.Part,fineDeg,win.Placement.Mirrored);
                var fCand=win.Placement with{RotationDegrees=fineDeg};
                if(fCand.OriginX+fBounds.Width>options.SheetWidthMm-options.MarginMm+1e-6 ||
                   fCand.OriginY+fBounds.Height>options.SheetHeightMm-options.MarginMm+1e-6)
                    continue;
                checks++;
                if(!ContourPocketRefiner.CanPlace(fCand,sheet.Placements,-1,options,0))continue;
                double nudgeX=Math.Max(options.MarginMm,fCand.OriginX-4.0);
                var nudged=fCand with{OriginX=nudgeX};
                if(nudgeX<fCand.OriginX-0.5 &&
                   ContourPocketRefiner.CanPlace(nudged,sheet.Placements,-1,options,0))
                {
                    fCand=nudged;
                }
                double fRank=fCand.OriginX*4+fCand.OriginY*0.6+20+(CollidesReserved(fCand)?60:0);
                if(fRank<bestRank)
                {
                    selected=new Candidate(fCand,fRank);
                    bestRank=fRank;
                }
            }
        }
        if(selected==null)return false;
        sheet.Placements.Add(selected.Value.Placement);
        return true;
    }
}
