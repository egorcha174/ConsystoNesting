using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

/// <summary>Builds a virtual composite part from a cavity host and an occupant
/// that nests into that cavity (a door hung in a channel mouth, strips inside
/// a frame opening). The composite goes through the regular search as ONE
/// part — contact/NFP candidates place it with the cavity mouth accessible by
/// construction — and is decomposed back into two real placements afterwards.</summary>
public static class PairCompositeBuilder
{
    public sealed record Built(
        PartDefinition Composite, PartDefinition Host, PartDefinition Occupant,
        double OccAngle0, (double X, double Y) HostOffset0, (double X, double Y) OccOffset0,
        double CompositeW, double CompositeH,
        double HostAngle0 = 0, bool HostMirrored0 = false, bool OccMirrored0 = false,
        int PairCount = 1, bool IsSelfPair = false);

    public static List<Built> BuildPairs(IReadOnlyList<PartDefinition> parts,
        NestingOptions options,Action<string>? report=null,
        CancellationToken cancellationToken=default)
    {
        var result=new List<Built>();
        double wallGap=WallGapFactor(options);
        var used=new HashSet<PartDefinition>(ReferenceEqualityComparer.Instance);
        int guard=0;
        foreach(var host in parts)
        {
            if(guard>=2)break;
            cancellationToken.ThrowIfCancellationRequested();
            if(used.Contains(host))continue;
            NestingShape hostShape;
            try{hostShape=NestingPolygonGeometry.Build(host,0,false);}
            catch{continue;}
            if(hostShape.MaterialAreaMm2>
               hostShape.Bounds.Width*hostShape.Bounds.Height*0.88)continue;
            var cavities=CavityRects(hostShape,420.0,330.0);
            if(cavities.Count==0)continue;
            bool occDone=false;
            foreach(var occ in parts.OrderByDescending(p=>p.Bounds.Width*p.Bounds.Height))
            {
                if(guard>=2||occDone)break;
                if(used.Contains(occ)||ReferenceEquals(occ,host))continue;
                cancellationToken.ThrowIfCancellationRequested();
                foreach(var occAngle in new[]{90,270,0,180})
                {
                    NestingShape occShape;
                    try{occShape=NestingPolygonGeometry.Build(occ,occAngle,false);}
                    catch{continue;}
                    var built=TryInsert(host,hostShape,cavities,occ,occShape,
                        occAngle,options,wallGap);
                    if(built==null)continue;
                    result.Add(built);
                    used.Add(host);used.Add(occ);
                    guard++;
                    report?.Invoke(CoreLoc.T($"Пара: {host.Name} + {occ.Name}", $"Pair: {host.Name} + {occ.Name}"));
                    occDone=true;
                    break;
                }
                if(occDone)break;
            }
        }
        return result;
    }


    private static double WallGapFactor(NestingOptions options)=>
        2.0*(options.GapMm+0.16);

    private static List<(double MinX,double MinY,double MaxX,double MaxY)> CavityRects(
        NestingShape shape,double minW,double minH)
    {
        double scale=NestingPolygonGeometry.Scale;
        var box=new Path64
        {
            new(0,0),
            new((long)Math.Round(shape.Bounds.Width*scale),0),
            new((long)Math.Round(shape.Bounds.Width*scale),
                (long)Math.Round(shape.Bounds.Height*scale)),
            new(0,(long)Math.Round(shape.Bounds.Height*scale))
        };
        var empty=Clipper.Difference(new Paths64{box},shape.Paths,FillRule.EvenOdd);
        return empty.Where(p=>p.Count>=3)
            .Select(p=>(minX:p.Min(v=>v.X)/(double)scale,
                minY:p.Min(v=>v.Y)/(double)scale,
                maxX:p.Max(v=>v.X)/(double)scale,
                maxY:p.Max(v=>v.Y)/(double)scale))
            .Where(r=>r.maxX-r.minX>=minW&&r.maxY-r.minY>=minH)
            .OrderByDescending(r=>(r.maxX-r.minX)*(r.maxY-r.minY))
            .ToList();
    }

