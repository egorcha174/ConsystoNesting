namespace Consysto.Nesting.Core;

/// <summary>Fast MaxRects global ordering baseline, including 0/90 degree rotations.
/// Not a replacement for irregular NFP: it provides safe seeds for costly
/// contour-aware repair/large-neighborhood search.</summary>
public static class FastRectanglePacker
{
    private readonly record struct R(double X,double Y,double W,double H)
    {
        public double Right=>X+W;
        public double Top=>Y+H;
    }
    private sealed class Space
    {
        public List<R> Free {get;}=new();
        public NestingSheet Sheet {get;}
        public Space(int sheetIndex,double width,double height)
        {
            Sheet=new NestingSheet{Index=sheetIndex};
            Free.Add(new R(0,0,width,height));
        }
    }
    private readonly record struct Entry(PartDefinition Part,int Instance);
    private readonly record struct Fit(R Reserved,double Angle,double Score);

    public static NestingResult Pack(IEnumerable<PartDefinition> definitions,
        NestingOptions options,int attempts=80)
    {
        if(attempts is <1 or >500)throw new ArgumentOutOfRangeException(nameof(attempts));
        var parts=definitions.SelectMany(p=>Enumerable.Range(1,p.Quantity)
            .Select(i=>new Entry(p,i))).ToArray();
        if(parts.Length==0)throw new ArgumentException("No parts");
        var angles=new[]{0d,90d};
        var measurements=parts.Select(x=>x.Part).Distinct().ToDictionary(p=>p,
            p=>angles.Select(a=>PlacementGeometry.RotatedCutBounds(p,a)).ToArray());
        var usableW=options.SheetWidthMm-2*options.MarginMm+options.GapMm;
        var usableH=options.SheetHeightMm-2*options.MarginMm+options.GapMm;
        if(usableW<=0||usableH<=0||options.GapMm<0)
            throw new ArgumentException("Invalid sheet options");
        NestingResult? best=null;
        double bestScore=double.PositiveInfinity;
        for(int run=0;run<attempts;run++)
        {
            var random=new Random(25613+run*4537);
            IEnumerable<Entry> ordered= (run%7) switch
            {
                0=>parts.OrderByDescending(x=>x.Part.Bounds.Width*x.Part.Bounds.Height),
                1=>parts.OrderByDescending(x=>Math.Max(x.Part.Bounds.Width,x.Part.Bounds.Height)),
                2=>parts.OrderByDescending(x=>x.Part.Bounds.Width),
                3=>parts.OrderByDescending(x=>x.Part.Bounds.Height),
                4=>parts.OrderByDescending(x=>x.Part.Bounds.Width+x.Part.Bounds.Height),
                5=>parts.OrderByDescending(x=>x.Part.Bounds.Width*x.Part.Bounds.Height*
                    (0.72+0.56*random.NextDouble())),
                _=>parts.OrderByDescending(x=>Math.Max(x.Part.Bounds.Width,x.Part.Bounds.Height)*
                    (0.75+0.5*random.NextDouble()))
            };
            var spaces=new List<Space>();
            foreach(var item in ordered)
            {
                bool placed=false;
                for(int i=0;i<=spaces.Count;i++)
                {
                    if(i==spaces.Count)spaces.Add(new Space(i,usableW,usableH));
                    var space=spaces[i];
                    Fit? bestFit=null;
                    foreach(var rect in space.Free)
                    for(int a=0;a<angles.Length;a++)
                    {
                        var bounds=measurements[item.Part][a];
                        double width=bounds.Width+options.GapMm;
                        double height=bounds.Height+options.GapMm;
                        if(width>rect.W+1e-7||height>rect.H+1e-7)continue;
                        double dw=rect.W-width,dh=rect.H-height;
                        double candidateScore= (run%5) switch
                        {
                            0=>Math.Min(dw,dh)*10000+Math.Max(dw,dh),
                            1=>dw*dh,
                            2=>rect.Y*100000+rect.X,
                            3=>Math.Max(rect.X+width,rect.Y+height)*10000+dw*dh,
                            _=>Math.Max(dw,dh)*100+rect.Y*10+rect.X
                        };
                        if(bestFit==null||candidateScore<bestFit.Value.Score)
                            bestFit=new Fit(new R(rect.X,rect.Y,width,height),angles[a],candidateScore);
                    }
                    if(bestFit!=null)
                    {
                        var fit=bestFit.Value;
                        space.Sheet.Placements.Add(new NestingPlacement(item.Part,item.Instance,
                            fit.Reserved.X+options.MarginMm,
                            fit.Reserved.Y+options.MarginMm,i,fit.Angle));
                        Split(space.Free,fit.Reserved);
                        placed=true;break;
                    }
                    if(space.Sheet.Placements.Count==0)
                    {
                        spaces.RemoveAt(i);
                        break;
                    }
                }
                if(!placed)throw new InvalidOperationException("A part cannot fit on a sheet.");
            }
            var layout=new NestingResult{Options=options};
            layout.Sheets.AddRange(spaces.Select(s=>s.Sheet));
            if(!LayoutSafety.ValidateAll(layout,out _))continue;
            double score=NestingQuality.Score(layout);
            if(score<bestScore){best=layout;bestScore=score;}
            // Keep exploring: a feasible one-sheet result can still leave a poor remnant.
        }
        return best??throw new InvalidOperationException("Safe MaxRects layout not found.");
    }

