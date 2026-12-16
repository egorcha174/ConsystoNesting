using System.Collections.Concurrent;
using Clipper2Lib;
using Consysto.FlatPattern.Geometry;

namespace Consysto.Nesting.Core;

public sealed record ProductionSettings(IReadOnlyDictionary<string,double> MaterialDensitiesKgM3,
 double CutSpeedMmPerMin=3000,double EngraveSpeedMmPerMin=6000,double PierceSeconds=0.5,
 double KerfAllowanceMm=1,double MinimumRemnantDimensionMm=100,
 bool UseMaterialCuttingModes=true,double LaserPowerKw=3.0,LaserAssistGas AssistGas=LaserAssistGas.Auto,
 double DynamicsFactor=1.20)
{
 public static ProductionSettings Default {get;}=new(new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase){["Сталь"]=7850,["Черная сталь"]=7850,["Оцинкованная сталь"]=7850,["Оцинковка"]=7850,["Нержавеющая сталь"]=8000,["Алюминий"]=2700,["Латунь"]=8500,["Медь"]=8960});
 public bool TryGetDensity(string material,out double density)
 {
  if(MaterialDensitiesKgM3.TryGetValue(material.Trim(),out density)&&double.IsFinite(density)&&density>0)return true;
  var match=MaterialDensitiesKgM3.Where(x=>!string.IsNullOrWhiteSpace(x.Key)&&double.IsFinite(x.Value)&&x.Value>0&&material.StartsWith(x.Key,StringComparison.OrdinalIgnoreCase)).OrderByDescending(x=>x.Key.Length).FirstOrDefault();
  density=match.Value;return !string.IsNullOrEmpty(match.Key);
 }
 public bool HasDensityFor(string material)=>TryGetDensity(material,out _);
 public double DensityFor(string material)=>TryGetDensity(material,out var d)?d:7850;
}

public sealed record RemnantRectangle(int SheetIndex,double X,double Y,double WidthMm,double HeightMm,int Number=0){public double AreaMm2=>WidthMm*HeightMm;}
public sealed record RemnantCutOptions(bool Enabled=true,double KerfAllowanceMm=1,double MinimumRemnantDimensionMm=100,double TextHeightMm=12);
public sealed record PartProductionRow(string Name,string Material,double ThicknessMm,int Quantity,double AreaMm2,double CutLengthMm,double EngraveLengthMm,int PierceCount,double DensityKgM3,double MassKg,double CutSpeedMmPerMin=0,double PierceSeconds=0,string AssistGas="",double EstimatedCutMinutes=0,double EstimatedPierceMinutes=0);
public sealed record SheetProductionRow(int SheetIndex,int PartCount,double MaterialAreaMm2,double CutLengthMm,double EngraveLengthMm,int PierceCount,double RemnantAreaMm2,double RemnantMassKg,IReadOnlyList<RemnantRectangle> Remnants);
public sealed record ProductionReport(int SheetCount,int PartCount,double StockAreaMm2,double PartAreaMm2,double RemnantAreaMm2,double WasteAreaMm2,double StockMassKg,double PartMassKg,double RemnantMassKg,double WasteMassKg,double CutLengthMm,double EngraveLengthMm,int PierceCount,double EstimatedCutMinutes,double EstimatedEngraveMinutes,double EstimatedPierceMinutes,double EstimatedTotalMinutes,IReadOnlyList<PartProductionRow> Parts,IReadOnlyList<SheetProductionRow> Sheets,IReadOnlyList<string> Warnings,double LaserPowerKw=3.0,string AssistGas="Auto",double DynamicsFactor=1.20,bool UsedMaterialCuttingModes=false);

/// <summary>Exact contour-aware disjoint rectangular remnants (exterior, open pockets, and interior frame windows) and production estimates. Geometry is in mm.</summary>
public static class ProductionAnalysis
{
 private const double Scale = NestingPolygonGeometry.Scale;
 private const double ChordGuardMm = 0.04;
 private static readonly ConcurrentDictionary<(PartDefinition Part, long Ang100, bool Mirrored, long Clear100), Paths64> InflatedPartCache = new(PartTupleComparers.PartLongBoolLong);