    private static Built? TryInsert(PartDefinition host,NestingShape hostShape,
        List<(double MinX,double MinY,double MaxX,double MaxY)> cavities,
        PartDefinition occ,NestingShape occShape,int occAngle,
        NestingOptions options,double wallGap)
    {
        foreach(var (cMinX,cMinY,cMaxX,cMaxY) in cavities)
        {
            double cw=cMaxX-cMinX,ch=cMaxY-cMinY;
            int mouthAxis; // 0 = mouth on a y edge (depth along y), 1 = x edge, 2 = enclosed
            if(Math.Abs(cMinY)<0.5||Math.Abs(cMaxY-hostShape.Bounds.Height)<0.5)
                mouthAxis=0;
            else if(Math.Abs(cMinX)<0.5||Math.Abs(cMaxX-hostShape.Bounds.Width)<0.5)
                mouthAxis=1;
            else mouthAxis=2; // fully enclosed opening: centered insertion
            bool mouthAtMin=mouthAxis==0?Math.Abs(cMinY)<0.5:
                mouthAxis==1?Math.Abs(cMinX)<0.5:false;
            double crossDim=mouthAxis==0?cw:ch;
            double occCross=mouthAxis==0?occShape.Bounds.Width:occShape.Bounds.Height;
            if(occCross>crossDim-2*wallGap)continue;
            // Occupant placed-bbox min in host placed coords.
            var candidates=new List<(double Ox,double Oy)>();
            if(mouthAxis==2)
            {
                if(occShape.Bounds.Width>cw-2*wallGap||
                   occShape.Bounds.Height>ch-2*wallGap)continue;
                double tightGap=options.GapMm+0.35;
                double minOx=cMinX+tightGap,maxOx=cMaxX-tightGap-occShape.Bounds.Width;
                double minOy=cMinY+tightGap,maxOy=cMaxY-tightGap-occShape.Bounds.Height;
                double wMinOx=cMinX+wallGap,wMaxOx=cMaxX-wallGap-occShape.Bounds.Width;
                double wMinOy=cMinY+wallGap,wMaxOy=cMaxY-wallGap-occShape.Bounds.Height;
                double midOx=(cMinX+cMaxX)/2-occShape.Bounds.Width/2;
                double midOy=(cMinY+cMaxY)/2-occShape.Bounds.Height/2;

                // Prefer hugging corners/edges first so room remains for sibling parts,
                // falling back to center (needed for circular/arched openings).
                if(minOx<=maxOx && minOy<=maxOy)
                {
                    candidates.Add((minOx,minOy));
                    candidates.Add((maxOx,minOy));
                    candidates.Add((minOx,maxOy));
                    candidates.Add((maxOx,maxOy));
                }
                if(wMinOx<=wMaxOx && wMinOy<=wMaxOy)
                {
                    candidates.Add((wMinOx,wMinOy));
                    candidates.Add((wMaxOx,wMinOy));
                    candidates.Add((wMinOx,wMaxOy));
                    candidates.Add((wMaxOx,wMaxOy));
                }
                if(minOy<=maxOy)
                {
                    candidates.Add((midOx,minOy));
                    candidates.Add((midOx,maxOy));
                }
                if(minOx<=maxOx)
                {
                    candidates.Add((minOx,midOy));
                    candidates.Add((maxOx,midOy));
                }
                candidates.Add((midOx,midOy));
            }
            else if(mouthAxis==0)
            {
                double cx=cMinX+crossDim/2;
                candidates.Add((cx-occShape.Bounds.Width/2,
                    mouthAtMin?cMaxY-wallGap-occShape.Bounds.Height:cMinY+wallGap));
            }
            else
            {
                double cy=cMinY+(cMaxY-cMinY)/2;
                candidates.Add((mouthAtMin?cMaxX-wallGap-occShape.Bounds.Width:cMinX+wallGap,
                    cy-occShape.Bounds.Height/2));
            }
            // Internal validity of the pair (exact contours, real gap). The
            // validation runs on a larger virtual sheet: the occupant tail
            // pokes out of the host bbox through the mouth.
            var virtualOptions=options with
            {
                SheetWidthMm=options.SheetWidthMm+1600,
                SheetHeightMm=options.SheetHeightMm+1600
            };
            double ox=0,oy=0;
            bool pairValid=false;
            var hostHere=new NestingPlacement(host,1,800,800,0,0,false);
            foreach(var (candOx,candOy) in candidates)
            {
                var occHere=new NestingPlacement(occ,1,800+candOx,800+candOy,0,occAngle,false);
                var test=new NestingResult{Options=virtualOptions};
                var sheet=new NestingSheet{Index=0};
                test.Sheets.Add(sheet);
                sheet.Placements.Add(hostHere);
                sheet.Placements.Add(occHere);
                if(LayoutSafety.Validate(test,0,out _))
                {
                    ox=candOx;oy=candOy;pairValid=true;
                    break;
                }
            }
            if(!pairValid)continue;
            // Composite geometry: host drawing shifted so its placed bbox min
            // is at (0,0); occupant drawing shifted to its spot.
            var hostNative=PlacementGeometry.RotatedCutBounds(host,0,false);
            var elements=new List<DxfElement>();
            foreach(var e in host.Geometry.Elements)
                elements.Add(Translate(e,-hostNative.MinX,-hostNative.MinY));
            var occNative=PlacementGeometry.RotatedCutBounds(occ,occAngle,false);
            foreach(var e in occ.Geometry.Elements)
                elements.Add(Translate(PlacementGeometry.Rotate(e,occAngle),ox-occNative.MinX,oy-occNative.MinY));
            var drawing=new DxfDrawing();
            foreach(var e in elements)drawing.Elements.Add(e);
            var composite=new PartDefinition(
                "PAIR "+host.Name+"+"+occ.Name,
                "PAIR "+host.Name+"+"+occ.Name,
                drawing,GeometryBounds.Of(drawing.Elements),
                1,host.Material,host.ThicknessMm,false,
                host.AllowInteriorOpenCuts||occ.AllowInteriorOpenCuts,
                host.SoftContours||occ.SoftContours,
                host.UsedSoftImport||occ.UsedSoftImport);
            var compositeMin=PlacementGeometry.RotatedCutBounds(composite,0,false);
            var hostOffset0=(-compositeMin.MinX,-compositeMin.MinY);
            var occOffset0=(ox-compositeMin.MinX,oy-compositeMin.MinY);
            return new Built(composite,host,occ,occAngle,
                hostOffset0,occOffset0,
                compositeMin.Width,compositeMin.Height);
        }
        return null;
    }