    /// <summary>A single deterministic packing trial. Gene order and chosen
    /// right-angle orientation are inherited from the global search. Infeasible
    /// orientations are allowed to spill onto a new sheet, never to overlap.</summary>
    internal readonly record struct Gene(PartDefinition Part,int Instance,bool Rotate);

    internal static NestingResult? PackGenes(IReadOnlyList<Gene> genes,
        NestingOptions options,int policy,int maxSheets,CancellationToken cancellationToken)
    {
        if(genes.Count==0||maxSheets<1)return null;
        double usableW=options.SheetWidthMm-2*options.MarginMm+options.GapMm;
        double usableH=options.SheetHeightMm-2*options.MarginMm+options.GapMm;
        if(usableW<=0||usableH<=0)return null;
        var sheets=new List<Space>();
        var measure=new Dictionary<(PartDefinition, bool),Bounds2D>();
        foreach(var gene in genes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key=(gene.Part,gene.Rotate);
            if(!measure.TryGetValue(key,out var bounds))
            {
                bounds=PlacementGeometry.RotatedCutBounds(gene.Part,gene.Rotate?90:0);
                measure.Add(key,bounds);
            }
            double width=bounds.Width+options.GapMm,height=bounds.Height+options.GapMm;
            bool placed=false;
            for(int i=0;i<=sheets.Count && i<maxSheets;i++)
            {
                if(i==sheets.Count)sheets.Add(new Space(i,usableW,usableH));
                var sp=sheets[i];
                Fit? best=null;
                foreach(var free in sp.Free)
                {
                    if(width>free.W+1e-7||height>free.H+1e-7)continue;
                    double dx=free.W-width,dy=free.H-height;
                    double score=(policy%5) switch
                    {
                        0=>Math.Min(dx,dy)*10000+Math.Max(dx,dy),
                        1=>dx*dy,
                        2=>free.Y*100000+free.X,
                        3=>Math.Max(free.X+width,free.Y+height)*10000+dx*dy,
                        _=>Math.Max(dx,dy)*100+free.Y*10+free.X
                    };
                    if(best==null||score<best.Value.Score)
                        best=new Fit(new R(free.X,free.Y,width,height),
                            gene.Rotate?90:0,score);
                }
                if(best is { } fit)
                {
                    sp.Sheet.Placements.Add(new NestingPlacement(gene.Part,gene.Instance,
                        fit.Reserved.X+options.MarginMm,fit.Reserved.Y+options.MarginMm,
                        i,fit.Angle));
                    Split(sp.Free,fit.Reserved);
                    placed=true;break;
                }
                if(sp.Sheet.Placements.Count==0)sheets.RemoveAt(i);
            }
            if(!placed)return null;
        }
        var layout=new NestingResult{Options=options};
        layout.Sheets.AddRange(sheets.Select(x=>x.Sheet));
        return layout;
    }
    private static bool Overlap(R a,R b)=>
        a.X<b.Right-1e-8&&b.X<a.Right-1e-8&&
        a.Y<b.Top-1e-8&&b.Y<a.Top-1e-8;
    private static bool Contains(R a,R b)=>
        a.X<=b.X+1e-8&&a.Y<=b.Y+1e-8&&
        a.Right>=b.Right-1e-8&&a.Top>=b.Top-1e-8;

    private static void Split(List<R> free,R used)
    {
        var additions=new List<R>();
        foreach(var f in free.ToArray())
        {
            if(!Overlap(f,used))continue;
            free.Remove(f);
            if(used.X>f.X+1e-8)additions.Add(new R(f.X,f.Y,used.X-f.X,f.H));
            if(used.Right<f.Right-1e-8)
                additions.Add(new R(used.Right,f.Y,f.Right-used.Right,f.H));
            if(used.Y>f.Y+1e-8)additions.Add(new R(f.X,f.Y,f.W,used.Y-f.Y));
            if(used.Top<f.Top-1e-8)
                additions.Add(new R(f.X,used.Top,f.W,f.Top-used.Top));
        }
        free.AddRange(additions.Where(r=>r.W>1e-7&&r.H>1e-7));
        for(int i=free.Count-1;i>=0;i--)
        {
            bool covered=false;
            for(int j=0;j<free.Count;j++)
            {
                if(i==j)continue;
                if(Contains(free[j],free[i])){covered=true;break;}
            }
            if(covered)free.RemoveAt(i);
        }
    }
}