 public static IReadOnlyList<RemnantRectangle> FindRectangularRemnants(NestingSheet sheet,NestingOptions o,double kerfAllowanceMm=1,double minimumDimensionMm=100)
 {
  if(!double.IsFinite(kerfAllowanceMm)||kerfAllowanceMm<0||!double.IsFinite(minimumDimensionMm)||minimumDimensionMm<0)
   throw new ArgumentOutOfRangeException(nameof(kerfAllowanceMm));

  double l=o.MarginMm,b=o.MarginMm,r=o.SheetWidthMm-o.MarginMm,t=o.SheetHeightMm-o.MarginMm;
  if(r-l<Math.Max(1e-3,minimumDimensionMm)||t-b<Math.Max(1e-3,minimumDimensionMm))
   return Array.Empty<RemnantRectangle>();

  var cutGraphics=sheet.Graphics.Where(g=>g.Layer.Equals("CUT",StringComparison.OrdinalIgnoreCase)).ToList();
  if(sheet.Placements.Count==0&&cutGraphics.Count==0)
   return Array.Empty<RemnantRectangle>();

  double clearance=Math.Max(o.GapMm,kerfAllowanceMm*0.5);
  double inflateDelta=(clearance+ChordGuardMm)*Scale;

  var sheetBox=new Paths64{MakeBox64(l,b,r,t)};
  var occupied=new Paths64(sheet.Placements.Count*2+cutGraphics.Count*2);

  foreach(var p in sheet.Placements)
   occupied.AddRange(GetInflatedPlacementPaths(p,clearance));

  foreach(var g in cutGraphics)
   occupied.AddRange(InflateCutGraphic(g,inflateDelta));

  if(occupied.Count==0)
   return Array.Empty<RemnantRectangle>();

  var freePolys=Clipper.Difference(sheetBox,occupied,FillRule.NonZero);
  if(freePolys.Count==0)
   return Array.Empty<RemnantRectangle>();

  freePolys=Clipper.SimplifyPaths(freePolys,20);
  var componentPaths=SplitIntoConnectedComponents(freePolys,minimumDimensionMm);
  var found=new List<RemnantRectangle>();

  foreach(var comp in componentPaths)
  {
   var cur=comp;
   for(int iter=0;iter<16&&cur.Count>0;iter++)
   {
    if(!TryFindLargestInscribedRect(cur,minimumDimensionMm,out var rect))
     break;
    double rw=rect.X1-rect.X0,rh=rect.Y1-rect.Y0;
    if(rw+1e-6<minimumDimensionMm||rh+1e-6<minimumDimensionMm)
     break;
    found.Add(new RemnantRectangle(sheet.Index,rect.X0,rect.Y0,rw,rh));
    var subtract=new Paths64{MakeBox64(rect.X0-clearance-ChordGuardMm,rect.Y0-clearance-ChordGuardMm,rect.X1+clearance+ChordGuardMm,rect.Y1+clearance+ChordGuardMm)};
    cur=Clipper.Difference(cur,subtract,FillRule.NonZero);
   }
  }

  var ordered=found.OrderByDescending(x=>x.AreaMm2).ThenBy(x=>x.Y).ThenBy(x=>x.X).ToArray();
  for(int i=0;i<ordered.Length;i++)ordered[i]=ordered[i] with{Number=i+1};
  return ordered;
 }

 private static Paths64 GetInflatedPlacementPaths(NestingPlacement p,double clearanceMm)
 {
  if(InflatedPartCache.Count>4096)InflatedPartCache.Clear();
  double normDeg=PlacementGeometry.Normalize(p.RotationDegrees);
  long angKey=(long)Math.Round(normDeg*100.0);
  long clrKey=(long)Math.Round(clearanceMm*100.0);
  var localInf=InflatedPartCache.GetOrAdd((p.Part,angKey,p.Mirrored,clrKey),static key=>
  {
   try
   {
    var sh=NestingPolygonGeometry.Build(key.Part,key.Ang100/100.0,key.Mirrored);
    double inf=(key.Clear100/100.0+ChordGuardMm)*Scale;
    return Clipper.InflatePaths(sh.Paths,inf,JoinType.Round,EndType.Polygon);
   }
   catch
   {
    var b=PlacementGeometry.RotatedCutBounds(key.Part,key.Ang100/100.0,key.Mirrored);
    double c=key.Clear100/100.0+ChordGuardMm;
    return new Paths64{MakeBox64(-c,-c,(b.MaxX-b.MinX)+c,(b.MaxY-b.MinY)+c)};
   }
  });
  return TranslatePaths(localInf,p.OriginX,p.OriginY);
 }