    public static Built? BuildFromPlacements(
        NestingPlacement a,NestingPlacement b,
        NestingOptions options,int pairCount,out string error)
    {
        var bA=PlacementGeometry.PlacedCutBounds(a);
        var bB=PlacementGeometry.PlacedCutBounds(b);
        double minX=Math.Min(bA.MinX,bB.MinX);
        double minY=Math.Min(bA.MinY,bB.MinY);
        double maxX=Math.Max(bA.MaxX,bB.MaxX);
        double maxY=Math.Max(bA.MaxY,bB.MaxY);

        double shiftX=options.MarginMm+1000.0-minX;
        double shiftY=options.MarginMm+1000.0-minY;
        var virtualOptions=options with
        {
            SheetWidthMm=Math.Max(options.SheetWidthMm+4000.0,(maxX-minX)+2*options.MarginMm+2000.0),
            SheetHeightMm=Math.Max(options.SheetHeightMm+4000.0,(maxY-minY)+2*options.MarginMm+2000.0)
        };
        var test=new NestingResult{Options=virtualOptions};
        var sheet=new NestingSheet{Index=0};
        sheet.Placements.Add(a with{OriginX=a.OriginX+shiftX,OriginY=a.OriginY+shiftY,SheetIndex=0});
        sheet.Placements.Add(b with{OriginX=b.OriginX+shiftX,OriginY=b.OriginY+shiftY,SheetIndex=0});
        test.Sheets.Add(sheet);
        if(!LayoutSafety.Validate(test,0,out string reason))
        {
            error=reason;
            return null;
        }

        var hostOffset0=(bA.MinX-minX,bA.MinY-minY);
        var occOffset0=(bB.MinX-minX,bB.MinY-minY);
        var aNative=PlacementGeometry.RotatedCutBounds(a.Part,a.RotationDegrees,a.Mirrored);
        var bNative=PlacementGeometry.RotatedCutBounds(b.Part,b.RotationDegrees,b.Mirrored);
        var elements=new List<DxfElement>(a.Part.Geometry.Elements.Count+b.Part.Geometry.Elements.Count);
        double axShift=hostOffset0.Item1-aNative.MinX;
        double ayShift=hostOffset0.Item2-aNative.MinY;
        foreach(var e in a.Part.Geometry.Elements)
            elements.Add(Translate(PlacementGeometry.Transform(e,a.RotationDegrees,a.Mirrored),axShift,ayShift));
        double bxShift=occOffset0.Item1-bNative.MinX;
        double byShift=occOffset0.Item2-bNative.MinY;
        foreach(var e in b.Part.Geometry.Elements)
            elements.Add(Translate(PlacementGeometry.Transform(e,b.RotationDegrees,b.Mirrored),bxShift,byShift));

        var drawing=new DxfDrawing();
        foreach(var e in elements)drawing.Elements.Add(e);
        int count=Math.Max(1,pairCount);
        var composite=new PartDefinition(
            "PAIR "+a.Part.Name+"+"+b.Part.Name,
            "PAIR "+a.Part.Name+"+"+b.Part.Name,
            drawing,GeometryBounds.Of(drawing.Elements),
            count,a.Part.Material,a.Part.ThicknessMm,false,
            a.Part.AllowInteriorOpenCuts||b.Part.AllowInteriorOpenCuts,
            a.Part.SoftContours||b.Part.SoftContours,
            a.Part.UsedSoftImport||b.Part.UsedSoftImport);
        var compBounds=PlacementGeometry.RotatedCutBounds(composite,0,false);

        double usableW=options.SheetWidthMm-2*options.MarginMm;
        double usableH=options.SheetHeightMm-2*options.MarginMm;
        double w=compBounds.Width,h=compBounds.Height;
        bool fits0=w<=usableW+1e-6&&h<=usableH+1e-6;
        bool fits90=h<=usableW+1e-6&&w<=usableH+1e-6;
        if(!fits0&&!fits90)
        {
            error=CoreLoc.T("Выбранная пара превышает размеры полезной области листа.","Selected pair exceeds usable sheet dimensions.");
            return null;
        }

        error="";
        return new Built(
            composite,a.Part,b.Part,
            PlacementGeometry.Normalize(b.RotationDegrees),
            hostOffset0,occOffset0,
            compBounds.Width,compBounds.Height,
            PlacementGeometry.Normalize(a.RotationDegrees),
            a.Mirrored,b.Mirrored,
            count,ReferenceEquals(a.Part,b.Part));
    }

