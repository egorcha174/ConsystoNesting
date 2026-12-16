namespace Consysto.Nesting.Core;

public enum LayoutAlignment { Left, Right, Top, Bottom, CenterX, CenterY }
public enum LayoutDistribution { Horizontal, Vertical }
public sealed record PlacementSnapshot(int Index,NestingPlacement Before);

/// <summary>Atomic transforms: all members change together or none do.</summary>
public static class LayoutGroupCommands
{
    public static IReadOnlyList<PlacementSnapshot> Snapshot(NestingResult result,int sheetIndex,IEnumerable<int> indices)
    {
        var sheet=result.Sheets.Single(x=>x.Index==sheetIndex);
        var ids=indices.Distinct().Order().ToArray();
        if(ids.Any(i=>i<0||i>=sheet.Placements.Count))throw new ArgumentOutOfRangeException(nameof(indices));
        return ids.Select(i=>new PlacementSnapshot(i,sheet.Placements[i])).ToArray();
    }

    public static void Restore(NestingResult result,int sheetIndex,IReadOnlyList<PlacementSnapshot> old)
    {
        var sheet=result.Sheets.Single(x=>x.Index==sheetIndex);
        foreach(var entry in old)sheet.Placements[entry.Index]=entry.Before;
    }

    public static bool TryTransform(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        Func<int,NestingPlacement,NestingPlacement> transform,out string reason,
        out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        previous=Array.Empty<PlacementSnapshot>();reason="";
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count==0){reason="Нет выделенных деталей.";return false;}
        var placements=result.Sheets.Single(x=>x.Index==sheetIndex).Placements;
        try
        {
            foreach(var entry in snap)placements[entry.Index]=transform(entry.Index,entry.Before);
            if(!allowDraft && !LayoutSafety.Validate(result,sheetIndex,out reason))
            {Restore(result,sheetIndex,snap);return false;}
            previous=snap;
            return true;
        }
        catch(Exception ex)
        {
            Restore(result,sheetIndex,snap);
            reason="Преобразование не выполнено: "+ex.Message;
            return false;
        }
    }

    public static bool Translate(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        double deltaX,double deltaY,out string reason,out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        if(!double.IsFinite(deltaX)||!double.IsFinite(deltaY))throw new ArgumentOutOfRangeException(nameof(deltaX));
        return TryTransform(result,sheetIndex,indices,(_,p)=>p with
        {OriginX=p.OriginX+deltaX,OriginY=p.OriginY+deltaY},out reason,out previous,allowDraft);
    }

    public static bool Rotate(NestingResult result,int sheetIndex,IEnumerable<int> indices,double angle,
        bool aroundCommonCenter,out string reason,out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        if(!double.IsFinite(angle))throw new ArgumentOutOfRangeException(nameof(angle));
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count==0){reason="Нет выделенных деталей.";previous=Array.Empty<PlacementSnapshot>();return false;}
        if(aroundCommonCenter)
        {
            var bounds=snap.Select(x=>PlacementGeometry.PlacedCutBounds(x.Before)).ToArray();
            double cx=(bounds.Min(b=>b.MinX)+bounds.Max(b=>b.MaxX))/2;
            double cy=(bounds.Min(b=>b.MinY)+bounds.Max(b=>b.MaxY))/2;
            return RotateAroundPoint(result,sheetIndex,snap.Select(x=>x.Index),angle,cx,cy,out reason,out previous,allowDraft);
        }
        return TryTransform(result,sheetIndex,snap.Select(x=>x.Index),(_,p)=>
            PlacementGeometry.RotateAroundCenter(p,angle),out reason,out previous,allowDraft);
    }
    public static bool RotateAroundPoint(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        double angle,double pivotX,double pivotY,out string reason,out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        if(!double.IsFinite(angle))throw new ArgumentOutOfRangeException(nameof(angle));
        if(!double.IsFinite(pivotX)||!double.IsFinite(pivotY))throw new ArgumentOutOfRangeException(nameof(pivotX));
        double rad=angle*Math.PI/180.0,cos=Math.Cos(rad),sin=Math.Sin(rad);
        return TryTransform(result,sheetIndex,indices,(_,p)=>
        {
            var oldBounds=PlacementGeometry.RotatedCutBounds(p.Part,p.RotationDegrees,p.Mirrored);
            var nextAngle=PlacementGeometry.Normalize(p.RotationDegrees+angle);
            var nextBounds=PlacementGeometry.RotatedCutBounds(p.Part,nextAngle,p.Mirrored);
            double tx=p.OriginX-oldBounds.MinX-pivotX,ty=p.OriginY-oldBounds.MinY-pivotY;
            double nx=pivotX+tx*cos-ty*sin,ny=pivotY+tx*sin+ty*cos;
            PlacementCamSettings? newCam=p.Cam;
            if(p.Cam?.CustomMicrojoints is {Count:>0} mjs)
            {
                var rotatedMjs=new List<CustomMicrojoint>(mjs.Count);
                foreach(var mj in mjs)
                {
                    double mx=mj.WorldX-pivotX,my=mj.WorldY-pivotY;
                    rotatedMjs.Add(mj with {WorldX=pivotX+mx*cos-my*sin,WorldY=pivotY+mx*sin+my*cos});
                }
                newCam=p.Cam with {CustomMicrojoints=rotatedMjs};
            }
            return p with {OriginX=nx+nextBounds.MinX,OriginY=ny+nextBounds.MinY,RotationDegrees=nextAngle,Cam=newCam};
        },out reason,out previous,allowDraft);
    }

    /// <summary>Reflect selected parts in the sheet's vertical axis through
    /// the shared group center (or each individual part center). Only call when
    /// the operator explicitly confirms mirroring is technologically allowed.</summary>
    public static bool Mirror(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        bool sharedAxis,out string reason,out IReadOnlyList<PlacementSnapshot> previous,
        bool allowDraft=false)
    {
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count==0){reason="No selected parts.";previous=Array.Empty<PlacementSnapshot>();return false;}
        var envelopes=snap.Select(x=>PlacementGeometry.PlacedCutBounds(x.Before)).ToArray();
        double axis=(envelopes.Min(x=>x.MinX)+envelopes.Max(x=>x.MaxX))/2;
        return TryTransform(result,sheetIndex,snap.Select(x=>x.Index),(_,part)=>
        {
            var b=PlacementGeometry.PlacedCutBounds(part);
            double cx=(b.MinX+b.MaxX)/2;
            double cy=(b.MinY+b.MaxY)/2;
            double targetX=sharedAxis?2*axis-cx:cx;
            double angle=PlacementGeometry.Normalize(-part.RotationDegrees);
            var next=part with {RotationDegrees=angle,Mirrored=!part.Mirrored};
            var nb=PlacementGeometry.RotatedCutBounds(next.Part,angle,next.Mirrored);
            return next with {OriginX=targetX-nb.Width/2,OriginY=cy-nb.Height/2};
        },out reason,out previous,allowDraft);
    }
    public static bool Align(NestingResult result,int sheetIndex,IEnumerable<int> indices,int anchorIndex,
        LayoutAlignment alignment,out string reason,out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count<2){reason="Выберите не менее двух деталей.";previous=Array.Empty<PlacementSnapshot>();return false;}
        var anchor=snap.FirstOrDefault(x=>x.Index==anchorIndex);
        if(anchor==null){reason="Опорная деталь не входит в группу.";previous=Array.Empty<PlacementSnapshot>();return false;}
        var refBounds=PlacementGeometry.PlacedCutBounds(anchor.Before);
        return TryTransform(result,sheetIndex,snap.Select(x=>x.Index),(index,p)=>
        {
            if(index==anchorIndex)return p;
            var b=PlacementGeometry.PlacedCutBounds(p);
            double dx=alignment switch
            {
                LayoutAlignment.Left=>refBounds.MinX-b.MinX,
                LayoutAlignment.Right=>refBounds.MaxX-b.MaxX,
                LayoutAlignment.CenterX=>(refBounds.MinX+refBounds.MaxX-b.MinX-b.MaxX)/2,
                _=>0
            };
            double dy=alignment switch
            {
                LayoutAlignment.Top=>refBounds.MaxY-b.MaxY,
                LayoutAlignment.Bottom=>refBounds.MinY-b.MinY,
                LayoutAlignment.CenterY=>(refBounds.MinY+refBounds.MaxY-b.MinY-b.MaxY)/2,
                _=>0
            };
            return p with{OriginX=p.OriginX+dx,OriginY=p.OriginY+dy};
        },out reason,out previous,allowDraft);
    }

    /// <summary>Rotates a single sheet, its placements, sheet graphics and custom microjoints by 90°
    /// in-place and swaps its per-sheet width/height if it carries custom Options.</summary>
    public static void RotateSheet90(NestingResult result,NestingSheet sheet,bool clockwise=true)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(sheet);
        var so=result.OptionsFor(sheet);
        double oldW=so.SheetWidthMm;
        double oldH=so.SheetHeightMm;
        (double X,double Y) MapPt(double x,double y)=>clockwise?(y,oldW-x):(oldH-y,x);
        double deltaDeg=clockwise?-90.0:90.0;

        for(int i=0;i<sheet.Placements.Count;i++)
        {
            var p=sheet.Placements[i];
            var b=PlacementGeometry.PlacedCutBounds(p);
            double newOriginX=clockwise?b.MinY:oldH-b.MaxY;
            double newOriginY=clockwise?oldW-b.MaxX:b.MinX;
            double newRot=PlacementGeometry.Normalize(p.RotationDegrees+deltaDeg);
            PlacementCamSettings? newCam=p.Cam;
            if(p.Cam?.CustomMicrojoints is {Count:>0} mjs)
            {
                var rotatedMjs=new List<CustomMicrojoint>(mjs.Count);
                foreach(var mj in mjs)
                {
                    var (mx,my)=MapPt(mj.WorldX,mj.WorldY);
                    rotatedMjs.Add(mj with {WorldX=mx,WorldY=my});
                }
                newCam=p.Cam with {CustomMicrojoints=rotatedMjs};
            }
            sheet.Placements[i]=p with {OriginX=newOriginX,OriginY=newOriginY,RotationDegrees=newRot,Cam=newCam};
        }

        for(int i=0;i<sheet.Graphics.Count;i++)
        {
            var g=sheet.Graphics[i];
            sheet.Graphics[i]=g.Kind switch
            {
                GraphicShapeKind.Line=>RotateLine(g),
                GraphicShapeKind.Circle=>RotateCenter(g),
                GraphicShapeKind.Arc=>RotateCenter(g) with {Y2=PlacementGeometry.Normalize(g.Y2+deltaDeg)},
                GraphicShapeKind.Text=>RotateCenter(g) with {Y2=PlacementGeometry.Normalize(g.Y2+deltaDeg)},
                GraphicShapeKind.Rectangle=>clockwise
                    ?g with {X1=g.Y1,Y1=oldW-(g.X1+g.X2),X2=g.Y2,Y2=g.X2}
                    :g with {X1=oldH-(g.Y1+g.Y2),Y1=g.X1,X2=g.Y2,Y2=g.X2},
                _=>g
            };
        }

        if(sheet.Options!=null)
            sheet.Options=so with {SheetWidthMm=oldH,SheetHeightMm=oldW};

        SheetGraphicItem RotateLine(SheetGraphicItem g)
        {
            var (x1,y1)=MapPt(g.X1,g.Y1);
            var (x2,y2)=MapPt(g.X2,g.Y2);
            return g with {X1=x1,Y1=y1,X2=x2,Y2=y2};
        }

        SheetGraphicItem RotateCenter(SheetGraphicItem g)
        {
            var (cx,cy)=MapPt(g.X1,g.Y1);
            return g with {X1=cx,Y1=cy};
        }
    }

    /// <summary>Rotates all sheets, placements, sheet graphics and custom microjoints by 90°
    /// in-place and swaps sheet width/height accordingly.</summary>
    public static void RotateAllSheets90(NestingResult result,bool clockwise=true)
    {
        ArgumentNullException.ThrowIfNull(result);
        var swappedDefault=result.Options with {SheetWidthMm=result.Options.SheetHeightMm,SheetHeightMm=result.Options.SheetWidthMm};
        foreach(var sheet in result.Sheets)
            RotateSheet90(result,sheet,clockwise);
        result.Options=swappedDefault;
    }

    public static bool Distribute(NestingResult result,int sheetIndex,IEnumerable<int> indices,
        LayoutDistribution axis,out string reason,out IReadOnlyList<PlacementSnapshot> previous,bool allowDraft=false)
    {
        var snap=Snapshot(result,sheetIndex,indices);
        if(snap.Count<3){reason="Для распределения выберите не менее трёх деталей.";previous=Array.Empty<PlacementSnapshot>();return false;}
        bool horizontal=axis==LayoutDistribution.Horizontal;
        double Min(PlacementSnapshot p){var b=PlacementGeometry.PlacedCutBounds(p.Before);return horizontal?b.MinX:b.MinY;}
        double Max(PlacementSnapshot p){var b=PlacementGeometry.PlacedCutBounds(p.Before);return horizontal?b.MaxX:b.MaxY;}
        var ordered=snap.OrderBy(Min).ToArray();
        double totalLength=ordered.Sum(x=>Max(x)-Min(x));
        double fullSpan=Max(ordered[^1])-Min(ordered[0]);
        double space=(fullSpan-totalLength)/(ordered.Length-1);
        if(space<0){reason="Для равномерного распределения не хватает места между крайними деталями.";previous=Array.Empty<PlacementSnapshot>();return false;}
        var positions=new Dictionary<int,double>();
        double cursor=Min(ordered[0]);
        foreach(var entry in ordered)
        {
            positions[entry.Index]=cursor;
            cursor+=(Max(entry)-Min(entry))+space;
        }
        return TryTransform(result,sheetIndex,snap.Select(x=>x.Index),(index,p)=>
        {
            var b=PlacementGeometry.PlacedCutBounds(p);
            double delta=positions[index]-(horizontal?b.MinX:b.MinY);
            return horizontal ? p with{OriginX=p.OriginX+delta} : p with{OriginY=p.OriginY+delta};
        },out reason,out previous,allowDraft);
    }
}