 private static Paths64 InflateCutGraphic(SheetGraphicItem g,double inflateDelta)
 {
  double delta=Math.Max(0.05*Scale,inflateDelta);
  if(g.Kind==GraphicShapeKind.Rectangle)
  {
   var b=SheetGraphicGeometry.GetBounds(g);
   return Clipper.InflatePaths(new Paths64{MakeBox64(b.MinX,b.MinY,b.MaxX,b.MaxY)},delta,JoinType.Round,EndType.Polygon);
  }
  if(g.Kind==GraphicShapeKind.Circle)
  {
   double r=Math.Max(0.1,Math.Abs(g.X2));
   int steps=Math.Clamp((int)Math.Ceiling(2*Math.PI*r/1.5),24,180);
   var ring=new Path64(steps);
   for(int i=0;i<steps;i++)
   {
    double a=2*Math.PI*i/steps;
    ring.Add(new Point64((long)Math.Round((g.X1+r*Math.Cos(a))*Scale),(long)Math.Round((g.Y1+r*Math.Sin(a))*Scale)));
   }
   return Clipper.InflatePaths(new Paths64{ring},delta,JoinType.Round,EndType.Polygon);
  }
  var res=new Paths64();
  foreach(var el in SheetGraphicGeometry.ToDxfElements(g).Where(e=>e.Layer.Equals("CUT",StringComparison.OrdinalIgnoreCase)))
  {
   if(el.Kind==ElementKind.Line)
   {
    var open=new Path64
    {
     new((long)Math.Round(el.X*Scale),(long)Math.Round(el.Y*Scale)),
     new((long)Math.Round(el.X2*Scale),(long)Math.Round(el.Y2*Scale))
    };
    res.AddRange(Clipper.InflatePaths(new Paths64{open},delta,JoinType.Round,EndType.Round));
   }
   else if(el.Kind==ElementKind.Arc)
   {
    int steps=Math.Clamp((int)Math.Ceiling(Math.Abs(el.SweepDegrees)/4.0),6,90);
    var open=new Path64(steps+1);
    for(int i=0;i<=steps;i++)
    {
     double deg=el.StartDegrees+el.SweepDegrees*i/steps;
     double rad=deg*Math.PI/180.0;
     open.Add(new Point64((long)Math.Round((el.X+el.Radius*Math.Cos(rad))*Scale),(long)Math.Round((el.Y+el.Radius*Math.Sin(rad))*Scale)));
    }
    res.AddRange(Clipper.InflatePaths(new Paths64{open},delta,JoinType.Round,EndType.Round));
   }
   else if(el.Kind==ElementKind.Circle)
   {
    var b=SheetGraphicGeometry.GetBounds(g);
    res.Add(MakeBox64(b.MinX-delta/Scale,b.MinY-delta/Scale,b.MaxX+delta/Scale,b.MaxY+delta/Scale));
   }
  }
  return res;
 }

 private static List<Paths64> SplitIntoConnectedComponents(Paths64 freePolys,double minDimMm)
 {
  var outers=new List<(Path64 Poly,Rect64 Bounds,double Area)>();
  var holes=new List<(Path64 Poly,Rect64 Bounds,double Area)>();
  foreach(var p in freePolys)
  {
   if(p.Count<3)continue;
   double area=Clipper.Area(p)/(Scale*Scale);
   var b=Clipper.GetBounds(p);
   if(area>1.0)outers.Add((p,b,area));
   else if(area<-1.0)holes.Add((p,b,area));
  }
  var result=new List<Paths64>();
  if(outers.Count==0)return result;

  var holeLists=new List<Path64>[outers.Count];
  var netAreas=new double[outers.Count];
  for(int i=0;i<outers.Count;i++){holeLists[i]=new List<Path64>();netAreas[i]=outers[i].Area;}

  foreach(var h in holes)
  {
   var probe=h.Poly[0];
   int owner=-1;
   double bestArea=double.PositiveInfinity;
   for(int i=0;i<outers.Count;i++)
   {
    var ob=outers[i].Bounds;
    if(probe.X<ob.left||probe.X>ob.right||probe.Y<ob.top||probe.Y>ob.bottom)continue;
    if(outers[i].Area>=bestArea)continue;
    if(Clipper.PointInPolygon(probe,outers[i].Poly)!=PointInPolygonResult.IsOutside)
    {
     owner=i;bestArea=outers[i].Area;
    }
   }
   if(owner>=0){holeLists[owner].Add(h.Poly);netAreas[owner]+=h.Area;}
  }

  double minArea=Math.Max(1.0,minDimMm*minDimMm*0.85);
  for(int i=0;i<outers.Count;i++)
  {
   var b=outers[i].Bounds;
   double w=(b.right-b.left)/Scale,h=(b.bottom-b.top)/Scale;
   if(w+0.5<minDimMm||h+0.5<minDimMm||netAreas[i]<minArea)continue;
   var comp=new Paths64(1+holeLists[i].Count){outers[i].Poly};
   comp.AddRange(holeLists[i]);
   result.Add(comp);
  }
  return result;
 }