    public static List<Built> BuildSelfPairs(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        int rotationStep=90,
        Action<string>? report=null,
        CancellationToken cancellationToken=default,
        TimeSpan? timeBudget=null)
    {
        var result=new List<Built>();
        double scale=NestingPolygonGeometry.Scale;
        double sep=options.GapMm+0.16;
        double usableW=options.SheetWidthMm-2*options.MarginMm;
        double usableH=options.SheetHeightMm-2*options.MarginMm;
        var baseAngles=new[]{180.0,0.0,90.0,270.0};
        var diagAngles=new[]{45.0,135.0,225.0,315.0};
        var sw=System.Diagnostics.Stopwatch.StartNew();
        double limitSec=timeBudget?.TotalSeconds ?? 2.5;

        static Paths64 ShiftPath(Path64 path,double dx,double dy,double sc)
        {
            long ix=(long)Math.Round(dx*sc),iy=(long)Math.Round(dy*sc);
            var shifted=new Path64(path.Count);
            foreach(var p in path)shifted.Add(new Point64(p.X+ix,p.Y+iy));
            return new Paths64{shifted};
        }

        var candidates=new List<(int Index, PartDefinition Part)>();
        for(int idx=0;idx<parts.Count;idx++)
        {
            if(parts[idx].Quantity>=2)
                candidates.Add((idx, parts[idx]));
        }
        if(candidates.Count==0)return result;

        var builtBag=new System.Collections.Concurrent.ConcurrentBag<(int Index, Built Item)>();
        int dop=Math.Clamp(Environment.ProcessorCount-1, 1, Math.Min(24, candidates.Count));
        Parallel.ForEach(candidates, new ParallelOptions{CancellationToken=cancellationToken, MaxDegreeOfParallelism=dop}, entry=>
        {
            int idx=entry.Index;
            var part=entry.Part;
            cancellationToken.ThrowIfCancellationRequested();
            if(sw.Elapsed.TotalSeconds>=limitSec)return;

            NestingShape hostShape;
            try{hostShape=NestingPolygonGeometry.Build(part,0,false);}
            catch{return;}

            double hostW=hostShape.Bounds.Width,hostH=hostShape.Bounds.Height;
            if(hostW<=0||hostH<=0)return;
            if(hostShape.MaterialAreaMm2>=hostW*hostH*0.92)return;

            var hostOuter=NestingPolygonGeometry.BuildOuterProxy(part,0,false,84);
            if(hostOuter.Count<3)return;
            var infHost=Clipper.InflatePaths(new Paths64{hostOuter},sep*scale,JoinType.Miter,EndType.Polygon);
            if(infHost.Count==0)return;
            var infHostOuter=infHost.OrderByDescending(p=>Math.Abs(Clipper.Area(p))).First();

            double separatePairArea=Math.Min((2.0*hostW+options.GapMm)*hostH,hostW*(2.0*hostH+options.GapMm));
            var anglesToTry=rotationStep<90
                ?baseAngles.Concat(diagAngles)
                :baseAngles;

            var topCandidates=new List<(double Area,double OccAngle,bool OccMirrored,double Dx,double Dy,Path64 OrbOuter)>();
            foreach(double occAngle in anglesToTry)
            {
                if(sw.Elapsed.TotalSeconds>=limitSec)break;
                if(occAngle%90!=0 && topCandidates.Any(c=>c.Area<=separatePairArea*0.85))break;
                foreach(bool occMirrored in part.AllowAutoMirror?new[]{false,true}:new[]{false})
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if(sw.Elapsed.TotalSeconds>=limitSec)break;
                    NestingShape occShape;
                    try{occShape=NestingPolygonGeometry.Build(part,occAngle,occMirrored);}
                    catch{continue;}

                    double occW=occShape.Bounds.Width,occH=occShape.Bounds.Height;
                    var orbOuter=NestingPolygonGeometry.BuildOuterProxy(part,occAngle,occMirrored,84);
                    if(orbOuter.Count<3)continue;

                    var negOrb=new Path64(orbOuter.Select(p=>new Point64(-p.X,-p.Y)));
                    var rawNfp=Clipper.MinkowskiSum(negOrb,infHostOuter,true);
                    var nfp=rawNfp.Count>0?Clipper.Union(rawNfp,FillRule.NonZero):rawNfp;
                    if(nfp.Count==0)continue;

                    var oriCandidates=new List<(double Area,double Dx,double Dy)>();
                    void AddCand(double dx,double dy)
                    {
                        double minX=Math.Min(0,dx),minY=Math.Min(0,dy);
                        double maxX=Math.Max(hostW,dx+occW),maxY=Math.Max(hostH,dy+occH);
                        double pairW=maxX-minX,pairH=maxY-minY;
                        double area=pairW*pairH;
                        if(area>separatePairArea*0.975)return;
                        bool fits=(pairW<=usableW+1e-6&&pairH<=usableH+1e-6)||
                                  (pairH<=usableW+1e-6&&pairW<=usableH+1e-6);
                        if(!fits)return;
                        oriCandidates.Add((area,dx,dy));
                    }

                    var targetXs=new[]{0.0,hostW-occW};
                    var targetYs=new[]{0.0,hostH-occH};
                    foreach(var poly in nfp)
                    {
                        if(poly.Count<3)continue;
                        for(int i=0;i<poly.Count;i++)
                        {
                            var p1=poly[i];
                            var p2=poly[(i+1)%poly.Count];
                            double x1=p1.X/scale,y1=p1.Y/scale;
                            double x2=p2.X/scale,y2=p2.Y/scale;
                            AddCand(x1,y1);
                            double edgeLen2=(x2-x1)*(x2-x1)+(y2-y1)*(y2-y1);
                            if(edgeLen2>25.0*25.0)
                                AddCand((x1+x2)*0.5,(y1+y2)*0.5);
                            if(Math.Abs(x2-x1)>1e-6)
                            {
                                foreach(double tx in targetXs)
                                {
                                    if((x1<=tx&&x2>=tx)||(x2<=tx&&x1>=tx))
                                    {
                                        double t=(tx-x1)/(x2-x1);
                                        AddCand(tx,y1+t*(y2-y1));
                                    }
                                }
                            }
                            if(Math.Abs(y2-y1)>1e-6)
                            {
                                foreach(double ty in targetYs)
                                {
                                    if((y1<=ty&&y2>=ty)||(y2<=ty&&y1>=ty))
                                    {
                                        double t=(ty-y1)/(y2-y1);
                                        AddCand(x1+t*(x2-x1),ty);
                                    }
                                }
                            }
                        }
                    }

                    if(oriCandidates.Count==0)continue;
                    var seen=new HashSet<(long,long)>();
                    int oriCount=0;
                    foreach(var cand in oriCandidates.OrderBy(c=>c.Area))
                    {
                        var key=((long)Math.Round(cand.Dx*2),(long)Math.Round(cand.Dy*2));
                        if(!seen.Add(key))continue;
                        if(Clipper.Intersect(ShiftPath(orbOuter,cand.Dx,cand.Dy,scale),infHost,FillRule.NonZero).Count>0)
                            continue;
                        topCandidates.Add((cand.Area,occAngle,occMirrored,cand.Dx,cand.Dy,orbOuter));
                        if(++oriCount>=6)break;
                    }
                }
            }

            if(topCandidates.Count==0)return;

            int pairCount=part.Quantity/2;
            foreach(var cand in topCandidates.OrderBy(c=>c.Area).Take(part.Geometry.Elements.Count>4000?2:6))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(sw.Elapsed.TotalSeconds>=limitSec)break;
                var hostP=new NestingPlacement(part,1,1500,1500,0,0,false);
                var occP=new NestingPlacement(part,2,1500+cand.Dx,1500+cand.Dy,0,cand.OccAngle,cand.OccMirrored);
                var built=BuildFromPlacements(hostP,occP,options,pairCount,out _);
                if(built==null)continue;
                builtBag.Add((idx, built));
                report?.Invoke(CoreLoc.T(
                    $"Само-пара: {part.Name} x2 ({built.CompositeW:0.#}x{built.CompositeH:0.#})",
                    $"Self-pair: {part.Name} x2 ({built.CompositeW:0.#}x{built.CompositeH:0.#})"));
                break;
            }
        });
        foreach(var item in builtBag.OrderBy(x=>x.Index))
            result.Add(item.Item);
        return result;
    }


    /// <summary>
    /// Pairs distinct concave parts (A + B) via NFP interlocking (e.g. U-hooks/brackets with qty=1 each)
    /// when nesting them together saves at least 8% bounding area compared to separate placement.
    /// </summary>
    public static List<Built> BuildCrossPairs(
        IReadOnlyList<PartDefinition> parts,
        NestingOptions options,
        int rotationStep=90,
        Action<string>? report=null,
        CancellationToken cancellationToken=default,
        TimeSpan? timeBudget=null,
        IReadOnlyList<Built>? existingPairs=null)
    {
        var result=new List<Built>();
        double scale=NestingPolygonGeometry.Scale;
        double sep=options.GapMm+0.16;
        double usableW=options.SheetWidthMm-2*options.MarginMm;
        double usableH=options.SheetHeightMm-2*options.MarginMm;
        var sw=System.Diagnostics.Stopwatch.StartNew();
        double limitSec=timeBudget?.TotalSeconds ?? 2.0;

        var preUsed=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        if(existingPairs!=null)
        {
            foreach(var ep in existingPairs)
            {
                if(ep.IsSelfPair)
                {
                    preUsed[ep.Host]=preUsed.GetValueOrDefault(ep.Host)+ep.PairCount*2;
                }
                else
                {
                    preUsed[ep.Host]=preUsed.GetValueOrDefault(ep.Host)+ep.PairCount;
                    preUsed[ep.Occupant]=preUsed.GetValueOrDefault(ep.Occupant)+ep.PairCount;
                }
            }
        }

        var concave=new List<(PartDefinition Part,NestingShape Shape,Path64 Outer,Paths64 InfHost,double FillRatio)>();
        var rem=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        foreach(var part in parts.OrderByDescending(p=>p.Bounds.Width*p.Bounds.Height))
        {
            int curTotal=rem.GetValueOrDefault(part)+part.Quantity;
            rem[part]=curTotal;
        }
        foreach(var kv in preUsed)
        {
            if(rem.ContainsKey(kv.Key))
                rem[kv.Key]=Math.Max(0,rem[kv.Key]-kv.Value);
        }
        foreach(var part in parts.OrderByDescending(p=>p.Bounds.Width*p.Bounds.Height))
        {
            if(rem.GetValueOrDefault(part)<=0)continue;
            if(concave.Count>=18)break;
            try
            {
                var sh=NestingPolygonGeometry.Build(part,0,false);
                double bbox=sh.Bounds.Width*sh.Bounds.Height;
                if(bbox<=1000)continue;
                double fill=sh.MaterialAreaMm2/bbox;
                if(fill>=0.86)continue;
                var outer=NestingPolygonGeometry.BuildOuterProxy(part,0,false,80);
                if(outer.Count<3)continue;
                var inf=Clipper.InflatePaths(new Paths64{outer},sep*scale,JoinType.Miter,EndType.Polygon);
                if(inf.Count==0)continue;
                concave.Add((part,sh,outer,inf,fill));
            }
            catch { }
        }
        if(concave.Count<2)return result;

        static Paths64 ShiftPath(Path64 path,double dx,double dy,double sc)
        {
            long ix=(long)Math.Round(dx*sc),iy=(long)Math.Round(dy*sc);
            var shifted=new Path64(path.Count);
            foreach(var p in path)shifted.Add(new Point64(p.X+ix,p.Y+iy));
            return new Paths64{shifted};
        }

        var proposals=new List<(double SavedMm2,int HostIdx,int OccIdx,double OccAngle,bool OccMir,double Dx,double Dy)>();
        var occAngles=new[]{180.0,0.0,90.0,270.0};
        for(int i=0;i<concave.Count;i++)
        {
            if(sw.Elapsed.TotalSeconds>=limitSec)break;
            var host=concave[i];
            double hw=host.Shape.Bounds.Width,hh=host.Shape.Bounds.Height;
            var infOuter=host.InfHost.OrderByDescending(p=>Math.Abs(Clipper.Area(p))).First();

            for(int j=i+1;j<concave.Count;j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if(sw.Elapsed.TotalSeconds>=limitSec)break;
                var occ=concave[j];
                if(ReferenceEquals(host.Part,occ.Part))continue;
                double ow0=occ.Shape.Bounds.Width,oh0=occ.Shape.Bounds.Height;
                double ratio=(hw*hh)/Math.Max(1.0,ow0*oh0);
                if(ratio>4.0||ratio<0.25)continue;

                double sepSideX=Math.Max(hh,oh0)*(hw+ow0+options.GapMm);
                double sepSideY=Math.Max(hw,ow0)*(hh+oh0+options.GapMm);
                double sepSideRotX=Math.Max(hh,ow0)*(hw+oh0+options.GapMm);
                double sepSideRotY=Math.Max(hw,oh0)*(hh+ow0+options.GapMm);
                double separateArea=Math.Min(Math.Min(sepSideX,sepSideY),Math.Min(sepSideRotX,sepSideRotY));

                double bestSaved=0;
                (double ang,bool mir,double dx,double dy) bestCfg=default;
                foreach(double occAngle in occAngles)
                foreach(bool occMir in occ.Part.AllowAutoMirror?new[]{false,true}:new[]{false})
                {
                    NestingShape occSh;
                    try{occSh=NestingPolygonGeometry.Build(occ.Part,occAngle,occMir);}
                    catch{continue;}
                    var orbOuter=NestingPolygonGeometry.BuildOuterProxy(occ.Part,occAngle,occMir,80);
                    if(orbOuter.Count<3)continue;
                    double ow=occSh.Bounds.Width,oh=occSh.Bounds.Height;

                    var negOrb=new Path64(orbOuter.Select(p=>new Point64(-p.X,-p.Y)));
                    var rawNfp=Clipper.MinkowskiSum(negOrb,infOuter,true);
                    var nfp=rawNfp.Count>0?Clipper.Union(rawNfp,FillRule.NonZero):rawNfp;
                    if(nfp.Count==0)continue;

                    var cands=new List<(double Saved,double Dx,double Dy)>();
                    void AddCand(double dx,double dy)
                    {
                        double minX=Math.Min(0,dx),minY=Math.Min(0,dy);
                        double maxX=Math.Max(hw,dx+ow),maxY=Math.Max(hh,dy+oh);
                        double pw=maxX-minX,ph=maxY-minY;
                        double area=pw*ph;
                        if(area>separateArea*0.92)return;
                        bool fits=(pw<=usableW+1e-6&&ph<=usableH+1e-6)||
                                  (ph<=usableW+1e-6&&pw<=usableH+1e-6);
                        if(!fits)return;
                        cands.Add((separateArea-area,dx,dy));
                    }

                    foreach(var poly in nfp)
                    {
                        if(poly.Count<3)continue;
                        bool isPocket=Clipper.Area(poly)<0;
                        int step=poly.Count>48&&!isPocket?Math.Max(1,poly.Count/48):1;
                        for(int k=0;k<poly.Count;k+=step)
                        {
                            var p1=poly[k];
                            var p2=poly[(k+1)%poly.Count];
                            AddCand(p1.X/scale,p1.Y/scale);
                            if(isPocket)AddCand((p1.X+p2.X)*0.5/scale,(p1.Y+p2.Y)*0.5/scale);
                        }
                    }

                    foreach(var cand in cands.OrderByDescending(c=>c.Saved).Take(4))
                    {
                        if(cand.Saved<=bestSaved)break;
                        if(Clipper.Intersect(ShiftPath(orbOuter,cand.Dx,cand.Dy,scale),host.InfHost,FillRule.NonZero).Count>0)
                            continue;
                        bestSaved=cand.Saved;
                        bestCfg=(occAngle,occMir,cand.Dx,cand.Dy);
                        break;
                    }
                }
                if(bestSaved>0)
                    proposals.Add((bestSaved,i,j,bestCfg.ang,bestCfg.mir,bestCfg.dx,bestCfg.dy));
            }
        }

        foreach(var prop in proposals.OrderByDescending(p=>p.SavedMm2))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hPart=concave[prop.HostIdx].Part;
            var oPart=concave[prop.OccIdx].Part;
            int avail=Math.Min(rem.GetValueOrDefault(hPart),rem.GetValueOrDefault(oPart));
            if(avail<=0)continue;
            var hostP=new NestingPlacement(hPart,1,1500,1500,0,0,false);
            var occP=new NestingPlacement(oPart,1,1500+prop.Dx,1500+prop.Dy,0,prop.OccAngle,prop.OccMir);
            var built=BuildFromPlacements(hostP,occP,options,avail,out _);
            if(built==null)continue;
            rem[hPart]-=avail;
            rem[oPart]-=avail;
            result.Add(built);
            report?.Invoke(CoreLoc.T(
                $"Замок-пара: {hPart.Name} + {oPart.Name} ({built.CompositeW:0.#}x{built.CompositeH:0.#})",
                $"Interlock pair: {hPart.Name} + {oPart.Name} ({built.CompositeW:0.#}x{built.CompositeH:0.#})"));
        }
        return result;
    }


    public static (PartDefinition[] Sources, Dictionary<PartDefinition, PartDefinition> RemapToOriginal) ApplyPairs(
        IReadOnlyList<PartDefinition> originalSources,
        IReadOnlyList<Built> pairs)
    {
        var rem=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        foreach(var orig in originalSources)
            rem[orig]=rem.GetValueOrDefault(orig)+orig.Quantity;

        var emitted=new List<PartDefinition>();
        var remap=new Dictionary<PartDefinition,PartDefinition>(ReferenceEqualityComparer.Instance);

        foreach(var pair in pairs)
        {
            int remHost=rem.GetValueOrDefault(pair.Host);
            int remOcc=rem.GetValueOrDefault(pair.Occupant);
            int avail=pair.IsSelfPair?remHost/2:Math.Min(remHost,remOcc);
            int actual=Math.Min(pair.PairCount,avail);
            if(actual<=0)continue;

            if(pair.IsSelfPair)
            {
                rem[pair.Host]=remHost-actual*2;
            }
            else
            {
                rem[pair.Host]=remHost-actual;
                rem[pair.Occupant]=remOcc-actual;
            }

            var comp=actual==pair.Composite.Quantity
                ?pair.Composite
                :pair.Composite with{Quantity=actual};
            if(!ReferenceEquals(comp,pair.Composite))
                remap[comp]=pair.Composite;
            emitted.Add(comp);
        }

        foreach(var orig in originalSources)
        {
            int remQty=rem.GetValueOrDefault(orig);
            if(remQty<=0)continue;
            if(remQty==orig.Quantity)
            {
                emitted.Add(orig);
            }
            else
            {
                var leftover=orig with{Quantity=remQty};
                remap[leftover]=orig;
                emitted.Add(leftover);
            }
            rem[orig]=0;
        }

        return (emitted.ToArray(),remap);
    }

    private static DxfElement Translate(DxfElement e,double dx,double dy)=>e.Kind switch
    {
        ElementKind.Line=>e with{X=e.X+dx,Y=e.Y+dy,X2=e.X2+dx,Y2=e.Y2+dy},
        ElementKind.Arc=>e with{X=e.X+dx,Y=e.Y+dy},
        _=>e with{X=e.X+dx,Y=e.Y+dy}
    };

    /// <summary>Decomposes composite placements back into host+occupant
    /// placements for any composite rotation and reflection.</summary>
    public static NestingResult Decompose(NestingResult layout,
        IReadOnlyList<Built> pairs,
        IReadOnlyDictionary<PartDefinition,PartDefinition>? remapToOriginal=null)
    {
        if(pairs.Count==0&&(remapToOriginal==null||remapToOriginal.Count==0))return layout;
        var byPart=new Dictionary<PartDefinition,Built>(ReferenceEqualityComparer.Instance);
        foreach(var p in pairs)byPart[p.Composite]=p;
        var compOriginCache=new Dictionary<PartDefinition,Bounds2D>(ReferenceEqualityComparer.Instance);

        static (double X,double Y) TransformPt((double X,double Y) pt,double deg,bool mir)
        {
            double x=mir?-pt.X:pt.X;
            double y=pt.Y;
            double rad=deg*Math.PI/180.0;
            double cos=Math.Cos(rad),sin=Math.Sin(rad);
            return (x*cos-y*sin,x*sin+y*cos);
        }

        var result=new NestingResult{Options=layout.Options};
        foreach(var sheet in layout.Sheets)
        {
            var ns=new NestingSheet{Index=sheet.Index};
            ns.Graphics.AddRange(sheet.Graphics);
            foreach(var p in sheet.Placements)
            {
                var resolvedPart=(remapToOriginal!=null&&remapToOriginal.TryGetValue(p.Part,out var origPart))
                    ?origPart
                    :p.Part;
                if(!byPart.TryGetValue(resolvedPart,out var pair))
                {
                    ns.Placements.Add(ReferenceEquals(resolvedPart,p.Part)?p:p with{Part=resolvedPart});
                    continue;
                }

                if(!compOriginCache.TryGetValue(pair.Composite,out var compOrigin0))
                    compOriginCache[pair.Composite]=compOrigin0=PlacementGeometry.RotatedCutBounds(pair.Composite,0,false);
                var (hostPl, occPl) = DecomposePairPlacement(pair, compOrigin0, p, sheet.Index, TransformPt);
                ns.Placements.Add(hostPl);
                ns.Placements.Add(occPl);
            }
            result.Sheets.Add(ns);
        }

        var nextInstance=new Dictionary<PartDefinition,int>(ReferenceEqualityComparer.Instance);
        foreach(var sheet in result.Sheets)
        {
            for(int i=0;i<sheet.Placements.Count;i++)
            {
                var pl=sheet.Placements[i];
                int inst=nextInstance.GetValueOrDefault(pl.Part)+1;
                nextInstance[pl.Part]=inst;
                if(pl.Instance!=inst)
                    sheet.Placements[i]=pl with{Instance=inst};
            }
        }
        return result;
    }

    private static (NestingPlacement Host, NestingPlacement Occupant) DecomposePairPlacement(
        Built pair,
        Bounds2D compOrigin0,
        NestingPlacement p,
        int sheetIndex,
        Func<(double X, double Y), double, bool, (double X, double Y)> transformPt)
    {
        var compBounds = PlacementGeometry.RotatedCutBounds(pair.Composite, p.RotationDegrees, p.Mirrored);

        bool hostMir = pair.HostMirrored0 ^ p.Mirrored;
        double hostAng = PlacementGeometry.Normalize(
            p.Mirrored ? (p.RotationDegrees - pair.HostAngle0) : (pair.HostAngle0 + p.RotationDegrees));
        var hostNative0 = PlacementGeometry.RotatedCutBounds(pair.Host, pair.HostAngle0, pair.HostMirrored0);
        var hostFinal = PlacementGeometry.RotatedCutBounds(pair.Host, hostAng, hostMir);
        var cHost = (pair.HostOffset0.X + compOrigin0.MinX - hostNative0.MinX,
                     pair.HostOffset0.Y + compOrigin0.MinY - hostNative0.MinY);
        var tHost = transformPt(cHost, p.RotationDegrees, p.Mirrored);
        double hx = tHost.X + (p.OriginX - compBounds.MinX) + hostFinal.MinX;
        double hy = tHost.Y + (p.OriginY - compBounds.MinY) + hostFinal.MinY;
        var hostPl = new NestingPlacement(pair.Host, 1, hx, hy, sheetIndex, hostAng, hostMir) { Id = Guid.NewGuid() };

        bool occMir = pair.OccMirrored0 ^ p.Mirrored;
        double occAng = PlacementGeometry.Normalize(
            p.Mirrored ? (p.RotationDegrees - pair.OccAngle0) : (pair.OccAngle0 + p.RotationDegrees));
        var occNative0 = PlacementGeometry.RotatedCutBounds(pair.Occupant, pair.OccAngle0, pair.OccMirrored0);
        var occFinal = PlacementGeometry.RotatedCutBounds(pair.Occupant, occAng, occMir);
        var cOcc = (pair.OccOffset0.X + compOrigin0.MinX - occNative0.MinX,
                    pair.OccOffset0.Y + compOrigin0.MinY - occNative0.MinY);
        var tOcc = transformPt(cOcc, p.RotationDegrees, p.Mirrored);
        double ox = tOcc.X + (p.OriginX - compBounds.MinX) + occFinal.MinX;
        double oy = tOcc.Y + (p.OriginY - compBounds.MinY) + occFinal.MinY;
        var occPl = new NestingPlacement(pair.Occupant, 1, ox, oy, sheetIndex, occAng, occMir) { Id = Guid.NewGuid() };

        return (hostPl, occPl);
    }

    /// <summary>
    /// On each sheet, looks for co-located identical concave parts (e.g. U-brackets) and snaps pairs
    /// into their precomputed mouth-to-mouth lock when it fits safely without expanding the sheet frontier.
    /// </summary>
    public static NestingResult TryInterlockSameSheetPairs(
        NestingResult layout,
        IReadOnlyList<Built> selfPairs,
        int rotationStepDegrees,
        CancellationToken cancellationToken = default)
    {
        if (selfPairs.Count == 0 || layout.Sheets.Count == 0) return layout;

        static (double X, double Y) TransformPt((double X, double Y) pt, double deg, bool mir)
        {
            double x = mir ? -pt.X : pt.X;
            double y = pt.Y;
            double rad = deg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            return (x * cos - y * sin, x * sin + y * cos);
        }

        var pairByPart = new Dictionary<PartDefinition, Built>(ReferenceEqualityComparer.Instance);
        foreach (var sp in selfPairs)
        {
            if (ReferenceEquals(sp.Host, sp.Occupant) && !pairByPart.ContainsKey(sp.Host))
                pairByPart[sp.Host] = sp;
        }
        if (pairByPart.Count == 0) return layout;

        var copy = new NestingResult { Options = layout.Options };
        foreach (var sh in layout.Sheets)
        {
            var ns = new NestingSheet { Index = sh.Index };
            ns.Placements.AddRange(sh.Placements);
            ns.Graphics.AddRange(sh.Graphics);
            copy.Sheets.Add(ns);
        }

        var orthoAngles = new[] { 0.0, 90.0, 180.0, 270.0 };
        var opts = layout.Options;
        bool anyChanged = false;

        for (int s = 0; s < copy.Sheets.Count; s++)
        {
            var sheet = copy.Sheets[s];
            if (sheet.Placements.Count < 2) continue;

            var lockedIds = new HashSet<Guid>();
            bool sheetImproved = true;
            while (sheetImproved)
            {
                sheetImproved = false;
                cancellationToken.ThrowIfCancellationRequested();

                // Group unlocked placements by part
                var byPart = new Dictionary<PartDefinition, List<int>>(ReferenceEqualityComparer.Instance);
                for (int i = 0; i < sheet.Placements.Count; i++)
                {
                    var pl = sheet.Placements[i];
                    if (lockedIds.Contains(pl.Id) || !pairByPart.ContainsKey(pl.Part)) continue;
                    if (!byPart.TryGetValue(pl.Part, out var idxs))
                        byPart[pl.Part] = idxs = new List<int>();
                    idxs.Add(i);
                }

                foreach (var kv in byPart)
                {
                    if (kv.Value.Count < 2) continue;
                    var pair = pairByPart[kv.Key];
                    var compOrigin0 = PlacementGeometry.RotatedCutBounds(pair.Composite, 0, false);

                    // Pick the closest pair of instances on this sheet
                    int bestI = -1, bestJ = -1;
                    double bestDist2 = double.PositiveInfinity;
                    var idxs = kv.Value;
                    for (int a = 0; a < idxs.Count; a++)
                    for (int b = a + 1; b < idxs.Count; b++)
                    {
                        var ba = PlacementGeometry.PlacedCutBounds(sheet.Placements[idxs[a]]);
                        var bb = PlacementGeometry.PlacedCutBounds(sheet.Placements[idxs[b]]);
                        double dx = (ba.MinX + ba.MaxX) * 0.5 - (bb.MinX + bb.MaxX) * 0.5;
                        double dy = (ba.MinY + ba.MaxY) * 0.5 - (bb.MinY + bb.MaxY) * 0.5;
                        double d2 = dx * dx + dy * dy;
                        if (d2 < bestDist2) { bestDist2 = d2; bestI = idxs[a]; bestJ = idxs[b]; }
                    }
                    if (bestI < 0) continue;

                    var plA = sheet.Placements[bestI];
                    var plB = sheet.Placements[bestJ];
                    var bA = PlacementGeometry.PlacedCutBounds(plA);
                    var bB = PlacementGeometry.PlacedCutBounds(plB);

                    // Check if they are NOT already interlocked (combined bbox area significantly bigger than pair)
                    double curUnionW = Math.Max(bA.MaxX, bB.MaxX) - Math.Min(bA.MinX, bB.MinX);
                    double curUnionH = Math.Max(bA.MaxY, bB.MaxY) - Math.Min(bA.MinY, bB.MinY);
                    if (curUnionW * curUnionH <= pair.CompositeW * pair.CompositeH * 1.04)
                    {
                        lockedIds.Add(plA.Id);
                        lockedIds.Add(plB.Id);
                        continue;
                    }

                    double oldSheetMaxX = sheet.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
                    double oldSheetMaxY = sheet.Placements.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);
                    double oldSpanScore = Math.Min(bA.MaxX, bB.MaxX) + Math.Max(bA.MaxX, bB.MaxX) * 10.0 + curUnionW * curUnionH * 0.001;

                    var remaining = new List<NestingPlacement>(sheet.Placements.Count - 2);
                    for (int k = 0; k < sheet.Placements.Count; k++)
                        if (k != bestI && k != bestJ) remaining.Add(sheet.Placements[k]);

                    double remMaxX = remaining.Count == 0 ? opts.MarginMm : remaining.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxX);
                    double remMaxY = remaining.Count == 0 ? opts.MarginMm : remaining.Max(p => PlacementGeometry.PlacedCutBounds(p).MaxY);

                    (NestingPlacement H, NestingPlacement O)? bestPair = null;
                    double bestPairCost = double.PositiveInfinity;

                    var anchorPts = new[] { (bA.MinX, bA.MinY), (bB.MinX, bB.MinY), (Math.Min(bA.MinX, bB.MinX), Math.Min(bA.MinY, bB.MinY)) };
                    foreach (var (ax, ay) in anchorPts)
                    foreach (double ang in orthoAngles)
                    foreach (bool mir in kv.Key.AllowAutoMirror ? new[] { false, true } : new[] { false })
                    {
                        var cb = PlacementGeometry.RotatedCutBounds(pair.Composite, ang, mir);
                        if (cb.Width > opts.SheetWidthMm - 2 * opts.MarginMm + 1e-6 ||
                            cb.Height > opts.SheetHeightMm - 2 * opts.MarginMm + 1e-6)
                            continue;

                        double maxPx = Math.Max(opts.MarginMm, opts.SheetWidthMm - opts.MarginMm - cb.Width);
                        double maxPy = Math.Max(opts.MarginMm, opts.SheetHeightMm - opts.MarginMm - cb.Height);
                        // Clamp anchor inside usable sheet
                        double px = Math.Clamp(ax, opts.MarginMm, maxPx);
                        double py = Math.Clamp(ay, opts.MarginMm, maxPy);
                        // Also try right-aligned to old max(bA.MaxX, bB.MaxX)
                        double rx = Math.Clamp(Math.Max(bA.MaxX, bB.MaxX) - cb.Width, opts.MarginMm, maxPx);
                        double ty = Math.Clamp(Math.Max(bA.MaxY, bB.MaxY) - cb.Height, opts.MarginMm, maxPy);

                        foreach (var (tx, tyy) in new[] { (px, py), (rx, py), (px, ty) })
                        {
                            double newSheetMaxX = Math.Max(remMaxX, tx + cb.Width);
                            double newSheetMaxY = Math.Max(remMaxY, tyy + cb.Height);
                            if (newSheetMaxX > oldSheetMaxX + 0.5 || newSheetMaxY > oldSheetMaxY + 0.5) continue;

                            var compPl = new NestingPlacement(pair.Composite, 1, tx, tyy, sheet.Index, ang, mir);
                            var (hPl, oPl) = DecomposePairPlacement(pair, compOrigin0, compPl, sheet.Index, TransformPt);
                            if (!LayoutSafety.CanPlaceFast(hPl, remaining, opts)) continue;
                            var withH = new List<NestingPlacement>(remaining.Count + 1);
                            withH.AddRange(remaining);
                            withH.Add(hPl);
                            if (!LayoutSafety.CanPlaceFast(oPl, withH, opts)) continue;

                            double cost = newSheetMaxX * 10000.0 + newSheetMaxY * 100.0 + tx + tyy * 0.1;
                            if (cost < bestPairCost)
                            {
                                bestPairCost = cost;
                                bestPair = (hPl with { Id = plA.Id, Instance = plA.Instance },
                                            oPl with { Id = plB.Id, Instance = plB.Instance });
                            }
                        }
                    }

                    if (bestPair is { } win)
                    {
                        sheet.Placements[bestI] = win.H;
                        sheet.Placements[bestJ] = win.O;
                        lockedIds.Add(win.H.Id);
                        lockedIds.Add(win.O.Id);
                        sheetImproved = true;
                        anyChanged = true;
                        break;
                    }
                    else
                    {
                        lockedIds.Add(plA.Id);
                        lockedIds.Add(plB.Id);
                    }
                }
            }
        }

        if (!anyChanged) return layout;
        return LayoutSafety.ValidateAll(copy, out _) ? copy : layout;
    }
}