 private static bool TryFindLargestInscribedRect(
  Paths64 poly,
  double minDimMm,
  out (double X0,double Y0,double X1,double Y1) bestRect)
 {
  bestRect=default;
  if(poly.Count==0)return false;
  var bounds=Clipper.GetBounds(poly);
  double minX=bounds.left/Scale,maxX=bounds.right/Scale;
  double minY=bounds.top/Scale,maxY=bounds.bottom/Scale;
  double rw=maxX-minX,rh=maxY-minY;
  if(rw+1e-4<minDimMm||rh+1e-4<minDimMm)return false;

  // Fast path: exact axis-aligned rectangle component
  if(IsRectInside(minX+0.01,minY+0.01,maxX-0.01,maxY-0.01,poly))
  {
   var exact=ExpandRect(minX+0.01,minY+0.01,maxX-0.01,maxY-0.01,minX,minY,maxX,maxY,poly);
   if((exact.X1-exact.X0)+1e-6>=minDimMm&&(exact.Y1-exact.Y0)+1e-6>=minDimMm)
   {
    bestRect=exact;
    return true;
   }
  }

  int cols=Math.Clamp((int)Math.Ceiling(rw/4.0),24,112);
  int rows=Math.Clamp((int)Math.Ceiling(rh/4.0),24,112);
  double cw=rw/cols,ch=rh/rows;

  var heights=new int[cols];
  var candidates=new List<(double X0,double Y0,double X1,double Y1,double Area)>(16);
  var stack=new Stack<int>(cols+1);
  var xsBuf=new List<double>(32);
  var spansA=new List<(double L,double R)>(16);
  var spansB=new List<(double L,double R)>(16);
  var spansC=new List<(double L,double R)>(16);

  double minCandW=Math.Max(1.0,minDimMm-2.2*cw);
  double minCandH=Math.Max(1.0,minDimMm-2.2*ch);

  for(int r=0;r<rows;r++)
  {
   double y0=minY+r*ch;
   FillScanlineSpans(poly,(y0+0.10*ch)*Scale,xsBuf,spansA);
   FillScanlineSpans(poly,(y0+0.50*ch)*Scale,xsBuf,spansB);
   FillScanlineSpans(poly,(y0+0.90*ch)*Scale,xsBuf,spansC);

   for(int c=0;c<cols;c++)
   {
    double cx0=minX+c*cw+0.02*cw;
    double cx1=minX+(c+1)*cw-0.02*cw;
    bool ok=SpanCovers(spansA,cx0,cx1)&&SpanCovers(spansB,cx0,cx1)&&SpanCovers(spansC,cx0,cx1);
    heights[c]=ok?heights[c]+1:0;
   }

   stack.Clear();
   for(int i=0;i<=cols;i++)
   {
    int cur=i==cols?0:heights[i];
    while(stack.Count>0&&cur<heights[stack.Peek()])
    {
     int hCells=heights[stack.Pop()];
     int startCol=stack.Count==0?0:stack.Peek()+1;
     int wCells=i-startCol;
     double wMm=wCells*cw,hMm=hCells*ch;
     if(wMm>=minCandW&&hMm>=minCandH)
     {
      double rx0=minX+startCol*cw;
      double rx1=minX+(startCol+wCells)*cw;
      double ry0=minY+(r-hCells+1)*ch;
      double ry1=minY+(r+1)*ch;
      AddTopCandidate(candidates,(rx0,ry0,rx1,ry1,wMm*hMm));
     }
    }
    stack.Push(i);
   }
  }

  double bestArea=0;
  bool foundAny=false;
  foreach(var cand in candidates.OrderByDescending(c=>c.Area))
  {
   if(!TryEnsureValidSeed(cand.X0,cand.Y0,cand.X1,cand.Y1,poly,out var seed))
    continue;
   var refined=ExpandRect(seed.X0,seed.Y0,seed.X1,seed.Y1,minX,minY,maxX,maxY,poly);
   double w=refined.X1-refined.X0,h=refined.Y1-refined.Y0;
   if(w+1e-6<minDimMm||h+1e-6<minDimMm)continue;
   double area=w*h;
   if(area>bestArea)
   {
    bestArea=area;
    bestRect=refined;
    foundAny=true;
   }
  }
  return foundAny;
 }

 private static void AddTopCandidate(
  List<(double X0,double Y0,double X1,double Y1,double Area)> list,
  (double X0,double Y0,double X1,double Y1,double Area) cand)
 {
  for(int i=0;i<list.Count;i++)
  {
   var ex=list[i];
   if(Math.Abs(ex.X0-cand.X0)<6&&Math.Abs(ex.Y0-cand.Y0)<6&&Math.Abs(ex.X1-cand.X1)<6&&Math.Abs(ex.Y1-cand.Y1)<6)
   {
    if(cand.Area>ex.Area)list[i]=cand;
    return;
   }
  }
  if(list.Count<10)
  {
   list.Add(cand);
   return;
  }
  int minIdx=0;
  for(int i=1;i<list.Count;i++)
   if(list[i].Area<list[minIdx].Area)minIdx=i;
  if(cand.Area>list[minIdx].Area)
   list[minIdx]=cand;
 }

 private static bool TryEnsureValidSeed(
  double x0,double y0,double x1,double y1,Paths64 poly,
  out (double X0,double Y0,double X1,double Y1) seed)
 {
  if(IsRectInside(x0,y0,x1,y1,poly)){seed=(x0,y0,x1,y1);return true;}
  double cx=(x0+x1)*0.5,cy=(y0+y1)*0.5;
  double hw=(x1-x0)*0.5,hh=(y1-y0)*0.5;
  // Binary search uniform inset up to 18% to clear any tiny concave corner notch
  double lo=0.0,hi=0.18;
  var hs=(cx-hw*(1-hi),cy-hh*(1-hi),cx+hw*(1-hi),cy+hh*(1-hi));
  if(!IsRectInside(hs.Item1,hs.Item2,hs.Item3,hs.Item4,poly)){seed=default;return false;}
  for(int it=0;it<7;it++)
  {
   double mid=(lo+hi)*0.5;
   if(IsRectInside(cx-hw*(1-mid),cy-hh*(1-mid),cx+hw*(1-mid),cy+hh*(1-mid),poly))
    hi=mid;
   else
    lo=mid;
  }
  seed=(cx-hw*(1-hi),cy-hh*(1-hi),cx+hw*(1-hi),cy+hh*(1-hi));
  return true;
 }

 private static (double X0,double Y0,double X1,double Y1) ExpandRect(
  double x0,double y0,double x1,double y1,
  double limMinX,double limMinY,double limMaxX,double limMaxY,
  Paths64 poly)
 {
  // Left
  {
   double lo=limMinX,hi=x0;
   if(IsRectInside(lo,y0,x1,y1,poly))x0=lo;
   else
   {
    for(int i=0;i<11;i++){double mid=(lo+hi)*0.5;if(IsRectInside(mid,y0,x1,y1,poly))hi=mid;else lo=mid;}
    x0=hi;
   }
  }
  // Right
  {
   double lo=x1,hi=limMaxX;
   if(IsRectInside(x0,y0,hi,y1,poly))x1=hi;
   else
   {
    for(int i=0;i<11;i++){double mid=(lo+hi)*0.5;if(IsRectInside(x0,y0,mid,y1,poly))lo=mid;else hi=mid;}
    x1=lo;
   }
  }
  // Bottom
  {
   double lo=limMinY,hi=y0;
   if(IsRectInside(x0,lo,x1,y1,poly))y0=lo;
   else
   {
    for(int i=0;i<11;i++){double mid=(lo+hi)*0.5;if(IsRectInside(x0,mid,x1,y1,poly))hi=mid;else lo=mid;}
    y0=hi;
   }
  }
  // Top
  {
   double lo=y1,hi=limMaxY;
   if(IsRectInside(x0,y0,x1,hi,poly))y1=hi;
   else
   {
    for(int i=0;i<11;i++){double mid=(lo+hi)*0.5;if(IsRectInside(x0,y0,x1,mid,poly))lo=mid;else hi=mid;}
    y1=lo;
   }
  }
  return (Math.Round(x0,2),Math.Round(y0,2),Math.Round(x1,2),Math.Round(y1,2));
 }

 private static bool IsRectInside(double x0,double y0,double x1,double y1,Paths64 poly)
 {
  if(x1-x0<=1e-3||y1-y0<=1e-3)return false;
  // Shrink probe box by 0.015 mm so boundary-touching edges of poly do not count as interior penetration
  long lx0=(long)Math.Round((x0+0.015)*Scale);
  long ly0=(long)Math.Round((y0+0.015)*Scale);
  long lx1=(long)Math.Round((x1-0.015)*Scale);
  long ly1=(long)Math.Round((y1-0.015)*Scale);
  if(lx1<=lx0||ly1<=ly0)return false;

  long cx=(lx0+lx1)/2,cy=(ly0+ly1)/2;
  bool insideCenter=false;

  for(int p=0;p<poly.Count;p++)
  {
   var ring=poly[p];
   int n=ring.Count;
   if(n<3)continue;
   var a=ring[n-1];
   for(int i=0;i<n;i++)
   {
    var b=ring[i];
    // 1) Reject if vertex strictly inside open box
    if(b.X>lx0&&b.X<lx1&&b.Y>ly0&&b.Y<ly1)
     return false;
    // 2) Reject if segment (a, b) pierces open box (lx0, ly0)..(lx1, ly1)
    if(!(Math.Max(a.X,b.X)<=lx0||Math.Min(a.X,b.X)>=lx1||Math.Max(a.Y,b.Y)<=ly0||Math.Min(a.Y,b.Y)>=ly1))
    {
     if(SegmentIntersectsOpenBox(a.X,a.Y,b.X,b.Y,lx0,ly0,lx1,ly1))
      return false;
    }
    // 3) Even-odd ray cast from center (cx, cy) to +X
    if((a.Y<=cy&&b.Y>cy)||(b.Y<=cy&&a.Y>cy))
    {
     double xInt=a.X+(cy-a.Y)*(double)(b.X-a.X)/(b.Y-a.Y);
     if(xInt>cx)insideCenter=!insideCenter;
    }
    a=b;
   }
  }
  return insideCenter;
 }

 private static bool SegmentIntersectsOpenBox(long x1,long y1,long x2,long y2,long minX,long minY,long maxX,long maxY)
 {
  double t0=0.0,t1=1.0;
  double dx=x2-x1,dy=y2-y1;
  if(!Clip1D(-dx,x1-minX,ref t0,ref t1))return false;
  if(!Clip1D(dx,maxX-x1,ref t0,ref t1))return false;
  if(!Clip1D(-dy,y1-minY,ref t0,ref t1))return false;
  if(!Clip1D(dy,maxY-y1,ref t0,ref t1))return false;
  return t1>t0+1e-9;
 }

 private static bool Clip1D(double p,double q,ref double t0,ref double t1)
 {
  if(Math.Abs(p)<1e-12)return q>0;
  double r=q/p;
  if(p<0){if(r>t1)return false;if(r>t0)t0=r;}
  else{if(r<t0)return false;if(r<t1)t1=r;}
  return true;
 }

 private static void FillScanlineSpans(Paths64 poly,double yScaled,List<double> xs,List<(double L,double R)> spans)
 {
  xs.Clear();
  spans.Clear();
  for(int p=0;p<poly.Count;p++)
  {
   var ring=poly[p];
   int n=ring.Count;
   if(n<3)continue;
   var prev=ring[n-1];
   for(int i=0;i<n;i++)
   {
    var cur=ring[i];
    if((prev.Y<=yScaled&&cur.Y>yScaled)||(cur.Y<=yScaled&&prev.Y>yScaled))
    {
     double t=(yScaled-prev.Y)/(double)(cur.Y-prev.Y);
     double xMm=(prev.X+t*(cur.X-prev.X))/Scale;
     xs.Add(xMm);
    }
    prev=cur;
   }
  }
  xs.Sort();
  for(int i=0;i+1<xs.Count;i+=2)
   spans.Add((xs[i],xs[i+1]));
 }

 private static bool SpanCovers(List<(double L,double R)> spans,double x0,double x1)
 {
  for(int i=0;i<spans.Count;i++)
   if(spans[i].L<=x0&&spans[i].R>=x1)return true;
  return false;
 }

 private static Path64 MakeBox64(double x0,double y0,double x1,double y1)=>new(4)
 {
  new((long)Math.Round(x0*Scale),(long)Math.Round(y0*Scale)),
  new((long)Math.Round(x1*Scale),(long)Math.Round(y0*Scale)),
  new((long)Math.Round(x1*Scale),(long)Math.Round(y1*Scale)),
  new((long)Math.Round(x0*Scale),(long)Math.Round(y1*Scale))
 };

 private static Paths64 TranslatePaths(Paths64 src,double dxMm,double dyMm)
 {
  long dx=(long)Math.Round(dxMm*Scale),dy=(long)Math.Round(dyMm*Scale);
  var res=new Paths64(src.Count);
  for(int i=0;i<src.Count;i++)
  {
   var p=src[i];
   var np=new Path64(p.Count);
   for(int j=0;j<p.Count;j++)np.Add(new Point64(p[j].X+dx,p[j].Y+dy));
   res.Add(np);
  }
  return res;
 }

 public static IReadOnlyList<DxfElement> BuildRemnantCutElements(IReadOnlyList<RemnantRectangle> remnants,double preferredTextHeightMm=12)
 {
  if(remnants==null||remnants.Count==0)return Array.Empty<DxfElement>();
  var list=new List<DxfElement>();
  for(int i=0;i<remnants.Count;i++)
  {
   var rem=remnants[i];
   if(rem.WidthMm<=1e-3||rem.HeightMm<=1e-3)continue;
   double x0=rem.X,y0=rem.Y,x1=rem.X+rem.WidthMm,y1=rem.Y+rem.HeightMm;
   list.Add(new DxfElement(ElementKind.Line,"CUT",x0,y0,x1,y0));
   list.Add(new DxfElement(ElementKind.Line,"CUT",x1,y0,x1,y1));
   list.Add(new DxfElement(ElementKind.Line,"CUT",x1,y1,x0,y1));
   list.Add(new DxfElement(ElementKind.Line,"CUT",x0,y1,x0,y0));

   int num=rem.Number>0?rem.Number:(i+1);
   string label=$"№{num} {Math.Round(rem.WidthMm):0}×{Math.Round(rem.HeightMm):0}";
   bool vertical=rem.HeightMm>rem.WidthMm*1.35;
   double longSide=vertical?rem.HeightMm:rem.WidthMm;
   double shortSide=vertical?rem.WidthMm:rem.HeightMm;
   double maxH=Math.Min(Math.Max(6,preferredTextHeightMm),shortSide*0.32);
   double unitW=VectorTextRenderer.MeasureStringWidth(label,1.0);
   double fitH=unitW>1e-6?(longSide*0.80)/unitW:maxH;
   double textH=Math.Clamp(Math.Min(maxH,fitH),4.0,Math.Max(4.0,maxH));
   if(textH>=4.0&&shortSide>=textH*1.4)
   {
    double cx=(x0+x1)*0.5,cy=(y0+y1)*0.5;
    list.AddRange(VectorTextRenderer.RenderString(label,cx,cy,textH,vertical?90:0,"ENGRAVE"));
   }
  }
  return list;
 }

 public static ProductionReport BuildReport(IReadOnlyList<PartDefinition> parts,NestingResult layout,ProductionSettings? settings=null)
 {
  ArgumentNullException.ThrowIfNull(parts);ArgumentNullException.ThrowIfNull(layout);settings??=ProductionSettings.Default;Validate(settings);
  var metrics=new Dictionary<PartDefinition,(double Area,double Cut,double Eng,int Pierce)>(ReferenceEqualityComparer.Instance);
  foreach(var p in parts.Concat(layout.Sheets.SelectMany(s=>s.Placements).Select(x=>x.Part)).Distinct(PartTupleComparers.PartRef))
  {
   double area=NestingPolygonGeometry.Build(p,0,false).MaterialAreaMm2;
   var cut=Measure(p.Geometry.Elements.Where(e=>e.Layer=="CUT"));var eng=Measure(p.Geometry.Elements.Where(e=>e.Layer=="ENGRAVE"));metrics[p]=(area,cut.Length,eng.Length,cut.Pierces);
  }
  double stockArea=layout.Sheets.Sum(s=>{var so=layout.OptionsFor(s);return so.SheetWidthMm*so.SheetHeightMm;}),partArea=0,partMass=0,stockMass=0,remArea=0,remMass=0,cutTotal=0,engTotal=0;int pierceTotal=0;
  double dyn=double.IsFinite(settings.DynamicsFactor)&&settings.DynamicsFactor>=1.0?Math.Clamp(settings.DynamicsFactor,1.0,3.0):1.20;
  double cm=0,pm=0;
  var partRows=new List<PartProductionRow>();var warnings=new List<string>{CoreLoc.T("Деловые остатки рассчитаны по точным контурам деталей, внутренним окнам и открытым карманам с соблюдением стандартного зазора.","Usable remnants are calculated using exact part contours, internal cutouts, and open pockets while preserving the standard clearance."),CoreLoc.T("Время является оценкой по длине траекторий и режимам резки с учётом коэффициента динамики; холостые переезды и lead-in/out моделируются приближённо.","Machine time is estimated from path lengths, cutting modes, and dynamics factor; rapid moves and lead-in/out are approximated.")};
  var partRegimes=new Dictionary<PartDefinition,(double Speed,double Pierce,string Gas)>(ReferenceEqualityComparer.Instance);
  foreach(var g in layout.Sheets.SelectMany(s=>s.Placements).GroupBy(x=>x.Part,PartTupleComparers.PartRef))
  {
   var p=g.Key;var m=metrics[p];int q=g.Count();double density=settings.DensityFor(p.Material);double mass=m.Area*p.ThicknessMm*density/1e9*q;
   if(!settings.HasDensityFor(p.Material))warnings.Add(CoreLoc.T($"Для материала «{p.Material}» использована плотность по умолчанию 7850 кг/м³.",$"Default density 7850 kg/m³ used for material \"{p.Material}\"."));
   if(p.ThicknessMm<=0)warnings.Add(CoreLoc.T($"Для детали «{p.Name}» не задана толщина — масса рассчитана как 0.",$"No thickness specified for part \"{p.Name}\" — mass calculated as 0."));
   double spd=settings.CutSpeedMmPerMin,prc=settings.PierceSeconds;string gasStr="";
   if(settings.UseMaterialCuttingModes&&p.ThicknessMm>0)
   {
    var reg=LaserCuttingModes.Resolve(p.Material,p.ThicknessMm,settings.LaserPowerKw,settings.AssistGas);
    spd=reg.CutSpeedMmPerMin;prc=reg.PierceSeconds;gasStr=LaserCuttingModes.FormatGas(reg.AssistGas);
    if(!string.IsNullOrEmpty(reg.SourceNote))warnings.Add(reg.SourceNote);
   }
   partRegimes[p]=(spd,prc,gasStr);
   double pCutMin=(m.Cut*q/Math.Max(1.0,spd))*(settings.UseMaterialCuttingModes?dyn:1.0);
   double pPierceMin=(m.Pierce*q*prc)/60.0;
   cm+=pCutMin;pm+=pPierceMin;
   partArea+=m.Area*q;partMass+=mass;partRows.Add(new(p.Name,p.Material,p.ThicknessMm,q,m.Area,m.Cut,m.Eng,m.Pierce,density,mass,spd,prc,gasStr,Math.Round(pCutMin,3),Math.Round(pPierceMin,3)));
  }
  var sheetRows=new List<SheetProductionRow>();
  foreach(var s in layout.Sheets)
  {
   double a=0,c=0,e=0;int pc=0;foreach(var p in s.Placements){var m=metrics[p.Part];a+=m.Area;c+=m.Cut;e+=m.Eng;pc+=m.Pierce;}
   var gc=Measure(s.Graphics.Where(g=>g.Layer=="CUT").SelectMany(SheetGraphicGeometry.ToDxfElements));var ge=Measure(s.Graphics.Where(g=>g.Layer=="ENGRAVE").SelectMany(SheetGraphicGeometry.ToDxfElements));c+=gc.Length;e+=ge.Length;pc+=gc.Pierces;
   if(gc.Length>0||gc.Pierces>0)
   {
    var rep=s.Placements.Select(p=>p.Part).FirstOrDefault();
    double gSpd=rep!=null&&partRegimes.TryGetValue(rep,out var rr)?rr.Speed:settings.CutSpeedMmPerMin;
    double gPrc=rep!=null&&partRegimes.TryGetValue(rep,out var rr2)?rr2.Pierce:settings.PierceSeconds;
    cm+=(gc.Length/Math.Max(1.0,gSpd))*(settings.UseMaterialCuttingModes?dyn:1.0);
    pm+=(gc.Pierces*gPrc)/60.0;
   }
   var sheetOpts=layout.OptionsFor(s);
   var remnants=FindRectangularRemnants(s,sheetOpts,settings.KerfAllowanceMm,settings.MinimumRemnantDimensionMm);double ra=remnants.Sum(x=>x.AreaMm2);
   double th=s.ThicknessMm>0?s.ThicknessMm:s.Placements.Select(p=>p.Part.ThicknessMm).DefaultIfEmpty(0).First();double density=s.Placements.Select(p=>settings.DensityFor(p.Part.Material)).DefaultIfEmpty(7850).First();double rm=ra*th*density/1e9;
   remArea+=ra;remMass+=rm;cutTotal+=c;engTotal+=e;pierceTotal+=pc;
   stockMass+=sheetOpts.SheetWidthMm*sheetOpts.SheetHeightMm*th*density/1e9;
   sheetRows.Add(new(s.Index,s.Placements.Count,a,c,e,pc,ra,rm,remnants));
  }
  double wasteArea=Math.Max(0,stockArea-partArea-remArea),wasteMass=Math.Max(0,stockMass-partMass-remMass);
  double em=engTotal/settings.EngraveSpeedMmPerMin;
  return new(layout.Sheets.Count,layout.TotalCount,stockArea,partArea,remArea,wasteArea,stockMass,partMass,remMass,wasteMass,cutTotal,engTotal,pierceTotal,cm,em,pm,cm+em+pm,partRows.OrderBy(x=>x.Name).ToArray(),sheetRows,warnings.Distinct().ToArray(),settings.LaserPowerKw,LaserCuttingModes.FormatGas(settings.AssistGas),dyn,settings.UseMaterialCuttingModes);
 }

 private static void Validate(ProductionSettings s)
 {
  if(!double.IsFinite(s.CutSpeedMmPerMin)||s.CutSpeedMmPerMin<=0||!double.IsFinite(s.EngraveSpeedMmPerMin)||s.EngraveSpeedMmPerMin<=0||!double.IsFinite(s.PierceSeconds)||s.PierceSeconds<0||!double.IsFinite(s.KerfAllowanceMm)||s.KerfAllowanceMm<0||!double.IsFinite(s.MinimumRemnantDimensionMm)||s.MinimumRemnantDimensionMm<0||s.MaterialDensitiesKgM3.Any(x=>!double.IsFinite(x.Value)||x.Value<=0))
   throw new ArgumentOutOfRangeException(nameof(s),CoreLoc.T("Параметры производства должны быть положительными и конечными.","Production parameters must be positive finite numbers."));
 }

 private static (double Length,int Pierces) Measure(IEnumerable<DxfElement> source)
 {
  var es=source.ToArray();double len=0;var pts=new List<(double X,double Y)>();var edges=new List<(int A,int B)>();int closed=0;
  foreach(var e in es)switch(e.Kind)
  {
   case ElementKind.Line:len+=Math.Sqrt(Math.Pow(e.X2-e.X,2)+Math.Pow(e.Y2-e.Y,2));int li=pts.Count;pts.Add((e.X,e.Y));pts.Add((e.X2,e.Y2));edges.Add((li,li+1));break;
   case ElementKind.Circle:len+=2*Math.PI*Math.Abs(e.Radius);closed++;break;
   case ElementKind.Arc:len+=Math.Abs(e.Radius*e.SweepDegrees*Math.PI/180);if(Math.Abs(Math.Abs(e.SweepDegrees)-360)<1e-4){closed++;break;}double a=e.StartDegrees*Math.PI/180,z=(e.StartDegrees+e.SweepDegrees)*Math.PI/180;int ai=pts.Count;pts.Add((e.X+e.Radius*Math.Cos(a),e.Y+e.Radius*Math.Sin(a)));pts.Add((e.X+e.Radius*Math.Cos(z),e.Y+e.Radius*Math.Sin(z)));edges.Add((ai,ai+1));break;
  }
  int n=pts.Count;var parent=Enumerable.Range(0,n).ToArray();int Find(int i){while(parent[i]!=i){parent[i]=parent[parent[i]];i=parent[i];}return i;}void Join(int a,int b){a=Find(a);b=Find(b);if(a!=b)parent[b]=a;}
  const double eps=0.05;
  var grid=new Dictionary<(long,long),List<int>>(n);
  foreach(var edge in edges)Join(edge.A,edge.B);
  for(int i=0;i<n;i++)
  {
   long gx=(long)Math.Floor(pts[i].X/eps),gy=(long)Math.Floor(pts[i].Y/eps);
   for(long dx=-1;dx<=1;dx++)for(long dy=-1;dy<=1;dy++)
    if(grid.TryGetValue((gx+dx,gy+dy),out var list))
     foreach(int j in list)
      if(Math.Abs(pts[i].X-pts[j].X)<=eps&&Math.Abs(pts[i].Y-pts[j].Y)<=eps)Join(i,j);
   if(!grid.TryGetValue((gx,gy),out var slot))grid[(gx,gy)]=slot=new List<int>(4);
   slot.Add(i);
  }
  return(len,closed+(n==0?0:Enumerable.Range(0,n).Select(Find).Distinct().Count()));
 }
}
